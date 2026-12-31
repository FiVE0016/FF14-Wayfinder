namespace Wayfinder;

// One grace period per visible page. Repeated polling must never extend it.
// Expiry only returns control to the ordinary, independently verified policy.
internal sealed class DailyDialogGate
{
    private (string Name, int Fingerprint)? page;
    private long until;
    internal void Reset() { page = null; until = 0; }
    internal bool Wait(string name, int fingerprint, long now, Func<string, bool>? enabled)
    {
        if (page == (name, fingerprint)) return now < until;
        page = (name, fingerprint);
        var (module, delay) = name switch
        {
            "Talk" => ("AutoTalkSkip", 1300),
            "JournalResult" => ("AutoQuestComplete", 1800),
            "JournalAccept" => ("AutoQuestAccept", 1800),
            "Request" or "RequestItem" => ("AutoRequestItemSubmit", 2500),
            "SkipPrompt" => ("AutoCutsceneSkip", 2200),
            _ => ("", 0),
        };
        until = now + (delay > 0 && enabled?.Invoke(module) == true ? delay : 0);
        return now < until;
    }
}

// A continuation requires a previously verified Talk page and a real page
// transition. Only a submitted, script-matched reply may bridge a question.
internal sealed class QuestDialogue
{
    private readonly record struct Line(int Number, string Source, string Actor, string Body);
    private readonly List<Line?> rows = [];
    private readonly Dictionary<string, int> index = new(StringComparer.Ordinal);
    private int previous = -1;

    private (int Start, int End, string Speaker)? branch;
    private int exchange = -1;
    private readonly HashSet<string> cast = new(StringComparer.Ordinal);
    private readonly HashSet<string> bound = new(StringComparer.Ordinal);
    internal bool InBranch => branch != null || exchange >= 0;

    // A different questioner must be both a named participant in this quest
    // and a bound NPC. Script key spelling alone cannot identify an actor.
    internal void ReadCast(Lumina.Excel.Sheets.Quest quest, Func<uint, uint> levelActor,
        Func<uint, string?> npcName)
    {
        foreach (var entry in quest.QuestParams)
        {
            var key = entry.ScriptInstruction.ToString();
            var bind = key.StartsWith("BIND_", StringComparison.Ordinal);
            if (!bind && !key.StartsWith("ACTOR", StringComparison.Ordinal) &&
                !key.StartsWith("LOC_", StringComparison.Ordinal)) continue;
            var actor = bind ? levelActor(entry.ScriptArg) : entry.ScriptArg;
            if (actor is < 1000000 or >= 2000000 || npcName(actor)?.Trim() is not { Length: > 0 } name) continue;
            (bind ? bound : cast).Add(name);
        }
    }

    internal void ClearCast()
    {
        cast.Clear();
        bound.Clear();
    }

    internal bool ChangedQuestioner(string first, string second) =>
        NextQuestionRow > 0 && previous > 0 && rows[previous - 1] is { } prior &&
        rows[previous] is { } next && next.Source != prior.Source && next.Number == prior.Number + 1 &&
        (bound.Contains(first) && cast.Contains(first) && Matches(next, first, second) ||
         bound.Contains(second) && cast.Contains(second) && Matches(next, second, first));
    internal bool AfterReply { get; private set; }

    internal static bool AwaitNext(bool afterTalk, bool occupied, long elapsed, bool afterReply = false) =>
        elapsed >= 0 && elapsed <= (afterTalk || afterReply ? occupied ? 35000 : 12000 : 2800);

    // Keep a gap in the index for metadata, choices, or a different branch.
    internal void Read(string key, string text)
    {
        var current = rows.Count;
        rows.Add(null);
        if (text.Length is < 1 or > 2048 || !key.StartsWith("TEXT_", StringComparison.Ordinal)) return;
        var parts = key.Split('_');
        if (parts.Length < 6 || !int.TryParse(parts[^1], out var number) || number < 0 ||
            !uint.TryParse(parts[^2], out _) || parts[^3] is "TODO" or "SEQ" ||
            parts[^3] is ['A' or 'Q', ..] && uint.TryParse(parts[^3].AsSpan(1), out _)) return;

        var actor = "";
        if (text.StartsWith("(-", StringComparison.Ordinal))
        {
            var end = text.IndexOf("-)", 2, StringComparison.Ordinal);
            if (end < 3 || end > 96) return;
            actor = text[2..end].Trim();
            text = text[(end + 2)..].Trim();
            if (actor.Length == 0 || text.Length == 0) return;
        }
        rows[current] = new Line(number, key[..key.LastIndexOf('_')], actor, text);
        if (!index.TryAdd(text, current)) index[text] = -1;
    }

    private static bool Matches(Line line, string actor, string body) =>
        actor.Length != 0 && (line.Actor == "" || line.Actor == actor) && line.Body == body;

    internal void Answered(QuestAnswers.Reply? reply, int anchor, string speaker, bool changedQuestioner = false)
    {
        Break();
        if (reply is not { } group) return;
        AfterReply = true;
        // The row immediately before this exact question was verified against
        // the live speaker. Require the same script actor and scene afterwards.
        if (speaker.Length == 0 || anchor != group.Question || anchor <= 0 || anchor >= rows.Count ||
            group.Start <= anchor + 1 || group.Start >= rows.Count || rows[anchor - 1] is not { } from) return;
        if (changedQuestioner)
        {
            // The first participant to respond may be neither the target nor
            // the questioner. Never scan forward past this exact reply group.
            if (rows[group.Start] is { } first && first.Number - from.Number is 1 or 2)
                exchange = group.Start;
            return;
        }
        if (from.Actor != "" && speaker != from.Actor) return;
        var end = group.Start;
        int? prior = null;
        while (end < rows.Count && rows[end] is { } line && line.Source == from.Source &&
            (line.Actor == "" || line.Actor == speaker))
        {
            if (prior is { } number && line.Number - number is < 0 or > 1) break;
            prior = line.Number;
            end++;
        }
        if (end > group.Start) branch = (group.Start, end, speaker);
    }

    internal bool Follows(string first, string second, bool close, bool occupied, bool conflict) =>
        !conflict && close && occupied && FollowingRow(first, second) >= 0;

    private int FollowingRow(string first, string second)
    {
        if (exchange >= 0)
        {
            var row = previous < 0 ? exchange : previous + 1;
            if (row >= rows.Count || rows[row] is not { } next ||
                previous >= 0 && (rows[previous] is not { } prior || next.Number != prior.Number + 1)) return -1;
            bool Match(string who, string text) => cast.Contains(who) && Matches(next, who, text) &&
                (previous >= 0 || Locate(who, text) == row);
            return Match(first, second) || Match(second, first) ? row : -1;
        }
        if (branch is { } range)
        {
            // Script answer numbers are not branch offsets. Identify the
            // branch from the actual line shown, never guess its length.
            if (first != range.Speaker && second != range.Speaker) return -1;
            var body = first == range.Speaker ? second : first;
            // A branch can rejoin the common dialogue after skipping the
            // other answers. Only a unique long line in this scene can re-anchor.
            if (previous >= 0 && Locate(range.Speaker, body) is var shared &&
                shared > previous && shared < range.End) return shared;
            var found = -1;
            for (var row = previous < 0 ? range.Start : previous + 1; row < range.End; row++)
            {
                if (rows[row] is { } line && Matches(line, range.Speaker, body))
                {
                    if (found != -1) return -1;
                    found = row;
                }
                // After the first reply, short lines must be adjacent.
                if (previous >= 0) break;
            }
            return found;
        }
        if (previous < 0 || previous + 1 >= rows.Count ||
            rows[previous] is not { } from || rows[previous + 1] is not { } to ||
            (to.Number - from.Number) is < 0 or > 1) return -1;
        return Matches(to, first, second) || Matches(to, second, first) ? previous + 1 : -1;
    }

    internal bool UniqueLine(string first, string second) =>
        Locate(first, second) >= 0 || Locate(second, first) >= 0;

    internal void Observed(string first, string second)
    {
        AfterReply = false;
        if (FollowingRow(first, second) is >= 0 and var row) { previous = row; return; }
        Break();
        // A short or repeated phrase cannot anchor a chain by itself.
        if (Locate(first, second) is >= 0 and var a) previous = a;
        else if (Locate(second, first) is >= 0 and var b) previous = b;
    }

    private int Locate(string actor, string body) =>
        body.Length >= 8 && index.TryGetValue(body, out var i) && i >= 0 &&
        rows[i] is { } line && Matches(line, actor, body) ? i : -1;

    // Both indexes consume every sheet row, even blank rows. Only a unique
    // long line may identify the question immediately after this page.
    internal int NextQuestionRow => previous >= 0 && previous + 1 < rows.Count &&
        rows[previous] is { } line && line.Body.Length >= 8 &&
        index.TryGetValue(line.Body, out var at) && at == previous ? previous + 1 : -1;

    internal void Break()
    {
        previous = -1;
        branch = null;
        exchange = -1;
        AfterReply = false;
    }
}

// Group by contiguous rows. Q1 may be reused and the A suffix is not an answer index.
internal sealed partial class QuestAnswers
{
    private sealed class Group(int row, string key, string question)
    {
        internal readonly int Row = row;
        internal readonly string Key = key;
        internal readonly List<string> Keys = [];
        internal readonly string Question = question;
        internal readonly List<string> Labels = [];
        internal readonly Dictionary<string, int> Feedback = new(StringComparer.Ordinal);
        internal bool Static = true;
        internal bool Finished;
        internal int Clue = -1;
    }

    private readonly List<Group> groups = [];
    private int rows;
    private Group? current;
    private Group? preceding;
    private readonly HashSet<int> nonLiteral = [];

    internal void Read(string key, string text, bool literal = true, bool layoutOnly = false)
    {
        var parts = key.Split('_');
        var row = rows++;
        var token = parts.Length >= 6 && key.StartsWith("TEXT_", StringComparison.Ordinal) &&
            int.TryParse(parts[^1], out _) && int.TryParse(parts[^2], out _) ? parts[^3] : "";
        var code = token.Length >= 2 && uint.TryParse(token.AsSpan(1), out _) ? token[0] : '\0';
        if (code == 'A' && current != null)
        {
            current.Keys.Add(key);
            current.Labels.Add(text);
            current.Static &= literal || layoutOnly;
            return;
        }
        if (current != null) FinishQuestion(current);
        current = null;
        if (code == 'Q') preceding = null;
        else if (code != 'A' && (literal || layoutOnly) && key.StartsWith("TEXT_", StringComparison.Ordinal))
        {
            if (token is not ("" or "SEQ" or "TODO")) ReadEvidence(text);
            else if (key.Contains("_SEQ_", StringComparison.Ordinal) || key.Contains("_TODO_", StringComparison.Ordinal))
                ReadClues(text, journal: true);
        }
        // The Q/A structure belongs to the sheet for this quest. Its author
        // can phrase a question freely. Match still requires the complete
        // contiguous answer group and rejects duplicate groups.
        if (code == 'Q' && (ScriptPrompt(text) || Narrative(text)))
        {
            groups.Add(preceding = current = new(row, key, text) { Static = literal || layoutOnly });
            if (!literal) nonLiteral.Add(row);
        }
    }

    // A standalone Q row has no answer list. This is a request to continue
    // the scene, not a choice between two authored replies. A matching title
    // alone is never authorization for an arbitrary game confirmation.
    internal static bool ConfirmationAllowed(bool choose, bool occupied, bool conflict, bool isolated) =>
        choose && occupied && !conflict && isolated;

    private static readonly string[] Consequences =
    [
        "舍弃", "废弃", "损失", "失去", "丢失", "扣除", "不可", "不能", "无法", "覆盖", "重置",
        "终止", "中止", "解散", "解除", "竞拍", "分解", "捐赠", "支持", "赞同", "更改", "调整",
        "更换", "使用", "缴纳", "上交", "献出", "跳过", "投票", "转让", "修改", "弃置", "失效",
        "清空", "交还", "替换", "变更", "站队", "付费", "扣费", "同伴关系", "选择", "代价",
    ];

    // Match the whole verb phrase of a positive story action. An unknown
    // question, including a vote phrased as "advance the story", stays open.
    private static readonly System.Text.RegularExpressions.Regex StoryAction = new(
        @"\A(?:确定)?要(?:" +
        @"(?:以(?:现在|当前)的(?:装备|服装|装扮))?(?:播放(?:过场动画)?|(?:出席|带领)[一-鿿]{1,16}|" +
        @"开始[一-鿿]{0,16}(?:会|仪式|典礼|剧情|过场|过场动画|推理))|" +
        @"(?:继续)?(?:进行|推进|观看|播放)(?:主线|支线|任务)?(?:剧情|过场动画)|" +
        @"(?:继续|在这里|在这个地点)?(?:等待|等)[一-鿿]{0,20}|(?:开始)?观察[一-鿿]{1,16}周边|" +
        @"阅读«[^«»\r\n]{1,32}»|休息一会|听听[一-鿿·]{1,20}的推理)吗[？?]\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool Narrative(string text)
    {
        if (text.Length is < 5 or > 64 || text.Any(char.IsDigit) || !StoryAction.IsMatch(text)) return false;
        var body = text.StartsWith("确定要", StringComparison.Ordinal) ? text[2..] : text;
        return !Sensitive(body) && !Operation(body) && !Consequences.Any(body.Contains);
    }

    internal int StoryConfirmation(string text, int adjacent, bool bound)
    {
        if ((!bound && adjacent < 0) || !Narrative(text)) return -1;
        var found = -1;
        foreach (var group in groups)
        {
            if (group.Question != text || adjacent >= 0 && group.Row != adjacent) continue;
            if (found >= 0 || group.Labels.Count != 0 || nonLiteral.Contains(group.Row)) return -1;
            found = group.Row;
        }
        return found;
    }

    // Quest sheets also contain non-dialogue Q/A groups, including purchases,
    // one-time votes and gear upgrades. Check even when the popup omits the
    // heading. Transport costs belong to the route handler, not the reply list.
    private static readonly string[] Operations =
    [
        "投票", "只能进行一次", "买", "领取", "移动到", "战斗", "倒掉", "重新调整",
        "改良", "强化", "要创造", "要制作", "接受邀请", "交给", "削除予定", "未使用",
        "再考虑一下", "准备好了", "钱", "￥", "¥", "$",
    ];

    internal static bool Operation(string text) => Operations.Any(text.Contains) || text.StartsWith('给') && (text.Contains("几个") || text.Contains("多少"));

    internal static bool ScriptPrompt(string text) => StoryPrompt(text) || CodePrompt(text) ||
        !string.IsNullOrWhiteSpace(text) && text.Length <= 512 && !Sensitive(text) &&
        !Operation(text) && (text.EndsWith('？') || text.EndsWith('?'));

    // Without a matching sheet group, only an explicit story heading can
    // identify an otherwise unknown list as dialogue.
    internal static bool StoryPrompt(string text) =>
        text is "如何作答？" or "要说什么？" or "要说些什么？" or "怎么回答？" ||
        text.StartsWith("要对", StringComparison.Ordinal) &&
        (text.EndsWith("说什么？", StringComparison.Ordinal) || text.EndsWith("说些什么？", StringComparison.Ordinal));

    private static readonly string[] Restricted =
    [
        "金币", "点券", "报酬", "奖励", "支付", "购买", "交付", "交出", "消耗", "买下", "交换",
        "前往", "出发", "传送", "乘坐", "渡船", "进入副本", "参加", "放弃", "取消", "结束任务",
        "退出", "返回", "不再", "稍后", "算了", "离开", "挑战", "开战", "派遣", "交易", "出售",
        "费用", "花费", "付款", "付费", "付出", "价格", "兑换", "提交", "丢弃", "销毁", "删除", "永久",
        "不可更改", "不能更改", "无法更改", "无法撤销", "不可撤销", "不可逆", "确认", "确定", "同意", "拒绝",
        "接受任务", "接取任务", "完成任务", "加入", "转职", "更换职业", "跳过动画", "跳过过场",
    ];

    internal static bool Sensitive(string text) => Restricted.Any(text.Contains) ||
        text is "是" or "否" or "是的" or "不是" or "好" or "不" or "继续" or "接受";

    // Only an explicit story heading can replace missing script data. Never
    // use a partial, ambiguous or disabled list to reconstruct a known answer.
    internal int VisibleReply(string[] names, string prompt, int preference, out Reply? reply, bool cutsceneList = false)
    {
        reply = null;
        if ((!StoryPrompt(prompt) && !(cutsceneList && prompt.Length == 0)) ||
            Sensitive(prompt) || preference is < 0 or > 2 ||
            names.Length is < 1 or > 16 || preference == 0 && names.Length != 1 ||
            names.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 256 || Sensitive(v) ||
                v.Any(char.IsDigit) || v.Contains('￥') || v.Contains('$')) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            groups.Any(g => g.Labels.Any(names.Contains))) return -1;
        var hash = new HashCode();
        foreach (var text in names.Order(StringComparer.Ordinal)) hash.Add(text);
        reply = new(hash.ToHashCode() | int.MinValue, -1);
        return preference == 2 ? names.Length - 1 : 0;
    }

    internal readonly record struct Reply(int Question, int Start, int Answer = -1, int Attempt = 0, bool FromClue = false);
    private readonly HashSet<(int Question, int Attempt)> submitted = [];

    // A popup can be rebuilt in a different order after the callback.
    internal bool Reserve(Reply reply) => submitted.Add((reply.Question, reply.Attempt));
    internal void Release(Reply reply) => submitted.Remove((reply.Question, reply.Attempt));

    // Map the player's preference back to an actual enabled row. Only a
    // complete, unique group from this quest is evidence for a story reply.
    internal int Match(string[] values, string question, int preference, int? questionRow = null) =>
        Match(values, question, preference, out _, questionRow);

    internal int Match(string[] values, string question, int preference, out Reply? reply, int? questionRow = null)
    {
        reply = null;
        if (preference is < 0 or > 2 || values.Length is < 1 or > 16 || preference == 0 && values.Length != 1 ||
            values.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 256 || Sensitive(v) && v != "取消") ||
            values.Distinct(StringComparer.Ordinal).Count() != values.Length) return -1;
        var found = -1;
        Reply? matched = null;
        foreach (var group in groups)
        {
            var labels = group.Labels;
            if (labels.Count != values.Length || question.Length > 0 && question != group.Question ||
                !values.All(labels.Contains)) continue;
            if (!StoryPrompt(group.Question) && labels.Any(Operation)) return -1;
            // An identical group elsewhere in this quest is still ambiguous.
            if (found >= 0 || questionRow.HasValue && questionRow.Value != group.Row) return -1;
            if (group == current) FinishQuestion(group);
            if (group.Clue < 0 && labels.Count == 3 && QuizAllowed(group, provenDialogue: true)) CheckBranches();
            var hint = group.Clue >= 0;
            // Some code-word menus include a cancel row. Only allow a proven
            // non-cancel answer to an explicit code-word question.
            if ((CodePrompt(group.Question) || values.Contains("取消")) &&
                !(hint && CodeWord(group.Question) && labels[group.Clue] != "取消")) return -1;
            var index = hint ? group.Clue : preference == 2 ? labels.Count - 1 : 0;
            found = Array.IndexOf(values, labels[index]);
            matched = new(group.Row, group.Row + labels.Count + 1, index, FromClue: hint);
        }
        reply = matched;
        return found;
    }
}

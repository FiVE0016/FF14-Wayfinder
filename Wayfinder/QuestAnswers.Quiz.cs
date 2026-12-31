using System.Text.RegularExpressions;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed partial class QuestAnswers
{
    internal void Read(string key, string text, ReadOnlySeStringSpan raw)
    {
        var literal = true;
        var layoutOnly = true;
        foreach (var token in raw)
        {
            if (token.Type == ReadOnlySePayloadType.Text) continue;
            literal = false;
            if (token.MacroCode != MacroCode.NewLine) { layoutOnly = false; break; }
        }
        Read(key, text, literal, layoutOnly);
    }

    // Literal dialogue before the question and explicit directions in the
    // journal are evidence. Options, later explanations and names alone aren't.
    private static readonly Regex Direction = new(
        @"(?:(?:暗号|暗语|口令|密码|密语|谜底|(?:正确)?答案)(?:就?是|为|[:：])?[ …]*|" +
        @"(?:只要|请|需要|就|应当|务必|之后|后)(?:回答|答复|答|说出|说|报上|喊出)[ …]*)(?:[“「『""](?<v>[^”」』""\r\n]{1,96})[”」』""]|" +
        @"(?<v>[\p{L}\d·]{1,40})(?=[。！!，,；;…]|$))|" +
        @"[“「『""](?<v>[^”」』""\r\n]{1,96})[”」』""](?:这个|这一|就是|是)(?:暗号|暗语|口令|密码|密语|谜底|正确答案)",
        RegexOptions.CultureInvariant);
    private static readonly string[] Incorrect =
    [
        "回答错误", "答案错误", "答错了", "猜错了", "选错了", "回答有误", "回答不对", "答案不对",
        "答得不对", "回答不正确", "答案不正确", "不是正确答案", "不是这个答案", "暗号不对",
        "口令不对", "密码错误", "回答并不正确", "答得不正确", "回答错了",
    ];
    private static readonly string[] CodeWords = ["暗号", "暗语", "口令", "密码", "密语"];
    private static bool CodeWord(string s) => CodeWords.Any(s.Contains);
    private static bool CodePrompt(string s) => s.EndsWith('…') &&
        CodeWords.Any(word => s == word + "是……" || s == word + "是…");
    private readonly HashSet<string> clues = new(StringComparer.Ordinal);
    private readonly HashSet<string> instructions = new(StringComparer.Ordinal);

    private static string Unquote(string text) => text.Trim().Trim('“', '”', '「', '」', '『', '』', '"').Trim();

    private void ReadClues(string text, bool journal)
    {
        if (text.Length is 0 or > 2048) return;
        foreach (Match match in Direction.Matches(text))
        {
            var prefix = text.AsSpan(0, match.Index);
            var before = prefix[(prefix.LastIndexOfAny("。！？；…，") + 1)..].ToString();
            var after = text.AsSpan(match.Index + match.Length).TrimStart();
            if (before.Contains("不要") || before.Contains("错误") || before.Contains("不能") ||
                before.Contains("不是") || before.Contains("别") || before.Contains("难道") ||
                after is ['吗' or '么' or '？' or '?' or '或', ..] || after.StartsWith("不对")) continue;
            var value = Unquote(match.Groups["v"].Value);
            if (value.Length > 0 && !Sensitive(value) && !Operation(value))
                (journal ? instructions : clues).Add(value);
        }
    }

    private void ReadEvidence(string text)
    {
        if (text.StartsWith("(-", StringComparison.Ordinal) && text.IndexOf("-)", StringComparison.Ordinal) is > 2 and var end)
            text = text[(end + 2)..].Trim();
        ReadClues(text, journal: false);
        if (preceding is { Labels.Count: >= 2 } group && text.Length is > 0 and <= 512 &&
            Incorrect.Any(text.Contains) && !Uncertain.Any(text.Contains))
            group.Feedback.TryAdd(text, rows - 1);
    }

    private static readonly string[] Uncertain =
    [
        "答对了", "回答正确", "答案正确", "猜对了", "如果", "假如", "可能", "有一题", "哪怕", "即使",
        "我们猜", "我猜", "我答", "我选", "别答错", "不要答错", "万一", "就算", "就会", "没关系",
    ];

    private static bool QuizAllowed(Group group, bool provenDialogue = false) =>
        group.Static && group.Labels.Count is >= 2 and <= 16 && !Sensitive(group.Question) &&
        !Operation(group.Question) && !group.Question.Contains("投给") &&
        !group.Labels.Any(v => Sensitive(v) && v != "取消" ||
            Operation(v) && !(provenDialogue && StoryPrompt(group.Question) &&
                !v.Any(char.IsDigit) && !Operation(v.Replace("钱", ""))));

    private void FinishQuestion(Group group)
    {
        if (group.Finished) return;
        group.Finished = true;
        // Do not use sheet row numbers as choice indices. The client may
        // shuffle the display, or omit already rejected answers on a retry.
        if (QuizAllowed(group))
        {
            for (var i = 0; i < group.Labels.Count; ++i)
            {
                var value = Unquote(group.Labels[i]);
                if (!clues.Contains(value) && !instructions.Contains(value)) continue;
                if (group.Clue >= 0 && group.Clue != i) { group.Clue = -1; break; }
                group.Clue = i;
            }
        }
        clues.Clear();
    }

    // Defer optional scene data until a matching multiple-choice menu is
    // visible. Never run the script or infer an answer from an A suffix.
    internal Func<byte[]?>? LoadQuizScript { private get; set; }

    private void CheckBranches()
    {
        if (LoadQuizScript is not { } load) return;
        LoadQuizScript = null;
        try
        {
            if (load() is not { } bytes) return;
            var verified = QuestQuizScript.Read(bytes, (key, answers) =>
                groups.Count(g => g.Key == key) == 1 &&
                groups.Any(g => g.Key == key && g.Keys.Count == answers.Count && answers.SetEquals(g.Keys)));
            foreach (var group in groups)
                if (group.Clue < 0 && verified.TryGetValue(group.Key, out var answer) &&
                    QuizAllowed(group, provenDialogue: true))
                    group.Clue = group.Keys.IndexOf(answer);
        }
        catch (Exception)
        {
            // Missing or unsupported data leaves text clues and normal choices available.
        }
    }

    // Kept only on the current interaction's sheet. A reservation or a
    // redrawn popup is never proof that the game rejected an answer.
    private sealed class Attempt(Group group, int selected, int rejected, long sent)
    {
        internal readonly Group Group = group;
        internal readonly int Selected = selected;
        internal readonly int Rejected = rejected;
        internal readonly long Sent = sent;
        internal int WrongRow = -1;
        internal bool Wrong => WrongRow >= 0;
    }
    private Attempt? attempt;
    internal bool AwaitingFeedback => attempt != null;
    internal void ClearAttempt() => attempt = null;
    internal bool IsReopened(string[] names, string prompt) =>
        attempt is { Wrong: true, Group: var group } && (prompt.Length == 0 || prompt == group.Question) &&
        names.Length > 0 && names.All(group.Labels.Contains);

    // A scene may close on the wrong reply. Carry only that rejection to
    // the same actor in this run, never the permission to submit a menu.
    internal sealed record Rejection(string Key, string[] Labels, int Answer, int Rejected, int WrongRow, long Sent);
    internal Rejection? Rejected => attempt is { Wrong: true } a
        ? new(a.Group.Key, a.Group.Labels.ToArray(), a.Selected, a.Rejected, a.WrongRow, a.Sent) : null;

    internal void Restore(Rejection wrong, long now)
    {
        if (now - wrong.Sent is < 0 or > 35000 || groups.Find(g => g.Key == wrong.Key) is not { } group ||
            !QuizAllowed(group) || !group.Labels.SequenceEqual(wrong.Labels) ||
            !group.Feedback.ContainsValue(wrong.WrongRow)) return;
        attempt = new(group, wrong.Answer, wrong.Rejected, wrong.Sent) { WrongRow = wrong.WrongRow };
        submitted.Add((group.Row, 0));
    }

    internal void Sent(Reply? reply, long now)
    {
        var last = attempt;
        attempt = null;
        if (reply is not { Answer: >= 0 } answer ||
            groups.Find(g => g.Row == answer.Question) is not { } group ||
            !QuizAllowed(group) || group.Feedback.Count == 0 || answer.Answer >= group.Labels.Count) return;
        var rejected = pending is { } p && p.Row == group.Row && p.Selected == answer.Answer ? p.Tried :
            last is { Wrong: true } && last.Group == group ? last.Rejected | 1 << last.Selected : 0;
        attempt = new(group, answer.Answer, rejected, now);
    }

    internal void Feedback(string first, string second, long now)
    {
        if (attempt is not { } prior) return;
        if (now - prior.Sent is < 0 or > 35000) { ClearAttempt(); return; }
#if JOURNAL
        var alreadyWrong = prior.Wrong;
#endif
        if (prior.Group.Feedback.TryGetValue(first, out var row) ||
            prior.Group.Feedback.TryGetValue(second, out row)) prior.WrongRow = row;
        else if (first.Contains("答对了") || second.Contains("答对了") ||
            first.Contains("回答正确") || second.Contains("回答正确")) ClearAttempt();
#if JOURNAL
        if (!alreadyWrong && prior.Wrong) WayJournal.Note("已确认错答", $"题库选项 {prior.Selected + 1}", true);
        else if (attempt == null) WayJournal.Note("已确认答对", $"题库选项 {prior.Selected + 1}");
#endif
    }

    internal int Retry(string[] names, string prompt, int preference, int adjacent, long now, uint disabled, out Reply? reply)
    {
        reply = null;
        if (attempt is not { Wrong: true } previous || now - previous.Sent is < 0 or > 35000 ||
            preference is not (1 or 2) || names.Length is < 1 or > 16) return -1;
        var group = previous.Group;
        if (adjacent >= 0 && adjacent != group.Row && adjacent != previous.WrongRow + 1 ||
            prompt.Length != 0 && prompt != group.Question ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            groups.Any(g => g != group && (g.Row == adjacent || g.Labels.Count == names.Length &&
                (prompt.Length == 0 || g.Question == prompt) && names.All(g.Labels.Contains)))) return -1;

        // Every untried answer must still be present and enabled. Only
        // confirmed wrong answers may disappear, be disabled or stay visible.
        var rejected = previous.Rejected | 1 << previous.Selected;
        if (!names.All(group.Labels.Contains)) return -1;
        var pick = -1;
        for (var i = 0; i < group.Labels.Count; i++)
        {
            if ((rejected & (1 << i)) != 0) continue;
            var label = group.Labels[i];
            var at = Array.IndexOf(names, label);
            if (at < 0 || (disabled & (1u << at)) != 0) return -1;
            if (ExitReply(label) || label.Contains("再想想") || label.Contains("再考虑")) continue;
            if (pick < 0 || i == group.Clue || preference == 2 && pick != group.Clue) pick = i;
        }
        if (pick < 0) return -1;
        reply = new(group.Row, group.Row + group.Labels.Count + 1, pick,
            System.Numerics.BitOperations.PopCount((uint)rejected), pick == group.Clue);
        return Array.IndexOf(names, group.Labels[pick]);
    }
}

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
// transition. The index belongs to one quest interaction, never a menu.
internal sealed class QuestDialogue
{
    private readonly record struct Line(int Number, string Actor, string Body);
    private readonly List<Line?> rows = [];
    private readonly Dictionary<string, int> index = new(StringComparer.Ordinal);
    private int previous = -1;

    internal static bool AwaitNext(bool afterTalk, bool occupied, long elapsed) =>
        elapsed >= 0 && elapsed <= (afterTalk ? occupied ? 35000 : 12000 : 2800);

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
        rows[current] = new Line(number, actor, text);
        if (!index.TryAdd(text, current)) index[text] = -1;
    }

    private static bool Matches(Line line, string actor, string body) =>
        actor.Length != 0 && (line.Actor == "" || line.Actor == actor) && line.Body == body;

    internal bool Follows(string first, string second, bool close, bool occupied, bool conflict)
    {
        if (previous < 0 || previous + 1 >= rows.Count || conflict || !close || !occupied ||
            rows[previous] is not { } from || rows[previous + 1] is not { } to ||
            (to.Number - from.Number) is < 0 or > 1) return false;
        return Matches(to, first, second) || Matches(to, second, first);
    }

    internal bool UniqueLine(string first, string second) =>
        Locate(first, second) >= 0 || Locate(second, first) >= 0;

    internal void Observed(string first, string second)
    {
        if (Follows(first, second, true, true, false)) { previous++; return; }
        previous = -1;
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

    internal void Break() => previous = -1;
}

// Group by contiguous rows. Q1 may be reused and the A suffix is not an answer index.
internal sealed class QuestAnswers
{
    private readonly List<(int Row, string Question, List<string> Labels)> groups = [];
    private int rows;
    private List<string>? current;

    internal void Read(string key, string text)
    {
        var parts = key.Split('_');
        var row = rows++;
        var token = parts.Length >= 6 && key.StartsWith("TEXT_", StringComparison.Ordinal) &&
            int.TryParse(parts[^1], out _) && int.TryParse(parts[^2], out _) ? parts[^3] : "";
        var code = token.Length >= 2 && uint.TryParse(token.AsSpan(1), out _) ? token[0] : '\0';
        if (code == 'A' && current != null)
        {
            current.Add(text);
            return;
        }
        current = null;
        if (code == 'Q' && (text is "如何作答？" or "要说什么？" or "要说些什么？" or "怎么回答？" ||
            text.StartsWith("要对", StringComparison.Ordinal) &&
            (text.EndsWith("说什么？", StringComparison.Ordinal) || text.EndsWith("说些什么？", StringComparison.Ordinal))))
            groups.Add((row, text, current = []));
    }

    private static readonly string[] Restricted =
    [
        "金币", "点券", "报酬", "奖励", "支付", "购买", "交付", "交出", "消耗", "买下", "交换",
        "前往", "出发", "传送", "乘坐", "渡船", "进入副本", "参加", "放弃", "取消", "结束任务",
        "退出", "返回", "不再", "稍后", "算了", "离开", "挑战", "开战", "派遣", "交易", "出售",
    ];

    // Map the player's preference back to an actual enabled row. Only a
    // complete, unique group from this quest is evidence for a story reply.
    internal int Match(string[] values, string question, int preference, int? questionRow = null)
    {
        if (preference is < 0 or > 2 || values.Length is < 1 or > 16 || preference == 0 && values.Length != 1 ||
            values.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 256 || Restricted.Any(v.Contains)) ||
            values.Distinct(StringComparer.Ordinal).Count() != values.Length) return -1;
        var found = -1;
        foreach (var group in groups)
        {
            var labels = group.Labels;
            if (labels.Count != values.Length || question.Length > 0 && question != group.Question ||
                !values.All(labels.Contains)) continue;
            // An identical group elsewhere in this quest is still ambiguous.
            if (found >= 0 || questionRow.HasValue && questionRow.Value != group.Row) return -1;
            found = Array.IndexOf(values, preference == 2 ? labels[^1] : labels[0]);
        }
        return found;
    }
}

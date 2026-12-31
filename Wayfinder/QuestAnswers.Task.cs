namespace Wayfinder;

internal sealed partial class QuestAnswers
{
    // Only the quest driver uses this history. It lives on this interaction's
    // sheet. A redraw, time alone, or an unrelated prompt cannot authorize a retry.
    private sealed record Turn(int Row, string Prompt, string[] Labels, int Tried, int Selected, long At)
    {
        internal bool Dialogue;
    }
    private Turn? turn;
    private Turn? pending;

    internal void TaskSent(Reply? reply, long now)
    {
        Sent(reply, now);
        turn = reply is { } r && pending is { } p && p.Row == r.Question && p.Selected == r.Answer
            ? p with { At = now } : null;
        pending = null;
    }

    internal void TaskPage(long now)
    {
        if (turn is { } t && now - t.At is >= 300 and <= 35000) t.Dialogue = true;
    }

    private static bool ExitReply(string text) => text is "取消" or "返回" or "离开" or "退出" or "算了" or
        "稍后" or "再想想" or "再考虑一下" or "再想一下" or "先不回答" or "暂不回答";

    private static bool UnsafeReply(string text) =>
        Sensitive(text) || Operation(text) || text.Contains("投给") || text.Contains("买入") ||
        text.Contains("售出") || text.Contains("缴纳") || text.Contains("上交") || text.Contains("扣除") ||
        text.Contains("转让") || text.Contains("舍弃") || text.Contains("废弃") || text.Contains("捐赠") ||
        text.Contains("扣费") || text.Contains("吉尔") || text.Contains("Gil", StringComparison.OrdinalIgnoreCase);

    internal int TaskChoice(string[] names, string prompt, int preference, uint disabled,
        QuestInteraction.Proof proof, int adjacent, bool textMenu, long now, out Reply? reply)
    {
        reply = null;
        pending = null;
        if (proof is QuestInteraction.Proof.None or QuestInteraction.Proof.Result ||
            preference is < 0 or > 2 || names.Length is < 1 or > 16 ||
            preference == 0 && names.Length != 1 || prompt.Length > 512 || UnsafeReply(prompt) ||
            names.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 256 || !ExitReply(v) && UnsafeReply(v)) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length) return -1;
        var anchor = proof == QuestInteraction.Proof.AdjacentQuestion ? adjacent : -1;
        if (textMenu && Retry(names, prompt, preference, anchor, now, disabled, out reply) is >= 0 and var retry &&
            reply is { } answer && attempt is { } old)
        {
            pending = new(answer.Question, old.Group.Question, old.Group.Labels.ToArray(),
                old.Rejected | 1 << old.Selected, answer.Answer, now);
            return retry;
        }
        if (IsReopened(names, prompt)) return -1;

        Group? group = null;
        var overlap = false;
        foreach (var g in groups)
        {
            if (g.Labels.Any(names.Contains)) overlap = true;
            if (g.Labels.Count is < 1 or > 16 || prompt.Length != 0 && prompt != g.Question ||
                !names.All(g.Labels.Contains) || g.Labels.Count != names.Length && turn?.Row != g.Row) continue;
            if (group != null || anchor >= 0 && anchor != g.Row || UnsafeReply(g.Question)) return -1;
            group = g;
        }

        // An unindexed list needs a verified event and actual dialogue heading.
        // Do not reinterpret an incomplete script match as a new list.
        if (group == null && (!textMenu || overlap ||
            !(QuestInteraction.CanReply(false, proof) || proof == QuestInteraction.Proof.AcceptanceStory) ||
            !StoryPrompt(prompt) && !CodeWord(prompt) &&
            !(proof == QuestInteraction.Proof.Cinematic && prompt.Length == 0))) return -1;
        if (group == null && names.Any(v => v.Any(char.IsDigit))) return -1;
        if (group != null)
        {
            if (group == current) FinishQuestion(group);
            if (group.Clue < 0 && group.Labels.Count == 3 && QuizAllowed(group, true)) CheckBranches();
        }
        var labels = group?.Labels.ToArray() ??
            (turn is { Row: < 0 } prior && prior.Prompt == prompt && names.All(prior.Labels.Contains)
                ? prior.Labels : names.Order(StringComparer.Ordinal).ToArray());
        var question = group?.Question ?? prompt;
        var row = group?.Row ?? (HashCode.Combine(question, string.Join('\0', labels)) | int.MinValue);
        var tried = 0;
        if (turn is { } t && t.Row == row)
        {
            if (!textMenu || now - t.At is < 600 or > 35000 || question != t.Prompt ||
                !labels.SequenceEqual(t.Labels)) return -1;
            var previous = Array.IndexOf(names, labels[t.Selected]);
            if (!t.Dialogue && previous >= 0 && (disabled & (1u << previous)) == 0) return -1;
            tried = t.Tried | 1 << t.Selected;
        }
        var pick = -1;
        var clue = group?.Clue ?? -1;
        for (var i = 0; i < labels.Length; i++)
        {
            var index = group != null || labels.Length != names.Length ? i : Array.IndexOf(labels, names[i]);
            var at = Array.IndexOf(names, labels[index]);
            if ((tried & (1 << index)) != 0 || ExitReply(labels[index])) continue;
            if (at < 0) return -1;
            if ((disabled & (1u << at)) != 0) continue;
            if (pick < 0 || index == clue || preference == 2 && pick != clue) pick = index;
        }
        if (pick < 0) return -1;
        pending = new(row, question, labels, tried, pick, now);
        reply = new(row, group == null ? -1 : row + labels.Length + 1, pick,
            System.Numerics.BitOperations.PopCount((uint)tried), pick == group?.Clue);
        return Array.IndexOf(names, labels[pick]);
    }
}

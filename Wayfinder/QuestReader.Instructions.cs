using System.Text.RegularExpressions;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    internal static string? TodoText(Quest row, int slot, Func<string, ExcelSheet<RawRow>> script) =>
        ReadInstruction(row, slot, script, null);

    // Resolve only an actor macro bound to this listener and slot. All other
    // macros could name a required item, extra action or condition.
    private static string? ReadInstruction(Quest row, int slot, Func<string, ExcelSheet<RawRow>> script,
        Func<uint, string?>? actorName)
    {
        if (slot < 0 || slot >= row.TodoParams.Count) return null;
        try
        {
            var label = $"TEXT_{row.Id}_TODO_{slot:00}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return null;
            string? text = null;
            foreach (var line in lines)
            {
                if (!line.ReadStringColumn(0).ToString().Equals(label, StringComparison.OrdinalIgnoreCase)) continue;
                var body = line.ReadStringColumn(1);
                if (text != null || body.IsEmpty || body.PayloadCount > 32) return null;
                text = "";
                foreach (var p in body.AsSpan())
                {
                    if (p.Type == ReadOnlySePayloadType.Text) text += p.ToString();
                    else
                    {
                        if (actorName == null) return null;
                        var npc = SheetCell(p, "ENpcResident", out var id);
                        if (!npc && !SheetCell(p, "EObj", out id) && !SheetCell(p, "EObjName", out id))
                            return null;
                        if (id is < 1000000 or >= 3000000 || npc != (id < 2000000) ||
                            actorName(id) is not { Length: > 0 } title) return null;
                        text += title;
                    }
                    if (text.Length > 256) return null;
                }
            }
            return text;
        }
        catch (Exception) { return null; }
    }

    // Match a complete clause, never a name embedded inside another objective.
    // A listener supplies the type of action. Text cannot create a new target.
    internal static bool MentionsAction(string? text, string? actor, GoalKind kind)
    {
        if (text is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(actor)) return false;
        text = text.Trim().TrimEnd('。');
        if (text.StartsWith("再次", StringComparison.Ordinal)) text = text[2..];
        if (kind is GoalKind.Talk or GoalKind.TurnIn)
        {
            if (text.Length > actor.Length + 1 && text[0] is '和' or '与' or '同' &&
                text.AsSpan(1).StartsWith(actor, StringComparison.Ordinal) &&
                text[(1 + actor.Length)..] is "交谈" or "对话" or "谈话" or "谈一谈" or "交谈一下" or "说话")
                return true;
            return text == "向" + actor + "报告" || text == "向" + actor + "汇报" ||
                text == "向" + actor + "询问情况" || text == "向" + actor + "打听消息" ||
                text == "询问" + actor || text == "拜访" + actor;
        }
        if (kind != GoalKind.Interact || text.Length <= actor.Length || !text.EndsWith(actor, StringComparison.Ordinal))
            return false;
        return text[..^actor.Length] is "调查" or "检查" or "查看" or "搜查" or "寻找" or "搜寻" or "回收" or
            "拾取" or "捡起" or "收集" or "仔细调查" or "仔细检查" or "仔细查看" or "确认" or "探查";
    }

    // Only current, ordinary NPC and scene-object listeners can participate.
    // Qty and marker links decide whether every target or one target is required.
    internal static Site[] WithInstructions(Quest row, byte sequence, Site[] sites,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npc, Func<uint, string?> scenery)
    {
        if (sequence is 0 or 255 || sites.Length is < 2 or > 8 ||
            sites.Any(s => s.Kind is not (GoalKind.Talk or GoalKind.Interact) || s.EventItemId != 0 ||
                s.RewardItemId != 0 || s.Drop != null || s.Emote != null || s.Territory == 0 ||
                s.Position == default || !Valid(s.Position) || s.Confidence < 80 ||
                (s.Kind == GoalKind.Talk) != (s.BaseId is >= 1000000 and < 2000000) ||
                s.BaseId is < 1000000 or >= 3000000) ||
            sites.Select(s => s.BaseId).Distinct().Count() != sites.Length) return sites;

        Dictionary<uint, int> links = [];
        for (var slot = 0; slot < row.TodoParams.Count; slot++)
        {
            var todo = row.TodoParams[slot];
            if (todo.ToDoCompleteSeq != sequence) continue;
            var linked = false;
            foreach (var link in todo.ToDoLocation)
            {
                if (link.RowId == 0) continue;
                linked = true;
                if (!links.TryAdd(link.RowId, slot)) return sites;
            }
            if (!linked) return sites;
        }
        if (links.Count != sites.Length || sites.Any(s => !links.ContainsKey(s.LevelId))) return sites;
        HashSet<uint> actors = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ActorDespawnSeq == 255 || l.Listener == 0) continue;
            var actor = l.Listener;
            var match = Array.FindIndex(sites, s => s.BaseId == actor);
            if (match < 0 || l.QuestUInt8A != 1 || l.ActorDespawnSeq != links[sites[match].LevelId] ||
                l.ItemBool || l.BehaviorBool || l.AcceptBool || l.QualifiedBool || l.ConditionType != 0 ||
                l.ConditionValue != 0 || l.Behavior != 0 || !actors.Add(l.Listener)) return sites;
        }
        if (actors.Count != sites.Length) return sites;
        string? ActorName(Site s) => s.Kind == GoalKind.Talk ? npc(s.BaseId) : scenery(s.BaseId);
        var slots = links.Values.Distinct().ToArray();
        if (slots.Length == sites.Length)
        {
            // Separate active TODOs constitute independent objectives even if
            // some are interactions and others conversations. Slot order is not an itinerary.
            if (sites.All(s => s.AllRequired)) return sites;
            foreach (var site in sites)
            {
                var slot = links[site.LevelId];
                if (row.TodoParams[slot].ToDoQty > 1) return sites;
                var title = ActorName(site);
                var line = ReadInstruction(row, slot, script, id => id == site.BaseId ? title : null);
                if (!MentionsAction(line, title, site.Kind)) return sites;
            }
            return sites.Select(s => s with { AllRequired = true, Alternatives = false,
                Reason = "本阶段各条目独立标明对象和操作" }).ToArray();
        }
        if (slots.Length != 1) return sites;
        var index = slots[0];
        var names = sites.ToDictionary(s => s.BaseId, ActorName);
        var text = ReadInstruction(row, index, script, id => names.GetValueOrDefault(id));
        return BindInstructions(text, sites, row.TodoParams[index].ToDoQty, s => names[s.BaseId]) ?? sites;
    }

    // Replace complete actor names with local tokens before splitting on Chinese
    // conjunctions. Names such as 后勤官 or 先遣队员 must not create extra steps.
    internal static Site[]? BindInstructions(string? text, Site[] sites, int quantity, Func<Site, string?> name)
    {
        const char first = '\uE100';
        if (text is not { Length: > 0 and <= 256 } || text.Any(c => c is >= first and <= '\uE107') ||
            sites.Length is < 2 or > 8 || quantity != 0 && quantity != 1 && quantity != sites.Length) return null;
        var names = sites.Select(name).ToArray();
        if (names.Any(string.IsNullOrWhiteSpace) || names.Distinct().Count() != sites.Length) return null;
        var input = text.Trim().TrimEnd('。');
        foreach (var i in Enumerable.Range(0, names.Length).OrderByDescending(i => names[i]!.Length))
        {
            var actor = names[i]!;
            var at = input.IndexOf(actor, StringComparison.Ordinal);
            if (at < 0 || input.IndexOf(actor, at + actor.Length, StringComparison.Ordinal) >= 0) return null;
            input = input[..at] + (char)(first + i) + input[(at + actor.Length)..];
        }

        bool Take(string prefix)
        {
            if (!input.StartsWith(prefix, StringComparison.Ordinal)) return false;
            input = input[prefix.Length..];
            return true;
        }
        var ordered = Take("依次") || Take("按顺序");
        var firstStep = Take("首先") || Take("先");
        var either = Take("任选其一") || Take("任选");
        if (!Take("分别")) Take("逐一");
        var phases = Regex.Split(input, @"(?:完成后|之后|后)[，；]?(?:然后|随后|接着|再)?|[，；]?(?:然后|随后|接着|再(?!次))");
        if (phases.Length > sites.Length || firstStep && phases.Length < 2) return null;
        byte step = 1;
        var order = new byte[sites.Length];
        var any = false;
        var all = false;
        foreach (var phase in phases)
        {
            // A shared verb ("调查甲或乙") and separate verbs
            // ("调查甲并与乙交谈") both have to consume the entire clause.
            var pieces = Regex.Split(phase, @"(，?并且|，?并|，?或者|，?或|、|，|；)");
            bool Match(string clause, bool shared)
            {
                var positions = clause.Where(c => c is >= first and <= '\uE107').ToArray();
                if (positions.Length == 0 || !shared && positions.Length > 1) return false;
                var start = clause.IndexOf(positions[0]);
                var subject = clause[start..(clause.IndexOf(positions[^1]) + 1)];
                var kind = sites[positions[0] - first].Kind;
                if (!MentionsAction(clause, subject, kind)) return false;
                for (var k = 1; k < positions.Length; k++)
                {
                    var join = clause[(clause.IndexOf(positions[k - 1]) + 1)..clause.IndexOf(positions[k])];
                    if (join is "或" or "或者") any = true;
                    else if (join is "、" or "及" or "和" or "与" or "以及") all = true;
                    else return false;
                    if (sites[positions[k] - first].Kind != kind) return false;
                }
                foreach (var position in positions)
                {
                    order[position - first] = step;
                    if (ordered) ++step;
                }
                return true;
            }
            if (!Match(phase, true))
            {
                for (var k = 0; k < pieces.Length; k++)
                {
                    if (k % 2 == 0)
                    {
                        if (!Match(pieces[k], false)) return null;
                    }
                    else if (pieces[k].Contains('或')) any = true;
                    else all = true;
                }
            }
            if (!ordered) ++step;
        }
        if (order.Contains((byte)0) || any && all) return null;
        var alternatives = either || any;
        if (alternatives && (ordered || phases.Length > 1 || quantity > 1) || !alternatives && quantity == 1)
            return null;
        var sequential = ordered || phases.Length > 1;
        return sites.Select((s, i) => s with { AllRequired = !alternatives, Alternatives = alternatives,
            InstructionOrder = sequential ? order[i] : (byte)0,
            Reason = sequential ? $"根据任务要求，按顺序执行第 {order[i]} 步" :
                alternatives ? "本阶段列出的目标任选一处" : "本阶段要求分别完成各项目标" }).ToArray();
    }

    // Select has already applied validated markers and completion bits. Retain
    // later actions until local confirmed progress has also been applied. A
    // missing candidate alone must never satisfy a prerequisite.
    internal static Site[] OrderedSites(Site[] all, Site[] selected, Hints hints, ReadOnlySpan<byte> variables)
    {
        if (all.Length == 0 || all[0].InstructionOrder == 0 || selected.Length == 0) return selected;
        // Individual evidence outranks a count, including when a player has
        // completed the second objective before the first one.
        if (selected.All(s => s.ProgressVerified)) return selected;
        var complete = 0;
        if (hints.Counts is [var count] && count.Total == all.Length &&
            !(variables.Length == 6 && all.All(s => s.CompletionMask != 0)) &&
            all.All(s => !hints.Done.Contains(s.LevelId)) && selected.All(s => s.Confidence >= 80))
            complete = count.Completed;
        var prior = 0;
        List<Site> result = [];
        foreach (var phase in all.GroupBy(s => s.InstructionOrder).OrderBy(g => g.Key))
        {
            prior += phase.Count();
            if (prior <= complete) continue;
            foreach (var s in phase)
            {
                if (hints.Done.Contains(s.LevelId)) continue;
                var index = Array.FindIndex(selected, active => active.BaseId == s.BaseId);
                if (index >= 0) result.Add(selected[index]);
                else return result.ToArray();
            }
        }
        return result.ToArray();
    }
}

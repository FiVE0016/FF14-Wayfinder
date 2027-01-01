using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Wayfinder;

// Keep the sequence of windows, not their text. A closed Talk and an issuer
// who never responded both end up with Window == "无".
internal enum OfferObstacle { Unsent, Silent, TalkOnly, MissingRow, SelectionLost, Prompt, Busy, Conflict, Receipt }
internal enum OfferRemedy { None, OtherInstance, StepAside, SwitchRow }

internal sealed class OfferEvidence
{
    private bool talk, list, prompt;
    internal bool Denied { get; private set; }

    internal void Observe(OfferSession step)
    {
        talk |= step.Window == "Talk";
        list |= step.Window is "SelectIconString" or "SelectString";
        Denied = !step.Selected && !step.Submitted && step.Reason == OfferMenu.DisabledRow;
        prompt |= step.Window is "JournalAccept" or "接取剧情";
    }

    internal OfferObstacle Diagnose(OfferSession step, bool occupied, bool visibleList)
    {
        if (step.Submitted) return OfferObstacle.Receipt;
        if (step.Yielded) return OfferObstacle.Conflict;
        if (prompt) return OfferObstacle.Prompt;
        if (occupied && !(visibleList && list)) return OfferObstacle.Busy;
        if (step.Selected) return OfferObstacle.SelectionLost;
        if (list) return OfferObstacle.MissingRow;
        return talk ? OfferObstacle.TalkOnly : OfferObstacle.Silent;
    }

    internal static bool Rejected(OfferObstacle issue, bool marker, bool negativeList) =>
        issue == OfferObstacle.TalkOnly || issue == OfferObstacle.MissingRow && negativeList ||
        issue == OfferObstacle.Busy && !marker;

    internal static OfferRemedy Choose(OfferObstacle issue, bool alternate, bool canMove, int otherScore, int stepScore)
    {
        if (issue == OfferObstacle.SelectionLost) return OfferRemedy.SwitchRow;
        if (issue is not (OfferObstacle.Silent or OfferObstacle.TalkOnly or OfferObstacle.Unsent or
            OfferObstacle.MissingRow)) return OfferRemedy.None;
        // Moving to another side cannot change a fully rendered menu.
        if (alternate && (!canMove || issue == OfferObstacle.MissingRow || otherScore >= stepScore))
            return OfferRemedy.OtherInstance;
        return canMove && issue != OfferObstacle.MissingRow ? OfferRemedy.StepAside : OfferRemedy.None;
    }

    internal static bool Eligible(CatalogQuest expected, CatalogQuest? current, ushort area) =>
        current is { CanOffer: true, Completed: false, Accepted: false } && current.Id == expected.Id &&
        area != 0 && current.Territory == area && current.Territory == expected.Territory &&
        current.Issuer != 0 && current.Issuer == expected.Issuer && current.IssuerLevel == expected.IssuerLevel;
}

// The callback index belongs to the displayed list. A popup can contain
// fewer entries (e.g. Cancel), or omit labels on icon rows.
internal sealed record OfferMenu(string Window, string[] Labels, uint Disabled, int Hash, string Source)
{
    internal const string DisabledRow = "任务行不可用";
    internal const string MissingTitle = "未匹配到任务标题";

    internal static string Title(string value)
    {
        var text = QuestInteraction.Normalize(value).AsSpan();
        while (!text.IsEmpty && (char.IsWhiteSpace(text[0]) || text[0] is >= '\uE000' and <= '\uF8FF'
                   or '\uFEFF' or '\u200B' or '\uFFFC'))
            text = text[1..];
        return text.TrimEnd('\u200B').ToString().TrimEnd();
    }

    internal int Match(string title, out string reason)
    {
        var key = Title(title);
        var found = -1;
        if (key.Length > 0)
            for (int i = 0; i < Labels.Length; i++)
            {
                if (Title(Labels[i]) != key) continue;
                if ((Disabled & (1u << i)) != 0) continue;
                if (found >= 0) { reason = "同名可选任务不唯一"; return -1; }
                found = i;
            }
        reason = found >= 0 ? "标题唯一匹配" :
            key.Length != 0 && Labels.Any(label => Title(label) == key) ? DisabledRow : MissingTitle;
        return found;
    }

    // Only persist verified game catalogue titles and known control labels.
    // Keep the order, missing rows and disabled states without copying arbitrary UI text.
    internal string Describe(CatalogQuest[] peers)
    {
        var rows = Labels.Select((label, index) =>
        {
            var key = Title(label);
            var item = peers.FirstOrDefault(row => Title(row.Name) == key);
            var value = item != null ? $"{item.Name}({item.Id})" :
                key is "交谈" or "取消" or "返回" or "离开" ? key : key.Length == 0 ? "未读取" : "其他";
            return $"{index + 1}{((Disabled & (1u << index)) == 0 ? "" : "禁用")}.{value}";
        });
        return $"{Source} {string.Join("、", rows)}";
    }
}

internal sealed unsafe partial class QuestInteraction
{
    internal bool OfferListVisible => Find("SelectIconString") != null || Find("SelectString") != null;

    internal bool BackOfferList()
    {
        if (ReadInput() != InputState.Clear || AcceptanceBlocker() != null || Find("CutSceneSelectString") != null)
            return false;
        var icon = Find("SelectIconString");
        var text = Find("SelectString");
        if ((icon == null) == (text == null)) return false;
        var unit = icon != null ? icon : text;
        return ReadyDialogue(unit) && Dismiss(unit, WindowExit.Back);
    }

    private static OfferMenu? ReadOfferList(AtkUnitBase* unit, bool icon, out string reason)
    {
        reason = "列表未就绪";
        if (!ReadyDialogue(unit)) return null;
        var popup = icon ? &((AddonSelectIconString*)unit)->PopupMenu.PopupMenu :
            &((AddonSelectString*)unit)->PopupMenu.PopupMenu;
        var list = popup->List;
        if (list == null) return null;
        var count = list->GetItemCount();
        if (count is < 1 or > 32) { reason = $"列表行数 {count}"; return null; }
        var labels = new string[count];
        var stamp = new HashCode();
        stamp.Add(unit->Id);
        uint disabled = 0;
        int drawn = 0, fromList = 0, fromPopup = 0;
        for (var i = 0; i < count; ++i)
        {
            var renderer = list->GetItemRenderer(i);
            var label = renderer != null && renderer->ListItemIndex == i ?
                NodeText(renderer->ButtonTextNode) : "";
            if (OfferMenu.Title(label).Length > 0) drawn++;
            else
            {
                var value = list->ItemRendererList == null ? null : list->GetItemLabel(i).Value;
                if (value != null) label = Normalize(MemoryHelper.ReadSeStringNullTerminated((nint)value).TextValue);
                if (OfferMenu.Title(label).Length > 0) fromList++;
                else if (popup->EntryCount == count && popup->EntryNames != null &&
                         popup->EntryNames[i].Value != null)
                {
                    label = Normalize(MemoryHelper.ReadSeStringNullTerminated((nint)popup->EntryNames[i].Value).TextValue);
                    if (label.Length > 0) fromPopup++;
                }
            }
            labels[i] = label;
            stamp.Add(label);
            if (list->GetItemDisabledState(i)) disabled |= 1u << i;
        }
        stamp.Add(disabled);
        reason = "";
        return new(unit->NameString, labels, disabled, stamp.ToHashCode(),
            $"列表{count}/弹窗{popup->EntryCount} 显示{drawn} 行{fromList} 备选{fromPopup}");
    }

    internal bool HasOfferChoice(string title)
    {
        var icon = Find("SelectIconString");
        var text = Find("SelectString");
        if ((icon == null) == (text == null) || Find("CutSceneSelectString") != null) return false;
        return ReadOfferList(icon != null ? icon : text, icon != null, out _)?.Match(title, out _) >= 0;
    }

    // The initial hand-in list can contain an ordinary conversation and several
    // other quests. Prefer the rendered row over the shorter popup backing array.
    internal static int DeliveryRow(OfferMenu menu, string title)
    {
        var key = OfferMenu.Title(title);
        if (key.Length == 0 || menu.Labels.Length is < 1 or > 32) return -1;
        int match = -1;
        for (int i = 0; i < menu.Labels.Length; ++i)
        {
            if (OfferMenu.Title(menu.Labels[i]) != key) continue;
            if (match >= 0 || (menu.Disabled & (1u << i)) != 0) return -1;
            match = i;
        }
        return match;
    }

    private static bool DeliveryHeading(AtkUnitBase* text)
    {
        if (text == null) return true;
        var heading = NodeText(text->GetTextNodeById(2));
        return !QuestAnswers.ScriptPrompt(heading) && !QuestAnswers.Operation(heading) && !QuestAnswers.Sensitive(heading);
    }

    private bool SubmitDeliveryRow(QuestEntry quest, Objective goal, AtkUnitBase* unit, bool icon,
        int choice, int fingerprint, long now)
    {
        var player = objects.LocalPlayer?.EntityId ?? 0;
        if (player == 0 || !Current(quest) || OtherQuest(quest.Id) || ReadInput() != InputState.Clear ||
            Find(icon ? "SelectIconString" : "SelectString") != unit || !DeliveryHeading(icon ? null : unit) ||
            !Nearby(goal, false, out _, out _) || ReadOfferList(unit, icon, out _) is not { } menu ||
            menu.Hash != fingerprint || DeliveryRow(menu, quest.Name) != choice) return false;
        var retry = retryDelivery is { } attempt && attempt.Player == player && attempt.Quest == quest.Id &&
            attempt.Stage == quest.Sequence && attempt.Npc == goal.DataId && attempt.Area == goal.Territory &&
            now - attempt.At is >= 0 and <= 120000;
        // A callback can consume the list without opening the next window.
        // Switch only on a fresh Begin and another independently verified list.
        retryDelivery = retry ? null : (player, quest.Id, quest.Sequence, goal.DataId, goal.Territory, now);
        string source;
        if (retry)
        {
            var list = icon ? ((AddonSelectIconString*)unit)->PopupMenu.PopupMenu.List :
                ((AddonSelectString*)unit)->PopupMenu.PopupMenu.List;
            list->DispatchItemEvent(choice, AtkEventType.ListItemClick);
            source = "重开后点击列表行";
        }
        else
        {
            AtkValue value = new() { Type = AtkValueType.Int, Int = choice };
            var result = unit->FireCallback(1, &value, true);
            source = $"菜单回调返回 {result}";
        }
        var detail = $"任务 {quest.Id} 阶段 {quest.Sequence} 交付人 {goal.DataId} {menu.Window} " +
            $"{menu.Source} 禁用 {menu.Disabled:X} 第 {choice + 1} 项 {source}，等待后续窗口";
        if (Diagnostics?.Invoke() != false) log.Information("[WAYFINDER] 交付菜单核验 {Detail}", detail);
#if JOURNAL
        WayJournal.Note("交付菜单核验", detail);
#endif
        return true;
    }

    private OfferAction ChooseOffer(OfferSession step, long now, AtkUnitBase* unit, bool icon)
    {
        var name = icon ? "SelectIconString" : "SelectString";
        var menu = ReadOfferList(unit, icon, out var reason);
        if (menu == null)
        {
            step.CheckMenu(null, reason, now);
            return step.Wait(reason, name);
        }
        var index = menu.Match(step.Quest.Name, out reason);
        step.CheckMenu(menu, reason, now);
        var detail = step.MenuSummary(menu);
        if (index < 0) return step.Wait(reason, name, detail);
        if (step.Selected) return step.Wait("已选择，等待接取窗", name, detail);
        if (!step.Ready("menu", menu.Hash, now))
            return step.Wait($"匹配第 {index + 1} 项，等待列表稳定", name, detail);
        // A multi-quest menu can precede the game's occupied/quest flags.
        // The session came from this issuer, the next window still has to
        // prove the title before an Accept callback is allowed.
        if (Find(name) != unit || ReadInput() != InputState.Clear ||
            ReadOfferList(unit, icon, out _) is not { } check ||
            check.Hash != menu.Hash || check.Match(step.Quest.Name, out _) != index)
            return step.Wait("提交前列表变化", name, detail);
        // Only a newly opened session can switch strategies. Never send both
        // a click and a callback to a list that may already be closing.
        var source = step.UseRowEvent ? "列表点击" : "菜单回调";
        step.Wait($"{source}第 {index + 1} 项", name, detail);
        step.Sent(OfferAction.Selected, menu.Hash, now);
        if (step.UseRowEvent)
        {
            var list = icon ? ((AddonSelectIconString*)unit)->PopupMenu.PopupMenu.List :
                ((AddonSelectString*)unit)->PopupMenu.PopupMenu.List;
            list->DispatchItemEvent(index, AtkEventType.ListItemClick);
        }
        else SubmitMenu(unit, null, index);
#if JOURNAL
        WayJournal.Note("接取菜单已提交", $"任务 {step.Quest.Id} 选项 {index + 1} {source}");
#endif
        return OfferAction.Selected;
    }
}

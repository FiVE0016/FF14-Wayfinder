using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using QuestRow = Lumina.Excel.Sheets.Quest;
using static Wayfinder.QuestRewards;

namespace Wayfinder;

internal sealed unsafe partial class QuestInteraction
{
    private static bool Optional(QuestRow row)
    {
        foreach (var item in row.OptionalItemReward) if (item.RowId != 0) return true;
        foreach (var quantity in row.OptionalItemCountReward) if (quantity != 0) return true;
        return false;
    }

    // Keep evidence on this one verified page only. No UI pointer survives a tick.
    internal sealed class RewardPage(uint quest, ushort window, uint job, Policy policy, Option[] options, View before)
    {
        internal readonly Option[] Options = options;
        internal View Before = before;
        internal int Slot = -1;
        internal int Selected = -1;
        internal int Observations;
        internal uint Tried;
        internal long Clicked, InputAt, Next;
        internal int Resubmits;
        internal bool Confirmed => Selected >= 0 && Observations >= 2;
        internal bool Matches(uint id, ushort win, uint currentJob, Policy mode) =>
            quest == id && window == win && currentJob != 0 && job == currentJob && policy == mode;

        internal void Click(int slot, View view, long now)
        {
            Before = view;
            Slot = slot;
            Tried |= 1u << slot;
            Clicked = now;
            Selected = -1;
            Observations = 0;
            InputAt = 0;
        }

        internal bool Inspect(View view, bool input)
        {
            var selected = -1;
            if (view.Enabled && BitOperations.PopCount(view.Checked) == 1)
                selected = BitOperations.TrailingZeroCount(view.Checked);
            else if (view.Enabled && view.Checked == 0 && (Slot >= 0 || input))
            {
                uint changes = 0;
                for (var i = 0; i < Options.Length; ++i)
                    if (Before.Slots[i] != view.Slots[i]) changes |= 1u << i;
                if (input && BitOperations.PopCount(changes) == 1)
                    selected = BitOperations.TrailingZeroCount(changes);
                else if (Slot >= 0 && (changes == 1u << Slot || !Before.Enabled || Before.Button != view.Button || Before.Panel != view.Panel))
                    selected = Slot;
            }
            if (selected < 0 || selected >= Options.Length || Options[selected].OwnedUnique)
                selected = -1;
            Observations = selected < 0 ? 0 : selected == Selected ? Observations + 1 : 1;
            Selected = selected;
            return Confirmed;
        }

        internal static bool RetrySubmit(long elapsed, bool ready, bool sameList, int attempts) =>
            ready && sameList && elapsed >= Math.Min(12000, 4500 + 1500 * Math.Min(attempts, 5));
    }

    private void RecordReward(QuestEntry quest, string message)
    {
        if (Diagnostics?.Invoke() != false)
            log.Information("[WAYFINDER] 任务 {Quest} 奖励 · {Detail}", quest.Id, message);
#if JOURNAL
        WayJournal.Note("任务奖励", $"任务 {quest.Id} {message}");
#endif
    }

    private DialogState? PrepareReward(AddonJournalResult* result, QuestEntry quest, Objective goal, long now)
    {
        if (Data == null || !ResultEvidence(result, quest, goal) ||
            Data.GetExcelSheet<QuestRow>().GetRowOrDefault(quest.Id) is not { } row ||
            row.Name.ToString() != quest.Name) return WaitForWindow(now, "正在复核当前交付任务。");
        if (!Optional(row)) return null;
        OptionalRewardOpen = true;
        var job = objects.LocalPlayer?.ClassJob.RowId ?? 0;
        var window = result->AtkUnitBase.Id;
        var policy = RewardPreference?.Invoke() ?? Policy.Smart;
        if (job == 0 || window == 0 || result->CompleteButton == null || result->CompleteButton->OwnerNode == null ||
            Canvas(result) == null || !ReadyDialogue((AtkUnitBase*)result))
            return WaitForWindow(now, "等待游戏加载奖励选项。", true);
        var page = rewardChoice;
        if (page == null || !page.Matches(quest.Id, window, job, policy) || !SameList(result, page.Options))
        {
            if (completeSent && now - submitted < 4500) return DialogState.Waiting;
            if (!ReadOptions(result, row, Data, job, out var options, out var reason))
                return WaitForWindow(now, reason, true);
            page = rewardChoice = new(quest.Id, window, job, policy, options, Observe(result, options));
            var detail = string.Join("，", options.Select((o, i) =>
                $"第 {i + 1} 项 {o.Item}×{o.Amount} 售价 {o.Value} 装等 {o.ItemLevel} 可穿 {o.Wearable} 提升 {o.Upgrade} 已有唯一 {o.OwnedUnique}"));
            RecordReward(quest, $"偏好 {policy}，可点击 {page.Before.Clickable}，图标事件 {page.Before.Registered}，初始可提交 {page.Before.Enabled}，{detail}");
        }
        var view = Observe(result, page.Options);
        if (completeSent)
        {
            if (!RewardPage.RetrySubmit(now - submitted, view.Enabled, SameList(result, page.Options), page.Resubmits))
                return WaitForWindow(now, "已点完成，等待任务日志或奖励页变化。", true);
            // The same active quest and exact same optional list are still interactive.
            // Only release the result-page guard. The Request receipt is independent.
            completeSent = false;
            if (last is { Name: "JournalResult" }) last = null;
            page.Resubmits++;
            RecordReward(quest, $"提交后原奖励页仍可操作，重新核实第 {page.Resubmits} 次。");
            if (page.Resubmits % 2 == 0 && view.Checked == 0)
            {
                page.Slot = page.Selected = -1;
                page.Observations = 0;
                page.Before = view;
                page.Tried = 0;
            }
        }
        var manualInput = page.InputAt != 0 && Environment.TickCount64 - page.InputAt < 3000;
        if (page.Inspect(view, manualInput))
        {
            RecordReward(quest, $"复核第 {page.Selected + 1} 项 {page.Options[page.Selected].Item}，选中标记 {view.Checked}，准备提交。");
            return null;
        }
        if (page.Observations == 1)
            return WaitForWindow(now, "奖励状态已变化，正在核对选中项。", true);
        if (policy == Policy.Manual)
            return WaitForWindow(now, "请点击一项奖励，识别到选择后将自动完成任务。", true);
        if (now < page.Next) return DialogState.Waiting;
        if (page.Slot >= 0)
        {
            if (now - page.Clicked < 3500)
                return WaitForWindow(now, $"等待游戏确认第 {page.Slot + 1} 项奖励。", true);
            RecordReward(quest, $"第 {page.Slot + 1} 项未获选中反馈，按钮 {view.Enabled}，标记 {view.Checked}，面板变化 {view.Panel != page.Before.Panel}，重读清单。");
            page.Slot = -1;
            page.Before = view;
        }
        var index = Pick(page.Options, ~view.Clickable | page.Tried, policy);
        if (index < 0)
        {
            page.Next = now + 3000;
            page.Tried = 0;
            return WaitForWindow(now, "当前奖励暂时不可选，稍后重新核对可用项。", true);
        }
        var option = page.Options[index];
        if (!Select(result, page.Options, index)) return WaitForWindow(now, "奖励选项正在更新，稍后重试。", true);
        page.Click(index, view, now);
        changed = submitted = now;
        Status = $"已请求选择第 {index + 1} 项奖励，{Reason(policy, option)}。";
        RecordReward(quest, $"{Status} 物品 {option.Item}×{option.Amount}，等待游戏确认。");
        return DialogState.Progress;
    }
}

using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using MountRow = Lumina.Excel.Sheets.Mount;

namespace Wayfinder;

public sealed partial class Plugin
{
    private (uint Id, string Name)[] mounts = [];
    private uint mountOwner;
    private long refreshMounts;
    private string mountFilter = "";
    private static readonly string[] FieldRotationsList = ["自动选择", "WrathCombo", "Rotation Solver Reborn"];

    private readonly LocalToolkit.Styling.RecommendedPreset<Settings> recommended = new(
        new("跨区", c => c.CrossZones ? 1 : 0, (c, v) => c.CrossZones = v != 0, 1),
        new("水晶传送", c => c.Teleport ? 1 : 0, (c, v) => c.Teleport = v != 0, 1),
        new("允许支付路费", c => c.AutoPayFares ? 1 : 0, (c, v) => c.AutoPayFares = v != 0, 1),
        new("路线策略", c => c.Fare, (c, v) => c.Fare = v, 0, "费用"),
        new("渡船接续", c => c.FerryFallback ? 1 : 0, (c, v) => c.FerryFallback = v != 0, 1),
        new("允许骑乘", c => c.Mount ? 1 : 0, (c, v) => c.Mount = v != 0, 1),
        new("允许飞行", c => c.Flight ? 1 : 0, (c, v) => c.Flight = v != 0, 1),
        new("优先飞行", c => c.PreferFlight ? 1 : 0, (c, v) => c.PreferFlight = v != 0, 1),
        new("过场自动处理", c => c.AutoHandleScenes ? 1 : 0, (c, v) => c.AutoHandleScenes = v != 0, 1),
        new("系列任务接续", c => c.ContinueChain ? 1 : 0, (c, v) => c.ContinueChain = v != 0, 1),
        new("接取后立即开始", c => c.StartOnAccept ? 1 : 0, (c, v) => c.StartOnAccept = v != 0, 1),
        new("接取时快速跳过", c => c.SkipOnAccept ? 1 : 0, (c, v) => c.SkipOnAccept = v != 0, 1),
        new("接取时自动推进", c => c.AdvanceOnAccept ? 1 : 0, (c, v) => c.AdvanceOnAccept = v != 0, 1),
        new("日常自动翻页", c => c.FreeAdvance ? 1 : 0, (c, v) => c.FreeAdvance = v != 0, 1),
        new("日常自动选择", c => c.FreeChoices ? 1 : 0, (c, v) => c.FreeChoices = v != 0, 1),
        new("阅读速度", c => c.ReadingSpeed, (c, v) => c.ReadingSpeed = v, 6, "字/秒"),
        new("自动推进对话", c => c.Advance ? 1 : 0, (c, v) => c.Advance = v != 0, 1),
        new("跳过对白", c => c.SkipDialogue ? 1 : 0, (c, v) => c.SkipDialogue = v != 0, 1),
        new("跳过动画", c => c.SkipCutscenes ? 1 : 0, (c, v) => c.SkipCutscenes = v != 0, 1),
        new("自动选择选项", c => c.SelectOptions ? 1 : 0, (c, v) => c.SelectOptions = v != 0, 1),
        new("回复偏好", c => c.AnswerStyle, (c, v) => c.AnswerStyle = v, 1, "回答"),
        new("自动交付", c => c.HandIn ? 1 : 0, (c, v) => c.HandIn = v != 0, 1));

    private int? readingSpeedDraft;
    private bool readingSpeedActive;
    private int LiveReadingSpeed => readingSpeedDraft ?? options.ReadingSpeed;

    private void CommitReadingSpeed()
    {
        if (readingSpeedDraft is not { } speed) return;
        readingSpeedDraft = null;
        if (speed == options.ReadingSpeed) return;
        // This is the one setting that may also be edited during an active quest.
        var updated = options.Copy();
        updated.ReadingSpeed = speed;
        Persist(updated);
    }

    private void SettingsPage(float em)
    {
        // Reading speed applies to the current page and can be edited without
        // changing any permissions or resetting the running interaction.
        var speed = LiveReadingSpeed;
        ImGui.SetNextItemWidth(em * 9);
        if (ImGui.SliderInt("自动翻页阅读速度", ref speed, QuestInteraction.MinReadingSpeed,
            QuestInteraction.MaxReadingSpeed, "%d 字/秒", ImGuiSliderFlags.AlwaysClamp))
            readingSpeedDraft = speed;
        readingSpeedActive = ImGui.IsItemActive();
        if (readingSpeedDraft != null && ImGui.IsKeyPressed(ImGuiKey.Escape, false)) readingSpeedDraft = null;
        if (!readingSpeedActive) CommitReadingSpeed();
        Help("默认每秒 8 字。日常对话、接取剧情和任务对白共用这个速度。按当前页正文计时，标点算字，名字、空白和换行不计。调整后当前页立即生效，不影响快速跳过和过场自动播放。");
        if (ImGui.GetContentRegionAvail().X >= 30 * em)
            ImGui.SameLine(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - 7 * em);
        (colorEditor ??= new()).Draw(options.UiColors, 0, SaveUiColors);
        ImGui.TextWrapped($"按当前速度，20 字约需 {QuestInteraction.ReadingTime(20, LiveReadingSpeed) / 1000.0:0.#} 秒，" +
            $"40 字约需 {QuestInteraction.ReadingTime(40, LiveReadingSpeed) / 1000.0:0.#} 秒。");
        if (Executing) ImGui.TextColored(Warning, "任务执行中，停止后可调整其他设置。");
        if (saveIssue.Length != 0) ImGui.TextColored(Warning, saveIssue);
        ImGui.BeginDisabled(Executing);
        try
        {
            recommended.Draw(options, change =>
            {
                var next = options.Copy();
                change(next);
                Save(next);
                return ReferenceEquals(options, next);
            }, "包含付费路线、自动接取后执行、剧情跳过和自动选择。应用后可用 /wf stop 停止任务。");
            var columns = ImGui.GetContentRegionAvail().X >= 39 * em;
            if (columns && ImGui.BeginTable("##preferences", 2, ImGuiTableFlags.SizingStretchSame |
                ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.PadOuterX))
            {
                try
                {
                    ImGui.TableNextColumn();
                    DialogueSettings(em);
                    ImGui.TableNextColumn();
                    TravelSettings();
                }
                finally { ImGui.EndTable(); }
            }
            else if (!columns)
            {
                DialogueSettings(em);
                TravelSettings();
            }
        }
        finally { ImGui.EndDisabled(); }
    }

    // Appearance edits do not change the running quest or dialogue state.
    private void SaveUiColors(Dictionary<string, uint> colors)
    {
        var updated = options.Copy();
        updated.UiColors = new(colors);
        Persist(updated);
    }

    private static readonly string[] RewardPolicies = ["智能选择", "金币优先", "装备优先", "最高售价", "手动选择"];
    private static readonly string[] AnswerStyles = ["仅唯一选项", "优先剧本首项", "优先剧本末项"];

    // Keep intermediate values out of Settings. SavePluginConfig waits for disk I/O.
    private string? deliveryPriceDraft;
    private bool drewDeliveryPrice;

    private void DeliveryPriceField(float em)
    {
        drewDeliveryPrice = true;
        var text = deliveryPriceDraft ?? options.DeliveryPriceCap.ToString(CultureInfo.InvariantCulture);
        ImGui.SetNextItemWidth(em * 13);
        if (ImGui.InputText("每件最高价（金币）", ref text, 32,
            ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.AutoSelectAll))
            deliveryPriceDraft = text;
        if (deliveryPriceDraft == null) return;
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false)) deliveryPriceDraft = null;
        else if (!ImGui.IsItemActive() || ImGui.IsKeyPressed(ImGuiKey.Enter, false) ||
                 ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false))
            CommitDeliveryPrice();
    }

    private void CommitDeliveryPrice()
    {
        var text = deliveryPriceDraft;
        deliveryPriceDraft = null;
        if (Executing || string.IsNullOrEmpty(text)) return;
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > 999_999_999)
        {
            saveIssue = "每件最高价须为 0 至 999999999 的整数，已保留原价。";
            return;
        }
        if (options.DeliveryPriceCap == value && (value != 0 || !options.AutoBuyDelivery)) return;
        var fresh = options.Copy();
        fresh.DeliveryPriceCap = (int)value;
        if (value == 0) fresh.AutoBuyDelivery = false;
        Save(fresh);
    }

    private void DialogueSettings(float em)
    {
        void Toggle(string name, bool value, Action<Settings, bool> apply, string help)
        {
            if (Switch(name, ref value))
            {
                var fresh = options.Copy();
                apply(fresh, value);
                Save(fresh);
            }
            Help(help);
        }
        Section("日常对话（未执行任务时）");
        Toggle("自动对话翻页", options.FreeAdvance, static (s,v) => s.FreeAdvance = v,
            "手动与 NPC 交谈时按对白长度翻页，CG 中由游戏自行播放。不会主动找人、接取任务或跳过动画。输入 /wf stop 可停止这一次对话。");
        Toggle("自动选择对话选项", options.FreeChoices, static (s,v) => s.FreeChoices = v,
            "独立于翻页。仅自动回答剧情问题，沿用回复偏好。没有剧本时按屏幕顺序选择。不会操作商店、交通、付款和确认窗口。");
        Toggle("自动处理副本解锁菜单", options.AutoUnlockDuties, static (s,v) => s.AutoUnlockDuties = v,
            "主动与解锁 NPC 或终端交互后，按菜单顺序选择可用且尚未解锁的副本。游戏确认后才继续下一项。不会排本。普通对白翻页和剧情回答由上方两项控制，/wf stop 可停止。");
        Section("任务对话与剧情");
        ImGui.BeginDisabled(Executing || acceptance.Active);
        Toggle("暂时跳过发光武器任务", options.SkipWeaponQuests, static (s,v) => s.SkipWeaponQuests = v,
            "跳过古武、黄道、元灵、义军、曼德维尔和幻境武器制作与强化。保留任务与进度，可查看或仅带路。关闭后恢复自动执行。");
        ImGui.EndDisabled();
        Toggle("执行期间自动关闭无关窗口", options.CloseTaskWindows, static (s,v) => s.CloseTaskWindows = v,
            "清理挡路的游戏菜单、无关对话、交易和旧确认框。当前任务的接取、交付、答题与交通窗口仍按原流程处理。");
        ImGui.TextWrapped("手动处理剧情、交付或行程后，会自动核对任务再继续。批量执行遇到多次尝试仍做不了的任务，会暂放并做下一项。");
        Toggle("过场或界面隐藏时自动处理", options.AutoHandleScenes, static (s,v) => s.AutoHandleScenes = v,
            "主动执行时可从正在播放的过场开始。缺少事件编号也按下方选项处理。界面隐藏时接续可见对白，恢复后重新核对进度。");
        ImGui.TextWrapped(StopHelp);
        Toggle("接取任务后立刻开始做接取的任务", options.StartOnAccept, static (s,v) => s.StartOnAccept = v,
            "默认开启。待命时确认新接到一项普通任务，接取剧情结束后自动选中它并连续执行，沿用当前传送和费用设置。手动接取也生效，输入 /wf stop 可停止。");
        Toggle("完成后自动接取并继续同系列任务", options.ContinueChain, static (s,v) => s.ContinueChain = v,
            "默认开启。交付后按章节、前置和实际可接条件确认下一环，按需跨区前往发放人。批量执行时优先续做同系列，结束后返回原列表。");
        ImGui.BeginDisabled(!options.ContinueChain);
        Toggle("待命时手动交付也接续同系列任务", options.FollowManualHandIns, static (s,v) => s.FollowManualHandIns = v,
            "默认开启。即使窗口隐藏，也跟进当前角色刚刚交付的普通任务。登录前的完成记录、主动停止、仅带路和单步执行不会触发。");
        ImGui.EndDisabled();
        Toggle("接取任务后自动跳过一切", options.SkipOnAccept, static (s,v) => s.SkipOnAccept = v,
            "开启时优先按下方的对话、跳过动画和选项设置处理接取剧情。关闭后可单独使用正常翻页。");
        Toggle("自动进行接取阶段的剧情", options.AdvanceOnAccept, static (s,v) => s.AdvanceOnAccept = v,
            "默认开启。关闭接取时跳过后，按每页字数留出阅读时间，正常播放动画，选项沿用下方回复偏好。两项都关闭则自行翻页。");
        Toggle("自动进行对话", options.Advance, static (s,v) => s.Advance = v,
            "执行任务时，按每页字数和上方阅读速度翻页。关闭后仍会与目标互动。想自己翻页，请同时关闭快速跳过。");
        Toggle("自动跳过所有对话", options.SkipDialogue, static (s,v) => s.SkipDialogue = v,
            "快速翻过当前任务的普通对白，CG 中的对白交给游戏播放。开启后优先于正常节奏，不代选选项、奖励或确认付款。");
        Toggle("自动跳过所有动画 CG", options.SkipCutscenes, static (s,v) => s.SkipCutscenes = v,
            "包含首次观看的剧情。只跳过当前任务中游戏允许跳过的片段，不可跳过时等待自然播放。不会处理已有的跳过窗口。");
        Toggle("自动选择选项", options.SelectOptions, static (s,v) => s.SelectOptions = v,
            "选择唯一同名任务或已核对的剧情回答。依据线索、回复偏好和本轮已尝试的选项作答。任务奖励另由自动交付设置控制。");
        ImGui.BeginDisabled(!options.SelectOptions && !options.FreeChoices);
        try
        {
            ImGui.SetNextItemWidth(em * 8.7f);
            if (ImGui.BeginCombo("回复偏好", AnswerStyles[options.AnswerStyle]))
            {
                try
                {
                    for (var i = 0; i < AnswerStyles.Length; ++i)
                    {
                        if (!ImGui.Selectable(AnswerStyles[i], options.AnswerStyle == i)) continue;
                        var fresh = options.Copy();
                        fresh.AnswerStyle = i;
                        Save(fresh);
                    }
                }
                finally { ImGui.EndCombo(); }
            }
            Help("日常对话和任务共用此偏好。仅唯一选项不会回答多选题。允许多项时，任务优先采用线索，其次按剧本或可见顺序选可用回答。同题经对白重问、已选项消失或禁用时，换用未试过的回答。");
        }
        finally { ImGui.EndDisabled(); }

        Section("野外战斗");
        Toggle("自动处理寻路途中遭遇的敌人", options.AutoEncounter, static (s,v) => s.AutoEncounter = v,
            "骑行或飞行中优先继续赶路。击杀后若仍在战斗，继续应战正在攻击自己的敌人。脱战后按最新任务进度恢复行程。");
        Toggle("自动完成野外战斗任务", options.AutoFieldCombat, static (s,v) => s.AutoFieldCombat = v,
            "接近任务要求的战斗地点，核实目标后攻击。仅带路不接管战斗。");
        ImGui.SetNextItemWidth(em * 14);
        if (ImGui.BeginCombo("野外战斗循环", FieldRotationsList[options.FieldRotationPreference]))
        {
            try
            {
                for (var i = 0; i < FieldRotationsList.Length; i++)
                {
                    if (!ImGui.Selectable(FieldRotationsList[i], i == options.FieldRotationPreference)) continue;
                    var fresh = options.Copy();
                    fresh.FieldRotationPreference = i;
                    Save(fresh);
                }
            }
            finally { ImGui.EndCombo(); }
        }
        Help("已开启的循环优先。两者都关闭时自动模式先试 WrathCombo，再试 Rotation Solver Reborn（RSR）。指定模式只借用所选循环。两者都无法使用时尝试普通攻击和基础单体技能。");
        if (fight != null && fieldRotation != null) ImGui.TextWrapped(fieldRotation.Status);
        Toggle("战斗结束后恢复原有循环设置", options.RestoreRotation, static (s,v) => s.RestoreRotation = v,
            "开启时脱战即交还循环。关闭时同一阶段连续交战最多保留 2 秒。停止执行、切换角色或失去有效目标时立即交还。");
        Section("交付与记录");
        Toggle("自动交付任务并选择奖励", options.HandIn, static (s,v) => s.HandIn = v,
            "自动交付任务道具。可选奖励按下方偏好处理，固定奖励直接领取。");
        ImGui.BeginDisabled(!options.HandIn);
        try
        {
            ImGui.SetNextItemWidth(em * 12);
            if (ImGui.BeginCombo("奖励偏好", RewardPolicies[options.RewardPreference]))
            {
                try
                {
                    for (var i = 0; i < RewardPolicies.Length; i++)
                    {
                        if (!ImGui.Selectable(RewardPolicies[i], i == options.RewardPreference)) continue;
                        var fresh = options.Copy();
                        fresh.RewardPreference = i;
                        Save(fresh);
                    }
                }
                finally { ImGui.EndCombo(); }
            }
            Help(options.RewardPreference switch
            {
                1 => "优先选择亚拉戈货币，没有货币时按智能选择处理。",
                2 => "优先当前职业及等级可用的装备，同类优先装等更高的装备。",
                3 => "比较每组奖励的商店出售单价乘以数量，不使用市场价格。",
                4 => "由你点击奖励。确认选中后自动点完成，随后继续任务。",
                _ => "优先当前职业可用且同部位装等更高的装备，其次是亚拉戈货币，再按商店出售总价选择。"
            });
        }
        finally { ImGui.EndDisabled(); }
        Section("任务物品采购");
        DeliveryPriceField(em);
        ImGui.BeginDisabled(!options.HandIn || options.DeliveryPriceCap <= 0);
        try
        {
            Toggle("自动购买缺少的交付品", options.AutoBuyDelivery, static (s,v) => s.AutoBuyDelivery = v,
                "仅连续执行。比较金币商店与各服市场，跨服购买后返回出发服。整组不超缺口，含税单价不超上限。交通费另计。");
            Toggle("包含其他大区", options.IncludeOtherDistricts, static (s,v) => s.IncludeOtherDistricts = v,
                "开启后也比较其他国服大区可跨界前往的服务器。关闭后只比较出发服所在大区。");
        }
        finally { ImGui.EndDisabled(); }
        ImGui.TextWrapped(!options.HandIn ? "请先开启自动交付。" :
            options.DeliveryPriceCap <= 0 ? "默认关闭。先设置单价上限，再开启自动采购。填 0 关闭。" :
            "用 Universalis 查询挂牌，到场复核含税价。跨服往返优先由 SPARROW 带到主城大水晶，探路者备用。交通费另计。超限暂放，保留任务进度。");
        Section("插件协作");
        Toggle("自动恢复热键栏和界面输入", options.RecoverHudInput, static (s,v) => s.RecoverHudInput = v,
            "默认开启，待命时也会检查。仅在原本可用的热键栏和多处常驻界面一起被锁、事件结束且连续 8 秒确认没有其他窗口占用后，尝试解除一层残留阻塞。关掉后清除本次观察记录。");
        Toggle("记录步骤诊断", options.Diagnostics, static (s,v) => s.Diagnostics = v,
            "记录任务编号、步骤、交互和等待原因。不写入角色名、完整对白和账号。");
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Quiet);
        try { ImGui.TextWrapped("仅带路时不处理剧情。接取时跳过剧情和接取后连续执行可分别开启。"); }
        finally { ImGui.PopStyleColor(); }
    }

    private string MountLabel()
    {
        if (options.MountId == 0) return options.UseRoulette ? "随机坐骑" : "跟随导航设置";
        return data.GetExcelSheet<MountRow>().GetRowOrDefault(options.MountId)?.Singular.ToString()
            ?? $"坐骑 #{options.MountId}";
    }

    private void MountPicker()
    {
        ImGui.SetNextItemWidth(Math.Min(ImGui.GetFontSize() * 14, ImGui.GetContentRegionAvail().X - ImGui.GetFontSize() * 4.8f));
        if (ImGui.BeginCombo("坐骑", MountLabel(), ImGuiComboFlags.HeightLarge))
        {
            try
            {
                var now = Environment.TickCount64;
                if (owner != mountOwner || now >= refreshMounts)
                {
                    refreshMounts = now + 5000;
                    mountOwner = owner;
                    mounts = owner == 0 ? [] : data.GetExcelSheet<MountRow>()
                        .Where(m => m.RowId > 0 && RideController.Unlocked(m.RowId))
                        .Select(m => (Id: m.RowId, Name: m.Singular.ToString()))
                        .Where(m => !string.IsNullOrWhiteSpace(m.Name))
                        .OrderBy(m => m.Name, StringComparer.CurrentCulture).ThenBy(m => m.Id).ToArray();
                }
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##mountFilter", "坐骑名称或编号", ref mountFilter, 80);
                void Pick(string label, uint id, bool roulette)
                {
                    if (!ImGui.Selectable(label, options.MountId == id && options.UseRoulette == roulette)) return;
                    var updated = options.Copy();
                    updated.MountId = id;
                    updated.UseRoulette = roulette;
                    Save(updated);
                    mountFilter = "";
                }
                Pick("跟随导航设置", 0, false);
                Pick("随机坐骑", 0, true);
                ImGui.Separator();
                int matches = 0;
                foreach (var (id, name) in mounts)
                {
                    if (!name.Contains(mountFilter, StringComparison.OrdinalIgnoreCase) &&
                        !id.ToString().Contains(mountFilter)) continue;
                    Pick($"{name}    #{id}", id, false);
                    matches++;
                }
                if (matches == 0) ImGui.TextDisabled("没有匹配的已解锁坐骑。");
            }
            finally { ImGui.EndCombo(); }
        }
        Help("仅影响 WAYFINDER 发起的骑乘。可搜索当前角色已解锁坐骑。跟随导航设置时，SPARROW 行程使用随机坐骑。换角后如未解锁指定坐骑，本次使用随机坐骑。");
    }
}

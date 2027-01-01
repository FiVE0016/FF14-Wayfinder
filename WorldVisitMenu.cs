using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Text.Evaluator;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace LocalToolkit;

internal enum WorldVisitMenuState { Waiting, Submitted, Complete, Blocked }

// Short-lived ownership of the dialogs opened by one crystal interaction.
// Framework thread only. No cached native pointers and no retries on a lost UI.
internal sealed unsafe partial class WorldVisitMenu(IGameGui gui, IObjectTable objects, IPlayerState player,
    IClientState client, ICondition flags, IDataManager data, ISeStringEvaluator evaluator, HashSet<string> knownWorlds)
{
    private enum Phase { Idle, Crystal, List, Confirm, Observe, Finished, Failed }
    private Phase phase;
    private readonly CrystalOpening opening = new();
    private uint homeCrystal, origin, destination;
    private ulong character, instance;
    private string name = "", option = "";
    private int tab = -1, count;
    private uint scanned;
    private long since, next, stableSince, leftQueue;
    private bool queued;
    private (int Tab, int Index, int Rows, int Flags, int Digest)? candidate;
    private uint parentId, listId;
    internal string Trace { get; private set; } = "";
    internal string Status { get; private set; } = "";
    internal bool Submitted => phase == Phase.Observe;

    internal void Reset()
    {
        phase = Phase.Idle;
        since = next = stableSince = leftQueue = 0;
        character = instance = 0;
        homeCrystal = origin = destination = scanned = 0;
        parentId = listId = 0;
        name = option = Status = Trace = "";
        tab = -1;
        count = -1;
        queued = false;
        candidate = null;
    }

    internal static uint Territory(uint hub) => hub switch { 2 => 132, 8 => 129, 9 => 130, _ => 0 };
    private IGameObject? FindHub(uint hub)
    {
        if (Territory(hub) == 0 || client.TerritoryType != Territory(hub)) return null;
        IGameObject? found = null;
        foreach (var obj in objects)
        {
            if (obj.ObjectKind != ObjectKind.Aetheryte || obj.BaseId != hub || obj.Address == 0 ||
                obj.GameObjectId is 0 or ulong.MaxValue or 0xE0000000 || !float.IsFinite(obj.Position.LengthSquared())) continue;
            if (found != null) return null;
            found = obj;
        }
        return found;
    }

    // The object table may not reach the far side of a city. Level supplies
    // an approach point only. Interaction still needs a live object and range check.
    private Dictionary<uint, Vector3>? hubPositions;

    internal static Dictionary<uint, Vector3> HubPositions(IEnumerable<Level> levels)
    {
        const byte aetheryte = 12;
        Dictionary<uint, Vector3> positions = [];
        HashSet<uint> seen = [];
        foreach (var row in levels)
        {
            if (row.Type != aetheryte) continue;
            var id = row.Object.RowId;
            var zone = Territory(id);
            if (zone == 0 || row.Territory.RowId != zone) continue;
            var point = new Vector3(row.X, row.Y, row.Z);
            if (!seen.Add(id) || !float.IsFinite(point.LengthSquared()) || point == default)
                positions.Remove(id);
            else positions.Add(id, point);
        }
        return positions;
    }

    internal bool TryHub(uint hub, out Vector3 position)
    {
        position = default;
        if (Territory(hub) == 0 || client.TerritoryType != Territory(hub)) return false;
        if (FindHub(hub) is { } target)
        {
            position = target.Position;
            return true;
        }
        return TryHubPoint(hub, out position);
    }

    // Cross-zone approach may use the verified Level row, never a marker
    // height. The live object in the selected territory is still mandatory.
    internal bool TryHubPoint(uint hub, out Vector3 position)
    {
        hubPositions ??= HubPositions(data.GetExcelSheet<Level>());
        return hubPositions.TryGetValue(hub, out position);
    }

    internal bool InRange(uint hub) => FindHub(hub) is { } found && InRange(found);

    internal static bool Near(Vector3 offset, float radius)
    {
        var reach = 8f + radius;
        return float.IsFinite(offset.LengthSquared()) && radius is >= 0 and < 50 &&
            offset.X * offset.X + offset.Z * offset.Z <= reach * reach;
    }

    private bool InRange(IGameObject obj)
    {
        if (!obj.IsTargetable || objects.LocalPlayer is not { Address: not 0 } actor ||
            EventFramework.MemberFunctionPointers.CheckInteractRange == null) return false;
        var events = EventFramework.Instance();
        var source = (NativeObject*)actor.Address;
        var target = (NativeObject*)obj.Address;
        return events != null && target->GetIsTargetable() && target->GetGameObjectId().Id == obj.GameObjectId &&
            Near(obj.Position - actor.Position, source->GetRadius(true) + target->GetRadius(true)) &&
            events->CheckInteractRange(source, target, 1, false);
    }

    private bool Changing => flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
        flags[ConditionFlag.LoggingOut] || !client.IsLoggedIn;
    private bool Unsafe => Changing || client.IsPvP || flags[ConditionFlag.BoundByDuty] ||
        flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95] ||
        flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] ||
        flags[ConditionFlag.Mounted] || flags[ConditionFlag.RidingPillion] || flags[ConditionFlag.InFlight] ||
        flags[ConditionFlag.Mounting] || flags[ConditionFlag.Mounting71] || flags[ConditionFlag.MountOrOrnamentTransition] ||
        flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] || flags[ConditionFlag.WatchingCutscene] ||
        flags[ConditionFlag.WatchingCutscene78] || flags[ConditionFlag.OccupiedInCutSceneEvent] ||
        gui.GameUiHidden || objects.LocalPlayer is not { IsDead: false, IsCasting: false };

    private AtkUnitBase* Visible(string title, int index = 1)
    {
        var unit = gui.GetAddonByName(title, index);
        return unit.IsNull || !unit.IsVisible || unit.Name != title ? null : (AtkUnitBase*)unit.Address;
    }
    private static bool Ready(AtkUnitBase* unit) => unit != null && unit->IsReady && unit->RootNode != null &&
        unit->UiFlagsHideCount == 0 && unit->Alpha != 0;
    private bool Other => Visible("Talk") != null || Visible("SelectOk") != null ||
        Visible("SelectIconString") != null || Visible("Request") != null || Visible("ContentsFinderConfirm") != null;

    internal bool Begin(uint hub, uint target, long now, CrystalPage page = CrystalPage.None)
    {
        if (phase is Phase.Crystal or Phase.List or Phase.Confirm or Phase.Observe) return false;
        Reset();
        var reuse = page is CrystalPage.Root or CrystalPage.WorldList;
        if (Unsafe || !reuse && (flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.OccupiedInQuestEvent]) || player.ContentId == 0 || player.CurrentWorld.RowId == 0 ||
            target == player.CurrentWorld.RowId || target is 0 or > ushort.MaxValue)
            return Refuse("当前角色、目标世界或交互状态不允许跨服。");
        var agent = AgentWorldTravel.Instance();
        var parent = Visible("SelectString");
        var list = Visible("WorldTravelSelect");
        if (agent == null || agent->IsInQueue || Other || Visible("SelectYesno") != null ||
            !reuse && parent != null || page == CrystalPage.Root && !Ready(parent) ||
            (page == CrystalPage.WorldList ? !Ready(list) : list != null))
            return Refuse("已有排队或交互窗口，未接管。");
        var crystal = FindHub(hub);
        if (crystal == null || !(reuse ? AtOpenCrystal(crystal) : InRange(crystal)))
            return Refuse("未找到指定主城大水晶或尚未进入交互范围。");
        if (data.GetExcelSheet<World>().GetRowOrDefault(target) is not { } row || row.DataCenter.RowId == 0)
            return Refuse("所选世界记录无效，未交互。");
        name = row.Name.ToString().Trim();
        option = data.GetExcelSheet<RawRow>(name: "transport/Aetheryte").GetRow(3).ReadStringColumn(1).ToString().Trim();
        var system = TargetSystem.Instance();
        if (name.Length == 0 || option.Length == 0 || system == null ||
            TargetSystem.MemberFunctionPointers.InteractWithObject == null)
            return Refuse("无法核实本地跨界菜单或交互入口。");
        homeCrystal = hub;
        character = player.ContentId;
        origin = player.CurrentWorld.RowId;
        destination = target;
        instance = crystal.GameObjectId;
        opening.Begin(instance, now, reuse);
        if (reuse)
        {
            parentId = parent == null ? 0u : parent->Id;
            listId = list != null ? list->Id : 0u;
            Transition(listId == 0 ? Phase.Crystal : Phase.List, now, "沿用已打开的大水晶菜单，核对跨服目标。");
        }
        else Transition(Phase.Crystal, now, opening.WaitingFor("跨服大水晶菜单"));
        return true;
    }

    private bool Refuse(string reason) { Block(reason); return false; }
    private WorldVisitMenuState Block(string reason)
    {
#if JOURNAL
        JourneyJournal.Note("跨服菜单核验失败", phase.ToString(), true);
#endif
        phase = Phase.Failed;
        Status = reason;
        return WorldVisitMenuState.Blocked;
    }
    private void Transition(Phase to, long now, string reason)
    {
        phase = to;
#if JOURNAL
        JourneyJournal.Note("跨服菜单", to switch
        {
            Phase.Crystal => "核对大水晶入口", Phase.List => "核实服务器列表",
            Phase.Confirm => "核对目标与确认框", Phase.Observe => "等待排队或换服",
            _ => "等待菜单"
        });
#endif
        Status = reason;
        since = now;
        next = now + 320;
        candidate = null;
    }

    internal WorldVisitMenuState Poll(long now, long lastStateError = 0)
    {
        if (phase == Phase.Finished) return WorldVisitMenuState.Complete;
        if (phase == Phase.Observe) return Observe(now);
        if (phase is Phase.Idle or Phase.Failed) return WorldVisitMenuState.Blocked;
        if (now < next) return WorldVisitMenuState.Waiting;
        next = now + 130;
        if (now - since > (phase == Phase.List ? 20000 : phase == Phase.Crystal ? 15000 : 10000))
            return Block(phase == Phase.Crystal ? $"大水晶交互 {opening.Attempts} 次，未确认跨界入口。" : "跨服菜单等待超时，没有重复提交。");
        if (Unsafe || player.ContentId != character || player.CurrentWorld.RowId != origin ||
            FindHub(homeCrystal)?.GameObjectId != instance || Other) return Block("角色、世界、大水晶或交互状态已改变，保留手动操作。");
        var agent = AgentWorldTravel.Instance();
        if (agent == null || agent->IsInQueue) return Block("检测到已有跨服操作，未继续。");
        var crystal = Visible("SelectString");
        var list = Visible("WorldTravelSelect");
        var yes = Visible("SelectYesno");
        if (yes != null && phase != Phase.Confirm || list != null && phase == Phase.Crystal ||
            crystal != null && phase != Phase.Crystal && WindowConflict(parentId, crystal->Id) ||
            list != null && listId != 0 && WindowConflict(listId, list->Id))
            return Block("遇到非预期窗口，未点击。");
        if (phase == Phase.Crystal)
        {
            if (Visible("HousingSelectBlock") != null || Visible("TelepotTown") != null ||
                Visible("SelectString", 2) != null || parentId != 0 && (crystal == null || crystal->Id != parentId))
                return Block("大水晶菜单已改变，未继续。");
            var decision = opening.Poll(now, flags, objects, crystal != null, lastStateError);
            if (decision == CrystalOpening.Decision.Stop) return Block("跨服大水晶或窗口归属已改变，未接管菜单。");
            if (decision == CrystalOpening.Decision.Observe && Ready(crystal)) return Open((AddonSelectString*)crystal, now);
            Status = opening.WaitingFor("跨服大水晶菜单");
        }
        if (phase == Phase.List)
        {
            Trace = $"父菜单 {crystal != null}，原生列表 {list != null}，就绪 {Ready(list)}";
            // Some UI builds leave the crystal menu open under the world list.
            // Only the exact original parent is allowed; never click it again.
            if (Ready(list))
            {
                listId = list->Id;
                return Choose((AddonWorldTravelSelect*)list, now);
            }
            candidate = null;
        }
        if (phase == Phase.Confirm && Ready(yes)) return Confirm((AddonSelectYesno*)yes, agent, now);
        return WorldVisitMenuState.Waiting;
    }

    internal static int Unique(string sought, ReadOnlySpan<string> entries)
    {
        if (string.IsNullOrWhiteSpace(sought)) return -1;
        var index = -1;
        for (int i = 0; i < entries.Length; i++)
        {
            if (!string.Equals(entries[i]?.Trim(), sought.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (index >= 0) return -2;
            index = i;
        }
        return index;
    }

    private WorldVisitMenuState Open(AddonSelectString* dialog, long now)
    {
        var menu = &dialog->PopupMenu.PopupMenu;
        if (menu->List == null || menu->EntryNames == null || menu->EntryCount is < 1 or > 32)
            return WorldVisitMenuState.Waiting;
        var labels = new string[menu->EntryCount];
        for (int i = 0; i < labels.Length; i++)
        {
            if (menu->EntryNames[i].Value == null) return WorldVisitMenuState.Waiting;
            labels[i] = MemoryHelper.ReadSeStringNullTerminated((nint)menu->EntryNames[i].Value).TextValue;
        }
        var index = Unique(option, labels);
        if (index < 0 || index >= menu->List->GetItemCount() || menu->List->GetItemDisabledState(index))
            return Block("大水晶菜单内没有唯一可用的跨界传送选项。");
        AtkValue entry = new() { Type = AtkValueType.Int, Int = index };
        parentId = dialog->AtkUnitBase.Id;
        Transition(Phase.List, now, "已选择跨界传送，检查实际可访问世界。");
        dialog->AtkUnitBase.FireCallback(1, &entry, true);
#if JOURNAL
        JourneyJournal.Note("已选择跨界传送");
#endif
        return WorldVisitMenuState.Waiting;
    }

    internal static bool Enabled(int bits) => (bits & 1) != 0 && (bits & 4) == 0;

    internal static int RowLimit(int tabs, int strings, int numbers, int reported)
    {
        if (tabs is < 0 or > 16 || strings < tabs + 3 || numbers < tabs + 4 || reported < 0)
            return 0;
        var capacity = Math.Min(128, Math.Min(strings - tabs - 2, numbers - tabs - 3));
        // With no visual DC tabs the two fixed entries still precede the worlds.
        // A missing count may only be recovered from contiguous known names.
        return reported <= 2 ? capacity : Math.Min(capacity, reported - 2);
    }

    internal static bool WindowConflict(uint original, uint current) => current != 0 && original != current;

    private WorldVisitMenuState Choose(AddonWorldTravelSelect* list, long now)
    {
        var stage = AtkStage.Instance();
        if (stage == null) return WorldVisitMenuState.Waiting;
        var texts = stage->GetStringArrayData(StringArrayType.WorldTranslate);
        var values = stage->GetNumberArrayData(NumberArrayType.WorldTranslate);
        int tabs = list->TabCount;
        if (texts == null || values == null || texts->StringArray == null || values->IntArray == null ||
            values->Size <= 0)
        {
            Trace += $"，分组 {tabs}，数组未就绪";
            candidate = null;
            return WorldVisitMenuState.Waiting;
        }
        var raw = values->Span[0];
        var limit = RowLimit(tabs, texts->Size, values->Size, raw);
        int active = tabs <= 1 ? 0 : list->TabIndex;
        Trace += $"，分组 {active}/{tabs}，文本 {texts->Size}，数值 {values->Size}，报告 {raw}，上限 {limit}";
        if (limit == 0 || active < 0 || active >= Math.Max(1, tabs))
        {
            candidate = null;
            return WorldVisitMenuState.Waiting;
        }
        if (count >= 0 && tabs != count && scanned != 0)
            return Block("世界列表已变化，未继续。");
        if (tab != -1 && active != tab) return Block("世界列表分组已改变，交还手动操作。");
        int start = tabs + 2;
        var labels = new string[limit];
        int rows = 0;
        var digest = new HashCode();
        digest.Add(tabs);
        for (; rows < limit; rows++)
        {
            var text = texts->Span[start + rows];
            if (text.Value == null) break;
            var label = MemoryHelper.ReadSeStringNullTerminated((nint)text.Value).TextValue.Trim();
            if (label.Length == 0) break;
            if ((raw <= 2 || tabs == 0) && !knownWorlds.Contains(label)) break;
            labels[rows] = label;
            digest.Add(label, StringComparer.Ordinal);
        }
        int index = Unique(name, labels.AsSpan(0, rows));
        if (index == -2) return Block("世界列表中存在多个同名目标，未选择。");
        int bits = index < 0 ? 0 : values->Span[start + index + 1];
        Trace += $"，连续行 {rows}，匹配 {index}，标志 {bits}";
        if (rows == 0 || index < 0 && (raw <= 2 || tabs == 0 && rows < limit))
        {
            candidate = null;
            return WorldVisitMenuState.Waiting;
        }
        count = tabs;
        tab = active;
        var key = (active, index, rows, bits, digest.ToHashCode());
        if (key != candidate)
        {
            candidate = key;
            stableSince = now;
            return WorldVisitMenuState.Waiting;
        }
        if (now - stableSince < (tabs == 0 || raw <= 2 || rows < limit ? 850 : 250)) return WorldVisitMenuState.Waiting;
        if (index < 0)
        {
            // Search the real tabs. CN world rows can all point at the same
            // data center and still be split across distinct tab labels.
            scanned |= 1u << active;
            for (int i = 0; i < tabs; i++)
            {
                if ((scanned & (1u << i)) != 0) continue;
                if (AddonWorldTravelSelect.MemberFunctionPointers.SetTab == null || !list->SetTab(i))
                    return Block("无法切换服务器分组。");
                tab = i;
                candidate = null;
                next = now + 500;
                Status = $"正在检查服务器分组 {i + 1}/{tabs}。";
                return WorldVisitMenuState.Waiting;
            }
            return Block("本次跨界传送列表没有目标世界。");
        }
        if (bits == 0 && now - stableSince < 1800) return WorldVisitMenuState.Waiting;
        if (!Enabled(bits)) return Block("目标世界当前不可访问。");
        AtkValue* args = stackalloc AtkValue[2];
        args[0] = new() { Type = AtkValueType.Int, Int = 0 };
        args[1] = new() { Type = AtkValueType.Int, Int = index + 2 };
        Transition(Phase.Confirm, now, $"已选中{name}，核对目标编号和确认文本。");
        list->AtkUnitBase.FireCallback(2, args, true);
#if JOURNAL
        JourneyJournal.Note("已提交跨服目标");
#endif
        return WorldVisitMenuState.Waiting;
    }

    private static string Compact(string value) => string.Concat(value.Where(ch => !char.IsWhiteSpace(ch)));
    internal static bool Match(uint expected, uint actual, string target, string prompt, string first, string second)
    {
        if (expected == 0 || actual != expected || string.IsNullOrWhiteSpace(target) ||
            !prompt.Contains(target, StringComparison.Ordinal)) return false;
        var line = Compact(prompt);
        return line == Compact(first) || line == Compact(second);
    }

    private WorldVisitMenuState Confirm(AddonSelectYesno* yes, AgentWorldTravel* agent, long now)
    {
        if (yes->PromptText == null || yes->YesButton == null || !yes->YesButton->IsEnabled)
            return WorldVisitMenuState.Waiting;
        var button = yes->YesButton->OwnerNode;
        if (button == null || !button->AtkResNode.IsVisible()) return WorldVisitMenuState.Waiting;
        var ptr = (nint)yes->PromptText->OriginalTextPointer.Value;
        if (ptr == 0) return WorldVisitMenuState.Waiting;
        var text = MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue;
        if (string.IsNullOrWhiteSpace(text)) return WorldVisitMenuState.Waiting;
        SeStringParameter world = name;
        if (!Match(destination, agent->DestinationWorldId, name, text,
            evaluator.EvaluateFromAddon(12519, [world]).ToString(),
            evaluator.EvaluateFromAddon(12624, [world]).ToString()))
            return Block("确认窗口与所选世界编号或文本不符，未确认。");
        var e = button->AtkResNode.AtkEventManager.Event;
        for (int i = 0; e != null && i < 16; i++, e = e->NextEvent)
        {
            if (e->Listener != (AtkEventListener*)yes || e->State.EventType is not (AtkEventType.ButtonClick or AtkEventType.MouseClick))
                continue;
            Transition(Phase.Observe, now, $"已请求前往{name}，等待游戏确认。");
            yes->AtkUnitBase.ReceiveEvent(e->State.EventType, (int)e->Param, e, null);
#if JOURNAL
            JourneyJournal.Note("已提交跨服确认");
#endif
            return WorldVisitMenuState.Submitted;
        }
        return Block("未找到本次确认窗口的有效按钮。");
    }

    private WorldVisitMenuState Observe(long now)
    {
        if (now - since > 1800000) Status = "正在核实跨服排队与实际落点。";
        if (Changing || player.ContentId == 0 || objects.LocalPlayer == null)
            return WorldVisitMenuState.Submitted;
        if (character != player.ContentId) return Block("已切换角色，停止跟踪。");
        if (player.CurrentWorld.RowId == destination && !gui.GameUiHidden)
        {
            phase = Phase.Finished;
#if JOURNAL
            JourneyJournal.Note("跨服结果已核实");
#endif
            Status = $"游戏已确认抵达{name}。";
            return WorldVisitMenuState.Complete;
        }
        if (now < next) return WorldVisitMenuState.Submitted;
        next = now + 500;
        var agent = AgentWorldTravel.Instance();
        if (agent != null && agent->IsInQueue)
        {
            if (agent->DestinationWorldId != destination) return Block("游戏排队目标发生变化，已停止跟踪。");
            queued = true;
            leftQueue = 0;
            Status = agent->QueuePosition == 0 ? $"等待前往{name}。" : $"等待前往{name}，排队位置 {agent->QueuePosition}。";
        }
        else
        {
            if (leftQueue == 0) leftQueue = now;
            if (now - leftQueue > (queued ? 45000 : 30000))
                return Block("未确认跨服完成或排队已取消，未重复提交。");
        }
        return WorldVisitMenuState.Submitted;
    }
}

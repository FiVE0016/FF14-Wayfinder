using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Wayfinder;

public sealed partial class Plugin
{
    private TransportCatalog? transport;
    private readonly Dictionary<TicketRoute, long> unavailableStops = [];
    private long nextLocalTransport;
    private TicketTrip? ticketTrip;

    private sealed class TicketTrip(TicketRoute route, QuestEntry? quest, ulong progress, uint offer, long now)
    {
        internal readonly TicketRoute Leg = route;
        internal readonly QuestEntry? Quest = quest;
        internal readonly ulong Progress = progress;
        internal readonly uint Offer = offer;
        internal long Due, Deadline = now + 180_000, Click;
        internal uint? Balance;
        internal ulong Object;
        internal bool Submitted, InTransit;
        internal readonly QuestInteraction.TicketMenu Menu = new();
    }

    private bool CanBook(TicketRoute row, uint? gil, long now)
    {
        if (!row.Allowed(CurrentFares, gil) || unavailableStops.GetValueOrDefault(row) > now ||
            !options.CrossZones && row.To != zone || row.Quest != 0 && !reader.Completed(row.Quest)) return false;
        if (!row.Taxi) return true;
        return objects.LocalPlayer is { Level: >= 10 } && TaxiUnlocked(row.EndStand);
    }

    private static unsafe bool TaxiUnlocked(uint id)
    {
        var ui = UIState.Instance();
        return ui != null && id >= 0x120000 && id - 0x120000 < ui->UnlockedChocoboTaxiStands.Length * 8 &&
            ui->IsChocoboTaxiStandUnlocked(id);
    }

    private bool TryTicket(Objective goal, long now, bool offer, bool failedWalk = false, uint? directCost = null,
        bool verifiedWalk = false)
    {
        if (ride.InWater || ride.Flying || ride.Restricted || ride.Transition || nav.ManualMovement ||
            !CurrentFares.AllowFreeWarps && !CurrentFares.Tickets || dialog.RecoveryWindow || dialog.InEvent ||
            crystals.ConfirmPending || identity.ContentId == 0 || !options.CrossZones && goal.Territory != zone ||
            goal.Territory == zone && !failedWalk && now < nextLocalTransport) return false;
        transport ??= new(data.GetExcelSheet<TerritoryType>(), data.GetExcelSheet<ENpcBase>(),
            data.GetExcelSheet<ChocoboTaxiStand>(), data.GetExcelSheet<Warp>());
        fieldGates ??= new(data.GetExcelSheet<TerritoryType>());
        if (!transport.Ready || goal.Territory != zone && !fieldGates.Load(path => data.GetFile(path)?.Data))
        {
            Note("正在核对本地交通站点、票价和中转出口。");
            return true;
        }
        uint? gil = TravelGil();
        var gates = goal.Territory != zone ? fieldGates.Available(now).ToArray() : [];
        var edges = gates.Select(g => new TransportPolicy.Step(g.From, g.To, g.Approach, g.Landing, 0, 8, Gate: g.Id))
            .Concat(transport.Routes.Where(x => (goal.Territory != zone || x.From == zone && x.To == zone) &&
                        CanBook(x, gil, now))
                .Select(x => new TransportPolicy.Step(x.From, x.To, x.Source, x.Arrival, x.Cost,
                    x.Taxi ? x.Minutes * 60 + 12 : 15, x)));
        var route = TransportPolicy.Plan(edges, zone, position, goal.Territory, goal.Position, options.Strategy, failedWalk);
        if (goal.Territory == zone) nextLocalTransport = now + 5000;
        if (route == null || route.Price > 0 && (gil == null || route.Price > gil) ||
            directCost is { } price && route.Price >= price) return false;
        if (route.First.Ticket is not { } leg)
        {
            // A gate can be the first leg of a multi-stop boat/taxi route.
            // Only pure walks may defer to SPARROW's verified first gate.
            if (verifiedWalk && !route.UsesTicket) return false;
            var exit = gates.First(g => g.Id == route.First.Gate && g.From == zone).Gate;
            var walk = new GateTrip(identity.ContentId, goal, exit, now);
            if (offer) { mapGate = walk; mapWait = now; } else passage = walk;
            Note($"先经免费地图出口 {zone} → {exit.To}，再核对下一段交通。");
            return true;
        }
        var item = offer ? null : selected;
        var stamp = item == null ? 0 : reader.ReadProgress(item);
        if (offer ? seeking == null : item == null || !run.Current(item, stamp)) return false;
        ticketTrip = new(leg, item, stamp, offer ? seeking!.Id : 0, now);
        passage = null;
        if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
        Note($"{(leg.Taxi ? "驿站" : "区域交通")} · 前往{leg.Destination}，本段 {leg.Cost} 金币，抵达后复核。");
        return true;
    }

    private bool EndTicket(TicketTrip trip, long now, bool arrived, string reason)
    {
        if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
#if JOURNAL
        if (options.Diagnostics) WayJournal.Note("交通站点反馈", arrived ? "已核实落点" :
            trip.Submitted ? "提交后未确认落点" : trip.Click != 0 ? "交互后未提交" : "交互前结束", !arrived);
#endif
        ticketTrip = null;
        if (!arrived)
        {
            unavailableStops[trip.Leg] = now + 120_000;
            Recover(reason, uncertain: trip.Submitted && trip.Leg.Cost != 0);
        }
        else
        {
            nextLocalTransport = now + 15_000;
            if (trip.Offer != 0) { triedTransport = false; mapWait = mapTick = now; ride.Reset(); }
            else ReplanFromHere(now);
            Note(reason);
        }
        return true;
    }

    private unsafe bool UpdateTransport(long now)
    {
        if (transport is { Ready: false } && Executing && !flags[ConditionFlag.BetweenAreas] &&
            !flags[ConditionFlag.BetweenAreas51]) transport.Load(path => data.GetFile(path)?.Data);
        if (ticketTrip is not { } trip || now < trip.Due) return ticketTrip != null;
        trip.Due = now + 160;
        var row = trip.Leg;
        bool Fail(string why) => EndTicket(trip, now, false, why);
        if (!Executing || now > trip.Deadline || recovery.Pending) return Fail("站点行程超时或任务已切换，重新规划。");
        if (flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] || InMovie ||
            flags[ConditionFlag.UsingChocoboTaxi] || gui.GameUiHidden)
        {
            if (trip.Click > 0 && (flags[ConditionFlag.UsingChocoboTaxi] || flags[ConditionFlag.BetweenAreas] ||
                flags[ConditionFlag.BetweenAreas51]))
            {
                trip.InTransit = true;
                if (!trip.Submitted)
                {
                    trip.Submitted = true;
                    trip.Deadline = now + (row.Taxi ? row.Minutes * 60_000 + 90_000 : 45_000);
                }
            }
            return true;
        }
        if (identity.ContentId == 0 || identity.ContentId != ExecutionOwner ||
            objects.LocalPlayer is not { IsDead: false, Address: not 0 } me || client.TerritoryType is 0 or > ushort.MaxValue)
            return true;
        zone = (ushort)client.TerritoryType;
        position = me.Position;
        if (trip.Click != 0 && zone == row.To && Vector3.DistanceSquared(position, row.Arrival) <
            (row.Taxi ? 80 * 80 : 20 * 20) && (row.From != row.To || trip.InTransit ||
            Vector3.DistanceSquared(position, row.Source) > 100))
            return EndTicket(trip, now, true, $"已确认到达{row.Destination}，从实际落点继续。");
        if (trip.InTransit)
        {
            if (trip.Menu.LandedAt == 0) trip.Menu.LandedAt = now;
            if (now - trip.Menu.LandedAt < 4000) return true;
            return Fail("站点落地与原行程不符，按实际位置重新规划。");
        }
        if (zone != row.From || flags[ConditionFlag.InCombat] || nav.ManualMovement ||
            (trip.Quest != null ? !run.Current(trip.Quest, trip.Progress) || reader.ReadProgress(trip.Quest) != trip.Progress :
                seeking?.Id != trip.Offer || reader.Completed(trip.Offer)))
            return Fail("原任务、地图或行动状态改变，重新核对交通。");
        if (trip.Submitted || me.IsCasting || ride.Transition) return true;
        if (!ReadyAfterStop(now) || dialog.ReadInput() != QuestInteraction.InputState.Clear) return true;
        var gil = TravelGil();
        if (!CanBook(row, gil, now) || trip.Click != 0 && gil != trip.Balance)
        {
            if (trip.Click != 0 && trip.Balance != gil) trip.Submitted = true;
            return Fail("站点、解锁、票价策略或余额已变化。");
        }
        if (trip.Click == 0)
        {
            if (dialog.InEvent || dialog.RecoveryWindow || crystals.ConfirmPending || ride.Flying || ride.InWater ||
                ride.Restricted) return Fail("已有交互或交通条件发生变化。");
            var npc = objects.Where(o => o.ObjectKind == ObjectKind.EventNpc && o.BaseId == row.Actor &&
                o.GameObjectId is not (0 or 0xE0000000 or ulong.MaxValue) && o.Address != 0 && o.IsTargetable &&
                Vector3.DistanceSquared(o.Position, row.Source) <= 36).MinBy(o => Vector3.DistanceSquared(o.Position, row.Source));
            var stop = npc?.Position ?? row.Source;
            float distance = Vector3.Distance(position, stop);
            var events = EventFramework.Instance();
            if (npc == null || distance > 8f || events == null || EventFramework.MemberFunctionPointers.CheckInteractRange == null ||
                !events->CheckInteractRange((NativeObject*)me.Address, (NativeObject*)npc.Address, 1, false))
            {
                if (npc == null && distance < 5) return Fail("站点人员当前不在场，改查其他路线。");
                var step = nav.Move(position, stop, 2, now, approach: true, adjust: distance < 4,
                    interaction: npc == null ? null : new WayNavigation.StandTarget(
                        WayNavigation.StandSite.Station, npc.GameObjectId, npc.BaseId));
                if (step == TravelState.Blocked) return Fail(nav.Status);
                Note(nav.Status);
                return true;
            }
            if (nav.Running || nav.GroundLeg) { nav.StopForInteraction(now); return true; }
            if (!nav.FreeForInteraction(now)) return true;
            if (ride.Mounted || ride.Pending)
            {
                if (ride.Dismount(now) == TravelState.Blocked) return Fail(ride.Status);
                return true;
            }
            var system = TargetSystem.Instance();
            if (system == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null ||
                ((NativeObject*)npc.Address)->GetGameObjectId().Id != npc.GameObjectId) return Fail("交通交互暂不可用。");
            trip.Object = npc.GameObjectId;
            trip.Click = now;
            trip.Deadline = now + 18_000;
            trip.Balance = gil;
            trip.Due = now + 500;
            system->InteractWithObject((NativeObject*)npc.Address, false);
#if JOURNAL
            if (options.Diagnostics) WayJournal.Note("交通站点交互已请求", $"距目标 {distance:F2} 米");
#endif
            return true;
        }
        if (!nav.FreeForInteraction(now) || objects.SearchById(trip.Object) is not { } actor ||
            actor.BaseId != row.Actor || Vector3.DistanceSquared(actor.Position, position) > 100)
            return true;
        var fw = EventFramework.Instance();
        if (fw == null) return true;
        var a = fw->EventState1.ObjectId.Id;
        var b = fw->EventState2.ObjectId.Id;
        var c = fw->SceneGameObjectId.Id;
        bool Foreign(ulong id) => id is not (0 or 0xE0000000 or ulong.MaxValue) && id != trip.Object &&
            objects.SearchById(id)?.ObjectKind is ObjectKind.EventNpc or ObjectKind.EventObj;
        if (Foreign(a) || Foreign(b) || Foreign(c)) return Fail("检测到其他交互，未接管其菜单。");
        if (dialog.TransportMenu(row, trip.Menu, now, actor.Name.TextValue,
            a == trip.Object || b == trip.Object || c == trip.Object, () =>
            {
                trip.Submitted = true;
                trip.Deadline = now + (row.Taxi ? row.Minutes * 60_000 + 90_000 : 45_000);
#if JOURNAL
                if (options.Diagnostics) WayJournal.Motion("提交交通确认", $"{(row.Taxi ? "驿站" : "区域交通")} {row.From} → {row.To}");
#endif
                Note($"已核实{row.Destination}和 {row.Cost} 金币报价，提交一次确认后等待实际落点。");
            })) trip.Due = now + 550;
        return true;
    }
}

internal sealed unsafe partial class QuestInteraction
{
    internal sealed class TicketMenu
    {
        internal bool Opened, Selected;
        internal long LandedAt, Asked;
        internal int LastPage;
        internal nint Window;
    }

    internal bool TransportMenu(TicketRoute row, TicketMenu state, long now, string actor, bool linked, System.Action confirm)
    {
        var question = Find("SelectYesno");
        var talk = Find("Talk");
        var icon = Find("SelectIconString");
        var text = Find("SelectString");
        if (Find("JournalAccept") != null || Find("JournalResult") != null || Find("Request") != null ||
            Find("CutSceneSelectString") != null || Find("Shop") != null ||
            (question != null ? 1 : 0) + (talk != null ? 1 : 0) + (icon != null ? 1 : 0) + (text != null ? 1 : 0) != 1)
            return false;
        if (question != null)
        {
            if (!ReadyDialogue(question)) return false;
            var box = (AddonSelectYesno*)question;
            if (box->PromptText == null || box->YesButton == null || !box->YesButton->IsEnabled ||
                box->YesButton->OwnerNode == null || !box->YesButton->OwnerNode->AtkResNode.IsVisible()) return false;
            var bytes = box->PromptText->NodeText.AsSpan();
            if (bytes.Length is < 1 or > 1024 || !row.MatchesQuestion(new ReadOnlySeStringSpan(bytes).ToString()) ||
                row.Taxi && !state.Selected) return false;
            if (state.Window == 0) { state.Window = (nint)question; state.Asked = now; return false; }
            if ((nint)question != state.Window || now - state.Asked < 750 || !linked && now - state.Asked > 4000) return false;
            confirm();
            question->FireCallbackInt(0);
            return true;
        }
        if (state.Window != 0 && !(state.Selected && row.Taxi && text != null)) return false;
        if (talk != null)
        {
            if (!ReadyDialogue(talk)) return false;
            var dialogue = (AddonTalk*)talk;
            if (!linked && NodeText(dialogue->AtkTextNode220) != Normalize(actor)) return false;
            var page = PageHash(dialogue);
            if (page == 0 || page == state.LastPage || !Advance(talk, page)) return false;
            state.LastPage = page;
            return true;
        }
        if (state.Selected && (!row.Taxi || text == null)) return false;
        var menu = icon != null ? icon : text;
        if (!ReadyDialogue(menu)) return false;
        var popup = icon != null ? &((AddonSelectIconString*)icon)->PopupMenu.PopupMenu :
            &((AddonSelectString*)text)->PopupMenu.PopupMenu;
        if (popup->List == null || popup->EntryNames == null || popup->EntryCount is < 1 or > 32 ||
            popup->List->GetItemCount() != popup->EntryCount) return false;
        var labels = new string[popup->EntryCount];
        for (int i = 0; i < labels.Length; ++i)
        {
            if (popup->EntryNames[i].Value == null) return false;
            labels[i] = MemoryHelper.ReadSeStringNullTerminated((nint)popup->EntryNames[i].Value).TextValue;
        }
        if (state.Selected)
        {
            // Some CN transport events ask via SelectString rather than
            // SelectYesno. Match the full quote, never the yes label alone.
            var node = text->GetTextNodeById(2);
            if (node == null) return false;
            var bytes = node->NodeText.AsSpan();
            if (bytes.Length is < 1 or > 1024 || !row.MatchesQuestion(new ReadOnlySeStringSpan(bytes).ToString()) ||
                labels.Length != 2 || TicketRoute.Clean(labels[0]) != "是" || TicketRoute.Clean(labels[1]) != "否" ||
                popup->List->GetItemDisabledState(0)) return false;
            if (state.Window == 0) { state.Window = (nint)text; state.Asked = now; return false; }
            if (state.Window != (nint)text || now - state.Asked < 750 || !linked && now - state.Asked > 4000) return false;
            confirm();
            return SubmitMenu(menu, null, 0);
        }
        int match = row.Select(labels, true);
        bool select = match >= 0;
        if (!select && !state.Opened) match = row.Select(labels, false);
        if (match < 0 || popup->List->GetItemDisabledState(match)) return false;
        if (select) state.Selected = true;
        else state.Opened = true;
        return SubmitMenu(menu, null, match);
    }
}

using System.Numerics;

namespace Wayfinder;

internal enum Transport { Realm, Direct, Ride, Pathfinder }
internal enum RideLeg { Ground, Wait, Walk, Flight }

// A transfer is a lease on one quest step, never a general permission to change
// maps. Loading screens can temporarily erase both the actor and the journal.
internal class Passage(Transport mode, ulong character, ushort origin, Objective destination, long now)
{
    private readonly ushort startArea = origin;
    private readonly long started = now;
    internal Transport Mode { get; } = mode;
    internal Objective Target { get; } = destination;
    internal ushort LastArea { get; private set; } = origin;
    internal bool CrossZone => startArea != Target.Territory;
    internal int Changes { get; private set; }
    internal bool MayCharge { get; set; }
    internal bool FerryUsed { get; set; }
    internal bool FerryActive { get; set; }
    internal bool FerryPolling { get; set; }
    internal bool SeenMount { get; set; }
    internal bool ReplanForParty { get; set; }
    internal long FerrySince { get; set; }
    internal long TicketShownAt { get; set; }
    internal nint TicketWindow { get; set; }
    internal bool TicketRetired { get; set; }
    internal ushort TicketArea { get; set; }
    internal bool Riding { get; set; }
    internal bool Arrived { get; set; }
    internal bool PreferredFlight { get; init; }
    internal bool CityNetwork { get; init; }
    internal bool OwnRide => Mode == Transport.Ride && Riding || PreferredFlight && SeenMount;
    private long changeAt;
    private RideLeg observed = RideLeg.Ground;
    internal bool Walking { get; private set; }
    private bool flightRequested;
    internal bool RequestFlightOnce()
    {
        if (flightRequested || Mode != Transport.Ride || observed != RideLeg.Flight) return false;
        flightRequested = true;
        return true;
    }

    // A mount flag can disappear for one frame on take-off or landing.
    // Stabilize the replacement state before releasing a ground route.
    internal RideLeg CheckRide(long now, bool mounted, bool stable, bool flying, bool changing)
    {
        var state = changing || mounted && !stable || flying && !mounted ? RideLeg.Wait :
            flying ? RideLeg.Flight : mounted ? RideLeg.Ground : RideLeg.Walk;
        if (state != observed) { changeAt = now; observed = state; }
        if (state == RideLeg.Wait || state != RideLeg.Ground && now - changeAt < 400)
            return RideLeg.Wait;
        return state;
    }

    internal void ContinueOnFoot() => Walking = true;
    internal long FinishedAt { get; set; }
    internal long AuditAt { get; set; }
    private long stableSince = now, lastChange = now, loadingSince;
    private Vector3? lastPosition;
    private bool leftOrigin;
    private ulong changedStamp;
    private long changedAt;

    internal bool ProgressConfirmed(ulong stamp, long tick)
    {
        if (stamp == 0 || stamp != changedStamp)
        {
            changedStamp = stamp;
            changedAt = tick;
            return false;
        }
        return tick - changedAt >= 400;
    }
    internal string Detail { get; private set; } = "";

    private TravelState Refuse(string reason)
    {
        Detail = reason;
        return TravelState.Blocked;
    }

    internal TravelState Observe(ulong identity, ushort area, bool loading, Vector3 point, long tick)
    {
        if (tick - started > 600_000) return Refuse("单段行程超过 10 分钟，重新检查路线。");
        if (character == 0 || identity != 0 && character != identity) return Refuse("角色身份发生变化。");
        if (loading || area == 0 || identity == 0 || !Expedition.Valid(point))
        {
            if (loadingSince == 0) loadingSince = tick;
            if (tick - loadingSince > 90_000) return Refuse("等待换区数据超时，未重复传送。");
            Detail = "正在换区，等待角色和任务日志恢复。";
            stableSince = lastChange = tick;
            changedStamp = 0;
            return TravelState.Waiting;
        }
        if (loadingSince != 0)
        {
            stableSince = lastChange = tick;
            loadingSince = 0;
        }
        if (area != LastArea)
        {
            if (!CrossZone || Mode is not (Transport.Realm or Transport.Pathfinder) && area != Target.Territory)
                return Refuse("到达了行程之外的地图，未继续。");
            if (LastArea == Target.Territory || leftOrigin && area == startArea || ++Changes > 10)
                return Refuse("换区路线出现回绕或经过地图过多，重新核对位置。");
            leftOrigin = true;
            LastArea = area;
            changedStamp = 0;
            stableSince = lastChange = tick;
        }
        if (lastPosition is not { } p || Vector3.DistanceSquared(p, point) >= 1)
        {
            lastPosition = point;
            lastChange = tick;
        }
        if (tick - lastChange > 90_000) return Refuse("行程连续 90 秒没有进展，重新核对路线。");
        if (Mode == Transport.Direct && area != Target.Territory && tick - started > 30_000)
            return Refuse("暂未确认传送成功，等待核对落点，不重复扣费。");
        if (tick - stableSince < 1100)
        {
            Detail = "等待区域状态稳定。";
            return TravelState.Waiting;
        }
        return TravelState.Moving;
    }

    // Finish the ground leg only. The actual target is reacquired on foot.
    internal bool NearInteraction(ushort area, Vector3 player) =>
        Mode == Transport.Ride && Riding && Target.Kind != GoalKind.Visit &&
        Expedition.CanAct(Target, area) && CanResume(area, player);

    internal bool MayFinishLanding(ushort area, Vector3 player) =>
        (Mode == Transport.Realm || OwnRide) && CanResume(area, player);

    internal bool CanResume(ushort area, Vector3 player) =>
        area == Target.Territory && LastArea == area && Expedition.Valid(player) &&
        (Mode == Transport.Direct || Vector3.Distance(player, Target.Position) <= Expedition.Tolerance(Target) + 1f ||
         Mode == Transport.Ride && (Expedition.AtSearchArea(Target, area, player) ||
             Expedition.AboveHuntMarker(Target, area, player)));
}

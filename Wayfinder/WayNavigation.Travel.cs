using LocalToolkit;
using System.Numerics;
using Dalamud.Plugin.Ipc;
using MeshStatus = (uint Territory, bool Ground, bool Flight, bool Jumps, bool Building, float Progress);

namespace Wayfinder;

internal sealed partial class WayNavigation
{
    private TravelGraph? world;
    private ICallGateSubscriber<MeshStatus>? waterMesh;
    private NavigationChannel? waterChannel;
    internal bool NativeWater(long now)
    {
        if (Running || Stopping || disposed) return false;
        var state = Snapshot(now);
        return !state.Yield && !sparrow.Busy(sp) && (sparrow.Ready(sp) ||
            SpatialEngine(state, false) == NavigationEngine.None && state.CanSubmit(NavigationEngine.Vnav));
    }

    internal WaterLayer Layer(uint zone, Vector3 target, long now)
    {
        if (disposed || zone == 0 || Territory?.Invoke() != zone) return WaterLayer.Unknown;
        try
        {
            Scan(now);
            if (sparrow.Ready(sp)) return DiveGeometry.Layer(target);
            if (mtr == null)
            {
                if (nx != null && navex.Read(nx) is { State: NavigationState.Idle, CanRoute: true } &&
                    navex.IsUnderwater(nx, target) is { } submerged)
                    return submerged ? WaterLayer.Open : WaterLayer.Dry;
                return vnm != null || sp != null ? DiveGeometry.Layer(target) : WaterLayer.Unknown;
            }
            waterMesh ??= pi.GetIpcSubscriber<MeshStatus>("MappingTheRealm.GetMeshStatus");
            waterChannel ??= new(waterMesh);
            if (waterChannel.Handler is not Func<MeshStatus> handler || !waterChannel.Matches(mtr)) return WaterLayer.Unknown;
            var mesh = waterMesh.InvokeFunc();
            if (!ReferenceEquals(handler, waterChannel.Handler)) return WaterLayer.Unknown;
            return WaterRouting.Probe(mtr, handler, zone, mesh.Territory, mesh.Ground || mesh.Flight, target);
        }
        catch (Exception) { return WaterLayer.Unknown; }
    }

    internal uint MountId { get; set; }
    internal bool AutoPayFares { get; set; } = true;
    internal bool Roulette { get; set; }
    internal bool MayTeleport { get; private set; }

    // The route handle and the identity of the supplying assembly are kept in
    // the same lease as a local MoveTo. Release() can cancel only our caller.
    internal bool Inspect(long now, out bool realmReady, out bool groundReady, out NavigationSnapshot state)
    {
        realmReady = groundReady = false;
        state = default;
        if (disposed || Running || Stopping) return false;
        state = Snapshot(now);
        if (state.Yield || sparrow.Busy(sp)) return false;
        // Inspect is also Launch's final check. A live SPARROW lease never
        // needs an MTR itinerary, including city travel and short flights.
        if (sparrow.Ready(sp))
        {
            state = state with { Sparrow = new(NavigationState.Idle, CanRoute: true) };
            groundReady = true;
            return true;
        }
        groundReady = WayRoute.LocalReady(state);
        if (mtr == null) return state.Realm.State == NavigationState.Missing;
        world ??= new(pi);
        realmReady = world.Available(mtr) && mineChannel.Matches(mtr) && stopChannel.Matches(mtr)
            && mineChannel.Handler is Func<bool> && stopChannel.Handler is Func<Task>;
        return realmReady || groundReady;
    }

    // Stop only an owned cross-zone leg, and only once another provider
    // really can accept its remaining ground section. Let StopAsync finish
    // before permitting any new query or interaction.
    internal bool TryGroundHandoff(long now, float remaining)
    {
        if (selected != NavigationEngine.Realm || Stopping || local is not { IsCompleted: false } ||
            issuedBy == null || !WayRoute.CanSwitchToGround(Snapshot(now), remaining) || mtr != issuedBy || sparrow.Busy(sp) ||
            !mineChannel.Matches(issuedBy) || !stopChannel.Matches(issuedBy) || !mine.InvokeFunc())
            return false;
        StopForInteraction(now);
        if (!Stopping && !FreeForInteraction(now))
            throw new InvalidOperationException("无法确认跨区路线释放。");
        return true;
    }

    internal bool Launch(Objective target, bool localOnly, FareMode fare, bool mount,
        bool flight, bool teleport, long now, bool afterFerry = false, bool swim = false, bool cityNetwork = false,
        bool party = false, bool allowFreeWarps = false)
    {
        if (!Inspect(now, out var ready, out _, out _) || !ready || mtr == null || world == null || ManualMovement)
            return false;
        if (cityNetwork && (!localOnly || swim || afterFerry || target.Territory != Territory?.Invoke())) return false;
        if (swim && (!localOnly || afterFerry || target.Territory != Territory?.Invoke() ||
            Layer(target.Territory, target.Position, now) != WaterLayer.Open)) return false;
        var provider = mtr;
        if (provider == null) return false;
        var request = swim ? world.Swim(provider, target.Territory, target.Position) :
            world.Start(provider, target.Territory, target.Position, fare, mount,
            flight && mount, localOnly, teleport, Expedition.Tolerance(target), afterFerry, MountId, Roulette, AutoPayFares, cityNetwork, party, allowFreeWarps);
        MayTeleport = !localOnly && teleport && fare != FareMode.FreeOnly && !party;
        selected = NavigationEngine.Realm;
        issuedBy = provider;
        local = request;
        Observe(local);
#if JOURNAL
        if (Diagnostics?.Invoke() == true) WayJournal.Motion("请求 MTR 行程",
            $"目标区域 {target.Territory}，{(localOnly ? "同区" : "跨区")}，允许传送 {MayTeleport}");
#endif
        return true;
    }

    internal bool FailedRoute => selected == NavigationEngine.Realm && local is { IsFaulted: true };

    internal bool NoRoute => FailedRoute &&
        local!.Exception?.GetBaseException().Data["MappingTheRealm.Code"] as string == "NoRoute";

    internal bool MissingFloor => local is { IsFaulted: true } &&
        local.Exception?.GetBaseException().Message.StartsWith("Could not reach ground within ", StringComparison.Ordinal) == true;

    internal bool AvailableForTransfer(long now) => !disposed && !Running && !Stopping && !Snapshot(now).Yield && !sparrow.Busy(sp);

    internal bool TryFailure(out string report, out string message)
    {
        report = message = "";
        if (disposed || selected != NavigationEngine.Realm || local is not { IsFaulted: true } ||
            issuedBy == null || issuedBy != mtr || !mineChannel.Matches(issuedBy)) return false;
        var ipc = pi.GetIpcSubscriber<(string Code, string Message, string Report)>("MappingTheRealm.GetLastRouteFailure");
        var channel = new NavigationChannel(ipc);
        if (!channel.Matches(issuedBy) || channel.Handler is not Func<(string, string, string)>) return false;
        var value = ipc.InvokeFunc();
        if (string.IsNullOrEmpty(value.Report) || string.IsNullOrEmpty(value.Message) ||
            local.Exception?.GetBaseException().Message != value.Message) return false;
        report = value.Report;
        message = value.Message;
        return true;
    }

    internal TravelState CheckRoute(long now, out string reason)
    {
        reason = "跨区行程已交还，等待导航空闲。";
        if (selected != NavigationEngine.Realm || local == null || issuedBy == null) return TravelState.Blocked;
        if (local.IsCompleted)
        {
            if (local.IsCompletedSuccessfully) { reason = ""; return TravelState.Arrived; }
            var error = local.Exception?.GetBaseException();
            var code = error?.Data["MappingTheRealm.Code"] as string;
            reason = local.IsCanceled ? "MTR 行程已取消，重新核对任务和位置。" :
                $"MTR 未能完成行程（{code ?? error?.GetType().Name ?? "无可用路线"}），未重复发起传送。";
            return TravelState.Blocked;
        }
        Scan(now);
        if (issuedBy != mtr || !mineChannel.Matches(issuedBy) || !mine.InvokeFunc())
            return local.IsCompletedSuccessfully ? TravelState.Arrived : TravelState.Blocked;
        if (navex.Read(nx).Yield || vnav.Read(vnm).Yield || sparrow.Busy(sp) || Pathfinder.Busy)
        {
            reason = "等待其他导航服务释放移动。";
            return TravelState.Blocked;
        }
        return TravelState.Moving;
    }
}

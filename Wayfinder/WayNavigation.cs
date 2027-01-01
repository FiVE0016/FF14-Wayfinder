using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using LocalToolkit;

namespace Wayfinder;

// All provider calls are made on the framework thread. Only the provider's own
// path calculation runs asynchronously. Stopping a query never stops all paths.
internal sealed partial class WayNavigation : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly IPluginLog log;
    private readonly RealmNavigation realm;
    private readonly VnavNavigation vnav;
    private readonly NavexNavigation navex;
    internal PathfinderTravel Pathfinder { get; }
    private readonly ICallGateSubscriber<Vector3, bool, Task> localMove;
    private readonly ICallGateSubscriber<Task> localStop;
    private readonly ICallGateSubscriber<bool> mine;
    private readonly NavigationChannel moveChannel, stopChannel, mineChannel;
    private Assembly? mtr, vnm, nx, sp, issuedBy;
    private int dirty = 1;
    private long nextScan, issuedAt, waitStart, retryAt;
    private Vector3 goal, lastPosition, standOrigin;
    private uint zone;
    private int retries, approachIndex, standIndex;
    private bool adjusting;
    // Navigation can switch from an estimated point to a live target without
    // changing the expedition's objective or even moving the endpoint.
    private readonly record struct RouteIntent(GoalKind? Kind, uint DataId, ulong Instance,
        bool Approach, bool Adjust, bool LiveHunt, bool Spatial, bool Water);
    private RouteIntent routeIntent;
    internal enum StandSite { TaskActor, Issuer, CityCrystal, Station, RetryActor }
    internal readonly record struct StandTarget(StandSite Site, ulong Instance, uint DataId, Objective? Actor = null)
    {
        internal string Label => Site switch
        {
            StandSite.CityCrystal => "都市水晶", StandSite.Station => "交通站点",
            StandSite.Issuer => "发放人", StandSite.RetryActor => "交互无回执",
            _ => Actor?.EventItemId > 0 ? "任务道具目标" : "任务对象",
        };
    }
    private StandTarget? standTarget;
    internal StandTarget? ActiveStand => adjusting && !spatial && !Stopping && !Pathfinder.Active &&
        issuedBy != null && Running && zone == Territory?.Invoke() ? standTarget : null;
    private string? changeReason;
    private GroundLanding landing;
    private bool skipNavex, skipVnav, skipRealm, transportFailed;
    private NavigationEngine selected;
    private Task? local;
    private (Assembly Provider, ArrivalStop Stop)? arrivalStop;
    private CancellationTokenSource? cancel;
    private Task<IReadOnlyList<Vector3>>? query;
    private List<Vector3>? route;
    private bool disposed;

    internal Func<bool>? CanMeasureMotion { get; set; }
    internal Func<bool>? Diagnostics { get; init; }
    internal Func<uint>? Territory { get; init; }
    internal string Status { get; private set; } = "未发起寻路";
    internal bool Running => selected != NavigationEngine.None || sparrowToken != 0 || Pathfinder.Active;
    internal bool Stopping => arrivalStop.HasValue;
    internal bool GroundLeg => zone != 0;
    internal void AvoidRealmForWalk() => transportFailed = true;
    // Valid for the Blocked result of the last Move. Cancellation, lost
    // ownership and invalid inputs must never authorize automatic switching.
    internal bool Exhausted { get; private set; }

    private INavigationDriver GroundDriver => selected == NavigationEngine.Navex ? navex : vnav;
    private string GroundName => selected == NavigationEngine.Navex ? "Navex" : "vnavmesh";
    private Assembly? GroundProvider => selected == NavigationEngine.Navex ? nx : vnm;

    internal WayNavigation(IDalamudPluginInterface pi, IPluginLog log)
    {
        this.pi = pi;
        this.log = log;
        realm = new(pi) { Territory = () => Territory?.Invoke() ?? 0 };
        vnav = new(pi);
        navex = new(pi);
        sparrow = new(pi);
        Pathfinder = new(pi);
        // Local MoveTo is scoped to this territory. PathTo is a different IPC
        // which may travel across zones; it is intentionally never used here.
        localMove = pi.GetIpcSubscriber<Vector3, bool, Task>("MappingTheRealm.MoveTo");
        localStop = pi.GetIpcSubscriber<Task>("MappingTheRealm.StopAsync");
        mine = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsPathingForCaller");
        moveChannel = new(localMove);
        stopChannel = new(localStop);
        mineChannel = new(mine);
        pi.ActivePluginsChanged += Changed;
    }

    private void Changed(IActivePluginsChangedEventArgs _) => Interlocked.Exchange(ref dirty, 1);

    private void Scan(long now)
    {
        if (Interlocked.Exchange(ref dirty, 0) == 0 && now < nextScan) return;
        mtr = vnm = nx = sp = null;
        nextScan = now + 15000;
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (a.IsDynamic) continue;
            var name = a.GetName().Name;
            if (name is not ("MappingTheRealm" or "vnavmesh" or "Navex" or "Sparrow") ||
                pi.GetPlugin(a) is not { IsLoaded: true } provider || provider.InternalName != name) continue;
            if (name == "MappingTheRealm") Set(ref mtr, a);
            if (name == "vnavmesh") Set(ref vnm, a);
            if (name == "Navex") Set(ref nx, a);
            if (name == "Sparrow") Set(ref sp, a);
        }
        foreach (var plugin in pi.InstalledPlugins)
            if (plugin.IsLoaded && (plugin.InternalName == "MappingTheRealm" && mtr == null ||
                plugin.InternalName == "vnavmesh" && vnm == null || plugin.InternalName == "Navex" && nx == null ||
                plugin.InternalName == "Sparrow" && sp == null))
                throw new InvalidOperationException("寻路实例正在更换。");

        void Set(ref Assembly? old, Assembly current)
        {
            if (old != null) throw new InvalidOperationException("检测到重复的寻路实例。");
            old = current;
        }
    }

    private NavigationSnapshot Snapshot(long now)
    {
        Scan(now);
        var rs = realm.Read(mtr);
        if (mtr != null && (!moveChannel.Matches(mtr) || moveChannel.Handler is not Func<Vector3, bool, Task>))
            rs = rs with { CanRoute = false };
        return new(rs, vnav.Read(vnm), navex.Read(nx), Pathfinder: Pathfinder.Read());
    }

    // Only the outstanding Pathfinder lease can ignore its own occupancy.
    internal bool PathfinderConflict(long now)
    {
        var state = Snapshot(now) with { Pathfinder = default };
        return state.Yield || sparrow.Busy(sp);
    }

    // Preview runs on the framework thread at journal refresh rate. Do not
    // probe IPC unless a loaded navigator could be busy. Travel already has
    // an authoritative snapshot and must keep its own provider references.
    internal string? PluginHint(long now, NavigationNeed need, NavigationSnapshot? current = null)
    {
        if (need == NavigationNeed.None || Running || Stopping || disposed ||
            need == NavigationNeed.Ground && current == null && Pathfinder.Ready) return null;
        try
        {
            bool installedRealm = false, installedVnav = false, installedNavex = false, installedSparrow = false;
            foreach (var plugin in pi.InstalledPlugins)
            {
                var name = plugin.InternalName;
                if (name == "Sparrow")
                {
                    if (plugin.IsLoaded) return null;
                    installedSparrow = true;
                    continue;
                }
                if (name is not ("MappingTheRealm" or "vnavmesh" or "Navex")) continue;
                if (plugin.IsLoaded) return null;
                else if (name == "MappingTheRealm") installedRealm = true;
                else if (name == "vnavmesh") installedVnav = true;
                else if (name == "Navex") installedNavex = true;
            }
            var state = current ?? default;
            return NavigationGuide.Missing(state, need, installedRealm, installedVnav, installedNavex, installedSparrow);
        }
        catch (Exception) { return null; }
    }

    internal bool FreeForInteraction(long now)
    {
        if (Running || Stopping || disposed) return false;
        try { return !Snapshot(now).Yield && !sparrow.Busy(sp); }
        finally { ForgetProviders(); }
    }

    private void ForgetProviders()
    {
        mtr = vnm = nx = sp = null;
        Interlocked.Exchange(ref dirty, 1);
    }

    internal static unsafe bool InputAvailable => UIInputData.Instance() != null;

    // Only a game-recognized direction bound to a physical W/A/S/D can
    // stop a journey. Retain the origin of each held key until release.
    internal struct MovementGate
    {
        private uint ignored;
        internal static uint Bit(SeVirtualKey key) => key switch
        {
            SeVirtualKey.W => 1, SeVirtualKey.A => 2, SeVirtualKey.S => 4, SeVirtualKey.D => 8, _ => 0,
        };

        internal uint Read(uint held, uint movement, bool textOrInactive, bool pluginStopOnly, bool cinematic = false)
        {
            held &= 15;
            if (textOrInactive || pluginStopOnly || cinematic)
            {
                // Chat and cutscenes can swallow game key states until they close.
                ignored = 15;
                return 0;
            }
            ignored &= held;
            return held & movement & ~ignored;
        }

        internal static (bool Waiting, bool Resumed) Pause(bool moving, long now, ref long until)
        {
            if (moving) until = now + 550;
            if (until == 0) return (false, false);
            if (now < until) return (true, false);
            until = 0;
            return (false, true);
        }
    }

    private MovementGate keyGate;
    internal uint Movement { get; private set; }
    internal bool ManualMovement => Movement != 0;
    private static readonly InputId[] Directions =
    [
        InputId.MOVE_FORE, InputId.MOVE_BACK, InputId.MOVE_LEFT, InputId.MOVE_RIGHT,
        InputId.MOVE_STRIFE_L, InputId.MOVE_STRIFE_R,
    ];

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    internal unsafe void SampleMovement(bool textInput, bool pluginStopOnly, bool cinematic = false)
    {
        Movement = 0;
        var game = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        var input = UIInputData.Instance();
        var ui = RaptureAtkModule.Instance();
        var window = game != null && game->GameWindow != null ? game->GameWindow->WindowHandle : 0;
        if (pluginStopOnly || cinematic || textInput || game == null || game->WindowInactive || input == null ||
            window == 0 || window != GetForegroundWindow() || ui == null || ui->IsTextInputActive())
        {
            keyGate.Read(0, 0, true, pluginStopOnly, cinematic);
            return;
        }
        // The game can retain a down bit after focus changes or a key-up
        // outside its window. Only verify these four keys, in the foreground.
        uint held = 0, movement = 0;
        if (input->IsKeyDown(SeVirtualKey.W) && GetAsyncKeyState('W') < 0) held |= 1;
        if (input->IsKeyDown(SeVirtualKey.A) && GetAsyncKeyState('A') < 0) held |= 2;
        if (input->IsKeyDown(SeVirtualKey.S) && GetAsyncKeyState('S') < 0) held |= 4;
        if (input->IsKeyDown(SeVirtualKey.D) && GetAsyncKeyState('D') < 0) held |= 8;
        if (held != 0 && InputData.MemberFunctionPointers.IsInputIdDownIgnoreGamepadModifier != null &&
            input->Keybinds != null && InputData.MemberFunctionPointers.GetKeybind != null)
        {
            foreach (var direction in Directions)
            {
                if (!input->IsInputIdDownIgnoreGamepadModifier(direction)) continue;
                var binding = input->GetKeybind(direction);
                if (binding == null) continue;
                foreach (var key in binding->KeySettings) movement |= MovementGate.Bit(key.Key);
            }
        }
        Movement = keyGate.Read(held, movement, false, false);
    }

    private bool ordinaryFactoryRoute;
    private FactoryLink? crossing;
    private FactoryLink? settling;
    private long crossedAt, settledAt;
    private Vector3 settlement;

    internal TravelState? FactoryMove(ushort area, Vector3 player, Objective target, long now)
    {
        if (crossing is { } active)
        {
            if (ManualMovement || Territory?.Invoke() != area || area != 896) return Halt("手动操作或区域已变化。");
            var others = Snapshot(now);
            if (sparrowToken != 0)
            {
                if (others.Yield || issuedBy != sp ||
                    !CanReleaseAtGoal(player, now)) return Halt("通道路线已取消或导航归属变化。");
            }
            else if (sparrow.Busy(sp) || others.Pathfinder.Yield) return Halt("其他导航正在移动，已停止通道路线。");
            if (active.Departed(player))
            {
                Stop();
                settling = active;
                crossedAt = now;
                Status = $"已离开第 {active.Index} 段，等待角色着地。";
                return TravelState.Waiting;
            }
            if (now - issuedAt > 5200) return Halt("通道没有产生预期位移，已停止本段移动。");
            return TravelState.Moving;
        }
        if (settling is { } landing)
        {
            if (now - crossedAt > 20000) return Halt("未能确认通道落点，已停止本段行程。");
            if (!landing.Landed(player))
            {
                settledAt = 0;
                return TravelState.Waiting;
            }
            if (settledAt == 0 || Vector3.DistanceSquared(settlement, player) > .09f)
            {
                settlement = player;
                settledAt = now;
                return TravelState.Waiting;
            }
            if (now - settledAt < 650) return TravelState.Waiting;
            settling = null;
            settledAt = crossedAt = 0;
        }
        if (FactoryLink.Next(area, player, target) is not { } link) return null;
        // Direct movement is reserved for the three verified entrances.
        // If neither provider supports them, retain ordinary pathfinding.
        if (ordinaryFactoryRoute) return null;
        if (!Running && !GroundLeg && !Stopping && !disposed &&
            Snapshot(now).SelectFor(NavigationScene.Direct) != NavigationEngine.Vnav && !sparrow.HasDirect(sp))
        {
            ordinaryFactoryRoute = true;
            return null;
        }
        if (!link.AtStart(player))
            return Move(player, link.Start, link.Index == 3 ? .75f : 1.35f, now);

        if (Running || GroundLeg)
        {
            StopForInteraction(now);
            Status = $"已到第 {link.Index} 段通道，等待地面寻路释放。";
            return TravelState.Waiting;
        }
        if (Stopping || disposed || Territory?.Invoke() != 896 || ManualMovement)
            return Halt("区域或移动输入发生变化，未进入通道。");
        var state = Snapshot(now);
        if (state.Yield || sparrow.Busy(sp)) return Halt("其他导航正在移动或已暂停，未进入通道。");
        bool useSparrow = sparrow.HasDirect(sp);
        if (!useSparrow && (state.SelectFor(NavigationScene.Direct) != NavigationEngine.Vnav || vnm == null))
        {
            ordinaryFactoryRoute = true;
            return null;
        }
        try
        {
            if (useSparrow)
            {
                sparrowToken = sparrow.Enter(sp!, link);
#if JOURNAL
                if (sparrowToken == 0) WayJournal.Note("快雀未接受通道请求", fault: true);
#endif
                if (sparrowToken == 0) return Halt("SPARROW 未接受当前通道入口。");
                zone = area;
                issuedBy = sp;
#if JOURNAL
                WayJournal.Link(sparrowToken, "快雀通道");
#endif
            }
            else
            {
                selected = NavigationEngine.Vnav;
                issuedBy = vnm;
                route = [link.End];
                vnav.Move(vnm!, route).GetAwaiter().GetResult();
            }
            issuedAt = now;
            crossing = link;
            Status = link.Index == 3 ? "正在进入废墟滑道。" : $"正在通过第 {link.Index} 处下层通道。";
            return TravelState.Moving;
        }
        catch (Exception) { return Halt("通道移动请求未成功，保留当前任务。"); }
    }

    private bool AtEnd(NavigationSnapshot state, Vector3 player) =>
        route is { Count: > 0 } && issuedBy != null && GroundProvider == issuedBy &&
        WayRoute.ReachedEnd(state, selected, player, route[^1],
            selected == NavigationEngine.Navex && state.CanSubmit(selected) && navex.Arrived(issuedBy, route));

    internal bool CanReleaseAtGoal(Vector3 player, long now, bool landedInRange = false, bool retarget = false)
    {
        if (!Running)
        {
            Scan(now);
            return !sparrow.Busy(sp) && !Pathfinder.Busy;
        }
        var state = Snapshot(now);
        if (issuedBy == null) return false;
        if (sparrowToken != 0)
        {
            if (issuedBy != sp || Territory?.Invoke() != zone || state.Yield) return false;
            return sparrow.State(sp, sparrowToken) switch
            {
                SparrowState.Active => sparrow.Busy(sp),
                SparrowState.Arrived => !sparrow.Busy(sp),
                // A flight can technically fail when the game touches down
                // first. Accept only verified proximity on the ground.
                SparrowState.Failed when retarget || landedInRange && spatial && !waterPath => !sparrow.Busy(sp),
                _ => false,
            };
        }
        if (sparrow.Busy(sp)) return false;
        if (selected == NavigationEngine.Realm)
            return mtr == issuedBy && WayRoute.RealmArrival(state, local);
        if (GroundProvider != issuedBy) return false;
        if (query != null) return !query.IsCanceled && state.CanContinue(selected, true, false);
        return route != null &&
            (state.CanContinue(selected, false, GroundDriver.Owns(issuedBy, route)) || AtEnd(state, player));
    }

    private NavigationEngine SpatialEngine(NavigationSnapshot s, bool allowVnav, bool triedNx = false, bool triedVn = false)
    {
        var ready = false;
        try { ready = nx != null && s.CanSubmit(NavigationEngine.Navex) && navex.SpatialReady(nx); }
        catch (Exception) { /* A missing optional flight query does not disable ground movement. */ }
        return WayRoute.Spatial(s, ready, allowVnav, triedNx, triedVn);
    }

    internal bool CanMoveSpatial(long now, bool allowVnav)
    {
        if (Running || Stopping || disposed) return false;
        var state = Snapshot(now);
        return !state.Yield && !sparrow.Busy(sp) &&
            (allowVnav && !skipSparrow && sparrow.Ready(sp) || SpatialEngine(state, allowVnav) != NavigationEngine.None);
    }

    private bool spatial, waterPath;
    private long navexLanding, descending;
    private NavigationChannel? floorQuery;
    internal bool Descending => descending != 0;

    // vnavmesh has a three-dimensional executor but doesn't append a Land
    // action. Use it for a short vertical descent only above a verified floor.
    // The caller still has to observe the game's real flight flag clearing.
    internal bool Descend(Vector3 player, Vector3 target, long now)
    {
        if (disposed || Stopping || ManualMovement || (Territory?.Invoke() ?? 0) == 0) return false;
        if (Descending)
        {
            if (selected == NavigationEngine.Vnav && route != null && issuedBy != null &&
                Territory?.Invoke() == zone && WayRoute.DescentActive(player, lastPosition, now - descending) &&
                Snapshot(now).CanContinue(selected, false, issuedBy == vnm && vnav.Owns(issuedBy, route)) &&
                !sparrow.Busy(sp))
                return true;
            Stop(); // Stop rechecks identity. Never cancel a replacement plan.
            return false;
        }
        if (Running || GroundLeg || !WayRoute.NearLanding(player, target) ||
            !Snapshot(now).CanSubmit(NavigationEngine.Vnav) || vnm == null || sparrow.Busy(sp) || sparrow.Ready(sp)) return false;
        floorQuery ??= new(pi.GetIpcSubscriber<Vector3, bool, float, Vector3?>("vnavmesh.Query.Mesh.PointOnFloor"));
        if (!floorQuery.Matches(vnm) || floorQuery.Handler is not Func<Vector3, bool, float, Vector3?> find ||
            find(player + Vector3.UnitY * .25f, false, .5f) is not { } floor ||
            WayRoute.Descent(player, target, floor) is not { } end) return false;
        try
        {
            selected = NavigationEngine.Vnav;
            issuedBy = vnm;
            zone = Territory!.Invoke();
            lastPosition = player;
            descending = now;
            route = [end];
            vnav.MoveSpatial(vnm, route);
            return true;
        }
        catch (NavigationDeclined) { Stop(); return false; }
    }

    private string MovementKind => !spatial ? "地面" : waterPath ? "水域" : "飞行";
    private Task<IReadOnlyList<Vector3>> Calculate(Vector3 start, Vector3 end) =>
        !spatial ? GroundDriver.Calculate(issuedBy!, start, end, cancel!.Token) :
        selected == NavigationEngine.Navex ? navex.CalculateSpatial(issuedBy!, start, end, cancel!.Token, waterPath) :
            vnav.CalculateSpatial(issuedBy!, start, end, cancel!.Token);

    internal TravelState MoveSpatial(Vector3 player, Vector3 target, float tolerance, long now, bool water, bool allowVnav,
        bool airborne, bool liveHunt = false) => Move(player, target, tolerance, now, approach: false,
            threeDimensional: true, water: water, allowVnav: allowVnav, airborne: airborne, liveHunt: liveHunt);

    internal TravelState Move(Vector3 player, Objective target, long now, bool adjust = false,
        StandSite site = StandSite.TaskActor, bool liveHunt = false) =>
        Move(player, target.Position, Expedition.Tolerance(target), now, WayRoute.CanApproach(target), adjust,
            interaction: new StandTarget(site, target.ObjectId, target.DataId, target), liveHunt: liveHunt);

    internal TravelState Move(Vector3 player, Vector3 destination, float tolerance, long now, bool approach = false,
        bool adjust = false, bool threeDimensional = false, bool water = false, bool allowVnav = false,
        bool airborne = false, StandTarget? interaction = null, bool liveHunt = false)
    {
        Exhausted = false;
        if (disposed || Stopping) return TravelState.Blocked;
        if (GroundRelay is { } relay && (destination != relay.Position || interaction.HasValue || threeDimensional))
            GroundRelay = null;
        try
        {
            if (!WayRoute.Valid(player, destination, tolerance)) return Halt("目标坐标或到达距离无效");
            var current = Territory?.Invoke() ?? 0;
            if (current == 0 || zone != 0 && current != zone) return Halt("所在区域变化，请重新核对目标");
            if (ManualMovement) return Halt("检测到手动移动，已让出控制");
#if JOURNAL
            if (!Running || query != null)
                WayJournal.Navigation(now, current, player, destination, adjust ? "准备调整站位" : "核对导航路线");
#endif
            if (!adjust && Vector3.DistanceSquared(player, destination) <= tolerance * tolerance)
            {
                if (!CanReleaseAtGoal(player, now, threeDimensional && !water && !airborne))
                    return Halt("导航已暂停、取消或被接管。");
                if (airborne && spatial && !water && selected == NavigationEngine.Navex &&
                    route != null && issuedBy != null && nx == issuedBy)
                {
                    if (navexLanding == 0) navexLanding = now;
                    if (WayRoute.KeepLanding(airborne, selected, navex.Owns(issuedBy, route), now - navexLanding))
                    {
                        Status = "已到目标附近，等待 Navex 原路线完成降落。";
                        return TravelState.Moving;
                    }
                }
                Stop();
                Status = "已进入目标范围";
#if JOURNAL
                WayJournal.Note("已进入目标范围");
#endif
                return TravelState.Arrived;
            }
            var intent = new RouteIntent(interaction?.Actor?.Kind, interaction?.DataId ?? 0,
                interaction?.Instance ?? 0, approach, adjust, liveHunt, threeDimensional, water);
            if (zone == 0)
            {
                zone = current;
                routeIntent = intent;
                spatial = threeDimensional;
                waterPath = water;
                goal = destination;
                waitStart = now;
            }
            var offset = Vector3.DistanceSquared(goal, destination);
            // A failure belongs to this destination, not the whole quest. Keep
            // the existing cooldown for drift inside the 3 m failure radius.
            var failed = skipSparrow || skipRealm || skipNavex || skipVnav;
            if (intent != routeIntent || offset > 9 && failed)
            {
                if (Running && !CanReleaseAtGoal(player, now, retarget: true))
                    return Halt("原路线已取消或被接管。");
                var releasing = Running;
                if (releasing) Release(now);
                var reason = liveHunt && !routeIntent.LiveHunt ? "发现现场讨伐目标" :
                    intent != routeIntent ? "目标或移动方式变化" : "目标移出原失败范围";
#if JOURNAL
                if (Diagnostics?.Invoke() == true) WayJournal.Motion("切换寻路目标",
                    $"{reason}，终点偏移 {MathF.Sqrt(offset):F1} 米，清除原导航失败 {failed}，释放旧路线 {releasing}");
#endif
                ResetAttempts();
                goal = destination;
                routeIntent = intent;
                spatial = threeDimensional;
                waterPath = water;
                waitStart = now;
                // Do not extend the delay on successive samples of a moving target.
                retryAt = releasing ? now + 250 : Math.Min(retryAt, now + 250);
                Status = $"{reason}，重新选择导航。";
                if (releasing) return TravelState.Waiting;
            }
            else if (offset > 2.25f && now >= retryAt)
            {
                if (sparrowToken != 0 && !CanReleaseAtGoal(player, now)) return Halt("原路线已取消或被接管。");
                goal = destination;
                approachIndex = stalls = 0;
                standIndex = 0;
                return Retry(now, "目标位置变化", providerFailed: false);
            }
            if (landing.Waiting(player, now) || now < retryAt) return TravelState.Waiting;
            var snapshot = Snapshot(now);
            if (sparrowToken != 0) return FollowSparrow(snapshot, player, destination, approach, adjust, now);
            if (sparrow.Busy(sp)) return Halt("SPARROW 已被占用或状态未明，未接管移动。");
            if (Running)
            {
                if (WayRoute.OtherBusy(snapshot, selected))
                    return Halt("其他寻路服务正在工作，已让出控制");
                if (selected == NavigationEngine.Realm)
                {
                    if (mtr != issuedBy || local == null) return Halt("MTR 实例已更换");
                    if (local.IsCanceled) return Halt("路线已被取消");
                    if (adjust && local.IsCompleted) return ChangeStand(now);
                    if (local.IsCompleted) return Retry(now, local.IsFaulted ? "MTR 未找到可行路线" : "路线结束，尚未到达目标");
                    if (!snapshot.Realm.Own) return Halt("MTR 线路已交还其他调用方");
                }
                else
                {
                    if (issuedBy == null || GroundProvider != issuedBy) return Halt($"{GroundName} 实例已更换");
                    if (query != null) return FinishQuery(snapshot, player, tolerance, now, approach);
                    if (route == null || !snapshot.CanContinue(selected, false, GroundDriver.Owns(issuedBy, route)))
                    {
                        if (!AtEnd(snapshot, player)) return Halt($"{GroundName} 线路已取消、暂停或被接管");
                        if (adjust) return ChangeStand(now);
                        return Retry(now, "路线走完后仍未接近目标", providerFailed: false);
                    }
                }
                // A reserved MTR job can still be waiting for its mesh or queue.
                if (WatchMotion(snapshot, player, now, selected != NavigationEngine.Realm ||
                    DrivingRealm(snapshot.Realm)) is { } recovery) return recovery;
                Status = selected == NavigationEngine.Realm ? "MTR 正在沿地面导航" : $"{GroundName} 正在沿{MovementKind}路线导航";
                return TravelState.Moving;
            }

            // Select only when submitting a new route. Crossing the distance
            // threshold during movement does not interrupt a healthy provider.
            var sparrowReady = !snapshot.Yield && sparrow.Ready(sp);
            if (!skipSparrow && RecentSparrowFailure(now) && !snapshot.Yield &&
                (spatial ? SpatialEngine(snapshot, allowVnav, skipNavex, skipVnav) != NavigationEngine.None :
                 WayRoute.Select(snapshot, skipNavex, skipVnav, adjust ? 0 : Vector3.Distance(player, goal),
                    skipRealm || sparrowReady, transportFailed) != NavigationEngine.None))
                skipSparrow = true;
            var useSparrow = !skipSparrow && (!water || allowVnav) && sparrowReady;
            var preferred = useSparrow ? NavigationEngine.None :
                spatial ? SpatialEngine(snapshot, allowVnav, skipNavex, skipVnav)
                : WayRoute.Select(snapshot, skipNavex, skipVnav,
                adjust ? 0 : Vector3.Distance(player, goal), skipRealm || sparrowReady, transportFailed);
            if (!useSparrow && preferred == NavigationEngine.None)
            {
                if (snapshot.Yield) return Halt("已有导航、暂停或接口状态不明，未接管移动");
                if (spatial)
                {
                    var exhausted = Halt("当前三维路线不可达，重新核对落点和交通方式。");
                    Exhausted = true;
                    return exhausted;
                }
                if (skipRealm && snapshot.Navex.State != NavigationState.Loading &&
                    snapshot.Vnav.State != NavigationState.Loading)
                {
                    var result = Halt("MTR 未能完成本段路线，暂无其他可用的地面导航。");
                    Exhausted = true;
                    return result;
                }
                if ((sparrowReady || snapshot.Realm.State == NavigationState.Missing) && snapshot.Vnav.State == NavigationState.Missing &&
                    snapshot.Navex.State == NavigationState.Missing)
                {
                    if (skipSparrow)
                    {
                        var exhausted = Halt("SPARROW 未能完成本段，暂无其他可用的地面导航。");
                        Exhausted = true;
                        return exhausted;
                    }
                    return Halt(PluginHint(now, NavigationNeed.Ground, snapshot) ??
                        (sp != null ? "SPARROW 暂未开放外部导航，请检查插件状态。" : "地面导航状态已变化，请重新核对。"));
                }
                if (now - waitStart > 30000) return Halt("地面网格或导航接口未就绪，等待超时");
                Status = "等待当前区域的地面导航网格";
                return TravelState.Waiting;
            }
            var requested = RouteProgress.SidePoint(player, goal, tolerance, stalls, !adjust && (approach || spatial)) ?? goal;
            if (useSparrow && approach && !adjust && !spatial && approachIndex > 0)
                requested = WayRoute.ApproachPoint(player, goal, tolerance, approachIndex - 1) ?? requested;
            if (adjust)
            {
                if (standIndex == 0)
                {
                    standOrigin = player;
                    standIndex = stalls;
                }
                if (WayRoute.NextStand(player, goal, standOrigin, ref standIndex) is not { } stand)
                {
                    standIndex = 0;
                    return Retry(now, "未找到可交互站位");
                }
                requested = stand;
            }
            adjusting = adjust;
            standTarget = adjust ? interaction : null;
            issuedAt = now;
            lastPosition = player;
            if (useSparrow)
            {
                if (!spatial && (adjust || approach && requested != goal))
                    requested = WayRoute.GroundStand(player, goal, requested, sparrow.Ground(sp!, requested), tolerance);
                var sparrowState = StartSparrow(requested, requested == goal ? tolerance :
                    Math.Clamp(tolerance * .1f, .1f, .45f), now);
                if (sparrowToken != 0 && adjust) RecordStand("SPARROW", requested);
                return sparrowState;
            }
            approachIndex = 0;
            selected = preferred;
            if (preferred == NavigationEngine.Realm)
            {
                issuedBy = mtr!;
                local = localMove.InvokeFunc(requested, false);
                Observe(local);
#if JOURNAL
                WayJournal.Note("请求本区地面导航", "MTR");
#endif
                Status = "MTR 正在规划本区域地面路线";
            }
            else
            {
                issuedBy = GroundProvider!;
                cancel = new();
                query = Calculate(player, requested);
                Observe(query);
                Status = $"{GroundName} 正在计算{MovementKind}路线";
            }
            if (adjust)
            {
                var engine = preferred == NavigationEngine.Realm ? "MTR" : GroundName;
                RecordStand(engine, requested);
                Status = $"{engine} 正在调整交互站位（{standIndex}）";
            }
            if (Diagnostics?.Invoke() != false) log.Information("[寻路] {Engine} 第 {Attempt} 次规划，距离 {Distance} 米。", preferred, retries + 1, MathF.Round(Vector3.Distance(player, goal), 1));
            return TravelState.Waiting;
        }
        catch (NavigationDeclined) when (selected is NavigationEngine.Navex or NavigationEngine.Vnav)
        {
            return Retry(now, $"{GroundName} 无可行路线");
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref dirty, 1);
            log.Warning("[寻路] 导航检查失败，停止本次任务移动。{Kind}", ex.GetType().Name);
            return Halt("无法核实导航接口或所有权");
        }
    }

    private TravelState FinishQuery(NavigationSnapshot state, Vector3 player, float tolerance, long now, bool approach)
    {
        if (!query!.IsCompleted)
        {
            if (!state.CanContinue(selected, true, false))
                return Halt($"{GroundName} 线路已被接管或接口不可用");
            if (now - issuedAt > 10000) return Retry(now, $"{GroundName} 算路超时");
            return TravelState.Waiting;
        }
        if (query.IsCanceled) return Halt("算路已取消");
        if (query.IsFaulted && adjusting && state.CanSubmit(selected)) return ChangeStand(now, "站位算路失败");
        if (query.IsFaulted) return Retry(now, $"{GroundName} 无可行路线");
        if (landing.Displaced(lastPosition, player, now))
        {
            Release();
            waitStart = now;
            Status = "算路期间角色位置变化，等待落点稳定后自动继续。";
            return TravelState.Waiting;
        }
        // A fully resolved task may race the provider clearing its own
        // calculating flag. Never submit or switch providers during that gap.
        if (!state.CanSubmit(selected))
        {
            if (state.Get(selected).State == NavigationState.Calculating && now - issuedAt < 10000)
                return TravelState.Waiting;
            return Halt("其他导航任务已开始或接口状态发生变化");
        }
        var points = query.GetAwaiter().GetResult();
        if (adjusting && (!WayRoute.ValidPath(points, goal, tolerance) ||
            Vector3.DistanceSquared(player, points[^1]) < .64f)) return ChangeStand(now, "路径终点无效或过近");
        if (!WayRoute.ValidPath(points, goal, tolerance))
        {
            // Keep one query in flight. All alternatives share the original
            // timeout, provider ownership checks and cancellation token.
            if (!approach || now - issuedAt >= 10000 ||
                WayRoute.ApproachPoint(lastPosition, goal, tolerance, approachIndex) is not { } point)
                return Retry(now, "路线无法到达目标范围");
            approachIndex++;
            query = Calculate(player, point);
            Observe(query);
            Status = $"{GroundName} 正在寻找可以靠近任务角色的位置（{approachIndex}）";
            return TravelState.Waiting;
        }
        if (approachIndex > 0 && Diagnostics?.Invoke() != false)
            log.Information("[寻路] {Engine} 找到可达站位，复核路线终点距任务角色 {Range} 米。", selected,
                MathF.Round(Vector3.Distance(points[^1], goal), 2));
        // Preserve the complete calculated path and keep the exact list used for
        // submission as the local identity for ownership and cancellation.
        route = [.. points];
        if (spatial && selected == NavigationEngine.Vnav) vnav.MoveSpatial(issuedBy!, route);
        else GroundDriver.Move(issuedBy!, route).GetAwaiter().GetResult();
#if JOURNAL
        WayJournal.Note("已提交移动路线", GroundName);
#endif
        cancel!.Dispose();
        cancel = null;
        query = null;
        motion.Observe(player, goal, now, CanMeasureMotion?.Invoke() != false);
        Status = $"{GroundName} 正在沿{MovementKind}路线导航";
        return TravelState.Moving;
    }

    private void RecordStand(string engine, Vector3 requested)
    {
#if JOURNAL
        if (standTarget is not { } target || Diagnostics?.Invoke() != true) { changeReason = null; return; }
        var initial = standOrigin - goal;
        var aim = requested - goal;
        var bearing = MathF.Atan2(initial.X * aim.Z - initial.Z * aim.X,
            initial.X * aim.X + initial.Z * aim.Z) * (180 / MathF.PI);
        var reason = changeReason ?? (target.Site == StandSite.RetryActor ? "换位后复核" : "尚不可交互");
        WayJournal.Motion("请求调整交互站位", $"{target.Label} · {reason} · {engine} 候选 {standIndex}/8 " +
            $"距目标 {Vector3.Distance(lastPosition, goal):F2} 米，距站位 {Vector3.Distance(lastPosition, requested):F2} 米，" +
            $"相对起始方位 {bearing:+0;-0;0}°");
#endif
        changeReason = null;
    }

    private TravelState ChangeStand(long now, string reason = "站位到达仍不可交互")
    {
        changeReason = reason;
        if (standIndex >= 8) return Retry(now, "已检查附近站位，暂时无法交互");
        Release();
        waitStart = now;
        retryAt = now + 250;
        Status = "目标暂时够不到，正在换个位置。";
        return TravelState.Waiting;
    }

    private TravelState Retry(long now, string reason, bool providerFailed = true)
    {
        if (providerFailed)
        {
            skipNavex |= selected == NavigationEngine.Navex;
            skipVnav |= selected == NavigationEngine.Vnav;
            skipRealm |= selected == NavigationEngine.Realm;
        }
        Release(now);
        standIndex = 0;
        if (++retries > 2)
        {
            var result = Halt(reason + "，已达到重算上限");
            Exhausted = true;
            return result;
        }
        waitStart = now;
        retryAt = now + 900;
        Status = $"{reason}，准备重算（{retries}/2）";
        if (Diagnostics?.Invoke() != false) log.Information("[寻路] {Reason}", Status);
        return TravelState.Waiting;
    }

    private TravelState Halt(string reason)
    {
        Stop();
        Status = reason;
        return TravelState.Blocked;
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(static done => _ = done.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void Release(long? arrival = null)
    {
        try
        {
            if (query is { IsCompleted: false }) cancel?.Cancel();
            if (selected == NavigationEngine.Navex && query != null) navex.Abandon(issuedBy);
            if (issuedBy != null && pi.GetPlugin(issuedBy) is { IsLoaded: true } provider)
            {
                if (sparrowToken != 0 && provider.InternalName == "Sparrow")
                {
                    if (!sparrow.Stop(issuedBy, sparrowToken))
                        throw new InvalidOperationException("SPARROW 未确认停止自有路线。");
#if JOURNAL
                    WayJournal.Note("快雀路线已释放");
#endif
                }
                else if (local is { IsCompleted: false } && provider.InternalName == "MappingTheRealm" &&
                    mineChannel.Matches(issuedBy) && stopChannel.Matches(issuedBy) && mine.InvokeFunc())
                {
                    var reply = localStop.InvokeFunc();
                    Observe(reply);
                    if (arrival is { } now) arrivalStop = (issuedBy, new(reply, now));
                }
                else if (route != null && (selected == NavigationEngine.Navex && provider.InternalName == "Navex" ||
                         selected == NavigationEngine.Vnav && provider.InternalName == "vnavmesh"))
                    GroundDriver.Stop(issuedBy, route); // Rechecks the submitted plan identity.
            }
        }
        catch (Exception ex)
        {
            log.Warning("[寻路] 已放弃本次路线，未尝试全局停止。{Kind}", ex.GetType().Name);
            if (arrival.HasValue) throw;
        }
        finally
        {
            cancel?.Dispose();
            cancel = null;
            query = null;
            route = null;
            sparrowToken = 0;
            standTarget = null;
            issuedBy = null;
            selected = NavigationEngine.None;
            motion = default;
            navexLanding = descending = 0;
            MayTeleport = false;
            local = null;
        }
    }

    internal TravelState AwaitStop(long now)
    {
        if (arrivalStop is not { } pending) return TravelState.Arrived;
        // Do not read occupancy midway through the frame that issued StopAsync.
        if (now == pending.Stop.Started)
        {
            Status = ArrivalStop.WaitMessage;
            return TravelState.Waiting;
        }
        var state = Snapshot(now);
        var result = pending.Stop.Check(now, state, !sparrow.Busy(sp) && mtr != null && pending.Provider == mtr &&
            mineChannel.Matches(mtr) && stopChannel.Matches(mtr), out var detail);
        Status = detail;
        if (result != TravelState.Waiting)
        {
            arrivalStop = null;
            ForgetProviders();
        }
        return result;
    }

    internal void Stop()
    {
        arrivalStop = null;
        StopCore(null);
    }

    internal void StopForInteraction(long now) => StopCore(now);

    private void ResetAttempts()
    {
        approachIndex = retries = standIndex = stalls = 0;
        adjusting = false;
        standTarget = null;
        changeReason = null;
        landing = default;
        skipNavex = skipVnav = skipRealm = skipSparrow = transportFailed = false;
    }

    private void StopCore(long? arrival)
    {
        GroundRelay = null;
        Exhausted = false;
        if (Pathfinder.Active) Pathfinder.Stop();
        if (Running) Release(arrival);
        ordinaryFactoryRoute = false;
        crossing = settling = null;
        crossedAt = settledAt = 0;
        ForgetProviders();
        zone = 0;
        routeIntent = default;
        spatial = waterPath = false;
        ResetAttempts();
        retryAt = waitStart = 0;
        Status = "未发起寻路";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        pi.ActivePluginsChanged -= Changed;
        Stop();
        Pathfinder.Dispose();
        mtr = vnm = nx = sp = null;
        NavexNavigation.ClearCache();
        VnavNavigation.ClearCache();
    }
}

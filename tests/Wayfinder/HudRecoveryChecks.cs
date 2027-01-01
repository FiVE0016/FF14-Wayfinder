namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void HudRecoveryChecks()
    {
        var owner = new HudOwner(101, 135, 41, 0x1000);
        string[] names = ["_ActionBar", "_ActionBar01", "_ActionBar02", "_NaviMap",
            "_MainCommand", "_ParameterWidget", "_ToDoList", "_BagWidget"];
        static HudSample Healthy(string name, int index) =>
            new(new HudKey(name, (ushort)(55 + index), 0x2000 + index, 0x3000 + index, 0, 0), 0, false, true);
        static HudSample Block(HudSample sample) => sample with { Blocks = 1, Ignored = true };
        var healthy = names.Select(Healthy).ToArray();
        var blocked = healthy.Select(Block).ToArray();
        var watch = new HudRecovery();
        var restored = new List<(long At, HudKey[] Keys)>();
        long now = 1000;

        // Include both endpoints. The first sample starts the interval.
        void Observe(HudPhase phase, HudSample[] samples, int duration, HudOwner? actor = null)
        {
            for (var elapsed = 0; elapsed <= duration; elapsed += 250, now += 250)
            {
                if (watch.Observe(now, actor ?? owner, phase, samples) == HudDecision.Restore)
                    restored.Add((now, watch.Targets.ToArray()));
            }
        }

        void Start(HudSample[] baseline, int duration = 2500)
        {
            watch = new HudRecovery();
            restored.Clear();
            Observe(HudPhase.Clear, baseline, duration);
        }

        void Occupy(HudSample[] baseline, HudSample[] during)
        {
            Observe(HudPhase.Occupied, baseline, 500);
            Observe(HudPhase.Occupied, during, 1500);
        }

        void Residue()
        {
            Start(healthy);
            Occupy(healthy, blocked);
        }

        void Refuse(HudSample[] samples, string reason, HudOwner? actor = null)
        {
            Observe(HudPhase.Clear, samples, 12000, actor);
            Check(restored.Count == 0, reason);
        }

        Residue();
        var freed = now;
        Observe(HudPhase.Clear, blocked, 20000);
        Check(restored.Count == 1 && restored[0].At - freed >= 8000,
            "必须持续空闲八秒，残留不消失也只恢复一次");
        Check(restored[0].Keys.Length == healthy.Length &&
            restored[0].Keys.ToHashSet().SetEquals(healthy.Select(s => s.Key)),
            "恢复集合包含所有已确认健康后一起阻塞的原窗口，每个只出现一次");

        var extra = Block(Healthy("_ActionBar03", 8));
        HudSample[] withExtra = [.. blocked, extra];
        Start(healthy);
        Occupy(healthy, withExtra);
        Observe(HudPhase.Clear, withExtra, 12000);
        Check(restored.Count == 1 && !restored[0].Keys.Contains(extra.Key) &&
            restored[0].Keys.ToHashSet().SetEquals(healthy.Select(s => s.Key)),
            "占用时才出现的窗口没有健康记录，不随其他窗口解锁");

        Start(blocked);
        Occupy(blocked, blocked);
        Refuse(blocked, "启动时已阻塞，经历一次占用也不能补出健康记录");
        Start(healthy, 750);
        Occupy(healthy, blocked);
        Refuse(blocked, "健康采样时间不足");
        Start(healthy);
        Refuse(blocked, "没有观察到原生占用，不能认定为事件遗留");
        Start(healthy);
        Occupy(healthy, healthy);
        Refuse(blocked, "直到事件结束才出现阻塞，不能归因于该事件");
        Residue();
        Refuse(healthy, "游戏已自行解除阻塞");
        Residue();
        Observe(HudPhase.Occupied, blocked, 12000);
        Check(restored.Count == 0, "真实占用持续多久都不解除");

        var bars = Enumerable.Range(0, 10).Select(i =>
            Healthy(i == 0 ? "_ActionBar" : $"_ActionBar{i:00}", i)).ToArray();
        var lockedBars = bars.Select(Block).ToArray();
        Start(bars);
        Occupy(bars, lockedBars);
        Refuse(lockedBars, "十条热键栏一起阻塞也不是跨类型界面残留");
        HudSample[] single = [.. healthy];
        single[3] = blocked[3];
        Start(healthy);
        Occupy(healthy, single);
        Refuse(single, "只有小地图被阻塞，保留原生状态");
        var layered = blocked.Select(s => s with { Blocks = 2 }).ToArray();
        Start(healthy);
        Occupy(healthy, layered);
        Refuse(layered, "多层阻塞不可解除");
        Residue();
        Refuse(blocked.Select(s => s with { Ignored = false }).ToArray(),
            "输入未被忽略，不能仅凭计数恢复");
        HudSample[] filtered = [.. blocked];
        filtered[^1] = filtered[^1] with { Permitted = false };
        Residue();
        Refuse(filtered, "即使只有一个窗口未获输入过滤器放行也不恢复");

        foreach (var other in new[] { owner with { Character = 102 }, owner with { Territory = 136 },
            owner with { Job = 42 }, owner with { Manager = 0x4000 } })
        {
            Residue();
            Refuse(blocked, $"角色、区域、职业或界面管理器变化后丢弃旧证据 {other}", other);
        }
        Residue();
        Refuse(blocked.Select(s => s with { Key = s.Key with { Instance = s.Key.Instance + 1 } }).ToArray(),
            "同名同编号的新实例不能继承旧窗口的健康记录");
        Residue();
        Refuse(blocked.Select(s => s with { Key = s.Key with { Root = s.Key.Root + 1 } }).ToArray(),
            "窗口根节点重建后丢弃旧证据");

        Residue();
        Observe(HudPhase.Clear, blocked, 6000);
        Observe(HudPhase.Pause, blocked, 1000);
        Observe(HudPhase.Clear, blocked, 6000);
        Check(restored.Count == 0, "短暂无法证明空闲时，前后的空闲时间不得相加");
        Residue();
        Observe(HudPhase.Clear, blocked, 6000);
        Observe(HudPhase.Reset, [], 0);
        Refuse(blocked, "离线重连同一角色也不能沿用上次的阻塞记录");
        Residue();
        Observe(HudPhase.Clear, blocked, 6000);
        watch.Reset();
        Refuse(blocked, "关闭再开启恢复功能，先前证据失效");
        Start(healthy);
        Observe(HudPhase.Pause, blocked, 250);
        Observe(HudPhase.Occupied, blocked, 1000);
        Refuse(blocked, "其他窗口在交互前先取得的锁不能继承后来的事件凭据");
        Residue();
        Observe(HudPhase.Pause, healthy, 250);
        Refuse(blocked, "暂停期间消失后重现的锁不能继承事件凭据");
        Residue();
        Observe(HudPhase.Clear, blocked, 8000);
        Check(watch.Confirm(owner, HudPhase.Clear, blocked), "同一批原窗口最终确认通过");
        Check(!watch.Confirm(owner, HudPhase.Pause, blocked), "写入前突然有菜单时取消");
        Check(!watch.Confirm(owner, HudPhase.Occupied, blocked), "写入前又进入事件时取消");
        Check(!watch.Confirm(owner with { Territory = 201 }, HudPhase.Clear, blocked), "写入前切区取消");
        Check(!watch.Confirm(owner, HudPhase.Clear, filtered), "写入前过滤器变化取消");
        Check(!watch.Confirm(owner, HudPhase.Clear, blocked[1..]), "写入前少一个窗口也取消");
    }
}

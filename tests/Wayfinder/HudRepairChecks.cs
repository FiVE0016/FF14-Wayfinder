namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private sealed class HudProbe(HudKey[] windows) : IHudAccess
    {
        internal readonly Dictionary<HudKey, byte> Blocks = windows.ToDictionary(k => k, _ => (byte)1);
        internal readonly List<(string Step, HudKey Key)> Calls = [];
        internal (string Step, HudKey Key)? FailAt;
        internal Exception? Fault;

        private bool Visit(string step, HudKey key)
        {
            Calls.Add((step, key));
            if (FailAt != (step, key)) return true;
            if (Fault != null) throw Fault;
            return false;
        }

        public bool Ready(HudKey key) => Visit(nameof(Ready), key) && Blocks[key] == 1;

        public bool Release(HudKey key)
        {
            if (!Visit(nameof(Release), key) || Blocks[key] != 1) return false;
            Blocks[key] = 0;
            return true;
        }

        public bool Usable(HudKey key) => Visit(nameof(Usable), key) && Blocks[key] == 0;

        public void Undo(HudKey key)
        {
            Calls.Add((nameof(Undo), key));
            if (Blocks[key] != 0) throw new InvalidOperationException("回滚了未写入的窗口");
            Blocks[key] = 1;
        }
    }

    private static void HudRepairChecks()
    {
        HudKey[] targets =
        [
            new("_ActionBar", 55, 101, 201, 0, 0),
            new("_NaviMap", 30, 102, 202, 0, 0),
            new("_MainCommand", 45, 103, 203, 0, 0),
            new("_BagWidget", 26, 104, 204, 0, 0)
        ];
        var other = targets[0] with { Instance = 401, Root = 501 };
        HudKey[] windows = [other, .. targets];
        var probe = new HudProbe(windows);
        Check(!HudRepair.Apply([], probe) && probe.Calls.Count == 0, "没有目标时不访问任何窗口");

        Check(HudRepair.Apply(targets, probe) && targets.All(k => probe.Blocks[k] == 0) &&
            probe.Blocks[other] == 1, "仅解除指定实例，不改动同名同编号的另一实例");
        var expected = targets.Select(k => (nameof(IHudAccess.Ready), k))
            .Concat(targets.Select(k => (nameof(IHudAccess.Release), k)))
            .Concat(targets.Select(k => (nameof(IHudAccess.Usable), k)));
        Check(probe.Calls.SequenceEqual(expected), "全部预检通过后才逐一写入，写完统一回读，成功不回滚");

        void Failure(string step, int index, int changed, bool throws)
        {
            var access = new HudProbe(windows)
            {
                FailAt = (step, targets[index]),
                Fault = throws ? new InvalidOperationException("模拟窗口读取失败") : null
            };
            var reason = $"{step} 第 {index + 1} 项" + (throws ? "抛出异常" : "返回失败");
            bool? result = null;
            try { result = HudRepair.Apply(targets, access); }
            catch (Exception ex) when (ReferenceEquals(ex, access.Fault)) { }
            Check(throws ? result == null : result == false, reason + "时不报告成功并保留原始异常");
            var failedAt = access.Calls.IndexOf((step, targets[index]));
            Check(failedAt >= 0 && access.Calls.Skip(failedAt + 1).SequenceEqual(
                    targets.Take(changed).Reverse().Select(k => (nameof(IHudAccess.Undo), k))),
                reason + "后立即停止，仅按逆序回滚已改动窗口");
            Check(access.Blocks.Values.All(value => value == 1) &&
                access.Calls.All(call => call.Key != other), reason + "后恢复全部原值，未触及无关实例");
            if (step == nameof(IHudAccess.Ready))
                Check(access.Calls.All(call => call.Step == nameof(IHudAccess.Ready)),
                    "最后一项预检失败时也不得发生写入或回滚");
        }

        foreach (var throws in new[] { false, true })
        {
            Failure(nameof(IHudAccess.Ready), targets.Length - 1, 0, throws);
            Failure(nameof(IHudAccess.Release), 0, 0, throws);
            Failure(nameof(IHudAccess.Release), 2, 2, throws);
            Failure(nameof(IHudAccess.Usable), 1, targets.Length, throws);
        }
    }
}

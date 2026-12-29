using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace Wayfinder;

// Only scalar state crosses this boundary. An enabled module is a reason to
// give it time, never authority to select dialogue, pay or claim progress.
internal sealed class DailyModules
{
    private static readonly (string Name, string Id, string Title)[] Modules =
    [
        ("AutoTalkSkip", "m_3bfdc4dd", "对白"),
        ("AutoCutsceneSkip", "m_166f835b", "过场"),
        ("AutoQuestAccept", "m_8c0ee7c9", "接取"),
        ("AutoQuestComplete", "m_b781f96a", "交付"),
        ("AutoRequestItemSubmit", "m_e7abd129", "物品提交"),
        ("FastObjectInteract", "m_02098993", "快速交互"),
        ("OptimizedInteraction", "m_d9a80fa2", "交互优化"),
        ("AutoMount", "m_f171e3bb", "自动骑乘"),
        ("AutoDismount", "m_43e8e02c", "自动下骑"),
        ("InstantDismount", "m_4e112a52", "即刻下骑"),
        ("FasterTerritoryTransport", "m_b9d14f7e", "区域交通"),
        ("BetterTeleport", "m_e75725ac", "传送优化"),
        ("AutoHandleTeleportStuck", "m_4482e534", "传送恢复")
    ];
    private readonly HashSet<string> active = new(StringComparer.Ordinal);
    internal string Status { get; private set; } = "正在核对 Daily Routines。";
    internal bool Enabled(string name) => active.Contains(name);
    internal bool Refresh(bool cooperate, Func<string, bool?>? read)
    {
        active.Clear();
        var old = Status;
        if (!cooperate) Status = "Daily 协调已关闭，保留窗口与任务归属检查。";
        else if (read == null) Status = "Daily 接口不可用，按游戏窗口和任务进度执行。";
        else
        {
            List<string> names = [];
            var missing = 0;
            foreach (var (name, id, title) in Modules)
            {
                bool? state;
                try { state = read(name) ?? read(id); }
                catch (Exception) { state = null; }
                if (state == null) missing++;
                if (state != true) continue;
                names.Add(title);
                active.Add(name);
            }
            Status = names.Count == 0 ? missing == 0 ? "Daily 相关模块均未开启。" : "等待 Daily 返回模块状态。" :
                "Daily 已开启 · " + string.Join("、", names);
            if (missing != 0) Status += $"　{missing} 项未核实，按实际窗口判断。";
        }
        return old != Status;
    }
}

internal sealed class DailyCompatibility(IDalamudPluginInterface pi, IPluginLog log)
{
    private readonly ICallGateSubscriber<string, bool?> query =
        pi.GetIpcSubscriber<string, bool?>("DailyRoutines.IsModuleEnabled");
    private readonly DailyModules modules = new();
    private long next;
    private bool enabled;
    internal bool Enabled(string module) => modules.Enabled(module);
    internal string Status => modules.Status;

    internal void Poll(long now, bool cooperate, bool diagnostics)
    {
        if (now < next && enabled == cooperate) return;
        next = now + 2000;
        enabled = cooperate;
        bool changed;
        try { changed = modules.Refresh(cooperate, cooperate && query.HasFunction ? query.InvokeFunc : null); }
        catch (Exception) { changed = modules.Refresh(cooperate, null); }
        if (changed && diagnostics) log.Information("[WAYFINDER] [Daily 适配] {Status}", Status);
    }
}

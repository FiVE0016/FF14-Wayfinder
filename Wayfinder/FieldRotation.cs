using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace Wayfinder;

// One temporary Wrath override, never an edit to the saved rotation. A callback
// belongs to this registration alone, including during a plugin reload.
internal sealed class FieldRotation(IDalamudPluginInterface pi, IPluginLog log)
{
    private const string Prefix = "Wayfinder.FieldCombat";
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    private sealed class Lease(Assembly plugin, object provider, ICallGateProvider<int, string, object> callback,
        ICallGateSubscriber<Guid, object> release)
    {
        internal readonly Assembly Plugin = plugin;
        internal readonly object Provider = provider;
        internal readonly ICallGateProvider<int, string, object> Callback = callback;
        internal readonly ICallGateSubscriber<Guid, object> Release = release;
        internal Guid Id;
        private int ended = -1;
        internal bool Ended => Volatile.Read(ref ended) != -1;
        internal void Cancel(int reason, string _) => Volatile.Write(ref ended, reason);
    }

    private Lease? lease;
    private long next, nextWarm;
    private Task? warming;
    private bool withdrawn, original, releasing;
    internal string Status { get; private set; } = "使用普攻。";
    internal bool Active => lease != null || original;
    internal bool Withdrawn => withdrawn;

    private static object? Field(object target, string name) => target.GetType().GetField(name, Instance)?.GetValue(target);
    private static object? Property(object target, string name) => target.GetType().GetProperty(name, Instance)?.GetValue(target);
    private static object? Provider(Assembly plugin) =>
        plugin.GetType("WrathCombo.WrathCombo")?.GetField("P", Static)?.GetValue(null) is { } p ? Field(p, "IPC") : null;

    private bool Current(Assembly plugin) => pi.GetPlugin(plugin) is { IsLoaded: true, InternalName: "WrathCombo" };

    // Wrath can reuse a registration matching the display name. Do not write
    // to, or release, another plugin's token even if registration returned it.
    private static bool Owns(Lease l) => l.Id != Guid.Empty && Field(l.Provider, "Leasing") is { } leasing &&
        Field(leasing, "Registrations") is IDictionary registrations && registrations[l.Id] is { } entry &&
        Property(entry, "InternalPluginName") is "Wayfinder" && Property(entry, "IPCPrefixForCallback") is Prefix;

    // The current Wrath provider may synchronously refresh IPC status over
    // HTTP during registration. Only use a known warm status on the game thread.
    private bool Warm(Assembly plugin, object provider)
    {
        if (!Current(plugin) || !ReferenceEquals(Provider(plugin), provider) ||
            Field(provider, "Helper") is not { } helper) return false;
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (a.GetName().Name != "LocalToolkit" || pi.GetPlugin(a) is not { IsLoaded: true } ||
                a.GetType("LocalToolkit.WrathIpcStatus")?.GetField("patchedSession", Static)?.GetValue(null)
                    is not { } session || !ReferenceEquals(Property(session, "Helper"), helper)) continue;
            return Property(session, "Patch") is { } patch && Property(patch, "Installed") is true &&
                Property(session, "Cache") is { } cache && Property(cache, "Status")?.ToString() == "Enabled";
        }
        if (warming is { IsCompleted: false } || Field(helper, "_ipcEnabled") is not bool enabled) return false;
        var commons = AssemblyLoadContext.GetLoadContext(plugin)?.Assemblies.FirstOrDefault(a => a.GetName().Name == "ECommons");
        if (commons?.GetType("ECommons.Throttlers.EzThrottler")?.GetMethod("GetRemainingTime",
            [typeof(string), typeof(bool)])?.Invoke(null, ["ipcLastStatusChecked", false]) is not long ms) return false;
        if (ms > 0) return enabled && ms > 10_000;

        // In standalone Wrath 1.0.4.29 the initial status read does not start
        // its 45 minute timer. Use only that build's own background status
        // getter, just as Wrath does at startup. Never set or bypass its result.
        var now = Environment.TickCount64;
        if (now >= nextWarm && plugin.ManifestModule.ModuleVersionId == new Guid("484f5386-49db-45ed-99d9-5f49b28999f9") &&
            helper.GetType().GetProperty("IPCEnabled", Instance) is { CanRead: true } status)
        {
            nextWarm = now + 30_000;
            warming = Task.Run(() =>
            {
                try { _ = status.GetValue(helper); }
                catch (Exception) { /* Provider unloaded. Wait for a fresh observed status. */ }
            });
        }
        return false;
    }

    private static (int Key, int Manual)? Mode(object provider)
    {
        var api = provider.GetType().GetMethod("SetAutoRotationConfigState",
            [typeof(Guid), typeof(object), typeof(object)])?.ReturnType.Assembly;
        if (api?.GetName().Name != "WrathCombo.API" ||
            api.GetType("WrathCombo.API.Enum.AutoRotationConfigOption") is not { IsEnum: true } options ||
            api.GetType("WrathCombo.API.Enum.DPSRotationMode") is not { IsEnum: true } modes ||
            !Enum.TryParse(options, "DPSRotationMode", out var key) ||
            !Enum.TryParse(modes, "Manual", out var manual)) return null;
        return (Convert.ToInt32(key), Convert.ToInt32(manual));
    }

    private static bool Manual(ICallGateSubscriber<object, object> reader, (int Key, int Manual) mode) =>
        reader.HasFunction && reader.InvokeFunc(mode.Key) is IConvertible value && value.ToInt32(null) == mode.Manual;

    internal void Engage(long now)
    {
        if (releasing || withdrawn || now < next && lease?.Ended != true) return;
        next = now + 2500;
        try
        {
            var enabled = pi.GetIpcSubscriber<bool>("WrathCombo.GetAutoRotationState");
            var read = pi.GetIpcSubscriber<object, object>("WrathCombo.GetAutoRotationConfigState");
            if (lease is { } active)
            {
                if (active.Ended || !Current(active.Plugin) || !ReferenceEquals(Provider(active.Plugin), active.Provider) ||
                    !Owns(active) || !enabled.HasFunction || !enabled.InvokeFunc() ||
                    Mode(active.Provider) is not { } setting || !Manual(read, setting))
                    Withdraw();
                else next = now + 400;
                return;
            }

            if (original)
            {
                if (!enabled.HasFunction || !enabled.InvokeFunc()) Withdraw();
                else next = now + 400;
                return;
            }
            Status = "WrathCombo 未就绪，使用普攻。";
            var ready = pi.GetIpcSubscriber<bool>("WrathCombo.IPCReady");
            if (!ready.HasFunction || !ready.InvokeFunc() || !enabled.HasFunction) return;
            if (enabled.InvokeFunc())
            {
                original = true;
                next = now + 400;
                Status = "保留原有 WrathCombo 自动循环。";
                return;
            }

            var plugin = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "WrathCombo" && Current(a));
            if (plugin == null || Provider(plugin) is not { } provider || Mode(provider) is not { } mode ||
                !Warm(plugin, provider)) return;
            var register = pi.GetIpcSubscriber<string, string, string, Guid?>("WrathCombo.RegisterForLeaseWithCallback");
            var set = pi.GetIpcSubscriber<Guid, bool, int>("WrathCombo.SetAutoRotationState");
            var configure = pi.GetIpcSubscriber<Guid, object, object, int>("WrathCombo.SetAutoRotationConfigState");
            var release = pi.GetIpcSubscriber<Guid, object>("WrathCombo.ReleaseControl");
            if (!register.HasFunction || !set.HasFunction || !configure.HasFunction || !read.HasFunction || !release.HasAction) return;
            var callback = pi.GetIpcProvider<int, string, object>(Prefix + ".WrathComboCallback");
            var l = new Lease(plugin, provider, callback, release);
            callback.RegisterAction(l.Cancel);
            lease = l;
            l.Id = register.InvokeFunc("Wayfinder", "WAYFINDER 野外任务战斗", Prefix) ?? Guid.Empty;
            // In 1.0.4.29 a lease's state entry must exist before its first config
            // entry. Apply both in the same framework callback, rolling back either
            // failure before the provider gets another rotation tick.
            if (!Owns(l) || l.Ended || !Warm(plugin, provider) || enabled.InvokeFunc() ||
                set.InvokeFunc(l.Id, true) is not (0 or 13) || l.Ended ||
                configure.InvokeFunc(l.Id, mode.Key, mode.Manual) is not (0 or 13) ||
                l.Ended || !Manual(read, mode) || !enabled.InvokeFunc())
            {
                Withdraw();
                return;
            }
            Status = "已临时开启 WrathCombo 自动循环。";
            next = now + 400;
        }
        catch (Exception error)
        {
            log.Warning("[WAYFINDER] 循环协调不可用，改用普攻。{Error}", error.GetType().Name);
            Withdraw();
        }
    }

    private void Withdraw()
    {
        withdrawn = true;
        original = false;
        Status = "循环控制已撤销或不可用，本场改用普攻。";
        Release();
    }

    internal void RetryRelease(long now)
    {
        if (releasing && now >= next) Release();
    }

    internal void End(bool reset)
    {
        if (reset) withdrawn = false;
        // Revocation and target loss can arrive in the same framework tick.
        // Never re-enable a user's own rotation on the next mob in this fight.
        else if (lease?.Ended == true || original) withdrawn = true;
        if (!releasing && (original || lease != null)) next = 0;
        original = false;
        if (lease != null && (!releasing || Environment.TickCount64 >= next)) Release();
    }

    // ReleaseControl removes only this temporary override and reveals the
    // user's current preference, including changes made during combat.
    private void Release()
    {
        if (lease is not { } l) return;
        try
        {
            if (!l.Ended && Current(l.Plugin) && ReferenceEquals(Provider(l.Plugin), l.Provider) && Owns(l))
            {
                if (!l.Release.HasAction) throw new InvalidOperationException();
                l.Release.InvokeAction(l.Id);
                if (!l.Ended && Owns(l)) throw new InvalidOperationException();
            }
        }
        catch (Exception ex)
        {
            if (!releasing) log.Warning("[WAYFINDER] 将重试释放野外战斗循环。{Error}", ex.GetType().Name);
            releasing = true;
            next = Environment.TickCount64 + 1000;
            return;
        }
        releasing = false;
        lease = null;
        try { l.Callback.UnregisterAction(); }
        catch (Exception ex) { log.Warning("[WAYFINDER] 注销循环回调失败。{Error}", ex.GetType().Name); }
    }
}

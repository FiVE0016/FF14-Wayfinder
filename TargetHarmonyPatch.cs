using System.Security.Cryptography;
using Dalamud.Plugin;
using System.Reflection;
using System.Runtime.Loader;

namespace LocalToolkit;

internal sealed class TargetHarmonyPatch(MethodBase target, MethodInfo callback, string owner)
{
    private static readonly Guid HarmonyModule = new("dc2e7251-4b84-4883-90eb-eb05a041522c");
    private (object Harmony, MethodInfo Unpatch, MethodInfo Primary, MethodInfo? Finalizer)? binding;

    private const string HarmonyHash = "FD77B88724F4104440DF0CF979A851D35EEC75EA3A7E86297D04ABE47C71AFF6";
    private static Assembly? verifiedHarmony;

    // Both plugins and their replacement instances share the non-collectible
    // default context. Never put plugin callbacks or types into the shared cache.
    private const string SharedKey = "LocalToolkit.Harmony.Verified." + HarmonyHash;

    internal static Assembly LoadVerifiedHarmony()
    {
        if (Volatile.Read(ref verifiedHarmony) is { } cached) return cached;
        lock (string.Intern(SharedKey))
        {
            if (verifiedHarmony != null) return verifiedHarmony;
            var context = AssemblyLoadContext.Default;
            var assembly = context.Assemblies.SingleOrDefault(item => item.GetName().Name == "0Harmony");
            var domain = AppDomain.CurrentDomain;
            if (assembly != null && ReferenceEquals(domain.GetData(SharedKey), assembly) &&
                assembly.ManifestModule.ModuleVersionId == HarmonyModule)
                return verifiedHarmony = assembly;

            var directory = Path.GetDirectoryName(typeof(IDalamudPlugin).Assembly.Location);
            var path = assembly?.Location ?? (string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, "0Harmony.dll"));
            if (assembly != null && string.IsNullOrEmpty(path))
                throw new InvalidOperationException("已加载的 Harmony 组件无法核对来源。");
            // Only fall back when absent. Never replace a different host version.
            if (assembly != null || File.Exists(path))
            {
                using var stream = File.OpenRead(path!);
                VerifyImage(stream);
                assembly ??= context.LoadFromAssemblyPath(path!);
            }
            else
            {
                using var stream = typeof(TargetHarmonyPatch).Assembly.GetManifestResourceStream("LocalToolkit.Harmony.dll")
                    ?? throw new InvalidOperationException("未找到兼容的 Harmony 组件。");
                VerifyImage(stream);
                stream.Position = 0;
                assembly = context.LoadFromStream(stream);
            }
            if (assembly.GetName().Name != "0Harmony" || assembly.ManifestModule.ModuleVersionId != HarmonyModule ||
                AssemblyLoadContext.GetLoadContext(assembly) != context)
                throw new InvalidOperationException("Harmony 加载标识与已验证的版本不一致。");
            domain.SetData(SharedKey, assembly);
            Volatile.Write(ref verifiedHarmony, assembly);
            return assembly;
        }
    }

    private static void VerifyImage(Stream stream)
    {
        if (Convert.ToHexString(SHA256.HashData(stream)) != HarmonyHash)
            throw new InvalidOperationException("Harmony 文件与已验证的版本不一致。");
    }

    internal Assembly Assembly => target.DeclaringType!.Assembly;
    internal bool Installed { get; private set; }
    internal bool Owned => Installed && ReloadBridge.Owns(callback);

    internal static Assembly GetAssembly() => AssemblyLoadContext.Default.Assemblies.Single(
        assembly => assembly.GetName().Name == "0Harmony" && assembly.ManifestModule.ModuleVersionId == HarmonyModule);

    internal void Install(bool asTranspiler = false) => InstallCore(asTranspiler, asPostfix: false, finalizer: null);

    internal void InstallPostfix() => InstallCore(asTranspiler: false, asPostfix: true, finalizer: null);

    internal void InstallScoped(MethodInfo finalizer) => InstallCore(asTranspiler: false, asPostfix: false, finalizer);

    private void InstallCore(bool asTranspiler, bool asPostfix, MethodInfo? finalizer)
    {
        var assembly = LoadVerifiedHarmony();

        var harmonyType = assembly.GetType("HarmonyLib.Harmony", throwOnError: true)!;
        var methodType = assembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true)!;
        var harmony = Activator.CreateInstance(harmonyType, owner)!;
        var unpatch = harmonyType.GetMethod("Unpatch", [typeof(MethodBase), typeof(MethodInfo)])!;
        var install = harmonyType.GetMethod("Patch", [typeof(MethodBase), methodType, methodType, methodType, methodType])!;
        var route = ReloadBridge.Bind(callback, finalizer);
        var patchMethod = Activator.CreateInstance(methodType, route.Primary);
        binding = (harmony, unpatch, route.Primary, route.Finalizer);
        try
        {
            install.Invoke(harmony,
            [
                target,
                asTranspiler || asPostfix ? null : patchMethod,
                asPostfix ? patchMethod : null,
                asTranspiler ? patchMethod : null,
                route.Finalizer == null ? null : Activator.CreateInstance(methodType, route.Finalizer),
            ]);
            Installed = true;
        }
        catch
        {
            Remove();
            throw;
        }
    }

    internal void Remove()
    {
        Installed = false;
        if (binding is not { } current)
            return;
        if (current.Finalizer != null)
        {
            // Harmony rebuilds the replacement on every removal. Never leave a
            // finalizer without its prefix and __state during the intermediate rebuild.
            if (ReloadBridge.Owns(callback))
            {
                var harmony = current.Harmony.GetType();
                var kind = harmony.Assembly.GetType("HarmonyLib.HarmonyPatchType", true)!;
                harmony.GetMethod("Unpatch", [typeof(MethodBase), kind, typeof(string)])!
                    .Invoke(current.Harmony, [target, Enum.Parse(kind, "All"), owner]);
            }
        }
        else ReloadBridge.Unpatch(current.Harmony, current.Unpatch, target, current.Primary);
        binding = null;
    }
}

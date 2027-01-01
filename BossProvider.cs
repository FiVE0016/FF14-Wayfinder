using System.Reflection;
using Dalamud.Plugin;

namespace LocalToolkit;

internal static class BossProvider
{
    internal const string Original = "BossMod";
    internal const string Reborn = "BossModReborn";

    internal static bool IsBoss(Assembly assembly) =>
        !assembly.IsDynamic && assembly.GetName().Name is Original or Reborn;

    // A version alone is useful for installation advice, but adapters for
    // private fields must also match the exact module inspected for that version.
    internal static bool IsReborn39Or40Version(Version? version) =>
        version is { Major: 7, Minor: 5, Build: 8, Revision: 39 or 40 };

    internal static bool IsReborn39Or40(Assembly main) =>
        IsRebornBuild(main) && IsReborn39Or40Version(main.GetName().Version);

    internal static bool IsRebornBuild(Assembly main)
    {
        if (main.IsDynamic || main.GetName() is not { Name: Reborn,
                Version: { Major: 7, Minor: 5, Build: 8, Revision: var revision } }) return false;
        var id = main.ManifestModule.ModuleVersionId;
        return revision switch
        {
            37 => id == new Guid("ed61530f-2b02-4944-86b9-4ae8f60d0a81"),
            39 => id == new Guid("8adb4d55-1731-4318-815f-ee8b52974067"),
            40 => id == new Guid("aee26ea9-9a9b-4c77-b6f3-5646f406a83a"),
            _ => false,
        };
    }

    // Both plugins use the BossMod namespace. A previous assembly may survive an unload.
    internal static bool IsLoaded(IDalamudPluginInterface pi, Assembly assembly) =>
        IsBoss(assembly) && pi.GetPlugin(assembly) is { IsLoaded: true } plugin &&
        plugin.InternalName == assembly.GetName().Name;
}

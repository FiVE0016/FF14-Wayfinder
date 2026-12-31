using System.Reflection;
using Dalamud.Plugin;

namespace LocalToolkit;

internal static class BossProvider
{
    internal const string Original = "BossMod";
    internal const string Reborn = "BossModReborn";

    internal static bool IsBoss(Assembly assembly) =>
        !assembly.IsDynamic && assembly.GetName().Name is Original or Reborn;

    // Both plugins use the BossMod namespace. A previous assembly may survive an unload.
    internal static bool IsLoaded(IDalamudPluginInterface pi, Assembly assembly) =>
        IsBoss(assembly) && pi.GetPlugin(assembly) is { IsLoaded: true } plugin &&
        plugin.InternalName == assembly.GetName().Name;
}

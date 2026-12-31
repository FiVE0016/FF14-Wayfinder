using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace Wayfinder;

internal static unsafe class DiveGeometry
{
    private const uint Surface = 1u << 23;
    private const uint Underwater = 1u << 24;

    private static Vector3? Hit(Vector3 origin, Vector3 direction, float distance, uint material)
    {
        if (BGCollisionModule.MemberFunctionPointers.RaycastMaterialFilter == null) return null;
        var framework = Framework.Instance();
        if (framework == null) return null;
        var bg = framework->BGCollisionModule;
        if (bg == null || bg->ShuttingDown || bg->SceneManager == null || bg->LoadInProgressCounter != 0) return null;
        var filter = new RaycastMaterialFilter { Mask = material, Value = material };
        RaycastHit result = default;
        return bg->RaycastMaterialFilter(&result, &origin, &direction, distance, 1, (int*)&filter) &&
            (result.Material & material) == material && Expedition.Valid(result.Point) ? result.Point : null;
    }

    internal static WaterPassage? Probe(Vector3 point)
    {
        if (!Expedition.Valid(point) ||
            Hit(point + Vector3.UnitY * 450, -Vector3.UnitY, 500, Surface) is not { } top ||
            Hit(top - Vector3.UnitY * 36, Vector3.UnitY, 24, Underwater) is not { } lower) return null;
        return WaterPassage.Match(top, lower);
    }

    internal static WaterLayer Layer(Vector3 target)
    {
        if (Probe(target) is not { } pair || !pair.Under(target)) return WaterLayer.Unknown;
        // The dry room under a sea can have an opaque ceiling between it
        // and the dive layer. Do not force an entry through a solid roof.
        var height = pair.Below.Y - target.Y;
        return height > 2 && Hit(target + Vector3.UnitY, Vector3.UnitY, height - 1, 0x2000) != null
            ? WaterLayer.Dome : WaterLayer.Open;
    }

    internal static WaterPassage? Entrance(Vector3 target, Vector3 current, bool exiting, int skip)
    {
        foreach (var at in WaterPassage.Search(exiting ? current : target))
        {
            if (Probe(at) is not { } pair || skip-- > 0) continue;
            return pair;
        }
        return null;
    }
}

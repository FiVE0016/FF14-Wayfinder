using System.Numerics;
using System.Reflection;

namespace Wayfinder;

internal enum WaterLayer { Unknown, Dry, Dome, Open }

internal static class WaterRouting
{
    // Bind only the running map's current MTR scene. Neither the mesh nor
    // its reflection objects are cached across zone changes or provider reloads.
    internal static WaterLayer Probe(Assembly provider, Delegate handler, uint current, uint mesh, bool ready, Vector3 point)
    {
        if (!ready || current == 0 || current != mesh || !float.IsFinite(point.LengthSquared()) ||
            handler is not Func<(uint, bool, bool, bool, bool, float)> || handler.Target is not { } host ||
            handler.Method.Name != "MeshStatus" || host.GetType().FullName != "MappingTheRealm.LocalNavigation" ||
            handler.Method.Module.Assembly != provider || host.GetType().Assembly != provider ||
            provider.GetName() is not { Name: "MappingTheRealm", Version: { Major: 2, Minor: 0, Build: 0, Revision: 5 or 6 } })
            return WaterLayer.Unknown;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        bool? Read(string name) => host.GetType().GetMethod(name, flags, [typeof(Vector3)])?.Invoke(host, [point]) as bool?;
        return (Read("IsDivePosition"), Read("IsSubmergedLand")) switch
        {
            (true, false) => WaterLayer.Open,
            (false, true) => WaterLayer.Dome,
            (false, false) => WaterLayer.Dry,
            _ => WaterLayer.Unknown
        };
    }

    internal static bool NeedsGraph(bool inWater, WaterLayer layer) =>
        inWater || layer is WaterLayer.Open or WaterLayer.Dome;

    internal static bool MayContinue(bool mtr, bool diving, bool passenger, bool special, bool transformed) =>
        (!diving || mtr) && !passenger && !special && !transformed;
}

using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace Wayfinder;

// Framework thread only. Each probe uses the live scene, including the check before descent.
internal static unsafe class LandingGeometry
{
    private const float Layer = 1.25f;
    private const float Radius = .40f;
    private const float Rise = .36f;
    private const float Clearance = 3.50f;
    private const float Chest = 1.10f;

    private static BGCollisionModule* Scene()
    {
        if (BGCollisionModule.MemberFunctionPointers.RaycastMaterialFilter == null) return null;
        var framework = Framework.Instance();
        if (framework == null) return null;
        var bg = framework->BGCollisionModule;
        if (bg == null || bg->ShuttingDown || bg->SceneManager == null || bg->LoadInProgressCounter != 0)
            return null;
        return bg;
    }

    internal static bool Ready => Scene() != null;

    internal static bool ClearAim(Vector3 player, Vector3 point)
    {
        var bg = Scene();
        if (bg == null || !Expedition.Valid(player) || !Expedition.Valid(point)) return false;
        var from = player + Vector3.UnitY * Chest;
        var to = point + Vector3.UnitY * .25f;
        var delta = to - from;
        var length = delta.Length();
        return length > .1f && !Hit(bg, from, delta / length, length, out _) &&
            !Hit(bg, to, -delta / length, length, out _);
    }

    internal static bool ClearLaunch(Vector3 player, Vector3 target)
    {
        var bg = Scene();
        if (bg == null || !Expedition.Valid(player) || !Expedition.Valid(target) ||
            Probe(player, player) is not { } floor || Math.Abs(player.Y - floor.Y) > .65f) return false;
        var delta = target - player;
        delta.Y = 0;
        if (delta.LengthSquared() < 1) return false;
        var forward = Vector3.Normalize(delta);
        var side = Vector3.Cross(Vector3.UnitY, forward) * Radius;
        // Check overhead and the first ascending corridor. The navigation
        // provider still plans and checks the full route before moving.
        for (int i = -1; i <= 1; ++i)
        {
            var start = floor + Vector3.UnitY * Chest + side * i;
            if (Hit(bg, start, Vector3.UnitY, 5, out _) ||
                Hit(bg, start + Vector3.UnitY * 2, forward, 5, out _) ||
                Hit(bg, start, Vector3.Normalize(forward + Vector3.UnitY), 6, out _)) return false;
        }
        return true;
    }

    internal static Vector3? SearchSurface(Vector3 marker)
    {
        var bg = Scene();
        if (bg == null || !Expedition.Valid(marker) ||
            Hit(bg, marker + Vector3.UnitY * Layer, -Vector3.UnitY, 2 * Layer, out _) ||
            !Hit(bg, marker + Vector3.UnitY * 8.05f, -Vector3.UnitY, 8.05f, out var top) ||
            !Expedition.Valid(top.Point) || top.Point.Y - marker.Y is <= Layer or > 8) return null;
        // A separate floor underneath makes this an ambiguous multi-storey
        // target. A flat rooftop alone is insufficient evidence in that case.
        if (Hit(bg, top.Point - Vector3.UnitY * .15f, -Vector3.UnitY,
            top.Point.Y - marker.Y + Layer, out _)) return null;
        return Probe(top.Point, top.Point);
    }

    internal static Vector3? Probe(Vector3 requested, Vector3 actor)
    {
        if (!Expedition.Valid(requested) || !Expedition.Valid(actor)) return null;
        var bg = Scene();
        if (bg == null) return null;
        // Never snap to another XZ or use the flying player's altitude as the ground reference.
        requested.Y = actor.Y;
        if (!Support(bg, requested, Layer, out var foot)) return null;

        var chest = foot + Vector3.UnitY * Chest;
        var other = actor + Vector3.UnitY * Chest;
        var delta = other - chest;
        var length = delta.Length();
        if (length > .01f)
        {
            var axis = delta / length;
            // Some collision faces are one-sided.
            if (Hit(bg, chest, axis, length, out _) || Hit(bg, other, -axis, length, out _)) return null;
        }

        if (!Edge(bg, foot, Vector3.UnitX, out var east) || !Edge(bg, foot, -Vector3.UnitX, out var west) ||
            !Edge(bg, foot, Vector3.UnitZ, out var south) || !Edge(bg, foot, -Vector3.UnitZ, out var north))
            return null;
        // Test the combined grade too, so a diagonal slope cannot pass as two gentle inclines.
        float dx = east.Y - west.Y, dz = south.Y - north.Y;
        return dx * dx + dz * dz <= 4 * Rise * Rise ? foot : null;
    }

    private static bool Edge(BGCollisionModule* bg, Vector3 foot, Vector3 axis, out Vector3 side) =>
        Support(bg, foot + axis * Radius, Rise, out side) &&
        !Hit(bg, foot + Vector3.UnitY * Chest, axis, Radius, out _);

    private static bool Support(BGCollisionModule* bg, Vector3 point, float range, out Vector3 foot)
    {
        foot = point;
        // Probe from above, then back up from the actual floor to catch low ceilings.
        if (!Hit(bg, point + Vector3.UnitY * Clearance, -Vector3.UnitY, Clearance + range + .02f, out var hit) ||
            !Expedition.Valid(hit.Point) || MathF.Abs(hit.Point.Y - point.Y) > range ||
            MathF.Abs(hit.Point.X - point.X) > .02f || MathF.Abs(hit.Point.Z - point.Z) > .02f)
            return false;

        Vector3 a = hit.V1, b = hit.V2, c = hit.V3;
        // The surface and submerged swimming planes also carry the solid collision bit.
        if ((hit.Material & 0xffffff) is 0x00bc0d or 0x606400 &&
            MathF.Abs(a.Y - b.Y) < .02f && MathF.Abs(a.Y - c.Y) < .02f) return false;
        var normal = Vector3.Cross(b - a, c - a);
        var square = normal.LengthSquared();
        if (!float.IsFinite(square) || square < 1e-10f || normal.Y * normal.Y < .57f * square) return false;

        foot.Y = hit.Point.Y;
        return !Hit(bg, foot + Vector3.UnitY * .08f, Vector3.UnitY, Clearance - .08f, out _);
    }

    private static bool Hit(BGCollisionModule* bg, Vector3 origin, Vector3 direction, float distance,
        out RaycastHit result)
    {
        var filter = new RaycastMaterialFilter { Mask = 0x2000, Value = 0x2000 };
        RaycastHit hit = default;
        bool found = bg->RaycastMaterialFilter(&hit, &origin, &direction, distance, 1, (int*)&filter);
        result = hit;
        return found;
    }
}

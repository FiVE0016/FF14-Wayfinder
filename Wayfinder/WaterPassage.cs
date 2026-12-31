using System.Numerics;

namespace Wayfinder;

// Water entry and the underwater ceiling are different surfaces. Only a pair
// at the same horizontal coordinate can authorize a layer transition.
internal readonly record struct WaterPassage(Vector3 Surface, Vector3 Below)
{
    internal static WaterPassage? Match(Vector3 surface, Vector3 under)
    {
        if (!float.IsFinite(surface.LengthSquared() + under.LengthSquared()) ||
            MathF.Abs(surface.X - under.X) > .5f || MathF.Abs(surface.Z - under.Z) > .5f ||
            surface.Y - under.Y is < 12 or > 36) return null;
        return new(surface, under - Vector3.UnitY * 1.4f);
    }

    internal bool Under(Vector3 point) => point.Y < Below.Y + 1.4f;
    internal static bool Shore(Vector3 player, Vector3 probe, Vector3 floor) =>
        float.IsFinite(Vector3.DistanceSquared(player, floor)) &&
        floor.Y - player.Y is >= .3f and <= 4f && Vector3.DistanceSquared(player, floor) <= 10016 &&
        Vector2.DistanceSquared(new(floor.X, floor.Z), new(probe.X, probe.Z)) <= .01f;
    internal Vector3 Approach(bool surfacing) => surfacing ? Below : Surface;
    internal bool Ready(Vector3 actor, bool surfacing)
    {
        var delta = actor - Approach(surfacing);
        return delta.X * delta.X + delta.Z * delta.Z < 9f && MathF.Abs(delta.Y) < 3.5f;
    }

    internal static IEnumerable<Vector3> Search(Vector3 point)
    {
        yield return point;
        foreach (float r in new[] { 8f, 20f, 50f, 100f })
        for (int i = 0; i < 8; i++)
        {
            float a = MathF.PI * i / 4;
            yield return point + new Vector3(MathF.Cos(a) * r, 0, MathF.Sin(a) * r);
        }
    }
}

using System.Numerics;

namespace Wayfinder;

internal static class DirectRoute
{
    // Water-level map markers only carry X/Z. Navigation after a teleport
    // always starts from the live player, never from these display coordinates.
    internal static AetheryteQuote? Select(IEnumerable<AetheryteQuote> all, Objective target, FareMode fare)
    {
        if (!Enum.IsDefined(fare) || target.Territory == 0 ||
            !float.IsFinite(target.Position.LengthSquared())) return null;
        var pool = all.Where(q => q.Territory == target.Territory && q.Origin != target.Territory &&
            (fare != FareMode.FreeOnly || q.Cost == 0) && float.IsFinite(q.Position.LengthSquared()));
        float Squared(AetheryteQuote q) => Vector2.DistanceSquared(new(q.Position.X, q.Position.Z),
            new(target.Position.X, target.Position.Z));
        return (fare == FareMode.Cheapest
            ? pool.OrderBy(x => x.Cost).ThenBy(Squared)
            : pool.OrderBy(Squared).ThenBy(x => x.Cost)).ThenBy(x => x.Id).FirstOrDefault();
    }
}

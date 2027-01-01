using System.Text.Json;
using LocalToolkit;

namespace Wayfinder;

internal static class ProcurementPolicy
{
    internal static bool AllowVisitBackup(bool crystalFailed, bool tickets, bool alreadyTried,
        bool submitted, bool queued, bool unsettled) =>
        crystalFailed && tickets && !alreadyTried && !submitted && !queued && !unsettled;

    // CN's four district names can share a single World Visit pool.
    internal static bool InScope(uint origin, uint candidate, uint originDc, uint targetDc,
        uint region, bool otherDistricts) =>
        origin >= 1000 && candidate >= 1000 && region == 5 && originDc != 0 && originDc == targetDc &&
        (otherDistricts || SameDistrict(origin, candidate));

    internal static bool SameDistrict(uint origin, uint candidate)
    {
        if (origin == 0 || candidate == 0) return false;
        if (origin == candidate) return true;
        var district = new VisitWorld(origin, "").District;
        return district != "待核实" && district == new VisitWorld(candidate, "").District;
    }

    // World zero means that this is a divisible gil shop offer. Market rows
    // represent individual indivisible lots, even when their prices match.
    internal readonly record struct Quote(uint World, int Quantity, long Total, bool Hq)
    {
        internal bool Within(int missing, int cap, bool hqOnly) =>
            Quantity > 0 && Quantity <= missing && Total is > 0 and <= 999_999_999 &&
            cap is > 0 and <= 999_999_999 && Total <= (long)cap * Quantity && (!hqOnly || Hq);
    }

    internal readonly record struct Plan(long Cost, Quote First);

    internal static Plan? ForQuality(int missing, bool? hq, bool sameQuality, int cap, uint vendorUnit,
        Quote[] lots, uint here)
    {
        Plan? Price(bool? quality) => Cheapest(missing, quality == true, cap, vendorUnit,
            lots.Where(l => quality == null || l.Hq == quality), here);
        if (!sameQuality || hq != null) return Price(hq);
        var normal = Price(false);
        var high = Price(true);
        return normal == null || high?.Cost < normal.Value.Cost ? high : normal;
    }

    internal static Plan? Cheapest(int missing, bool hqOnly, int cap, uint vendorUnit, IEnumerable<Quote> lots, uint here)
    {
        if (missing is <= 0 or > 9999 || cap <= 0) return null;
        var best = new Plan?[missing + 1];
        best[0] = new(0, default);
        if (!hqOnly && vendorUnit > 0 && vendorUnit <= cap)
            for (int i = 1; i <= missing; ++i)
                best[i] = new((long)vendorUnit * i, new(0, i, (long)vendorUnit * i, false));

        // Descending quantities prevent reuse of a single listing. On ties
        // leave the shop or the local world ahead of remote offers.
        foreach (var lot in lots.Where(l => l.World != 0 && l.Within(missing, cap, hqOnly))
                     .OrderByDescending(l => l.World == here).ThenByDescending(l => l.Quantity))
        {
            for (int i = missing; i >= lot.Quantity; --i)
            {
                if (best[i - lot.Quantity] is not { } prev) continue;
                var sum = prev.Cost + lot.Total;
                if (best[i] is { } prior && prior.Cost <= sum) continue;
                // Check volatile stock before filling any remainder at a shop.
                best[i] = new(sum, prev.First.World != 0 ? prev.First : lot);
            }
        }
        return best[missing];
    }

    internal static Quote[] ReadQuotes(uint item, byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (!root.TryGetProperty("itemID", out var key) || key.GetUInt32() != item ||
            !root.TryGetProperty("listings", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("市场报价物品不符或缺失。");
        List<Quote> result = [];
        foreach (var row in list.EnumerateArray())
        {
            if (!row.TryGetProperty("worldID", out var w) || !w.TryGetUInt32(out var world) || world == 0 ||
                !row.TryGetProperty("quantity", out var q) || !q.TryGetInt32(out var qty) || qty is <= 0 or > 9999 ||
                !row.TryGetProperty("pricePerUnit", out var p) || !p.TryGetUInt32(out var price) || price == 0 ||
                !row.TryGetProperty("tax", out var t) || !t.TryGetUInt32(out var tax) ||
                !row.TryGetProperty("hq", out var quality) || quality.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                continue;
            var sum = (long)qty * price + tax;
            if (sum <= 999_999_999) result.Add(new(world, qty, sum, quality.GetBoolean()));
        }
        return result.ToArray();
    }

    internal static async Task<Quote[]?> Fetch(HttpClient client, uint item, CancellationToken token)
    {
        try
        {
            var url = $"https://universalis.app/api/v2/China/{item}?listings=9999&entries=0&fields=itemID,listings.pricePerUnit,listings.worldID,listings.tax,listings.hq,listings.quantity";
            var bytes = await client.GetByteArrayAsync(url, token).ConfigureAwait(false);
            return ReadQuotes(item, bytes);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or
            InvalidOperationException or InvalidDataException or FormatException or IOException) { return null; }
    }
}

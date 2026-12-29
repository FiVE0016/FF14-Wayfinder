using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina;
using Lumina.Excel.Sheets;
using Wayfinder;
using MapMarker = Lumina.Excel.Sheets.MapMarker;

var path = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("FFXIV_SQPACK");
if (args.Length > 1 || !Directory.Exists(path))
{
    Console.Error.WriteLine("请指定国服 game/sqpack 目录，或设置 FFXIV_SQPACK。");
    return 2;
}

var count = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
    count++;
}

using var game = new GameData(path, new LuminaOptions
{
    DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified
});
var sheet = game.Excel.GetSheet<Aetheryte>();
var markers = game.Excel.GetSubrowSheet<MapMarker>();
var sites = AetheryteTravel.Index(sheet, markers);
Check(sites.Count >= 107, "国服普通大水晶覆盖下降");
foreach (var row in sheet)
{
    if (!row.IsAetheryte || row.Invisible || row.PlaceName.ValueNullable?.Name.IsEmpty != false || row.Territory.RowId == 0)
    {
        Check(!sites.ContainsKey(row.RowId), $"城内水晶或无名地点混入直达列表 {row.RowId}");
        continue;
    }
    if (!sites.TryGetValue(row.RowId, out var dest)) throw new InvalidOperationException($"水晶缺少坐标 {row.RowId}");
    Check(dest.Id == row.RowId && dest.Territory == row.Territory.RowId &&
          dest.Name == row.PlaceName.Value.Name.ToString(), $"水晶地点误配 {row.RowId}");
    var map = row.Map.Value;
    var marker = markers.GetRow(map.MapMarkerRange).Single(m => m.DataType == 3 && m.DataKey.RowId == row.RowId);
    Check(Math.Abs((dest.Position.X + map.OffsetX) * map.SizeFactor / 100 + 1024 - marker.X) < .01f &&
          Math.Abs((dest.Position.Z + map.OffsetY) * map.SizeFactor / 100 + 1024 - marker.Y) < .01f,
          $"坐标不能回投至水晶 {row.RowId}");
}

Check(sites[2].Position == new Vector3(35, 0, 28), "城市地图比例");
Check(sites[8].Position == new Vector3(-82, 0, -.5f), "海都下层");
Check(sites[217].Position == Vector3.Zero, "九号解决方案的原点应当合法");
Check(Vector3.Distance(sites[216].Position, new(-24.44444f, 0, 7.22222f)) < .01f, "图莱尤拉地图偏移");
Check(sites[238].Position == new Vector3(788, 0, -236), "水果码头");

var site = sites[8];
TeleportInfo entry = new() { AetheryteId = 8, TerritoryId = site.Territory, GilCost = 325 };
AetheryteQuote? Read(TeleportInfo e, bool unlocked = true, uint owner = 900, ushort origin = 132)
    => AetheryteTravel.Quote(in e, site, owner, origin, unlocked);
var quote = Read(entry) ?? throw new InvalidOperationException("有效水晶缺失");
Check(quote.Id == 8 && quote.Origin == 132 && quote.Cost == 325 && quote.Owner == 900, "报价快照不完整");
Check(Read(entry, false) == null, "尚未解锁");
Check(Read(entry, owner: 0) == null && Read(entry, owner: 0xE0000000) == null, "无效角色");
Check(Read(entry, origin: 0) == null, "无效起点");
Check(Read(entry with { IsFavourite = true }) == quote, "优惠点不得二次折价");
Check(Read(entry with { IsFreeAetheryte = true }) == quote, "标记不能代替实际零报价");
foreach (var wrong in new[] {
    entry with { AetheryteId = 9 }, entry with { TerritoryId = 130 },
    entry with { Ward = 1 }, entry with { Plot = 1 }, entry with { SubIndex = 1 },
    entry with { SubIndex = 128 }, entry with { GilCost = uint.MaxValue }
})
    Check(Read(wrong) == null, "目标身份、住宅或异常价格未过滤");

var free = Read(entry with { GilCost = 0 })!;
Check(AetheryteTravel.Verify(free, [free], 0), "允许零报价");
Check(!AetheryteTravel.Verify(quote, [quote], 0), "禁付费不可发起普通付费传送");
Check(!AetheryteTravel.Verify(quote, [quote], 324), "超出预算");
Check(AetheryteTravel.Verify(quote, [quote], 325), "允许价格等于预算上限");
Check(!AetheryteTravel.Verify(quote, [], 325), "解锁列表变化后不得提交");
Check(!AetheryteTravel.Verify(quote, [quote, quote], 325), "重复行不得提交");
foreach (var changed in new[] {
    quote with { Owner = 901 }, quote with { Origin = 129 }, quote with { Territory = 130 },
    quote with { Id = 9 }, quote with { SubIndex = 1 }, quote with { Position = Vector3.One },
    quote with { Cost = 324 }, quote with { Cost = 326 }, free
})
    Check(!AetheryteTravel.Verify(quote, [changed], 500), "报价或身份变化未被拒绝");
Console.WriteLine($"PASS WayfinderAetheryte · {sites.Count} 个普通大水晶 · {count} 项");
return 0;

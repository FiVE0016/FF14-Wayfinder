using System.Runtime.CompilerServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal sealed unsafe partial class QuestCatalog
{
    internal static bool DeliveryJob(ClassJobCategory category, uint job) => Includes(category, job);
}

// Only the immutable, stage-specific recipe may be cached. Inventory, job and the
// quest's receipt flag can all change without advancing the journal sequence.
internal sealed record DeliveryRequirements(bool Reliable, bool JobKnown, bool JobAllowed, uint JobCategory,
    uint Recipient, string Reason, DeliveryRequirements.Line[] Items)
{
    internal sealed record Line(uint ItemId, string Name, int Required, int Owned, bool HqOnly, bool CanBuy)
    {
        internal int Missing => Math.Max(Required - Owned, 0);
        internal bool? PurchaseHq { get; init; }
        internal bool SameQuality { get; init; }
    }

    internal readonly record struct Ingredient(uint Item, int Amount, bool Hq, bool CombineQualities);
    internal sealed record Recipe(uint Recipient, bool ChecksReceipt, Ingredient[] Items);
    private static readonly ConditionalWeakTable<IDataManager, Dictionary<(uint, byte), Recipe?>> Recipes = new();

    internal static unsafe DeliveryRequirements? Read(IDataManager data, QuestEntry quest, uint job)
    {
        if (quest.Id is <= 0x10000 or > 0x1FFFF || quest.Sequence == 0) return null;
        var row = data.GetExcelSheet<Quest>().GetRowOrDefault(quest.Id);
        if (row == null) return null;
        var cache = Recipes.GetOrCreateValue(data);
        var key = (quest.Id, quest.Sequence);
        if (!cache.TryGetValue(key, out var recipe))
        {
            if (cache.Count >= 256) cache.Clear();
            recipe = Resolve(row.Value, quest.Sequence, path => data.GetFile(path)?.Data);
            cache[key] = recipe;
        }
        if (recipe == null) return null;
        var manager = QuestManager.Instance();
        if (manager == null) return null;
        byte? progress = null;
        foreach (ref readonly var work in manager->NormalQuests)
        {
            if (work.QuestId != (ushort)quest.Id) continue;
            if (progress.HasValue || work.Sequence != quest.Sequence || work.Variables.Length != 6) return null;
            progress = work.Variables[0];
        }
        if (progress == null) return null;
        var items = data.GetExcelSheet<Item>();
        return Check(row.Value, recipe, job, progress.Value, id => items.GetRowOrDefault(id), Count);
    }

    internal static Recipe? Resolve(Quest row, byte sequence, Func<string, byte[]?> load)
    {
        uint recipient = 0;
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.QuestUInt8A != 1 || !l.ItemBool || l.Listener == 0) continue;
            if (recipient != 0 || l.Listener is < 1000000 or >= 2000000) return null;
            recipient = l.Listener;
        }
        if (recipient == 0 || sequence == byte.MaxValue && row.TargetEnd.RowId != recipient) return null;

        Dictionary<string, uint> args = new(StringComparer.Ordinal);
        bool ordinary = false;
        foreach (var p in row.QuestParams)
        {
            var key = p.ScriptInstruction.ToString();
            var item = key.StartsWith("RITEM", StringComparison.Ordinal);
            if (!item && !key.StartsWith("ACTOR", StringComparison.Ordinal)) continue;
            if (!args.TryAdd(key, p.ScriptArg)) return null;
            ordinary |= item && p.ScriptArg is > 0 and < 1000000;
        }
        if (!ordinary) return null;
        var id = row.Id.ToString();
        var suffix = id.LastIndexOf('_');
        if (suffix <= 0) return null;
        var path = $"game_script/quest/{(ushort)row.RowId / 100:000}/{id}.luab".ToLowerInvariant();
        if (load(path) is not { } bytes) return null;
        return QuestQuizScript.Delivery(bytes, id[..suffix], sequence, recipient, args);
    }

    internal static DeliveryRequirements? Check(Quest quest, Recipe recipe, uint job, byte progress,
        Func<uint, Item?> find, Func<Item, (int Normal, int High)?> count)
    {
        if (recipe.ChecksReceipt && progress >> 4 != 0) return null;
        var category = quest.ClassJobCategory0;
        var group = category.ValueNullable;
        var required = quest.ClassJobRequired.RowId;
        var known = job is > 0 and <= 42 && quest.ClassJobCategory1.RowId == 0 &&
            (category.RowId == 0 || group.HasValue);
        var allowed = known && (required == 0 || required == job) &&
            (category.RowId == 0 || group is { } c && QuestCatalog.DeliveryJob(c, job));
        DeliveryRequirements Unknown(string reason) =>
            new(false, known, allowed, category.RowId, recipe.Recipient, reason, []);
        if (recipe.Items.Length == 0) return Unknown("交付还有额外条件，不能按普通物品采购。");
        var lines = new Line[recipe.Items.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            var part = recipe.Items[i];
            if (find(part.Item) is not { AlwaysCollectable: false } item || item.RowId != part.Item ||
                item.Name.IsEmpty || part.Hq && !item.CanBeHq)
                return Unknown($"物品 {part.Item} 的交付条件尚未核实。");
            if (count(item) is not { } quantities || quantities.Normal < 0 || quantities.High < 0)
                return Unknown($"正在核对{item.Name}的背包和兵装库数量。");
            var (normal, high) = quantities;
            var owned = Available(normal, high, part);
            var canBuy = !item.IsUntradable && !item.IsUnique && item.ItemSearchCategory.RowId > 0;
            var same = !part.CombineQualities && part.Amount > 1;
            lines[i] = new(part.Item, item.Name.ToString(), part.Amount, owned, part.Hq, canBuy)
            {
                SameQuality = same,
                PurchaseHq = part.Hq ? true : !item.CanBeHq ? false :
                    same && normal != high ? high > normal : null,
            };
        }
        var reason = !known ? "交付职业尚未核实。" : !allowed ? "当前职业不满足交付要求。" :
            string.Join("、", lines.Select(l => $"{l.Name}{(l.HqOnly ? " HQ" : "")} {l.Owned}/{l.Required}"));
        return new(true, known, allowed, category.RowId, recipe.Recipient, reason, lines);
    }

    private static unsafe (int Normal, int High)? Count(Item item)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null || InventoryManager.MemberFunctionPointers.GetInventoryContainer == null) return null;
        int normal = 0, high = 0;
        bool Scan(InventoryType type)
        {
            var bag = inventory->GetInventoryContainer(type);
            if (bag == null || !bag->IsLoaded || bag->Items == null || bag->Size is < 1 or > 256) return false;
            for (int i = 0; i < bag->Size; ++i)
            {
                ref readonly var slot = ref bag->Items[i];
                if (slot.IsSymbolic || slot.ItemId != item.RowId || slot.Quantity <= 0 ||
                    (slot.Flags & InventoryItem.ItemFlags.Collectable) != 0) continue;
                if ((slot.Flags & InventoryItem.ItemFlags.HighQuality) != 0) high += slot.Quantity;
                else normal += slot.Quantity;
            }
            return true;
        }
        if (!Scan(InventoryType.Inventory1) || !Scan(InventoryType.Inventory2) ||
            !Scan(InventoryType.Inventory3) || !Scan(InventoryType.Inventory4)) return null;
        if (item.EquipSlotCategory.RowId != 0)
        {
            InventoryType? armory = item.EquipSlotCategory.ValueNullable switch
            {
                { MainHand: > 0 } => InventoryType.ArmoryMainHand, { OffHand: > 0 } => InventoryType.ArmoryOffHand,
                { Head: > 0 } => InventoryType.ArmoryHead, { Body: > 0 } => InventoryType.ArmoryBody,
                { Gloves: > 0 } => InventoryType.ArmoryHands, { Legs: > 0 } => InventoryType.ArmoryLegs,
                { Feet: > 0 } => InventoryType.ArmoryFeets, { Ears: > 0 } => InventoryType.ArmoryEar,
                { Neck: > 0 } => InventoryType.ArmoryNeck, { Wrists: > 0 } => InventoryType.ArmoryWrist,
                { FingerL: > 0 } or { FingerR: > 0 } => InventoryType.ArmoryRings,
                _ => null,
            };
            if (armory == null || !Scan(armory.Value)) return null;
        }
        return (normal, high);
    }

    internal static int Available(int normal, int high, Ingredient part) =>
        part.Hq ? high : part.CombineQualities ? normal + high : Math.Max(normal, high);
}

internal static partial class QuestQuizScript
{
    // Match a complete IsQualified branch. RITEM arguments alone do not tell
    // which stage, actor, quantity, or quality is required. An item shortfall
    // must lead directly to QUALIFICATION_ITEM, optionally gated by UI8AH.
    internal static DeliveryRequirements.Recipe? Delivery(byte[] bytes, string owner, byte stage,
        uint actor, Dictionary<string, uint> args)
    {
        DeliveryRequirements.Recipe? result = null;
        bool visited = false;
        var valid = Scan(bytes, null, owner, (code, keys) =>
        {
            if (visited) throw new InvalidDataException();
            visited = true;
            result = Qualification(code, keys, stage, actor, args);
        });
        return valid == null ? null : result;
    }

    private static DeliveryRequirements.Recipe? Qualification(Word[] code, object?[] keys, byte stage,
        uint actor, Dictionary<string, uint> args)
    {
        bool Is(int i, Op op, int a, int b, int c) => code[i].Is(op, a, b, c);
        object? Key(int i) => code[i].C < 256 ? null : keys[code[i].C - 256];
        string? Get(int i, int a) => code[i] is { Kind: Op.Get, B: 0 } w && w.A == a ? Key(i) as string : null;
        bool Method(int i, int a, int b, string name) => code[i] is { Kind: Op.Self } w &&
            w.A == a && w.B == b && Key(i) as string == name;
        int Jump(int i) => code[i].Kind == Op.Jump ? i + 1 + code[i].Index - 131071 : -1;
        int ok = code.Length - 4;
        if (ok < 18 || !Method(0, 7, 0, "GetQuestId") || !Is(1, Op.Call, 7, 2, 2) ||
            !Method(2, 8, 1, "GetQuestSequence") || !Is(3, Op.Move, 10, 7, 0) || !Is(4, Op.Call, 8, 3, 2) ||
            !Is(ok, Op.LoadBool, 9, 1, 0) || code[ok + 1] is not { Kind: Op.LoadK, A: 10 } zero ||
            keys[zero.Index] as double? != 0 || !Is(ok + 2, Op.Return, 9, 3, 0) ||
            !Is(ok + 3, Op.Return, 0, 1, 0)) return null;
        var sequence = stage == byte.MaxValue ? "SEQ_FINISH" : $"SEQ_{stage}";
        for (int start = 5; start < ok;)
        {
            int end = Jump(start + 2);
            if (Get(start, 9) is not { } key || !key.StartsWith("SEQ_", StringComparison.Ordinal) ||
                !Is(start + 1, Op.Equal, 0, 8, 9) || end < start + 3 || end > ok) return null;
            if (key != sequence) { start = end; continue; }
            int p = start + 3;
            if (Get(p, 9) is not { } recipient || !recipient.StartsWith("ACTOR", StringComparison.Ordinal) ||
                args.GetValueOrDefault(recipient) != actor || !Is(p + 1, Op.Equal, 0, 3, 9) || Jump(p + 2) != ok)
                return null;
            p += 3;
            List<DeliveryRequirements.Ingredient> parts = [];
            int shortfall = -1;
            while (parts.Count < 5 && Method(p, 9, 1, "GetNumOfItems"))
            {
                if (Get(p + 1, 11) is not { } name || !name.StartsWith("RITEM", StringComparison.Ordinal) ||
                    args.GetValueOrDefault(name) is not (> 0 and < 1000000) ||
                    parts.Any(n => n.Item == args[name])) return null;
                var filter = Get(p + 2, 12);
                if (filter is not ("NUM_OF_ITEMS_FILTER_NQ_OR_HQ" or "NUM_OF_ITEMS_FILTER_NQ_AND_HQ" or
                        "NUM_OF_ITEMS_FILTER_HQ") || !Is(p + 3, Op.LoadBool, 13, 0, 0) ||
                    !Is(p + 4, Op.LoadBool, 14, 1, 0)) return null;
                // Additional arguments are materia / other constraints. A plain
                // market item must never satisfy this branch.
                if (code[p + 5].Kind == Op.LoadK) return new(actor, false, []);
                if (!Is(p + 5, Op.Call, 9, 6, 2) || code[p + 6] is not { Kind: Op.Less, B: 9 } lt ||
                    Key(p + 6) is not double amount || amount is < 1 or > 9999 || amount != (int)amount)
                    return null;
                parts.Add(new(args[name], (int)amount, filter == "NUM_OF_ITEMS_FILTER_HQ",
                    filter == "NUM_OF_ITEMS_FILTER_NQ_AND_HQ"));
                var target = Jump(p + 7);
                p += 8;
                if (lt.A == 0)
                {
                    if (target != ok || parts.Count > 1 && shortfall != p) return null;
                    break;
                }
                if (lt.A != 1 || target <= p || target >= end || shortfall != -1 && shortfall != target)
                    return null;
                shortfall = target;
            }
            if (parts.Count == 0 || shortfall > p) return null;
            var receipt = Method(p, 9, 1, "GetQuestUI8AH");
            if (receipt)
            {
                if (!Is(p + 1, Op.Move, 11, 7, 0) || !Is(p + 2, Op.Call, 9, 3, 2) ||
                    code[p + 3] is not { Kind: Op.Less, A: 0, B: 9 } ||
                    Key(p + 3) as double? != 1 || Jump(p + 4) != ok) return null;
                p += 5;
            }
            if (!Is(p, Op.LoadBool, 9, 0, 0) || Get(p + 1, 10) != "QUALIFICATION_ITEM" ||
                !Is(p + 2, Op.Return, 9, 3, 0) ||
                !(p + 3 == end || p + 4 == end && Jump(p + 3) == ok)) return null;
            return new(actor, receipt, parts.ToArray());
        }
        return null;
    }
}

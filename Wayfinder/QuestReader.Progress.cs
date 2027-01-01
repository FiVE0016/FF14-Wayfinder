using System.Text;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // Cache the mapping only. The six QuestWork bytes are read again every frame.
    // Neither the order of the Level rows nor the suffix of an ACTOR key is a bit index.
    internal static Site[] WithProgressFlags(Quest row, byte sequence, Site[] sites, Func<string, byte[]?> load)
    {
        var itemHunt = sites is [{ RewardItemId: > 0, EventItemId: > 0 }];
        var drops = sites.Length is >= 1 and <= 8 && sites.All(s => s.Drop != null);
        if (!drops && !itemHunt && (sites.Length is < 2 or > 8 || !sites.All(s => s.AllRequired))) return sites;
        try
        {
            var id = row.Id.ToString();
            var path = $"game_script/quest/{(ushort)row.RowId / 100:000}/{id}.luab".ToLowerInvariant();
            if (load(path) is not { Length: >= 12 and <= 1048576 } bytes) return sites;
            if (drops)
            {
                var counts = Announcement.Read(bytes, id[..id.LastIndexOf('_')], "GetTodoArgs", 3);
                if (counts == null) return sites;
                var slots = sites.Select(s => s.Drop!.Value.Slot).Distinct()
                    .ToDictionary(slot => slot, slot => counts.CountBinding(slot));
                // A shared nibble cannot prove two independent kills. Retain
                // the native marker-specific journal counts for those cases.
                return sites.Select(s => slots[s.Drop!.Value.Slot] is { } bound &&
                    slots.Values.Count(b => b?.Upper == bound.Upper) == 1
                    ? s with { HuntTotal = bound.Total, UpperCount = bound.Upper } : s).ToArray();
            }
            var announce = Announcement.Read(bytes, id[..id.LastIndexOf('_')]);
            if (announce == null) return sites;
            Dictionary<string, uint> actors = new(StringComparer.Ordinal);
            // A quest item can target an ENpc as well as a scene object.
            var prefix = sites[0].BaseId is >= 2000000 and < 3000000 ? "EOBJECT" : "ACTOR";
            foreach (var entry in row.QuestParams)
            {
                var key = entry.ScriptInstruction.ToString();
                if (key.StartsWith(prefix, StringComparison.Ordinal) && !actors.TryAdd(key, entry.ScriptArg))
                    return sites;
            }
            if (itemHunt)
            {
                var site = sites[0];
                var slot = SingleTodoSlot(row, sequence);
                var mask = announce.TriggerMask(sequence, actors, site.BaseId);
                if (slot < 0 || mask == 0 ||
                    Announcement.Read(bytes, id[..id.LastIndexOf('_')], "GetTodoArgs", 3)
                        ?.CountBinding(slot) is not { } binding) return sites;
                return [site with { CompletionMask = mask, HuntTotal = binding.Total, UpperCount = binding.Upper }];
            }
            var masks = announce.Masks(sequence, sites.Length, actors);
            // Repeated circles identify neither a total nor its progress slots.
            // Bind the live counter to the active TODO independently of its map links.
            Dictionary<uint,byte> gates = [];
            var upper = false;
            if (sites.All(s => s.Kind == GoalKind.Interact && s.EventItemId != 0) &&
                (masks.Count == 0 || sites.All(s => s.LevelId == sites[0].LevelId)))
            {
                var slot = SingleTodoSlot(row, sequence);
                if (slot < 0 || Announcement.Read(bytes, id[..id.LastIndexOf('_')], "GetTodoArgs", 3)
                        ?.CountBinding(slot) is not { } count || count.Total != sites.Length) return sites;
                upper = count.Upper;
                if (upper)
                {
                    // The ordinary Masks pattern tests the low nibble as its total.
                    if (masks.Count != 0) return sites;
                    masks = announce.ItemMasks(sequence, actors, gates);
                }
            }
            if (masks.Count != sites.Length || !sites.All(s => masks.ContainsKey(s.BaseId)) ||
                masks.Values.Distinct().Count() != sites.Length) return sites;
            return sites.Select(s => s with { CompletionMask = masks[s.BaseId],
                UpperCount = upper, ItemGate = gates.GetValueOrDefault(s.BaseId) }).ToArray();
        }
        catch (Exception)
        {
            // Missing, malformed or differently compiled scripts provide no evidence.
            return sites;
        }
    }

    // Read only direct IsAnnounce and GetTodoArgs bindings. Never execute Lua, open a
    // game VM, retain the asset, or infer a predicate from unrelated dialogue strings.
    private sealed class Announcement(uint[] code, object?[] constants)
    {
        private enum Op { Move = 0, LoadK, LoadBool, GetGlobal = 5, GetTable, SetTable = 9, Self = 11,
            Jump = 22, Equal, LessEqual = 25, Call = 28, Return = 30, Closure = 36 }
        private readonly record struct Instruction(uint Word)
        {
            internal Op Kind => (Op)(Word & 63);
            internal int A => (int)(Word >> 6) & 255;
            internal int B => (int)(Word >> 23);
            internal int C => (int)(Word >> 14) & 511;
            internal int Bx => (int)(Word >> 14);
            internal bool Is(Op op, int a, int b, int c) => Kind == op && A == a && B == b && C == c;
        }

        internal static Announcement? Read(byte[] bytes, string name, string method = "IsAnnounce", int arity = 5)
        {
            // Lua 5.1, little endian, 32-bit size_t and instructions, 64-bit numbers.
            if (!bytes.AsSpan(0, 12).SequenceEqual("\u001bLuaQ\0\u0001\u0004\u0004\u0004\b\0"u8)) return null;
            using var stream = new MemoryStream(bytes, 12, bytes.Length - 12, false);
            using var input = new BinaryReader(stream);
            int Count(int max)
            {
                var n = input.ReadInt32();
                return n >= 0 && n <= max ? n : throw new InvalidDataException();
            }
            void Skip(int size)
            {
                if (size > stream.Length - stream.Position) throw new EndOfStreamException();
                stream.Position += size;
            }
            string? Text(bool keep)
            {
                var length = Count(1048576);
                if (!keep || length == 0) { Skip(length); return null; }
                var text = input.ReadBytes(length - 1);
                if (input.ReadByte() != 0) throw new InvalidDataException();
                return Encoding.UTF8.GetString(text);
            }
            Announcement? result = null;
            void Function(int depth, bool selected)
            {
                if (depth > 12) throw new InvalidDataException();
                Text(false);
                Skip(9); // source line range and upvalue count
                var parameters = input.ReadByte();
                Skip(2);
                var keep = selected || depth == 1;
                var size = Count(65536);
                uint[] words = keep ? new uint[size] : [];
                if (!keep) Skip(size * 4);
                else for (int i = 0; i < size; i++) words[i] = input.ReadUInt32();
                var count = Count(16384);
                object?[] values = keep ? new object?[count] : [];
                for (int i = 0; i < count; i++)
                {
                    object? value = input.ReadByte() switch
                    {
                        0 => null, 1 => input.ReadByte() != 0, 3 => input.ReadDouble(), 4 => Text(keep),
                        _ => throw new InvalidDataException(),
                    };
                    if (keep) values[i] = value;
                }
                var children = Count(2048);
                int target = -1;
                if (selected)
                {
                    if (result != null || parameters != arity) throw new InvalidDataException();
                    result = new(words, values);
                }
                else if (keep)
                {
                    for (int i = 2; i < words.Length; i++)
                    {
                        var assign = new Instruction(words[i]);
                        if (assign.Kind != Op.SetTable || assign.B < 256 ||
                            values[assign.B - 256] as string != method) continue;
                        var source = new Instruction(words[i - 2]);
                        var closure = new Instruction(words[i - 1]);
                        if (target >= 0 || source.Kind != Op.GetGlobal || source.A != assign.A ||
                            values[source.Bx] as string != name || closure.Kind != Op.Closure ||
                            closure.A != assign.C || closure.Bx >= children) throw new InvalidDataException();
                        target = closure.Bx;
                    }
                }
                for (int i = 0; i < children; i++) Function(depth + 1, i == target);
                Skip(Count(65536) * 4);
                for (int n = Count(16384); n > 0; n--) { Text(false); Skip(8); }
                for (int n = Count(256); n > 0; n--) Text(false);
            }
            Function(0, false);
            return stream.Position == stream.Length ? result : null;
        }

        private Instruction At(int pc) => new(code[pc]);
        private bool Is(int pc, Op op, int a, int b, int c) => At(pc).Is(op, a, b, c);
        private int Jump(int pc) => At(pc).Kind == Op.Jump ? pc + 1 + At(pc).Bx - 131071 : -1;
        private object? Literal(int index) => index >= 256 ? constants[index - 256] : null;
        private bool Method(int pc, int result, int receiver, string name) =>
            At(pc) is { Kind: Op.Self } op && op.A == result && op.B == receiver && Literal(op.C) as string == name;
        private double? Number(int pc, int register) =>
            At(pc) is { Kind: Op.LoadK } op && op.A == register ? constants[op.Bx] as double? : null;
        private string? Branch(int pc, int register) =>
            At(pc) is { Kind: Op.GetTable, A: 7, B: 0 } op && Is(pc + 1, Op.Equal, 0, register, 7)
                ? Literal(op.C) as string : null;

        // Read the actual counter and total returned for this slot. The number
        // of map points, the number of spawns and the item stack size can all differ.
        internal (byte Total, bool Upper)? CountBinding(int slot)
        {
            if (code.Length < 18 || !Method(0, 3, 0, "GetQuestId") || !Is(1, Op.Call, 3, 2, 2) ||
                !Method(2, 4, 1, "GetQuestSequence") || !Is(3, Op.Move, 6, 3, 0) || !Is(4, Op.Call, 4, 3, 2) ||
                At(5) is not { Kind: Op.GetTable, A: 5, B: 0 } seq || Literal(seq.C) as string != "SEQ_0" ||
                !Is(6, Op.Equal, 0, 4, 5) || Jump(7) != 11 || Number(8, 5) != 0 || Number(9, 6) != 0 ||
                !Is(10, Op.Return, 5, 3, 0)) return null;
            for (var pc = 11; pc + 6 < code.Length; pc = Jump(pc + 1))
            {
                var next = Jump(pc + 1);
                if (At(pc) is not { Kind: Op.Equal, A: 0, B: 2 } test || next <= pc + 1 || next >= code.Length)
                    return null;
                if (Literal(test.C) is not double index || index != slot) continue;
                var upper = Method(pc + 2, 5, 1, "GetQuestUI8AH");
                if (next < pc + 7 || !upper && !Method(pc + 2, 5, 1, "GetQuestUI8AL") ||
                    !Is(pc + 3, Op.Move, 7, 3, 0) || !Is(pc + 4, Op.Call, 5, 3, 2) ||
                    Number(pc + 5, 6) is not double total || total is < 1 or > 15 || (byte)total != total ||
                    !Is(pc + 6, Op.Return, 5, 3, 0)) return null;
                return ((byte)total, upper);
            }
            return null;
        }

        private (int Start, int End)? SequenceBlock(byte sequence)
        {
            if (!Method(0, 5, 0, "GetQuestId") || !Is(1, Op.Call, 5, 2, 2) ||
                !Method(2, 6, 1, "GetQuestSequence") || !Is(3, Op.Move, 8, 5, 0) || !Is(4, Op.Call, 6, 3, 2)) return null;
            for (var step = 5; step + 2 < code.Length; step = Jump(step + 2))
            {
                var branch = Branch(step, 6);
                var end = Jump(step + 2);
                if (branch?.StartsWith("SEQ_", StringComparison.Ordinal) != true ||
                    end <= step + 2 || end > code.Length) return null;
                if (branch == $"SEQ_{sequence}") return (step + 3, end);
            }
            return null;
        }

        // The initial action and subsequent kills have independent journal fields.
        // Look up the exact actor branch; never infer the bit from the row order.
        internal byte TriggerMask(byte sequence, Dictionary<string, uint> actors, uint target)
        {
            if (SequenceBlock(sequence) is not (var start, var end)) return 0;
            byte mask = 0;
            for (var pc = start; pc < end; pc = Jump(pc + 2))
            {
                var next = Jump(pc + 2);
                if (next <= pc + 2 || next > end) return 0;
                if (Branch(pc, 3) is not { } key)
                {
                    if (Branch(pc, 4)?.StartsWith("ENEMY", StringComparison.Ordinal) != true) return 0;
                    continue;
                }
                if (mask != 0 || !actors.TryGetValue(key, out var actor) || actor != target ||
                    next < pc + 12 || !ClearBit(pc + 3, 7, out mask)) return 0;
            }
            return mask;
        }

        // Each object can have its own UI8xx < 1 guard before the bit check.
        // AH is the shared total. The last byte is reserved for completion bits.
        private byte Gate(int pc)
        {
            if (At(pc) is not { Kind: Op.Self, A: 8, B: 1 } read ||
                Literal(read.C) is not string name || name.Length != 13 ||
                !name.StartsWith("GetQuestUI8", StringComparison.Ordinal) ||
                name[^2] is < 'A' or > 'E' || name[^1] is not ('H' or 'L')) return 0;
            return (byte)((name[^2] - 'A') * 2 + (name[^1] == 'L' ? 1 : 0));
        }

        internal Dictionary<uint, byte> ItemMasks(byte sequence, Dictionary<string,uint> actors, Dictionary<uint,byte> gates)
        {
            if (SequenceBlock(sequence) is not (var begin, var end)) return [];
            Dictionary<uint, byte> masks = [];
            for (var pc = begin; pc < end; pc = Jump(pc + 2))
            {
                var next = Jump(pc + 2);
                if (next < pc + 5 || next > end) return [];
                var tail = next == end ? next : Jump(next - 1) == end ? next - 1 : -1;
                if (Branch(pc, 4) is { } enemy && enemy.StartsWith("ENEMY", StringComparison.Ordinal))
                {
                    if (tail != pc + 5 || !Is(pc + 3, Op.LoadBool, 7, 0, 0) || !Is(pc + 4, Op.Return, 7, 2, 0)) return [];
                    continue;
                }
                if (Branch(pc, 3) is not { } name || !actors.TryGetValue(name, out var actor)) return [];
                var start = pc + 3;
                var reg = 7;
                if (tail == start + 17)
                {
                    var gate = Gate(start + 1);
                    if (Number(start, 7) != 1 || gate == 0 || gates.ContainsValue(gate) ||
                        !Is(start + 2, Op.Move, 10, 5, 0) || !Is(start + 3, Op.Call, 8, 3, 2) ||
                        !Is(start + 4, Op.LessEqual, 0, 7, 8) || Jump(start + 5) != start + 8 ||
                        !Is(start + 6, Op.LoadBool, 9, 0, 0) || !Is(start + 7, Op.Return, 9, 2, 0)) return [];
                    gates.Add(actor, gate);
                    start += 8;
                    reg = 9;
                }
                if (tail != start + 9 || !ClearBit(start, reg, out var mask) || !masks.TryAdd(actor, mask)) return [];
            }
            return masks;
        }

        private bool ClearBit(int pc, int reg, out byte mask)
        {
            mask = 0;
            if (!Method(pc, reg, 1, "GetQuestBitFlag8") || !Is(pc + 1, Op.Move, reg + 2, 5, 0) ||
                Number(pc + 2, reg + 3) is not double bit || bit is < 1 or > 8 || bit != (int)bit ||
                !Is(pc + 3, Op.Call, reg, 4, 2) || At(pc + 4) is not { Kind: Op.Equal, A: 1 } test ||
                test.B != reg || Literal(test.C) is not false || Jump(pc + 5) != pc + 7 ||
                !Is(pc + 6, Op.LoadBool, reg, 0, 1) || !Is(pc + 7, Op.LoadBool, reg, 1, 0) ||
                !Is(pc + 8, Op.Return, reg, 2, 0)) return false;
            mask = (byte)(0x80 >> ((int)bit - 1));
            return true;
        }

        // Accept only a direct sequence branch followed by distinct actor branches.
        // The gate must reject a full count, then announce exactly when this bit is clear.
        internal Dictionary<uint, byte> Masks(byte sequence, int count, Dictionary<string, uint> actors)
        {
            if (SequenceBlock(sequence) is not (var start, var end)) return [];
            Dictionary<uint, byte> masks = [];
            for (int pc = start; pc < end && masks.Count < count; pc = Jump(pc + 2))
            {
                var name = Branch(pc, 3);
                if (name == null || !actors.TryGetValue(name, out var actor) ||
                    Jump(pc + 2) < pc + 20 || pc + 20 > end ||
                    Number(pc + 3, 7) != count || !Method(pc + 4, 8, 1, "GetQuestUI8AL") ||
                    !Is(pc + 5, Op.Move, 10, 5, 0) || !Is(pc + 6, Op.Call, 8, 3, 2) ||
                    !Is(pc + 7, Op.LessEqual, 0, 7, 8) || Jump(pc + 8) != pc + 11 ||
                    !Is(pc + 9, Op.LoadBool, 9, 0, 0) || !Is(pc + 10, Op.Return, 9, 2, 0) ||
                    !ClearBit(pc + 11, 9, out var mask) || !masks.TryAdd(actor, mask)) return [];
            }
            return masks;
        }
    }
}

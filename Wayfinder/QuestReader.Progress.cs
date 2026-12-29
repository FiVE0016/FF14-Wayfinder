using System.Text;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // Cache the mapping only. The six QuestWork bytes are read again every frame.
    // Neither the order of the Level rows nor the suffix of an ACTOR key is a bit index.
    internal static Site[] WithProgressFlags(Quest row, byte sequence, Site[] sites, Func<string, byte[]?> load)
    {
        if (sites.Length is < 2 or > 8 || !sites.All(s => s.AllRequired)) return sites;
        try
        {
            var id = row.Id.ToString();
            var path = $"game_script/quest/{(ushort)row.RowId / 100:000}/{id}.luab".ToLowerInvariant();
            if (load(path) is not { Length: >= 12 and <= 1048576 } bytes) return sites;
            var announce = Announcement.Read(bytes, id[..id.LastIndexOf('_')]);
            if (announce == null) return sites;
            Dictionary<string, uint> actors = new(StringComparer.Ordinal);
            foreach (var entry in row.QuestParams)
            {
                var key = entry.ScriptInstruction.ToString();
                if (key.StartsWith(sites[0].Kind == GoalKind.Interact ? "EOBJECT" : "ACTOR", StringComparison.Ordinal) && !actors.TryAdd(key, entry.ScriptArg))
                    return sites;
            }
            var masks = announce.Masks(sequence, sites.Length, actors);
            if (masks.Count != sites.Length || !sites.All(s => masks.ContainsKey(s.BaseId)) ||
                masks.Values.Distinct().Count() != sites.Length) return sites;
            return sites.Select(s => s with { CompletionMask = masks[s.BaseId] }).ToArray();
        }
        catch (Exception)
        {
            // Missing, malformed or differently compiled scripts provide no evidence.
            return sites;
        }
    }

    // Read only the compiler's direct "IsAnnounce" binding. Never execute Lua, open a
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

        internal static Announcement? Read(byte[] bytes, string name)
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
                    if (result != null || parameters != 5) throw new InvalidDataException();
                    result = new(words, values);
                }
                else if (keep)
                {
                    for (int i = 2; i < words.Length; i++)
                    {
                        var assign = new Instruction(words[i]);
                        if (assign.Kind != Op.SetTable || assign.B < 256 ||
                            values[assign.B - 256] as string != "IsAnnounce") continue;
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

        // Accept only a direct sequence branch followed by distinct actor branches.
        // The gate must reject a full count, then announce exactly when this bit is clear.
        internal Dictionary<uint, byte> Masks(byte sequence, int count, Dictionary<string, uint> actors)
        {
            if (!Method(0, 5, 0, "GetQuestId") || !Is(1, Op.Call, 5, 2, 2) ||
                !Method(2, 6, 1, "GetQuestSequence") || !Is(3, Op.Move, 8, 5, 0) || !Is(4, Op.Call, 6, 3, 2)) return [];
            int step = 5;
            while (Branch(step, 6) != $"SEQ_{sequence}")
            {
                if (Branch(step, 6)?.StartsWith("SEQ_", StringComparison.Ordinal) != true ||
                    Jump(step + 2) <= step + 2) return [];
                step = Jump(step + 2);
            }
            var end = Jump(step + 2);
            if (end > code.Length) return [];
            Dictionary<uint, byte> masks = [];
            for (int pc = step + 3; pc < end && masks.Count < count; pc = Jump(pc + 2))
            {
                var name = Branch(pc, 3);
                if (name == null || !actors.TryGetValue(name, out var actor) ||
                    Jump(pc + 2) < pc + 20 || pc + 20 > end ||
                    Number(pc + 3, 7) != count || !Method(pc + 4, 8, 1, "GetQuestUI8AL") ||
                    !Is(pc + 5, Op.Move, 10, 5, 0) || !Is(pc + 6, Op.Call, 8, 3, 2) ||
                    !Is(pc + 7, Op.LessEqual, 0, 7, 8) || Jump(pc + 8) != pc + 11 ||
                    !Is(pc + 9, Op.LoadBool, 9, 0, 0) || !Is(pc + 10, Op.Return, 9, 2, 0) ||
                    !Method(pc + 11, 9, 1, "GetQuestBitFlag8") || !Is(pc + 12, Op.Move, 11, 5, 0) ||
                    Number(pc + 13, 12) is not double bit || bit is < 1 or > 8 || bit != (int)bit ||
                    !Is(pc + 14, Op.Call, 9, 4, 2) || At(pc + 15) is not { Kind: Op.Equal, A: 1, B: 9 } test ||
                    Literal(test.C) is not false || Jump(pc + 16) != pc + 18 ||
                    !Is(pc + 17, Op.LoadBool, 9, 0, 1) || !Is(pc + 18, Op.LoadBool, 9, 1, 0) ||
                    !Is(pc + 19, Op.Return, 9, 2, 0) || !masks.TryAdd(actor, (byte)(0x80 >> ((int)bit - 1)))) return [];
            }
            return masks;
        }
    }
}

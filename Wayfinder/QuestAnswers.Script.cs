using System.Text;
using System.Text.RegularExpressions;

namespace Wayfinder;

// Structural evidence only. No Lua execution, no script asset retained. The caller still
// verifies quest ownership, complete localized question/answer keys, settings and risk.
internal static partial class QuestQuizScript
{
    private enum Op
    {
        Move, LoadK, LoadBool, LoadNil, Global = 5, Get, Set = 9, New, Self,
        Jump = 22, Equal, Less, LessEqual, Call = 28, Return = 30, SetList = 34, Closure = 36,
    }

    private readonly record struct Word(uint Bits)
    {
        internal Op Kind => (Op)(Bits & 63);
        internal int A => (int)(Bits >> 6) & 255;
        internal int B => (int)(Bits >> 23);
        internal int C => (int)(Bits >> 14) & 511;
        internal int Index => (int)(Bits >> 14);
        internal bool Is(Op op, int a, int b, int c) => Kind == op && A == a && B == b && C == c;
    }

    internal static Dictionary<string, string> Read(byte[] bytes,
        Func<string, IReadOnlySet<string>, bool>? accepts = null)
        => Scan(bytes, accepts, null, null) ?? [];

    // Delivery and quiz bindings use the same bounded reader. Never interpret the
    // scene or retain its bytes. Only visit the named method on this quest class.
    private static Dictionary<string, string>? Scan(byte[] bytes,
        Func<string, IReadOnlySet<string>, bool>? accepts, string? owner, Action<Word[], object?[]>? qualified)
    {
        if (bytes is not { Length: >= 12 and <= 1048576 } ||
            !bytes.AsSpan(0, 12).SequenceEqual("\u001bLuaQ\0\u0001\u0004\u0004\u0004\b\0"u8)) return null;
        try
        {
            using var stream = new MemoryStream(bytes, 12, bytes.Length - 12, false);
            using var reader = new BinaryReader(stream);
            int Count(int max)
            {
                var n = reader.ReadInt32();
                return n >= 0 && n <= max ? n : throw new InvalidDataException();
            }
            void Skip(int n)
            {
                if (n > stream.Length - stream.Position) throw new EndOfStreamException();
                stream.Position += n;
            }
            string Text()
            {
                var size = Count(1048576);
                if (size == 0) return "";
                var data = reader.ReadBytes(size - 1);
                if (reader.ReadByte() != 0) throw new InvalidDataException();
                return Encoding.UTF8.GetString(data);
            }

            Dictionary<string, string> result = [];
            HashSet<string> seen = [];
            int functions = 2048, references = 256;
            void Function(int depth, bool scene, bool qualification = false)
            {
                if (depth > 12 || --functions < 0) throw new InvalidDataException();
                Skip(Count(1048576));
                Skip(9);
                int arity = reader.ReadByte();
                Skip(2);
                var code = new Word[Count(65536)];
                for (int i = 0; i < code.Length; i++) code[i] = new(reader.ReadUInt32());
                var keys = new object?[Count(16384)];
                for (int i = 0; i < keys.Length; i++)
                    keys[i] = reader.ReadByte() switch
                    {
                        0 => null, 1 => reader.ReadByte() != 0, 3 => reader.ReadDouble(), 4 => Text(),
                        _ => throw new InvalidDataException(),
                    };
                var children = Count(2048);
                if (qualification)
                {
                    if (arity != 7) throw new InvalidDataException();
                    qualified!(code, keys);
                }
                int check = -1;
                HashSet<int> scenes = [];
                var scan = new Scene(code, keys);
                for (int i = 0; i < code.Length; i++)
                {
                    var x = code[i];
                    if (qualified != null)
                    {
                        if (depth != 1) break;
                        if (i >= 2 && x.Kind == Op.Set && x.B >= 256 && keys[x.B - 256] as string == "IsQualified" &&
                            code[i - 2].Kind == Op.Global && code[i - 2].A == x.A &&
                            keys[code[i - 2].Index] as string == owner && code[i - 1].Kind == Op.Closure &&
                            code[i - 1].A == x.C)
                        {
                            if (check >= 0 || code[i - 1].Index >= children) throw new InvalidDataException();
                            check = code[i - 1].Index;
                        }
                        continue;
                    }
                    if (depth == 1 && i >= 2 && x.Kind == Op.Set && x.B >= 256 &&
                        keys[x.B - 256] is string label && label.Length == 12 &&
                        label.StartsWith("OnScene", StringComparison.Ordinal) && int.TryParse(label.AsSpan(7), out _) &&
                        code[i - 2].Kind == Op.Global && code[i - 2].A == x.A &&
                        code[i - 1].Kind == Op.Closure && code[i - 1].A == x.C)
                        scenes.Add(code[i - 1].Index);

                    if (x.Kind != Op.Get || x.C < 256 || keys[x.C - 256] is not string question ||
                        question.Length > 128 || !question.Contains("_Q", StringComparison.Ordinal) ||
                        !Regex.IsMatch(question, @"\ATEXT_[A-Z0-9_]+_Q[0-9]+_[0-9]+_[0-9]+\z")) continue;
                    if (--references < 0) throw new InvalidDataException();
                    if (!seen.Add(question)) result.Remove(question);
                    else if (scene && scan.Solve(i, question, accepts) is { } answer) result.Add(question, answer);
                }
                for (int i = 0; i < children; i++) Function(depth + 1, scenes.Contains(i), i == check);
                Skip(Count(65536) * 4);
                for (int n = Count(16384); n > 0; n--) { Skip(Count(1048576)); Skip(8); }
                for (int n = Count(256); n > 0; n--) Skip(Count(1048576));
            }
            Function(0, false);
            return stream.Position == stream.Length ? result : null;
        }
        catch (Exception)
        {
            // Incomplete, unsupported or differently compiled scripts provide no evidence.
            return null;
        }
    }

    private sealed class Scene(Word[] code, object?[] keys)
    {
        private object? Value(int i) => code[i].C >= 256 ? keys[code[i].C - 256] : null;
        private string? Text(int i) => Value(i) as string;
        private int Jump(int i) => code[i].Kind == Op.Jump ? i + 1 + code[i].Index - 131071 : -1;
        private bool Get(int i, int a, int b) => code[i].Kind == Op.Get && code[i].A == a && code[i].B == b;
        private bool Global(int i, int a, string name) =>
            code[i].Kind == Op.Global && code[i].A == a && keys[code[i].Index] as string == name;
        private bool Load(int i, int a, double n) =>
            code[i].Kind == Op.LoadK && code[i].A == a && keys[code[i].Index] as double? == n;
        private bool Compare(int i, Op op, int a, int b, double n) =>
            code[i].Kind == op && code[i].A == a && code[i].B == b && Value(i) as double? == n;

        // Require straight-line spoken feedback on every branch. No other menus,
        // navigation, transactions, event cancellation, arbitrary calls or branch tests.
        private bool Dialogue(int start, int end, int register, bool requireSpeech = true)
        {
            if (end < start || end - start > 256 || end > code.Length) return false;
            bool spoken = false;
            for (int i = start; i < end; i++)
            {
                int a = code[i].A;
                if (code[i].Kind != Op.Self || a < register || Text(i) is not ("Talk" or "SystemTalk" or
                    "Wait" or "PlayActionTimeline" or "WaitForActionTimeline" or "CancelActionTimeline" or
                    "CancelActionTimelineAll" or "LookAt" or "AutoShake")) return false;
                bool speech = Text(i) is "Talk" or "SystemTalk";
                int lines = 0;
                while (++i < end && code[i].Kind != Op.Call)
                {
                    var x = code[i];
                    if (x.A < a + 2 || x.Kind is not (Op.Get or Op.LoadK or Op.Move or Op.LoadBool or Op.LoadNil) ||
                        x.Kind == Op.LoadBool && x.C != 0) return false;
                    if (x.Kind == Op.Get && x.B == 0 && Text(i)?.StartsWith("TEXT_", StringComparison.Ordinal) == true)
                        lines++;
                }
                if (i >= end || code[i].A != a || code[i].C != 1 || lines != (speech ? 1 : 0)) return false;
                spoken |= speech;
            }
            return spoken || !requireSpeech;
        }

        internal string? Solve(int q, string question, Func<string, IReadOnlySet<string>, bool>? accepts)
        {
            if (q < 1 || q + 12 >= code.Length) return null;
            int r = code[q - 1].A;
            if (r < 3 || code[q - 1].Kind != Op.Self || code[q - 1].B != 0 || Text(q - 1) != "Menu" ||
                !Get(q, r + 2, 0)) return null;
            var prefix = question[..question.LastIndexOf("_Q", StringComparison.Ordinal)];
            bool Answer(int i, int a) => Get(i, a, 0) && Text(i) is { Length: <= 128 } key &&
                key.StartsWith(prefix + "_A", StringComparison.Ordinal) &&
                Regex.IsMatch(key[prefix.Length..], @"\A_A[0-9]+_[0-9]+_[0-9]+\z");
            HashSet<string> options = [];
            bool Accepted() => accepts == null || accepts(question, new HashSet<string>(options));
            if (code[q + 1].Kind != Op.Global)
            {
                // Fixed Menu(q, a, b, c). Each ordinal has an explicit equality test
                // and dialogue. Exactly two return to this Menu, one exits the loop.
                for (int n = 1; n <= 3; n++)
                    if (!Answer(q + n, r + 2 + n) || !options.Add(Text(q + n)!)) return null;
                if (!code[q + 4].Is(Op.Call, r, 6, 2) || !Accepted()) return null;
                int p = q + 5, exit = -1;
                string? answer = null;
                for (int n = 1; n <= 3; n++)
                {
                    if (!Compare(p, Op.Equal, 0, r, n)) return null;
                    int next = Jump(p + 1);
                    if (n == 3 ? next != q - 1 : next <= p + 2) return null;
                    p += 2;
                    int start = p;
                    while (p < code.Length && p - start <= 256 && code[p].Kind != Op.Jump) p++;
                    if (p >= code.Length || !Dialogue(start, p, r + 1)) return null;
                    if (Jump(p) != q - 1)
                    {
                        if (answer != null || Jump(p) <= p) return null;
                        exit = Jump(p);
                        answer = Text(q + n);
                    }
                    p++;
                    while (p < code.Length && Jump(p) == q - 1) p++;
                    if (n < 3 && p != next) return null;
                }
                return exit == p && p < code.Length ? answer : null;
            }

            // Menu(q, unpack(choices)). Verify construction, rejection of zero, and
            // bounds before following the selected entry by key, never by UI position.
            if (!Global(q + 1, r + 3, "unpack") || !code[q + 3].Is(Op.Call, r + 3, 2, 0) ||
                !code[q + 4].Is(Op.Call, r, 0, 2)) return null;
            int table = code[q + 2].B;
            if (!code[q + 2].Is(Op.Move, r + 4, table, 0)) return null;
            if (table == r - 2)
            {
                if (q < 7 || !code[q - 7].Is(Op.New, table, 3, 0) || !code[q - 3].Is(Op.SetList, table, 3, 1) ||
                    !code[q - 2].Is(Op.LoadNil, table + 1, table + 1, 0)) return null;
                for (int n = 1; n <= 3; n++)
                    if (!Answer(q - 7 + n, table + n) || !options.Add(Text(q - 7 + n)!)) return null;
                return Accepted() ? DirectRemoval(q, table, r, options, true) : null;
            }
            if (table != r - 1 && table != r - 3) return null;
            int init = table == r - 1 ? q - 17 : q - 22;
            if (init < 0 || !code[init].Is(Op.New, table, 0, 0)) return null;
            for (int i = init + 1; i < init + 16; i += 5)
            {
                if (!Global(i, table + 1, "table") || !Get(i + 1, table + 1, table + 1) || Text(i + 1) != "insert" ||
                    !code[i + 2].Is(Op.Move, table + 2, table, 0) || !Answer(i + 3, table + 3) ||
                    !options.Add(Text(i + 3)!) || !code[i + 4].Is(Op.Call, table + 1, 3, 1)) return null;
            }
            if (!Accepted()) return null;
            if (table == r - 1) return DirectRemoval(q, table, r, options, false);

            int flag = r - 2, index = r - 1;
            if (!Load(q - 6, flag, 0) || !code[q - 5].Is(Op.LoadNil, index, index, 0) ||
                !Dialogue(q - 4, q - 1, r, false) || !code[q + 5].Is(Op.Move, index, r, 0) ||
                !Compare(q + 6, Op.Equal, 1, index, 0) || Jump(q + 7) != q - 1 ||
                Jump(q + 8) != q + 10 || Jump(q + 9) != q - 1) return null;
            int test = q + 10;
            while (test < code.Length && test - q <= 32 && code[test].Kind != Op.LessEqual) test++;
            if (test + 4 >= code.Length || !Dialogue(q + 10, test, r, false) ||
                code[test].Kind != Op.LessEqual || code[test].A != 0 || code[test].C != index ||
                code[test].B < 256 || keys[code[test].B - 256] as double? != 1 ||
                !Compare(test + 2, Op.LessEqual, 0, index, 3)) return null;
            int end = Jump(test + 1);
            if (end != Jump(test + 3) || end >= code.Length || end <= test + 20 || end - test > 512) return null;

            // Two specific entries share a retry branch. Only the third entry sets
            // the success flag. Both paths remove exactly the chosen option.
            int remove = end - 5;
            string? Branch(int i, int a) => code[i].Is(Op.Get, r, table, index) && Get(i + 1, r + 1, 0) &&
                code[i + 2].Is(Op.Equal, a, r, r + 1) ? Text(i + 1) : null;
            int first = test + 4;
            while (first < remove && !code[first].Is(Op.Get, r, table, index)) first++;
            if (first + 8 >= remove || !Dialogue(test + 4, first, r, false) ||
                Branch(first, 1) is not string x || !options.Remove(x) || Jump(first + 3) != first + 8 ||
                Branch(first + 4, 0) is not string y || !options.Remove(y)) return null;
            int success = Jump(first + 7);
            if (success <= first + 8 || success + 4 >= remove || !Dialogue(first + 8, success - 1, r) ||
                Jump(success - 1) != remove || Branch(success, 0) is not string key || !options.Remove(key) ||
                Jump(success + 3) != remove || !Dialogue(success + 4, remove - 1, r) || !Load(remove - 1, flag, 1) ||
                !Remove(remove, r, table, index)) return null;
            int retry = end;
            while (retry < code.Length && retry - end <= 16 && code[retry].Kind != Op.Equal) retry++;
            return retry + 1 < code.Length && Dialogue(end, retry, r, false) &&
                Compare(retry, Op.Equal, 0, flag, 1) && Jump(retry + 1) == q - 4 ? key : null;
        }

        private bool Remove(int i, int r, int table, int index) =>
            Global(i, r, "table") && Get(i + 1, r, r) && Text(i + 1) == "remove" &&
            code[i + 2].Is(Op.Move, r + 1, table, 0) && code[i + 3].Is(Op.Move, r + 2, index, 0) &&
            code[i + 4].Is(Op.Call, r, 3, 1);

        // Success bypasses removal. A failed branch either jumps to a shared
        // remove-and-retry block, or ends with its own copy of that exact block.
        private string? DirectRemoval(int q, int table, int index, HashSet<string> options, bool shared)
        {
            int r = index + 1, menu = q - 1, start = q + 5;
            int p = start;
            while (p < code.Length && p - start < 20 && code[p].Kind == Op.Self)
            {
                while (p < code.Length && p - start < 20 && code[p].Kind != Op.Call) p++;
                p++;
            }
            if (p + 4 >= code.Length || !Dialogue(start, p, r, false)) return null;
            if (shared)
            {
                if (code[p].Kind != Op.LessEqual || code[p].A != 0 || code[p].C != index || code[p].B < 256 ||
                    keys[code[p].B - 256] as double? != 1 || Jump(p + 1) != menu ||
                    !Compare(p + 2, Op.LessEqual, 0, index, 3) || Jump(p + 3) != menu) return null;
                p += 4;
            }

            int exit = -1, retry = -1;
            string? answer = null;
            for (int n = 0; n < 3; n++)
            {
                int next = -1;
                bool success = shared ? n == 2 : n == 0;
                if (shared || n < 2)
                {
                    if (!code[p].Is(Op.Get, r, table, index) || !Get(p + 1, r + 1, 0) ||
                        Text(p + 1) is not string label || !options.Remove(label) ||
                        !code[p + 2].Is(Op.Equal, 0, r, r + 1)) return null;
                    if (success) answer = label;
                    next = Jump(p + 3);
                    p += 4;
                }
                start = p;
                while (p < code.Length && p - start <= 256 && code[p].Kind != Op.Jump) p++;
                if (p >= code.Length || !Dialogue(start, p - (!shared && !success ? 5 : 0), r)) return null;
                if (success) exit = Jump(p);
                else if (!shared)
                {
                    if (Jump(p) != menu || !Remove(p - 5, r, table, index)) return null;
                }
                else if (n == 0) retry = Jump(p);
                else if (retry != Jump(p)) return null;
                p++;
                if (!shared && success && Jump(p) == menu) p++;
                if ((shared || n < 2) && next != p) return null;
            }
            if (shared)
            {
                if (retry != p || !Remove(p, r, table, index) || Jump(p + 5) != menu) return null;
                p += 6;
            }
            return exit == p && p < code.Length ? answer : null;
        }
    }
}

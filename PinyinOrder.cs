using System.Globalization;

namespace LocalToolkit;

internal static class PinyinOrder
{
    private const string Letters = "ABCDEFGHJKLMNOPQRSTWXYZ";
    private static readonly CompareInfo Chinese = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
    private static readonly string[] Boundaries = BuildBoundaries();

    private static string[] BuildBoundaries()
    {
        // ICU's pinyin index markers precede all characters in a letter group.
        // Alternate .NET globalization providers need ordinary Chinese anchors.
        var keys = Letters.Select(c => "\uFDD0" + c).ToArray();
        if (Chinese.Compare(keys[1], "保") < 0 && Chinese.Compare("保", keys[2]) < 0)
            return keys;
        return "阿八擦搭蛾发噶哈击喀垃妈拿哦啪期然撒他挖西压匝".Select(c => c.ToString()).ToArray();
    }

    internal static char Initial(string title)
    {
        var first = title.AsSpan().TrimStart();
        if (first.IsEmpty) return '\0';
        if (first[0] < 128) return char.ToUpperInvariant(first[0]);
        for (var i = Letters.Length - 1; i > 0; --i)
            if (Chinese.Compare(first[..1], Boundaries[i], CompareOptions.None) >= 0) return Letters[i];
        return 'A';
    }

    internal static int Compare(string left, string right)
    {
        var result = Initial(left).CompareTo(Initial(right));
        if (result != 0) return result;
        result = Chinese.Compare(left, right, CompareOptions.IgnoreCase);
        return result != 0 ? result : string.CompareOrdinal(left, right);
    }
}

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static int checks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        ++checks;
    }

    private static void Run(string label, Action action)
    {
        var previous = checks;
        action();
        Console.WriteLine($"通过 {label} {checks - previous:N0} 项");
    }

    private static int Main(string[] args)
    {
        var path = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("FFXIV_SQPACK");
        if (args.Length > 1 || !Directory.Exists(path))
        {
            Console.Error.WriteLine("请指定国服 game/sqpack 目录，或设置 FFXIV_SQPACK。");
            return 2;
        }

        Run("寻路策略", Navigation);
        Run("抵达后交互与自有路线停止回执", Arrival);
        Run("传送点选择", Routes);
        Run("新接任务与对话范围", Acceptance);
        Run("交互守卫", Interaction);
        Run("交互与过场衔接", MovieOwnership);
        Run("国服任务表和阶段定位", () => CheckSheets(path));
        Console.WriteLine($"WAYFINDER 离线验证通过，共 {checks:N0} 项。");
        return 0;
    }
}

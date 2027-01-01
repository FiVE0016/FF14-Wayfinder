using System.Reflection;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

// Read the loaded framework, not a launcher path or a user's configuration.
// Metadata is diagnostic only. Both runtimes use the same API 15 code paths.
internal static class DalamudRuntime
{
    internal static string Current { get; } = Describe();

    private static string Describe()
    {
        try
        {
            var core = typeof(IDalamudPlugin).Assembly;
            var attributes = core.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
            string? Metadata(string key) => attributes.FirstOrDefault(a => a.Key == key)?.Value;
            var repository = Metadata("RepositoryUrl")?.TrimEnd('/');
            if (repository?.EndsWith(".git", StringComparison.OrdinalIgnoreCase) == true)
                repository = repository[..^4];
            var family = repository?.ToLowerInvariant() switch
            {
                "https://github.com/ottercorp/dalamud" => "蓝月",
                "https://github.com/dalamud-dailyroutines/dalamud" => "橙月",
                _ => "其他卫月分支"
            };
            var version = Metadata("SCMVersion");
            if (version is not { Length: > 0 and <= 32 } || version.Any(c => !char.IsAsciiDigit(c) && c is not ('.' or '-')))
                version = core.GetName().Version?.ToString() ?? "未知版本";
            var lumina = typeof(Lumina.GameData).Assembly.GetName().Version;
            var structs = typeof(AgentMap).Assembly.GetName().Version;
            return $"{family} {version} · Lumina {lumina?.Major} · ClientStructs {structs}";
        }
        catch (Exception)
        {
            return "卫月分支信息不可用";
        }
    }
}

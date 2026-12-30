using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LocalToolkit.Licensing;

internal sealed class LicenseGate : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;
    private readonly ICondition condition;
    private readonly string terms;
    private readonly LicenseAcceptance receipt;
    private readonly LicensePrompt prompt;
    private readonly List<string> registered = [];
    private Func<IDisposable>? start;
    private IDisposable? runtime;
    private bool waiting, confirmed, writeFailed;

    public LicenseGate(IDalamudPluginInterface pi, IFramework framework, ICommandManager commands,
        IPluginLog log, ICondition condition, string[] aliases, Func<IDisposable> start)
    {
        this.pi = pi;
        this.framework = framework;
        this.commands = commands;
        this.log = log;
        this.condition = condition;
        using var stream = typeof(LicenseGate).Assembly.GetManifestResourceStream("LocalToolkit.License")
            ?? throw new InvalidDataException("未找到内嵌许可。");
        using var reader = new StreamReader(stream);
        terms = reader.ReadToEnd().ReplaceLineEndings("\n");
        var directory = Path.Combine(pi.ConfigFile.DirectoryName!, "FF14-LocalToolkit");
        receipt = new LicenseAcceptance(directory, terms);
        prompt = new LicensePrompt(directory, receipt.Digest);
        if (receipt.IsAccepted)
        {
            runtime = start();
            return;
        }

        this.start = start;
        waiting = true;
        try
        {
            foreach (var alias in aliases)
                if (commands.AddHandler(alias, new CommandInfo((_, _) => Open())
                    { HelpMessage = "查看 AETHER GHOST、DREDGEN 与 WAYFINDER 的使用许可" }))
                    registered.Add(alias);
            pi.UiBuilder.OpenMainUi += Open;
            pi.UiBuilder.OpenConfigUi += Open;
            pi.UiBuilder.Draw += Draw;
            framework.Update += Update;
            prompt.Join();
            log.Information("[使用许可] 等待本机确认，插件功能尚未启动。");
        }
        catch
        {
            Detach();
            throw;
        }
    }

    private void Open()
    {
        if (!waiting) return;
        prompt.Reopen();
    }

    private void Update(IFramework _)
    {
        if (!waiting || !prompt.CheckReceipt || condition[ConditionFlag.InCombat]) return;
        // A signal only triggers a fresh read. It never supplies consent on its own.
        if (!receipt.IsAccepted)
        {
            prompt.Retry();
            confirmed = false;
            writeFailed = true;
            return;
        }
        var activate = start!;
        Detach();
        try
        {
            runtime = activate();
            log.Information("[使用许可] 已核对本机记录，插件功能已启动。");
        }
        catch (Exception ex)
        {
            log.Error("[使用许可] 启动失败，请在卫月重新加载插件。{Reason}", ex.GetType().Name);
        }
    }

    private void Draw()
    {
        if (!waiting || !prompt.Visible || condition[ConditionFlag.InCombat]) return;
        var em = ImGui.GetFontSize();
        var viewport = ImGui.GetMainViewport();
        var size = Vector2.Min(viewport.WorkSize * .92f, new Vector2(40 * em, 31 * em));
        ImGui.SetNextWindowSize(size, ImGuiCond.Appearing);
        ImGui.SetNextWindowPos(viewport.WorkPos + viewport.WorkSize * .5f, ImGuiCond.Appearing, new Vector2(.5f));
        var open = true;
        var shown = ImGui.Begin("AETHER GHOST、DREDGEN 与 WAYFINDER · 使用许可###LocalToolkitConsent", ref open,
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);
        try
        {
            if (!open || !shown) return;
            ImGui.TextColored(new Vector4(1f, .78f, .34f, 1f), "禁止商用 · 对外提供须公开完整源码");
            ImGui.TextWrapped("使用本项目代码的产品或服务对外提供时，须同步免费公开对应版本的完整源码，并沿用相同许可。违反许可条件会终止授权，可能承担赔偿责任。");
            ImGui.TextWrapped("本次确认对同一卫月配置下使用相同许可的三个插件有效。只在本机保存许可版本、摘要、适用范围、同意决定和时间，不上传。");
            ImGui.Separator();
            ImGui.BeginChild("##license-text", new Vector2(0, Math.Max(5 * em,
                ImGui.GetContentRegionAvail().Y - 2 * ImGui.GetFrameHeightWithSpacing() - (writeFailed ? 3 * em : 0))), true);
            try
            {
                ImGui.PushTextWrapPos(0);
                try { ImGui.TextUnformatted(terms); }
                finally { ImGui.PopTextWrapPos(); }
            }
            finally { ImGui.EndChild(); }
            if (writeFailed) ImGui.TextWrapped("未能保存或读取确认，请检查卫月配置目录的写入权限后重试。");
            ImGui.Checkbox("我已阅读并同意以上许可条款", ref confirmed);
            ImGui.BeginDisabled(!confirmed);
            if (ImGui.Button("同意并启用") && confirmed)
            {
                writeFailed = !receipt.TryAccept(confirmed);
                if (!writeFailed) prompt.NotifySaved();
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("暂不启用")) open = false;
        }
        finally
        {
            ImGui.End();
            if (!open)
            {
                prompt.Defer();
                confirmed = writeFailed = false;
            }
        }
    }

    private void Detach()
    {
        if (!waiting) return;
        waiting = false;
        framework.Update -= Update;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= Open;
        foreach (var alias in registered) commands.RemoveHandler(alias);
        registered.Clear();
        prompt.Leave();
        start = null;
    }

    public void Dispose()
    {
        Detach();
        var active = runtime;
        runtime = null;
        active?.Dispose();
    }
}

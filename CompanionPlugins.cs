using System.Numerics;
using Dalamud.Bindings.ImGui;

internal static class CompanionPlugins
{
    private const string Home = "https://raw.githubusercontent.com/FiVE0016/FF14-Plugins/main/repo.json";
    private const string Friends = "https://raw.githubusercontent.com/JackyWilliam/DalamudActCompatRepo/main/pluginmaster.json";
    private static string? copied;
    private static long until;

    internal static void Draw(bool thanks = false)
    {
        ImGui.PushID("CompanionPlugins");
        try
        {
            if (thanks)
            {
                Heading("社区与开发者");
                ImGui.TextWrapped("感谢卫月、Dalamud、FFXIVClientStructs 和 Lumina 的开发者与维护者，也感谢参与测试、提供复现步骤和反馈的玩家。");
                Heading("特别感谢  ·  肥肥皇帝与探路者");
                ImGui.TextWrapped("感谢肥肥皇帝开发探路者并开放寻路接口，让其他插件可以在支持的场景里调用步行、飞行和跨区导航。");
                Link("查看探路者接口文档", "https://github.com/JackyWilliam/findaway-api");
                return;
            }

            Heading("兼容性公告  ·  Daily Routines（DR）");
            ImGui.TextWrapped("非常遗憾，我们已下架现有的 Daily Routines（DR）兼容功能。后续开发将不再提供对 DR 的兼容支持，短期内也不会恢复。");
            ImGui.TextWrapped("DR 把许多会改变游戏正常逻辑的功能和我们认为符合游戏规范的便利功能放在一起。我们担心混用可能增加账号被检测的风险。多个插件同时改变同一行为，也很难判断故障是否由我们的插件引起。为了能复现问题、查明原因并修复自己的缺陷，我们不得不做出这个决定。");

            Heading("肥肥皇帝的作品");
            Entry("探路者", "在地图上插旗，自动规划步行、骑乘、飞行和传送，也能前往住宅区。",
                "https://github.com/JackyWilliam/DalamudActCompatRepo");
            Entry("DACT", "在游戏内查看战斗统计和技能记录，复盘每一场战斗。",
                "https://github.com/JackyWilliam/DalamudActCompat");
            Entry("FFUI", "为卫月和插件窗口换上游戏原生风格，支持快捷搜索。",
                "https://github.com/JackyWilliam/EorzeaUi");
            Copy("复制肥肥皇帝的订阅地址", Friends);

            Heading("本系列插件");
            Entry("WAYFINDER", "接着任务日志里的进度带路，处理对话、交付和领奖，串联同一区域的任务。",
                "https://github.com/FiVE0016/FF14-Wayfinder");
            Entry("AETHER GHOST", "把常用插件窗口合成一组页签，点屏幕角落的三角形收起或展开。还能排查功能冲突、回看故障。",
                "https://github.com/FiVE0016/FF14-AetherGhost");
            Entry("DREDGEN", "在 PvP 中查看战术地图、追踪资源，赛后按场次复盘或导出匿名战报。",
                "https://github.com/FiVE0016/FF14-Dredgen");
            Entry("SPARROW", "按旗标或选中目标导航，预览本区路线，查看行程回放。",
                "https://github.com/FiVE0016/FF14-Sparrow");
            Copy("复制本系列订阅地址", Home);
            if (Environment.TickCount64 < until && copied != null)
                ImGui.TextWrapped(copied);
        }
        finally { ImGui.PopID(); }
    }

    private static void Heading(string text)
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.PushTextWrapPos(0);
        try { ImGui.TextColored(ImGui.GetStyle().Colors[(int)ImGuiCol.CheckMark], text); }
        finally { ImGui.PopTextWrapPos(); }
    }

    private static void Entry(string name, string summary, string url)
    {
        ImGui.Spacing();
        ImGui.TextUnformatted(name);
        if (ImGui.GetContentRegionAvail().X>ImGui.CalcTextSize(name+"打开主页").X+2*ImGui.GetFontSize())
            ImGui.SameLine();
        ImGui.PushID(name);
        try { Link("打开主页", url); }
        finally { ImGui.PopID(); }
        ImGui.TextWrapped(summary);
    }

    private static void Link(string label, string url)
    {
        if (ImGui.SmallButton(label))
        {
            try { Dalamud.Utility.Util.OpenLink(url); }
            catch (Exception) { ToClipboard(url, "无法打开浏览器，已复制链接。"); }
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(url);
    }

    private static void Copy(string label, string url)
    {
        if (ImGui.Button(label)) ToClipboard(url, "已复制。请在卫月设置的第三方插件仓库中粘贴地址。");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(url);
    }

    private static void ToClipboard(string url, string message)
    {
        ImGui.SetClipboardText(url);
        copied = message;
        until = Environment.TickCount64 + 4000;
    }
}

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
                Heading("特别感谢  ·  肥肥皇帝与探路者");
                ImGui.TextWrapped("感谢肥肥皇帝开发探路者，并向其他插件开放寻路接口。WAYFINDER 通过这套接口把任务地点交给探路者，从赶路、换图到抵达目标，让一段段任务能接着走下去。");
                Link("查看探路者接口文档", "https://github.com/JackyWilliam/findaway-api");
            }
            else if (!ImGui.CollapsingHeader("插件介绍与订阅", ImGuiTreeNodeFlags.DefaultOpen))
                return;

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
        ImGui.TextColored(new Vector4(1f, .79f, .43f, 1f), text);
    }

    private static void Entry(string name, string summary, string url)
    {
        ImGui.Spacing();
        ImGui.TextUnformatted(name);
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

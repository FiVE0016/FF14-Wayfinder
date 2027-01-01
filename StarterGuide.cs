using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LocalToolkit.Styling;

// Shared source. Freeze the first-use decision before any initial settings save.
// Pending survives a reload before the first visible frame, shown survives upgrades.
internal sealed class StarterGuide
{
    internal readonly record struct Step(string Title, string Text, string Tip);
    private const string QueueKey = "FF14.LocalToolkit.StarterGuide.Visible";
    private readonly object ticket = new();
    private readonly string command, intro;
    private readonly Step[] steps;
    private readonly IPluginLog? log;
    private readonly string? receipt;
    private bool pending, requested, automatic;
    private int current;

    internal StarterGuide(IDalamudPluginInterface pi, IPluginLog log, string command, string intro, params Step[] steps)
        : this(command, intro, steps)
    {
        this.log = log;
        try
        {
            receipt = FirstUse(pi.ConfigFile.FullName, pi.ConfigDirectory.FullName);
            pending = receipt != null;
        }
        catch (Exception ex) { log.Warning("[新手教程] 无法读取展示记录，仍可手动查看。{Kind}", ex.GetType().Name); }
    }

    internal StarterGuide(string command, string intro, params Step[] steps)
    {
        this.command = command;
        this.intro = intro;
        this.steps = steps;
    }

    internal static string? FirstUse(string config, string directory)
    {
        var file = Path.Combine(directory, "starter-guide.state");
        if (File.Exists(file)) return File.ReadAllText(file) == "pending" ? file : null;
        // A previous installation can have a journal or replay but no settings JSON.
        if (File.Exists(config) || File.Exists(config + ".bak") ||
            Directory.Exists(directory) && (Directory.EnumerateFiles(directory).Any() ||
                Directory.EnumerateDirectories(directory).Any(dir => Directory.EnumerateFileSystemEntries(dir).Any()))) return null;
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "pending");
        return file;
    }

    // The four assemblies use different load contexts. Share only a short-lived
    // BCL token, never a reference to plugin objects or their window callbacks.
    private bool Claim(int frame)
    {
        var domain = AppDomain.CurrentDomain;
        if (domain.GetData(QueueKey) is Tuple<object, int> owner && owner.Item1 != ticket &&
            frame - owner.Item2 is >= 0 and <= 2) return false;
        domain.SetData(QueueKey, Tuple.Create(ticket, frame));
        return true;
    }

    internal bool AwaitingTurn => pending && !requested;

    internal bool TryAutoOpen()
    {
        if (!AwaitingTurn || steps.Length == 0 || !Claim(ImGui.GetFrameCount())) return false;
        requested = automatic = true;
        return true;
    }

    internal void Restart()
    {
        requested = true;
        current = 0;
    }

    private void Presented()
    {
        if (automatic) Claim(ImGui.GetFrameCount());
        if (!pending) return;
        pending = false;
        try { File.WriteAllText(receipt!, "shown"); }
        catch (Exception ex) { log?.Warning("[新手教程] 无法保存展示记录。{Kind}", ex.GetType().Name); }
    }

    private void Finish() { automatic = false; current = 0; }

    // One step per screen. Keep the controls outside the scrolling explanation.
    // The guide never issues a command or changes a gameplay preference.
    internal bool Draw()
    {
        if (steps.Length == 0) return true;
        var em = ImGui.GetFontSize();
        var area = ImGui.GetContentRegionAvail();
        if (area.X < 1 || area.Y < 1) return false;
        var gap = ImGui.GetStyle().ItemSpacing;
        var button = ImGui.GetFrameHeight();
        var compact = area.X < 30 * em;
        var accent = command switch
        {
            "/sparrow" => new Vector4(1f, .74f, .34f, 1),
            "/wf" => new Vector4(.78f, .72f, 1f, 1),
            "/dredgen" => new Vector4(1f, .75f, .51f, 1),
            _ => new Vector4(.49f, .85f, 1f, 1)
        };
        ImGui.PushID("##StarterGuide");
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(accent.X, accent.Y, accent.Z, .36f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(accent.X, accent.Y, accent.Z, .51f));
        try
        {
            var room = area.Y - button - gap.Y;
            if (room > 5 * em + button)
            {
                var w = Math.Max(1, (area.X - gap.X * (steps.Length - 1)) / steps.Length);
                for (var i = 0; i < steps.Length; i++)
                {
                    if (i > 0) ImGui.SameLine();
                    var active = i == current;
                    var title = $"{i + 1:00}  {steps[i].Title}";
                    var label = ImGui.CalcTextSize(title).X + 1.6f * em < w ? title : $"{i + 1:00}";
                    if (active) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(accent.X, accent.Y, accent.Z, .32f));
                    try
                    {
                        if (ImGui.Button(label + "###step" + i, new Vector2(w, button))) current = i;
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip(steps[i].Title);
                    }
                    finally { if (active) ImGui.PopStyleColor(); }
                }
                room -= button + gap.Y;
            }
            var visible = ImGui.BeginChild("##lesson" + current, new Vector2(0, Math.Max(1, room)), true);
            try
            {
                if (visible)
                {
                    Presented();
                    var lesson = steps[current];
                    ImGui.PushTextWrapPos(0);
                    try
                    {
                        ImGui.TextColored(accent, $"新手教程   {current + 1} / {steps.Length}");
                        if (current == 0) ImGui.TextUnformatted(intro);
                        ImGui.Spacing();
                        ImGui.Separator();
                        ImGui.Spacing();
                        ImGui.TextColored(accent, lesson.Title);
                        ImGui.TextUnformatted(lesson.Text);
                        ImGui.Spacing();
                        ImGui.TextUnformatted(lesson.Tip);
                        ImGui.Spacing();
                        ImGui.Separator();
                        ImGui.Spacing();
                        ImGui.TextUnformatted("再次查看   " + command + " guide");
                    }
                    finally { ImGui.PopTextWrapPos(); }
                }
            }
            finally { ImGui.EndChild(); }

            var width = Math.Max(1, (area.X - 2 * gap.X) / 3);
            var size = new Vector2(width, button);
            var leave = ImGui.Button(compact ? "退出" : "退出教程", size);
            ImGui.SameLine();
            ImGui.BeginDisabled(current == 0);
            try { if (ImGui.Button("上一步", size)) current--; }
            finally { ImGui.EndDisabled(); }
            ImGui.SameLine();
            var last = current == steps.Length - 1;
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(accent.X, accent.Y, accent.Z, .32f));
            try
            {
                if (ImGui.Button(last ? (compact ? "完成" : "完成教程") : "下一步", size))
                {
                    if (last) leave = true;
                    else current++;
                }
            }
            finally { ImGui.PopStyleColor(); }
            if (leave) Finish();
            return leave;
        }
        finally { ImGui.PopStyleColor(2); ImGui.PopID(); }
    }
}

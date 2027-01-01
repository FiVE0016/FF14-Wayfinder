using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LocalToolkit.Styling;

// Each assembly and profile remembers only the last version it actually displayed.
internal sealed class StarterGuide
{
    internal readonly record struct Step(string Title, string Text, string Tip);
    private const string QueueKey = "FF14.LocalToolkit.StarterGuide.Visible";
    private readonly object ticket = new();
    private readonly string command, intro;
    private readonly Step[] steps;
    private readonly IPluginLog? log;
    private readonly string? receipt;
    internal static readonly string Version = typeof(StarterGuide).Assembly.GetName().Version!.ToString();
    private bool pending, requested, automatic;
    private int current;

    internal StarterGuide(IDalamudPluginInterface pi, IPluginLog log, string command, string intro, params Step[] steps)
        : this(command, intro, steps)
    {
        this.log = log;
        try
        {
            receipt = FirstUse(pi.ConfigDirectory.FullName, Version);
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

    internal static string? FirstUse(string directory, string version)
    {
        var file = Path.Combine(directory, "starter-guide.state");
        // Legacy "shown" and "pending" have no version. Old configuration,
        // journals and replays do not exempt existing users from a new release.
        return File.Exists(file) && File.ReadAllText(file).Trim() == "shown " + version ? null : file;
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
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(receipt!)!);
            var tmp = receipt + ".tmp";
            File.WriteAllText(tmp, "shown " + Version);
            File.Move(tmp, receipt!, true);
            log?.Information("[新手教程] 本版本首次显示 {Version}", Version);
        }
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
        var accent = UiPaint.Color(UiPart.Accent, command switch
        {
            "/sparrow" => new Vector4(1f, .74f, .34f, 1),
            "/wf" => new Vector4(.78f, .72f, 1f, 1),
            "/dredgen" => new Vector4(1f, .75f, .51f, 1),
            _ => new Vector4(.49f, .85f, 1f, 1)
        });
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
                        ImGui.TextUnformatted("再次查看   使用说明 → 新手教程   " + command + " guide");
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

// Keep the navigation row fixed. Small windows use one full-width selector,
// leaving the same amount of space for each page and the lesson controls.
internal static class GuideTabs
{
    internal static readonly string[] Titles = ["功能介绍", "新手教程", "更新历史", "致谢", "插件推荐"];

    internal static void Draw(ref int selected, StarterGuide? guide, Action features, Action history, Action? thanks = null)
    {
        if ((uint)selected >= Titles.Length) selected=0;
        var em=ImGui.GetFontSize();
        var area=ImGui.GetContentRegionAvail();
        if (area.X<=0 || area.Y<=0) return;
        ImGui.PushID("##SeriesManual");
        try
        {
            var page=selected;
            var gap=ImGui.GetStyle().ItemSpacing.X;
            var w=MathF.Floor((area.X-gap*(Titles.Length-1))/Titles.Length);
            if (w<ImGui.CalcTextSize(Titles[0]).X+2*ImGui.GetStyle().FramePadding.X+em*.4f)
            {
                ImGui.SetNextItemWidth(-1);
                if (ImGui.BeginCombo("##section",Titles[page]))
                {
                    try
                    {
                        for (int i=0;i<Titles.Length;i++)
                        {
                            if (ImGui.Selectable(Titles[i],page==i)) selected=i;
                            if (page==i) ImGui.SetItemDefaultFocus();
                        }
                    }
                    finally { ImGui.EndCombo(); }
                }
            }
            else
            {
                var accent=ImGui.GetColorU32(ImGuiCol.CheckMark);
                for (int i=0;i<Titles.Length;i++)
                {
                    if(i!=0) ImGui.SameLine();
                    bool active=page==i;
                    if(active) ImGui.PushStyleColor(ImGuiCol.Button,ImGui.GetColorU32(ImGuiCol.ButtonActive));
                    try
                    {
                        var width=i==Titles.Length-1 ? area.X-(w+gap)*i : w;
                        if(ImGui.Button(Titles[i],new Vector2(width,ImGui.GetFrameHeight()+em*.4f))) selected=i;
                        if(active)
                        {
                            var a=ImGui.GetItemRectMin();
                            var b=ImGui.GetItemRectMax();
                            ImGui.GetWindowDrawList().AddRectFilled(new(a.X,b.Y-Math.Max(1,em*.11f)),b,accent);
                        }
                    }
                    finally { if(active) ImGui.PopStyleColor(); }
                }
            }
            if(selected==1 && page!=1) guide?.Restart();
            ImGui.Spacing();
            if (selected==1 && guide!=null)
            {
                if(guide.Draw()) selected=0;
                return;
            }
            ImGui.PushID(selected);
            var visible=ImGui.BeginChild("##sectionBody",Vector2.Zero,false);
            try
            {
                if(!visible) return;
                switch(selected)
                {
                    case 1: ImGui.TextWrapped("教程暂时不可用。"); break;
                    case 2: history(); break;
                    case 3: if(thanks!=null) thanks(); else CompanionPlugins.Draw(true); break;
                    case 4: CompanionPlugins.Draw(); break;
                    default: features(); break;
                }
            }
            finally { ImGui.EndChild(); ImGui.PopID(); }
        }
        finally { ImGui.PopID(); }
    }
}

internal static class GuideArt
{
    // Fade only freshly submitted decoration vertices. Preserve both the
    // anti-aliased edge and the user's original opacity over any background.
    internal static void FadeLeft(ImDrawListPtr draw, int first, float startX, float width)
    {
        if (!(width>0) || (uint)first>=(uint)draw.VtxBuffer.Size) return;
        var vertices=draw.VtxBuffer.AsSpan();
        for (int i=first;i<vertices.Length;i++)
        {
            ref var v=ref vertices[i];
            float t=(v.Pos.X-startX)/width;
            if (t>=1 || (v.Col>>24)==0) continue;
            t=Math.Max(0,t);
            float alpha=t*t*(3-2*t);
            v.Col=(v.Col&0x00ffffffu) | ((uint)MathF.Round((v.Col>>24)*alpha)<<24);
        }
    }
}

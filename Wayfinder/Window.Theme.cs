using System.Numerics;
using Dalamud.Bindings.ImGui;
using LocalToolkit.Styling;

namespace Wayfinder;

public sealed partial class Plugin
{
    private enum View { Quests, All, Map, Settings, Records, Thanks, Guide }
    private View page;

    private static readonly (ImGuiCol Slot, Vector4 Value)[] Palette =
    [
        (ImGuiCol.WindowBg, new(.012f,.016f,.022f,.95f)),
        (ImGuiCol.TitleBg, new(.031f,.031f,.035f,.98f)),
        (ImGuiCol.TitleBgActive, new(.036f,.036f,.040f,1)),
        (ImGuiCol.ChildBg, new(.035f,.041f,.052f,.965f)),
        (ImGuiCol.PopupBg, new(.056f,.062f,.075f,.965f)),
        (ImGuiCol.Text, new(.910f,.903f,.955f,1)),
        (ImGuiCol.TextDisabled, new(.50f,.51f,.62f,1)),
        (ImGuiCol.Border, new(.31f,.33f,.38f,.68f)),
        (ImGuiCol.Separator, new(.31f,.33f,.38f,.68f)),
        (ImGuiCol.Header, new(.28f,.20f,.42f,.74f)),
        (ImGuiCol.HeaderHovered, new(.32f,.23f,.48f,.85f)),
        (ImGuiCol.HeaderActive, new(.39f,.26f,.60f,.93f)),
        (ImGuiCol.Button, new(.14f,.15f,.18f,.965f)),
        (ImGuiCol.ButtonHovered, new(.30f,.22f,.45f,1)),
        (ImGuiCol.ButtonActive, new(.42f,.27f,.67f,1)),
        (ImGuiCol.FrameBg, new(.10f,.11f,.13f,.965f)),
        (ImGuiCol.FrameBgHovered, new(.23f,.18f,.35f,1)),
        (ImGuiCol.FrameBgActive, new(.31f,.21f,.51f,1)),
        (ImGuiCol.CheckMark, new(.76f,.63f,1,1)),
        (ImGuiCol.ScrollbarBg, new(.020f,.02f,.036f,.80f)),
        (ImGuiCol.ScrollbarGrab, new(.28f,.25f,.38f,.88f)),
        (ImGuiCol.ScrollbarGrabHovered, new(.43f,.36f,.60f,1)),
        (ImGuiCol.ScrollbarGrabActive, new(.65f,.48f,.92f,1)),
        (ImGuiCol.ResizeGrip, new(.51f,.38f,.84f,.38f)),
        (ImGuiCol.ResizeGripHovered, new(.76f,.61f,1,.9f)),
        (ImGuiCol.ResizeGripActive, new(.76f,.61f,1,1)),
        (ImGuiCol.TableBorderLight, new(.34f,.32f,.41f,.46f)),
        (ImGuiCol.PlotHistogram, new(.50f,.35f,.78f,1)),
        (ImGuiCol.SliderGrab, new(.67f,.50f,.98f,1)),
        (ImGuiCol.SliderGrabActive, new(.81f,.71f,1,1)),
        (ImGuiCol.TextSelectedBg, new(.51f,.38f,.84f,.58f)),
        (ImGuiCol.NavHighlight, new(.77f,.66f,1,1)),
    ];

    private static uint AccentInk => UiPaint.Ink(UiPart.Accent, 0xFFFFAABF);
    private static uint TitleInk => UiPaint.Ink(UiPart.Title, 0xFFFCF8F7);
    private static uint MutedInk => UiPaint.Ink(UiPart.Muted, 0xF2CAC0B8);
    private static uint LightInk => UiPaint.Ink(UiPart.Text, 0xFFE1D9D8);
    private static uint SelectedInk => UiPaint.Ink(UiPart.Selected, 0xEB693D4F);
    private static uint HoverInk => UiPaint.Ink(UiPart.Hover, 0xCD533949);
    private static uint RuleInk => UiPaint.Ink(UiPart.Border, 0xAB60544F);

    private static readonly (View Page, string Label, string Caption, string Number)[] Pages =
    [
        (View.Quests, "已接任务", "下一步目标与执行方式", "01"),
        (View.All, "全部任务", "角色完成情况与任务检索", "02"),
        (View.Map, "当前地图", "按接取地点查看任务", "03"),
        (View.Settings, "设置", "对话、交付与行程偏好", "04"),
        (View.Records, "记录", "执行记录与使用说明", "05"),
        (View.Thanks, "致谢", "插件介绍与项目链接", "06"),
        (View.Guide, "新手教程", "选任务、设偏好与控制行程", "07"),
    ];

    private static readonly string BuildLabel = "v" + typeof(Plugin).Assembly.GetName().Version;

    // Use the current atlas at its native size. In particular, fractional
    // layout widths must not turn into fractional glyph origins or scaling.
    private static Vector2 Pixel(Vector2 p) => new(MathF.Round(p.X), MathF.Round(p.Y));

    private static void Caption(Vector2 anchor, string text, uint ink, float alignment = 0)
    {
        var size = ImGui.CalcTextSize(text);
        ImGui.GetWindowDrawList().AddText(Pixel(anchor - new Vector2(size.X * alignment, size.Y * .5f)), ink, text);
    }

    private static void Diamond(Vector2 center, float radius, uint tint)
    {
        var x = new Vector2(radius, 0);
        var y = new Vector2(0, radius);
        ImGui.GetWindowDrawList().AddQuadFilled(center - y, center + x, center + y, center - x, tint);
    }

    private static void Mark(View view, Vector2 center, float em, uint ink)
    {
        var d = ImGui.GetWindowDrawList();
        var weight = Math.Max(1.15f, em * .08f);
        Vector2 P(float x, float y) => center + new Vector2(x, y) * (em * .05f);
        void Stroke(float x1, float y1, float x2, float y2) => d.AddLine(P(x1, y1), P(x2, y2), ink, weight);
        switch (view)
        {
            case View.Quests:
                d.AddRect(P(-7,-9), P(7,9), ink, em * .10f, ImDrawFlags.None, weight);
                Stroke(-3, -10, 3, -10);
                Stroke(-4, 0, -1, 3); Stroke(-1, 3, 4, -3);
                break;
            case View.All:
                for (var side = -1; side <= 1; side += 2)
                {
                    Stroke(0, -6, side * 9, -8); Stroke(0, 8, side * 9, 6);
                    Stroke(side * 9, -8, side * 9, 6);
                }
                Stroke(0, -6, 0, 8);
                break;
            case View.Map:
                Stroke(-9, -6, -3, -9); Stroke(-3, -9, 3, -6); Stroke(3, -6, 9, -9);
                Stroke(-9, 9, -3, 6); Stroke(-3, 6, 3, 9); Stroke(3, 9, 9, 6);
                Stroke(-9,-6,-9,9); Stroke(-3,-9,-3,6); Stroke(3,-6,3,9); Stroke(9,-9,9,6);
                break;
            case View.Settings:
                for (var i = -1; i <= 1; ++i)
                {
                    var knob = i == 0 ? -4 : 3;
                    Stroke(-9, i * 7, knob - 2, i * 7); Stroke(knob + 2, i * 7, 9, i * 7);
                    d.AddCircle(P(knob, i * 7), em * .115f, ink, 12, weight);
                }
                break;
            case View.Thanks:
                for (var side = -1; side <= 1; side += 2)
                {
                    Stroke(0, -4, side * 3, -7); Stroke(side * 3, -7, side * 7, -7);
                    Stroke(side * 7, -7, side * 10, -4); Stroke(side * 10, -4, side * 10, -1);
                    Stroke(side * 10, -1, 0, 9);
                }
                break;
            case View.Guide:
                Stroke(-10,-3,0,-8); Stroke(0,-8,10,-3); Stroke(10,-3,0,2); Stroke(0,2,-10,-3);
                Stroke(-6,-1,-6,5); Stroke(-6,5,0,8); Stroke(0,8,6,5); Stroke(6,5,6,-1);
                Stroke(10,-3,10,5);
                break;
            case View.Records:
                d.AddCircle(center, em * .46f, ink, 24, weight);
                Stroke(0,-6,0,0); Stroke(0,0,4,3);
                break;
        }
    }

    private static void Gear(Vector2 center, float size, uint ink)
    {
        var d = ImGui.GetWindowDrawList();
        var unit = size / 24;
        var stroke = Math.Max(1.15f, size * .078f);
        for (var i = 0; i < 32; i++)
        {
            var angle = i * MathF.Tau / 32;
            d.PathLineTo(center + new Vector2(MathF.Sin(angle), -MathF.Cos(angle)) * (i % 4 < 2 ? 10.7f : 8f) * unit);
        }
        d.PathStroke(ink, ImDrawFlags.Closed, stroke);
        d.AddCircle(center, 3.65f * unit, ink, 24, stroke);
    }

    private long compassRetry;

    private void Compass(Vector2 center, float side)
    {
        var d = ImGui.GetWindowDrawList();
        var lo = Pixel(center - new Vector2(side * .5f));
        if (textures != null && Environment.TickCount64 >= compassRetry)
        {
            try
            {
                if (textures.GetFromManifestResource(typeof(Plugin).Assembly, "Wayfinder.Compass.png")
                    .GetWrapOrDefault() is { } emblem)
                {
                    d.AddImage(emblem.Handle, lo, lo + new Vector2(MathF.Round(side)), Vector2.Zero, Vector2.One, 0xFFFFFFFF);
                    return;
                }
            }
            catch (Exception) { compassRetry = Environment.TickCount64 + 10000; }
        }
        d.AddCircle(center, side * .43f, AccentInk, 36, 1.3f);
        Diamond(center, side * .32f, AccentInk);
        Diamond(center, side * .20f, UiPaint.Ink(UiPart.Rail, 0xFF050403));
    }

    private static void Section(string text, string? help = null)
    {
        var em = ImGui.GetFontSize();
        ImGui.Spacing();
        var pos = ImGui.GetCursorScreenPos();
        var end = pos.X + ImGui.GetContentRegionAvail().X;
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(Pixel(pos), Pixel(pos + new Vector2(Math.Max(2, em * .17f), em)), AccentInk);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + .67f * em);
        ImGui.TextColored(Gold, text);
        if (help != null) Help(help);
        var left = ImGui.GetItemRectMax().X + em * .70f;
        if (end > left)
            draw.AddLine(new(left, pos.Y + .50f * em), new(end, pos.Y + .50f * em), RuleInk);
        ImGui.Spacing();
    }

    // The label and switch share one item for mouse and keyboard navigation.
    // Use an ordinary text item so accessibility and ImGui text logs retain it.
    private static bool Switch(string label, ref bool value)
    {
        var em = ImGui.GetFontSize();
        var start = ImGui.GetCursorScreenPos();
        var height = MathF.Ceiling(em * 1.48f);
        var size = ImGui.CalcTextSize(label);
        var width = Math.Min(ImGui.GetContentRegionAvail().X, 2.66f * em + size.X);
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, Vector4.Zero);
        bool toggle;
        try { toggle = ImGui.Button("##switch" + label, new Vector2(width, height)); }
        finally { ImGui.PopStyleColor(3); }
        if (toggle) value = !value;
        var hover = ImGui.IsItemHovered() || ImGui.IsItemFocused();
        var d = ImGui.GetWindowDrawList();
        var r = em * .54f;
        var top = start + new Vector2(0, height * .5f - r);
        var end = top + new Vector2(2.05f * em, 2 * r);
        var track = value ? UiPaint.Color(UiPart.ToggleOn, new(.57f,.37f,.91f,1)) :
            UiPaint.Color(UiPart.ToggleOff, new(.15f,.15f,.18f,1));
        var rim = hover ? UiPaint.Color(UiPart.Hover, new(.78f,.69f,1f,1)) :
            UiPaint.Color(UiPart.Border, value ? new(.76f,.60f,1,.7f) : new(.40f,.39f,.47f,.74f));
        d.AddRectFilled(top, end, ImGui.GetColorU32(track), r);
        d.AddRect(top, end, ImGui.GetColorU32(rim), r);
        d.AddCircleFilled(new(value ? end.X - r : top.X + r, top.Y + r),
            r * .70f, ImGui.GetColorU32(UiPaint.Color(UiPart.Knob, value || hover ?
                new(.92f,.88f,.99f,1) : new(.71f,.70f,.79f,1))), 20);
        var after = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(Pixel(start + new Vector2(2.65f * em, (height - size.Y) * .5f)));
        ImGui.TextUnformatted(label);
        ImGui.SetCursorScreenPos(after);
        return toggle;
    }
}

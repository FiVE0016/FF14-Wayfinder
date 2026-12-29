using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace LocalToolkit.Styling;

internal enum UiPart
{
    Window, Rail, Header, Panel, Popup, Border, Title, Text, Muted, Accent,
    Selected, Input, Button, Hover, Pressed, ToggleOn, ToggleOff, Knob, Scrollbar, Decoration,
}

// Each plugin links its own copy. Keys stay stable if the editor is reordered.
// A present zero is a valid transparent override, distinct from an inherited color.
internal static class UiPaint
{
    internal static readonly UiPart[] Parts = Enum.GetValues<UiPart>();
    private sealed class Palette(int theme)
    {
        internal readonly string[] Keys = Parts.Select(p => $"{theme}.{p}").ToArray();
        internal readonly Vector4?[] Defaults = new Vector4?[Parts.Length];
    }

    [ThreadStatic] private static Dictionary<int, Palette>? samples;
    [ThreadStatic] private static Palette? current;
    [ThreadStatic] private static Dictionary<string, uint>? active;
    [ThreadStatic] private static uint sampled;
    internal static string Key(int theme, UiPart part) => For(theme).Keys[(int)part];
    private static Palette For(int theme)
    {
        samples ??= [];
        if (!samples.TryGetValue(theme, out var palette)) samples.Add(theme, palette = new(theme));
        return palette;
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly Palette? previous;
        private readonly Dictionary<string, uint>? previousColors;
        private readonly uint previousSamples;

        internal Scope(Dictionary<string, uint>? colors, int theme, UiColorEditor? editor)
        {
            previous = current;
            previousColors = active;
            previousSamples = sampled;
            current = For(theme);
            active = editor?.Preview(theme) ?? colors;
            sampled = 0;
        }

        public void Dispose()
        {
            current = previous;
            active = previousColors;
            sampled = previousSamples;
        }
    }

    internal static Vector4 Unpack(uint value) =>
        new Vector4(value & 255, value >> 8 & 255, value >> 16 & 255, value >> 24) / 255f;

    internal static uint Pack(Vector4 value)
    {
        static uint Byte(float n) => (uint)MathF.Round(Math.Clamp(n, 0f, 1f) * 255);
        return Byte(value.X) | Byte(value.Y) << 8 | Byte(value.Z) << 16 | Byte(value.W) << 24;
    }

    // Refresh the representative swatch each draw, including changes to overall
    // transparency. Prefer a real painted surface to the generic ImGui child tint.
    internal static void Sample(UiPart part, Vector4 fallback)
    {
        if (current == null || (sampled & (1u << (int)part)) != 0) return;
        sampled |= 1u << (int)part;
        current.Defaults[(int)part] = fallback;
    }

    private static uint? Override(UiPart part) =>
        active is { Count: > 0 } && current != null && active.TryGetValue(current.Keys[(int)part], out var value)
            ? value : null;

    internal static Vector4 Color(UiPart part, Vector4 fallback)
    {
        Sample(part, fallback);
        return Override(part) is uint value ? Unpack(value) : fallback;
    }

    internal static uint Ink(UiPart part, uint fallback)
    {
        Sample(part, Unpack(fallback));
        return Override(part) ?? fallback;
    }

    internal static Vector4 Tint(ImGuiCol slot, Vector4 fallback)
    {
        var part = slot switch
        {
            ImGuiCol.WindowBg or ImGuiCol.DockingEmptyBg => UiPart.Window,
            ImGuiCol.ChildBg => UiPart.Panel,
            ImGuiCol.MenuBarBg or ImGuiCol.TitleBg or ImGuiCol.TitleBgActive or ImGuiCol.TitleBgCollapsed => UiPart.Header,
            ImGuiCol.PopupBg => UiPart.Popup,
            ImGuiCol.Border or ImGuiCol.Separator or ImGuiCol.TableBorderLight or ImGuiCol.TableBorderStrong => UiPart.Border,
            ImGuiCol.Text => UiPart.Text,
            ImGuiCol.TextDisabled => UiPart.Muted,
            ImGuiCol.Header or ImGuiCol.TabActive or ImGuiCol.TabUnfocusedActive or ImGuiCol.TextSelectedBg => UiPart.Selected,
            ImGuiCol.FrameBg => UiPart.Input,
            ImGuiCol.Button or ImGuiCol.Tab or ImGuiCol.TabUnfocused or ImGuiCol.TableHeaderBg => UiPart.Button,
            ImGuiCol.ButtonHovered or ImGuiCol.FrameBgHovered or ImGuiCol.HeaderHovered or ImGuiCol.TabHovered => UiPart.Hover,
            ImGuiCol.ButtonActive or ImGuiCol.FrameBgActive or ImGuiCol.HeaderActive => UiPart.Pressed,
            ImGuiCol.ScrollbarGrab => UiPart.Scrollbar,
            ImGuiCol.SliderGrab or ImGuiCol.SliderGrabActive or ImGuiCol.CheckMark or ImGuiCol.NavHighlight
                or ImGuiCol.PlotHistogram or ImGuiCol.PlotLines => UiPart.Accent,
            _ => (UiPart?)null,
        };
        if (part is not { } key || current == null) return fallback;
        if (slot is ImGuiCol.WindowBg or ImGuiCol.Text or ImGuiCol.TextDisabled or ImGuiCol.Button
            or ImGuiCol.ButtonHovered or ImGuiCol.ButtonActive or ImGuiCol.CheckMark or ImGuiCol.FrameBg
            or ImGuiCol.Border or ImGuiCol.ScrollbarGrab or ImGuiCol.PopupBg)
            Sample(key, fallback);
        else if ((sampled & (1u << (int)key)) == 0)
            current.Defaults[(int)key] = fallback;
        return Override(key) is uint value ? Unpack(value) : fallback;
    }

    internal static Vector4 Default(int theme, UiPart part) =>
        For(theme).Defaults[(int)part] ?? part switch
        {
            UiPart.Rail => Default(theme, UiPart.Window),
            UiPart.Title or UiPart.Knob => Default(theme, UiPart.Text),
            UiPart.Decoration or UiPart.ToggleOn => Default(theme, UiPart.Accent),
            UiPart.ToggleOff => Default(theme, UiPart.Button),
            _ => new Vector4(.45f, .55f, .65f, 1f),
        };
}

internal sealed class UiColorEditor
{
    private static readonly (UiPart Part, string Label)[] Rows =
    [
        (UiPart.Window, "窗口背景"), (UiPart.Rail, "侧边栏"), (UiPart.Header, "标题栏"),
        (UiPart.Panel, "内容面板"), (UiPart.Popup, "弹出菜单"), (UiPart.Border, "边框与分隔线"),
        (UiPart.Title, "页面标题"), (UiPart.Text, "正文"), (UiPart.Muted, "辅助文字"),
        (UiPart.Accent, "强调色"), (UiPart.Decoration, "装饰纹样"),
        (UiPart.Selected, "已选中"), (UiPart.Input, "输入框"), (UiPart.Button, "按钮"),
        (UiPart.Hover, "悬停"), (UiPart.Pressed, "按下"), (UiPart.Scrollbar, "滚动条"),
        (UiPart.ToggleOn, "开关 · 开"), (UiPart.ToggleOff, "开关 · 关"), (UiPart.Knob, "开关滑块"),
    ];

    // Keep the way back legible even when the preview makes text or buttons invisible.
    private static readonly (ImGuiCol Slot, uint Color)[] Controls =
    [
        (ImGuiCol.Text, 0xFFF7F3F0), (ImGuiCol.TextDisabled, 0xFFC8BDB6),
        (ImGuiCol.PopupBg, 0xFF151210), (ImGuiCol.ChildBg, 0xFF151210),
        (ImGuiCol.Border, 0xFF49423C), (ImGuiCol.Separator, 0xFF49423C),
        (ImGuiCol.FrameBg, 0xFF322C27), (ImGuiCol.FrameBgHovered, 0xFF483F38),
        (ImGuiCol.FrameBgActive, 0xFF5B4B40), (ImGuiCol.Button, 0xFF38322D),
        (ImGuiCol.ButtonHovered, 0xFF51453A), (ImGuiCol.ButtonActive, 0xFF695546),
        (ImGuiCol.SliderGrab, 0xFFB5A291), (ImGuiCol.SliderGrabActive, 0xFFF4E4D3),
        (ImGuiCol.ScrollbarGrab, 0xFF6E6056), (ImGuiCol.CheckMark, 0xFFF4E4D3),
    ];

    private Dictionary<string, uint>? draft;
    private int editingTheme;
    private int frame;

    internal Dictionary<string, uint>? Preview(int theme) =>
        draft != null && theme == editingTheme && ImGui.GetFrameCount() - frame is 0 or 1 ? draft : null;

    internal void Draw(Dictionary<string, uint>? colors, int theme, Action<Dictionary<string, uint>> save)
    {
        const string popup = "##ui-colors";
        ImGui.PushID("ui-colors");
        foreach (var (slot, color) in Controls) ImGui.PushStyleColor(slot, UiPaint.Unpack(color));
        try
        {
            if (ImGui.Button("界面配色"))
            {
                draft = new(colors ?? []);
                editingTheme = theme;
                ImGui.OpenPopup(popup);
            }
            if (!ImGui.BeginPopup(popup))
            {
                draft = null;
                return;
            }
            try
            {
                if (draft == null || editingTheme != theme)
                {
                    ImGui.CloseCurrentPopup();
                    draft = null;
                    return;
                }
                frame = ImGui.GetFrameCount();
                var unit = ImGui.GetFontSize();
                var viewport = ImGui.GetMainViewport().WorkSize;
                var width = Math.Min(26 * unit, viewport.X * .87f);
                ImGui.TextUnformatted("界面配色");
                ImGui.SameLine(10.2f * unit);
                ImGui.TextDisabled("透明度 · 0% 为不透明");
                ImGui.Separator();
                var height = Math.Clamp(viewport.Y * .59f, 5 * unit, 29 * unit);
                var visible = ImGui.BeginChild("##parts", new Vector2(width, height), false);
                try
                {
                    if (visible)
                    {
                        foreach (var (part, label) in Rows)
                        {
                            if (part is UiPart.Title or UiPart.Selected or UiPart.ToggleOn) ImGui.Separator();
                            DrawRow(draft, theme, part, label, unit);
                        }
                    }
                }
                finally { ImGui.EndChild(); }
                ImGui.Separator();
                ImGui.TextDisabled("单项设置优先，点击色块选色。");
                if (ImGui.Button("恢复本主题默认"))
                    foreach (var part in UiPaint.Parts) draft.Remove(UiPaint.Key(theme, part));
                ImGui.SameLine();
                if (ImGui.Button("取消"))
                {
                    draft = null;
                    ImGui.CloseCurrentPopup();
                }
                ImGui.SameLine();
                if (ImGui.Button("保存配色") && draft != null)
                {
                    save(draft);
                    draft = null;
                    ImGui.CloseCurrentPopup();
                }
            }
            finally { ImGui.EndPopup(); }
        }
        finally { ImGui.PopStyleColor(Controls.Length); ImGui.PopID(); }
    }

    private static void DrawRow(Dictionary<string, uint> colors, int theme, UiPart part, string label, float unit)
    {
        var key = UiPaint.Key(theme, part);
        var custom = colors.TryGetValue(key, out var value);
        var rgba = custom ? UiPaint.Unpack(value) : UiPaint.Default(theme, part);
        ImGui.PushID((int)part);
        try
        {
            var available = ImGui.GetContentRegionAvail().X;
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(label);
            ImGui.SameLine(7.5f * unit);
            var changed = ImGui.ColorEdit4("##color", ref rgba,
                ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf);
            var transparency = (int)MathF.Round((1f - rgba.W) * 100f);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Max(3 * unit, available - ImGui.GetCursorPosX() - 4.5f * unit));
            if (ImGui.SliderInt("##alpha", ref transparency, 0, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp))
            {
                rgba.W = 1 - transparency / 100f;
                changed = true;
            }
            if (changed) colors[key] = UiPaint.Pack(rgba);
            ImGui.SameLine();
            if (custom || changed)
            {
                if (ImGui.Button("复原")) colors.Remove(key);
            }
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled("默认");
            }
        }
        finally { ImGui.PopID(); }
    }
}

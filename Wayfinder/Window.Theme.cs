using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Wayfinder;

public sealed partial class Plugin
{
    private enum View { Quests, All, Map, Settings, Records }
    private View page;

    private static readonly (ImGuiCol Slot, Vector4 Value)[] Palette =
    [
        (ImGuiCol.WindowBg, new(.022f,.024f,.033f,.988f)),
        (ImGuiCol.TitleBg, new(.037f,.038f,.055f,1)),
        (ImGuiCol.TitleBgActive, new(.055f,.054f,.080f,1)),
        (ImGuiCol.ChildBg, new(.051f,.052f,.071f,.95f)),
        (ImGuiCol.PopupBg, new(.050f,.049f,.066f,.998f)),
        (ImGuiCol.Text, new(.910f,.903f,.955f,1)),
        (ImGuiCol.TextDisabled, new(.50f,.51f,.62f,1)),
        (ImGuiCol.Border, new(.30f,.28f,.39f,.56f)),
        (ImGuiCol.Separator, new(.44f,.39f,.58f,.39f)),
        (ImGuiCol.Header, new(.28f,.20f,.42f,.74f)),
        (ImGuiCol.HeaderHovered, new(.32f,.23f,.48f,.85f)),
        (ImGuiCol.HeaderActive, new(.39f,.26f,.60f,.93f)),
        (ImGuiCol.Button, new(.124f,.115f,.169f,1)),
        (ImGuiCol.ButtonHovered, new(.30f,.22f,.45f,1)),
        (ImGuiCol.ButtonActive, new(.42f,.27f,.67f,1)),
        (ImGuiCol.FrameBg, new(.102f,.10f,.138f,1)),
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
    ];

    private static void Diamond(Vector2 center, float radius, uint tint)
    {
        var list = ImGui.GetWindowDrawList();
        var x = new Vector2(radius, 0);
        var y = new Vector2(0, radius);
        list.AddQuadFilled(center - y, center + x, center + y, center - x, tint);
    }

    private void Masthead(float em)
    {
        var p = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var wide = width >= 45 * em;
        var height = (wide ? 3.65f : 2.35f) * em;
        var art = ImGui.GetWindowDrawList();
        var center = p + new Vector2(height * .5f);
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var tab = wide ? 5.4f * em : (width - 4 * gap) / 5;
        var start = wide ? width - 5 * tab - 4 * gap : 0;
        var rose = center + new Vector2(height * .5f + .60f * em, 0);
        if (wide)
        {
            art.AddCircle(center, height * .46f, 0x99654F64, 52, 1f);
            art.AddCircle(center, height * .41f, 0x85DAA18C, 52, 1f);
            // The two intersecting arcs recall the compass. Leave the text and controls clear.
            var span = start - 15 * em;
            if (span > 2 * em)
            {
                var mid = p + new Vector2(14.5f * em + span * .5f, height * .5f);
                var radius = Math.Min(span * .46f, em * 11f);
                for (var side = -1; side <= 1; side += 2)
                {
                    var previous = mid - new Vector2(radius, 0);
                    for (var i = 1; i <= 32; i++)
                    {
                        var phi = i * MathF.PI / 32f;
                        var point = mid + new Vector2(-MathF.Cos(phi) * radius, MathF.Sin(phi) * em * .57f * side);
                        art.AddLine(previous, point, 0x654F4974, 1);
                        previous = point;
                    }
                }
                art.AddCircle(mid, em * .62f, 0x968F6F8A, 26, 1);
                Diamond(mid, em * .22f, 0xFFE8BCA4);
                Diamond(mid + new Vector2(radius,0), em * .1f, 0xCCDFBFA7);
                Diamond(mid - new Vector2(radius,0), em * .1f, 0xCCDFBFA7);
            }
        }
        if (textures != null && textures.GetFromManifestResource(typeof(Plugin).Assembly, "Wayfinder.Compass.png")
            .GetWrapOrDefault() is { } emblem)
        {
            var pad = new Vector2(height * .045f);
            art.AddImage(emblem.Handle, p + pad, p + new Vector2(height) - pad, Vector2.Zero, Vector2.One, 0xFFFFFFFF);
        }
        var state = passage != null ? (passage.CrossZone ? "跨区行程" : "本区行程") : MapActive && !BatchActive ? (following != null ? "后续任务" : "地图任务") : BatchActive && !run.Active ? "批量执行" : Stage(run.State);
        ImGui.SetCursorScreenPos(rose - new Vector2(0, (wide ? 1.16f : .5f) * em));
        ImGui.TextColored(Gold, "W A Y F I N D E R");
        ImGui.SetCursorScreenPos(wide ? rose + new Vector2(0, .23f * em)
            : p + new Vector2(width - 5.2f * em, height * .5f - .5f * em));
        ImGui.TextColored(run.Active ? Teal : Violet, wide ? $"{state}   ·   {journal.Length} 项" : state);
        ImGui.SetCursorScreenPos(p + new Vector2(start, wide ? height * .5f - em : height));
        PageTab("已接任务", View.Quests, tab, em);
        ImGui.SameLine();
        PageTab("全部任务", View.All, tab, em);
        ImGui.SameLine();
        PageTab("当前地图", View.Map, tab, em);
        ImGui.SameLine();
        PageTab("设置", View.Settings, tab, em);
        ImGui.SameLine();
        PageTab("记录", View.Records, tab, em);
        var y = p.Y + (wide ? height : height + 2 * em) + .31f * em;
        art.AddLine(new(p.X, y), new(p.X + width, y), 0x78594B65);
        art.AddLine(new(p.X, y), new(p.X + 3.65f * em, y), 0xFFE7A593, 1.5f);
        ImGui.SetCursorScreenPos(new(p.X, y + .62f * em));
    }

    private void PageTab(string label, View target, float width, float em)
    {
        var active = page == target;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0, ImGui.GetStyle().FramePadding.Y));
        ImGui.PushStyleColor(ImGuiCol.Button, active ? new Vector4(.19f,.14f,.30f,1) : Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.Text, active ? Violet : Quiet);
        try
        {
            if (ImGui.Button(label, new Vector2(width, 2 * em))) page = target;
            if (active)
            {
                var lo = ImGui.GetItemRectMin();
                var hi = ImGui.GetItemRectMax();
                ImGui.GetWindowDrawList().AddLine(new(lo.X,hi.Y), hi, 0xFFEE9FAD, 2);
            }
        }
        finally { ImGui.PopStyleColor(2); ImGui.PopStyleVar(); }
    }

    private static void Section(string text)
    {
        var em = ImGui.GetFontSize();
        ImGui.Spacing();
        var pos = ImGui.GetCursorScreenPos();
        var end = pos.X + ImGui.GetContentRegionAvail().X;
        Diamond(pos + new Vector2(.31f, .52f) * em, .23f * em, 0xFFEE9FB3);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + .93f * em);
        ImGui.TextColored(Violet, text);
        var left = ImGui.GetItemRectMax().X + em * .68f;
        if (end > left)
            ImGui.GetWindowDrawList().AddLine(new(left, pos.Y + .54f * em), new(end, pos.Y + .54f * em), 0x6B857090);
        ImGui.Spacing();
    }
}

using System.Numerics;
using Dalamud.Bindings.ImGui;
using LocalToolkit.Styling;

namespace Wayfinder;

public sealed partial class Plugin
{
    private string StatusLabel => passage != null ? (passage.CrossZone ? "跨区行程" : "本区行程") :
        MapActive && !BatchActive ? (following != null ? "后续任务" : "地图任务") :
        BatchActive && !run.Active ? "批量执行" : Stage(run.State);

    private static bool RailLayout(float width, float height, float em) =>
        width >= 47 * em && height >= 25 * em;

    private static float RailWidth(float width, float em) =>
        MathF.Round(Math.Clamp(width * .195f, em * 12.15f, em * 15.75f));

    // Keep navigation, header and footer in the same root window as before.
    // The scroll owners, layout storage keys and popup parents stay unchanged.
    private void Contents(float em)
    {
        var root = ImGuiP.GetCurrentWindow();
        var origin = ImGui.GetCursorScreenPos();
        var available = ImGui.GetContentRegionAvail();
        var pad = ImGui.GetStyle().WindowPadding;
        var outer = origin - pad;
        var full = available + pad * 2;
        var rail = RailLayout(full.X, full.Y, em);
        var railWidth = rail ? RailWidth(full.X, em) : 0;
        var inset = pad.X;
        var left = outer.X + railWidth;
        var extent = full.X - railWidth;
        var bar = Math.Max(ImGui.GetFrameHeight() + .7f * em, rail ? 3.24f * em : 2.55f * em);
        var heading = rail ? 2.8f * em : 2.14f * em;
        var foot = full.Y >= 28 * em ? 2.04f * em : 0;
        if (rail) DrawRail(outer, new(railWidth, full.Y), em);
        var top = new Vector2(left, outer.Y);
        Toolbar(top, extent, bar, inset, em, rail);
        if (!open) return;
        var row = new Vector2(left + inset, outer.Y + bar);
        var width = extent - 2 * inset;
        if (rail) PageHeading(row, width, heading, em);
        else CompactTabs(row, width, heading, em);
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && ImGui.IsWindowHovered() && !ImGui.IsAnyItemHovered() &&
            ImGui.IsMouseHoveringRect(top, top + new Vector2(extent, bar + heading)) &&
            (root.Flags & ImGuiWindowFlags.NoMove) == 0)
            ImGuiP.StartMouseMovingWindow(root);

        var bottom = outer.Y + full.Y - foot;
        if (foot > 0)
        {
            var pen = ImGui.GetWindowDrawList();
            pen.AddLine(new(left, bottom), new(left + extent, bottom), RuleInk);
            var mid = bottom + foot * .5f;
            Diamond(new(row.X + .33f * em, mid), .23f * em, Executing ? UiPaint.Ink(UiPart.Accent, 0xFFE7D98D) : AccentInk);
            var text = $"已接 {journal.Length} 项";
            Caption(new(row.X + 1.1f * em, mid), text, MutedInk);
            var region = catalogArea == 0 ? "" : Region(catalogArea);
            if (region.Length > 0 && ImGui.CalcTextSize(region).X < width - ImGui.CalcTextSize(text).X - 5 * em)
                Caption(new(row.X + width, mid), region, MutedInk, 1);
        }
        var body = Pixel(row + new Vector2(0, heading + (rail ? .12f : .56f) * em));
        ImGui.SetCursorScreenPos(body);
        ImGui.BeginGroup();
        try { PageBody(em, bottom - body.Y - .63f * em); }
        finally { ImGui.EndGroup(); }
    }

    private void DrawRail(Vector2 pos, Vector2 size, float em)
    {
        var draw = ImGui.GetWindowDrawList();
        var bottom = pos + size;
        var left = pos.X + em * .65f;
        var right = bottom.X - em * .65f;
        var brand = Math.Clamp(size.Y * .117f, 3.6f * em, 5.3f * em);
        var mid = pos.Y + .5f * brand;
        draw.AddRectFilled(pos, bottom, UiPaint.Ink(UiPart.Rail, 0xFA090909));
        draw.AddRectFilledMultiColor(pos, pos + new Vector2(size.X, brand),
            UiPaint.Ink(UiPart.Decoration, 0x286E3F69), UiPaint.Ink(UiPart.Decoration, 0x164A2C40), 0, 0);
        draw.AddLine(new(bottom.X - 1, pos.Y), bottom - Vector2.UnitX, RuleInk);
        draw.AddLine(new(left, pos.Y + brand), new(right, pos.Y + brand), RuleInk);
        var iconSize = Math.Min(brand * .69f, size.X * .23f);
        var mark = new Vector2(left + .5f * iconSize, mid);
        Compass(mark, iconSize);
        var start = left + iconSize + .56f * em;
        Caption(new(start, mid - .62f * em), "WAYFINDER", TitleInk);
        Caption(new(start, mid + .65f * em), "任务导航", MutedInk);
        var cursor = pos.Y + brand + .35f * em;
        var section = Math.Clamp(size.Y * .045f, 1.62f * em, 2.25f * em);
        var slot = Math.Min(3.42f * em, (size.Y - brand - 2 * section - 2.95f * em) / Pages.Length);
        foreach (var (target, label, _, number) in Pages)
        {
            if (target is View.Quests or View.Settings)
            {
                var group = target == View.Quests ? "任务" : "工具与帮助";
                var axis = cursor + section * .5f;
                Caption(new(left + .58f * em, axis), group, MutedInk);
                draw.AddLine(new(left + ImGui.CalcTextSize(group).X + 1.23f * em, axis), new(right, axis), RuleInk);
                cursor += section;
            }
            var lo = Pixel(new(left, cursor + .13f * em));
            var hi = Pixel(new(right, cursor + slot - .13f * em));
            ImGui.SetCursorScreenPos(lo);
            if (ImGui.InvisibleButton("##view" + number, hi - lo)) page = target;
            var hover = ImGui.IsItemHovered() || ImGui.IsItemFocused();
            var active = page == target;
            if (active || hover)
                draw.AddRectFilled(lo, hi, active ? UiPaint.Ink(UiPart.Selected, 0xE766394D) :
                    UiPaint.Ink(UiPart.Hover, 0xA1533949), .23f * em);
            if (active) draw.AddRectFilled(lo + new Vector2(0,.46f * em),
                new(lo.X + Math.Max(2, .17f * em), hi.Y - .46f * em), AccentInk);
            var center = (lo.Y + hi.Y) * .5f;
            Mark(target, new(left + 1.31f * em, center), 1.13f * em, active ? AccentInk : LightInk);
            Caption(new(left + 2.6f * em, center), label, active || hover ? LightInk : UiPaint.Ink(UiPart.Text, 0xFFE3DDDF));
            Caption(new(right - .6f * em, center), number, active ? LightInk : MutedInk, 1);
            cursor += slot;
        }
        draw.AddLine(new(left, bottom.Y - 2.06f * em), new(right, bottom.Y - 2.06f * em), RuleInk);
        Caption(new(left + .58f * em, bottom.Y - 1.03f * em), BuildLabel, MutedInk);
    }

    private void CompactTabs(Vector2 pos, float width, float height, float em)
    {
        var draw = ImGui.GetWindowDrawList();
        var step = width / Pages.Length;
        foreach (var (target, label, _, number) in Pages)
        {
            var lo = Pixel(pos + new Vector2(step * (int)target, 0));
            var hi = Pixel(pos + new Vector2(step * ((int)target + 1), height));
            ImGui.SetCursorScreenPos(lo);
            if (ImGui.InvisibleButton("##view" + number, hi - lo)) page = target;
            var active = page == target;
            if (active || ImGui.IsItemHovered())
                draw.AddRectFilled(lo, hi, UiPaint.Ink(active ? UiPart.Selected : UiPart.Hover, 0xA1533949), .2f * em);
            Caption((lo + hi) * .5f, label, active ? AccentInk : LightInk, .5f);
            if (active) draw.AddLine(new(lo.X, hi.Y), hi, AccentInk, 2);
        }
    }

    private static readonly View[] Shortcuts = [View.Settings, View.Records];

    private void Toolbar(Vector2 top, float extent, float height, float inset, float em, bool rail)
    {
        var draw = ImGui.GetWindowDrawList();
        var mid = top.Y + height * .5f;
        var left = top.X + inset;
        var right = top.X + extent - inset;
        draw.AddRectFilled(top, top + new Vector2(extent, height), UiPaint.Ink(UiPart.Header, 0xFA090808));
        draw.AddLine(new(top.X, top.Y + height), top + new Vector2(extent, height), RuleInk);
        if (rail)
        {
            var badge = new Vector2(left + em * .90f, mid);
            draw.AddRectFilled(badge - new Vector2(.9f * em), badge + new Vector2(.9f * em), UiPaint.Ink(UiPart.Selected, 0xCE60324C), .32f * em);
            Mark(page, badge, 1.06f * em, AccentInk);
        }
        else Compass(new(left + .92f * em, mid), em * 1.88f);
        left += 2.35f * em;
        var state = StatusLabel;
        Caption(new(left, mid), state, Executing ? UiPaint.Ink(UiPart.Accent, 0xFFE7D98D) : LightInk);
        left += ImGui.CalcTextSize(state).X + .75f * em;
        var close = new Vector2(right - .75f * em, mid);
        ImGui.SetCursorScreenPos(Pixel(close - new Vector2(.87f * em)));
        if (ImGui.InvisibleButton("##closeWayfinder", new Vector2(1.74f * em))) open = false;
        var hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetTooltip("关闭 WAYFINDER");
        var cross = new Vector2(.31f * em);
        draw.AddLine(close - cross, close + cross, hovered ? AccentInk : LightInk, 1.35f);
        cross.X *= -1;
        draw.AddLine(close - cross, close + cross, hovered ? AccentInk : LightInk, 1.35f);
        right -= 2.4f * em;
        draw.AddLine(new(right, mid - .57f * em), new(right, mid + .57f * em), RuleInk);
        right -= .64f * em;
        if (rail)
        {
            foreach (var action in Shortcuts)
            {
                var at = new Vector2(right - em * .85f, mid);
                ImGui.SetCursorScreenPos(Pixel(at - new Vector2(.83f * em)));
                if (ImGui.InvisibleButton(action == View.Settings ? "##settingsShortcut" : "##logShortcut",
                    new Vector2(1.66f * em))) page = action;
                var hot = ImGui.IsItemHovered();
                if (hot) ImGui.SetTooltip(action == View.Settings ? "设置" : "执行记录");
                Mark(action, at, em, hot || page == action ? AccentInk : MutedInk);
                right -= 2.15f * em;
            }
        }
        var searchWidth = Math.Min(17.5f * em, right - left);
        if (searchWidth > 6 * em)
        {
            var start = right - searchWidth;
            var a = new Vector2(start + .81f * em, mid);
            ImGui.SetCursorScreenPos(Pixel(new(start, mid - ImGui.GetFrameHeight() * .5f)));
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(1.72f * em, ImGui.GetStyle().FramePadding.Y));
            try
            {
                ImGui.SetNextItemWidth(searchWidth);
                if (page == View.Quests)
                {
                    var term = filter;
                    ImGui.BeginDisabled(Executing);
                    try { if (ImGui.InputTextWithHint("##journalQuery", "任务名或编号", ref term, 96)) Filter(term); }
                    finally { ImGui.EndDisabled(); }
                }
                else
                {
                    var view = page == View.Map ? mapView : allView;
                    var hint = page is View.Map or View.All ? "任务、编号、发放人或地图" : "搜索全部任务";
                    var term = page is View.Map or View.All ? view.Text : "";
                    if (ImGui.InputTextWithHint(page == View.Map ? "##mapQuery" : "##allQuery", hint, ref term, 96))
                    {
                        view.Text = term;
                        view.Restart();
                        if (page is View.Settings or View.Records) page = View.All;
                    }
                }
            }
            finally { ImGui.PopStyleVar(); }
            draw.AddCircle(a, em * .285f, MutedInk, 18, 1.2f);
            draw.AddLine(a + new Vector2(.21f * em), a + new Vector2(.48f * em), MutedInk, 1.2f);
        }
    }

    private void PageHeading(Vector2 pos, float width, float height, float em)
    {
        var d = ImGui.GetWindowDrawList();
        var mid = pos.Y + height * .5f;
        var (_, title, subtitle, _) = Pages[(int)page];
        Caption(new(pos.X, mid), title, TitleInk);
        var dot = pos.X + ImGui.CalcTextSize(title).X + .81f * em;
        Diamond(new(dot, mid), .14f * em, AccentInk);
        Caption(new(dot + .69f * em, mid), subtitle, MutedInk);

        // Contour lines and a compass point echo the mark without covering the title.
        var clear = dot + 2 * em + ImGui.CalcTextSize(subtitle).X;
        var span = Math.Min(width * .48f, pos.X + width - clear);
        if (span < 5 * em) return;
        var edge = pos.X + width;
        var origin = edge - span;
        for (var line = 0; line < 8; line++)
        {
            Vector2 prev = new(origin, mid);
            for (var j = 1; j <= 42; j++)
            {
                float t = j / 42f;
                var point = new Vector2(origin + t * span,
                    mid + (.36f * MathF.Sin(t * 8 - .31f * line) + .17f * (line - 3.5f)) * em * t);
                d.AddLine(prev, point, UiPaint.Ink(UiPart.Decoration, 0x00F99DBFu | ((uint)(13 + 70 * t) << 24)));
                prev = point;
            }
        }
        Diamond(new(edge - span * .21f, mid), .19f * em, AccentInk);
    }
}

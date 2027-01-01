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
        width >= 46 * em && height >= 26 * em;

    private static float RailWidth(float width, float em) =>
        MathF.Round(Math.Clamp(width * .198f, em * 12.8f, em * 15.8f));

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
        var left = outer.X + railWidth;
        var extent = full.X - railWidth;
        var inset = Math.Clamp(extent * .027f, em * .7f, em * 1.7f);
        var rowHeight = Math.Max(ImGui.GetFrameHeight() + .72f * em, 2.36f * em);
        var bar = rail ? Math.Max(rowHeight, Math.Clamp(full.Y * .072f, 2.85f * em, 3.45f * em))
            : Math.Max(rowHeight, 2.55f * em);
        var heading = rail ? Math.Clamp(full.Y * .076f, 2.35f * em, 3.45f * em) : 2.14f * em;
        var foot = full.Y >= 28 * em ? 2.2f * em : 0;
        if (rail) DrawRail(outer, new(railWidth, full.Y), em);
        var top = new Vector2(left, outer.Y);
        Toolbar(top, extent, bar, inset, em, rail);
        if (!open) return;
        var row = new Vector2(left + inset, outer.Y + bar);
        var width = extent - 2 * inset;
        if (rail) PageHeading(new(left, row.Y), extent, heading, inset, em);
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
            var eye = new Vector2(row.X + .42f * em, mid);
            var offset = new Vector2(.42f * em, 0);
            var lift = new Vector2(.19f, .34f) * em;
            var color = Executing ? AccentInk : MutedInk;
            pen.AddBezierCubic(eye - offset, eye - lift, eye + new Vector2(lift.X, -lift.Y), eye + offset, color, 1.2f);
            pen.AddBezierCubic(eye + offset, eye + lift, eye - new Vector2(lift.X, -lift.Y), eye - offset, color, 1.2f);
            pen.AddCircle(eye, .13f * em, color, 14, 1.2f);
            var text = $"已接 {journal.Length} 项";
            var region = catalogArea == 0 ? "" : Region(catalogArea);
            var command = alias ? "/wf" : "/wayfinder";
            var divider = row.X + width - ImGui.CalcTextSize(command).X - em * .85f;
            Caption(new(row.X + width, mid), command, LightInk, 1);
            pen.AddLine(new(divider, mid - .4f * em), new(divider, mid + .4f * em), RuleInk);
            if (region.Length > 0 && ImGui.CalcTextSize(region).X + ImGui.CalcTextSize(text).X < divider - row.X - 5 * em)
                text += "    ·    " + region;
            Caption(new(row.X + 1.42f * em, mid), text, LightInk);
        }
        var body = Pixel(row + new Vector2(0, heading + (rail ? .12f : .56f) * em));
        ImGui.SetCursorScreenPos(body);
        ImGui.BeginGroup();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(.9f * em, full.Y < 28 * em ? .66f * em : .9f * em));
        try { PageBody(em, width, bottom - body.Y - .58f * em); }
        finally { ImGui.PopStyleVar(); ImGui.EndGroup(); }
    }

    private void DrawRail(Vector2 pos, Vector2 size, float em)
    {
        var draw = ImGui.GetWindowDrawList();
        var bottom = pos + size;
        var left = pos.X + em * .64f;
        var right = bottom.X - em * .64f;
        var compact = size.Y < 30 * em;
        var brand = Math.Clamp(size.Y * .117f, 2.6f * em, 5.3f * em);
        var mid = pos.Y + .5f * brand;
        draw.AddRectFilled(pos, bottom, UiPaint.Ink(UiPart.Rail, 0xF6050403));
        draw.AddRectFilledMultiColor(pos, pos + new Vector2(size.X, brand),
            UiPaint.Ink(UiPart.Decoration, 0x56502840), UiPaint.Ink(UiPart.Decoration, 0x30442236), 0, 0);
        draw.AddLine(new(bottom.X - 1, pos.Y), bottom - Vector2.UnitX, RuleInk);
        draw.AddLine(new(left, pos.Y + brand), new(right, pos.Y + brand), RuleInk);
        var iconSize = Math.Min(brand * .72f, size.X * .25f);
        Compass(new(left + .18f * em + .5f * iconSize, mid), iconSize);
        var start = left + iconSize + .6f * em;
        Caption(new(start, mid - (compact ? 0 : .61f * em)), "WAYFINDER", TitleInk);
        if (!compact)
            Caption(new(start, mid + .65f * em), "任务导航", UiPaint.Ink(UiPart.Muted, 0xFFFFCCDF));
        var cursor = pos.Y + brand + .13f * em;
        var section = compact ? .38f * em : Math.Min(em * 2.14f, size.Y * .046f);
        var slot = Math.Min(3.42f * em, (size.Y - brand - 2 * section - 2.95f * em) / Pages.Length);
        foreach (var (target, label, _, number) in Pages)
        {
            if (target is View.Quests or View.Settings)
            {
                var axis = cursor + section * .54f;
                if (!compact)
                {
                    var group = target == View.Quests ? "任务" : "工具与帮助";
                    Caption(new(left + .65f * em, axis), group, MutedInk);
                    draw.AddLine(new(left + ImGui.CalcTextSize(group).X + 1.33f * em, axis),
                        new(right - .56f * em, axis), RuleInk);
                }
                else if (target != View.Quests)
                    draw.AddLine(new(left + .55f * em, axis), new(right - .55f * em, axis), RuleInk);
                cursor += section;
            }
            var lo = new Vector2(left, cursor);
            var hi = new Vector2(right, cursor + slot * .91f);
            ImGui.SetCursorScreenPos(lo);
            if (ImGui.InvisibleButton("##view" + number, hi - lo))
            {
                if (target == View.Guide) OpenGuide();
                else page = target;
            }
            var hover = ImGui.IsItemHovered() || ImGui.IsItemFocused();
            var active = page == target;
            var center = (lo.Y + hi.Y) * .5f;
            if (active || hover)
                draw.AddRectFilled(lo, hi, active ? SelectedInk : HoverInk, .24f * em);
            if (active)
                draw.AddRectFilled(new(left, center - slot * .28f), new(left + .19f * em, center + slot * .28f), AccentInk, .1f * em);
            var emphasis = target == View.Guide;
            Mark(target, new(left + 1.3f * em, center), 1.12f * em, active || emphasis ? AccentInk : hover ? TitleInk : LightInk);
            var labelX = left + 2.49f * em;
            var numberX = right - .38f * em - ImGui.CalcTextSize(number).X;
            Caption(new(labelX, center), label, active || hover ? TitleInk : emphasis ? AccentInk : LightInk);
            if (labelX + ImGui.CalcTextSize(label).X + .32f * em <= numberX)
                Caption(new(numberX, center), number, active ? TitleInk : MutedInk);
            cursor += slot;
        }
        draw.AddLine(new(left, bottom.Y - 2.2f * em), new(right, bottom.Y - 2.2f * em), RuleInk);
        Caption(new(left + .55f * em, bottom.Y - .97f * em), BuildLabel, MutedInk);
    }

    private void CompactTabs(Vector2 pos, float width, float height, float em)
    {
        var draw = ImGui.GetWindowDrawList();
        // The guide gets a dedicated toolbar button on narrow windows.
        var tabs = Pages.AsSpan(0, (int)View.Guide);
        var step = width / tabs.Length;
        foreach (var (target, label, _, number) in tabs)
        {
            var lo = Pixel(pos + new Vector2(step * (int)target, 0));
            var hi = Pixel(pos + new Vector2(step * ((int)target + 1), height));
            ImGui.SetCursorScreenPos(lo);
            if (ImGui.InvisibleButton("##view" + number, hi - lo)) page = target;
            var active = page == target;
            if (active || ImGui.IsItemHovered())
                draw.AddRectFilled(lo, hi, active ? SelectedInk : HoverInk, .2f * em);
            var title = step < 4.5f * em ? target switch
            {
                View.Quests => "已接", View.All => "全部", View.Map => "地图", _ => label
            } : label;
            Caption((lo + hi) * .5f, title, active ? AccentInk : LightInk, .5f);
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
        draw.AddRectFilled(top, top + new Vector2(extent, height), UiPaint.Ink(UiPart.Header, 0x5713100E));
        draw.AddLine(new(top.X, top.Y + height - 1), top + new Vector2(extent, height - 1), RuleInk);
        if (rail)
        {
            var badge = new Vector2(left + em * .935f, mid);
            draw.AddRectFilled(badge - new Vector2(.935f * em), badge + new Vector2(.935f * em), HoverInk, .3f * em);
            Mark(page, badge, 1.06f * em, AccentInk);
        }
        else Compass(new(left + .92f * em, mid), em * 1.88f);
        left += 2.42f * em;
        var state = StatusLabel;
        Caption(new(left, mid), state, Executing ? UiPaint.Ink(UiPart.Accent, 0xFFE7D98D) : LightInk);
        left += ImGui.CalcTextSize(state).X + .75f * em;
        var slot = rail ? Math.Clamp(extent * .05f, em * 2.02f, em * 2.55f) : 1.74f * em;
        var close = new Vector2(right - slot * .5f, mid);
        bool Tool(string id, Vector2 center, string hint, bool active = false)
        {
            ImGui.SetCursorScreenPos(Pixel(center - new Vector2(.87f * em)));
            var clicked = ImGui.InvisibleButton(id, new Vector2(1.74f * em));
            if (ImGui.IsItemHovered() && ImGui.IsMouseHoveringRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax()))
                ImGui.SetTooltip(hint);
            if (active || ImGui.IsItemHovered() || ImGui.IsItemFocused())
                draw.AddRectFilled(center - new Vector2(.83f * em), center + new Vector2(.83f * em),
                    active ? SelectedInk : HoverInk, .21f * em);
            return clicked;
        }
        if (Tool("##closeWayfinder", close, "关闭 WAYFINDER")) open = false;
        var cross = new Vector2(.315f * em);
        var ink = ImGui.IsItemHovered() ? TitleInk : LightInk;
        draw.AddLine(close - cross, close + cross, ink, 1.35f);
        cross.X *= -1;
        draw.AddLine(close - cross, close + cross, ink, 1.35f);
        right -= slot;
        draw.AddLine(new(right, mid - .6f * em), new(right, mid + .6f * em), RuleInk);
        right -= .28f * em;
        if (rail)
        {
            foreach (var action in Shortcuts)
            {
                var at = new Vector2(right - slot * .5f, mid);
                var settings = action == View.Settings;
                if (Tool(settings ? "##settingsShortcut" : "##logShortcut", at, settings ? "设置" : "执行记录", page == action))
                    page = action;
                var color = page == action ? AccentInk : ImGui.IsItemHovered() ? TitleInk : LightInk;
                if (settings) Gear(at, 1.08f * em, color);
                else Mark(action, at, 1.08f * em, color);
                right -= slot;
            }
        }
        else
        {
            var label = Pages[(int)View.Guide].Label;
            var size = new Vector2(ImGui.CalcTextSize(label).X + .82f * em, 1.72f * em);
            var lo = Pixel(new(right - size.X, mid - size.Y * .5f));
            ImGui.SetCursorScreenPos(lo);
            if (ImGui.InvisibleButton("##guideShortcut", size)) OpenGuide();
            var active = page == View.Guide;
            var hover = ImGui.IsItemHovered() || ImGui.IsItemFocused();
            draw.AddRectFilled(lo, lo + size, active ? SelectedInk : hover ? HoverInk :
                WithOpacity(AccentInk, .12f), .24f * em);
            draw.AddRect(lo, lo + size, active || hover ? AccentInk : WithOpacity(AccentInk, .55f), .24f * em);
            Caption(lo + size * .5f, label, active || hover ? TitleInk : AccentInk, .5f);
            right -= size.X;
        }
        right -= .38f * em;
        var searchWidth = Math.Min(17f * em, right - left);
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
                        if (page is View.Settings or View.Records or View.Thanks or View.Guide) page = View.All;
                    }
                }
            }
            finally { ImGui.PopStyleVar(); }
            var border = ImGui.IsItemActive() ? AccentInk : RuleInk;
            draw.AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), border, .24f * em);
            draw.AddCircle(a, em * .285f, MutedInk, 18, 1.2f);
            draw.AddLine(a + new Vector2(.21f * em), a + new Vector2(.48f * em), MutedInk, 1.2f);
        }
    }

    private void PageHeading(Vector2 start, float width, float height, float pad, float em)
    {
        var draw = ImGui.GetWindowDrawList();
        var (_, title, hint, _) = Pages[(int)page];
        var end = start + new Vector2(width, height);
        var text = start + new Vector2(pad + .65f * em, .5f * height);
        var left = text.X + ImGui.CalcTextSize(title).X + 1.28f * em;
        var subWidth = ImGui.CalcTextSize(hint).X;
        var showSub = left + subWidth <= end.X - pad;
        var patternX = Math.Max(left + (showSub ? subWidth : 0) + em, start.X + width * .55f);
        draw.PushClipRect(start, end, true);
        try
        {
            var tint = UiPaint.Ink(UiPart.Decoration, (AccentInk & 0xFFFFFF) | 0xD6000000);
            draw.AddRectFilledMultiColor(start, end, 0, WithOpacity(tint, .19f), 0, 0);
            if (end.X - patternX >= 3 * em)
                DrawContours(new(patternX, start.Y), end, tint);
            draw.AddRectFilled(new(start.X + pad, text.Y - .5f * em),
                new(start.X + pad + .17f * em, text.Y + .5f * em), AccentInk);
            Caption(text, title, TitleInk);
            if (showSub)
            {
                draw.AddCircleFilled(new(left - .62f * em, text.Y), .085f * em, AccentInk, 8);
                Caption(new(left, text.Y), hint, MutedInk);
            }
        }
        finally { draw.PopClipRect(); }
    }

    private static uint WithOpacity(uint color, float fraction) =>
        color & 0xffffffu | (uint)MathF.Round((color >> 24) * fraction) << 24;

    private static void DrawContours(Vector2 a, Vector2 b, uint ink)
    {
        var draw = ImGui.GetWindowDrawList();
        var w = b.X - a.X;
        var h = b.Y - a.Y;
        var dim = WithOpacity(ink, .39f);
        Span<Vector2> points = stackalloc Vector2[ContourSamples];
        for (var row = 0; row < Contours.Length; ++row)
        {
            var profile = Contours[row];
            for (var i = 0; i < ContourSamples; ++i)
                points[i] = new(a.X + w * i / (ContourSamples - 1), a.Y + profile[i] * h);
            draw.AddPolyline(ref points[0], ContourSamples, row % 5 == 0 ? ink : dim, ImDrawFlags.None, 1f);
        }
        var fade = WithOpacity(UiPaint.Ink(UiPart.Window, 0xF4050403), (ink >> 24) / 255f);
        draw.AddRectFilledMultiColor(a, new(a.X + w * .38f, b.Y), fade, 0, 0, fade);
    }

    private const int ContourSamples = 65;
    private static readonly float[][] Contours = CreateContours();
    private static float[][] CreateContours()
    {
        var data = new float[22][];
        for (var row = 0; row < data.Length; ++row)
        {
            var values = data[row] = new float[ContourSamples];
            var y = (row - 3) / 15f;
            for (var i = 0; i < values.Length; ++i)
            {
                var u = (float)i / (ContourSamples - 1);
                values[i] = y + .205f * MathF.Sin(u * 7.75f + y - 1f)
                    + .078f * MathF.Sin(18f * u - y * 2) + .032f * MathF.Cos(41f * u + y * 3.7f)
                    + .014f * MathF.Sin(59f * u - y);
            }
        }
        return data;
    }
}

using System.Numerics;
using Dalamud.Bindings.ImGui;
using LocalToolkit.Styling;
using Dalamud.Game.ClientState.Conditions;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly QuestCatalog catalog = new();
    private ushort catalogArea;
    private ushort reportedArea;
    private ulong catalogOwner;
    private readonly CatalogFilter allView = new(), mapView = new();
    private bool Executing => run.Requested || run.Active || BatchActive || MapActive;

    private void UpdateCatalog(long now)
    {
        var id = client.IsLoggedIn && !flags[ConditionFlag.LoggingOut] ? identity.ContentId : 0UL;
        var area = id != 0 && client.TerritoryType is > 0 and <= ushort.MaxValue &&
            !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51] && objects.LocalPlayer != null
            ? (ushort)client.TerritoryType : (ushort)0;
        if (catalogOwner != id)
        {
            catalogOwner = id;
            allView.Reset();
            mapView.Reset();
        }
        if (catalogArea != area) { catalogArea = area; mapView.Reset(); reportedArea = 0; }
        if (options.Diagnostics && area != 0 && reportedArea != area && !dialog.InEvent && !InMovie)
        {
            reportedArea = area;
            log.Information("[WAYFINDER] 接取标记核对 {Report}", QuestCatalog.MarkerReport(area));
        }
        catalog.Update(data, identity, id, area, now, MapActive || open && page is View.All or View.Map,
            !dialog.InEvent && !gui.GameUiHidden && !InMovie);
    }

    private const ImGuiWindowFlags CatalogFixed = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;

    private sealed class CatalogFilter
    {
        internal string Text = "", Group = "";
        internal int Status, Page, PerPage, Version = -1;
        internal bool ResetScroll = true;
        private bool byId;

        internal void Restart()
        {
            Page = 0;
            ResetScroll = Dirty = true;
        }

        internal int Layout(bool scroll, int capacity)
        {
            int perPage = scroll ? 0 : Math.Max(1, capacity);
            if (PerPage != perPage)
            {
                Page = perPage == 0 ? 0 : Page * PerPage / perPage;
                if (scroll) ResetScroll = true;
                PerPage = perPage;
            }
            if (scroll) { Page = 0; return 0; }
            int pages = Math.Max(1, (Visible.Length + perPage - 1) / perPage);
            Page = Math.Clamp(Page, 0, pages - 1);
            return pages;
        }
        internal CatalogQuest[] Source = [], Visible = [];
        internal string[] Groups = [];
        internal int Done, Active, Offered, Pending;
        internal bool Dirty = true;

        internal void Reset()
        {
            Version = -1;
            Text = Group = "";
            Status = PerPage = 0;
            Source = Visible = [];
            Groups = [];
            Restart();
        }

        internal void Load(QuestCatalog source, ushort area)
        {
            if (Version == source.Version) return;
            Version = source.Version;
            Source = area == 0 ? source.Rows : source.Rows.Where(q => q.Territory == area).ToArray();
            Done = Source.Count(q => q.Completed);
            Active = Source.Count(q => !q.Completed && q.Accepted);
            Offered = Source.Count(q => q.CanOffer && !q.Completed && !q.Accepted);
            Pending = Source.Count(q => q.PendingOffer);
            Groups = Source.Select(q => q.Category).Where(s => s.Length != 0).Distinct().Order().ToArray();
            if (Group.Length > 0 && !Groups.Contains(Group)) { Group = ""; Restart(); }
            Dirty = true;
        }

        internal void Apply(Func<ushort,string> place, bool sortById)
        {
            if (byId != sortById) { byId = sortById; Restart(); }
            if (!Dirty) return;
            var search = Text.Trim();
            bool Match(string value) => value.Contains(search, StringComparison.OrdinalIgnoreCase);
            var filtered = Source.Where(q =>
                (Group.Length == 0 || q.Category == Group) &&
                (Status switch
                {
                    1 => !q.Completed, 2 => !q.Completed && q.CanOffer && !q.Accepted,
                    3 => q.Accepted, 4 => q.Completed, 5 => !q.Completed && !q.Accepted && !q.OfferCandidate,
                    6 => q.PendingOffer, _ => true,
                }) && (search.Length == 0 || Match(q.Name) || Match(q.IssuerName) || Match(q.Category) ||
                    Match(q.Id.ToString()) || Match(place(q.Territory))));
            Visible = (sortById ? filtered.OrderBy(q => q.Id) :
                filtered.OrderBy(q => q.Level).ThenBy(q => q.Id)).ToArray();
            Dirty = false;
        }
    }

    private static readonly string[] CatalogStates = ["全部状态", "未完成", "可接取", "已接取", "已完成", "暂不可接", "待核实"];

    private void CatalogPage(bool local, float em)
    {
        var room = ImGui.GetContentRegionAvail();
        if (room.Y >= 17 * em) { DrawCatalog(local, em, room, false); return; }
        // Leave room for a complete two-line row even at the minimum size
        // with the active queue and the stop button both visible.
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(ImGui.GetStyle().FramePadding.X, .08f * em));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, .23f * em));
        try { DrawCatalog(local, em, room, true); }
        finally { ImGui.PopStyleVar(2); }
    }

    private void DrawCatalog(bool local, float em, Vector2 room, bool compact)
    {
        if (!compact)
        {
            Section(local && catalogArea != 0 ? $"{Region(catalogArea)} · 任务完成情况" :
                local ? "当前地图 · 任务完成情况" : "全部任务 · 任务完成情况",
                "按接取地图和当前角色统计，重复任务只计一次。可接取需有对应的游戏标记。仅符合常规条件、尚未在接取地确认的任务列为待核实。");
        }
        if (catalog?.Ready != true || catalogOwner == 0 || local && catalogArea == 0)
        {
            ImGui.TextDisabled(catalogOwner == 0 ? "等待当前角色登录…" : "正在核对任务与完成记录…");
            return;
        }
        var view = local ? mapView : allView;
        view.Load(catalog, local ? catalogArea : (ushort)0);
        var total = view.Source.Length;
        var ratio = total == 0 ? 0 : (float)view.Done / total;
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, UiPaint.Color(UiPart.Accent, new(.34f, .25f, .56f, 1)));
        try { ImGui.ProgressBar(ratio, new Vector2(-1, (compact ? 1.2f : 1.42f) * em), $"{view.Done:N0} / {total:N0}    {ratio:P1}"); }
        finally { ImGui.PopStyleColor(); }
        var summary = $"未完成 {total - view.Done:N0}    已接 {view.Active:N0}    可接 {view.Offered:N0}    待核实 {view.Pending:N0}";
        if (!compact && ImGui.CalcTextSize(summary).X <= room.X) ImGui.TextColored(Quiet, summary);
        else if (ImGui.IsItemHovered()) ImGui.SetTooltip(summary);
        var wide = ImGui.GetContentRegionAvail().X > 34 * em;
        ImGui.SetNextItemWidth(wide ? 8 * em : ImGui.GetContentRegionAvail().X * .43f);
        if (ImGui.BeginCombo("##status", CatalogStates[view.Status]))
        {
            try
            {
                for (int i = 0; i < CatalogStates.Length; ++i)
                    if (ImGui.Selectable(CatalogStates[i], i == view.Status))
                    { view.Status = i; view.Restart(); }
            }
            finally { ImGui.EndCombo(); }
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##group", view.Group == "" ? "全部分类" : view.Group))
        {
            try
            {
                if (ImGui.Selectable("全部分类", view.Group == "")) { view.Group = ""; view.Restart(); }
                foreach (var group in view.Groups)
                    if (ImGui.Selectable(group, view.Group == group)) { view.Group = group; view.Restart(); }
            }
            finally { ImGui.EndCombo(); }
        }
        var scroll = local ? options.MapScroll : options.AllScroll;
        var sortById = local ? options.MapSortById : options.AllSortById;
        var scrollChoice = CatalogChoice("##display", scroll, "分页浏览", "连续滚动", 6.7f * em);
        ImGui.SameLine();
        var sortChoice = CatalogChoice("##order", sortById, "按等级", "按任务编号", 7.8f * em);
        if (scrollChoice != scroll || sortChoice != sortById)
        {
            // Only view preferences may change during an active journey.
            var fresh = options.Copy();
            if (local) { fresh.MapScroll = scrollChoice; fresh.MapSortById = sortChoice; }
            else { fresh.AllScroll = scrollChoice; fresh.AllSortById = sortChoice; }
            if (Persist(fresh))
            {
                scroll = scrollChoice;
                sortById = sortChoice;
                view.Restart();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("刷新")) catalog.Refresh();
        if (saveIssue.Length != 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(saveIssue);
        view.Apply(Region, sortById);
        var count = $"{view.Visible.Length:N0} 项";
        var height = MathF.Ceiling(2 * ImGui.GetTextLineHeightWithSpacing() + .26f * em);
        var inline = room.X > 42 * em;
        var notice = local && !Executing && hintUntil > Environment.TickCount64 &&
            ImGui.GetContentRegionAvail().Y > height + 2 * ImGui.GetFrameHeightWithSpacing();
        var available = ImGui.GetContentRegionAvail().Y - (notice ? ImGui.GetTextLineHeightWithSpacing() : 0);
        if (!scroll && !inline) available -= ImGui.GetFrameHeightWithSpacing();
        var pages = view.Layout(scroll, (int)MathF.Floor((available - 2) / height));
        if (!scroll)
        {
            if (inline) ImGui.SameLine();
            CatalogPager(view, pages, em);
        }
        if (room.X >= (scroll ? 24 : inline ? 44 : 27) * em)
        {
            ImGui.SameLine();
            ImGui.TextColored(Quiet, count);
        }
        if (notice)
        {
            ImGui.TextColored(Quiet, hint);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
        }
        if (view.Visible.Length == 0) { ImGui.TextDisabled("没有符合条件的任务。"); return; }

        var visible = ImGui.BeginChild(scroll ? "##questRowsScroll" : "##questRowsPaged", Vector2.Zero, false,
            scroll ? ImGuiWindowFlags.None : CatalogFixed);
        try
        {
            if (!visible) return;
            if (scroll)
            {
                if (view.ResetScroll) { ImGui.SetScrollY(0); view.ResetScroll = false; }
                var clipper = ImGui.ImGuiListClipper();
                try
                {
                    clipper.Begin(view.Visible.Length, height);
                    while (clipper.Step())
                        for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; ++i)
                            CatalogRow(view.Visible[i], local, em, height);
                }
                finally { clipper.Destroy(); }
            }
            else
            {
                var first = view.Page * view.PerPage;
                for (var i = first; i < Math.Min(first + view.PerPage, view.Visible.Length); ++i)
                    CatalogRow(view.Visible[i], local, em, height);
            }
        }
        finally { ImGui.EndChild(); }
    }

    private static bool CatalogChoice(string tag, bool value, string first, string second, float width)
    {
        ImGui.SetNextItemWidth(width);
        if (!ImGui.BeginCombo(tag, value ? second : first)) return value;
        try
        {
            if (ImGui.Selectable(first, !value)) return false;
            if (ImGui.Selectable(second, value)) return true;
            return value;
        }
        finally { ImGui.EndCombo(); }
    }

    private static void CatalogPager(CatalogFilter view, int pages, float em)
    {
        ImGui.BeginDisabled(view.Page == 0);
        if (ImGui.Button("上一页")) view.Page--;
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(3.7f * em);
        int pageNumber = view.Page + 1;
        if (ImGui.InputInt("##jump", ref pageNumber, 0, 0, "%d", ImGuiInputTextFlags.EnterReturnsTrue))
            view.Page = Math.Clamp(pageNumber, 1, pages) - 1;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("输入页码并按回车跳转");
        ImGui.SameLine();
        ImGui.TextColored(Quiet, $"/ {pages}");
        ImGui.SameLine();
        ImGui.BeginDisabled(view.Page + 1 >= pages);
        if (ImGui.Button("下一页")) view.Page++;
        ImGui.EndDisabled();
    }

    private void CatalogRow(CatalogQuest item, bool local, float em, float height)
    {
        var start = ImGui.GetCursorPosY();
        var state = item.Completed ? "已完成" : item.Accepted ? "已接取" : item.CanOffer ? "可接取" :
            item.PendingOffer ? "待核实" : "暂不可接";
        var color = item.Completed ? Teal : item.Accepted ? Violet : item.CanOffer ? Gold : Quiet;
        ImGui.PushID((int)item.Id);
        try
        {
            ImGui.TextColored(color, state);
            ImGui.SameLine();
            ImGui.TextColored(Quiet, $"Lv.{item.Level}");
            ImGui.SameLine();
            if (ImGui.Selectable($"{item.Name}###entry", false) && item.Accepted && !Executing &&
                journal.Any(q => q.Id == item.Id))
            { filter = ""; Select(item.Id); page = View.Quests; }
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                try
                {
                    ImGui.PushTextWrapPos(23 * em);
                    ImGui.TextUnformatted($"{item.Name}   #{item.Id}");
                    ImGui.TextUnformatted($"{item.Category} · {Region(item.Territory)} · {item.IssuerName}");
                    if (item.Repeatable) ImGui.TextColored(Violet, "可重复任务");
                    if (item.Reason.Length != 0) ImGui.TextWrapped(item.Reason);
                    if (item.Accepted) ImGui.TextColored(Teal, "点击查看已接任务");
                    ImGui.PopTextWrapPos();
                }
                finally { ImGui.EndTooltip(); }
            }
            ImGui.TextColored(Quiet, local ? $"#{item.Id}  ·  {item.IssuerName}  ·  {item.Category}" :
                $"#{item.Id}  ·  {Region(item.Territory)}  ·  {item.Category}");
            // One integral line pitch keeps the clipper and the last page
            // aligned even when the font or item spacing uses fractional pixels.
            var gap = ImGui.GetStyle().ItemSpacing.Y;
            ImGui.SetCursorPosY(start + height - gap);
            ImGui.Separator();
        }
        finally { ImGui.PopID(); }
    }

    private void QueueLine(float em, float room)
    {
        var message = BatchActive ? BatchStatus : mapStatus;
        var shortText = message;
        if (ImGui.CalcTextSize(message).X > room)
            shortText = message[..Math.Clamp((int)(room / em) - 1, 1, message.Length)] + "…";
        ImGui.TextColored(Teal, shortText);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(message);
    }

    private void MapButton(float em, float width)
    {
        ImGui.BeginDisabled(catalog?.Ready != true || catalogArea == 0 || catalogOwner == 0 ||
            !catalog.Rows.Any(q => q.Territory == catalogArea && !q.Completed && (q.Accepted || q.CanOffer)));
        try
        {
            if (ImGui.Button("自动完成当前地图所有任务", new Vector2(width, 2.1f * em))) StartMap();
        }
        finally { ImGui.EndDisabled(); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("处理本地图已接和已确认可接的普通任务。待核实项出现可接标记后再纳入本轮。忽略浏览筛选，沿用传送、费用和交付设置。");
    }
}

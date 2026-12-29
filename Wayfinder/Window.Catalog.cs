using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly QuestCatalog catalog = new();
    private ushort catalogArea;
    private ulong catalogOwner;
    private readonly CatalogFilter allView = new(), mapView = new();
    private bool Executing => run.Active || BatchActive || MapActive;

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
        if (catalogArea != area) { catalogArea = area; mapView.Reset(); }
        catalog.Update(data, identity, id, area, now, MapActive || open && page is View.All or View.Map);
    }

    private sealed class CatalogFilter
    {
        internal string Text = "", Group = "";
        internal int Status, Page, Version = -1;
        internal CatalogQuest[] Source = [], Visible = [];
        internal string[] Groups = [];
        internal int Done, Active, Offered;
        internal bool Dirty = true;

        internal void Reset()
        {
            Version = -1;
            Text = Group = "";
            Page = Status = 0;
            Source = Visible = [];
            Groups = [];
            Dirty = true;
        }

        internal void Load(QuestCatalog source, ushort area)
        {
            if (Version == source.Version) return;
            Version = source.Version;
            Source = area == 0 ? source.Rows : source.Rows.Where(q => q.Territory == area).ToArray();
            Done = Source.Count(q => q.Completed);
            Active = Source.Count(q => !q.Completed && q.Accepted);
            Offered = Source.Count(q => q.CanOffer && !q.Completed && !q.Accepted);
            Groups = Source.Select(q => q.Category).Where(s => s.Length != 0).Distinct().Order().ToArray();
            if (!Groups.Contains(Group)) Group = "";
            Dirty = true;
        }

        internal void Apply(Func<ushort,string> place)
        {
            if (!Dirty) return;
            var search = Text.Trim();
            bool Match(string value) => value.Contains(search, StringComparison.OrdinalIgnoreCase);
            Visible = Source.Where(q =>
                (Group.Length == 0 || q.Category == Group) &&
                (Status switch
                {
                    1 => !q.Completed, 2 => !q.Completed && q.CanOffer && !q.Accepted,
                    3 => q.Accepted, 4 => q.Completed, 5 => !q.Completed && !q.Accepted && !q.CanOffer, _ => true,
                }) && (search.Length == 0 || Match(q.Name) || Match(q.IssuerName) || Match(q.Category) ||
                    Match(q.Id.ToString()) || Match(place(q.Territory))))
                .OrderBy(q => q.Completed ? 3 : q.Accepted ? 0 : q.CanOffer ? 1 : 2)
                .ThenBy(q => q.Level).ThenBy(q => q.Id).ToArray();
            Dirty = false;
        }
    }

    private static readonly string[] CatalogStates = ["全部状态", "未完成", "可接取", "已接取", "已完成", "暂不可接"];

    private void CatalogPage(bool local, float em)
    {
        ImGui.TextColored(Gold, local && catalogArea != 0 ? $"{Region(catalogArea)} · 任务完成情况" :
            local ? "当前地图 · 任务完成情况" : "全部任务 · 任务完成情况");
        Help("按当前角色的完成记录统计，重复任务按任务编号只计一次。地图按任务接取点归属。可接取依据当前条件估算，以游戏现场为准。");
        if (catalog?.Ready != true || catalogOwner == 0 || local && catalogArea == 0)
        {
            ImGui.TextDisabled(catalogOwner == 0 ? "等待当前角色登录…" : "正在核对任务与完成记录…");
            return;
        }
        var view = local ? mapView : allView;
        view.Load(catalog, local ? catalogArea : (ushort)0);
        var total = view.Source.Length;
        var ratio = total == 0 ? 0 : (float)view.Done / total;
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, new Vector4(.34f, .25f, .56f, 1));
        try { ImGui.ProgressBar(ratio, new Vector2(-1, 1.42f * em), $"{view.Done:N0} / {total:N0}    {ratio:P1}"); }
        finally { ImGui.PopStyleColor(); }
        ImGui.TextWrapped($"未完成 {total - view.Done:N0}    已接 {view.Active:N0}    可接 {view.Offered:N0}");
        var wide = ImGui.GetContentRegionAvail().X > 34 * em;
        ImGui.SetNextItemWidth(wide ? ImGui.GetContentRegionAvail().X - 20 * em : -1);
        if (ImGui.InputTextWithHint("##search", "任务、编号、发放人或地图", ref view.Text, 96))
        { view.Dirty = true; view.Page = 0; }
        if (wide) ImGui.SameLine();
        ImGui.SetNextItemWidth(wide ? 8 * em : ImGui.GetContentRegionAvail().X * .43f);
        if (ImGui.BeginCombo("##status", CatalogStates[view.Status]))
        {
            try
            {
                for (int i = 0; i < CatalogStates.Length; ++i)
                    if (ImGui.Selectable(CatalogStates[i], i == view.Status))
                    { view.Status = i; view.Dirty = true; view.Page = 0; }
            }
            finally { ImGui.EndCombo(); }
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##group", view.Group == "" ? "全部分类" : view.Group))
        {
            try
            {
                if (ImGui.Selectable("全部分类", view.Group == "")) { view.Group = ""; view.Dirty = true; view.Page = 0; }
                foreach (var group in view.Groups)
                    if (ImGui.Selectable(group, view.Group == group)) { view.Group = group; view.Dirty = true; view.Page = 0; }
            }
            finally { ImGui.EndCombo(); }
        }
        view.Apply(Region);
        const int perPage = 30;
        var pages = Math.Max(1, (view.Visible.Length + perPage - 1) / perPage);
        view.Page = Math.Clamp(view.Page, 0, pages - 1);
        ImGui.BeginDisabled(view.Page == 0);
        if (ImGui.Button("上一页")) view.Page--;
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextColored(Quiet, $"{view.Page + 1}/{pages} · {view.Visible.Length:N0} 项");
        ImGui.SameLine();
        ImGui.BeginDisabled(view.Page + 1 >= pages);
        if (ImGui.Button("下一页")) view.Page++;
        ImGui.EndDisabled();
        if (wide)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("刷新")) catalog.Refresh();
        }
        if (local && !Executing && hintUntil > Environment.TickCount64) ImGui.TextWrapped(hint);
        ImGui.Separator();
        if (view.Visible.Length == 0) { ImGui.TextDisabled("没有符合条件的任务。"); return; }
        ImGui.BeginChild("##questRows", new Vector2(0, Math.Max(5 * em, ImGui.GetContentRegionAvail().Y)));
        try
        {
            var scroll = (local, view.Status, view.Group, view.Text, view.Page, local ? catalogArea : (ushort)0);
            if (lastScroll != scroll) { lastScroll = scroll; ImGui.SetScrollY(0); }
            for (var i = view.Page * perPage; i < Math.Min((view.Page + 1) * perPage, view.Visible.Length); ++i)
            {
                var item = view.Visible[i];
                var state = item.Completed ? "已完成" : item.Accepted ? "已接取" : item.CanOffer ? "可接取" : "暂不可接";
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
                    ImGui.TextColored(Quiet, local ? $"{item.IssuerName}  ·  {item.Category}" :
                        $"{Region(item.Territory)}  ·  {item.Category}");
                    ImGui.Separator();
                }
                finally { ImGui.PopID(); }
            }
        }
        finally { ImGui.EndChild(); }
    }

    private (bool, int, string, string, int, ushort) lastScroll;
    private void QueueLine(float em)
    {
        var message = BatchActive ? BatchStatus : mapStatus;
        var room = ImGui.GetContentRegionAvail().X;
        var shortText = message;
        if (ImGui.CalcTextSize(message).X > room)
            shortText = message[..Math.Clamp((int)(room / em) - 1, 1, message.Length)] + "…";
        ImGui.TextColored(Teal, shortText);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(message);
    }

    private void MapButton(float em)
    {
        ImGui.BeginDisabled(catalog?.Ready != true || catalogArea == 0 || catalogOwner == 0 ||
            !catalog.Rows.Any(q => q.Territory == catalogArea && !q.Completed && (q.Accepted || q.CanOffer)));
        try
        {
            if (ImGui.Button("自动完成当前地图所有任务", new Vector2(-1, 2.1f * em))) StartMap();
        }
        finally { ImGui.EndDisabled(); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("处理这张地图发放的所有未完成普通任务，包括前置完成后解锁的新任务。忽略浏览筛选，沿用传送、费用和交付设置。");
    }
}

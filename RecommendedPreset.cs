using Dalamud.Bindings.ImGui;

namespace LocalToolkit.Styling;

// Explicit scalar allow-list. Never serialize another player's configuration.
internal sealed class RecommendedPreset<T>(params RecommendedPreset<T>.Item[] items)
{
    internal sealed record Item(string Label, Func<T, int> Read, Action<T, int> Put, int Value, string Unit = "")
    {
        internal string Display(int value) => Unit switch
        {
            "" => value == 0 ? "关" : "开",
            "费用" => value switch { 0 => "最短耗时", 1 => "最低费用", _ => "不许付款" },
            "回答" => value switch { 1 => "优先剧本首项", 2 => "优先剧本末项", _ => "仅唯一选项" },
            _ => value + Unit,
        };
    }

    private List<(Item Entry, int Before)>? undo;
    private string feedback = "";

    internal int Changes(T current) => items.Count(i => i.Read(current) != i.Value);

    internal bool Apply(T current, Func<Action<T>, bool> save)
    {
        var changes = items.Where(i => i.Read(current) != i.Value).Select(i => (Entry: i, Before: i.Read(current))).ToList();
        if (changes.Count == 0 || !save(c =>
            {
                foreach (var (item, _) in changes) item.Put(c, item.Value);
            })) return false;
        undo = changes;
        return true;
    }

    internal bool Restore(Func<Action<T>, bool> save)
    {
        if (undo is not { } last || !save(c =>
            {
                foreach (var (item, before) in last)
                    if (item.Read(c) == item.Value) item.Put(c, before);
            })) return false;
        undo = null;
        return true;
    }

    internal void Draw(T current, Func<Action<T>, bool> save, string note)
    {
        if (!ImGui.TreeNode("推荐预设")) return;
        try
        {
            ImGui.TextWrapped(note);
            ImGui.TextWrapped("只应用下列项目。可在本次加载期间撤销最近一次应用，保留之后另行修改的值。");
            var count = Changes(current);
            if (ImGui.BeginChild("##preset-values", new System.Numerics.Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 7)))
            {
                foreach (var i in items)
                {
                    var old = i.Read(current);
                    if (old == i.Value) ImGui.TextDisabled($"{i.Label}  {i.Display(old)}");
                    else ImGui.TextUnformatted($"{i.Label}  {i.Display(old)} → {i.Display(i.Value)}");
                }
            }
            ImGui.EndChild();
            ImGui.BeginDisabled(count == 0);
            if (ImGui.Button(count == 0 ? "已符合预设" : $"应用 {count} 项调整"))
                feedback = Apply(current, save) ? "已保存推荐设置。" : "未应用，请检查保存状态。";
            ImGui.EndDisabled();
            if (undo != null)
            {
                ImGui.SameLine();
                if (ImGui.Button("撤销应用"))
                    feedback = Restore(save) ? "已恢复未另行修改的设置。" : "恢复失败，可重试。";
            }
            if (feedback.Length > 0) ImGui.TextWrapped(feedback);
        }
        finally { ImGui.TreePop(); }
    }
}

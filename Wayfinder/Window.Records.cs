using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Wayfinder;

public sealed partial class Plugin
{
    private const string RecordsTitle = "执行记录###Wayfinder.Records";
    private bool recordsOpen, focusRecords, recordsExpanded, restoreRecords;
    private Vector2 recordsPosition, recordsSize;
    private string[]? displayedRecords;

    private void ToggleRecords()
    {
        recordsOpen = !recordsOpen;
        focusRecords = recordsOpen;
        if (!recordsOpen) RestoreRecords();
    }

    private void RestoreRecords()
    {
        if (!recordsExpanded) return;
        recordsExpanded = false;
        restoreRecords = true;
    }

    private bool DrawRecords(float em)
    {
        var window = CatalogFixed | ImGuiWindowFlags.NoCollapse;
        if (recordsExpanded)
        {
            var viewport = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(viewport.WorkPos);
            ImGui.SetNextWindowSize(viewport.WorkSize);
            window |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings;
        }
        else
        {
            if (restoreRecords)
            {
                ImGui.SetNextWindowPos(recordsPosition);
                ImGui.SetNextWindowSize(recordsSize);
                restoreRecords = false;
            }
            else ImGui.SetNextWindowSize(new Vector2(25, 20) * em, ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSizeConstraints(new Vector2(16, 10) * em, new Vector2(float.MaxValue));
        }
        if (focusRecords) { ImGui.SetNextWindowFocus(); focusRecords = false; }
        var visible = ImGui.Begin(RecordsTitle, ref recordsOpen, window);
        bool owned;
        try
        {
            if (visible && recordsOpen) RecordBody(em);
        }
        finally { owned = FinishWindow(); }
        if (!recordsOpen) RestoreRecords();
        return owned;
    }

    private void RecordBody(float em)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var toggle = 4 * em;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Executing ? Violet : Quiet, StatusLabel);
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - toggle));
        if (ImGui.Button(recordsExpanded ? "还原" : "铺满", new Vector2(toggle, 0)))
        {
            if (recordsExpanded) RestoreRecords();
            else
            {
                recordsPosition = ImGui.GetWindowPos();
                recordsSize = ImGui.GetWindowSize();
                recordsExpanded = true;
            }
        }

        var footer = Executing ? ImGui.GetStyle().ItemSpacing.Y + 2.1f * em : 0;
        var visible = ImGui.BeginChild("##events", new Vector2(0, Math.Max(1, ImGui.GetContentRegionAvail().Y - footer)), true);
        try
        {
            if (visible) EventList();
        }
        finally { ImGui.EndChild(); }
        if (Executing) StopButton(em, width);
    }

    private void EventList()
    {
        if (history.Count == 0)
        {
            ImGui.TextDisabled("暂无执行记录");
            ImGui.TextWrapped("开始任务后，最近的进度会显示在这里。");
            return;
        }
        var entries = displayedRecords ??= history.ToArray();
        ImGui.PushTextWrapPos(0);
        try
        {
            for (var i = entries.Length - 1; i >= 0; i--)
            {
                if (i != entries.Length - 1) ImGui.Separator();
                var line = entries[i];
                if (line.Length > 11 && line.AsSpan(8, 3).SequenceEqual("   "))
                {
                    ImGui.TextColored(i == entries.Length - 1 ? Violet : Quiet, line[..8]);
                    ImGui.SameLine();
                    ImGui.TextUnformatted(line[11..]);
                }
                else ImGui.TextUnformatted(line);
            }
        }
        finally { ImGui.PopTextWrapPos(); }
    }
}

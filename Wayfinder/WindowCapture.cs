using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace Wayfinder;

// Raw ImGui windows do not pass through Dalamud's WindowHost. Take the native
// collision gate for this frame only, never clearing a different window's claim.
internal static unsafe class WindowCapture
{
    private static readonly Action<bool>? inhibit = FindGate();
    private static readonly Func<bool>? readGate = FindReader();
    internal static bool? Inhibited => readGate?.Invoke();

    private static Func<bool>? FindReader()
    {
        try
        {
            return typeof(WindowSystem).GetProperty("ShouldInhibitAtkCollisions",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                ?.GetGetMethod(true)?.CreateDelegate<Func<bool>>();
        }
        catch (Exception) { return null; }
    }

    internal static bool Supported => inhibit != null;

    private static Action<bool>? FindGate()
    {
        try
        {
            var gate = typeof(WindowSystem).GetProperty("ShouldInhibitAtkCollisions",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            return gate?.GetSetMethod(true)?.CreateDelegate<Action<bool>>();
        }
        catch (Exception) { return null; }
    }

    internal static bool Finish()
    {
        if (inhibit == null) return false;
        var root = ImGuiP.GetCurrentWindow().Handle;
        if (root == null || root->Hidden != 0 || (root->Flags & ImGuiWindowFlags.NoMouseInputs) != 0)
            return false;
        var context = ImGui.GetCurrentContext();
        if (!Owns(context.HoveredWindow.Handle, root) &&
            !(context.ActiveId != 0 && Owns(context.ActiveIdWindow.Handle, root) &&
              (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right) ||
               ImGui.IsMouseDown(ImGuiMouseButton.Middle)))) return false;
        inhibit(true);
        return true;
    }

    private static bool Owns(ImGuiWindow* window, ImGuiWindow* root)
    {
        if (window == null || window->Hidden != 0 || window->ViewportId != ImGui.GetMainViewport().ID ||
            (window->Flags & ImGuiWindowFlags.NoMouseInputs) != 0) return false;
        for (var n = 0; window != null && n < 64; n++)
        {
            if (window == root) return true;
            if ((window->Flags & (ImGuiWindowFlags.ChildWindow | ImGuiWindowFlags.Popup)) == 0) break;
            window = window->ParentWindowInBeginStack;
        }
        return false;
    }
}

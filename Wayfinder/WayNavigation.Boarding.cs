using Dalamud.Plugin.Ipc;
using LocalToolkit;

namespace Wayfinder;

internal sealed partial class WayNavigation
{
    private readonly BoardingEvidence boarding = new();
    private ICallGateSubscriber<string>? navigationStatus;
    private NavigationChannel? statusChannel;

    // Observe only the live PathToArea lease. A planned route preview or a
    // stale failure report cannot authorize an interruption or a purchase.
    internal bool TryBoarding(out FerryLeg leg)
    {
        leg = null!;
        try
        {
            var territory = Territory?.Invoke() ?? 0;
            if (disposed || Stopping || selected != NavigationEngine.Realm || world == null ||
                local is not { IsCompleted: false } task || issuedBy is not { } provider || provider != mtr ||
                territory is 0 or > ushort.MaxValue ||
                !mineChannel.Matches(provider) || !stopChannel.Matches(provider)) return false;
            navigationStatus ??= pi.GetIpcSubscriber<string>("MappingTheRealm.GetNavigationStatus");
            statusChannel ??= new(navigationStatus);
            var handler = statusChannel.Handler;
            if (handler is not Func<string> || handler.Method.Module.Assembly != provider ||
                navigationStatus.InvokeFunc() != "UseWarp" || !mine.InvokeFunc() ||
                pi.GetPlugin(provider) is not { IsLoaded: true, InternalName: "MappingTheRealm" } ||
                !boarding.Read(provider, handler, territory, out var current)) return false;

            if (task.IsCompleted || task != local || issuedBy != provider || statusChannel.Handler != handler ||
                !mineChannel.Matches(provider) || !mine.InvokeFunc()) return false;
            leg = current;
            return true;
        }
        catch (Exception)
        {
            // Optional, version-specific evidence. Keep the normal route in
            // charge if a provider is unloading or an endpoint has changed.
            return false;
        }
    }
}

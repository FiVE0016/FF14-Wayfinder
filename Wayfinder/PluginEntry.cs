using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LocalToolkit.Licensing;

namespace Wayfinder;

// Keep Dalamud service injection explicit. Construct the runtime only after local consent.
public sealed class PluginEntry : IDalamudPlugin
{
    private readonly LicenseGate gate;

    public PluginEntry(IDalamudPluginInterface pi, IFramework framework, ICommandManager commands,
        IClientState client, IObjectTable objects, ICondition flags, IDataManager data, IGameGui gui, IPluginLog log, ITextureProvider textures, IPlayerState identity,
        IAddonLifecycle lifecycle, IPartyList party, IUnlockState unlocks, ITargetManager targets, ISeStringEvaluator evaluator)
    {
        log.Information("[卫月环境] {Runtime}", DalamudRuntime.Current);
        gate = new LicenseGate(pi, framework, commands, log, flags, ["/wf", "/wayfinder"],
            () => new Plugin(pi, framework, commands, client, objects, flags, data,
                gui, log, textures, identity, lifecycle, party, unlocks, targets, evaluator));
    }

    public void Dispose() => gate.Dispose();
}

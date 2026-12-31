using System;
using System.Threading;

// Each plugin has a separate load context. Only a core-library tuple crosses
// the boundary, and only on this thread during the native submit call.
// Named TLS does not flow to a queued task or survive disposal of this frame.
internal static class PluginActionScope
{
    private static readonly LocalDataStoreSlot Slot=Thread.GetNamedDataSlot("FF14.LocalToolkit.FF14.ActionOrigin.v1");
    private static readonly string Owner=typeof(PluginActionScope).Assembly.GetName().Name ?? "";

    internal static Submission Enter(uint kind,uint action) => new(Owner,kind,action);

    internal static string? Match(uint kind,uint action) =>
        Thread.GetData(Slot) is ValueTuple<string,uint,uint> value &&
        value.Item2==kind && value.Item3==action &&
        value.Item1 is "LocalToolkit" or "Sparrow" or "Wayfinder" or "Dredgen" ? value.Item1 : null;

    internal readonly ref struct Submission
    {
        private readonly object? previous;
        internal Submission(string owner,uint kind,uint action)
        {
            previous=Thread.GetData(Slot);
            Thread.SetData(Slot,(owner,kind,action));
        }
        public void Dispose() => Thread.SetData(Slot,previous);
    }
}

namespace LocalToolkit;

// Presence of the event is the entire signal. No character or route data leaves the process.
internal sealed class TravelActivity(string owner) : IDisposable
{
    private EventWaitHandle? signal;
    private bool unavailable;
    internal void Set(bool active)
    {
        if (!active) { Dispose(); return; }
        if (signal != null || unavailable || !OperatingSystem.IsWindows()) return;
        try
        {
            signal = new EventWaitHandle(true, EventResetMode.ManualReset,
                $@"Local\FF14.Travel.{Environment.ProcessId}.{owner}");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            unavailable = true;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref signal, null)?.Dispose();
}

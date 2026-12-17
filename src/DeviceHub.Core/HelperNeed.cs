namespace DeviceHub.Core;

internal enum HelperStep { None, Start, Stop }

// Decides when the elevated helper runs: it starts for the first module that needs it and
// ends a minute after the last one was turned off.
internal sealed class HelperNeed
{
    private const int IdleMs = 60_000;
    private long? _idleSince;

    public HelperStep Next(IEnumerable<LoadedModule> active, bool running, long lastUse, long now)
    {
        var uses = active.Select(module => module.Caps().Helper).ToHashSet();
        if (!running || uses.Contains(HelperUse.Always) || uses.Contains(HelperUse.Sometimes))
        {
            _idleSince = null;
            return !running && uses.Contains(HelperUse.Always) ? HelperStep.Start : HelperStep.None;
        }

        _idleSince ??= now;
        if (now - _idleSince < IdleMs || (lastUse > 0 && now - lastUse < IdleMs))
            return HelperStep.None;
        _idleSince = null;
        return HelperStep.Stop;
    }
}

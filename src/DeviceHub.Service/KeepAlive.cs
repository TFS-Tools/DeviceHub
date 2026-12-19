namespace DeviceHub.Service;

// DeviceHub is started again after a crash, but not when the user closed it, and not
// again and again when it keeps crashing.
public sealed class KeepAlive
{
    public const int WindowMs = 10 * 60_000;
    private const int MaxRestarts = 3;
    private readonly Queue<long> _restarts = new();

    public bool Restart(int exitCode, long now)
    {
        if (exitCode == 0)
            return false;
        while (_restarts.Count > 0 && now - _restarts.Peek() >= WindowMs)
            _restarts.Dequeue();
        if (_restarts.Count >= MaxRestarts)
            return false;
        _restarts.Enqueue(now);
        return true;
    }
}

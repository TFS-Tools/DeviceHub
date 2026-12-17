using System.Diagnostics;

namespace DeviceHub.SystemHost;

// Fans stay at a fixed speed until someone changes it, even when the program that
// chose it is gone. This remembers who set them and gives them back to the graphics
// card once that process has ended or stopped renewing its setting.
internal sealed class FanGuard(Func<int, string?, int> toAutomatic, Func<long>? clock = null)
{
    public const int OwnerGone = -2;
    // DeviceHub writes its setting again every minute.
    public const int RenewMs = 180_000;

    private readonly object _gate = new();
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private Process? _owner;
    private long _renewed;
    private int _index;
    private string? _name;

    public int Write(bool auto, int index, string? name, int processId, Func<int> write)
    {
        lock (_gate)
        {
            // Watched before the write, so there is no moment without protection.
            if (!auto && !Watch(index, name, processId))
                return OwnerGone;
            var status = write();
            if (auto && status == 0)
                Forget();
            return status;
        }
    }

    public bool Watching
    {
        get
        {
            lock (_gate)
                return _owner is not null;
        }
    }

    public void Check()
    {
        lock (_gate)
        {
            if (_owner is null || (!_owner.HasExited && _clock() - _renewed < RenewMs))
                return;
            if (toAutomatic(_index, _name) == 0)
                Forget();
        }
    }

    private bool Watch(int index, string? name, int processId)
    {
        if (_owner is null || _owner.Id != processId || _owner.HasExited)
        {
            Process? next = null;
            try
            {
                next = Process.GetProcessById(processId);
                // The open handle keeps Windows from giving the id to another process.
                _ = next.SafeHandle;
                if (next.HasExited)
                    throw new InvalidOperationException();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                next?.Dispose();
                return false;
            }

            Forget();
            _owner = next;
        }

        (_index, _name, _renewed) = (index, name, _clock());
        return true;
    }

    private void Forget()
    {
        _owner?.Dispose();
        _owner = null;
    }
}

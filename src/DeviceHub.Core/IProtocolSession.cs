using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

public interface IProtocolSession : IDisposable
{
    bool IsOpen { get; }
    bool Busy { get; }
    bool HasUnsolicited { get; }
    string? OpenError { get; }
    Action<byte[]>? OnReport { get; set; }

    bool TryOpen();
    IReadOnlyList<byte[]> Drain();
    (bool Ok, byte[] Response, int Error, string? Message) Transact(ProtocolRequest request);
}

using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

public static class SystemHostClient
{
    public static readonly string Folder = HostService.Folder;
    public static string InventoryPath => HostService.InventoryPath;
    public static string ReadInventoryJson() => HostService.ReadInventoryJson();
    public static void EnsureRunning() => HostService.EnsureRunning();
}

public sealed class SystemSession : IProtocolSession
{
    public bool IsOpen { get; private set; }
    public bool Busy => false;
    public bool HasUnsolicited => false;
    public string? OpenError { get; private set; }
    public Action<byte[]>? OnReport { get; set; }

    public static bool IsAllowed(string? hostCall) => HostService.IsAllowed(hostCall);

    public bool TryOpen()
    {
        HostService.EnsureRunning();
        IsOpen = true;
        OpenError = null;
        return true;
    }

    public IReadOnlyList<byte[]> Drain() => [];

    public (bool Ok, byte[] Response, int Error, string? Message) Transact(ProtocolRequest request)
    {
        var result = HostService.Execute(request.HostCall, request.Buffer);
        return (result.Ok, result.Response, result.Ok ? 0 : 1, result.Message);
    }

    public void Dispose() => IsOpen = false;
}

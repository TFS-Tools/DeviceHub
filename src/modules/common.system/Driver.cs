using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.SystemBoard;

// Reads this PC's sensors through the elevated helper.
public sealed class SystemDriver : ModuleDriver
{
    public override IReadOnlyList<PhysicalHidDevice> Find() =>
        [PhysicalHidDevice.Plain(SystemFacts.InstanceId, SystemFacts.VendorId, SystemFacts.ProductId, "This PC", "System")];

    public override IProtocolSession Open(PhysicalHidDevice hardware) => new SystemSession();

    public override bool Allows(ProtocolRequest request) =>
        request.Kind == ReportKind.System && SystemSession.IsAllowed(request.HostCall);
}

public sealed class SystemSession : IProtocolSession
{
    private static readonly HashSet<string> Calls = new(StringComparer.OrdinalIgnoreCase)
    {
        "ping", "caps", "system.get", "system.cpu", "system.memory", "system.board", "system.os", "system.disks", "cpu.temp",
    };

    public bool IsOpen { get; private set; }
    public bool Busy => false;
    public bool HasUnsolicited => false;
    public string? OpenError => null;
    public Action<byte[]>? OnReport { get; set; }

    public static bool IsAllowed(string? hostCall) => !string.IsNullOrWhiteSpace(hostCall) && Calls.Contains(hostCall.Trim());

    public bool TryOpen() => IsOpen = true;

    public IReadOnlyList<byte[]> Drain() => [];

    public (bool Ok, byte[] Response, int Error, string? Message) Transact(ProtocolRequest request)
    {
        if (!IsAllowed(request.HostCall))
            return (false, [], 1, "Host call '" + request.HostCall + "' is not allowed.");
        object? args = null;
        if (request.Buffer is { Length: > 0 } buffer)
        {
            try { args = JsonSerializer.Deserialize<JsonElement>(buffer); }
            catch (JsonException) { args = new { text = Encoding.UTF8.GetString(buffer) }; }
        }

        var (ok, body, error) = Hub.Services.Elevated(request.HostCall, args);
        return (ok, Encoding.UTF8.GetBytes(body.Length > 0 ? body : error), ok ? 0 : 1, ok ? null : error);
    }

    public void Dispose() => IsOpen = false;
}

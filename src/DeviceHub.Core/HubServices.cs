using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DeviceHub.Core;

// DeviceHub's side of the slot: what modules may use from the main app.
internal sealed class HubServices : IHubServices, IHubDisplay
{
    [ModuleInitializer]
    internal static void Install() => Hub.Services = new HubServices();

    public IHubDisplay Display => this;

    public IReadOnlyList<PhysicalHidDevice> UsbDevices() => TransportEnumerator.UsbDevices();
    public IReadOnlyList<PhysicalHidDevice> PciDevices(string idPrefix) => TransportEnumerator.PciDevices(idPrefix);

    public (bool Ok, string Body, string Error) Elevated(string call, object? args = null)
    {
        // Read every second: without administrator rights it must answer at once.
        if (call.Equals("system.get", StringComparison.OrdinalIgnoreCase))
            return (true, HostService.ReadInventoryJson(), "");
        var reply = HostService.Invoke(call, args);
        return (reply.Ok, reply.Body ?? "", reply.Error ?? "");
    }

    public bool TryElevated(string call, object? args = null) => HostService.TryCall(call, args);

    public JsonElement? Worker(string moduleId, string body, int timeoutMs) => ShellWorkers.Call(moduleId, body, timeoutMs);

    public DisplayState Read(string deviceName) => WindowsDisplay.Read(deviceName);
    public bool SetMode(string deviceName, int width, int height, int refresh) => WindowsDisplay.SetMode(deviceName, width, height, refresh);
    public bool SetHdr(string deviceName, bool enabled) => WindowsDisplay.SetHdr(deviceName, enabled);

    public void Log(HubLogLevel level, Exception? error, string template, object?[] values)
    {
        var log = level == HubLogLevel.Trial ? HubLog.Trial : Serilog.Log.Logger;
        log.Write(level switch
        {
            HubLogLevel.Debug => Serilog.Events.LogEventLevel.Debug,
            HubLogLevel.Warning => Serilog.Events.LogEventLevel.Warning,
            _ => Serilog.Events.LogEventLevel.Information,
        }, error, template, values);
    }
}

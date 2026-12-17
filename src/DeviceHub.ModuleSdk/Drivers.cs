using System.Text.Json;

namespace DeviceHub.ModuleSdk;

// The slot for a module's own device access. A module that does not speak plain HID
// puts one public class derived from this into its assembly. DeviceHub creates it only
// when that module is installed, and knows nothing about the library behind it.
public abstract class ModuleDriver
{
    public virtual IReadOnlyList<PhysicalHidDevice> Find() => [];

    public abstract IProtocolSession Open(PhysicalHidDevice hardware);

    // Asked before every request. What is not allowed here never reaches the device.
    public abstract bool Allows(ProtocolRequest request);

    // Another program is using the line. DeviceHub waits and asks again.
    public virtual bool LineTaken() => false;

    // A write is queued (+1) or done (-1), so a long read can make room.
    public virtual void WriteWaiting(PhysicalHidDevice hardware, int change)
    {
    }

    // The same device can be reported under two names.
    public virtual bool SameDevice(string? leftName, int leftProductId, string? rightName, int rightProductId) => false;

    // Corrects what an older version stored. True when something changed.
    public virtual bool Repair(StoredDevice device) => false;

    // False removes the stored record: the module does not support that device.
    public virtual bool Keeps(StoredDevice device) => true;
}

public sealed class StoredDevice
{
    public string Nickname { get; set; } = "";
    public string Product { get; set; } = "";
    public int PollMilliseconds { get; set; }
}

// An open connection to one device.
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

// What DeviceHub offers to every module.
public interface IHubServices
{
    IHubDisplay Display { get; }

    IReadOnlyList<PhysicalHidDevice> UsbDevices();
    IReadOnlyList<PhysicalHidDevice> PciDevices(string idPrefix);

    // Runs a call of the elevated helper, which is started when needed.
    (bool Ok, string Body, string Error) Elevated(string call, object? args = null);
    // The same without starting or waiting for a helper that is not there.
    bool TryElevated(string call, object? args = null);
    // Runs a request in this module's own ICodeShellWorker.
    JsonElement? Worker(string moduleId, string body, int timeoutMs);

    void Log(HubLogLevel level, Exception? error, string template, object?[] values);
}

public interface IHubDisplay
{
    DisplayState Read(string deviceName);
    bool SetMode(string deviceName, int width, int height, int refresh);
    bool SetHdr(string deviceName, bool enabled);
}

public enum HubLogLevel
{
    Debug,
    Information,
    Warning,
    // Details of a function that is not yet proven on the real device.
    Trial,
}

public static class Hub
{
    public static IHubServices Services { get; set; } = new NoHub();

    public static void Debug(string template, params object?[] values) => Services.Log(HubLogLevel.Debug, null, template, values);
    public static void Debug(Exception error, string template, params object?[] values) => Services.Log(HubLogLevel.Debug, error, template, values);
    public static void Information(string template, params object?[] values) => Services.Log(HubLogLevel.Information, null, template, values);
    public static void Trial(string template, params object?[] values) => Services.Log(HubLogLevel.Trial, null, template, values);
    public static void Warning(string template, params object?[] values) => Services.Log(HubLogLevel.Warning, null, template, values);
    public static void Warning(Exception error, string template, params object?[] values) => Services.Log(HubLogLevel.Warning, error, template, values);

    // In the helper processes nobody offers these services.
    private sealed class NoHub : IHubServices, IHubDisplay
    {
        public IHubDisplay Display => this;
        public IReadOnlyList<PhysicalHidDevice> UsbDevices() => [];
        public IReadOnlyList<PhysicalHidDevice> PciDevices(string idPrefix) => [];
        public (bool Ok, string Body, string Error) Elevated(string call, object? args = null) => (false, "", "DeviceHub is not available.");
        public bool TryElevated(string call, object? args = null) => false;
        public JsonElement? Worker(string moduleId, string body, int timeoutMs) => null;
        public DisplayState Read(string deviceName) => new();
        public bool SetMode(string deviceName, int width, int height, int refresh) => false;
        public bool SetHdr(string deviceName, bool enabled) => false;

        public void Log(HubLogLevel level, Exception? error, string template, object?[] values)
        {
        }
    }
}

// Reads the profiles of the maker's own program, so they can be taken over.
public abstract class ModuleImport
{
    public abstract IEnumerable<ManufacturerImportItem> Scan();
}

public sealed class ManufacturerImportItem
{
    public string Id { get; init; } = "";
    public string Source { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public bool CompleteProfile { get; init; }
    public string Name { get; init; } = "";
    public string ForegroundExe { get; init; } = "";
    public Dictionary<string, JsonElement> Settings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? ParentId { get; init; }
}

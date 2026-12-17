namespace DeviceHub.ModuleSdk;

public interface IDeviceModule
{
    string ModuleId { get; }
    string DisplayName { get; }
    string Manufacturer { get; }
    IReadOnlyList<DeviceMatchRule> MatchRules { get; }
    IReadOnlyList<VendorProcessName> VendorProcesses { get; }
    FeatureCatalog Catalog { get; }
    DeviceLayout Layout { get; }
    bool HasBattery => true;
    ModuleCapabilities Capabilities => new();

    ModuleTurn Poll(ModuleContext context);
    ModuleTurn Apply(ModuleContext context);
    DeviceSnapshot EmptySnapshot(DeviceIdentity identity);
}

public enum ReportKind
{
    FeatureSet = 0,
    FeatureGet = 1,
    Output = 2,
    InputRead = 3,
    UsbControl = 4,
    UsbBulk = 5,
    Nvapi = 6,
    System = 7,
    Monitor = 8,
}

public sealed class ModuleContext
{
    public DeviceIdentity Identity { get; set; } = new();
    public string? ProfileJson { get; set; }
    public string? OpaqueState { get; set; }
    public List<ProtocolExchange> Exchanges { get; set; } = [];
    public List<byte[]> Unsolicited { get; set; } = [];
    public bool DeveloperMode { get; set; }
    public bool PauseRequests { get; set; }
    public bool ListenerHeard { get; set; }
    public string Action { get; set; } = "apply";
    public int? HostReportRateMs { get; set; }
}

public sealed class ModuleTurn
{
    public string? OpaqueState { get; set; }
    public DeviceSnapshot? Snapshot { get; set; }
    public List<ProtocolRequest> Requests { get; set; } = [];
    public List<string> DebugLines { get; set; } = [];
    public bool Done { get; set; }
    public bool Failed { get; set; }
    public string? Error { get; set; }
    public string? BackupDocument { get; set; }
    public bool CommitBackupBeforeSend { get; set; }
    public bool RestoreBackup { get; set; }
}

public sealed class ProtocolRequest
{
    public string Id { get; set; } = "";
    public ReportKind Kind { get; set; }
    public byte[] Buffer { get; set; } = [];
    public int ResponseLength { get; set; }
    public string Purpose { get; set; } = "";
    public byte ResponseId { get; set; }
    public int TimeoutMs { get; set; } = 800;
    public string HostCall { get; set; } = "";
    public int ControlCode { get; set; }
    public int ControlValue { get; set; }
    public List<byte[]> ExtraBuffers { get; set; } = [];
}

public sealed class ProtocolExchange
{
    public string Id { get; set; } = "";
    public bool Success { get; set; }
    public int Win32Error { get; set; }
    public byte[] Response { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class DeviceMatchRule
{
    public int VendorId { get; set; }
    public int[] ProductIds { get; set; } = [];
    public string? ProductNameContains { get; set; }
    public string[] NameContainsAll { get; set; } = [];
    public bool RequireVendorCollection { get; set; } = true;
    public bool MatchKeyboardUsage { get; set; }
    public int Priority { get; set; }
}

public sealed class VendorProcessName
{
    public string Product { get; set; } = "";
    public string ImageName { get; set; } = "";
    public bool BlocksDeviceAccess { get; set; } = true;
    public string Manufacturer { get; set; } = "";
    // What goes wrong while both programs run. Empty: the program holds the device.
    public string Effect { get; set; } = "";
    // Filled in by the hub: only this module's devices are affected.
    public string ModuleId { get; set; } = "";
}

public sealed class FeatureCatalog
{
    public List<FeaturePage> Pages { get; set; } = [];
}

public sealed class FeaturePage
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public List<SettingField> Fields { get; set; } = [];
    // The page is hidden until the device has reported this key as "true".
    public string NeedsValue { get; set; } = "";
}

public sealed class SettingField
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "text";
    public bool ProfileScoped { get; set; } = true;
    public string? Hint { get; set; }
    public int? Min { get; set; }
    public int? Max { get; set; }
    public List<string> Choices { get; set; } = [];
    // The control stays inactive until the device has reported this key. A saved
    // profile value must not be shown or sent before that read.
    public bool WaitForRead { get; set; }
}

public sealed class DeviceLayout
{
    public string Svg { get; set; } = "";
    public double Width { get; set; } = 1000;
    public double Height { get; set; } = 1000;
    public List<HitTarget> Targets { get; set; } = [];
    public List<LayoutView> Views { get; set; } = [];
}

public sealed class LayoutView
{
    public string Id { get; set; } = "side";
    public string Title { get; set; } = "Side";
    public double Width { get; set; } = 1000;
    public double Height { get; set; } = 1000;
    public bool Photo { get; set; } = true;
    public List<HitTarget> Targets { get; set; } = [];
}

public sealed class HitTarget
{
    public string ControlId { get; set; } = "";
    public string Label { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
    public bool Programmable { get; set; } = true;
}

public sealed class DeviceIdentity
{
    public string InstanceId { get; set; } = "";
    public int VendorId { get; set; }
    public int ProductId { get; set; }
    public string Product { get; set; } = "";
    public string ManufacturerName { get; set; } = "";
    public string Serial { get; set; } = "";
    public string ContainerId { get; set; } = "";
    public bool HasVendorCollection { get; set; }
    public ushort VendorUsagePage { get; set; }
    public ushort VendorUsage { get; set; }
    public int FeatureReportLength { get; set; }
    public int OutputReportLength { get; set; }
    public int InputReportLength { get; set; }
    public string VendorDevicePath { get; set; } = "";
    public string InputDevicePath { get; set; } = "";
    public string Transport { get; set; } = "";
}

public sealed class DeviceSnapshot
{
    public string Summary { get; set; } = "";
    public int? BatteryPercent { get; set; }
    public string? BatteryStatus { get; set; }
    public bool Connected { get; set; } = true;
    public string Firmware { get; set; } = "";
    public string Link { get; set; } = "";
    public Dictionary<string, string> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? HighlightControlId { get; set; }
    public string? LastError { get; set; }
    public bool CollectionBusy { get; set; }
}

public sealed class ModuleCapabilities
{
    public string Role { get; set; } = "";
    public string Transport { get; set; } = "hid";
    public bool NeedsVendorSession { get; set; } = true;
    public bool InterpretsReports { get; set; }
    // New and not yet confirmed on the real device: the hub writes its details to the
    // log. Without it only warnings and errors are written.
    public bool OnTrial { get; set; }
    public bool BoomMute { get; set; }
    public bool SoftwareLamps { get; set; }
    public bool HostEnergy { get; set; }
    public bool ClaimsKeyboardHook { get; set; }
    public string ImportLabel { get; set; } = "";
    public int PreferredOutputLength { get; set; }
    public int[] VendorUsagePages { get; set; } = [];
    public int FeatureUsagePage { get; set; }
    public int[] CableProductIds { get; set; } = [];
    public int[] ReceiverProductIds { get; set; } = [];
    public string[] AudioNameTokens { get; set; } = [];
    public string[] AnimatedLightPresets { get; set; } = [];
    public Dictionary<string, string> DefaultSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> HostActions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<DeviceFamilyHint> Families { get; set; } = [];
    public List<KnownProductHint> KnownProducts { get; set; } = [];
    // How the module uses the elevated helper. Windows asks for permission when it starts.
    public HelperUse Helper { get; set; }
    // The module covers many models, so the device's own name is better than the module's.
    public bool ReportsModel { get; set; }
    // Names from earlier versions and stand-ins. They are replaced once the model is known.
    public string[] OldNames { get; set; } = [];
    // Devices that only exist in software, made by the maker's program.
    public DeviceFamilyHint VirtualDevices { get; set; } = new();
    public byte StatusReportId { get; set; }
    public int BoomByteIndex { get; set; }
    public byte BoomMicUpMask { get; set; }
    public int LinkByteIndex { get; set; }
    public Dictionary<string, string> LinkCodes { get; set; } = new(StringComparer.Ordinal);
    public int MediaUsagePage { get; set; }
    public int MediaUsage { get; set; }
    // Public type in this module's assembly that the elevated code shell loads.
    // Empty means this module has no background worker.
    public string ShellWorker { get; set; } = "";
}

// A module's background code. The elevated code shell loads this only after the
// main app has loaded that module.
public interface ICodeShellWorker
{
    string Id { get; }
    string Handle(string requestJson);
}

public enum HelperUse
{
    None,
    // Started with the first call and kept while the module is on.
    Sometimes,
    // Started together with the module.
    Always,
}

public sealed class DeviceFamilyHint
{
    public string Key { get; set; } = "";
    public int[] ProductIds { get; set; } = [];
    public string[] NameContains { get; set; } = [];
}

public sealed class KnownProductHint
{
    public int VendorId { get; set; }
    public int ProductId { get; set; }
    public string Name { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string ModelToken { get; set; } = "";
}

public class ModuleSurface
{
    // File paths or names of embedded resources, the best picture first. An empty
    // view asks for the picture of the device card.
    public virtual IReadOnlyList<string> Pictures(string? viewId, string product) => [];

    // Where the maker's program keeps its voice prompts.
    public virtual string? PromptFolder => null;

    // The device answered, but with an error message.
    public virtual bool Refused(byte[] response) => false;

    // Turns on the surround effect of the maker's driver. The note tells what happened.
    public virtual (bool Ready, string? Note) EnableSurround(string endpointId) => (false, null);

    // A read-only greeting for the hardware report.
    public virtual IEnumerable<string> Handshake(PhysicalHidDevice device, Func<HidCollectionInfo, IProtocolSession> open) => [];

    public virtual string? ControlLabel(string controlId) => null;

    public virtual bool OwnsInputPath(string devicePath) => false;

    public virtual byte MediaBit(int virtualKey) => 0;

    public virtual bool TryReadButtons(string devicePath, byte[] report, out byte mask)
    {
        mask = 0;
        return false;
    }

    public virtual bool IsSettingEditable(string key, IReadOnlyDictionary<string, string> values) => true;

    // Names of the settings that currently block this one, so the UI can grey it
    // out and explain why. Empty means the setting is usable.
    public virtual IReadOnlyList<string> SettingBlockedBy(string key, IReadOnlyDictionary<string, string> values) => [];

    // The snapshot is already copied into values. A module overlays the profile
    // values that should win over a stale device echo.
    public virtual void ApplyProfileContext(
        Dictionary<string, string> values,
        IReadOnlyDictionary<string, string> profileText,
        IReadOnlyDictionary<string, bool> profileFlags)
    {
    }

    public virtual bool TryApplyStatus(byte[] report, DeviceSnapshot snapshot) => false;

    public virtual bool TrySpy(byte[] report, int spyIndex, ref int previousMask, out IReadOnlyList<string> pressed, out IReadOnlyList<string> released)
    {
        pressed = [];
        released = [];
        return false;
    }

    // A diverted wheel-movement report; wheelDelta is in Windows units (120 per notch, positive = up).
    public virtual bool TryWheel(byte[] report, int wheelIndex, out int wheelDelta)
    {
        wheelDelta = 0;
        return false;
    }

    public virtual bool HasLampEditor => false;

    public virtual IReadOnlyList<LightChoice> LightModes(IReadOnlyDictionary<string, string> settings) => [];

    public virtual string SelectedMode(IReadOnlyDictionary<string, string> settings) => "";

    public virtual IReadOnlyList<LightOptionGroup> LightOptions(IReadOnlyDictionary<string, string> settings) => [];

    public virtual bool ShowsColor(IReadOnlyDictionary<string, string> settings) => false;

    public virtual bool ShowsSecondColor(IReadOnlyDictionary<string, string> settings) => false;

    public virtual void ChooseMode(IDictionary<string, string> settings, string mode)
    {
    }

    public virtual void ChooseOption(IDictionary<string, string> settings, string key, string value)
    {
    }

    public virtual (byte R, byte G, byte B) Preview(IReadOnlyDictionary<string, string> settings, double time, int side) => (0, 0, 0);

    public virtual bool ShouldAnimate(IReadOnlyDictionary<string, string> settings) => false;

    public virtual IReadOnlyList<ProtocolRequest> LampReports(IReadOnlyDictionary<string, string> settings, double time, bool sendMode) => [];
}

public sealed class LightChoice
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
}

public sealed class LightOptionGroup
{
    public string Label { get; init; } = "";
    public string Key { get; init; } = "";
    public string Selected { get; init; } = "";
    public List<LightChoice> Options { get; init; } = [];
}

public sealed class PackageManifest
{
    public int ManifestVersion { get; set; } = 1;
    public string ModuleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string AssemblyFile { get; set; } = "";
    public string EntryType { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

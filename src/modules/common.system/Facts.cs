using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.SystemBoard;

public static class SystemFacts
{
    public const string ModuleId = "common.system";
    public const string InstanceId = "system-board";
    public const int VendorId = 0xD8B0;
    public const int ProductId = 0x0001;

    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "system",
        Helper = HelperUse.Always, // reads the sensors
        Transport = "system",
        NeedsVendorSession = true,
        InterpretsReports = true,
        KnownProducts =
        [
            new() { VendorId = VendorId, ProductId = ProductId, Name = "This PC", Manufacturer = "System" },
        ],
    };
}

using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.EvgaClc;

public static class ClcFacts
{
    public const int VendorId = 0x2433;
    public const int ProductId = 0xB200;
    public const int PumpMin = 50;
    public const int PumpMax = 100;
    public const int FanMin = 20;
    public const int FanMax = 100;
    public const byte StoreSettings = 0x21;

    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "cooler",
        Helper = HelperUse.Always, // reads the CPU temperature for the fan curve
        OnTrial = true,
        Transport = "usbxpress",
        NeedsVendorSession = true,
        InterpretsReports = true,
        DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["pumpDuty"] = "60",
            ["fanMode"] = "curve",
            ["fanDuty"] = "40",
            ["lightMode"] = "fixed",
        },
        KnownProducts =
        [
            new() { VendorId = VendorId, ProductId = ProductId, Name = "EVGA CLC 240", Manufacturer = "EVGA" },
        ],
        Families =
        [
            new() { Key = "clc", ProductIds = [ProductId], NameContains = ["CLC", "Asetek"] },
        ],
    };
}

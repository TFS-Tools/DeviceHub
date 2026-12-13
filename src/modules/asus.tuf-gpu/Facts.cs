using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public static class TufGpuFacts
{
    public const int FanOff = 0;
    public const int FanMin = 30;
    public const int FanMax = 100;
    public const int ZeroDbLimitC = 70;

    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "gpu",
        Transport = "nvapi",
        NeedsVendorSession = true,
        InterpretsReports = true,
        DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpuFanMode"] = "curve",
            ["gpuFanDuty"] = "40",
            ["gpuZeroDb"] = "false",
        },
        KnownProducts =
        [
            new() { VendorId = 0x10DE, ProductId = 0x2C02, Name = "ASUS TUF RTX 5080", Manufacturer = "ASUS" },
            new() { VendorId = 0x10DE, ProductId = 0, Name = "ASUS TUF RTX 5080", Manufacturer = "ASUS" },
        ],
        Families =
        [
            new() { Key = "tuf-5080", ProductIds = [0x2C02], NameContains = ["TUF", "5080"] },
        ],
    };
}

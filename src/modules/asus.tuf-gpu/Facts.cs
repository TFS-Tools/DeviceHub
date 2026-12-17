using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public static class TufGpuFacts
{
    public const int FanOff = 0;
    public const int FanMin = 30;
    public const int FanMax = 100;
    public const int ZeroDbLimitC = 70;
    // Fanless ends at ZeroDbLimitC and comes back below FanlessAgainC.
    public const int FanlessAgainC = 60;
    // Both fans run at full speed from here until the GPU is below CriticalEndC.
    public const int CriticalC = 85;
    public const int CriticalEndC = 78;

    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "gpu",
        Helper = HelperUse.Always, // sets and guards the fans
        OnTrial = true,
        Transport = "nvapi",
        NeedsVendorSession = true,
        InterpretsReports = true,
        DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpuFanMode"] = "curve",
            ["gpuFanDuty"] = "40",
            ["gpuZeroDb"] = "false",
            ["gpuLight"] = GpuLight.KeepCurrent,
            ["gpuLightR"] = "255",
            ["gpuLightG"] = "255",
            ["gpuLightB"] = "255",
            ["gpuLightSpeed"] = "Normal",
            ["gpuLightDirection"] = "Forward",
        },
        OldNames = ["ASUS TUF GPU"],
        KnownProducts =
        [
            new() { VendorId = 0x10DE, ProductId = 0x2C02, Name = "ASUS TUF RTX 5080", ModelToken = "5080", Manufacturer = "ASUS" },
            new() { VendorId = 0x10DE, ProductId = 0, Name = "ASUS TUF RTX 5080", ModelToken = "5080", Manufacturer = "ASUS" },
        ],
        Families =
        [
            new() { Key = "tuf-5080", ProductIds = [0x2C02], NameContains = ["TUF", "5080"] },
        ],
    };
}

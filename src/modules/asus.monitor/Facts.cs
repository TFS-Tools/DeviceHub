using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

public static class MonitorFacts
{
    public const string ModuleId = "asus.monitor";
    public const int VendorId = 0x0B05;
    public const string OfficialXg32 = "ROG Strix OLED XG32UCWMG";

    public static readonly string[] LiveSettingKeys =
    [
        "brightness", "contrast", "redGain", "greenGain", "blueGain", "saturation",
        "axisRed", "axisYellow", "axisGreen", "axisCyan", "axisBlue", "axisMagenta",
        "gameVisual", "colorTemp", "colorSpace", "gamma", "fpsCounter",
        "uniformBrightness", "hdrSetting", "vrr", "inputSelect", "dpVersion", "kvm", "frameRateBoost",
        "screenSaver", "screenMove", "logoDim", "pixelReminder",
        "taskbarDim", "outerDim", "globalDim",
        "crosshair", "gameTimer", "sniper", "displayAlignment", "elmb", "powerLed",
    ];

    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "monitor",
        Helper = HelperUse.Always, // starts the code shell
        Transport = "monitor",
        ShellWorker = "DeviceHub.Modules.AsusMonitor.DdcWorker",
        NeedsVendorSession = true,
        InterpretsReports = true,
        DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        OldNames = ["ASUS display"],
        KnownProducts =
        [
            new() { VendorId = VendorId, Name = OfficialXg32, Manufacturer = "ASUS", ModelToken = "XG32UCWMG" },
        ],
        Families =
        [
            new() { Key = "xg32-oled", NameContains = ["XG32UCWMG", "XG32"] },
        ],
    };

    public static string OfficialName(string? model) =>
        (model ?? "").Contains("XG32UCWMG", StringComparison.OrdinalIgnoreCase)
            ? OfficialXg32
            : string.IsNullOrWhiteSpace(model) ? "ASUS display" : "ASUS " + model;
}

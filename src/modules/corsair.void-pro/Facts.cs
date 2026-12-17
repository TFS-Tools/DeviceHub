using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.VoidPro;

public static class VoidFacts
{
    public static readonly int[] ProductIds =
    [
        0x0A14, 0x0A16, 0x0A17, 0x0A18, 0x0A1A, 0x0A1D, 0x0A1E, 0x0A1F,
        0x0A2B, 0x0A38, 0x0A4F, 0x0A50, 0x0A51, 0x0A52, 0x0A55, 0x0A56, 0x0A75,
        0x0A3D, 0x0A3E, 0x0A40, 0x0A42, 0x0A64, 0x0A69, 0x0A6B,
        0x1B1C, 0x1B23, 0x1B27, 0x1B29, 0x1B2A,
    ];

    public static readonly string[] AnimatedPresets =
    [
        "rainbow", "watercolor", "rainbow-pulse", "cycle", "wave", "shift",
    ];

    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "headset",
        Helper = HelperUse.Sometimes, // writes the equalizer files
        NeedsVendorSession = true,
        InterpretsReports = true,
        BoomMute = true,
        SoftwareLamps = true,
        ImportLabel = "Import from Corsair iCUE",
        VendorUsagePages = [0xFFC5, 0xFF40, 0xFF42, 0xFF58],
        FeatureUsagePage = 0xFF00,
        CableProductIds = [0x0A50, 0x0A52, 0x0A55],
        AudioNameTokens = ["void", "hs80", "hs70", "hs60", "hs55", "hs50", "virtuoso", "corsair"],
        AnimatedLightPresets = AnimatedPresets,
        StatusReportId = 0x64,
        BoomByteIndex = 2,
        BoomMicUpMask = 0x80,
        LinkByteIndex = 3,
        MediaUsagePage = 0x000C,
        MediaUsage = 0x0001,
        LinkCodes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["16"] = "wired",
            ["38"] = "starting",
            ["49"] = "lost",
            ["51"] = "searching",
            ["52"] = "disconnected",
            ["177"] = "connected",
            ["179"] = "connected",
        },
        Families =
        [
            new() { Key = "void-elite", ProductIds = [0x0A50, 0x0A51, 0x0A52, 0x0A55, 0x0A56, 0x0A75], NameContains = ["VOID ELITE"] },
            new() { Key = "void-pro", ProductIds = [0x0A14, 0x0A16, 0x0A17, 0x0A18, 0x0A1A, 0x0A1D, 0x0A1E, 0x0A1F], NameContains = ["VOID PRO"] },
            new() { Key = "hs70", ProductIds = [0x0A38, 0x0A4F], NameContains = ["HS70"] },
            new() { Key = "hs80", ProductIds = [0x0A64, 0x0A69, 0x0A6B], NameContains = ["HS80"] },
            new() { Key = "void", NameContains = ["VOID"] },
        ],
        ReportsModel = true,
        OldNames = ["Corsair headset", "Corsair VOID", "Corsair Void Pro"],
        KnownProducts =
        [
            new() { VendorId = 0x1B1C, ProductId = 0x0A50, Name = "Corsair VOID ELITE Wireless", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A51, Name = "Corsair VOID ELITE Wireless", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A52, Name = "Corsair VOID ELITE Wireless", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A55, Name = "Corsair VOID ELITE Wireless", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A14, Name = "Corsair VOID RGB", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A16, Name = "Corsair VOID RGB", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A17, Name = "Corsair VOID PRO Wireless", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A1A, Name = "Corsair VOID PRO", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A38, Name = "Corsair HS70", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A4F, Name = "Corsair HS70", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A6B, Name = "Corsair HS80 RGB Wireless", Manufacturer = "Corsair" },
            new() { VendorId = 0x1B1C, ProductId = 0x0A75, Name = "Corsair VOID RGB Elite", Manufacturer = "Corsair" },
        ],
    };
}

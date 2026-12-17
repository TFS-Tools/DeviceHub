using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.StandardKeyboard;

public sealed class StandardKeyboardModule : IDeviceModule
{
    public string ModuleId => "standard.keyboard";
    public string DisplayName => "Standard keyboard";
    public string Manufacturer => "Generic";

    public IReadOnlyList<DeviceMatchRule> MatchRules { get; } =
    [
        new() { VendorId = 0x046D, ProductIds = [0x031D, 0xC31C, 0xC31D, 0xC32B, 0xC328], Priority = 40, RequireVendorCollection = false, MatchKeyboardUsage = true },
        new() { ProductNameContains = "K200", Priority = 30, RequireVendorCollection = false, MatchKeyboardUsage = true },
    ];

    public IReadOnlyList<VendorProcessName> VendorProcesses { get; } =
    [
        new() { Product = "Logitech G HUB", ImageName = "lghub*updater*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*tray*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*crashpad*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*software_manager*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*sso*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*", Manufacturer = "Logitech" },
        new() { Product = "Logi Options+", ImageName = "logioptionsplus.exe", Manufacturer = "Logitech" },
        new() { Product = "Logi Options+", ImageName = "logioptionsplus_agent.exe", Manufacturer = "Logitech" },
        new() { Product = "Logitech Gaming Software", ImageName = "LCore*", Manufacturer = "Logitech" },
        new() { Product = "Logitech Gaming Software", ImageName = "LGS.exe", Manufacturer = "Logitech" },
    ];

    public FeatureCatalog Catalog { get; } = KeyboardCatalog.Build();
    public DeviceLayout Layout { get; } = StandardKeyboardLayout.Build();
    public bool HasBattery => false;
    public ModuleCapabilities Capabilities { get; } = KeyboardFacts.Capabilities();

    public DeviceSnapshot EmptySnapshot(DeviceIdentity identity) => new()
    {
        Summary = string.IsNullOrWhiteSpace(identity.Product) ? "Keyboard" : identity.Product,
        Connected = true,
        Link = "connected",
        Values = { ["linkKind"] = "wired" },
    };

    public ModuleTurn Poll(ModuleContext context) => new()
    {
        Snapshot = EmptySnapshot(context.Identity),
        OpaqueState = context.OpaqueState,
        Done = true,
    };

    public ModuleTurn Apply(ModuleContext context) => new()
    {
        Snapshot = EmptySnapshot(context.Identity),
        Done = true,
        DebugLines = ["Keyboard remaps stay in DeviceHub. No vendor report is sent."],
    };
}

using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

public static class G604Facts
{
    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "mouse",
        Helper = HelperUse.Always, // turns the wheel in windows of elevated programs
        NeedsVendorSession = true,
        InterpretsReports = true,
        HostEnergy = true,
        ImportLabel = "Import from Logitech G HUB",
        PreferredOutputLength = 20,
        ReceiverProductIds = [0xC539],
        DefaultSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["storage"] = "software",
        },
        HostActions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["dpi-up"] = "dpi-up",
            ["dpi-down"] = "dpi-down",
            ["scroll-up"] = "scroll-up",
            ["scroll-down"] = "scroll-down",
            ["g12"] = "mouse-back",
            ["scroll-left"] = "mouse-back",
            ["g13"] = "mouse-forward",
            ["scroll-right"] = "mouse-forward",
            ["middle"] = "middle-click",
        },
        VirtualDevices = new()
        {
            ProductIds = [0xC231, 0xC232],
            NameContains = ["LGVirHid", "LGHUBDEVICE", "LGHUBVirtual", "logi_joy"],
        },
        KnownProducts =
        [
            new() { VendorId = 0x046D, ProductId = 0x4085, Name = "Logitech G604", Manufacturer = "Logitech" },
            new() { VendorId = 0x046D, ProductId = 0xC539, Name = "Logitech G604", Manufacturer = "Logitech" },
        ],
    };
}

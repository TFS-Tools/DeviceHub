using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.StandardKeyboard;

public static class KeyboardFacts
{
    public static ModuleCapabilities Capabilities() => new()
    {
        Role = "keyboard",
        NeedsVendorSession = false,
        ClaimsKeyboardHook = true,
        VirtualDevices = new()
        {
            ProductIds = [0xC231, 0xC232],
            NameContains = ["LGVirHid", "LGHUBDEVICE", "LGHUBVirtual", "logi_joy"],
        },
        KnownProducts =
        [
            new() { VendorId = 0x046D, ProductId = 0x031D, Name = "Logitech K200", ModelToken = "K200", Manufacturer = "Logitech" },
            new() { VendorId = 0x046D, ProductId = 0xC31C, Name = "Logitech K200", ModelToken = "K200", Manufacturer = "Logitech" },
            new() { VendorId = 0x046D, ProductId = 0xC31D, Name = "Logitech K200", ModelToken = "K200", Manufacturer = "Logitech" },
            new() { VendorId = 0x046D, ProductId = 0xC32B, Name = "Logitech K200", ModelToken = "K200", Manufacturer = "Logitech" },
            new() { VendorId = 0x046D, ProductId = 0xC328, Name = "Logitech K200", ModelToken = "K200", Manufacturer = "Logitech" },
        ],
    };
}

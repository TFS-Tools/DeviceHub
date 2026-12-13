using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DeviceHub.Core;

public static class DeviceNaming
{
    public static string Official(string moduleDisplayName, string manufacturer, string product, string busName, int vendorId, int productId = 0)
    {
        var known = KnownModel(vendorId, productId) ?? KnownFromHardwareText(product, busName);
        if (known is not null)
            return known;
        if (vendorId == CorsairAudio.VendorId)
        {
            var corsair = FirstSpecific(busName, product);
            if (!string.IsNullOrWhiteSpace(corsair))
                return corsair.StartsWith("Corsair", StringComparison.OrdinalIgnoreCase) ? corsair : "Corsair " + corsair;
        }
        if (!IsGeneric(moduleDisplayName))
            return moduleDisplayName.Trim();

        if (LooksLikeK200(product, busName, moduleDisplayName) || (vendorId == 0x046D && IsK200Product(productId)))
            return "Logitech K200";

        var maker = CleanMaker(manufacturer, vendorId);
        var model = FirstSpecific(product, busName);
        if (string.IsNullOrWhiteSpace(model) || IsBusNoise(model))
            return string.IsNullOrWhiteSpace(maker) || maker == "Unknown" ? "Keyboard" : maker + " keyboard";
        if (model.StartsWith(maker, StringComparison.OrdinalIgnoreCase))
            return model;
        return maker + " " + model;
    }

    public static bool IsPlaceholder(string? nickname, string product, string busName)
    {
        if (string.IsNullOrWhiteSpace(nickname))
            return true;
        if (nickname.Equals(product, StringComparison.OrdinalIgnoreCase) || nickname.Equals(busName, StringComparison.OrdinalIgnoreCase))
            return IsGeneric(nickname) || IsGeneric(product);
        return IsGeneric(nickname)
            || IsBusNoise(nickname)
            || nickname.Equals("Standard keyboard", StringComparison.OrdinalIgnoreCase)
            || nickname.Equals("Keyboard", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGeneric(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return true;
        var text = name.Trim();
        return text.Equals("USB Receiver", StringComparison.OrdinalIgnoreCase)
            || text.Equals("ASUS TUF GPU", StringComparison.OrdinalIgnoreCase)
            || text.Equals("ASUS display", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Standard keyboard", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Hid Interface", StringComparison.OrdinalIgnoreCase)
            || text.Equals("HID Interface", StringComparison.OrdinalIgnoreCase)
            || text.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase)
            || text.Equals("USB Composite Device", StringComparison.OrdinalIgnoreCase)
            || text.Equals("USB Keyboard", StringComparison.OrdinalIgnoreCase)
            || text.Equals("USB Device", StringComparison.OrdinalIgnoreCase)
            || text.Contains("HID-compliant", StringComparison.OrdinalIgnoreCase)
            || text.Contains("HID Device", StringComparison.OrdinalIgnoreCase)
            || IsBusNoise(text);
    }

    public static bool IsBusNoise(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var text = name.Trim();
        return text.Contains("ASM107", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ASMedia", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Host Controller", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Root Hub", StringComparison.OrdinalIgnoreCase)
            || text.Contains("USB Hub", StringComparison.OrdinalIgnoreCase)
            || text.Contains("SuperSpeed Hub", StringComparison.OrdinalIgnoreCase)
            || text.Contains("eXtensible", StringComparison.OrdinalIgnoreCase)
            || text.Contains("xHCI", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Keyboard", StringComparison.OrdinalIgnoreCase);
    }

    public static bool LooksLikeK200(params string?[] names) =>
        names.Any(name => !string.IsNullOrWhiteSpace(name) && name.Contains("K200", StringComparison.OrdinalIgnoreCase));

    public static bool IsK200Product(int productId) =>
        productId is 0x031D or 0xC31C or 0xC31D or 0xC32B or 0xC328;

    public static bool IsVendorVirtualHid(int vendorId, int productId, params string?[] names)
    {
        if (vendorId == 0x046D && productId is 0xC231 or 0xC232)
            return true;
        return names.Any(name =>
            !string.IsNullOrWhiteSpace(name)
            && (name.Contains("LGVirHid", StringComparison.OrdinalIgnoreCase)
                || name.Contains("LGHUBDEVICE", StringComparison.OrdinalIgnoreCase)
                || name.Contains("LGHUBVirtual", StringComparison.OrdinalIgnoreCase)
                || name.Contains("logi_joy", StringComparison.OrdinalIgnoreCase)));
    }

    public static string FormatPort(string location)
    {
        if (string.IsNullOrWhiteSpace(location))
            return "";
        var port = Regex.Match(location, @"Port_#(\d+)", RegexOptions.IgnoreCase);
        var hub = Regex.Match(location, @"Hub_#(\d+)", RegexOptions.IgnoreCase);
        if (!port.Success)
            return location.Trim();
        var text = "Port " + int.Parse(port.Groups[1].Value);
        if (hub.Success)
            text += ", Hub " + int.Parse(hub.Groups[1].Value);
        return text;
    }

    public static string? KnownFromHardwareText(params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;
            if (LooksLikeK200(text))
                return "Logitech K200";
            if (text.Contains("5080", StringComparison.OrdinalIgnoreCase)
                && (text.Contains("TUF", StringComparison.OrdinalIgnoreCase) || text.Contains("GeForce", StringComparison.OrdinalIgnoreCase)))
                return "ASUS TUF RTX 5080";
            foreach (Match match in Regex.Matches(text, @"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})"))
            {
                var vendor = Convert.ToInt32(match.Groups[1].Value, 16);
                var product = Convert.ToInt32(match.Groups[2].Value, 16);
                var known = KnownModel(vendor, product);
                if (known is not null)
                    return known;
                if (vendor == 0x046D && IsK200Product(product))
                    return "Logitech K200";
            }
        }

        return null;
    }

    public static string? KnownModel(int vendorId, int productId) => (vendorId, productId) switch
    {
        (0x1B1C, 0x0A50) => "Corsair VOID ELITE Wireless",
        (0x1B1C, 0x0A51) => "Corsair VOID ELITE Wireless",
        (0x1B1C, 0x0A52) => "Corsair VOID ELITE Wireless",
        (0x1B1C, 0x0A55) => "Corsair VOID ELITE Wireless",
        (0x1B1C, 0x0A14) => "Corsair VOID RGB",
        (0x1B1C, 0x0A16) => "Corsair VOID RGB",
        (0x1B1C, 0x0A17) => "Corsair VOID PRO Wireless",
        (0x1B1C, 0x0A1A) => "Corsair VOID PRO",
        (0x1B1C, 0x0A38) => "Corsair HS70",
        (0x1B1C, 0x0A4F) => "Corsair HS70",
        (0x1B1C, 0x0A6B) => "Corsair HS80 RGB Wireless",
        (0x1B1C, 0x0A75) => "Corsair VOID RGB Elite",
        (0x046D, 0x4085) => "Logitech G604",
        (0x046D, 0x031D) => "Logitech K200",
        (0x046D, 0xC31C) => "Logitech K200",
        (0x046D, 0xC31D) => "Logitech K200",
        (0x046D, 0xC32B) => "Logitech K200",
        (0x046D, 0xC328) => "Logitech K200",
        (0x2433, 0xB200) => "EVGA CLC 240",
        (0x10DE, 0x2C02) => "ASUS TUF RTX 5080",
        _ => null,
    };

    private static string CleanMaker(string manufacturer, int vendorId)
    {
        if (vendorId == 0x046D)
            return "Logitech";
        if (vendorId == 0x1B1C)
            return "Corsair";
        if (!string.IsNullOrWhiteSpace(manufacturer) && !IsGeneric(manufacturer))
            return manufacturer.Trim();
        return "Unknown";
    }

    private static string FirstSpecific(params string[] names)
    {
        foreach (var name in names)
        {
            if (!IsGeneric(name))
                return name.Trim();
        }

        return "";
    }
}

public readonly record struct UsbPlace(string Controller, string Port, string ReportedName);

public static class UsbTopology
{
    public static UsbPlace Locate(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || instanceId.StartsWith('\\'))
            return new("", "", "");
        if (CM_Locate_DevNode(out var node, instanceId, 0) != 0)
            return new("", "", "");

        var controller = "";
        var port = "";
        var reported = "";
        var hub = "";
        for (var depth = 0; depth < 12; depth++)
        {
            var friendly = ReadString(node, 0xA45C254E, 0xDF1C, 0x4EFD, 0x80, 0x20, 0x67, 0xD1, 0x46, 0xA8, 0x50, 0xE0, 14);
            var description = ReadString(node, 0xA45C254E, 0xDF1C, 0x4EFD, 0x80, 0x20, 0x67, 0xD1, 0x46, 0xA8, 0x50, 0xE0, 2);
            var bus = ReadString(node, 0x540B947E, 0x8B40, 0x45BC, 0xA8, 0xA2, 0x6A, 0x0B, 0x89, 0x4C, 0xBD, 0xA2, 4);
            var location = ReadString(node, 0xA45C254E, 0xDF1C, 0x4EFD, 0x80, 0x20, 0x67, 0xD1, 0x46, 0xA8, 0x50, 0xE0, 15);
            var label = string.IsNullOrWhiteSpace(friendly) ? description : friendly;
            if (string.IsNullOrWhiteSpace(reported) && !DeviceNaming.IsGeneric(bus) && !DeviceNaming.IsBusNoise(bus))
                reported = bus.Trim();
            if (string.IsNullOrWhiteSpace(reported) && !DeviceNaming.IsGeneric(friendly) && !DeviceNaming.IsBusNoise(friendly))
                reported = friendly.Trim();
            if (string.IsNullOrWhiteSpace(port))
                port = DeviceNaming.FormatPort(location);
            if (string.IsNullOrWhiteSpace(controller) && IsController(label))
                controller = label.Trim();
            else if (string.IsNullOrWhiteSpace(hub) && label.Contains("Hub", StringComparison.OrdinalIgnoreCase) && !IsController(label))
                hub = label.Trim();

            if (CM_Get_Parent(out var parent, node, 0) != 0 || parent == 0 || parent == node)
                break;
            node = parent;
        }

        if (!string.IsNullOrWhiteSpace(hub))
            port = string.IsNullOrWhiteSpace(port) ? hub : port + " · " + hub;
        return new(controller, port, reported);
    }

    private static bool IsController(string label) =>
        label.Contains("Host Controller", StringComparison.OrdinalIgnoreCase)
        || label.Contains("eXtensible", StringComparison.OrdinalIgnoreCase)
        || label.Contains("xHCI", StringComparison.OrdinalIgnoreCase);

    private static string ReadString(uint node, uint a, ushort b, ushort c, byte d, byte e, byte f, byte g, byte h, byte i, byte j, byte k, uint pid)
    {
        var key = new HidNative.DevPropKey
        {
            Fmtid = new Guid(a, b, c, d, e, f, g, h, i, j, k),
            Pid = pid,
        };
        var buffer = new byte[512];
        var size = buffer.Length;
        if (CM_Get_DevNode_PropertyW(node, ref key, out _, buffer, ref size, 0) != 0 || size < 4)
            return "";
        return System.Text.Encoding.Unicode.GetString(buffer, 0, Math.Min(size, buffer.Length)).TrimEnd('\0').Trim();
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNode(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint devInst, ref HidNative.DevPropKey key, out uint propertyType, byte[] buffer, ref int bufferSize, uint flags);
}

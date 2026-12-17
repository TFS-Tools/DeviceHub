using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DeviceHub.Core;

public static class DeviceNaming
{
    // The name a person would use: the known model, else what the device says, else the module's name.
    public static string Official(LoadedModule module, string manufacturer, string product, string busName, int vendorId, int productId = 0)
    {
        if ((module.OfficialName(vendorId, productId) ?? KnownFromText(module, product, busName)) is { } known)
            return known;
        if (module.Caps().ReportsModel && FirstSpecific(busName, product) is { Length: > 0 } reported)
            return reported.StartsWith(module.Manufacturer, StringComparison.OrdinalIgnoreCase) ? reported : module.Manufacturer + " " + reported;
        var maker = module.Caps().KnownProducts.FirstOrDefault(item => item.VendorId == vendorId)?.Manufacturer
            ?? (IsGeneric(manufacturer) ? "" : manufacturer.Trim());
        var model = FirstSpecific(product, busName);
        if (!IsGeneric(module.DisplayName) && (model.Length == 0 || !module.Caps().OldNames.Contains(module.DisplayName)))
            return module.DisplayName.Trim();
        if (model.Length == 0)
            return maker.Length == 0 ? "Keyboard" : maker + " keyboard";
        return maker.Length == 0 || model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? model : maker + " " + model;
    }

    // Some adapters hide the device behind their own ids. Its real ids are then in the text.
    private static string? KnownFromText(LoadedModule module, params string?[] texts)
    {
        foreach (var text in texts.Where(item => !string.IsNullOrWhiteSpace(item)))
        {
            if (module.NamedModel(text) is { } named)
                return named;
            foreach (Match match in Regex.Matches(text!, @"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})"))
            {
                if (module.OfficialName(Convert.ToInt32(match.Groups[1].Value, 16), Convert.ToInt32(match.Groups[2].Value, 16)) is { } known)
                    return known;
            }
        }

        return null;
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

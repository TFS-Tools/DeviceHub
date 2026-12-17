using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DeviceHub.Core;

public static class TransportEnumerator
{
    private static readonly Guid UsbDeviceInterface = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    public static IReadOnlyList<PhysicalHidDevice> UsbDevices()
    {
        var seen = new Dictionary<string, PhysicalHidDevice>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in UsbInterfaceDevices().Concat(PnpDevices("USB", "usb")))
            seen[device.GroupId] = device;
        return seen.Values.ToList();
    }

    public static IReadOnlyList<PhysicalHidDevice> PciDevices(string prefix) => PnpDevices("PCI", prefix).ToList();

    private static IEnumerable<PhysicalHidDevice> UsbInterfaceDevices()
    {
        var guid = UsbDeviceInterface;
        var list = HidNative.SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, HidNative.DigcfPresent | HidNative.DigcfDeviceInterface);
        if (list == HidNative.InvalidHandle || list == IntPtr.Zero)
            yield break;

        try
        {
            uint index = 0;
            while (true)
            {
                var data = new HidNative.SpDeviceInterfaceData { CbSize = Marshal.SizeOf<HidNative.SpDeviceInterfaceData>() };
                if (!HidNative.SetupDiEnumDeviceInterfaces(list, IntPtr.Zero, ref guid, index, ref data))
                    break;
                index++;
                var device = TryReadUsbInterface(list, ref guid, data);
                if (device is not null)
                    yield return device;
            }
        }
        finally
        {
            HidNative.SetupDiDestroyDeviceInfoList(list);
        }
    }

    private static IEnumerable<PhysicalHidDevice> PnpDevices(string enumerator, string prefix)
    {
        var list = HidNative.SetupDiGetClassDevsAny(IntPtr.Zero, enumerator, IntPtr.Zero, HidNative.DigcfPresent | HidNative.DigcfAllClasses);
        if (list == HidNative.InvalidHandle || list == IntPtr.Zero)
            yield break;

        try
        {
            uint index = 0;
            while (true)
            {
                var info = new HidNative.SpDevinfoData { CbSize = Marshal.SizeOf<HidNative.SpDevinfoData>() };
                if (!HidNative.SetupDiEnumDeviceInfo(list, index, ref info))
                    break;
                index++;
                var instanceChars = new char[512];
                var instanceId = HidNative.SetupDiGetDeviceInstanceId(list, ref info, instanceChars, instanceChars.Length, out _)
                    ? new string(instanceChars).TrimEnd('\0')
                    : "";
                if (!TryParseVidPid(instanceId, out var vendorId, out var productId))
                    continue;
                var name = ReadRegistry(list, ref info, HidNative.SpdrpFriendlyName)
                    ?? ReadRegistry(list, ref info, HidNative.SpdrpDeviceDesc)
                    ?? enumerator + " " + vendorId.ToString("X4") + ":" + productId.ToString("X4");
                yield return PhysicalHidDevice.Plain(
                    prefix + "-" + vendorId.ToString("X4") + "-" + productId.ToString("X4") + "-" + PhysicalHidDevice.Slug(instanceId),
                    vendorId,
                    productId,
                    name,
                    "",
                    instanceId,
                    instanceId);
            }
        }
        finally
        {
            HidNative.SetupDiDestroyDeviceInfoList(list);
        }
    }

    private static PhysicalHidDevice? TryReadUsbInterface(IntPtr list, ref Guid guid, HidNative.SpDeviceInterfaceData data)
    {
        var devInfo = new HidNative.SpDevinfoData { CbSize = Marshal.SizeOf<HidNative.SpDevinfoData>() };
        if (!HidNative.SetupDiGetDeviceInterfaceDetail(list, ref data, IntPtr.Zero, 0, out var required, ref devInfo) && required <= 0)
            return null;
        var detail = Marshal.AllocHGlobal(required);
        try
        {
            Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
            devInfo = new HidNative.SpDevinfoData { CbSize = Marshal.SizeOf<HidNative.SpDevinfoData>() };
            if (!HidNative.SetupDiGetDeviceInterfaceDetail(list, ref data, detail, required, out _, ref devInfo))
                return null;
            var path = Marshal.PtrToStringUni(detail + 4) ?? "";
            var instanceChars = new char[512];
            var instanceId = HidNative.SetupDiGetDeviceInstanceId(list, ref devInfo, instanceChars, instanceChars.Length, out _)
                ? new string(instanceChars).TrimEnd('\0')
                : path;
            if (!TryParseVidPid(instanceId + " " + path, out var vendorId, out var productId))
                return null;
            var name = ReadRegistry(list, ref devInfo, HidNative.SpdrpFriendlyName)
                ?? ReadRegistry(list, ref devInfo, HidNative.SpdrpDeviceDesc)
                ?? "USB " + vendorId.ToString("X4") + ":" + productId.ToString("X4");
            var serial = ReportedDeviceId.SerialFromInstance(instanceId);
            return PhysicalHidDevice.Plain(
                ReportedDeviceId.UsbKey(vendorId, productId, serial),
                vendorId,
                productId,
                name,
                "",
                path,
                serial ?? "");
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
        }
    }

    public static bool TryParseVidPid(string text, out int vendorId, out int productId)
    {
        vendorId = 0;
        productId = 0;
        var match = Regex.Match(text, @"(?:VID_|VEN_)([0-9A-Fa-f]{4}).*(?:PID_|DEV_)([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
        if (!match.Success)
            return false;
        vendorId = Convert.ToInt32(match.Groups[1].Value, 16);
        productId = Convert.ToInt32(match.Groups[2].Value, 16);
        return true;
    }

    private static string? ReadRegistry(IntPtr list, ref HidNative.SpDevinfoData info, uint property)
    {
        var buffer = new byte[512];
        if (!HidNative.SetupDiGetDeviceRegistryProperty(list, ref info, property, out _, buffer, buffer.Length, out var required) || required <= 2)
            return null;
        var text = Encoding.Unicode.GetString(buffer, 0, required).TrimEnd('\0');
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}

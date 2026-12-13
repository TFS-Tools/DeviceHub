using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DeviceHub.Core;

internal static class HidNative
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileShareRead = 0x1;
    public const uint FileShareWrite = 0x2;
    public const uint OpenExisting = 3;
    public const uint DigcfPresent = 0x2;
    public const uint DigcfAllClasses = 0x4;
    public const uint DigcfDeviceInterface = 0x10;
    public const uint SpdrpFriendlyName = 0x0000000C;
    public const uint SpdrpDeviceDesc = 0x00000000;
    public static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool HidD_GetAttributes(IntPtr device, ref HiddAttributes attributes);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool HidD_GetProductString(IntPtr device, byte[] buffer, int length);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool HidD_GetManufacturerString(IntPtr device, byte[] buffer, int length);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool HidD_GetSerialNumberString(IntPtr device, byte[] buffer, int length);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetPreparsedData(IntPtr device, out IntPtr data);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_FreePreparsedData(IntPtr data);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern int HidP_GetCaps(IntPtr preparsed, ref HidpCaps caps);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_SetFeature(IntPtr device, byte[] buffer, int length);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetFeature(IntPtr device, byte[] buffer, int length);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_SetOutputReport(IntPtr device, byte[] buffer, int length);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SetupDiGetClassDevsAny(IntPtr classGuid, string? enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfo, uint memberIndex, ref SpDevinfoData data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfo, ref SpDevinfoData data, uint property, out uint type, byte[] buffer, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfo, IntPtr deviceInfoData, ref Guid classGuid, uint memberIndex, ref SpDeviceInterfaceData data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfo, ref SpDeviceInterfaceData data, IntPtr detail, int detailSize, out int required, ref SpDevinfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfo);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfo, ref SpDevinfoData deviceInfoData, char[] buffer, int length, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiGetDevicePropertyW(IntPtr deviceInfo, ref SpDevinfoData deviceInfoData, ref DevPropKey key, out uint propertyType, byte[] buffer, int bufferSize, out int required, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(IntPtr handle, byte[] buffer, int bytes, out int read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(IntPtr handle, byte[] buffer, int bytes, out int written, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetOverlappedResult(IntPtr handle, ref System.Threading.NativeOverlapped overlapped, out int transferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CancelIoEx(IntPtr handle, IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    public struct HiddAttributes
    {
        public int Size;
        public ushort VendorId;
        public ushort ProductId;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SpDeviceInterfaceData
    {
        public int CbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SpDevinfoData
    {
        public int CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DevPropKey
    {
        public Guid Fmtid;
        public uint Pid;
    }

    public static readonly DevPropKey ContainerIdKey = new()
    {
        Fmtid = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"),
        Pid = 2,
    };

    public static string ReadWide(Func<byte[], int, bool> read)
    {
        var buffer = new byte[512];
        return read(buffer, buffer.Length) ? Encoding.Unicode.GetString(buffer).TrimEnd('\0') : "";
    }
}

public sealed class HidCollectionInfo
{
    public string DevicePath { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string ContainerId { get; init; } = "";
    public int VendorId { get; init; }
    public int ProductId { get; init; }
    public string Product { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public string Serial { get; init; } = "";
    public ushort UsagePage { get; init; }
    public ushort Usage { get; init; }
    public int InputLength { get; init; }
    public int OutputLength { get; init; }
    public int FeatureLength { get; init; }
    public bool Vendor => CollectionPolicy.IsVendorUsage(UsagePage, Usage);
    public bool ProtectedInput => CollectionPolicy.IsProtectedInput(UsagePage, Usage);
}

public sealed class PhysicalHidDevice
{
    public string GroupId { get; init; } = "";
    public int VendorId { get; init; }
    public int ProductId { get; init; }
    public string Product { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public string Serial { get; init; } = "";
    public string ContainerId { get; init; } = "";
    public string BusReportedName { get; init; } = "";
    public List<HidCollectionInfo> Collections { get; init; } = [];
}

public static class HidEnumerator
{
    public static IReadOnlyList<PhysicalHidDevice> Enumerate(bool includeHidden = false)
    {
        var collections = new List<HidCollectionInfo>();
        HidNative.HidD_GetHidGuid(out var guid);
        var list = HidNative.SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, HidNative.DigcfPresent | HidNative.DigcfDeviceInterface);
        if (list == HidNative.InvalidHandle || list == IntPtr.Zero)
            return [];

        try
        {
            uint index = 0;
            while (true)
            {
                var data = new HidNative.SpDeviceInterfaceData { CbSize = Marshal.SizeOf<HidNative.SpDeviceInterfaceData>() };
                if (!HidNative.SetupDiEnumDeviceInterfaces(list, IntPtr.Zero, ref guid, index, ref data))
                    break;
                index++;
                var info = TryReadInterface(list, ref guid, data);
                if (info is not null)
                    collections.Add(info);
            }
        }
        finally
        {
            HidNative.SetupDiDestroyDeviceInfoList(list);
        }

        return collections
            .GroupBy(item => string.IsNullOrWhiteSpace(item.ContainerId) ? ReportedDeviceId.Key(item.VendorId, item.ProductId, item.Serial) : item.ContainerId)
            .Select(group =>
            {
                var first = group.First();
                var place = UsbTopology.Locate(first.InstanceId);
                var serial = group.Select(item => item.Serial).FirstOrDefault(ReportedDeviceId.IsDeviceSerial) ?? "";
                return new PhysicalHidDevice
                {
                    GroupId = ReportedDeviceId.Key(first.VendorId, first.ProductId, serial),
                    VendorId = first.VendorId,
                    ProductId = first.ProductId,
                    Product = group.Select(item => item.Product).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name) && !DeviceNaming.IsGeneric(name) && !DeviceNaming.IsBusNoise(name))
                        ?? group.Select(item => item.Product).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "",
                    Manufacturer = group.Select(item => item.Manufacturer).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "",
                    Serial = serial,
                    ContainerId = first.ContainerId,
                    BusReportedName = place.ReportedName,
                    Collections = group.ToList(),
                };
            })
            .Where(device => includeHidden || !DeviceNaming.IsVendorVirtualHid(
                device.VendorId,
                device.ProductId,
                device.Product,
                device.BusReportedName,
                device.Collections.Select(item => item.InstanceId).FirstOrDefault()))
            .ToList();
    }

    private static readonly Dictionary<string, HidCollectionInfo> InterfaceCache = new(StringComparer.OrdinalIgnoreCase);

    private static HidCollectionInfo? TryReadInterface(IntPtr list, ref Guid guid, HidNative.SpDeviceInterfaceData data)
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
            if (InterfaceCache.TryGetValue(path, out var cached))
                return cached;
            var instanceChars = new char[512];
            var instanceId = HidNative.SetupDiGetDeviceInstanceId(list, ref devInfo, instanceChars, instanceChars.Length, out _)
                ? new string(instanceChars).TrimEnd('\0')
                : path;

            var container = "";
            var key = HidNative.ContainerIdKey;
            var property = new byte[16];
            if (HidNative.SetupDiGetDevicePropertyW(list, ref devInfo, ref key, out _, property, property.Length, out var propertySize, 0) && propertySize >= 16)
                container = new Guid(property).ToString();

            var handle = HidNative.CreateFile(path, 0, HidNative.FileShareRead | HidNative.FileShareWrite, IntPtr.Zero, HidNative.OpenExisting, 0, IntPtr.Zero);
            if (handle == HidNative.InvalidHandle)
                return null;

            try
            {
                var attributes = new HidNative.HiddAttributes { Size = Marshal.SizeOf<HidNative.HiddAttributes>() };
                if (!HidNative.HidD_GetAttributes(handle, ref attributes))
                    return null;
                if (!HidNative.HidD_GetPreparsedData(handle, out var preparsed))
                    return null;
                try
                {
                    var caps = new HidNative.HidpCaps { Reserved = new ushort[17] };
                    if (HidNative.HidP_GetCaps(preparsed, ref caps) != 0x00110000)
                        return null;

                    var info = new HidCollectionInfo
                    {
                        DevicePath = path,
                        InstanceId = instanceId,
                        ContainerId = container,
                        VendorId = attributes.VendorId,
                        ProductId = attributes.ProductId,
                        Product = HidNative.ReadWide((buffer, length) => HidNative.HidD_GetProductString(handle, buffer, length)),
                        Manufacturer = HidNative.ReadWide((buffer, length) => HidNative.HidD_GetManufacturerString(handle, buffer, length)),
                        Serial = HidNative.ReadWide((buffer, length) => HidNative.HidD_GetSerialNumberString(handle, buffer, length)),
                        UsagePage = caps.UsagePage,
                        Usage = caps.Usage,
                        InputLength = caps.InputReportByteLength,
                        OutputLength = caps.OutputReportByteLength,
                        FeatureLength = caps.FeatureReportByteLength,
                    };
                    InterfaceCache[path] = info;
                    return info;
                }
                finally
                {
                    HidNative.HidD_FreePreparsedData(preparsed);
                }
            }
            finally
            {
                HidNative.CloseHandle(handle);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
        }
    }
}

// Identity comes from the vendor id, product id, and serial the device sends.
// A Windows container id or a USB location path changes when the port changes.
public static class ReportedDeviceId
{
    public static string Key(int vendorId, int productId, string? serial)
    {
        var id = vendorId.ToString("X4") + productId.ToString("X4");
        return IsDeviceSerial(serial) ? id + serial!.Trim() : id;
    }

    public static string UsbKey(int vendorId, int productId, string? serial) =>
        "usb-" + vendorId.ToString("X4") + "-" + productId.ToString("X4")
        + (IsDeviceSerial(serial) ? "-" + serial!.Trim() : "");

    public static string? SerialFromInstance(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return null;
        var tail = instanceId.Split('\\', '/').LastOrDefault()?.Trim();
        return IsDeviceSerial(tail) ? tail : null;
    }

    public static bool IsDeviceSerial(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return false;
        var text = serial.Trim();
        if (text.Length < 4 || text.All(ch => ch == '0'))
            return false;
        // Windows location ids look like 5&2A6F8B8&0&4. Those follow the port, not the device.
        return !System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d+&[0-9A-Fa-f]+&\d+&\d+$");
    }
}

using System.Runtime.InteropServices;

namespace DeviceHub.Core;

public sealed class DisplayModeOption
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int Refresh { get; init; }
    public string Label => Width + " × " + Height + " @ " + Refresh + " Hz";
}

public sealed class DisplayState
{
    public int X { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Refresh { get; init; }
    public bool Hdr { get; init; }
    public bool HdrSupported { get; init; }
    public List<DisplayModeOption> Modes { get; init; } = [];
}

public static class WindowsDisplay
{
    private const int EnumCurrentSettings = -1;
    private const int CdsUpdateRegistry = 0x00000001;
    private const int CdsNoReset = 0x10000000;
    private const int DmPosition = 0x00000020;
    private const int DmDisplayOrientation = 0x00000080;
    private const int DmPelsWidth = 0x00080000;
    private const int DmPelsHeight = 0x00100000;
    private const int DmDisplayFrequency = 0x00400000;
    private const uint DisplayAttachedToDesktop = 0x00000001;
    private const uint DisplayMirroringDriver = 0x00000008;
    private const uint QdcOnlyActive = 2;
    private const int GetAdvancedColorInfo = 9;
    private const int SetAdvancedColorState = 10;

    public static DisplayState Read(string deviceName)
    {
        var modes = Modes(deviceName);
        var current = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        if (!EnumDisplaySettingsEx(deviceName, EnumCurrentSettings, ref current, 0))
            return new DisplayState { Modes = modes };
        var hdr = ReadHdrSafe(deviceName);
        return new DisplayState
        {
            X = current.PositionX,
            Width = current.PelsWidth,
            Height = current.PelsHeight,
            Refresh = current.DisplayFrequency,
            Hdr = hdr.On,
            HdrSupported = hdr.Supported,
            Modes = modes,
        };
    }

    public static List<DisplayModeOption> Modes(string deviceName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<DisplayModeOption>();
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        for (var index = 0; EnumDisplaySettingsEx(deviceName, index, ref mode, 0); index++)
        {
            if (mode.PelsWidth < 1280 || mode.PelsHeight < 720 || mode.DisplayFrequency < 30)
                continue;
            var option = new DisplayModeOption
            {
                Width = mode.PelsWidth,
                Height = mode.PelsHeight,
                Refresh = mode.DisplayFrequency,
            };
            if (seen.Add(option.Label))
                list.Add(option);
        }

        return list
            .OrderByDescending(item => item.Width * item.Height)
            .ThenByDescending(item => item.Refresh)
            .ToList();
    }

    public static bool SetMode(string deviceName, int width, int height, int refresh)
    {
        var current = Read(deviceName);
        if (current.Width == width && current.Height == height && current.Refresh == refresh)
            return true;
        if (!Modes(deviceName).Any(item => item.Width == width && item.Height == height && item.Refresh == refresh))
            return false;
        var adapters = AttachedAdapters();
        if (adapters.Count == 0)
            return ApplyOne(deviceName, width, height, refresh);
        foreach (var adapter in adapters)
        {
            var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
            if (!EnumDisplaySettingsEx(adapter, EnumCurrentSettings, ref mode, 0))
                return false;
            if (adapter.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
            {
                mode.PelsWidth = width;
                mode.PelsHeight = height;
                mode.DisplayFrequency = refresh;
            }

            mode.Fields = DmPosition | DmDisplayOrientation | DmPelsWidth | DmPelsHeight | DmDisplayFrequency;
            if (ChangeDisplaySettingsEx(adapter, ref mode, IntPtr.Zero, CdsUpdateRegistry | CdsNoReset, IntPtr.Zero) != 0)
                return false;
        }

        return ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero) == 0;
    }

    private static bool ApplyOne(string deviceName, int width, int height, int refresh)
    {
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        if (!EnumDisplaySettingsEx(deviceName, EnumCurrentSettings, ref mode, 0))
            return false;
        mode.PelsWidth = width;
        mode.PelsHeight = height;
        mode.DisplayFrequency = refresh;
        mode.Fields = DmPosition | DmDisplayOrientation | DmPelsWidth | DmPelsHeight | DmDisplayFrequency;
        return ChangeDisplaySettingsEx(deviceName, ref mode, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero) == 0;
    }

    private static List<string> AttachedAdapters()
    {
        var names = new List<string>();
        var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        for (uint index = 0; EnumDisplayDevices(null, index, ref device, 0); index++)
        {
            if ((device.StateFlags & DisplayAttachedToDesktop) == 0)
                continue;
            if ((device.StateFlags & DisplayMirroringDriver) != 0)
                continue;
            if (!string.IsNullOrWhiteSpace(device.DeviceName))
                names.Add(device.DeviceName);
            device.Size = Marshal.SizeOf<DisplayDevice>();
        }

        return names;
    }

    public static bool SetDualMode(string deviceName, bool enable)
    {
        var modes = Modes(deviceName);
        var pick = enable
            ? modes.Where(item => item.Width == 1920 && item.Height == 1080).OrderByDescending(item => item.Refresh).FirstOrDefault()
            : modes.Where(item => item.Width == 3840 && item.Height == 2160).OrderByDescending(item => item.Refresh).FirstOrDefault();
        return pick is not null && SetMode(deviceName, pick.Width, pick.Height, pick.Refresh);
    }

    public static bool SetHdr(string deviceName, bool enabled)
    {
        try
        {
        if (!TryPath(deviceName, out var adapter, out var targetId))
        {
            Serilog.Log.Warning("Windows HDR could not find {Device}", deviceName);
            return false;
        }
        var request = new AdvancedColorState
        {
            Header = new DeviceInfoHeader
            {
                Type = SetAdvancedColorState,
                Size = Marshal.SizeOf<AdvancedColorState>(),
                AdapterId = adapter,
                Id = targetId,
            },
            Value = enabled ? 1u : 0u,
        };
        var result = DisplayConfigSetDeviceInfo(ref request);
        if (result != 0)
            Serilog.Log.Warning("Windows HDR {Enabled} on {Device} failed with {Code}", enabled, deviceName, result);
        return result == 0;
        }
        catch
        {
            return false;
        }
    }

    private static (bool Supported, bool On) ReadHdrSafe(string deviceName)
    {
        try { return ReadHdr(deviceName); }
        catch { return (false, false); }
    }

    private static (bool Supported, bool On) ReadHdr(string deviceName)
    {
        if (!TryPath(deviceName, out var adapter, out var targetId))
            return (false, false);
        var info = new AdvancedColorInfo
        {
            Header = new DeviceInfoHeader
            {
                Type = GetAdvancedColorInfo,
                Size = Marshal.SizeOf<AdvancedColorInfo>(),
                AdapterId = adapter,
                Id = targetId,
            },
        };
        if (DisplayConfigGetDeviceInfo(ref info) != 0)
            return (false, false);
        return ((info.Value & 0x1) != 0, (info.Value & 0x2) != 0);
    }

    private static bool TryPath(string deviceName, out Luid adapter, out uint targetId)
    {
        adapter = default;
        targetId = 0;
        var status = GetDisplayConfigBufferSizes(QdcOnlyActive, out var pathCount, out var modeCount);
        if (status != 0)
            return false;
        var paths = new PathInfo[pathCount];
        var modes = new ModeInfo[modeCount];
        if (QueryDisplayConfig(QdcOnlyActive, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            return false;
        foreach (var path in paths)
        {
            var source = new SourceName
            {
                Header = new DeviceInfoHeader
                {
                    Type = 1,
                    Size = Marshal.SizeOf<SourceName>(),
                    AdapterId = path.SourceInfo.AdapterId,
                    Id = path.SourceInfo.Id,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref source) != 0)
                continue;
            if (!string.Equals(source.ViewGdiDeviceName?.Trim(), deviceName, StringComparison.OrdinalIgnoreCase))
                continue;
            adapter = path.TargetInfo.AdapterId;
            targetId = path.TargetInfo.Id;
            return true;
        }

        return false;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string? deviceName, int modeNum, ref DevMode mode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? deviceName, uint deviceNum, ref DisplayDevice displayDevice, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? deviceName, ref DevMode mode, IntPtr hwnd, int flags, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? deviceName, IntPtr mode, IntPtr hwnd, int flags, IntPtr param);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceName request);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo request);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref AdvancedColorState request);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TtOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel;
        public int PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct DeviceInfoHeader
    {
        public int Type;
        public int Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct AdvancedColorInfo
    {
        public DeviceInfoHeader Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct AdvancedColorState
    {
        public DeviceInfoHeader Header;
        public uint Value;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PathInfo
    {
        public PathSource SourceInfo;
        public PathTarget TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PathSource
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PathTarget
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshNumerator;
        public uint RefreshDenominator;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, Size = 64)]
    private struct ModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public uint U0, U1, U2, U3, U4, U5, U6, U7, U8, U9, U10, U11;
    }
}

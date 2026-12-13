using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

// DDC/CI for this module. The elevated code shell loads this type only when the
// ASUS monitor module itself is installed.
public sealed class DdcWorker : ICodeShellWorker
{
    public string Id => "asus.monitor.ddc";

    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);

    public string Handle(string requestJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(requestJson) ? "{}" : requestJson);
        var request = doc.RootElement;
        var device = request.TryGetProperty("device", out var name) ? name.GetString() : null;
        if (string.IsNullOrWhiteSpace(device))
            return JsonSerializer.Serialize(new { ok = false, error = "Display name is missing." });
        var gate = Gates.GetOrAdd(device, _ => new object());
        lock (gate)
        {
            using var opened = PhysicalDisplay.Open(device);
            if (opened is null)
                return JsonSerializer.Serialize(new { ok = false, error = "That display is not attached." });
            return JsonSerializer.Serialize(Dispatch(opened, request));
        }
    }

    private static object Dispatch(PhysicalDisplay opened, JsonElement request)
    {
        if (request.TryGetProperty("toggle", out var toggle))
        {
            var code = (byte)toggle.GetProperty("code").GetInt32();
            var on = (uint)toggle.GetProperty("on").GetInt32();
            var off = (uint)toggle.GetProperty("off").GetInt32();
            if (!opened.TryGet(code, out var before, out _, attempts: 4))
                return new { ok = false, error = "The switch register did not answer." };
            var next = ((uint)before | on) & ~off;
            if (next == (uint)before)
                return new { ok = true, before, after = before };
            var wrote = opened.Set(code, next);
            if (wrote && (on & 0x10) != 0)
                return new { ok = true, before, after = (int)next };
            Thread.Sleep(150);
            var afterOk = opened.TryGet(code, out var after, out _, attempts: 4);
            return new { ok = wrote && afterOk && after == next, before, after };
        }

        if (request.TryGetProperty("set", out var set))
        {
            var code = (byte)set.GetProperty("code").GetInt32();
            var value = (uint)set.GetProperty("value").GetInt32();
            if (code == 0xE8)
            {
                var nudged = opened.Set(code, value);
                return new { ok = nudged, before = 0, after = (int)value };
            }

            var beforeOk = opened.TryGet(code, out var before, out _, attempts: 2);
            if (beforeOk && before == value)
                return new { ok = true, before, after = before };
            var wrote = opened.Set(code, value);
            var settleMs = code is 0xDC or 0xE2 ? 3000 : 150;
            Thread.Sleep(settleMs);
            var afterOk = opened.TryGet(code, out var after, out _, attempts: 3);
            if (code == 0xE2 && value == 0)
            {
                if (!afterOk || after >= 0x100)
                {
                    Thread.Sleep(2000);
                    afterOk = opened.TryGet(code, out after, out _, attempts: 3);
                }

                return new { ok = wrote && afterOk && after < 0x100, before, after };
            }

            if (code == 0xE2)
                return new { ok = wrote, before, after = afterOk && after != before ? after : (int)value };
            if (code == 0xE3)
                return new { ok = wrote, before, after = afterOk && after == value ? after : (int)value };
            if (code == 0x61)
                return new { ok = wrote, before, after = afterOk && after == value ? after : (int)value };
            if (code == 0xDC && wrote && !(afterOk && (after == value || (beforeOk && after != before))))
            {
                Thread.Sleep(400);
                afterOk = opened.TryGet(code, out after, out _, attempts: 3);
            }

            var stuck = afterOk && (after == value || (beforeOk && after != before));
            return new { ok = wrote && stuck, before, after };
        }

        var values = new Dictionary<string, int>();
        var maximums = new Dictionary<string, int>();
        if (request.TryGetProperty("get", out var get) && get.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in get.EnumerateArray())
            {
                var code = (byte)item.GetInt32();
                if (opened.TryGet(code, out var current, out var maximum, attempts: 2))
                {
                    values[code.ToString()] = current;
                    maximums[code.ToString()] = maximum;
                }
            }
        }

        return new { ok = true, values, maximums };
    }

    private sealed class PhysicalDisplay : IDisposable
    {
        private readonly string _device;
        private readonly uint _count;
        private readonly IntPtr _buffer;
        private readonly IntPtr _handle;
        private readonly PhysicalMonitor[]? _managed;
        private static readonly ConcurrentDictionary<string, long> LastCall = new(StringComparer.OrdinalIgnoreCase);
        private const int GapMs = 50;

        private PhysicalDisplay(string device, uint count, IntPtr buffer, IntPtr handle, PhysicalMonitor[]? managed = null)
        {
            _device = device;
            _count = count;
            _buffer = buffer;
            _handle = handle;
            _managed = managed;
        }

        public static PhysicalDisplay? Open(string device)
        {
            PhysicalDisplay? found = null;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
                if (!GetMonitorInfo(monitor, ref info) || !string.Equals(info.Device, device, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out var count) || count == 0)
                    return false;
                var managed = new PhysicalMonitor[count];
                var managedOk = GetPhysicalManaged(monitor, count, managed);
                var managedHandle = managedOk ? managed[0].Handle : IntPtr.Zero;
                var stride = IntPtr.Size + 256;
                var buffer = Marshal.AllocHGlobal(stride * (int)count);
                var rawOk = GetPhysicalMonitorsFromHMONITOR(monitor, count, buffer);
                var rawHandle = rawOk ? Marshal.ReadIntPtr(buffer) : IntPtr.Zero;
                if (managedHandle != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                    found = new PhysicalDisplay(device, count, IntPtr.Zero, managedHandle, managed);
                    return false;
                }

                if (rawHandle == IntPtr.Zero)
                {
                    if (managedOk)
                        DestroyPhysicalManaged(count, managed);
                    if (rawOk)
                        DestroyPhysicalMonitors(count, buffer);
                    Marshal.FreeHGlobal(buffer);
                    return false;
                }

                if (managedOk)
                    DestroyPhysicalManaged(count, managed);
                found = new PhysicalDisplay(device, count, buffer, rawHandle);
                return false;
            }, IntPtr.Zero);
            return found;
        }

        private void Pace()
        {
            var last = LastCall.GetOrAdd(_device, 0);
            var wait = GapMs - (Environment.TickCount64 - last);
            if (wait > 0)
                Thread.Sleep((int)wait);
        }

        public bool TryGet(byte code, out int current, out int maximum, int attempts = 1)
        {
            current = 0;
            maximum = 0;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                Pace();
                var ok = GetVCPFeatureAndVCPFeatureReply(_handle, code, out _, out var value, out var max);
                LastCall[_device] = Environment.TickCount64;
                if (ok)
                {
                    current = (int)value;
                    maximum = (int)max;
                    return true;
                }
            }

            return false;
        }

        public bool Set(byte code, uint value)
        {
            Pace();
            var ok = SetVCPFeature(_handle, code, value);
            LastCall[_device] = Environment.TickCount64;
            return ok;
        }

        public void Dispose()
        {
            if (_managed is not null)
                DestroyPhysicalManaged(_count, _managed);
            if (_buffer != IntPtr.Zero)
            {
                DestroyPhysicalMonitors(_count, _buffer);
                Marshal.FreeHGlobal(_buffer);
            }
        }

        private delegate bool MonitorEnum(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnum callback, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

        [DllImport("dxva2.dll")]
        private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

        [DllImport("dxva2.dll", EntryPoint = "GetPhysicalMonitorsFromHMONITOR")]
        private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, IntPtr buffer);

        [DllImport("dxva2.dll", EntryPoint = "GetPhysicalMonitorsFromHMONITOR")]
        private static extern bool GetPhysicalManaged(IntPtr monitor, uint count, [Out] PhysicalMonitor[] monitors);

        [DllImport("dxva2.dll", EntryPoint = "DestroyPhysicalMonitors")]
        private static extern bool DestroyPhysicalMonitors(uint count, IntPtr buffer);

        [DllImport("dxva2.dll", EntryPoint = "DestroyPhysicalMonitors")]
        private static extern bool DestroyPhysicalManaged(uint count, [In] PhysicalMonitor[] monitors);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PhysicalMonitor
        {
            public IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
        }

        [DllImport("dxva2.dll")]
        private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, out uint type, out uint current, out uint max);

        [DllImport("dxva2.dll")]
        private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfoEx
        {
            public int Size;
            public Rect RcMonitor;
            public Rect RcWork;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string Device;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
        }
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.EvgaClc;

public sealed class UsbXpressSession : IProtocolSession
{
    public const int WritePipe = 0x02;
    public const int ReadPipe = 0x82;
    public const int ReadLength = 32;
    public const byte UsbXpressRequest = 0x02;
    public const ushort FlushBuffers = 0x01;
    public const ushort ClearToSend = 0x02;

    private readonly int _vendorId;
    private readonly int _productId;
    private readonly string _devicePath;
    private readonly object _gate = new();
    private IntPtr _siHandle = IntPtr.Zero;
    private IntPtr _winUsb = IntPtr.Zero;
    private IntPtr _file = FileNative.InvalidHandle;
    private Process? _host;
    private const int MissLimit = 3;
    private int _misses;

    public string HostPath { get; init; } = Path.Combine(AppContext.BaseDirectory, "DeviceHub.UsbXpressHost.exe");

    public UsbXpressSession(int vendorId, int productId, string? devicePath = null)
    {
        _vendorId = vendorId;
        _productId = productId;
        _devicePath = devicePath ?? "";
    }

    private string? UsbPath() =>
        Hub.Services.UsbDevices().FirstOrDefault(item => item.VendorId == _vendorId && item.ProductId == _productId)
            ?.Collections.FirstOrDefault()?.DevicePath;

    public bool IsOpen => _siHandle != IntPtr.Zero || _winUsb != IntPtr.Zero || _host is { HasExited: false };
    public bool Busy { get; private set; }
    public bool HasUnsolicited => false;
    public string? OpenError { get; private set; }
    public Action<byte[]>? OnReport { get; set; }

    public bool TryOpen()
    {
        if (IsOpen)
            return true;
        if (TryOpenSiUsbXp())
            return true;
        if (TryOpenHost())
            return true;
        if (TryOpenWinUsb())
            return true;
        OpenError ??= "No USBXpress or WinUSB path is available for this cooler.";
        Hub.Warning("CLC USB session did not open: {Error}", OpenError);
        return false;
    }

    public IReadOnlyList<byte[]> Drain() => [];

    public (bool Ok, byte[] Response, int Error, string? Message) Transact(ProtocolRequest request)
    {
        lock (_gate)
        {
            if (!IsOpen && !TryOpen())
                return (false, [], 0, OpenError ?? "USB session is closed.");
            var result = Send(request);
            _misses = result.Ok ? 0 : _misses + 1;
            // A cooler that was unplugged or asleep needs a new handle.
            if (_misses >= MissLimit)
            {
                _misses = 0;
                Hub.Trial("Cooler USB session closed after {Count} failed requests: {Error}", MissLimit, result.Message);
                Dispose();
            }

            return result;
        }
    }

    private (bool Ok, byte[] Response, int Error, string? Message) Send(ProtocolRequest request)
    {
        try
        {
            if (request.Kind == ReportKind.UsbControl)
            {
                var value = request.ControlValue == 0 ? FlushBuffers : (ushort)request.ControlValue;
                return Control(value);
            }

            if (_host is { HasExited: false })
                return HostTransact(request);
            Begin();
            if (request.Buffer.Length > 0 && !Write(request.Buffer))
                return (false, [], Marshal.GetLastWin32Error(), "USB bulk write failed.");
            var length = request.ResponseLength > 0 ? request.ResponseLength : ReadLength;
            var read = Read(length);
            return read.Length == 0
                ? (false, [], Marshal.GetLastWin32Error(), "USB bulk read failed.")
                : (true, read, 0, null);
        }
        catch (Exception ex)
        {
            Hub.Warning(ex, "USBXpress {Purpose} failed", request.Purpose);
            return (false, [], 0, ex.Message);
        }
    }

    private static string? ReadHostLine(Process host, int milliseconds)
    {
        var line = host.StandardOutput.ReadLineAsync();
        return line.Wait(milliseconds) ? line.Result : null;
    }

    private void CloseHost(bool kill)
    {
        if (_host is not null)
        {
            try
            {
                if (kill)
                    _host.Kill(true);
                else if (!_host.HasExited)
                {
                    _host.StandardInput.WriteLine("QUIT");
                    _host.StandardInput.Flush();
                    if (!_host.WaitForExit(800))
                        _host.Kill(true);
                }
            }
            catch
            {
                try { _host.Kill(true); } catch { }
            }
            _host.Dispose();
            _host = null;
        }
    }

    public void Dispose()
    {
        CloseHost(kill: false);
        if (_siHandle != IntPtr.Zero)
        {
            SiClose(_siHandle);
            _siHandle = IntPtr.Zero;
        }

        if (_winUsb != IntPtr.Zero)
        {
            WinUsbFree(_winUsb);
            _winUsb = IntPtr.Zero;
        }

        if (_file != IntPtr.Zero && _file != FileNative.InvalidHandle)
        {
            FileNative.CloseHandle(_file);
            _file = FileNative.InvalidHandle;
        }
    }

    private bool TryOpenSiUsbXp()
    {
        if (!SiUsbXp.TryLoad())
            return false;
        if (SiGetNumDevices(out var count) != 0 || count == 0)
            return false;
        for (uint i = 0; i < count; i++)
        {
            if (!MatchesSiDevice(i))
                continue;
            SiSetTimeouts(800, 800);
            if (SiOpen(i, out var handle) != 0 || handle == IntPtr.Zero)
                continue;
            _siHandle = handle;
            SiFlushBuffers(handle, 1, 1);
            OpenError = null;
            Busy = false;
            Hub.Trial("Opened USBXpress {Vendor:X4}:{Product:X4} index {Index}", _vendorId, _productId, i);
            return true;
        }

        return false;
    }

    private bool TryOpenHost()
    {
        var exe = HostPath;
        if (!File.Exists(exe))
        {
            OpenError = "The 32-bit USBXpress host is missing.";
            return false;
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = _vendorId.ToString("X4") + " " + _productId.ToString("X4"),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            var process = Process.Start(start);
            if (process is null)
            {
                OpenError = "The 32-bit USBXpress host did not start.";
                return false;
            }

            process.StandardInput.WriteLine("OPEN " + _vendorId.ToString("X4") + " " + _productId.ToString("X4"));
            process.StandardInput.Flush();
            var reply = ReadHostLine(process, 6000);
            if (reply is null || !reply.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
            {
                OpenError = string.IsNullOrWhiteSpace(reply) ? "The 32-bit USBXpress host did not open the cooler." : reply;
                try { process.Kill(true); } catch { }
                process.Dispose();
                return false;
            }

            _host = process;
            OpenError = null;
            Busy = false;
            Hub.Trial("Opened USBXpress host {Vendor:X4}:{Product:X4}", _vendorId, _productId);
            return true;
        }
        catch (Exception ex)
        {
            OpenError = ex.Message;
            Hub.Warning(ex, "USBXpress host did not start");
            return false;
        }
    }

    private (bool Ok, byte[] Response, int Error, string? Message) HostTransact(ProtocolRequest request)
    {
        if (_host is null || _host.HasExited)
            return (false, [], 0, "USBXpress host is closed.");
        try
        {
            var length = request.ResponseLength > 0 ? request.ResponseLength : ReadLength;
            var hex = Convert.ToHexString(request.Buffer);
            if (request.ExtraBuffers is { Count: > 0 })
                hex += "," + string.Join(",", request.ExtraBuffers.Select(Convert.ToHexString));
            else if (!string.IsNullOrWhiteSpace(request.HostCall) && request.HostCall.Contains(','))
                hex = request.HostCall;
            _host.StandardInput.WriteLine("TX " + hex + " " + length);
            _host.StandardInput.Flush();
            // The host itself waits up to 2 s for the write and twice 2 s for the read.
            var reply = ReadHostLine(_host, Math.Max(request.TimeoutMs, 500) + 4500);
            if (reply is null)
            {
                // A late answer would be taken for the next one, so start over.
                CloseHost(kill: true);
                return (false, [], 0, "USBXpress host did not answer.");
            }
            if (reply.StartsWith("DATA ", StringComparison.OrdinalIgnoreCase))
                return (true, Convert.FromHexString(reply[5..].Trim()), 0, null);
            if (reply.Equals("OK", StringComparison.OrdinalIgnoreCase))
                return (true, [], 0, null);
            return (false, [], 0, reply);
        }
        catch (Exception ex)
        {
            return (false, [], 0, ex.Message);
        }
    }

    private bool MatchesSiDevice(uint index)
    {
        var vid = SiProductString(index, 3);
        var pid = SiProductString(index, 4);
        if (TryParseHex(vid, out var vendor) && TryParseHex(pid, out var product))
            return vendor == _vendorId && product == _productId;
        var text = SiProductString(index, 1) + " " + SiProductString(index, 2);
        return text.Contains(_vendorId.ToString("X4"), StringComparison.OrdinalIgnoreCase)
            && text.Contains(_productId.ToString("X4"), StringComparison.OrdinalIgnoreCase);
    }

    private bool TryOpenWinUsb()
    {
        var path = string.IsNullOrWhiteSpace(_devicePath)
            ? UsbPath()
            : _devicePath;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var handle = FileNative.CreateFile(
            path,
            FileNative.GenericRead | FileNative.GenericWrite,
            FileNative.FileShareRead | FileNative.FileShareWrite,
            IntPtr.Zero,
            FileNative.OpenExisting,
            0,
            IntPtr.Zero);
        if (handle == FileNative.InvalidHandle)
        {
            var error = Marshal.GetLastWin32Error();
            Busy = error is 5 or 32;
            OpenError = Busy
                ? "The cooler USB interface is busy (Win32 " + error + ")."
                : "The cooler USB interface did not open (Win32 " + error + ").";
            return false;
        }

        if (!WinUsbInitialize(handle, out var winusb) || winusb == IntPtr.Zero)
        {
            FileNative.CloseHandle(handle);
            OpenError = "WinUSB is not bound to this cooler.";
            return false;
        }

        _file = handle;
        _winUsb = winusb;
        OpenError = null;
        Busy = false;
        Hub.Trial("Opened WinUSB {Vendor:X4}:{Product:X4}", _vendorId, _productId);
        return true;
    }

    private void Begin()
    {
        if (_siHandle != IntPtr.Zero)
        {
            SiFlushBuffers(_siHandle, 1, 1);
            return;
        }

        Control(FlushBuffers);
    }

    private (bool Ok, byte[] Response, int Error, string? Message) Control(ushort value)
    {
        if (_siHandle != IntPtr.Zero)
        {
            SiFlushBuffers(_siHandle, 1, 1);
            return (true, [], 0, null);
        }

        if (_winUsb == IntPtr.Zero)
            return (false, [], 0, "USB session is closed.");
        var setup = new WinUsbSetup
        {
            RequestType = 0x40,
            Request = UsbXpressRequest,
            Value = value,
            Index = 0,
            Length = 0,
        };
        var ok = WinUsbControlTransfer(_winUsb, setup, IntPtr.Zero, 0, out _, IntPtr.Zero);
        return ok ? (true, [], 0, null) : (false, [], Marshal.GetLastWin32Error(), "USB control transfer failed.");
    }

    private bool Write(byte[] buffer)
    {
        if (_siHandle != IntPtr.Zero)
            return SiWrite(_siHandle, buffer, (uint)buffer.Length, out var written, IntPtr.Zero) == 0 && written == buffer.Length;
        return WinUsbWritePipe(_winUsb, WritePipe, buffer, (uint)buffer.Length, out var sent, IntPtr.Zero) && sent == buffer.Length;
    }

    private byte[] Read(int length)
    {
        var buffer = new byte[length];
        if (_siHandle != IntPtr.Zero)
        {
            if (SiRead(_siHandle, buffer, (uint)buffer.Length, out var read, IntPtr.Zero) != 0 || read == 0)
                return [];
            if (read < buffer.Length)
                Array.Resize(ref buffer, (int)read);
            return buffer;
        }

        if (!WinUsbReadPipe(_winUsb, ReadPipe, buffer, (uint)buffer.Length, out var got, IntPtr.Zero) || got == 0)
            return [];
        if (got < buffer.Length)
            Array.Resize(ref buffer, (int)got);
        return buffer;
    }

    private static string SiProductString(uint index, uint kind)
    {
        var buffer = new byte[256];
        return SiGetProductString(index, buffer, kind) == 0
            ? Encoding.ASCII.GetString(buffer).TrimEnd('\0')
            : "";
    }

    private static bool TryParseHex(string text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];
        return int.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out value)
            || int.TryParse(text, out value);
    }

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_GetNumDevices")]
    private static extern int SiGetNumDevices(out uint count);

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_GetProductString")]
    private static extern int SiGetProductString(uint index, byte[] buffer, uint flags);

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_Open")]
    private static extern int SiOpen(uint index, out IntPtr handle);

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_Close")]
    private static extern int SiClose(IntPtr handle);

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_Read")]
    private static extern int SiRead(IntPtr handle, byte[] buffer, uint length, out uint read, IntPtr overlapped);

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_Write")]
    private static extern int SiWrite(IntPtr handle, byte[] buffer, uint length, out uint written, IntPtr overlapped);

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_FlushBuffers")]
    private static extern int SiFlushBuffers(IntPtr handle, byte flushTransmit, byte flushReceive);

    [DllImport("SiUSBXp.dll", EntryPoint = "SI_SetTimeouts")]
    private static extern int SiSetTimeouts(uint readMs, uint writeMs);

    [DllImport("winusb.dll", EntryPoint = "WinUsb_Initialize", SetLastError = true)]
    private static extern bool WinUsbInitialize(IntPtr handle, out IntPtr interfaceHandle);

    [DllImport("winusb.dll", EntryPoint = "WinUsb_Free")]
    private static extern bool WinUsbFree(IntPtr handle);

    [DllImport("winusb.dll", EntryPoint = "WinUsb_ControlTransfer", SetLastError = true)]
    private static extern bool WinUsbControlTransfer(IntPtr handle, WinUsbSetup setup, IntPtr buffer, uint length, out uint transferred, IntPtr overlapped);

    [DllImport("winusb.dll", EntryPoint = "WinUsb_WritePipe", SetLastError = true)]
    private static extern bool WinUsbWritePipe(IntPtr handle, byte pipe, byte[] buffer, uint length, out uint transferred, IntPtr overlapped);

    [DllImport("winusb.dll", EntryPoint = "WinUsb_ReadPipe", SetLastError = true)]
    private static extern bool WinUsbReadPipe(IntPtr handle, byte pipe, byte[] buffer, uint length, out uint transferred, IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WinUsbSetup
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }
}

internal static class SiUsbXp
{
    public static bool TryLoad()
    {
        foreach (var folder in Folders())
        {
            var path = Path.Combine(folder, "SiUSBXp.dll");
            if (!File.Exists(path))
                continue;
            if (LoadLibrary(path) != IntPtr.Zero)
                return true;
        }

        return GetModuleHandle("SiUSBXp.dll") != IntPtr.Zero || LoadLibrary("SiUSBXp.dll") != IntPtr.Zero;
    }

    private static IEnumerable<string> Folders()
    {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EVGA", "Flow Control");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "EVGA", "Flow Control");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Silicon Laboratories", "USBXpress");
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
}

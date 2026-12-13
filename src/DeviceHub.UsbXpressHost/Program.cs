using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

if (!SiUsbXp.TryLoad())
{
    Console.WriteLine("ERR SiUSBXp.dll was not loaded.");
    return 2;
}

var vendorId = 0;
var productId = 0;
if (args.Length >= 2)
{
    int.TryParse(args[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vendorId);
    int.TryParse(args[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out productId);
}

var handle = IntPtr.Zero;
string? line;
while ((line = Console.ReadLine()) is not null)
{
    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0)
        continue;
    var verb = parts[0].ToUpperInvariant();
    try
    {
        if (verb == "QUIT")
            break;
        if (verb == "OPEN")
        {
            if (parts.Length >= 3)
            {
                int.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vendorId);
                int.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out productId);
            }
            if (handle != IntPtr.Zero)
                SiClose(handle);
            handle = Open(vendorId, productId);
            Console.WriteLine(handle == IntPtr.Zero ? "ERR No USBXpress device matched." : "OK");
            continue;
        }

        if (handle == IntPtr.Zero)
        {
            Console.WriteLine("ERR Not open.");
            continue;
        }

        if (verb == "FLUSH")
        {
            SiFlushBuffers(handle, 1, 1);
            Console.WriteLine("OK");
            continue;
        }

        if (verb == "TX" && parts.Length >= 2)
        {
            var payloads = parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Convert.FromHexString)
                .ToArray();
            var readLength = parts.Length >= 3 && int.TryParse(parts[2], out var count) ? count : 32;
            SiFlushBuffers(handle, 1, 1);
            var wrote = false;
            foreach (var payload in payloads)
            {
                if (payload.Length == 0)
                    continue;
                if (SiWrite(handle, payload, (uint)payload.Length, out var written, IntPtr.Zero) != 0 || written != payload.Length)
                {
                    Console.WriteLine("ERR Write failed.");
                    wrote = false;
                    break;
                }

                wrote = true;
            }

            if (!wrote && payloads.Any(item => item.Length > 0))
                continue;

            var buffer = new byte[Math.Max(1, readLength)];
            if (SiRead(handle, buffer, (uint)buffer.Length, out var read, IntPtr.Zero) != 0 || read == 0)
            {
                if (SiRead(handle, buffer, (uint)buffer.Length, out read, IntPtr.Zero) != 0 || read == 0)
                {
                    if (wrote && payloads[0].Length > 0 && payloads[0][0] != 0x14)
                    {
                        Console.WriteLine("OK");
                        continue;
                    }

                    Console.WriteLine("ERR Read failed.");
                    continue;
                }
            }

            Console.WriteLine("DATA " + Convert.ToHexString(buffer.AsSpan(0, (int)read)));
            continue;
        }

        Console.WriteLine("ERR Unknown command.");
    }
    catch (Exception ex)
    {
        Console.WriteLine("ERR " + ex.Message);
    }
}

if (handle != IntPtr.Zero)
    SiClose(handle);
return 0;

static IntPtr Open(int vendorId, int productId)
{
    if (SiGetNumDevices(out var count) != 0)
        return IntPtr.Zero;
    SiSetTimeouts(2000, 2000);
    for (uint i = 0; i < count; i++)
    {
        if (!Matches(i, vendorId, productId))
            continue;
        if (SiOpen(i, out var handle) == 0 && handle != IntPtr.Zero)
        {
            SiFlushBuffers(handle, 1, 1);
            return handle;
        }
    }

    return IntPtr.Zero;
}

static bool Matches(uint index, int vendorId, int productId)
{
    var vid = ProductString(index, 3);
    var pid = ProductString(index, 4);
    if (TryParseHex(vid, out var vendor) && TryParseHex(pid, out var product))
        return vendor == vendorId && product == productId;
    var text = ProductString(index, 1) + " " + ProductString(index, 2);
    return text.Contains(vendorId.ToString("X4"), StringComparison.OrdinalIgnoreCase)
        && text.Contains(productId.ToString("X4"), StringComparison.OrdinalIgnoreCase);
}

static string ProductString(uint index, uint kind)
{
    var buffer = new byte[256];
    return SiGetProductString(index, buffer, kind) == 0
        ? Encoding.ASCII.GetString(buffer).TrimEnd('\0')
        : "";
}

static bool TryParseHex(string text, out int value)
{
    value = 0;
    if (string.IsNullOrWhiteSpace(text))
        return false;
    text = text.Trim();
    if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        text = text[2..];
    return int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
        || int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}

[DllImport("SiUSBXp.dll", EntryPoint = "SI_GetNumDevices")]
static extern int SiGetNumDevices(out uint count);

[DllImport("SiUSBXp.dll", EntryPoint = "SI_GetProductString")]
static extern int SiGetProductString(uint index, byte[] buffer, uint flags);

[DllImport("SiUSBXp.dll", EntryPoint = "SI_Open")]
static extern int SiOpen(uint index, out IntPtr handle);

[DllImport("SiUSBXp.dll", EntryPoint = "SI_Close")]
static extern int SiClose(IntPtr handle);

[DllImport("SiUSBXp.dll", EntryPoint = "SI_Read")]
static extern int SiRead(IntPtr handle, byte[] buffer, uint length, out uint read, IntPtr overlapped);

[DllImport("SiUSBXp.dll", EntryPoint = "SI_Write")]
static extern int SiWrite(IntPtr handle, byte[] buffer, uint length, out uint written, IntPtr overlapped);

[DllImport("SiUSBXp.dll", EntryPoint = "SI_FlushBuffers")]
static extern int SiFlushBuffers(IntPtr handle, byte flushTransmit, byte flushReceive);

[DllImport("SiUSBXp.dll", EntryPoint = "SI_SetTimeouts")]
static extern int SiSetTimeouts(uint readMs, uint writeMs);

static class SiUsbXp
{
    public static bool TryLoad()
    {
        foreach (var folder in Folders())
        {
            var path = Path.Combine(folder, "SiUSBXp.dll");
            if (File.Exists(path) && LoadLibrary(path) != IntPtr.Zero)
                return true;
        }

        return GetModuleHandle("SiUSBXp.dll") != IntPtr.Zero || LoadLibrary("SiUSBXp.dll") != IntPtr.Zero;
    }

    private static IEnumerable<string> Folders()
    {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "EVGA", "Flow Control");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EVGA", "Flow Control");
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
}

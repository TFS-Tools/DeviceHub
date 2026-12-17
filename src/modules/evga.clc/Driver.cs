using System.Runtime.InteropServices;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.EvgaClc;

public sealed class ClcDriver : ModuleDriver
{
    public override IReadOnlyList<PhysicalHidDevice> Find() =>
        Hub.Services.UsbDevices().Where(item => item.VendorId == ClcFacts.VendorId && item.ProductId == ClcFacts.ProductId).ToList();

    public override IProtocolSession Open(PhysicalHidDevice hardware) =>
        new UsbXpressSession(hardware.VendorId, hardware.ProductId, hardware.Collections.FirstOrDefault()?.DevicePath);

    public override bool Allows(ProtocolRequest request) =>
        request.Kind == ReportKind.UsbBulk
        && Known(request.Buffer)
        && (request.ExtraBuffers ?? []).All(Known);

    // StoreSettings writes into the cooler's own memory and stays out.
    private static bool Known(byte[] packet) =>
        packet.Length > 0 && packet[0] is 0x14 or 0x13 or 0x11 or 0x10 or 0x23;

    public override bool Repair(StoredDevice device)
    {
        var changed = false;
        if (device.PollMilliseconds == 1000)
        {
            device.PollMilliseconds = 250;
            changed = true;
        }

        if (device.Nickname is "EVGA CLC" or "Asetek USB Device" or "690LC")
        {
            device.Nickname = "EVGA CLC 240";
            changed = true;
        }

        if (device.Product is "EVGA CLC" or "Asetek USB Device" or "690LC")
        {
            device.Product = "EVGA CLC 240";
            changed = true;
        }

        return changed;
    }
}

internal static class FileNative
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileShareRead = 0x1;
    public const uint FileShareWrite = 0x2;
    public const uint OpenExisting = 3;
    public static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);
}

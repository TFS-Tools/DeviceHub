namespace DeviceHub.ModuleSdk;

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

    // A device that is not HID, described in the same form.
    public static PhysicalHidDevice Plain(string groupId, int vendorId, int productId, string product, string manufacturer, string? path = null, string? instanceId = null) => new()
    {
        GroupId = groupId,
        VendorId = vendorId,
        ProductId = productId,
        Product = product,
        Manufacturer = manufacturer,
        Serial = instanceId ?? groupId,
        BusReportedName = product,
        Collections =
        [
            new HidCollectionInfo
            {
                DevicePath = path ?? groupId,
                InstanceId = instanceId ?? groupId,
                VendorId = vendorId,
                ProductId = productId,
                Product = product,
                Manufacturer = manufacturer,
                UsagePage = 0xFF00,
                Usage = 1,
            },
        ],
    };

    public static string Slug(string text)
    {
        var chars = text.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').Take(48).ToArray();
        return chars.Length == 0 ? "device" : new string(chars);
    }
}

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

public static class CollectionPolicy
{
    public static bool IsVendorUsage(ushort usagePage, ushort usage)
    {
        if (usagePage is >= 0xFF00 and <= 0xFFFF)
            return true;
        return false;
    }

    public static bool IsProtectedInput(ushort usagePage, ushort usage) =>
        usagePage == 0x0001 && usage is 0x0002 or 0x0006 or 0x0007;

    public static void EnsureVendorOpen(ushort usagePage, ushort usage)
    {
        if (IsProtectedInput(usagePage, usage) || !IsVendorUsage(usagePage, usage))
            throw new InvalidOperationException(
                $"Refusing to open HID collection usage page 0x{usagePage:X4} usage 0x{usage:X4} for read/write.");
    }
}

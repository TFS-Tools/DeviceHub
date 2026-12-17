using DeviceHub.ModuleSdk;
using System.Text.RegularExpressions;

namespace DeviceHub.Modules.AsusTufGpu;

public static class GpuIdentity
{
    public static bool IsNvidiaAudio(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.Contains("Audio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("High Definition", StringComparison.OrdinalIgnoreCase));

    public static bool SameAdapter(PhysicalHidDevice left, PhysicalHidDevice right) =>
        SameAdapter(left.Product, left.ProductId, right.Product, right.ProductId);

    public static bool SameAdapter(string? leftName, int leftProductId, string? rightName, int rightProductId)
    {
        if (IsNvidiaAudio(leftName) || IsNvidiaAudio(rightName))
            return false;
        if (leftProductId != 0 && rightProductId != 0)
            return leftProductId == rightProductId;
        var leftModel = ModelKey(leftName);
        var rightModel = ModelKey(rightName);
        if (leftModel is not null && rightModel is not null)
            return leftModel == rightModel;
        return leftProductId == 0 || rightProductId == 0;
    }

    public static bool AlreadyListed(IReadOnlyList<PhysicalHidDevice> devices, PhysicalHidDevice gpu)
    {
        if (gpu.VendorId != 0x10DE || IsNvidiaAudio(gpu.Product))
            return true;
        return devices.Any(item => item.VendorId == gpu.VendorId && SameAdapter(item, gpu));
    }

    public static string? ModelKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var match = Regex.Match(name, @"RTX\s*(\d{4})", RegexOptions.IgnoreCase);
        return match.Success ? "rtx-" + match.Groups[1].Value : null;
    }
}

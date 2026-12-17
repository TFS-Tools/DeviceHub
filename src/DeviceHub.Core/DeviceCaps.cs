using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

public static class DeviceCaps
{
    public static ModuleCapabilities Caps(this LoadedModule module) => module.Capabilities ?? new();

    public static bool RoleIs(this LoadedModule module, string role) =>
        module.Caps().Role.Equals(role, StringComparison.OrdinalIgnoreCase);

    public static bool IsHeadset(this LoadedModule module) => module.RoleIs("headset");
    public static bool IsMouse(this LoadedModule module) => module.RoleIs("mouse");
    public static bool IsKeyboard(this LoadedModule module) => module.RoleIs("keyboard");
    public static bool IsCooler(this LoadedModule module) => module.RoleIs("cooler");
    public static bool IsGpu(this LoadedModule module) => module.RoleIs("gpu");
    public static bool IsSystem(this LoadedModule module) => module.RoleIs("system");
    public static bool IsMonitor(this LoadedModule module) => module.RoleIs("monitor");

    public static bool UsesHid(this LoadedModule module) =>
        string.IsNullOrWhiteSpace(module.Caps().Transport)
        || module.Caps().Transport.Equals("hid", StringComparison.OrdinalIgnoreCase);

    public static bool IsCable(this LoadedModule module, int productId) =>
        module.Caps().CableProductIds.Contains(productId);

    public static bool IsReceiver(this LoadedModule module, int productId) =>
        module.Caps().ReceiverProductIds.Contains(productId);

    public static bool AnimatedLight(this LoadedModule module, string? preset) =>
        !string.IsNullOrWhiteSpace(preset)
        && module.Caps().AnimatedLightPresets.Contains(preset, StringComparer.OrdinalIgnoreCase);

    public static string? Family(this LoadedModule module, int vendorId, int productId, params string?[] names)
    {
        var text = string.Join(" ", names.Where(name => !string.IsNullOrWhiteSpace(name)));
        foreach (var family in module.Caps().Families)
        {
            if (family.ProductIds.Contains(productId))
                return family.Key;
            if (family.NameContains.Any(token => text.Contains(token, StringComparison.OrdinalIgnoreCase)))
                return family.Key;
        }

        return null;
    }

    public static bool SameFamily(this LoadedModule module, DeviceRecord left, DeviceRecord right) =>
        module.Family(left.VendorId, left.ProductId, left.Product, left.Nickname) is { } family
        && family == module.Family(right.VendorId, right.ProductId, right.Product, right.Nickname);

    public static bool SameFamily(this LoadedModule module, DeviceRecord record, PhysicalHidDevice hardware) =>
        module.Family(record.VendorId, record.ProductId, record.Product, record.Nickname) is { } family
        && family == module.Family(hardware.VendorId, hardware.ProductId, hardware.Product, hardware.BusReportedName);

    public static bool IsHiddenCableRecord(this LoadedModule module, DeviceRecord record, IEnumerable<DeviceRecord> all) =>
        module.IsHeadset()
        && module.IsCable(record.ProductId)
        && all.Any(other =>
            !string.Equals(other.InstanceId, record.InstanceId, StringComparison.OrdinalIgnoreCase)
            && other.ModuleId.Equals(record.ModuleId, StringComparison.OrdinalIgnoreCase)
            && module.SameFamily(record, other)
            && !module.IsCable(other.ProductId));

    public static KnownProductHint? KnownProduct(this LoadedModule module, int vendorId, int productId) =>
        module.Caps().KnownProducts.FirstOrDefault(item =>
            item.ProductId == productId && (item.VendorId == 0 || item.VendorId == vendorId));

    public static string? OfficialName(this LoadedModule module, int vendorId, int productId) =>
        module.KnownProduct(vendorId, productId)?.Name;

    public static string? NamedModel(this LoadedModule module, string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return null;
        foreach (var product in module.Caps().KnownProducts)
        {
            if (!string.IsNullOrWhiteSpace(product.ModelToken)
                && model.Contains(product.ModelToken, StringComparison.OrdinalIgnoreCase))
                return product.Name;
        }

        return null;
    }

    // A name that says nothing about the model.
    public static bool IsStandIn(this LoadedModule module, string? name) =>
        DeviceNaming.IsGeneric(name) || module.Caps().OldNames.Contains(name!.Trim(), StringComparer.OrdinalIgnoreCase);

    public static bool IsVirtual(this LoadedModule module, int vendorId, int productId, params string?[] names)
    {
        var known = module.Caps().VirtualDevices;
        return module.Caps().KnownProducts.Any(item => item.VendorId == vendorId) && known.ProductIds.Contains(productId)
            || names.Any(name => !string.IsNullOrWhiteSpace(name) && known.NameContains.Any(token => name.Contains(token, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool IsVirtual(this LoadedModule module, DeviceRecord record) =>
        module.IsVirtual(record.VendorId, record.ProductId, record.Product, record.Nickname, record.InstanceId);

    public static bool IsVirtual(this LoadedModule module, PhysicalHidDevice hardware) =>
        module.IsVirtual(hardware.VendorId, hardware.ProductId, hardware.Product, hardware.BusReportedName, hardware.Collections.FirstOrDefault()?.InstanceId);

    public static string? HostAction(this LoadedModule module, string controlId) =>
        module.Caps().HostActions.TryGetValue(controlId, out var action) ? action : null;

    public static bool TryReadBoom(this ModuleCapabilities caps, byte[] report, out bool boomUp)
    {
        boomUp = false;
        if (caps.StatusReportId == 0 || report.Length < 5 || report[0] != caps.StatusReportId)
            return false;
        boomUp = (report[caps.BoomByteIndex] & caps.BoomMicUpMask) != 0;
        return caps.BoomMicUpMask != 0;
    }

    public static string? ReadLink(this ModuleCapabilities caps, byte[] report)
    {
        if (caps.StatusReportId == 0 || report.Length <= caps.LinkByteIndex || report[0] != caps.StatusReportId)
            return null;
        var key = report[caps.LinkByteIndex].ToString();
        return caps.LinkCodes.TryGetValue(key, out var name) ? name : "code " + key;
    }
}

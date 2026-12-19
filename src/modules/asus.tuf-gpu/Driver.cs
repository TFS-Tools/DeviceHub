using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public sealed class GpuDriver : ModuleDriver
{
    private const int Nvidia = 0x10DE;

    public override IReadOnlyList<PhysicalHidDevice> Find()
    {
        var devices = Nvapi.ListGpus()
            .Select(gpu =>
            {
                var id = "nvapi-" + gpu.Index + "-" + PhysicalHidDevice.Slug(gpu.Name);
                // The name is the stored identity of the card. Another value here would list it as a new device.
                return PhysicalHidDevice.Plain(id, Nvidia, 0, gpu.Name, "NVIDIA", id, gpu.Name);
            })
            .ToList();
        // The driver may not be ready yet. Windows lists the card either way.
        devices.AddRange(Hub.Services.PciDevices("nvapi")
            .Where(item => item.VendorId == Nvidia && !GpuIdentity.IsNvidiaAudio(item.Product))
            .Where(item => !GpuIdentity.AlreadyListed(devices, item))
            .ToList());
        return devices;
    }

    public override IProtocolSession Open(PhysicalHidDevice hardware) =>
        new NvapiSession(hardware.Product, Index(hardware.GroupId));

    public override bool Allows(ProtocolRequest request) =>
        request.Kind == ReportKind.Nvapi
        && NvapiSession.IsAllowed(request.HostCall)
        && (request.HostCall.EndsWith(".get", StringComparison.OrdinalIgnoreCase)
            || request.HostCall.Equals("cooler.set", StringComparison.OrdinalIgnoreCase)
            || request.HostCall.Equals("light.set", StringComparison.OrdinalIgnoreCase));

    public override bool SameDevice(string? leftName, int leftProductId, string? rightName, int rightProductId) =>
        GpuIdentity.SameAdapter(leftName, leftProductId, rightName, rightProductId);

    private static int Index(string id)
    {
        if (!id.StartsWith("nvapi-", StringComparison.OrdinalIgnoreCase))
            return 0;
        var rest = id["nvapi-".Length..];
        var dash = rest.IndexOf('-');
        return dash > 0 && int.TryParse(rest[..dash], out var index) ? index : 0;
    }
}

// The elevated helper sets the fans when NVIDIA refuses, and watches DeviceHub: if it is
// killed, the helper gives the fans back to the graphics card.
public static class FanHelper
{
    public static bool TryApply(bool auto, int duty, int index, string? name, out string error)
    {
        (var ok, _, error) = Hub.Services.Elevated("gpu.fan.set", new { auto, duty, index, name });
        return ok;
    }

    // A fixed speed stays when DeviceHub is killed. So it is set only while the DeviceHub
    // Service watches DeviceHub and can give the fans back to the card.
    public static T Guarded<T>(bool auto, int index, string? name, Func<T> write)
    {
        if (!auto && !Guard())
            throw new InvalidOperationException("The DeviceHub Service does not watch the GPU fans, so DeviceHub does not set them.");
        var result = write();
        if (auto)
            Guard();
        return result;

        bool Guard() => Hub.Services.TryElevated("gpu.fan.guard", new { auto, index, name });
    }
}

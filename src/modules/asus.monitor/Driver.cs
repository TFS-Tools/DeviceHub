using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

public sealed class MonitorDriver : ModuleDriver
{
    public override IReadOnlyList<PhysicalHidDevice> Find() => MonitorInventory.Enumerate();

    public override IProtocolSession Open(PhysicalHidDevice hardware)
    {
        var path = Path(hardware);
        return new MonitorSession(hardware.Serial, string.IsNullOrWhiteSpace(path) ? hardware.GroupId : path);
    }

    public override bool Allows(ProtocolRequest request) =>
        request.Kind == ReportKind.Monitor && MonitorSession.IsAllowed(request.HostCall);

    public override bool LineTaken() => MonitorInventory.WidgetCenterOwnsBus();

    public override void WriteWaiting(PhysicalHidDevice hardware, int change) =>
        MonitorInventory.NoteWriteWaiting(Path(hardware), change);

    public override bool Keeps(StoredDevice device) =>
        device.Nickname.Contains("XG32", StringComparison.OrdinalIgnoreCase)
        || device.Product.Contains("XG32", StringComparison.OrdinalIgnoreCase);

    private static string Path(PhysicalHidDevice hardware) => hardware.Collections.FirstOrDefault()?.DevicePath ?? "";
}

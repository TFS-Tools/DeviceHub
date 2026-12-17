using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.VoidPro;

// A read-only greeting of the headset for the hardware report.
internal static class Handshake
{
    public static IEnumerable<string> Headset(PhysicalHidDevice device, Func<HidCollectionInfo, IProtocolSession> open)
    {
        var vendors = device.Collections.Where(item => item.Vendor).ToList();
        if (vendors.Count == 0)
            return ["- 0A51 has no vendor collection."];
        var lines = new List<string>();
        foreach (var vendor in vendors)
        {
            using var session = open(vendor);
            if (!session.TryOpen())
            {
                lines.Add($"- 0A51 {vendor.UsagePage:X4}:{vendor.Usage:X4}: {session.OpenError}");
                continue;
            }

            var output = new byte[Math.Max(vendor.OutputLength, 2)];
            output[0] = 0xC9;
            output[1] = 0x64;
            var result = session.Transact(new ProtocolRequest
            {
                Id = "probe-status",
                Kind = ReportKind.Output,
                Buffer = output,
                ResponseLength = 5,
                Purpose = "probe status",
                TimeoutMs = 700,
            });
            var report = result.Response;
            if (report.Length < 5 || report[0] != 0x64)
                report = session.Drain().FirstOrDefault(item => item.Length >= 5 && item[0] == 0x64) ?? report;
            if (report.Length < 5 || report[0] != 0x64)
            {
                lines.Add($"- 0A51 {vendor.UsagePage:X4}:{vendor.Usage:X4} status: {result.Message ?? "no 0x64 report"}");
                continue;
            }

            var capacity = report[2] & 0x7F;
            var mic = (report[2] & 0x80) != 0;
            var link = VoidReports.LinkName(report[3]);
            lines.Add($"- Void status on {vendor.UsagePage:X4}:{vendor.Usage:X4}: battery {capacity}%, link {link}, micUp {mic}.");
            break;
        }

        return lines;
    }
}

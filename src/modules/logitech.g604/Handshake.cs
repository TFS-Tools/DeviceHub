using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

// A read-only greeting of the mouse receiver for the hardware report.
internal static class Handshake
{
    public static IEnumerable<string> Receiver(PhysicalHidDevice device, Func<HidCollectionInfo, IProtocolSession> open)
    {
        var vendors = device.Collections.Where(item => item.Vendor && item.OutputLength >= 20).ToList();
        if (vendors.Count == 0)
            vendors = device.Collections.Where(item => item.Vendor && item.OutputLength >= 7).ToList();
        if (vendors.Count == 0)
            return ["- C539 has no vendor output collection."];
        var lines = new List<string>();
        foreach (var vendor in vendors)
        {
            using var session = open(vendor);
            if (!session.TryOpen())
            {
                lines.Add($"- C539 {vendor.UsagePage:X4}:{vendor.Usage:X4}: {session.OpenError}");
                continue;
            }

            var answered = false;
            foreach (var index in new byte[] { 0xFF, 0x01 })
            {
                foreach (var reportId in new byte[] { 0x10, 0x11 })
                {
                if ((reportId == 0x10 && vendor.OutputLength < 7) || (reportId == 0x11 && vendor.OutputLength < 20))
                    continue;
                var buffer = new byte[reportId == 0x10 ? 7 : 20];
                buffer[0] = reportId;
                    buffer[1] = index;
                    buffer[2] = 0x00;
                    buffer[3] = 0x18;
                    var result = session.Transact(new ProtocolRequest
                    {
                        Id = "probe-ping",
                        Kind = ReportKind.Output,
                        Buffer = buffer,
                        ResponseLength = buffer.Length,
                        Purpose = "probe ping",
                        TimeoutMs = 400,
                    });
                    var errorPacket = result.Ok && result.Response.Length > 2 && result.Response[2] == 0x8F;
                    lines.Add(result.Ok
                        ? $"- HID++ ping {vendor.UsagePage:X4}:{vendor.Usage:X4} report {reportId:X2} index {index:X2} {(errorPacket ? "error" : "answered")} {Convert.ToHexString(result.Response.Take(Math.Min(8, result.Response.Length)).ToArray())}"
                        : $"- HID++ ping {vendor.UsagePage:X4}:{vendor.Usage:X4} report {reportId:X2} index {index:X2}: {result.Message}");
                    answered |= result.Ok && !errorPacket;
                    if (result.Ok && !errorPacket && reportId == 0x11 && index == 0x01)
                        lines.Add(ReadReceiverName(session, index));
                }
            }

            if (answered)
                break;
        }

        return lines;
    }

    private static string ReadReceiverName(IProtocolSession session, byte index)
    {
        var lookup = new byte[20];
        lookup[0] = 0x11;
        lookup[1] = index;
        lookup[3] = 0x08;
        lookup[4] = 0x00;
        lookup[5] = 0x05;
        var feature = session.Transact(new ProtocolRequest
        {
            Id = "probe-name-index",
            Kind = ReportKind.Output,
            Buffer = lookup,
            ResponseLength = 20,
            Purpose = "probe name index",
            TimeoutMs = 500,
        });
        if (!feature.Ok || feature.Response.Length < 5 || feature.Response[2] == 0x8F)
            return "- Device name was not read.";
        var nameIndex = feature.Response[4];
        var query = new byte[20];
        query[0] = 0x11;
        query[1] = index;
        query[2] = nameIndex;
        query[3] = 0x18;
        var name = session.Transact(new ProtocolRequest
        {
            Id = "probe-name",
            Kind = ReportKind.Output,
            Buffer = query,
            ResponseLength = 20,
            Purpose = "probe name",
            TimeoutMs = 500,
        });
        if (!name.Ok || name.Response.Length < 6 || name.Response[2] == 0x8F)
            return "- Device name was not read.";
        var text = System.Text.Encoding.ASCII.GetString(name.Response, 4, name.Response.Length - 4).TrimEnd('\0', ' ');
        return "- Paired device name: " + text;
    }
}

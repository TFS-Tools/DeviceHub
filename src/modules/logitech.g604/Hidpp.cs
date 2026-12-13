using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

public static class Hidpp
{
    public static ProtocolRequest Request(string id, byte deviceIndex, byte featureIndex, byte function, byte[] args, string purpose, int timeoutMs = 1500)
    {
        var buffer = new byte[20];
        buffer[0] = 0x11;
        buffer[1] = deviceIndex;
        buffer[2] = featureIndex;
        buffer[3] = (byte)((function << 4) | 0x08);
        args.CopyTo(buffer.AsSpan(4));
        return new ProtocolRequest
        {
            Id = id,
            Kind = ReportKind.Output,
            Buffer = buffer,
            ResponseLength = 20,
            Purpose = purpose,
            TimeoutMs = timeoutMs,
        };
    }
}

public static class Crc16
{
    public static ushort CcittFalse(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var value in data)
        {
            crc ^= (ushort)(value << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
        }

        return crc;
    }
}

public static class OnboardCrc
{
    public static bool Matches(ReadOnlySpan<byte> sector)
    {
        if (sector.Length < 4)
            return false;
        var expected = Crc16.CcittFalse(sector[..^2]);
        var stored = (ushort)((sector[^2] << 8) | sector[^1]);
        return expected == stored;
    }
}

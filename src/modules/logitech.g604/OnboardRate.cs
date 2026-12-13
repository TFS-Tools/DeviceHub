using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

public static class OnboardRate
{
    public static bool TryActiveProfile(IReadOnlyList<string> sectors, out int sectorIndex, out byte[] profile)
    {
        sectorIndex = 0;
        profile = [];
        if (sectors.Count < 2 || !TryBytes(sectors[0], out var directory) || directory.Length < 4)
            return false;
        for (var at = 0; at + 4 <= directory.Length - 2; at += 4)
        {
            if (directory[at] == 0xFF && directory[at + 1] == 0xFF)
                break;
            var sector = (directory[at] << 8) | directory[at + 1];
            if (directory[at + 2] == 0 || sector <= 0 || sector >= sectors.Count)
                continue;
            if (!TryBytes(sectors[sector], out var bytes) || bytes.Length < 4 || bytes[0] is < 1 or > 8)
                continue;
            sectorIndex = sector;
            profile = bytes;
            return true;
        }

        return false;
    }

    public static byte[] WithRate(byte[] source, int rateMs, int sectorSize)
    {
        var size = source.Length;
        if (sectorSize > 2)
            size = sectorSize;
        var sector = new byte[size];
        Array.Fill(sector, (byte)0xFF);
        source.AsSpan(0, Math.Min(source.Length, size)).CopyTo(sector);
        sector[0] = (byte)rateMs;
        var crc = Crc16.CcittFalse(sector.AsSpan(0, sector.Length - 2));
        sector[^2] = (byte)(crc >> 8);
        sector[^1] = (byte)crc;
        return sector;
    }

    public static IReadOnlyList<ProtocolRequest> WriteRequests(byte deviceIndex, byte feature, int sectorIndex, byte[] sector)
    {
        var requests = new List<ProtocolRequest>
        {
            Hidpp.Request(
                "sector-begin",
                deviceIndex,
                feature,
                6,
                [(byte)(sectorIndex >> 8), (byte)sectorIndex, 0, 0, (byte)(sector.Length >> 8), (byte)sector.Length],
                "begin onboard sector write"),
        };
        for (var offset = 0; offset < sector.Length; offset += 16)
        {
            var chunk = new byte[16];
            var take = Math.Min(16, sector.Length - offset);
            sector.AsSpan(offset, take).CopyTo(chunk);
            if (take < 16)
                chunk.AsSpan(take).Fill(0xFF);
            requests.Add(Hidpp.Request("sector-write", deviceIndex, feature, 7, chunk, "write onboard sector"));
        }

        requests.Add(Hidpp.Request("sector-end", deviceIndex, feature, 8, [], "end onboard sector write"));
        return requests;
    }

    private static bool TryBytes(string hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex) || hex.Length % 2 != 0)
            return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

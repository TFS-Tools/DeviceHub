namespace DeviceHub.Modules.EvgaClc;

public sealed record AsetekStatus(double LiquidC, double? CpuC, int FanRpm, int PumpRpm, string Firmware);

public static class AsetekProtocol
{
    public const byte Status = 0x14;
    public const byte FanProfile = 0x11;
    public const byte PumpPwm = 0x13;
    public const byte Runtime = 0x10;
    public const byte Effect = 0x23;
    public const byte StoreSettings = ClcFacts.StoreSettings;
    public const byte MinPumpCode = 0x32;
    public const byte MaxPumpCode = 0x42;
    public const int PumpLevels = MaxPumpCode - MinPumpCode + 1;
    public const int ProfilePoints = 6;
    public const int CriticalTemp = 60;
    public const int AlertTemp = 45;

    public static byte[] StatusQuery() => [Status, 0, 0, 0];

    public static byte[] PumpCommand(int percent)
    {
        var duty = Math.Clamp(percent, ClcFacts.PumpMin, ClcFacts.PumpMax);
        var level = (int)Math.Round((duty - ClcFacts.PumpMin) / (double)(ClcFacts.PumpMax - ClcFacts.PumpMin) * PumpLevels);
        level = Math.Clamp(level, 0, PumpLevels);
        return [PumpPwm, (byte)(MinPumpCode + level)];
    }

    public static int EffectivePumpDuty(int percent)
    {
        var packet = PumpCommand(percent);
        var level = packet[1] - MinPumpCode;
        return ClcFacts.PumpMin + (int)Math.Round(level * (ClcFacts.PumpMax - ClcFacts.PumpMin) / (double)PumpLevels);
    }

    public static byte[] FanProfileCommand(IReadOnlyList<(int Temp, int Duty)> points)
    {
        var adjusted = WithCritical(PrepareProfile(points));
        var packet = new byte[2 + ProfilePoints * 2];
        packet[0] = FanProfile;
        packet[1] = 0;
        for (var i = 0; i < ProfilePoints; i++)
        {
            packet[2 + i] = (byte)Math.Clamp(adjusted[i].Temp, 0, 100);
            packet[2 + ProfilePoints + i] = (byte)Math.Clamp(adjusted[i].Duty, ClcFacts.FanMin, ClcFacts.FanMax);
        }

        return packet;
    }

    public static byte[] FlatFanCommand(int percent)
    {
        var duty = Math.Clamp(percent, ClcFacts.FanMin, ClcFacts.FanMax);
        return FanProfileCommand([(20, duty), (30, duty), (40, duty), (50, duty), (CriticalTemp - 1, duty)]);
    }

    // The cooler follows this curve on its own, also without DeviceHub. Whatever the
    // user drew, the fans run at full speed once the liquid is critical.
    private static List<(int Temp, int Duty)> WithCritical(List<(int Temp, int Duty)> points)
    {
        var list = points.Where(point => point.Temp < CriticalTemp).ToList();
        if (list.Count == 0)
            list.Add((CriticalTemp - 1, points[0].Duty));
        if (list.Count == ProfilePoints)
            list.RemoveAt(Enumerable.Range(1, ProfilePoints - 2).MinBy(i => OffLine(list[i - 1], list[i], list[i + 1])));
        for (var temp = CriticalTemp; list.Count < ProfilePoints; temp += 5)
            list.Add((temp, ClcFacts.FanMax));
        return list;
    }

    // How far a point is from the straight line between its neighbours.
    private static double OffLine((int Temp, int Duty) left, (int Temp, int Duty) point, (int Temp, int Duty) right) =>
        Math.Abs(left.Duty + (right.Duty - left.Duty) * (point.Temp - left.Temp) / (double)(right.Temp - left.Temp) - point.Duty);

    public static List<(int Temp, int Duty)> PrepareProfile(IReadOnlyList<(int Temp, int Duty)> points)
    {
        var list = (points ?? []).Select(point => (
            Temp: Math.Clamp(point.Temp, 0, 100),
            Duty: Math.Clamp(point.Duty, ClcFacts.FanMin, ClcFacts.FanMax))).ToList();
        if (list.Count == 0)
            return
            [
                (30, ClcFacts.FanMin),
                (40, 25),
                (50, 40),
                (55, 55),
                (60, 75),
                (70, ClcFacts.FanMax),
            ];

        var normalized = new List<(int Temp, int Duty)>();
        foreach (var point in list.OrderBy(item => item.Temp))
        {
            var temp = point.Temp;
            if (normalized.Count > 0 && temp <= normalized[^1].Temp)
                temp = Math.Min(100, normalized[^1].Temp + 1);
            if (normalized.Count > 0 && temp <= normalized[^1].Temp)
                continue;
            normalized.Add((temp, point.Duty));
            if (normalized.Count == ProfilePoints)
                break;
        }

        if (normalized.Count == 0)
            return PrepareProfile([]);

        while (normalized.Count < ProfilePoints)
        {
            var last = normalized[^1];
            var temp = Math.Min(100, last.Temp + 5);
            if (temp <= last.Temp)
                break;
            normalized.Add((temp, last.Duty));
        }

        while (normalized.Count < ProfilePoints)
            normalized.Add((100, normalized[^1].Duty));
        return normalized.Take(ProfilePoints).ToList();
    }

    public static byte[] ConfigureLeds(byte red, byte green, byte blue, bool blackout = false) =>
    [
        Runtime,
        red, green, blue,
        0, 0, 0,
        255, 0, 0,
        AlertTemp, 0, 0,
        (byte)(blackout ? 0 : 1),
        0, 0, 1, 0, 1,
    ];

    public static byte[] EffectCommand(byte speed) => [Effect, speed];

    public static List<byte[]> Lighting(string mode, byte red, byte green, byte blue)
    {
        mode = (mode ?? "fixed").Trim().ToLowerInvariant();
        if (mode is "off" or "blackout")
            return [EffectCommand(0), ConfigureLeds(0, 0, 0, blackout: true)];
        if (mode is "rainbow" or "cycle")
            return [ConfigureLeds(red, green, blue), EffectCommand(3)];
        return [EffectCommand(0), ConfigureLeds(red, green, blue), EffectCommand(0)];
    }

    public static byte[] FixedColor(byte red, byte green, byte blue) => ConfigureLeds(red, green, blue);

    public static bool ContainsStore(IEnumerable<byte[]> packets) =>
        packets.Any(ContainsStore);

    public static bool ContainsStore(byte[] packet) =>
        packet.Length > 0 && packet[0] == StoreSettings;

    public static AsetekStatus? Parse(byte[] message)
    {
        if (message.Length < 0x1B)
            return null;
        var liquid = message[10] + message[14] / 10.0;
        var fan = message[0] << 8 | message[1];
        var pump = message[8] << 8 | message[9];
        var firmware = $"{message[0x17]}.{message[0x18]}.{message[0x19]}.{message[0x1A]}";
        return new AsetekStatus(liquid, null, fan, pump, firmware);
    }
}

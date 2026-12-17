using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public static class GpuProtocol
{
    public static int ClampFan(int percent) => ClampDuty(percent, allowOff: false);

    public static int ClampDuty(int percent, bool allowOff)
    {
        if (percent <= 0)
            return allowOff ? TufGpuFacts.FanOff : TufGpuFacts.FanMin;
        if (percent < TufGpuFacts.FanMin)
            return TufGpuFacts.FanMin;
        return Math.Clamp(percent, TufGpuFacts.FanMin, TufGpuFacts.FanMax);
    }

    public static int SnapUiDuty(int percent)
    {
        if (percent <= 0)
            return TufGpuFacts.FanOff;
        if (percent < TufGpuFacts.FanMin)
            return percent < 15 ? TufGpuFacts.FanOff : TufGpuFacts.FanMin;
        return Math.Clamp(percent, TufGpuFacts.FanMin, TufGpuFacts.FanMax);
    }

    public static int[] SharedFans(int duty) => [duty, duty];

    public static int ResolveDuty(JsonElement settings, int tempC)
    {
        if (ReadBool(settings, "gpuZeroDb"))
            return tempC >= TufGpuFacts.ZeroDbLimitC ? TufGpuFacts.FanMin : TufGpuFacts.FanOff;
        var mode = ReadString(settings, "gpuFanMode", HasCurve(settings) ? "curve" : "static");
        if (mode is "static" or "flat")
            return ClampDuty(ReadInt(settings, "gpuFanDuty", ReadInt(settings, "fanDuty", 40)), tempC < TufGpuFacts.ZeroDbLimitC);
        return CurveDuty(ReadCurve(settings), tempC);
    }

    public static int CurveDuty(IReadOnlyList<(int Temp, int Duty)> points, int tempC)
    {
        var prepared = PrepareCurve(points);
        if (prepared.Count == 0)
            return TufGpuFacts.FanMin;
        if (tempC <= prepared[0].Temp)
            return ClampDuty(prepared[0].Duty, tempC < TufGpuFacts.ZeroDbLimitC);
        if (tempC >= prepared[^1].Temp)
            return ClampDuty(prepared[^1].Duty, tempC < TufGpuFacts.ZeroDbLimitC);
        for (var i = 1; i < prepared.Count; i++)
        {
            if (tempC > prepared[i].Temp)
                continue;
            var from = prepared[i - 1];
            var to = prepared[i];
            var span = Math.Max(1, to.Temp - from.Temp);
            var mix = (tempC - from.Temp) / (double)span;
            return ClampDuty((int)Math.Round(from.Duty + (to.Duty - from.Duty) * mix), tempC < TufGpuFacts.ZeroDbLimitC);
        }

        return TufGpuFacts.FanMin;
    }

    public static List<(int Temp, int Duty)> PrepareCurve(IEnumerable<(int Temp, int Duty)> points)
    {
        var list = points
            .Select(point => (
                Temp: Math.Clamp(point.Temp, 0, 100),
                Duty: ClampDuty(point.Duty, point.Temp < TufGpuFacts.ZeroDbLimitC)))
            .ToList();
        if (list.Count == 0)
            return [(40, TufGpuFacts.FanOff), (70, TufGpuFacts.FanMin), (90, 80)];
        list.Sort((left, right) => left.Temp.CompareTo(right.Temp));
        for (var i = 1; i < list.Count; i++)
        {
            if (list[i].Temp <= list[i - 1].Temp)
                list[i] = (Math.Min(100, list[i - 1].Temp + 1), list[i].Duty);
        }

        return list;
    }

    public static List<(int Temp, int Duty)> ReadCurve(JsonElement settings)
    {
        if (!TryReadCurve(settings, out var points))
            return PrepareCurve([]);
        return PrepareCurve(points);
    }

    public static ProtocolRequest Call(string hostCall, object? args = null, string? purpose = null) =>
        new()
        {
            Id = hostCall,
            Kind = ReportKind.Nvapi,
            HostCall = hostCall,
            Purpose = purpose ?? hostCall,
            Buffer = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(args ?? new { })),
            TimeoutMs = 1200,
        };

    public static ProtocolRequest SetCoolers(IReadOnlyList<int> duties, string purpose = "set GPU fan duty") =>
        Call("cooler.set", new
        {
            auto = false,
            levels = duties.Select(duty => ClampDuty(duty, allowOff: duty <= 0)).ToArray(),
        }, purpose);

    // The graphics card runs its fans itself again.
    public static ProtocolRequest SetAutomatic() =>
        Call("cooler.set", new { auto = true, levels = Array.Empty<int>() }, "set GPU fans to automatic");

    public static bool IsDenied(string hostCall) =>
        hostCall.Contains("voltage", StringComparison.OrdinalIgnoreCase)
        || hostCall.Contains("pstate", StringComparison.OrdinalIgnoreCase)
        || hostCall.Contains("clock.set", StringComparison.OrdinalIgnoreCase)
        || hostCall.Contains("i2c.write", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadCurve(JsonElement settings, out List<(int Temp, int Duty)> points)
    {
        points = [];
        if (!settings.TryGetProperty("gpuFanCurve", out var element) && !settings.TryGetProperty("fanCurve", out element))
            return false;
        if (element.ValueKind == JsonValueKind.String)
        {
            try { element = JsonDocument.Parse(element.GetString() ?? "[]").RootElement.Clone(); }
            catch { return false; }
        }

        if (element.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2)
                points.Add((ReadArrayInt(item, 0), ReadArrayInt(item, 1)));
        }

        return points.Count > 0;
    }

    private static bool HasCurve(JsonElement settings) =>
        TryReadCurve(settings, out var points) && points.Count > 0;

    private static int ReadInt(JsonElement settings, string key, int fallback)
    {
        if (!settings.TryGetProperty(key, out var element))
            return fallback;
        return HubJson.TryInt32(element, out var number) ? number : fallback;
    }

    private static bool ReadBool(JsonElement settings, string key) =>
        settings.TryGetProperty(key, out var element) && HubJson.IsTrue(element);

    private static string ReadString(JsonElement settings, string key, string fallback) =>
        settings.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? fallback
            : fallback;

    private static int ReadArrayInt(JsonElement array, int index) =>
        HubJson.TryInt32(array[index], out var number) ? number : 0;
}

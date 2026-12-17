using DeviceHub.ModuleSdk;
using System.Text.Json;

namespace DeviceHub.Modules.AsusMonitor;

static class MonitorDdc
{

    public static bool TryGet(string device, byte code, out int current)
    {
        current = 0;
        var result = Call(device, new { device, get = new[] { (int)code } });
        if (result is null || !Ok(result.Value))
            return false;
        if (!result.Value.TryGetProperty("values", out var values))
            return false;
        if (!values.TryGetProperty(code.ToString(), out var number) || !number.TryGetInt32(out current))
            return false;
        return true;
    }

    // Codes that did not answer are left out, so a missed read is never mistaken for 0.
    public readonly record struct VcpSample(int Current, int Maximum);

    public static Dictionary<byte, int> GetMany(string device, IReadOnlyCollection<byte> codes) =>
        ReadMany(device, codes).ToDictionary(pair => pair.Key, pair => pair.Value.Current);

    public static Dictionary<byte, VcpSample> ReadMany(string device, IReadOnlyCollection<byte> codes)
    {
        var found = new Dictionary<byte, VcpSample>();
        if (codes.Count == 0)
            return found;
        var result = Call(device, new { device, get = codes.Select(code => (int)code).ToArray() });
        if (result is null || !Ok(result.Value) || !result.Value.TryGetProperty("values", out var values))
            return found;
        result.Value.TryGetProperty("maximums", out var maximums);
        foreach (var code in codes)
        {
            if (!values.TryGetProperty(code.ToString(), out var number) || !number.TryGetInt32(out var current))
                continue;
            var maximum = 0;
            if (maximums.ValueKind == JsonValueKind.Object
                && maximums.TryGetProperty(code.ToString(), out var maxEl)
                && maxEl.TryGetInt32(out var max))
                maximum = max;
            found[code] = new VcpSample(current, maximum);
        }

        return found;
    }

    public static bool TrySet(string device, byte code, uint value)
    {
        var result = Call(device, new { device, set = new { code = (int)code, value = (int)value } });
        if (result is null || !Ok(result.Value))
            return false;
        var before = result.Value.TryGetProperty("before", out var left) && left.TryGetInt32(out var old) ? old : (int?)null;
        var after = result.Value.TryGetProperty("after", out var right) && right.TryGetInt32(out var now) ? now : (int?)null;
        return after == (int)value || (before is int prior && after is int seen && seen != prior);
    }

    public static bool TryToggle(string device, byte code, uint on, uint off, out int before, out int after)
    {
        before = after = 0;
        var result = Call(device, new { device, toggle = new { code = (int)code, on = (int)on, off = (int)off } });
        if (result is null)
            return false;
        if (result.Value.TryGetProperty("before", out var left) && left.TryGetInt32(out var old))
            before = old;
        if (result.Value.TryGetProperty("after", out var right) && right.TryGetInt32(out var now))
            after = now;
        return Ok(result.Value);
    }

    private static bool Ok(JsonElement result) =>
        result.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;

    public static void Release()
    {
    }

    // One helper per display: each monitor has its own DDC line, so a slow read on
    // one must not hold up a write to the other.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Lanes = new(StringComparer.OrdinalIgnoreCase);

    private static JsonElement? Call(string device, object request)
    {
        if (MonitorInventory.WidgetCenterOwnsBus())
            return null;
        var lane = Lanes.GetOrAdd(device ?? "", _ => new object());
        lock (lane)
        {
            if (MonitorInventory.WidgetCenterOwnsBus())
                return null;
            return Hub.Services.Worker("asus.monitor", JsonSerializer.Serialize(request), 20000);
        }
    }
}


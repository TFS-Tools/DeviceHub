using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

public sealed class MonitorSession : IProtocolSession
{
    public static readonly IReadOnlySet<string> AllowedCalls = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "monitor.get", "monitor.set",
    };

    private readonly string _serial;
    private readonly string _deviceName;

    public MonitorSession(string serial, string? deviceName = null)
    {
        _serial = serial ?? "";
        _deviceName = deviceName ?? "";
    }

    public bool IsOpen { get; private set; }
    public bool Busy => false;
    public bool HasUnsolicited => false;
    public string? OpenError { get; private set; }
    public Action<byte[]>? OnReport { get; set; }

    public static bool IsAllowed(string? hostCall) =>
        !string.IsNullOrWhiteSpace(hostCall) && AllowedCalls.Contains(hostCall);

    public bool TryOpen()
    {
        if (MonitorInventory.Find(_serial, _deviceName) is null)
        {
            OpenError = "That display is not attached or does not answer DDC.";
            IsOpen = false;
            return false;
        }

        IsOpen = true;
        OpenError = null;
        return true;
    }

    public IReadOnlyList<byte[]> Drain() => [];

    public (bool Ok, byte[] Response, int Error, string? Message) Transact(ProtocolRequest request)
    {
        if (!IsAllowed(request.HostCall))
            return (false, [], 0, "Monitor call '" + request.HostCall + "' is not allowed.");
        if (MonitorInventory.WidgetCenterOwnsBus())
            return (false, [], 0, "Display Widget Center is using this monitor.");
        return MonitorInventory.Use(_serial, _deviceName, target =>
        {
            if (target is null)
                return (false, Array.Empty<byte>(), 0, OpenError ?? "That display is not attached.");
            try
            {
                if (request.HostCall.Equals("monitor.get", StringComparison.OrdinalIgnoreCase))
                    return (true, Encoding.UTF8.GetBytes(target.ReadJson(CodesFrom(request.Buffer))), 0, (string?)null);

                var json = request.Buffer.Length == 0 ? "{}" : Encoding.UTF8.GetString(request.Buffer);
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
                if (MonitorInventory.IsCleaning(_serial)
                    && !request.HostCall.Equals("monitor.get", StringComparison.OrdinalIgnoreCase))
                    return (false, Array.Empty<byte>(), 0, "Pixel cleaning is running. Wait until the panel comes back.");
                var written = target.Apply(doc.RootElement);
                if (written.Count == 0 && HadWork(doc.RootElement))
                    return (false, Array.Empty<byte>(), 0, "The monitor did not accept that setting.");
                return (true, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { written })), 0, (string?)null);
            }
            catch (Exception ex)
            {
                Hub.Warning(ex, "Monitor {Call} failed for {Serial}", request.HostCall, _serial);
                return (false, Array.Empty<byte>(), 0, ex.Message);
            }
        });
    }

    public void Dispose() => IsOpen = false;

    private static byte[] CodesFrom(byte[] buffer)
    {
        if (buffer.Length == 0)
            return [];
        try
        {
            using var doc = JsonDocument.Parse(buffer);
            if (!doc.RootElement.TryGetProperty("get", out var get) || get.ValueKind != JsonValueKind.Array)
                return [];
            var codes = new List<byte>();
            foreach (var item in get.EnumerateArray())
            {
                if (item.TryGetInt32(out var number) && number is >= 0 and <= 255)
                    codes.Add((byte)number);
            }

            return codes.ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool HadWork(JsonElement root)
    {
        if (root.TryGetProperty("command", out _))
            return true;
        return HasMembers(root, "vcp") || HasMembers(root, "fd") || HasMembers(root, "windows");
    }

    private static bool HasMembers(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Object
        && value.EnumerateObject().Any();
}

public sealed class MonitorInfo
{
    private const uint PixelCleanBit = 0x0010;
    // 0xDD re-enumerates the USB devices on this panel. Never write it.
    // 0x61 is DisplayPort 1.2 / 1.4 and is written only from that choice.
    private static readonly HashSet<byte> RefusedVcp = [0x04, 0x08, 0x0C, 0xDD, 0xEB, 0xEC];

    public string GroupId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string DeviceId { get; init; } = "";
    public string Model { get; init; } = "";
    public string Serial { get; init; } = "";
    public string Description { get; init; } = "";
    public IntPtr Monitor { get; init; }

    public PhysicalHidDevice ToHardware()
    {
        var productId = MonitorInventory.ProductIdFor(Model);
        return new PhysicalHidDevice
        {
            GroupId = GroupId,
            VendorId = MonitorInventory.AsusVendorId,
            ProductId = productId,
            Product = Model,
            Manufacturer = "ASUS",
            Serial = Serial,
            BusReportedName = Description,
            Collections =
            [
                new HidCollectionInfo
                {
                    DevicePath = DeviceName,
                    InstanceId = GroupId,
                    VendorId = MonitorInventory.AsusVendorId,
                    ProductId = productId,
                    Product = Model,
                    Manufacturer = "ASUS",
                    UsagePage = 0xFF00,
                    Usage = 1,
                },
            ],
        };
    }

    public string ReadJson(IReadOnlyList<byte> codes)
    {
        var vcp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var vcpMax = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!MonitorInventory.IsCleaning(Serial))
        {
            // Small batches, so a queued write waits at most one batch.
            foreach (var batch in codes.Distinct().Chunk(6))
            {
                foreach (var (code, sample) in MonitorDdc.ReadMany(DeviceName, batch))
                {
                    vcp[code.ToString("X2")] = sample.Current;
                    vcpMax[code.ToString("X2")] = sample.Maximum;
                }
                if (MonitorInventory.WriteWaiting(DeviceName))
                    break;
            }

            if (((uint)vcp.GetValueOrDefault("FD") & PixelCleanBit) != 0)
                MonitorInventory.MarkCleaning(Serial);
        }

        var display = Hub.Services.Display.Read(DeviceName);
        var firmware = MonitorInventory.WidgetFirmware(Serial);
        return JsonSerializer.Serialize(new
        {
            model = Model,
            serial = Serial,
            device = DeviceName,
            deviceId = DeviceId,
            firmware,
            firmwareLatest = MonitorInventory.WidgetLatestFirmware(Serial),
            pixelCleaning = MonitorInventory.IsCleaning(Serial) || (((uint)vcp.GetValueOrDefault("FD") & PixelCleanBit) != 0),
            vcp,
            vcpMax,
            x = display.X,
            width = display.Width,
            height = display.Height,
            refresh = display.Refresh,
            hdr = display.Hdr,
            hdrSupported = display.HdrSupported,
            modes = display.Modes.Select(item => item.Label).ToList(),
        });
    }

    public List<string> Apply(JsonElement args)
    {
        var written = new List<string>();
        var cleaning = args.TryGetProperty("command", out var command)
            && command.GetString() is { } name
            && name.Equals("pixelClean", StringComparison.OrdinalIgnoreCase);
        if (cleaning)
            MonitorInventory.MarkCleaning(Serial);

        if (args.TryGetProperty("fd", out var flags) && flags.ValueKind == JsonValueKind.Object)
        {
            var bits = new Dictionary<uint, bool>();
            foreach (var item in flags.EnumerateObject())
            {
                if (!TryNumber(item.Value, out var number))
                    continue;
                if (!uint.TryParse(item.Name, System.Globalization.NumberStyles.HexNumber, null, out var mask) || mask == 0)
                    continue;
                if ((mask & PixelCleanBit) != 0 && !cleaning)
                    mask &= ~PixelCleanBit;
                if (mask == 0)
                    continue;
                bits[mask] = number != 0;
            }

            if (bits.Count > 0 && MonitorInventory.SetToggles(DeviceName, bits, allowPixelClean: cleaning))
                written.Add(cleaning ? "pixel cleaning" : "FD");
        }

        if (!cleaning && args.TryGetProperty("fc", out var fcFlags) && fcFlags.ValueKind == JsonValueKind.Object)
        {
            var bits = new Dictionary<uint, bool>();
            foreach (var item in fcFlags.EnumerateObject())
            {
                if (!TryNumber(item.Value, out var number))
                    continue;
                if (!uint.TryParse(item.Name, System.Globalization.NumberStyles.HexNumber, null, out var mask) || mask == 0)
                    continue;
                bits[mask] = number != 0;
            }

            if (bits.Count > 0 && MonitorInventory.SetFc(DeviceName, bits))
                written.Add("FC");
        }

        if (!cleaning && args.TryGetProperty("windows", out var windowsFirst) && windowsFirst.ValueKind == JsonValueKind.Object
            && windowsFirst.TryGetProperty("hdr", out var hdrFirst))
        {
            if (Hub.Services.Display.SetHdr(DeviceName, ReadFlag(hdrFirst)))
                written.Add("HDR");
        }

        if (!cleaning && args.TryGetProperty("vcp", out var table) && table.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in table.EnumerateObject())
            {
                if (!byte.TryParse(item.Name, System.Globalization.NumberStyles.HexNumber, null, out var code))
                    continue;
                if (RefusedVcp.Contains(code) || code == 0xFD)
                    continue;
                if (!TryNumber(item.Value, out var number))
                    continue;
                if (MonitorInventory.SetVcp(DeviceName, code, (uint)number))
                    written.Add(item.Name);
            }
        }

        if (!cleaning && args.TryGetProperty("windows", out var windows) && windows.ValueKind == JsonValueKind.Object)
        {
            var width = ReadInt(windows, "width");
            var height = ReadInt(windows, "height");
            var refresh = ReadInt(windows, "refresh");
            if (width is > 0 && height is > 0 && refresh is > 0
                && Hub.Services.Display.SetMode(DeviceName, width.Value, height.Value, refresh.Value))
                written.Add("display mode");
        }

        if (written.Count > 0)
            Hub.Information("Monitor {Serial} {Device} wrote {Written}", Serial, DeviceName, string.Join(", ", written));
        else
            Hub.Warning("Monitor {Serial} {Device} apply produced no writes from {Json}", Serial, DeviceName, args.GetRawText());
        return written;
    }

    private static bool ReadFlag(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt32(out var flag) && flag != 0,
        JsonValueKind.String => value.GetString() is "true" or "True" or "1",
        _ => false,
    };

    private static int? ReadInt(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) && TryNumber(value, out var number) ? number : null;

    private static bool TryNumber(JsonElement value, out int number)
    {
        if (value.TryGetInt32(out number))
            return true;
        if (value.ValueKind == JsonValueKind.True) { number = 1; return true; }
        if (value.ValueKind == JsonValueKind.False) { number = 0; return true; }
        return int.TryParse(value.GetString(), out number);
    }

}

public static class MonitorInventory
{
    public const int AsusVendorId = 0x0B05;

    public static string WidgetFirmware(string serial) => WidgetField(serial, "FWVersion");
    public static string WidgetLatestFirmware(string serial) => WidgetField(serial, "NewFWVersion");

    private static readonly object WidgetProbe = new();
    private static DateTime _widgetProbeUtc;
    private static bool _widgetRunning;

    public static bool WidgetCenterOwnsBus()
    {
        var now = DateTime.UtcNow;
        lock (WidgetProbe)
        {
            if (now - _widgetProbeUtc < TimeSpan.FromSeconds(2))
                return _widgetRunning;
            _widgetProbeUtc = now;
            var processes = Process.GetProcessesByName("DisplayWidgetCenter");
            try
            {
                _widgetRunning = processes.Any(process => !process.HasExited);
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }

            return _widgetRunning;
        }
    }

    public static bool CapabilityStringIsWhole(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var lower = text.ToLowerInvariant();
        var first = lower.IndexOf("vcp(", StringComparison.Ordinal);
        if (first < 0)
            return false;
        if (lower.IndexOf("vcp(", first + 4, StringComparison.Ordinal) >= 0)
            return false;
        var tail = lower[(first + 4)..];
        var mark = tail.IndexOf("mswhql", StringComparison.Ordinal);
        var body = mark >= 0 ? tail[..mark] : tail;
        return body.Contains("e2(", StringComparison.Ordinal) && body.Contains("fd(", StringComparison.Ordinal);
    }

    public static string RepairCapabilityDocument(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }

        if (root is not JsonArray rows)
            return json;
        var donors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row is not JsonObject item)
                continue;
            var model = item["ModelName"]?.GetValue<string>() ?? "";
            var caps = item["CapabilityString"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrWhiteSpace(model) && CapabilityStringIsWhole(caps))
                donors.TryAdd(model, caps);
        }

        var changed = false;
        foreach (var row in rows)
        {
            if (row is not JsonObject item)
                continue;
            var model = item["ModelName"]?.GetValue<string>() ?? "";
            var caps = item["CapabilityString"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(model) || CapabilityStringIsWhole(caps) || !donors.TryGetValue(model, out var donor))
                continue;
            item["CapabilityString"] = donor;
            changed = true;
        }

        return changed ? root.ToJsonString() : json;
    }

    private static void TryRepairWidgetCapabilities()
    {
        if (WidgetCenterOwnsBus())
            return;
        var path = WidgetConfigPath("CapabilityData.json");
        if (!File.Exists(path))
            return;
        try
        {
            var json = File.ReadAllText(path);
            var repaired = RepairCapabilityDocument(json);
            if (repaired == json)
                return;
            File.WriteAllText(path, repaired);
            Hub.Information("Restored a spliced Display Widget Center capability string at {Path}", path);
        }
        catch (Exception ex)
        {
            Hub.Debug(ex, "Display Widget Center capability file was not repaired.");
        }
    }

    public static IReadOnlyList<PhysicalHidDevice> Enumerate() =>
        List().Select(item => item.ToHardware()).ToList();

    public static T Use<T>(string serial, string? deviceName, Func<MonitorInfo?, T> act)
    {
        if (Thread.CurrentThread.Name == MonitorThread)
            return UseHere(serial, deviceName, act);
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = UseHere(serial, deviceName, act);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
            Name = MonitorThread,
        };
        thread.Start();
        thread.Join();
        if (error is not null)
            throw error;
        return result;
    }

    private const string MonitorThread = "DeviceHub.Monitor";

    private static T UseHere<T>(string serial, string? deviceName, Func<MonitorInfo?, T> act)
    {
        DpiPrevious = SetThreadDpiAwarenessContext(DpiUnaware);
        var previous = DpiPrevious;
        try
        {
            // DDC runs in a helper per display, so the shared lock only covers the
            // lookup; one monitor's slow call must not hold up the other.
            MonitorInfo? identity;
            lock (Gate)
                identity = FindLocked(serial, deviceName);
            return act(identity);
        }
        finally
        {
            if (previous != IntPtr.Zero)
                SetThreadDpiAwarenessContext(previous);
        }
    }

    public static MonitorInfo? Find(string serial, string? deviceName = null)
    {
        lock (Gate)
            return FindLocked(serial, deviceName);
    }

    private static MonitorInfo? FindLocked(string serial, string? deviceName)
    {
        return Pick(ListLocked(), serial, deviceName);
    }

    public static MonitorInfo? Pick(IReadOnlyList<MonitorInfo> items, string serial, string? deviceName)
    {
        if (LooksPath(deviceName))
        {
            var byPath = items.FirstOrDefault(item => item.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null
                && (string.IsNullOrWhiteSpace(serial)
                    || LooksTemporary(serial)
                    || byPath.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase)))
                return byPath;
        }

        if (!string.IsNullOrWhiteSpace(serial) && !LooksTemporary(serial))
        {
            var match = items.FirstOrDefault(item => item.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
            // This monitor is off. Its output number may already belong to another
            // one, so only a monitor whose serial is not known yet may stand in.
            items = items.Where(item => LooksTemporary(item.Serial)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(deviceName))
            return items.FirstOrDefault(item => item.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase)
                || item.GroupId.Equals(deviceName, StringComparison.OrdinalIgnoreCase)
                || UidOf(item.DeviceId).Equals(UidOf(deviceName), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(serial))
            return items.FirstOrDefault(item => item.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
        return null;
    }

    public static int ProductIdFor(string model)
    {
        var hash = 0x811C9DC5;
        foreach (var ch in (model ?? "").ToUpperInvariant())
            hash = (hash ^ ch) * 0x01000193;
        var id = (int)(hash & 0xFFFF);
        return id == 0 ? 1 : id;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTimeOffset> CleaningUntil = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, WmiMonitor> SeenMonitors = new(StringComparer.OrdinalIgnoreCase);
    private static string Listed = "";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> WritesWaiting = new(StringComparer.OrdinalIgnoreCase);

    public static void NoteWriteWaiting(string deviceName, int delta)
    {
        if (!string.IsNullOrWhiteSpace(deviceName))
            WritesWaiting.AddOrUpdate(deviceName, Math.Max(0, delta), (_, count) => Math.Max(0, count + delta));
    }

    public static bool WriteWaiting(string deviceName) =>
        WritesWaiting.TryGetValue(deviceName, out var count) && count > 0;

    public static bool IsCleaning(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return false;
        lock (Gate)
            return CleaningUntil.TryGetValue(serial, out var until) && until > DateTimeOffset.UtcNow;
    }

    public static void MarkCleaning(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return;
        lock (Gate)
            CleaningUntil[serial] = DateTimeOffset.UtcNow.AddMinutes(7);
    }

    public static IReadOnlyList<MonitorInfo> List()
    {
        TryRepairWidgetCapabilities();
        lock (Gate)
            return ListLocked();
    }

    private static readonly IntPtr DpiUnaware = new(-1);
    [ThreadStatic] private static IntPtr DpiPrevious;
    private static IReadOnlyList<MonitorInfo> ListLocked()
    {
        var wmi = ReadWmi();
        var known = ReadWidgetSerials();
        var found = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            try
            {
                foreach (var item in FromMonitor(monitor, wmi, known))
                    found.Add(item);
            }
            catch (Exception ex)
            {
                Hub.Debug(ex, "A display could not be queried.");
            }

            return true;
        }, IntPtr.Zero);
        var list = AssignSerials(found, wmi)
            .GroupBy(item => item.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        var signature = string.Join("|", list.Select(item => item.Serial + "@" + item.DeviceName));
        if (signature != Listed)
        {
            Listed = signature;
            Hub.Information("ASUS displays: {Items}",
                string.Join("; ", list.Select(item => item.Serial + " " + item.DeviceName + " " + UidOf(item.DeviceId))));
        }

        return list;
    }

    private static List<MonitorInfo> AssignSerials(List<MonitorInfo> found, IReadOnlyList<WmiMonitor> wmi)
    {
        var unused = wmi
            .Where(item => IsRog(item.Name))
            .ToList();
        var assigned = new List<MonitorInfo>();
        foreach (var item in found)
        {
            var already = unused.FirstOrDefault(row =>
                !string.IsNullOrWhiteSpace(item.Serial)
                && row.Serial.Equals(item.Serial, StringComparison.OrdinalIgnoreCase));
            if (already is not null)
            {
                unused.Remove(already);
                assigned.Add(WithIdentity(item, already.Serial, already.Name));
                continue;
            }

            var match = unused.FirstOrDefault(row => InstanceFits(item, row));
            if (match is not null)
            {
                unused.Remove(match);
                assigned.Add(WithIdentity(item, match.Serial, match.Name));
                continue;
            }

            assigned.Add(item);
        }

        for (var i = 0; i < assigned.Count; i++)
        {
            if (!LooksTemporary(assigned[i].Serial) && !assigned[i].Serial.StartsWith("UID", StringComparison.OrdinalIgnoreCase))
                continue;
            if (unused.Count == 0)
                continue;
            var uid = UidOf(assigned[i].DeviceId);
            var serial = SerialFor(uid, unused.Select(row => (UidOf(row.InstanceId), row.Serial)).ToList());
            if (unused.FirstOrDefault(row => row.Serial == serial) is not { } chosen)
                continue;
            unused.Remove(chosen);
            assigned[i] = WithIdentity(assigned[i], chosen.Serial, chosen.Name);
        }

        return assigned;
    }

    // The UID names the output the monitor is plugged into. Without a match the
    // serial stays open: a guess would hand one monitor the other one's profile.
    public static string? SerialFor(string uid, IReadOnlyList<(string Uid, string Serial)> rows)
    {
        if (uid.Length > 0)
            return rows.FirstOrDefault(row => row.Uid.Equals(uid, StringComparison.OrdinalIgnoreCase)).Serial;
        return rows.Count == 1 ? rows[0].Serial : null;
    }

    // Windows lists every monitor an output ever drove, also the ones that are
    // switched off. Only the one in use carries the active flag.
    public static int ActiveMonitorIndex(IReadOnlyList<uint> flags)
    {
        const uint active = 1;
        for (var index = 0; index < flags.Count; index++)
        {
            if ((flags[index] & active) != 0)
                return index;
        }

        return 0;
    }

    private static bool LooksTemporary(string serial) =>
        serial.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase);

    private static bool LooksPath(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase);

    public static string UidOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var match = System.Text.RegularExpressions.Regex.Match(text, @"UID\d+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToUpperInvariant() : "";
    }

    private static bool InstanceFits(MonitorInfo monitor, WmiMonitor row)
    {
        var rowUid = UidOf(row.InstanceId);
        var monUid = UidOf(monitor.DeviceId);
        if (!string.IsNullOrWhiteSpace(rowUid) && !string.IsNullOrWhiteSpace(monUid))
            return rowUid.Equals(monUid, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(rowUid)
            && string.Join(" ", monitor.DeviceName, monitor.DeviceId, monitor.Description, monitor.Serial)
                .Contains(rowUid, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(rowUid) || !string.IsNullOrWhiteSpace(monUid))
            return false;
        var pnp = System.Text.RegularExpressions.Regex.Match(row.InstanceId, @"DISPLAY\\([A-Z0-9]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return pnp.Success && string.Join(" ", monitor.DeviceId, monitor.Description).Contains(pnp.Groups[1].Value, StringComparison.OrdinalIgnoreCase)
            && (monitor.Model.Contains(row.Name, StringComparison.OrdinalIgnoreCase)
                || row.Name.Contains(monitor.Model, StringComparison.OrdinalIgnoreCase));
    }

    private static MonitorInfo WithIdentity(MonitorInfo item, string serial, string model) =>
        new()
        {
            GroupId = "monitor-" + Slug(serial),
            DeviceName = item.DeviceName,
            DeviceId = item.DeviceId,
            Model = string.IsNullOrWhiteSpace(model) ? item.Model : model,
            Serial = serial,
            Description = item.Description,
            Monitor = item.Monitor,
        };

    private static IEnumerable<MonitorInfo> FromMonitor(IntPtr hMonitor, IReadOnlyList<WmiMonitor> wmi, IReadOnlySet<string> known)
    {
        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (!GetMonitorInfo(hMonitor, ref info) || string.IsNullOrWhiteSpace(info.Device))
            yield break;

        var monitorDevice = ReadActiveMonitor(info.Device);
        if (string.IsNullOrWhiteSpace(monitorDevice.DeviceId) && string.IsNullOrWhiteSpace(monitorDevice.DeviceString))
            yield break;

        var matched = MatchWmi(wmi, monitorDevice.DeviceId) ?? MatchWmi(wmi, info.Device);
        if (matched is not null && !IsRog(matched.Name))
            matched = null;
        var description = FirstNonEmpty(monitorDevice.DeviceString);
        var model = FirstNonEmpty(
            ParseModel(monitorDevice.DeviceString),
            ParseModel(monitorDevice.DeviceId),
            ParseModel(description),
            matched is not null ? ParseModel(matched.Name) : "");
        if (!IsRog(model) && !IsRog(description) && !IsRog(monitorDevice.DeviceString) && matched is null)
            yield break;
        var serial = FirstNonEmpty(matched?.Serial, ParseSerial(monitorDevice.DeviceId));
        if (string.IsNullOrWhiteSpace(serial) || LooksTemporary(serial) || serial.StartsWith("UID", StringComparison.OrdinalIgnoreCase))
            serial = info.Device.Replace(@"\\.\", "");

        yield return new MonitorInfo
        {
            GroupId = "monitor-" + Slug(serial),
            DeviceName = info.Device,
            DeviceId = FirstNonEmpty(monitorDevice.DeviceId, matched?.InstanceId),
            Model = model,
            Serial = serial,
            Description = FirstNonEmpty(description, model),
            Monitor = IntPtr.Zero,
        };
    }

    public static bool TryVcp(string device, byte code, out int current) =>
        MonitorDdc.TryGet(device, code, out current);

    public static bool SetVcp(string device, byte code, uint value)
    {
        if (code == 0xDC)
        {
            if (!LeaveHdrPicture(device))
                return false;
            if (MonitorDdc.TryGet(device, 0xDC, out var current))
                value = MergeDc(current, value);
        }
        if (code == 0xE2 && value != 0)
            EngageHdrSignal(device, value);
        var ok = MonitorDdc.TrySet(device, code, value);
        if (!ok)
            Hub.Warning("SetVCP {Code:X2}={Value} did not stick on {Device}", code, value, device);
        return ok;
    }

    // A GameVisual write only changes the SDR mode register. While the HDR picture
    // word is still set, the panel stays on that HDR picture and the mode looks unchanged.
    // Clearing that word while Windows is still sending HDR re-plugs the display and
    // the word comes back, so the Windows signal has to drop first.
    private static bool LeaveHdrPicture(string device)
    {
        var picture = ReadHdrPicture(device);
        var windows = Hub.Services.Display.Read(device).Hdr;
        if (picture is < 0x100 && !windows)
            return true;
        if (windows)
        {
            if (!Hub.Services.Display.SetHdr(device, false))
            {
                Hub.Warning("Windows HDR stayed on for {Device}, so GameVisual was not changed", device);
                return false;
            }

            Hub.Information("Windows HDR off on {Device} before GameVisual", device);
            Thread.Sleep(3000);
        }

        if (Hub.Services.Display.Read(device).Hdr)
        {
            Hub.Warning("Windows HDR came back on {Device}, so the HDR picture was left in place", device);
            return false;
        }

        picture = ReadHdrPicture(device);
        if (picture is < 0x100)
            return true;
        if (picture is null)
        {
            Hub.Warning("HDR picture could not be read on {Device}, so GameVisual was not changed", device);
            return false;
        }

        if (MonitorDdc.TrySet(device, 0xE2, 0) && ReadHdrPicture(device) is < 0x100)
            return true;
        Thread.Sleep(3000);
        var cleared = MonitorDdc.TrySet(device, 0xE2, 0) && ReadHdrPicture(device) is < 0x100;
        if (!cleared)
            Hub.Warning("HDR picture stayed on {Device}, so GameVisual was not changed", device);
        return cleared;
    }

    private static int? ReadHdrPicture(string device)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (MonitorDdc.TryGet(device, 0xE2, out var picture))
                return picture;
            Thread.Sleep(1000);
        }

        return null;
    }

    // The panel ignores an HDR picture word until Windows is sending an HDR signal.
    private static void EngageHdrSignal(string device, uint value)
    {
        var state = Hub.Services.Display.Read(device);
        if (state.Hdr)
            return;
        if (!Hub.Services.Display.SetHdr(device, true))
        {
            Hub.Warning("Windows HDR stayed off for {Device}, so HDR picture {Value} was left unchanged", device, value);
            return;
        }

        Hub.Information("Windows HDR on for {Device} before HDR picture {Value}", device, value);
        Thread.Sleep(2500);
    }

    // GameVisual is the low byte. Color space is the high byte, sent with a zero low byte.
    public static uint MergeDc(int current, uint requested)
    {
        if (requested < 0x100)
            return (uint)((current & 0xFF00) | (int)(requested & 0xFF));
        if ((requested & 0xFF) == 0)
            return (requested & 0xFF00) | (uint)(current & 0xFF);
        return requested;
    }

    public static bool SetToggle(string device, uint mask, bool on) =>
        SetToggles(device, new Dictionary<uint, bool> { [mask] = on });

    // OLED and VRR switches share one register with the link. A missed read used to
    // be written back as zero and could drop DisplayPort from 1.4 to 1.2.
    // Bits match Display Widget Center's ToggleSettings2: VRR 0x1, sniper 0x4,
    // screen dimming 0x8, pixel cleaning 0x10, logo 0x20, uniform brightness 0x40,
    // frame rate boost 0x100, taskbar 0x800, boundary 0x1000, outer dimming 0x2000,
    // global dimming 0x4000.
    private const uint FdOwned = 0x0001 | 0x0004 | 0x0008 | 0x0020 | 0x0040 | 0x0100 | 0x0800 | 0x1000 | 0x2000 | 0x4000;
    public const uint PixelCleanBit = 0x0010;

    public static uint MergeFd(uint current, IReadOnlyDictionary<uint, bool> bits, bool allowPixelClean = false)
    {
        var (on, off) = SplitFd(bits, allowPixelClean);
        return (current | on) & ~off;
    }

    private static (uint On, uint Off) SplitFd(IReadOnlyDictionary<uint, bool> bits, bool allowPixelClean)
    {
        var owned = allowPixelClean ? FdOwned | PixelCleanBit : FdOwned;
        uint on = 0, off = 0;
        foreach (var pair in bits)
        {
            if (pair.Key == 0 || (pair.Key & ~owned) != 0)
                continue;
            if (pair.Value)
                on |= pair.Key;
            else
                off |= pair.Key;
        }

        return (on, off & ~on);
    }

    public static bool SetToggles(string device, IReadOnlyDictionary<uint, bool> bits, bool allowPixelClean = false)
    {
        var (on, off) = SplitFd(bits, allowPixelClean);
        if (on == 0 && off == 0)
            return false;
        var ok = MonitorDdc.TryToggle(device, 0xFD, on, off, out var before, out var after);
        if (!ok)
            Hub.Warning("FD switch on {On:X4} off {Off:X4} did not stick on {Device} (before {Before:X4}, after {After:X4})", on, off, device, before, after);
        return ok;
    }

    // Power LED is bit 0x1. Auto input is bit 0x10. Other bits in 0xFC stay as read.
    private const uint FcOwned = 0x0001 | 0x0010;

    public static bool SetFc(string device, IReadOnlyDictionary<uint, bool> bits)
    {
        uint on = 0, off = 0;
        foreach (var pair in bits)
        {
            if (pair.Key == 0 || (pair.Key & ~FcOwned) != 0)
                continue;
            if (pair.Value)
                on |= pair.Key;
            else
                off |= pair.Key;
        }

        off &= ~on;
        if (on == 0 && off == 0)
            return false;
        var ok = MonitorDdc.TryToggle(device, 0xFC, on, off, out var before, out var after);
        if (!ok)
            Hub.Warning("FC switch on {On:X4} off {Off:X4} did not stick on {Device} (before {Before:X4}, after {After:X4})", on, off, device, before, after);
        return ok;
    }

    public static bool SetBrightness(IntPtr monitor, uint percent)
    {
        if (!GetMonitorBrightness(monitor, out var min, out _, out var max))
            return false;
        var native = min + (uint)Math.Round((max - min) * Math.Clamp(percent, 0, 100) / 100d);
        return SetMonitorBrightness(monitor, native);
    }

    private static bool IsRog(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && (text.Contains("XG32UCWMG", StringComparison.OrdinalIgnoreCase)
            || text.Contains("XG32", StringComparison.OrdinalIgnoreCase));

    private static bool IsAsus(string model, string description, string deviceId, string deviceString, string serial, IReadOnlySet<string> known)
    {
        var text = string.Join(" ", model, description, deviceId, deviceString, serial);
        if (text.Contains("SAMSUNG", StringComparison.OrdinalIgnoreCase))
            return false;
        return text.Contains("ASUS", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ROG", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("XG", StringComparison.OrdinalIgnoreCase)
            || known.Contains(serial);
    }

    private static int ScaleFromNative(uint value, uint min, uint max)
    {
        if (max <= min)
            return (int)value;
        return (int)Math.Round(100d * (value - min) / (max - min));
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static string ParseModel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var match = System.Text.RegularExpressions.Regex.Match(text, @"XG[A-Z0-9]+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success)
            return match.Value.ToUpperInvariant();
        match = System.Text.RegularExpressions.Regex.Match(text, @"MONITOR\\([A-Z0-9]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string ParseSerial(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return "";
        var uid = UidOf(deviceId);
        if (!string.IsNullOrWhiteSpace(uid))
            return uid;
        var parts = deviceId.Split(['\\', '#'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[^1] : "";
    }

    private static WmiMonitor? MatchWmi(IReadOnlyList<WmiMonitor> items, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return null;
        var uid = UidOf(deviceId);
        if (!string.IsNullOrWhiteSpace(uid))
        {
            var byUid = items.FirstOrDefault(item => UidOf(item.InstanceId).Equals(uid, StringComparison.OrdinalIgnoreCase));
            if (byUid is not null)
                return byUid;
        }

        return items.FirstOrDefault(item =>
            !string.IsNullOrWhiteSpace(item.InstanceId)
            && (deviceId.Contains(item.InstanceId, StringComparison.OrdinalIgnoreCase)
                || item.InstanceId.Contains(deviceId.Replace(@"\\.\", ""), StringComparison.OrdinalIgnoreCase)
                || TokensOverlap(deviceId, item.InstanceId)));
    }

    private static bool TokensOverlap(string left, string right)
    {
        var leftUid = UidOf(left);
        var rightUid = UidOf(right);
        if (!string.IsNullOrWhiteSpace(leftUid) && leftUid.Equals(rightUid, StringComparison.OrdinalIgnoreCase))
            return true;
        var a = left.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var b = right.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return a.Length >= 2 && b.Length >= 2
            && a[^1].Equals(b[^1], StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<WmiMonitor> ReadWmi()
    {
        var items = new List<WmiMonitor>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorID");
            foreach (ManagementObject row in searcher.Get())
            {
                items.Add(new WmiMonitor(
                    Decode(row["UserFriendlyName"]),
                    Decode(row["SerialNumberID"]),
                    (row["InstanceName"] as string) ?? ""));
            }
        }
        catch (Exception ex)
        {
            Hub.Debug(ex, "WmiMonitorID was not available.");
        }

        // While displays come and go this list can miss one for a moment. The
        // monitor on an output keeps its serial until Windows reports another.
        foreach (var item in items.Where(item => item.Serial.Length > 0))
            SeenMonitors[item.InstanceId] = item;
        items.AddRange(SeenMonitors.Values.Where(seen => !items.Any(item => item.InstanceId.Equals(seen.InstanceId, StringComparison.OrdinalIgnoreCase))).ToList());
        return items;
    }

    private static IReadOnlySet<string> ReadWidgetSerials()
    {
        var serials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in WidgetRows("DeviceInfo.json"))
        {
            var serial = item.TryGetProperty("SeriesNumber", out var value) ? value.GetString() : null;
            if (!string.IsNullOrWhiteSpace(serial))
                serials.Add(serial);
        }

        return serials;
    }

    private static string WidgetField(string serial, string key)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return "";
        foreach (var file in new[] { "DisplayFWUpdate.json", "CapabilityData.json", "DeviceInfo.json" })
        {
            foreach (var item in WidgetRows(file))
            {
                var id = item.TryGetProperty("SeriesNumber", out var value) ? value.GetString() : null;
                if (!serial.Equals(id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (item.TryGetProperty(key, out var field) && field.GetString() is { Length: > 0 } text
                    && !text.Equals(key, StringComparison.OrdinalIgnoreCase))
                    return text;
            }
        }

        return "";
    }

    private static string WidgetConfigPath(string file)
    {
        var programData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ASUS", "DisplayWidgetCenter", "UserConfig", file);
        if (File.Exists(programData))
            return programData;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ASUS", "DisplayWidgetCenter", "UserConfig", file);
    }

    private static IEnumerable<JsonElement> WidgetRows(string file)
    {
        var path = WidgetConfigPath(file);
        if (!File.Exists(path))
            yield break;
        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                yield break;
            foreach (var item in doc.RootElement.EnumerateArray())
                yield return item.Clone();
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private static string Decode(object? value)
    {
        if (value is not ushort[] units || units.Length == 0)
            return "";
        var chars = units.TakeWhile(unit => unit != 0).Select(unit => (char)unit).ToArray();
        return new string(chars).Trim();
    }

    private static DisplayDeviceInfo ReadActiveMonitor(string device)
    {
        var found = new List<DisplayDevice>();
        for (uint index = 0; index < 32; index++)
        {
            var data = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(device, index, ref data, 1) && !EnumDisplayDevices(device, index, ref data, 0))
                break;
            found.Add(data);
        }

        if (found.Count == 0)
            return new DisplayDeviceInfo("", "", "");
        var active = found[ActiveMonitorIndex(found.Select(item => item.StateFlags).ToList())];
        return new DisplayDeviceInfo(active.DeviceName ?? "", active.DeviceString ?? "", active.DeviceID ?? "");
    }

    private static string Slug(string text)
    {
        var chars = text.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').Take(48).ToArray();
        return chars.Length == 0 ? "display" : new string(chars);
    }

    private sealed record WmiMonitor(string Name, string Serial, string InstanceId);
    private sealed record DisplayDeviceInfo(string DeviceName, string DeviceString, string DeviceId);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint devNum, ref DisplayDevice info, uint flags);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", EntryPoint = "GetPhysicalMonitorsFromHMONITOR", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, IntPtr monitors);

    [DllImport("dxva2.dll", EntryPoint = "DestroyPhysicalMonitors")]
    private static extern bool DestroyPhysicalMonitors(uint count, IntPtr monitors);

    [DllImport("dxva2.dll")]
    private static extern bool GetMonitorBrightness(IntPtr monitor, out uint min, out uint current, out uint max);

    [DllImport("dxva2.dll")]
    private static extern bool SetMonitorBrightness(IntPtr monitor, uint value);

    [DllImport("dxva2.dll")]
    private static extern bool GetMonitorContrast(IntPtr monitor, out uint min, out uint current, out uint max);

    [DllImport("dxva2.dll")]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, out uint type, out uint current, out uint max);

    [DllImport("dxva2.dll")]
    private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect RcMonitor;
        public Rect RcWork;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }
}

using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.VoidPro;

public sealed class VoidProModule : IDeviceModule
{
    private static readonly int[] ProductIds =
    [
        0x0A14, 0x0A16, 0x0A17, 0x0A18, 0x0A1A, 0x0A1D, 0x0A1E, 0x0A1F,
        0x0A2B, 0x0A38, 0x0A4F, 0x0A50, 0x0A51, 0x0A52, 0x0A55, 0x0A56, 0x0A75,
        0x0A3D, 0x0A3E, 0x0A40, 0x0A42, 0x0A64, 0x0A69, 0x0A6B,
        0x1B1C, 0x1B23, 0x1B27, 0x1B29, 0x1B2A,
    ];

    public string ModuleId => "corsair.void-pro";
    public string DisplayName => "Corsair headset";
    public string Manufacturer => "Corsair";
    public IReadOnlyList<DeviceMatchRule> MatchRules { get; } =
    [
        new() { VendorId = 0x1B1C, ProductIds = ProductIds, Priority = 80, RequireVendorCollection = true },
        new() { VendorId = 0x1B1C, ProductNameContains = "VOID", Priority = 40, RequireVendorCollection = true },
        new() { VendorId = 0x1B1C, ProductNameContains = "HS80", Priority = 40, RequireVendorCollection = true },
        new() { VendorId = 0x1B1C, ProductNameContains = "HS70", Priority = 40, RequireVendorCollection = true },
        new() { VendorId = 0x1B1C, ProductNameContains = "HS60", Priority = 40, RequireVendorCollection = true },
        new() { VendorId = 0x1B1C, ProductNameContains = "HS55", Priority = 40, RequireVendorCollection = true },
        new() { VendorId = 0x1B1C, ProductNameContains = "Virtuoso", Priority = 40, RequireVendorCollection = true },
    ];

    public IReadOnlyList<VendorProcessName> VendorProcesses { get; } =
    [
        new() { Product = "Corsair iCUE", ImageName = "iCUE.exe", Manufacturer = "Corsair" },
        new() { Product = "Corsair iCUE", ImageName = "iCUE5.exe", Manufacturer = "Corsair" },
        new() { Product = "Corsair iCUE", ImageName = "Corsair.Service.exe", Manufacturer = "Corsair" },
        new() { Product = "Corsair iCUE", ImageName = "CueSrv.exe", Manufacturer = "Corsair" },
    ];
    public FeatureCatalog Catalog { get; } = VoidCatalog.Build();
    public DeviceLayout Layout { get; } = VoidLayout.Build();
    public ModuleCapabilities Capabilities { get; } = VoidFacts.Capabilities();

    public DeviceSnapshot EmptySnapshot(DeviceIdentity identity) => new()
    {
        Summary = string.IsNullOrWhiteSpace(identity.Product) ? "Corsair headset" : identity.Product,
        Connected = false,
    };

    public ModuleTurn Poll(ModuleContext context)
    {
        var state = Load(context.OpaqueState);
        var snapshot = EmptySnapshot(context.Identity);
        var turn = new ModuleTurn();
        foreach (var report in context.Unsolicited.Concat(context.Exchanges.Select(item => item.Response)))
            Parse(report, snapshot, state, turn);

        var statusAge = state.LastStatusMs == 0 ? long.MaxValue : Environment.TickCount64 - state.LastStatusMs;
        var statusFailed = context.Exchanges.Any(item => item.Id == "status" && !item.Success);
        var firmwareFailed = context.Exchanges.Any(item => item.Id == "firmware" && !item.Success);
        if (!state.SawStatus)
        {
            if (statusFailed)
                turn.Done = true;
            else
                turn.Requests.Add(Output("status", [0xC9, 0x64], "request status", 0x64));
        }
        else if (!state.SawFirmware)
        {
            if (firmwareFailed)
                turn.Done = true;
            else
                turn.Requests.Add(Output("firmware", [0xC9, 0x66], "request firmware", 0x66));
        }
        else if (state.Phase == "online" && !state.Docked && statusAge > 60_000 && !statusFailed)
            turn.Requests.Add(Output("status", [0xC9, 0x64], "request status", 0x64));
        else
            turn.Done = true;

        if (state.Phase is not "online" || state.Docked)
            state.LightsApplied = false;
        else if (state.SawStatus && !state.LightsApplied)
        {
            AppendProfileLights(turn, state, context.ProfileJson);
            state.LightsApplied = true;
        }

        snapshot.Firmware = state.Firmware;
        snapshot.Link = string.IsNullOrWhiteSpace(state.Link) ? "unknown" : state.Link;
        snapshot.Connected = state.Phase == "online";
        snapshot.Values["phase"] = state.Phase;
        snapshot.Values["micUp"] = state.MicUp.ToString();
        if (!string.IsNullOrEmpty(state.PressedControl))
            snapshot.HighlightControlId = state.PressedControl;
        turn.Snapshot = snapshot;
        turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
        return turn;
    }

    public ModuleTurn Apply(ModuleContext context)
    {
        var state = Load(context.OpaqueState);
        var turn = new ModuleTurn { OpaqueState = JsonSerializer.Serialize(state, HubJson.Options), Snapshot = EmptySnapshot(context.Identity) };
        if (!state.SawStatus && context.Action != "identify")
        {
            turn.Failed = true;
            turn.Error = "Writes stay off until a Void status report has been read.";
            return turn;
        }

        if (context.Action == "identify")
        {
            state.DirectReady = true;
            turn.Requests.Add(SoftwareMode());
            turn.Requests.Add(LampPairs(255, 255, 255, 255, 255, 255));
            turn.Done = true;
            turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
            return turn;
        }

        if (context.Action is "auto-shutdown" or "powerOff")
        {
            turn.Requests.Add(AutoShutdownReport(context.Identity.FeatureReportLength));
            turn.Done = true;
            turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
            return turn;
        }

        if (context.Action == "power-cut")
        {
            turn.Requests.Add(Output("power-cut", [0xCC, 0x02], "headset shutdown"));
            turn.Done = true;
            turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
            return turn;
        }

        if (context.Action == "surround")
        {
            turn.Done = true;
            turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
            return turn;
        }

        if (context.Action == "mic-mute")
        {
            AppendMic(turn, context.ProfileJson);
            turn.Done = true;
            turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
            return turn;
        }

        if (context.Action.StartsWith("light:", StringComparison.Ordinal))
        {
            AppendLight(turn, state, context.Action["light:".Length..]);
            turn.Done = true;
            turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
            return turn;
        }

        if (string.IsNullOrWhiteSpace(context.ProfileJson))
        {
            turn.Failed = true;
            turn.Error = "Profile document is missing.";
            return turn;
        }

        using var doc = JsonDocument.Parse(context.ProfileJson);
        var settings = doc.RootElement.TryGetProperty("settings", out var nested) ? nested : doc.RootElement;
        if (settings.TryGetProperty("sidetone", out var sidetone))
        {
            var ui = Math.Clamp(sidetone.GetInt32(), 0, 100);
            var level = (byte)(ui * 55 / 100);
            var feature = new byte[Math.Max(context.Identity.FeatureReportLength, 64)];
            new byte[] { 0xFF, 0x0B, 0x00, 0xFF, 0x04, 0x0E, 0xFF, 0x05, 0x01, 0x04, 0x00, (byte)(level + 200) }
                .CopyTo(feature, 0);
            turn.Requests.Add(new ProtocolRequest
            {
                Id = "sidetone",
                Kind = ReportKind.FeatureSet,
                Buffer = feature,
                Purpose = "set sidetone",
            });
        }

        if (LightCommand(settings) is { } light)
            AppendLight(turn, state, light);

        AppendMic(turn, context.ProfileJson);

        turn.Done = true;
        turn.OpaqueState = JsonSerializer.Serialize(state, HubJson.Options);
        return turn;
    }

    public static void Parse(byte[] report, DeviceSnapshot snapshot, VoidState state, ModuleTurn turn)
    {
        if (report.Length == 0 || report[0] == 0)
            return;
        var id = report[0];
        if (id == 0x64)
        {
            if (report.Length < 5)
                return;
            state.SawStatus = true;
            state.LastStatusMs = Environment.TickCount64;
            state.MicUp = (report[2] & 0x80) != 0;
            VoidReports.Apply(report, snapshot, state);
            var bits = report.Length > 1 ? report[1] : (byte)0;
            state.PressedControl = (bits & 0x80) != 0 ? "power"
                : (bits & 0x02) != 0 ? "mute"
                : (bits & 0x01) != 0 ? "volume"
                : "";
            if (!string.IsNullOrEmpty(state.PressedControl))
                snapshot.HighlightControlId = state.PressedControl;
        }
        else if (id == 0xCA && report.Length >= 3 && report[2] <= 1)
        {
            if (report[1] == 0x02)
                snapshot.Values["surround"] = report[2] == 1 ? "5.1" : "stereo";
            else if (report[1] == 0x03)
                snapshot.Values["deviceMuted"] = report[2] == 1 ? "True" : "False";
            else if (report[1] == 0x04)
                snapshot.Values["sidetoneMuted"] = report[2] == 0 ? "True" : "False";
            else if (report[1] == 0x05)
                snapshot.Values["surroundIndicator"] = report[2] == 1 ? "True" : "False";
        }
        else if (id == 0x66 && report.Length >= 5)
        {
            state.SawFirmware = true;
            state.Firmware = $"receiver {report[1]}.{report[2]} headset {report[3]}.{report[4]}";
            snapshot.Firmware = state.Firmware;
        }
    }

    private static void AppendMic(ModuleTurn turn, string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
            return;
        using var doc = JsonDocument.Parse(profileJson);
        var settings = doc.RootElement.TryGetProperty("settings", out var nested) ? nested : doc.RootElement;
        if (BoolOrMissing(settings, "muted") is not { } muted)
            return;
        // Only the mic light. The vendor mute command (CA 03) makes the headset
        // re-initialise its audio link, so apps lose the device; Windows endpoint
        // mute does the muting instead.
        turn.Requests.Add(Output("mic-led", Pad(0xCB, [0x01, 0x1E, (byte)(muted ? 0xFF : 0x00)]), muted ? "microphone light on" : "microphone light off"));
    }

    private static ProtocolRequest Output(string id, byte[] data, string purpose, byte responseId = 0) => new()
    {
        Id = id,
        Kind = ReportKind.Output,
        Buffer = data,
        ResponseLength = responseId == 0 ? 0 : 8,
        ResponseId = responseId,
        Purpose = purpose,
        TimeoutMs = 1000,
    };

    private static ProtocolRequest AutoShutdownReport(int featureLength)
    {
        var feature = new byte[Math.Max(featureLength, 64)];
        new byte[] { 0xFF, 0x08, 0x00, 0xFF, 0x04, 0x00, 0x01, 0x03, 0x70, 0x07, 0x00 }.CopyTo(feature, 0);
        return new ProtocolRequest
        {
            Id = "auto-shutdown",
            Kind = ReportKind.FeatureSet,
            Buffer = feature,
            Purpose = "auto shutdown",
        };
    }

    private static VoidState Load(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new VoidState() : JsonSerializer.Deserialize<VoidState>(json, HubJson.Options) ?? new VoidState();

    private static void AppendLight(ModuleTurn turn, VoidState state, string command)
    {
        if (string.Equals(command, "off", StringComparison.OrdinalIgnoreCase))
        {
            state.DirectReady = false;
            turn.Requests.Add(SoftwareMode());
            return;
        }

        if (string.Equals(command, "hardware", StringComparison.OrdinalIgnoreCase))
        {
            state.DirectReady = false;
            turn.Requests.Add(HardwareMode());
            return;
        }

        if (!state.DirectReady)
        {
            turn.Requests.Add(SoftwareMode());
            state.DirectReady = true;
        }

        var parts = command.Split(',');
        byte Channel(int index, byte fallback) => parts.Length > index && byte.TryParse(parts[index], out var value) ? value : fallback;
        turn.Requests.Add(LampPairs(Channel(0, 80), Channel(1, 160), Channel(2, 255), Channel(3, 80), Channel(4, 160), Channel(5, 255)));
    }

    public static ProtocolRequest SoftwareMode() => Output("lights-mode", [0xC8, 0x01, 0x00], "stop headset effect");

    public static ProtocolRequest HardwareMode() => Output("lights-mode", [0xC8, 0x00, 0x00], "headset effect");

    public static ProtocolRequest LampPairs(byte red, byte green, byte blue, byte red2, byte green2, byte blue2) =>
        Output("lights-color", Pad(0xCB, [0x06, 0x1C, red, 0x16, green, 0x17, blue, 0x1D, red2, 0x18, green2, 0x19, blue2]), "headset lamps");

    private static void AppendProfileLights(ModuleTurn turn, VoidState state, string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
            return;
        using var doc = JsonDocument.Parse(profileJson);
        var settings = doc.RootElement.TryGetProperty("settings", out var nested) ? nested : doc.RootElement;
        if (LightCommand(settings) is { } light)
            AppendLight(turn, state, light);
        else if (settings.TryGetProperty("lightPreset", out var preset) && preset.ValueKind == JsonValueKind.String)
        {
            turn.Requests.Add(SoftwareMode());
            state.DirectReady = true;
        }
    }

    private static string? LightCommand(JsonElement settings)
    {
        var preset = settings.TryGetProperty("lightPreset", out var stored) && stored.ValueKind == JsonValueKind.String ? stored.GetString() : null;
        if (string.Equals(preset, "off", StringComparison.OrdinalIgnoreCase))
            return "off";
        if (preset is "headset" or "hardware")
            return "hardware";
        if (preset is null && settings.TryGetProperty("lights", out var lights))
        {
            if (lights.ValueKind == JsonValueKind.False)
                return "off";
            if (lights.ValueKind == JsonValueKind.String && lights.GetString() is { } text && text.Equals("off", StringComparison.OrdinalIgnoreCase))
                return "off";
        }

        if (preset is not null && VoidFacts.AnimatedPresets.Contains(preset, StringComparer.OrdinalIgnoreCase))
            return null;
        if (preset is null && !settings.TryGetProperty("lights", out _))
            return null;
        byte Channel(string key, byte fallback) =>
            settings.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number)
                ? (byte)Math.Clamp(number, 0, 255)
                : fallback;
        var red = Channel("lightR", 80);
        var green = Channel("lightG", 160);
        var blue = Channel("lightB", 255);
        var second = preset is "alternate" or "offbeat";
        var red2 = second ? Channel("lightR2", 255) : red;
        var green2 = second ? Channel("lightG2", 80) : green;
        var blue2 = second ? Channel("lightB2", 20) : blue;
        return $"{red},{green},{blue},{red2},{green2},{blue2}";
    }

    private static bool? BoolOrMissing(JsonElement settings, string key)
    {
        if (!settings.TryGetProperty(key, out var element))
            return null;
        if (element.ValueKind == JsonValueKind.True)
            return true;
        if (element.ValueKind == JsonValueKind.False)
            return false;
        return null;
    }

    private static byte[] Pad(byte report, byte[] payload)
    {
        var buffer = new byte[20];
        buffer[0] = report;
        payload.CopyTo(buffer.AsSpan(1));
        return buffer;
    }

}

public static class VoidReports
{
    public static void Apply(byte[] report, DeviceSnapshot snapshot, VoidState state)
    {
        if (report.Length < 5 || report[0] != 0x64)
            return;
        var capacity = report[2] & 0x7F;
        if (capacity > 0)
            state.LastPercent = capacity;
        if (state.LastPercent > 0)
            snapshot.Values["batteryLast"] = state.LastPercent.ToString();
        var link = report[3] switch
        {
            16 => "wired",
            38 => "starting",
            49 => "lost",
            51 => "searching",
            52 => "disconnected",
            177 or 179 => "connected",
            _ => "code " + report[3],
        };
        var status = report[4] switch
        {
            0 => "unavailable",
            1 => "discharging",
            2 => "low",
            3 => "critical",
            4 => "full",
            5 => "charging",
            _ => "status " + report[4],
        };
        var charging = status is "charging" or "full" || link == "wired";
        var online = link is "connected";
        state.Docked = !online;
        state.Link = online ? link : charging ? "charging" : link;
        state.Phase = online ? "online" : link == "starting" ? "booting" : "offline";
        snapshot.Link = state.Link;
        snapshot.Connected = online;
        snapshot.Values["connectionRaw"] = report[3].ToString();
        if (!online && !charging)
        {
            snapshot.BatteryPercent = null;
            snapshot.BatteryStatus = "offline";
            return;
        }

        snapshot.BatteryPercent = capacity > 0 ? capacity : state.LastPercent > 0 ? state.LastPercent : capacity;
        snapshot.BatteryStatus = link == "wired" && status is not "full" ? "charging" : status;
    }
}

public sealed class VoidState
{
    public bool SawStatus { get; set; }
    public long LastStatusMs { get; set; }
    public bool SawFirmware { get; set; }
    public bool MicUp { get; set; }
    public bool DirectReady { get; set; }
    public bool LightsApplied { get; set; }
    public bool Docked { get; set; }
    public int LastPercent { get; set; }
    public string PressedControl { get; set; } = "";
    public string Firmware { get; set; } = "";
    public string Link { get; set; } = "";
    public string Phase { get; set; } = "unknown";
}

using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public sealed class AsusTufGpuModule : IDeviceModule
{
    private const int Automatic = -1;
    // Sleep or a driver restart puts the fans back to automatic without telling anyone.
    // The light is forgotten in the same way, so it is compared as often.
    private const int RewriteMs = 60_000;
    private const int FreshMs = 10_000;

    public string ModuleId => "asus.tuf-gpu";
    public string DisplayName => "ASUS TUF GPU";
    public string Manufacturer => "ASUS";
    public bool HasBattery => false;

    public IReadOnlyList<DeviceMatchRule> MatchRules { get; } =
    [
        new()
        {
            VendorId = 0x10DE,
            ProductIds = [0x2C02],
            ProductNameContains = "5080",
            RequireVendorCollection = false,
            Priority = 100,
        },
        new()
        {
            VendorId = 0x10DE,
            ProductNameContains = "5080",
            RequireVendorCollection = false,
            Priority = 90,
        },
        new()
        {
            VendorId = 0x10DE,
            NameContainsAll = ["TUF", "5080"],
            RequireVendorCollection = false,
            Priority = 80,
        },
    ];

    public IReadOnlyList<VendorProcessName> VendorProcesses { get; } =
    [
        GpuTweak("GPU Tweak III.exe"),
        GpuTweak("ASUSGPUFanService.exe"),
        GpuTweak("ASUSGPUFanServiceEx.exe"),
    ];

    private static VendorProcessName GpuTweak(string imageName) => new()
    {
        Product = "ASUS GPU Tweak III",
        ImageName = imageName,
        Manufacturer = "ASUS",
        Effect = "It sets the GPU fans every few seconds and overrides DeviceHub, also its protection against a hot GPU.",
    };

    public FeatureCatalog Catalog { get; } = TufGpuCatalog.Build();
    public DeviceLayout Layout { get; } = TufGpuLayout.Build();
    public ModuleCapabilities Capabilities { get; } = TufGpuFacts.Capabilities();

    public DeviceSnapshot EmptySnapshot(DeviceIdentity identity) => new()
    {
        Summary = string.IsNullOrWhiteSpace(identity.Product) ? "ASUS TUF GPU" : identity.Product,
        Connected = false,
        Link = "disconnected",
        Values = { ["writesEnabled"] = "fans" },
    };

    public ModuleTurn Poll(ModuleContext context)
    {
        var state = Load(context.OpaqueState);
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        snapshot.Link = "connected";
        var turn = new ModuleTurn { Snapshot = snapshot };
        Absorb(state, context.Exchanges);
        Publish(state, snapshot);
        NoteLight(state, turn);
        if (context.Exchanges.Any(item => item.Success && item.Response.Length > 0))
            turn.Done = true;
        else
        {
            turn.Requests.Add(GpuProtocol.Call("name.get"));
            turn.Requests.Add(GpuProtocol.Call("vbios.get"));
            turn.Requests.Add(GpuProtocol.Call("driver.get"));
            turn.Requests.Add(GpuProtocol.Call("thermal.get"));
            turn.Requests.Add(GpuProtocol.Call("tach.get"));
            turn.Requests.Add(GpuProtocol.Call("cooler.get"));
            turn.Requests.Add(GpuProtocol.Call("clocks.get"));
            turn.Requests.Add(GpuProtocol.Call("power.get"));
            if ((state.Light is null || state.LightHeld) && (state.LightReadMs == 0 || Environment.TickCount64 - state.LightReadMs > RewriteMs))
                turn.Requests.Add(GpuProtocol.Call("light.get"));
        }
        turn.OpaqueState = JsonSerializer.Serialize(state);
        return turn;
    }

    // "hold" keeps the fans at the active profile and runs after every poll, "release"
    // gives them back to the graphics card. The duty counts only once it was written.
    public ModuleTurn Apply(ModuleContext context)
    {
        var state = Load(context.OpaqueState);
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        Publish(state, snapshot);
        var turn = new ModuleTurn { Snapshot = snapshot };
        if (context.Exchanges.Any(item => item.Id == "cooler.set" && item.Success))
        {
            state.LastDuty = state.SentDuty;
            state.WrittenMs = Environment.TickCount64;
        }

        Absorb(state, context.Exchanges.Where(item => item.Id == "light.set").TakeLast(1).ToList());
        var duty = context.Action == "release" ? Automatic : TargetDuty(state, context.ProfileJson);
        if (state.LastDuty != duty || Environment.TickCount64 - state.WrittenMs > RewriteMs)
        {
            state.SentDuty = duty;
            turn.Requests.Add(duty == Automatic
                ? GpuProtocol.SetAutomatic()
                : GpuProtocol.SetCoolers(GpuProtocol.SharedFans(duty), state.Critical ? "set GPU fans to 100% (critical temperature)" : "set GPU fan duty"));
        }

        // After the fans, and not on release: the card keeps its light when DeviceHub closes.
        if (context.Action != "release" && NextLight(state, Settings(context.ProfileJson)) is { } light)
            turn.Requests.Add(GpuProtocol.Call("light.set", light, "set GPU light"));
        NoteLight(state, turn);
        turn.Done = turn.Requests.Count == 0;
        turn.OpaqueState = JsonSerializer.Serialize(state);
        return turn;
    }

    private static LightState? NextLight(State state, JsonElement settings)
    {
        if (state.Light is not { } now)
            return null;
        var wanted = GpuLight.Wanted(settings, now);
        state.LightHeld = wanted is not null;
        if (wanted is null)
        {
            wanted = state.LightBefore;
            state.LightBefore = null;
        }
        else if (wanted != now)
            state.LightBefore ??= now;

        state.LightRefused = wanted is not null && wanted != now && wanted == state.LightSent;
        if (wanted is null || wanted == now || (state.LightRefused && Environment.TickCount64 - state.LightSentMs < RewriteMs))
            return null;
        (state.LightSent, state.LightSentMs, state.LightRefused) = (wanted, Environment.TickCount64, false);
        return wanted;
    }

    private static void NoteLight(State state, ModuleTurn turn)
    {
        var status = state.LightRefused ? "The card did not take the light. DeviceHub tries again every minute."
            : state.Light is { } light ? GpuLight.Describe(light)
            : state.LightProblem;
        turn.Snapshot!.Values["gpuLightStatus"] = status;
        if (status == state.LightStatus)
            return;
        state.LightStatus = status;
        turn.DebugLines.Add("Light: " + status);
    }

    // Without a current temperature nobody would notice a hot GPU.
    private static int TargetDuty(State state, string? profileJson)
    {
        if (!state.TempIsFresh)
            return Automatic;
        state.Critical = state.TempC >= (state.Critical ? TufGpuFacts.CriticalEndC : TufGpuFacts.CriticalC);
        state.Warm = state.TempC >= (state.Warm ? TufGpuFacts.FanlessAgainC : TufGpuFacts.ZeroDbLimitC);
        if (state.Critical)
            return TufGpuFacts.FanMax;
        var duty = GpuProtocol.ResolveDuty(Settings(profileJson), state.TempC);
        if (state.Warm)
            return Math.Max(duty, TufGpuFacts.FanMin);
        // The card turns a fixed 0% into 30%. Only its automatic mode stops the fans.
        return duty == TufGpuFacts.FanOff ? Automatic : duty;
    }

    private static void Absorb(State state, List<ProtocolExchange> exchanges)
    {
        foreach (var exchange in exchanges.Where(item => item.Success && item.Response.Length > 0))
        {
            try
            {
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(exchange.Response));
                var root = doc.RootElement;
                if (root.TryGetProperty("name", out var name))
                    state.Name = name.GetString() ?? state.Name;
                if (root.TryGetProperty("vbios", out var vbios) && vbios.ValueKind == JsonValueKind.String)
                    state.Vbios = vbios.GetString() ?? state.Vbios;
                if (root.TryGetProperty("driver", out var driver) && driver.ValueKind == JsonValueKind.String)
                    state.Driver = driver.GetString() ?? state.Driver;
                if (root.TryGetProperty("sensors", out var sensors) && sensors.ValueKind == JsonValueKind.Array && sensors.GetArrayLength() > 0
                    && sensors[0].TryGetProperty("current", out var current) && HubJson.TryInt32(current, out var temp) && temp > 0)
                {
                    state.TempC = temp;
                    state.TempMs = Environment.TickCount64;
                }
                if (root.TryGetProperty("rpm", out var rpm) && HubJson.TryInt32(rpm, out var speed))
                    state.Fans = [speed + " rpm"];
                if (root.TryGetProperty("fans", out var fans) && fans.ValueKind == JsonValueKind.Array)
                    state.Fans = fans.EnumerateArray().Select(fan => fan.GetProperty("rpm").GetInt32() + " rpm (" + fan.GetProperty("level").GetInt32() + "%)").ToList();
                if (root.TryGetProperty("count", out var count) && HubJson.TryInt32(count, out var coolers))
                    state.CoolerCount = coolers;
                if (root.TryGetProperty("graphicsKhz", out var gfx) && HubJson.TryInt32(gfx, out var graphics))
                    state.GraphicsKhz = graphics;
                if (root.TryGetProperty("memoryKhz", out var mem) && HubJson.TryInt32(mem, out var memory))
                    state.MemoryKhz = memory;
                if (root.TryGetProperty("utilization", out var util) && HubJson.TryInt32(util, out var percent))
                    state.Utilization = percent;
                if (root.TryGetProperty("light", out var light) && light.Deserialize<LightReply>() is { } reply)
                {
                    (state.Light, state.LightProblem, state.LightReadMs) = (reply.Light, reply.Problem, Environment.TickCount64);
                    state.LightSeen |= reply.Light is not null;
                }
                state.SawTelemetry = true;
            }
            catch
            {
                // Keep previous telemetry when one NVAPI call fails to parse.
            }
        }
    }

    private static void Publish(State state, DeviceSnapshot snapshot)
    {
        snapshot.Firmware = LooksLikeVbios(state.Vbios) ? state.Vbios : "";
        snapshot.Values["writesEnabled"] = "fans";
        snapshot.Values["gpuName"] = string.IsNullOrWhiteSpace(state.Name) ? "" : state.Name;
        snapshot.Values["driver"] = string.IsNullOrWhiteSpace(state.Driver) ? "" : state.Driver;
        snapshot.Values["gpuTemp"] = state.TempIsFresh ? state.TempC + " °C" : "Not read yet";
        snapshot.Values["fanRpm"] = Fan(0);
        snapshot.Values["fanRpm2"] = Fan(1);
        snapshot.Values["gpuClock"] = state.SawTelemetry ? (state.GraphicsKhz / 1000) + " MHz" : "Not read yet";
        snapshot.Values["memClock"] = state.SawTelemetry ? (state.MemoryKhz / 1000) + " MHz" : "Not read yet";
        snapshot.Values["power"] = state.SawTelemetry ? state.Utilization + " %" : "Not read yet";
        snapshot.Values["coolerCount"] = state.CoolerCount.ToString();
        if (state.LightSeen)
            snapshot.Values["gpuLightReady"] = "true";
        snapshot.Link = "connected";

        string Fan(int channel) => state.Fans.Count == 0 ? "Not read yet" : state.Fans.ElementAtOrDefault(channel) ?? "Not reported";
    }

    private static bool LooksLikeVbios(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (text.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || text.Contains("RTX", StringComparison.OrdinalIgnoreCase)
            || text.Contains("TUF", StringComparison.OrdinalIgnoreCase)
            || text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            return false;
        return text.Any(char.IsDigit);
    }

    private static State Load(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new State();
        try
        {
            return JsonSerializer.Deserialize<State>(json) ?? new State();
        }
        catch
        {
            return new State();
        }
    }

    private static JsonElement Settings(string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
            return JsonDocument.Parse("{}").RootElement.Clone();
        using var doc = JsonDocument.Parse(profileJson);
        return (doc.RootElement.TryGetProperty("settings", out var settings) ? settings : doc.RootElement).Clone();
    }

    private sealed class State
    {
        public bool SawTelemetry { get; set; }
        public string Name { get; set; } = "";
        public string Vbios { get; set; } = "";
        public string Driver { get; set; } = "";
        public int? LastDuty { get; set; }
        public int? SentDuty { get; set; }
        public long WrittenMs { get; set; }
        public bool Warm { get; set; }
        public bool Critical { get; set; }
        public int TempC { get; set; }
        public long TempMs { get; set; }
        public bool TempIsFresh => TempMs > 0 && Environment.TickCount64 - TempMs < FreshMs;
        public List<string> Fans { get; set; } = [];
        public int CoolerCount { get; set; }
        public int GraphicsKhz { get; set; }
        public int MemoryKhz { get; set; }
        public int Utilization { get; set; }
        public string LightStatus { get; set; } = "";
        public string LightProblem { get; set; } = "";
        public LightState? Light { get; set; }
        // What the card showed before DeviceHub set a light.
        public LightState? LightBefore { get; set; }
        public LightState? LightSent { get; set; }
        public long LightSentMs { get; set; }
        public long LightReadMs { get; set; }
        public bool LightHeld { get; set; }
        public bool LightRefused { get; set; }
        public bool LightSeen { get; set; }
    }
}

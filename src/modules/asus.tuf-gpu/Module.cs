using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public sealed class AsusTufGpuModule : IDeviceModule
{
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
        new() { Product = "ASUS GPU Tweak III", ImageName = "GPUTweak3.exe", Manufacturer = "ASUS" },
        new() { Product = "ASUS GPU Tweak III", ImageName = "GPUTweakIII.exe", Manufacturer = "ASUS" },
        new() { Product = "ASUS GPU Tweak III", ImageName = "ASUSGPUTweakService.exe", Manufacturer = "ASUS" },
    ];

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
        }
        turn.OpaqueState = JsonSerializer.Serialize(state);
        return turn;
    }

    public ModuleTurn Apply(ModuleContext context)
    {
        var state = Load(context.OpaqueState);
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        Publish(state, snapshot);
        var settings = Settings(context.ProfileJson);
        var duty = GpuProtocol.ResolveDuty(settings, state.TempC);
        var turn = new ModuleTurn { Snapshot = snapshot, OpaqueState = JsonSerializer.Serialize(state), Done = true };
        if (state.LastDuty == duty)
            return turn;
        var request = GpuProtocol.SetCoolers(GpuProtocol.SharedFans(duty));
        turn.DebugLines.Add(Encoding.UTF8.GetString(request.Buffer));
        if (GpuProtocol.IsDenied(request.HostCall))
        {
            turn.Failed = true;
            turn.Error = "Clock and voltage writes are not enabled.";
            return turn;
        }

        state.LastDuty = duty;
        turn.OpaqueState = JsonSerializer.Serialize(state);
        turn.Requests.Add(request);
        return turn;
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
                if (root.TryGetProperty("sensors", out var sensors) && sensors.ValueKind == JsonValueKind.Array && sensors.GetArrayLength() > 0)
                    state.TempC = sensors[0].TryGetProperty("current", out var current) && HubJson.TryInt32(current, out var temp) ? temp : state.TempC;
                if (root.TryGetProperty("rpm", out var rpm) && HubJson.TryInt32(rpm, out var speed))
                    state.FanRpm = speed;
                if (root.TryGetProperty("count", out var count) && HubJson.TryInt32(count, out var coolers))
                    state.CoolerCount = coolers;
                if (root.TryGetProperty("graphicsKhz", out var gfx) && HubJson.TryInt32(gfx, out var graphics))
                    state.GraphicsKhz = graphics;
                if (root.TryGetProperty("memoryKhz", out var mem) && HubJson.TryInt32(mem, out var memory))
                    state.MemoryKhz = memory;
                if (root.TryGetProperty("utilization", out var util) && HubJson.TryInt32(util, out var percent))
                    state.Utilization = percent;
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
        snapshot.Values["gpuTemp"] = state.SawTelemetry ? state.TempC + " °C" : "Not read yet";
        snapshot.Values["fanRpm"] = state.SawTelemetry ? state.FanRpm + " rpm" : "Not read yet";
        snapshot.Values["gpuClock"] = state.SawTelemetry ? (state.GraphicsKhz / 1000) + " MHz" : "Not read yet";
        snapshot.Values["memClock"] = state.SawTelemetry ? (state.MemoryKhz / 1000) + " MHz" : "Not read yet";
        snapshot.Values["power"] = state.SawTelemetry ? state.Utilization + " %" : "Not read yet";
        snapshot.Values["coolerCount"] = state.CoolerCount.ToString();
        snapshot.Link = "connected";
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
        public int TempC { get; set; }
        public int FanRpm { get; set; }
        public int CoolerCount { get; set; }
        public int GraphicsKhz { get; set; }
        public int MemoryKhz { get; set; }
        public int Utilization { get; set; }
    }
}

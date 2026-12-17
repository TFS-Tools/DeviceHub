using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.EvgaClc;

public sealed class EvgaClcModule : IDeviceModule
{
    private const int StandardPump = 60;
    private const int GapMs = 10_000;

    public string ModuleId => "evga.clc";
    public string DisplayName => "EVGA CLC 240";
    public string Manufacturer => "EVGA";
    public bool HasBattery => false;

    public IReadOnlyList<DeviceMatchRule> MatchRules { get; } =
    [
        new() { VendorId = ClcFacts.VendorId, ProductIds = [ClcFacts.ProductId], RequireVendorCollection = false, Priority = 90 },
        new() { VendorId = ClcFacts.VendorId, ProductNameContains = "Asetek", RequireVendorCollection = false, Priority = 50 },
        new() { VendorId = ClcFacts.VendorId, ProductNameContains = "CLC", RequireVendorCollection = false, Priority = 40 },
    ];

    public IReadOnlyList<VendorProcessName> VendorProcesses { get; } =
    [
        new() { Product = "EVGA Flow Control", ImageName = "EVGA_FlowControl.exe", Manufacturer = "EVGA" },
        new() { Product = "EVGA Flow Control", ImageName = "FlowControl.exe", Manufacturer = "EVGA" },
        new() { Product = "EVGA Flow Control", ImageName = "EVGAPrecisionX.exe", Manufacturer = "EVGA", BlocksDeviceAccess = false },
    ];

    public FeatureCatalog Catalog { get; } = ClcCatalog.Build();
    public DeviceLayout Layout { get; } = ClcLayout.Build();
    public ModuleCapabilities Capabilities { get; } = ClcFacts.Capabilities();

    public DeviceSnapshot EmptySnapshot(DeviceIdentity identity) => new()
    {
        Summary = string.IsNullOrWhiteSpace(identity.Product) ? "EVGA CLC 240" : identity.Product,
        Connected = false,
        Link = "disconnected",
        Values = { ["cpuTemp"] = "not read" },
    };

    public ModuleTurn Poll(ModuleContext context)
    {
        var state = Load(context.OpaqueState);
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        snapshot.Link = "connected";
        var turn = new ModuleTurn { Snapshot = snapshot };
        foreach (var exchange in context.Exchanges.Where(item => item.Success && item.Response.Length > 0))
            ApplyStatus(state, snapshot, exchange.Response);
        if (context.Exchanges.Any(item => item.Success))
        {
            // After sleep or without power the cooler no longer knows its settings.
            if (Environment.TickCount64 - state.StatusMs > GapMs)
                state.Written = "";
            state.StatusMs = Environment.TickCount64;
        }

        if (state.SawStatus)
            Publish(state, snapshot);
        if (context.Exchanges.Any(item => item.Success && item.Response.Length > 0 && AsetekProtocol.Parse(item.Response) is not null))
            turn.Done = true;
        else
            turn.Requests.Add(Bulk("status", AsetekProtocol.StatusQuery(), "read CLC status"));

        turn.OpaqueState = JsonSerializer.Serialize(state);
        return turn;
    }

    // "hold" sends the active profile when the cooler does not have it yet and runs
    // after every poll. "release" leaves the cooler on its standard curve.
    public ModuleTurn Apply(ModuleContext context)
    {
        var state = Load(context.OpaqueState);
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        Publish(state, snapshot);
        var turn = new ModuleTurn { Snapshot = snapshot, OpaqueState = JsonSerializer.Serialize(state) };
        var settings = Settings(context.ProfileJson);
        var cooling = context.Action != "apply-light";
        var packets = !cooling ? LightingPackets(settings)
            : context.Action == "release" ? StandardPackets(settings)
            : CoolingPackets(settings);
        if (cooling)
        {
            var wanted = string.Join(",", packets.Select(Convert.ToHexString));
            if (context.Exchanges.Count > 0 && context.Exchanges.All(item => item.Success))
                state.Written = wanted;
            if (state.Written == wanted && (context.Exchanges.Count > 0 || context.Action is "hold" or "release"))
            {
                turn.Done = true;
                turn.OpaqueState = JsonSerializer.Serialize(state);
                return turn;
            }
        }

        if (AsetekProtocol.ContainsStore(packets))
        {
            turn.Failed = true;
            turn.Error = "Persist-to-device is disabled for this cooler.";
            return turn;
        }

        foreach (var packet in packets)
            turn.DebugLines.Add(Convert.ToHexString(packet));

        if (context.Action == "apply-light" && packets.Count > 0)
            turn.Requests.Add(LightingRequest(packets));
        else
        {
            foreach (var packet in packets)
                turn.Requests.Add(Bulk(RequestId(context.Action, packet), packet, Purpose(context.Action, packet)));
        }
        turn.Done = !cooling;
        turn.OpaqueState = JsonSerializer.Serialize(state);
        return turn;
    }

    public static List<byte[]> CoolingPackets(JsonElement settings)
    {
        var packets = new List<byte[]>
        {
            AsetekProtocol.PumpCommand(ReadInt(settings, "pumpDuty", StandardPump)),
            FanCommand(settings),
        };
        return packets.Where(packet => !AsetekProtocol.ContainsStore(packet)).ToList();
    }

    private static List<byte[]> StandardPackets(JsonElement settings) =>
    [
        AsetekProtocol.PumpCommand(Math.Max(StandardPump, ReadInt(settings, "pumpDuty", StandardPump))),
        AsetekProtocol.FanProfileCommand([]),
    ];

    public static List<byte[]> LightingPackets(JsonElement settings) =>
        AsetekProtocol.Lighting(
            ReadString(settings, "lightMode", "fixed"),
            (byte)ReadInt(settings, "lightR", 0),
            (byte)ReadInt(settings, "lightG", 80),
            (byte)ReadInt(settings, "lightB", 255));

    private static byte[] FanCommand(JsonElement settings)
    {
        var mode = ReadString(settings, "fanMode", HasCurve(settings) ? "curve" : "static");
        if (mode is "static" or "flat")
            return AsetekProtocol.FlatFanCommand(ReadInt(settings, "fanDuty", 40));
        return AsetekProtocol.FanProfileCommand(ReadCurve(settings));
    }

    private static void ApplyStatus(State state, DeviceSnapshot snapshot, byte[] response)
    {
        var status = AsetekProtocol.Parse(response);
        if (status is null)
            return;
        state.SawStatus = true;
        state.LiquidC = status.LiquidC;
        state.FanRpm = status.FanRpm;
        state.PumpRpm = status.PumpRpm;
        state.Firmware = status.Firmware;
        Publish(state, snapshot);
    }

    private static void Publish(State state, DeviceSnapshot snapshot)
    {
        snapshot.Firmware = state.Firmware;
        snapshot.Values["liquidTemp"] = state.LiquidC.ToString("0.0") + " °C";
        snapshot.Values["cpuTemp"] = state.CpuC is double cpu ? cpu.ToString("0.0") + " °C" : "not read";
        snapshot.Values["fanRpm"] = state.FanRpm + " rpm";
        snapshot.Values["pumpRpm"] = state.PumpRpm + " rpm";
        snapshot.Link = "connected";
    }

    private static ProtocolRequest LightingRequest(IReadOnlyList<byte[]> packets)
    {
        var request = Bulk("apply-light", packets[0], "set CLC lighting");
        request.HostCall = string.Join(",", packets.Select(Convert.ToHexString));
        if (packets.Count > 1)
            request.ExtraBuffers.AddRange(packets.Skip(1));
        return request;
    }

    private static ProtocolRequest Bulk(string id, byte[] buffer, string purpose) =>
        new()
        {
            Id = id,
            Kind = ReportKind.UsbBulk,
            Buffer = buffer,
            ResponseLength = 32,
            Purpose = purpose,
            TimeoutMs = 2000,
        };

    private static string RequestId(string action, byte[] packet)
    {
        if (packet.Length == 0)
            return action;
        return packet[0] switch
        {
            AsetekProtocol.Runtime => action + "-runtime",
            AsetekProtocol.PumpPwm => action + "-pump",
            AsetekProtocol.FanProfile => action + "-fan",
            AsetekProtocol.Effect => action + "-effect",
            _ => action,
        };
    }

    private static string Purpose(string action, byte[] packet) =>
        packet.Length > 0 && packet[0] == AsetekProtocol.PumpPwm ? "set CLC pump"
        : packet.Length > 0 && packet[0] == AsetekProtocol.FanProfile ? "set CLC fan"
        : packet.Length > 0 && packet[0] == AsetekProtocol.Effect ? "set CLC lighting effect"
        : action == "apply-light" ? "set CLC lighting"
        : "set CLC cooling";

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

    private static int ReadInt(JsonElement settings, string key, int fallback)
    {
        if (!settings.TryGetProperty(key, out var element))
            return fallback;
        return HubJson.TryInt32(element, out var number) ? number : fallback;
    }

    private static string ReadString(JsonElement settings, string key, string fallback) =>
        settings.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? fallback
            : fallback;

    public static List<(int Temp, int Duty)> ReadCurve(JsonElement settings) =>
        TryReadCurve(settings, out var points) ? AsetekProtocol.PrepareProfile(points) : AsetekProtocol.PrepareProfile([]);

    private static bool HasCurve(JsonElement settings) =>
        TryReadCurve(settings, out var points) && points.Count > 0;

    private static bool TryReadCurve(JsonElement settings, out List<(int Temp, int Duty)> points)
    {
        points = [];
        if (!settings.TryGetProperty("fanCurve", out var element))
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

    private static int ReadArrayInt(JsonElement array, int index) =>
        HubJson.TryInt32(array[index], out var number) ? number : 0;

    private sealed class State
    {
        public bool SawStatus { get; set; }
        public long StatusMs { get; set; }
        public string Written { get; set; } = "";
        public double LiquidC { get; set; }
        public double? CpuC { get; set; }
        public int FanRpm { get; set; }
        public int PumpRpm { get; set; }
        public string Firmware { get; set; } = "";
    }
}

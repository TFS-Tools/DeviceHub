using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.SystemBoard;

public sealed class SystemModule : IDeviceModule
{
    public string ModuleId => SystemFacts.ModuleId;
    public string DisplayName => "This PC";
    public string Manufacturer => "System";
    public bool HasBattery => false;

    public IReadOnlyList<DeviceMatchRule> MatchRules { get; } =
    [
        new()
        {
            VendorId = SystemFacts.VendorId,
            ProductIds = [SystemFacts.ProductId],
            ProductNameContains = "This PC",
            RequireVendorCollection = false,
            Priority = 200,
        },
    ];

    public IReadOnlyList<VendorProcessName> VendorProcesses { get; } = [];
    public FeatureCatalog Catalog { get; } = SystemCatalog.Build();
    public DeviceLayout Layout { get; } = SystemLayout.Build();
    public ModuleCapabilities Capabilities { get; } = SystemFacts.Capabilities();

    public DeviceSnapshot EmptySnapshot(DeviceIdentity identity) => new()
    {
        Summary = "This PC",
        Connected = false,
        Link = "disconnected",
    };

    public ModuleTurn Poll(ModuleContext context)
    {
        var parts = Load(context.OpaqueState);
        var order = new[] { "cpu", "memory", "cpu", "board", "cpu", "os", "cpu", "disks" };
        var cursor = parts.TryGetValue("_cursor", out var cursorText) && int.TryParse(cursorText, out var cursorValue) ? cursorValue : 0;
        var answered = context.Exchanges.FirstOrDefault(item => item.Success && item.Id.StartsWith("system.", StringComparison.Ordinal) && item.Response.Length > 0);
        if (answered is not null)
            parts[answered.Id["system.".Length..]] = Encoding.UTF8.GetString(answered.Response);
        var section = order[cursor % order.Length];
        if (context.Exchanges.Count == 0)
            parts["_cursor"] = ((cursor + 1) % order.Length).ToString();
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        snapshot.Link = "connected";
        Publish(snapshot, Merge(parts));
        var turn = new ModuleTurn
        {
            Snapshot = snapshot,
            OpaqueState = Save(parts),
            Done = context.Exchanges.Count > 0,
        };
        if (context.Exchanges.Count == 0)
        {
            turn.Requests.Add(new ProtocolRequest
            {
                Id = "system." + section,
                Kind = ReportKind.System,
                HostCall = "system." + section,
                Purpose = "system " + section,
                TimeoutMs = 4000,
            });
        }

        return turn;
    }

    private static Dictionary<string, string> Load(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string Save(Dictionary<string, string> parts) => JsonSerializer.Serialize(parts);

    private static string Merge(Dictionary<string, string> parts)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var part in parts)
            {
                if (part.Key.StartsWith('_'))
                    continue;
                try
                {
                    using var doc = JsonDocument.Parse(part.Value);
                    foreach (var property in doc.RootElement.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        property.Value.WriteTo(writer);
                    }
                }
                catch
                {
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public ModuleTurn Apply(ModuleContext context)
    {
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        snapshot.Link = "connected";
        return new ModuleTurn { Snapshot = snapshot, Done = true };
    }

    private static void Publish(DeviceSnapshot snapshot, string json)
    {
        snapshot.Values["inventory"] = json;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            snapshot.Values["cpuName"] = ReadText(root, "details", "cpu");
            snapshot.Values["boardLine"] = ReadText(root, "details", "board");
            snapshot.Values["memoryLine"] = ReadText(root, "details", "memory");
            snapshot.Values["pageFile"] = ReadText(root, "details", "pageFile");
            snapshot.Values["gpuName"] = ReadText(root, "details", "gpu");
            snapshot.Values["gpuLine"] = ReadText(root, "details", "graphics");
            snapshot.Values["osName"] = ReadText(root, "details", "os");
            snapshot.Values["osVersion"] = ReadText(root, "details", "version");
            snapshot.Values["platformLine"] = ReadText(root, "details", "platform");
        }
        catch
        {
        }
    }

    private static string? ReadName(JsonElement root, string section) =>
        root.TryGetProperty(section, out var item) && item.TryGetProperty("name", out var name)
            ? name.GetString()
            : null;

    private static string ReadText(JsonElement root, string section, string key) =>
        root.TryGetProperty(section, out var item) && item.TryGetProperty(key, out var value)
            ? value.GetString() ?? ""
            : "";

    private static string FirstRow(JsonElement root, string section, string label)
    {
        if (!root.TryGetProperty(section, out var item) || !item.TryGetProperty("groups", out var groups))
            return "";
        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("rows", out var rows))
                continue;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() >= 2
                    && string.Equals(row[0].GetString(), label, StringComparison.OrdinalIgnoreCase))
                    return row[1].GetString() ?? "";
            }
        }

        return "";
    }
}

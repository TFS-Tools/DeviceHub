using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeviceHub.ModuleSdk;

public static class HubJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static bool TryInt32(JsonElement element, out int value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt32(out value);
            case JsonValueKind.String:
                return int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            case JsonValueKind.True:
                value = 1;
                return true;
            case JsonValueKind.False:
                value = 0;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    public static bool IsTrue(JsonElement element) =>
        element.ValueKind == JsonValueKind.True
        || (element.ValueKind == JsonValueKind.String
            && bool.TryParse(element.GetString(), out var flag)
            && flag);

    public static string? ReadString(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.GetRawText(),
        };

    public static JsonElement FromDefault(string? value)
    {
        if (bool.TryParse(value, out var flag))
            return JsonSerializer.SerializeToElement(flag);
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return JsonSerializer.SerializeToElement(number);
        return JsonSerializer.SerializeToElement(value ?? "");
    }
}

public static class PipeFrames
{
    public static async Task WriteAsync(Stream stream, string json, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var length = BitConverter.GetBytes(bytes.Length);
        await stream.WriteAsync(length, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lengthBuffer = new byte[4];
        if (!await ReadExactAsync(stream, lengthBuffer, cancellationToken).ConfigureAwait(false))
            return null;

        var length = BitConverter.ToInt32(lengthBuffer);
        if (length < 0 || length > 8_000_000)
            throw new InvalidDataException("Pipe frame length is outside the allowed range.");

        var buffer = new byte[length];
        if (!await ReadExactAsync(stream, buffer, cancellationToken).ConfigureAwait(false))
            return null;

        return Encoding.UTF8.GetString(buffer);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }

        return true;
    }
}

public sealed class HubMessage
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string? ModuleId { get; set; }
    public string? Path { get; set; }
    public string? Nonce { get; set; }
    public string? EntryType { get; set; }
    public string? Error { get; set; }
    public string? DisplayName { get; set; }
    public string? Manufacturer { get; set; }
    public ModuleContext? Context { get; set; }
    public ModuleTurn? Turn { get; set; }
    public List<DeviceMatchRule>? MatchRules { get; set; }
    public List<VendorProcessName>? VendorProcesses { get; set; }
    public FeatureCatalog? Catalog { get; set; }
    public DeviceLayout? Layout { get; set; }
    public bool? HasBattery { get; set; }
    public ModuleCapabilities? Capabilities { get; set; }
}

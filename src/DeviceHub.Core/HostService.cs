using System.Text.Json;

namespace DeviceHub.Core;

// What needs administrator rights. It runs inside DeviceHub when the DeviceHub Service
// started it with those rights, and answers "not available" otherwise.
public static class HostService
{
    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeviceHub");

    public static bool IsAlive() => Elevation.IsAdmin;

    public static string ReadInventoryJson() => Elevation.IsAdmin ? SystemSensors.Inventory() : "{}";

    // "celsius unixMs", or null without administrator rights.
    public static string? ReadCpuText() => Elevation.IsAdmin ? SystemSensors.CpuText() : null;

    public static bool TrySendWheel(int delta, bool horizontal) => Elevation.IsAdmin && WheelInput.Send(delta, horizontal);

    public static bool TryCall(string call, object? args) => Invoke(call, args).Ok;

    public static bool TryRunScript(string name, string? id, out string error)
    {
        var reply = Invoke("script.run", new { name, id });
        error = reply.Error ?? "";
        return reply.Ok;
    }

    public static bool TryWriteFile(string path, string text, out string error)
    {
        var reply = Invoke("file.write", new { path, text });
        error = reply.Error ?? "";
        return reply.Ok;
    }

    public static HostReply Invoke(string call, object? args = null)
    {
        using var doc = JsonDocument.Parse(args is JsonElement element ? element.GetRawText() : JsonSerializer.Serialize(args ?? new { }));
        var root = doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement : JsonDocument.Parse("{}").RootElement;
        try
        {
            if (!Elevation.IsAdmin && !ElevatedCalls.WithoutRights(call))
                return new HostReply { Error = Elevation.Missing };
            return ElevatedCalls.Handle(call, root);
        }
        catch (Exception ex)
        {
            return new HostReply { Error = ex.Message };
        }
    }
}

public sealed class HostReply
{
    public long Seq { get; set; }
    public bool Ok { get; set; }
    public int Status { get; set; }
    public string? Error { get; set; }
    public string? Body { get; set; }
}

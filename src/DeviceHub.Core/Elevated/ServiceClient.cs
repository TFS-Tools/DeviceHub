using System.Text;
using System.Text.Json;

namespace DeviceHub.Core;

// The DeviceHub Service: it starts DeviceHub with administrator rights and gives the
// graphics card its fans back when DeviceHub ends without doing that itself.
public static class ServiceClient
{
    public const string ServiceName = "DeviceHub";

    private const string ServicePipe = "DeviceHub.Service";

    public static string PipeName { get; internal set; } = ServicePipe;

    public static bool Installed
    {
        get
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);
            return key is not null;
        }
    }

    // The folder the service starts DeviceHub from.
    public static string? Folder
    {
        get
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);
            var image = (key?.GetValue("ImagePath") as string)?.Trim().Trim('"');
            return string.IsNullOrWhiteSpace(image) ? null : Path.GetDirectoryName(image);
        }
    }

    public static bool Start(bool minimized) => Invoke("start", new { minimized }, 1000, 15000) is { Ok: true };

    public static bool Hold(int index, string? name) => Invoke("fans.hold", new { index, name }, 1000, 3000) is { Ok: true };

    public static bool Free(int index, string? name) => Invoke("fans.free", new { index, name }, 1000, 3000) is { Ok: true };

    // Null when the service did not take the connection in time.
    public static HostReply? Invoke(string call, object? args, int connectMs, int replyMs)
    {
        // Waiting for a pipe that nobody will open would slow every fan write.
        if (PipeName == ServicePipe && !Installed)
            return null;
        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.InOut);
            client.Connect(connectMs);
            var payload = new Dictionary<string, object?> { ["call"] = call };
            if (args is not null)
            {
                using var extra = JsonDocument.Parse(JsonSerializer.Serialize(args));
                foreach (var property in extra.RootElement.EnumerateObject())
                    payload[property.Name] = property.Value.Clone();
            }

            client.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n"));
            client.Flush();
            using var reader = new StreamReader(client, Encoding.UTF8);
            var read = reader.ReadLineAsync();
            if (!read.Wait(replyMs) || string.IsNullOrWhiteSpace(read.Result))
                return new HostReply { Error = "The DeviceHub Service did not answer." };
            return JsonSerializer.Deserialize<HostReply>(read.Result) ?? new HostReply { Error = "Empty reply." };
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

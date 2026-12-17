using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DeviceHub.Core;

// Empty elevated process. Device code is loaded into it only for modules the
// main app has already installed.
public static class CodeShellClient
{
    public const string PipeName = "DeviceHub.CodeShell";
    public const string ProcessName = "DeviceHub.CodeShell";

    private const int ReloadPauseMs = 30_000;

    private sealed record Worker(string Id, string Path, string Type);

    private static readonly ConcurrentDictionary<string, Worker> Workers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ReloadGate = new();
    private static long _nextReload;

    public static void Ensure()
    {
        if (Ping())
            return;
        HostService.Invoke("codeshell.start");
        if (WaitForPing(4000))
            return;
        StartElevated();
        WaitForPing(8000);
    }

    public static bool Has(string moduleId) => Workers.ContainsKey(moduleId);

    public static void Stop()
    {
        Workers.Clear();
        Send("stop", null, 1000);
    }

    public static bool Load(string moduleId, string assemblyPath, string typeName)
    {
        Ensure();
        var reply = Send("load", new { path = assemblyPath, type = typeName }, 15000);
        if (reply is not { Ok: true, Body: { Length: > 0 } id })
        {
            Serilog.Log.Warning("Code shell did not load {Module}: {Error}", moduleId, reply?.Error ?? "no reply");
            return false;
        }

        Workers[moduleId] = new Worker(id, assemblyPath, typeName);
        Serilog.Log.Information("Code shell loaded {Worker} for {Module}", id, moduleId);
        return true;
    }

    public static JsonElement? Call(string moduleId, string body, int timeoutMs)
    {
        if (!Workers.TryGetValue(moduleId, out var worker))
            return null;
        var reply = Send("call", new { id = worker.Id, body }, timeoutMs);
        if (WorkerIsGone(reply) && Reload(moduleId, worker))
            reply = Send("call", new { id = worker.Id, body }, timeoutMs);
        if (reply is not { Ok: true, Body: { } text } || string.IsNullOrWhiteSpace(text))
            return null;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    // A code shell that was started again is empty, and one that ended does not answer.
    private static bool WorkerIsGone(Reply? reply) =>
        reply is null || reply.Error?.Contains("not loaded", StringComparison.OrdinalIgnoreCase) == true;

    private static bool Reload(string moduleId, Worker worker)
    {
        lock (ReloadGate)
        {
            if (Environment.TickCount64 < _nextReload)
                return false;
            _nextReload = Environment.TickCount64 + ReloadPauseMs;
            Serilog.Log.Warning("Code shell lost {Module}, loading it again", moduleId);
            return Load(moduleId, worker.Path, worker.Type);
        }
    }

    private static bool Ping() => Send("ping", null, 400) is { Ok: true };

    private static bool WaitForPing(int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            if (Ping())
                return true;
            Thread.Sleep(150);
        }

        return false;
    }

    private static void StartElevated()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, ProcessName + ".exe");
        if (!File.Exists(exe) || Process.GetProcessesByName(ProcessName).Length > 0)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Elevated code shell was not started");
        }
    }

    private static Reply? Send(string call, object? args, int timeoutMs)
    {
        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.InOut);
            client.Connect(Math.Min(timeoutMs, 2000));
                var payload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["call"] = call });
                if (args is not null)
                {
                    using var extra = JsonDocument.Parse(JsonSerializer.Serialize(args));
                    using var buffer = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(buffer))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("call", call);
                        foreach (var property in extra.RootElement.EnumerateObject())
                        {
                            writer.WritePropertyName(property.Name);
                            property.Value.WriteTo(writer);
                        }

                        writer.WriteEndObject();
                    }

                    payload = Encoding.UTF8.GetString(buffer.ToArray());
                }

                client.Write(Encoding.UTF8.GetBytes(payload + "\n"));
                client.Flush();
                using var reader = new StreamReader(client, Encoding.UTF8);
                var read = reader.ReadLineAsync();
                if (!read.Wait(timeoutMs) || string.IsNullOrWhiteSpace(read.Result))
                    return new Reply { Error = "Code shell did not answer." };
                return JsonSerializer.Deserialize<Reply>(read.Result);
            }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed class Reply
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public string? Body { get; set; }
    }
}

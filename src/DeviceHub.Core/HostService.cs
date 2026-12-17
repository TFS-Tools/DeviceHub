using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DeviceHub.Core;

public static class HostService
{
    public const string ProcessName = "DeviceHub.SystemHost";
    public const string MutexName = @"Global\DeviceHub.SystemHost";

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeviceHub");

    // Every start asks the user for permission, so a helper that keeps dying is not
    // started again and again.
    private const int MaxStarts = 3;
    private const int StartPauseMs = 60_000;
    private static readonly object StartGate = new();
    private static int _starts;
    private static long _nextStart;

    public static void EnsureRunning()
    {
        if (IsAlive())
            return;
        var name = Process.GetCurrentProcess().ProcessName;
        if (name.Equals(ProcessName, StringComparison.OrdinalIgnoreCase)
            || name.Equals("DeviceHub.ModuleHost", StringComparison.OrdinalIgnoreCase))
            return;
        var exe = ResolveExe();
        if (exe is null)
            return;
        lock (StartGate)
        {
            if (_starts >= MaxStarts || Environment.TickCount64 < _nextStart)
                return;
            _starts++;
            _nextStart = Environment.TickCount64 + StartPauseMs;
        }

        try
        {
            Directory.CreateDirectory(Folder);
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            });
            Serilog.Log.Information("Elevated SystemHost started (attempt {Attempt})", _starts);
        }
        catch (Exception ex)
        {
            if (ex is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 })
                _starts = MaxStarts;
            Serilog.Log.Warning(ex, "Elevated SystemHost was not started");
        }
    }

    // When the helper last did something.
    public static long LastUse => Interlocked.Read(ref _lastUse);
    private static long _lastUse;

    // It refuses while it watches the graphics card's fans.
    public static void Stop()
    {
        if (Send(Merge(0, "stop", null), 300, 1000) is not { Ok: true })
            return;
        lock (StartGate)
            (_starts, _nextStart) = (0, 0);
        Serilog.Log.Information("No module needs the elevated helper. It was stopped.");
    }

    public static bool IsAlive()
    {
        var found = Process.GetProcessesByName(ProcessName);
        foreach (var process in found)
            process.Dispose();
        return found.Length > 0;
    }

    public static string ReadInventoryJson()
    {
        EnsureRunning();
        return TryPipe(Merge(0, "system.get", null), 2000) is { Ok: true, Body: { Length: > 0 } body } ? body : "{}";
    }

    // "celsius unixMs" from the host, or null when no host answers.
    public static string? ReadCpuText() =>
        TryPipe(Merge(0, "cpu.temp", null), 1000) is { Ok: true } reply ? reply.Body : null;

    public static string PipeName { get; internal set; } = "DeviceHub.SystemHost";
    private static long _pipeMissingUntil;

    // For readings and the wheel, which come again in a moment: while no host is
    // listening they give up at once instead of waiting on the pipe every time.
    private static HostReply? TryPipe(string payload, int replyTimeoutMs)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref _pipeMissingUntil))
            return null;
        var reply = Send(payload, 300, replyTimeoutMs);
        if (reply is null)
            Interlocked.Exchange(ref _pipeMissingUntil, Environment.TickCount64 + 1000);
        return reply;
    }

    // Null when no host took the connection in time.
    private static HostReply? Send(string payload, int connectMs, int replyTimeoutMs)
    {
        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.InOut);
            client.Connect(connectMs);
            Interlocked.Exchange(ref _lastUse, Environment.TickCount64);
            client.Write(Encoding.UTF8.GetBytes(payload + "\n"));
            client.Flush();
            using var reader = new StreamReader(client, Encoding.UTF8);
            var read = reader.ReadLineAsync();
            if (!read.Wait(replyTimeoutMs) || string.IsNullOrWhiteSpace(read.Result))
                return new HostReply { Error = "SystemHost did not answer." };
            return JsonSerializer.Deserialize<HostReply>(read.Result) ?? new HostReply { Error = "Empty host reply." };
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Only the wheel is forwarded: scrolling an elevated window is harmless, while
    // keys or clicks from the host could drive an admin console.
    public static bool TrySendWheel(int delta, bool horizontal) =>
        TryPipe(Merge(0, "input.wheel", new { delta, horizontal }), 500) is { Ok: true };

    public static bool TryCall(string call, object? args) => TryPipe(Merge(0, call, args), 1000) is { Ok: true };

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
        EnsureRunning();
        var seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return Send(Merge(seq, call, args), 3000, 35000)
            ?? new HostReply { Seq = seq, Error = "SystemHost is not running." };
    }

    private static string Merge(long seq, string call, object? args)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", seq);
            writer.WriteString("call", call);
            if (args is JsonElement element && element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("seq") || property.NameEquals("call"))
                        continue;
                    writer.WritePropertyName(property.Name);
                    property.Value.WriteTo(writer);
                }
            }
            else if (args is not null)
            {
                using var extra = JsonDocument.Parse(JsonSerializer.Serialize(args));
                foreach (var property in extra.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("seq") || property.NameEquals("call"))
                        continue;
                    writer.WritePropertyName(property.Name);
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string? ResolveExe()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, ProcessName + ".exe");
        if (File.Exists(beside))
            return beside;
        var legacy = Path.Combine(AppContext.BaseDirectory, "DeviceHub.CpuHost.exe");
        return File.Exists(legacy) ? legacy : null;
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

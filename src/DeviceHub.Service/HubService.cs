using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;

namespace DeviceHub.Service;

// Runs as LocalSystem. It starts DeviceHub with the administrator rights of the signed-in
// user when DeviceHub asks, starts it again after a crash, and gives the graphics card its
// fans back when DeviceHub ends while it holds them.
public sealed class HubService : ServiceBase
{
    public const string PipeName = "DeviceHub.Service";

    private static readonly string Folder = AppContext.BaseDirectory;
    private readonly FanGuard _fans = new((index, name) => GpuFans.Apply(true, 0, index, name));
    private readonly KeepAlive _keepAlive = new();
    private readonly object _gate = new();
    private readonly Dictionary<int, (Watched Process, int Session, bool Minimized)> _started = [];
    private volatile bool _stopping;

    public HubService()
    {
        ServiceName = "DeviceHub";
        CanStop = true;
    }

    protected override void OnStart(string[] args) => Begin();

    protected override void OnStop() => End();

    public void Begin()
    {
        for (var i = 0; i < 4; i++)
            new Thread(Serve) { IsBackground = true, Name = "DeviceHub Service pipe " + i }.Start();
        new Thread(Watch) { IsBackground = true, Name = "DeviceHub Service watch" }.Start();
    }

    public void End()
    {
        _stopping = true;
        _fans.Check();
    }

    private void Watch()
    {
        while (!_stopping)
        {
            try
            {
                _fans.Check();
                Restart();
            }
            catch (Exception ex)
            {
                Note("Watch failed: " + ex.Message);
            }

            Thread.Sleep(1000);
        }
    }

    private void Restart()
    {
        var ended = new List<(int Code, int Session)>();
        lock (_gate)
        {
            foreach (var (id, item) in _started.ToList())
            {
                if (!item.Process.Ended(out var exitCode))
                    continue;
                _started.Remove(id);
                item.Process.Dispose();
                ended.Add((exitCode, item.Session));
            }
        }

        foreach (var (code, session) in ended)
        {
            if (!_stopping && _keepAlive.Restart(code, Environment.TickCount64))
            {
                Note("DeviceHub ended with " + code + ". It is started again.");
                Start(session, minimized: true);
            }
        }
    }

    private void Serve()
    {
        while (!_stopping)
        {
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                using var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, security);
                pipe.WaitForConnection();
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
                var client = Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id) ? (int)id : 0;
                var reply = Answer(reader.ReadLine(), client);
                pipe.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + "\n"));
                pipe.Flush();
                pipe.WaitForPipeDrain();
            }
            catch
            {
                Thread.Sleep(200);
            }
        }
    }

    private Reply Answer(string? line, int client)
    {
        try
        {
            if (!Callers.IsDeviceHub(Native.Image(client), Folder))
                return new Reply { Error = "The DeviceHub Service answers only DeviceHub from " + Folder + "." };
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(line) ? "{}" : line);
            var root = doc.RootElement;
            var call = root.TryGetProperty("call", out var callEl) ? callEl.GetString() ?? "" : "";
            var index = root.TryGetProperty("index", out var indexEl) && indexEl.TryGetInt32(out var number) ? number : 0;
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            switch (call)
            {
                case "ping":
                    return Ok("pong");
                case "start":
                    var minimized = root.TryGetProperty("minimized", out var minEl) && minEl.ValueKind == JsonValueKind.True;
                    return Native.ProcessIdToSessionId((uint)client, out var session) && Start((int)session, minimized)
                        ? Ok("started")
                        : new Reply { Error = "DeviceHub was not started with administrator rights." };
                case "fans.hold":
                    return _fans.Write(false, index, name, client, () => 0) == 0 ? Ok("held") : new Reply { Error = "DeviceHub is not running." };
                case "fans.free":
                    _fans.Write(true, index, name, client, () => 0);
                    return Ok("free");
                default:
                    return new Reply { Error = "The DeviceHub Service does not provide '" + call + "'." };
            }
        }
        catch (Exception ex)
        {
            return new Reply { Error = ex.Message };
        }
    }

    private bool Start(int session, bool minimized)
    {
        var app = Path.Combine(Folder, Callers.AppName);
        var process = Launcher.Elevated(session, app, Callers.Arguments(minimized), Folder, out var error);
        if (process is null)
        {
            Note("DeviceHub was not started in session " + session + ": " + error);
            return false;
        }

        lock (_gate)
            _started[process.Id] = (process, session, minimized);
        return true;
    }

    private static void Note(string text)
    {
        try { EventLog.WriteEntry("DeviceHub", text, EventLogEntryType.Warning); } catch { }
    }

    private static Reply Ok(string body) => new() { Ok = true, Body = body };

    private sealed class Reply
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public string? Body { get; set; }
    }
}

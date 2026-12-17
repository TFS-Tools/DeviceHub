using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.CodeShell;

internal static class Program
{
    // DeviceHub's signing key. The same one checks packages in the main app.
    private static readonly byte[] SigningKey = Convert.FromBase64String("/UgfKMFNQOUVwby9hxMbK9RSLFKpDUI/Iw0WdvBrN/Y=");

    private static readonly ConcurrentDictionary<string, ICodeShellWorker> Workers = new(StringComparer.OrdinalIgnoreCase);
    private static volatile bool _stop;

    private static int Main()
    {
        using var mutex = new Mutex(true, @"Global\DeviceHub.CodeShell", out var created);
        if (!created)
            return 0;
        for (var i = 0; i < 4; i++)
            new Thread(Serve) { IsBackground = true, Name = "CodeShell pipe " + i }.Start();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static void Serve()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        while (true)
        {
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
                using var pipe = NamedPipeServerStreamAcl.Create(
                    "DeviceHub.CodeShell", PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, security);
                pipe.WaitForConnection();
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
                var reply = Answer(reader.ReadLine());
                pipe.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + "\n"));
                pipe.Flush();
                pipe.WaitForPipeDrain();
                if (_stop)
                    Environment.Exit(0);
            }
            catch
            {
                Thread.Sleep(200);
            }
        }
    }

    private static Reply Answer(string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            var call = root.TryGetProperty("call", out var callEl) ? callEl.GetString() ?? "" : "";
            if (call.Equals("ping", StringComparison.OrdinalIgnoreCase))
                return Ok("pong");
            if (call.Equals("caps", StringComparison.OrdinalIgnoreCase))
                return Ok(JsonSerializer.Serialize(new { workers = Workers.Keys.ToArray() }));
            if (call.Equals("stop", StringComparison.OrdinalIgnoreCase))
            {
                _stop = true;
                return Ok("ok");
            }
            if (call.Equals("load", StringComparison.OrdinalIgnoreCase))
                return Load(root);
            if (call.Equals("call", StringComparison.OrdinalIgnoreCase))
                return Call(root);
            return new Reply { Error = "Code shell does not provide '" + call + "'." };
        }
        catch (Exception ex)
        {
            return new Reply { Error = ex.Message };
        }
    }

    private static Reply Load(JsonElement root)
    {
        var path = root.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
        var typeName = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(typeName))
            return new Reply { Error = "load needs path and type." };
        var full = Path.GetFullPath(path);
        if (Open(full) is not { } assembly)
            return new Reply { Error = "That module is not installed or not signed by DeviceHub." };
        var type = assembly.GetType(typeName, throwOnError: false);
        if (type is null || !typeof(ICodeShellWorker).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null)
            return new Reply { Error = "That module has no code-shell worker." };
        var worker = (ICodeShellWorker)Activator.CreateInstance(type)!;
        Workers[worker.Id] = worker;
        return Ok(worker.Id);
    }

    private static Reply Call(JsonElement root)
    {
        var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(id) || !Workers.TryGetValue(id, out var worker))
            return new Reply { Error = "That module is not loaded in the code shell." };
        return Ok(worker.Handle(body));
    }

    private static Assembly? Open(string full)
    {
        if (!File.Exists(full))
            return null;
        if (Inside(full, Path.Combine(AppContext.BaseDirectory, "modules")))
            return Assembly.LoadFrom(full);
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceHub", "modules");
        return Inside(full, installed) && PackageTrust.Read(full, SigningKey) is { } bytes ? Assembly.Load(bytes) : null;
    }

    private static bool Inside(string full, string folder) =>
        full.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static Reply Ok(string body) => new() { Ok = true, Body = body };

    private sealed class Reply
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public string? Body { get; set; }
    }
}

using System.Collections.Concurrent;
using System.Text.Json;

namespace DeviceHub.Core;

// Background code of a module (ICodeShellWorker). It runs in DeviceHub for the modules that
// are on. A module from the user's folder needs DeviceHub's own signature for it.
public static class ShellWorkers
{
    private static readonly ConcurrentDictionary<string, ICodeShellWorker> Workers = new(StringComparer.OrdinalIgnoreCase);

    public static bool Has(string moduleId) => Workers.ContainsKey(moduleId);

    public static bool Load(string moduleId, string assemblyPath, string typeName)
    {
        try
        {
            var full = Path.GetFullPath(assemblyPath);
            var local = Inside(full, Path.Combine(AppContext.BaseDirectory, "modules"));
            var installed = Inside(full, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceHub", "modules"))
                && PackageTrust.Read(full, FirstPartyKey.PublicKey) is not null;
            if (!local && !installed)
            {
                Serilog.Log.Warning("{Module} has no background code from DeviceHub: it is not installed or not signed by DeviceHub.", moduleId);
                return false;
            }

            var type = ModuleAssemblies.Get(full).GetType(typeName, throwOnError: false);
            if (type is null || !typeof(ICodeShellWorker).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null)
                return false;
            Workers[moduleId] = (ICodeShellWorker)Activator.CreateInstance(type)!;
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "The background code of {Module} was not loaded", moduleId);
            return false;
        }
    }

    public static void Drop(string moduleId) => Workers.TryRemove(moduleId, out _);

    public static JsonElement? Call(string moduleId, string body, int timeoutMs)
    {
        if (!Workers.TryGetValue(moduleId, out var worker))
            return null;
        try
        {
            var work = Task.Run(() => worker.Handle(body));
            if (!work.Wait(timeoutMs) || string.IsNullOrWhiteSpace(work.Result))
                return null;
            using var doc = JsonDocument.Parse(work.Result);
            return doc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "The background code of {Module} failed", moduleId);
            return null;
        }
    }

    private static bool Inside(string full, string folder) =>
        full.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}

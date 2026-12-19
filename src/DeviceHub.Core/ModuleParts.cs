using System.Collections.Concurrent;
using System.Reflection;

namespace DeviceHub.Core;

// The parts of a module that run inside DeviceHub: its page descriptions, its device
// driver and its pictures. Nothing is loaded for a module that is not installed.
public static class ModuleParts
{
    private static readonly ConcurrentDictionary<string, Lazy<object?>> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ModuleSurface? Surface(LoadedModule module) => Part<ModuleSurface>(module);
    public static ModuleDriver? Driver(LoadedModule module) => Part<ModuleDriver>(module);
    public static ModuleImport? Import(LoadedModule module) => Part<ModuleImport>(module);

    public static Stream? Picture(LoadedModule module, string name)
    {
        try
        {
            return ModuleAssemblies.Get(module.AssemblyPath).GetManifestResourceStream(name);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static T? Part<T>(LoadedModule module) where T : class =>
        Cache.GetOrAdd(typeof(T).Name + " " + module.ModuleId, _ => new Lazy<object?>(() => Create<T>(module))).Value as T;

    private static T? Create<T>(LoadedModule module) where T : class
    {
        try
        {
            Type?[] types;
            try
            {
                types = ModuleAssemblies.Get(module.AssemblyPath).GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }

            var type = types.FirstOrDefault(item => item is { IsClass: true, IsAbstract: false } && typeof(T).IsAssignableFrom(item));
            return type is null ? null : Activator.CreateInstance(type) as T;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "{Part} was not loaded for {Module}", typeof(T).Name, module.ModuleId);
            return null;
        }
    }
}

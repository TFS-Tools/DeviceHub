using System.Reflection;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

public static class ModuleSurfaces
{
    private static readonly Dictionary<string, ModuleSurface?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ModuleSurface? For(LoadedModule module)
    {
        if (Cache.TryGetValue(module.ModuleId, out var cached))
            return cached;

        ModuleSurface? surface = null;
        try
        {
            var assembly = Assembly.LoadFrom(module.AssemblyPath);
            var type = assembly.GetTypes().FirstOrDefault(item =>
                item.IsClass && !item.IsAbstract && typeof(ModuleSurface).IsAssignableFrom(item));
            if (type is not null)
                surface = Activator.CreateInstance(type) as ModuleSurface;
        }
        catch (ReflectionTypeLoadException ex)
        {
            var type = ex.Types.FirstOrDefault(item =>
                item is { IsClass: true, IsAbstract: false } && typeof(ModuleSurface).IsAssignableFrom(item));
            if (type is not null)
                surface = Activator.CreateInstance(type) as ModuleSurface;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Module surface was not loaded for {Module}", module.ModuleId);
        }

        Cache[module.ModuleId] = surface;
        return surface;
    }
}

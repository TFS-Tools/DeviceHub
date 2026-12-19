using System.Reflection;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

public sealed class LoadedModule
{
    public required string ModuleId { get; init; }
    public required string DisplayName { get; init; }
    public required string Manufacturer { get; init; }
    public required string AssemblyPath { get; init; }
    public required IReadOnlyList<DeviceMatchRule> MatchRules { get; init; }
    public required IReadOnlyList<VendorProcessName> VendorProcesses { get; init; }
    public required FeatureCatalog Catalog { get; init; }
    public required DeviceLayout Layout { get; init; }
    public bool HasBattery { get; init; } = true;
    public ModuleCapabilities Capabilities { get; init; } = new();
    public string SignatureStatus { get; init; } = "exclusive";
}

// Loads the modules into DeviceHub and runs their turns one at a time. A module gets its
// own copy of the context, and a module that throws only fails its own turn.
public sealed class ModuleSupervisor : IAsyncDisposable
{
    private readonly SemaphoreSlim _call = new(1, 1);
    private readonly Dictionary<string, IDeviceModule> _instances = new(StringComparer.OrdinalIgnoreCase);

    public List<LoadedModule> Modules { get; } = [];
    public string? HostError { get; private set; }

    private static string InstalledFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceHub", "modules");

    // With administrator rights a module from the user's folder would get them too. Then
    // only DeviceHub's own signature counts, as it did in the old elevated code shell.
    public static (IReadOnlyList<string> Keys, bool DeveloperMode) Trust(SecuritySettings security, bool admin) =>
        admin ? ([Convert.ToBase64String(FirstPartyKey.PublicKey)], false) : (security.Keys(), security.DeveloperMode);

    public Task StartAsync(SecuritySettings trust, CancellationToken cancellationToken)
    {
        foreach (var path in ModulePathPolicy.LocalModulePaths())
            LoadLocal(path);
        var (keys, developer) = Trust(trust, Elevation.IsAdmin);
        if (Directory.Exists(InstalledFolder))
        {
            foreach (var package in Directory.EnumerateFiles(InstalledFolder, "*.dll.dhub", SearchOption.AllDirectories))
            {
                if (PackageVerifier.TryVerify(package, keys, developer, out var reason) is not { } verified)
                {
                    Serilog.Log.Warning("Installed module {Path} was skipped: {Reason}", package, reason);
                    continue;
                }

                var dll = package[..^".dhub".Length];
                if (!File.Exists(dll) || !File.ReadAllBytes(dll).AsSpan().SequenceEqual(verified.Assembly))
                    File.WriteAllBytes(dll, verified.Assembly);
                LoadVerified(dll, verified);
            }
        }

        Serilog.Log.Information("{Count} modules loaded.", Modules.Count);
        return Task.CompletedTask;
    }

    public async Task<LoadedModule?> InstallPackageAsync(string packagePath, IEnumerable<string> trustedKeys, bool developerMode, CancellationToken cancellationToken)
    {
        var (keys, developer) = Elevation.IsAdmin ? Trust(new SecuritySettings(), true) : (trustedKeys.ToList(), developerMode);
        var verified = PackageVerifier.TryVerify(packagePath, keys, developer, out var reason);
        if (verified is null)
        {
            Serilog.Log.Warning("Rejected module package {Path}: {Reason}", packagePath, reason);
            return null;
        }

        var root = Path.Combine(InstalledFolder, verified.Manifest.ModuleId);
        Directory.CreateDirectory(root);
        var dllPath = Path.Combine(root, verified.Manifest.AssemblyFile);
        await File.WriteAllBytesAsync(dllPath, verified.Assembly, cancellationToken).ConfigureAwait(false);
        // Checked again at every start, before the module is loaded.
        File.Copy(packagePath, dllPath + ".dhub", overwrite: true);
        File.WriteAllText(Path.Combine(root, "manifest.json"), HubJson.Serialize(verified.Manifest));
        return LoadVerified(dllPath, verified);
    }

    public Task<ModuleTurn?> PollAsync(string moduleId, ModuleContext context, CancellationToken cancellationToken) =>
        CallAsync(moduleId, context, poll: true, cancellationToken);

    public Task<ModuleTurn?> ApplyAsync(string moduleId, ModuleContext context, CancellationToken cancellationToken) =>
        CallAsync(moduleId, context, poll: false, cancellationToken);

    // For modules that are not in a file, such as the ones in the tests.
    public LoadedModule Add(IDeviceModule module, string path, string signatureStatus)
    {
        var loaded = new LoadedModule
        {
            ModuleId = module.ModuleId,
            DisplayName = module.DisplayName,
            Manufacturer = module.Manufacturer,
            AssemblyPath = path,
            MatchRules = module.MatchRules.ToList(),
            VendorProcesses = module.VendorProcesses.ToList(),
            Catalog = Copy(module.Catalog) ?? new FeatureCatalog(),
            Layout = Copy(module.Layout) ?? new DeviceLayout(),
            HasBattery = module.HasBattery,
            Capabilities = Copy(module.Capabilities) ?? new ModuleCapabilities(),
            SignatureStatus = signatureStatus,
        };
        lock (_instances)
        {
            _instances[module.ModuleId] = module;
            Modules.RemoveAll(item => item.ModuleId.Equals(module.ModuleId, StringComparison.OrdinalIgnoreCase));
            Modules.Add(loaded);
        }

        return loaded;
    }

    private async Task<ModuleTurn?> CallAsync(string moduleId, ModuleContext context, bool poll, CancellationToken cancellationToken)
    {
        IDeviceModule? module;
        lock (_instances)
            _instances.TryGetValue(moduleId, out module);
        if (module is null)
            return new ModuleTurn { Failed = true, Error = "Module is not loaded." };

        // Never stopped between a call and its turn: on exit that turn gives the mouse its
        // buttons back.
        await _call.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var copy = Copy(context) ?? new ModuleContext();
            var turn = await Task.Run(() => poll ? module.Poll(copy) : module.Apply(copy), CancellationToken.None).ConfigureAwait(false);
            return Copy(turn);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Module {Module} failed its turn", moduleId);
            return new ModuleTurn { Failed = true, Error = ex.Message };
        }
        finally
        {
            _call.Release();
        }
    }

    private LoadedModule? LoadLocal(string path)
    {
        if (!ModulePathPolicy.IsLoadAllowed(path, packageVerified: false))
        {
            Serilog.Log.Warning("Refused to load module path {Path}", path);
            return null;
        }

        try
        {
            return Create(ModuleAssemblies.Remember(path, Assembly.LoadFrom(path)), path, "exclusive");
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Module load failed for {Path}", path);
            return null;
        }
    }

    // The checked bytes are loaded, not the file: it could change in between.
    private LoadedModule? LoadVerified(string path, VerifiedPackage verified)
    {
        if (!ModulePathPolicy.IsLoadAllowed(path, packageVerified: true))
        {
            Serilog.Log.Warning("Refused to load module path {Path}", path);
            return null;
        }

        try
        {
            return Create(ModuleAssemblies.Remember(path, Assembly.Load(verified.Assembly)), path, verified.SignatureTrusted ? "signed" : "developer");
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Module load failed for {Path}", path);
            return null;
        }
    }

    private LoadedModule? Create(Assembly assembly, string path, string status)
    {
        var type = assembly.GetTypes().FirstOrDefault(candidate =>
            typeof(IDeviceModule).IsAssignableFrom(candidate) && !candidate.IsAbstract && candidate.GetConstructor(Type.EmptyTypes) is not null);
        if (type is null)
            return null;
        var loaded = Add((IDeviceModule)Activator.CreateInstance(type)!, path, status);
        Serilog.Log.Information("Loaded module {Module} from {Path} ({Status})", loaded.ModuleId, path, status);
        return loaded;
    }

    private static T? Copy<T>(T? value) where T : class =>
        value is null ? null : HubJson.Deserialize<T>(HubJson.Serialize(value));

    public ValueTask DisposeAsync()
    {
        _call.Dispose();
        return ValueTask.CompletedTask;
    }
}

// Each module file is loaded once. Its parts in DeviceHub use the same copy.
public static class ModuleAssemblies
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Assembly> Loaded = new(StringComparer.OrdinalIgnoreCase);

    public static Assembly Remember(string path, Assembly assembly) => Loaded.GetOrAdd(Path.GetFullPath(path), assembly);

    public static Assembly Get(string path) =>
        Loaded.TryGetValue(Path.GetFullPath(path), out var assembly) ? assembly : Assembly.LoadFrom(path);
}

public static class ModuleDiscovery
{
    public static LoadedModule? Match(IEnumerable<LoadedModule> modules, PhysicalHidDevice device, bool includeHidden = false)
    {
        LoadedModule? best = null;
        var bestPriority = int.MinValue;
        foreach (var module in modules)
        {
            if (!includeHidden && module.IsVirtual(device))
                return null;
            foreach (var rule in module.MatchRules)
            {
                if (!RuleMatches(rule, device))
                    continue;
                if (rule.Priority > bestPriority)
                {
                    best = module;
                    bestPriority = rule.Priority;
                }
            }
        }

        return best;
    }

    public static bool RuleMatches(DeviceMatchRule rule, PhysicalHidDevice device)
    {
        if (rule.VendorId != 0 && rule.VendorId != device.VendorId)
            return false;
        if (rule.MatchKeyboardUsage)
        {
            if (!device.Collections.Any(collection => collection.UsagePage == 0x0001 && collection.Usage is 0x0006 or 0x0007))
                return false;
        }

        if (rule.ProductIds.Length > 0 && !rule.ProductIds.Contains(device.ProductId))
        {
            var name = device.Product ?? "";
            if (string.IsNullOrWhiteSpace(rule.ProductNameContains) || name.Contains(rule.ProductNameContains, StringComparison.OrdinalIgnoreCase) == false)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.ProductNameContains)
            && rule.ProductIds.Length == 0
            && !(device.Product ?? "").Contains(rule.ProductNameContains, StringComparison.OrdinalIgnoreCase))
            return false;

        if (rule.NameContainsAll.Length > 0)
        {
            var text = string.Join(" ", new[] { device.Product, device.BusReportedName }.Where(name => !string.IsNullOrWhiteSpace(name)));
            if (rule.NameContainsAll.Any(token => !text.Contains(token, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (rule.RequireVendorCollection && !device.Collections.Any(collection => collection.Vendor))
            return false;

        return true;
    }
}

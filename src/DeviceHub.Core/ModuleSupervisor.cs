using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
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

public sealed class ModuleSupervisor : IAsyncDisposable
{
    private readonly string _pipeName = "DeviceHub." + Environment.ProcessId;
    private readonly string _nonce = Guid.NewGuid().ToString("N");
    private NamedPipeServerStream? _pipe;
    private Process? _process;
    private IntPtr _job = IntPtr.Zero;
    private readonly SemaphoreSlim _call = new(1, 1);
    private int _ids;

    public List<LoadedModule> Modules { get; } = [];
    public string? HostError { get; private set; }

    private static string InstalledFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceHub", "modules");

    public async Task StartAsync(SecuritySettings trust, CancellationToken cancellationToken)
    {
        var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            identity.User!,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));
        _pipe = NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            65536,
            65536,
            security);

        var hostPath = ResolveHostPath();
        if (!File.Exists(hostPath))
        {
            HostError = "Module host was not found at " + hostPath;
            Serilog.Log.Error(HostError);
            return;
        }

        _job = JobObjects.CreateKillOnClose();
        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = hostPath,
                Arguments = $"--pipe \"{_pipeName}\" --nonce {_nonce}",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            },
        };
        _process.Start();
        JobObjects.Assign(_job, _process);

        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connect.CancelAfter(TimeSpan.FromSeconds(8));
        await _pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
        if (!ClientIsOurHost(_pipe, _process.Id, hostPath))
        {
            HostError = "The pipe client was not the DeviceHub module host.";
            Serilog.Log.Error(HostError);
            _pipe.Disconnect();
            return;
        }

        var hello = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (hello?.Type != "hello" || hello.Nonce != _nonce)
        {
            HostError = "Module host hello did not match this session.";
            Serilog.Log.Error(HostError);
            return;
        }

        foreach (var path in ModulePathPolicy.LocalModulePaths())
            await LoadAsync(path, external: false, signatureStatus: "exclusive", cancellationToken).ConfigureAwait(false);
        foreach (var (path, trusted) in PackageVerifier.Installed(InstalledFolder, trust.Keys(), trust.DeveloperMode))
            await LoadAsync(path, external: true, trusted ? "signed" : "developer", cancellationToken).ConfigureAwait(false);

        Serilog.Log.Information("Module host connected. {Count} modules loaded.", Modules.Count);
    }

    public async Task<LoadedModule?> InstallPackageAsync(string packagePath, IEnumerable<string> trustedKeys, bool developerMode, CancellationToken cancellationToken)
    {
        var verified = PackageVerifier.TryVerify(packagePath, trustedKeys, developerMode, out var reason);
        if (verified is null)
        {
            Serilog.Log.Warning("Rejected module package {Path}: {Reason}", packagePath, reason);
            return null;
        }

        var root = Path.Combine(InstalledFolder, verified.Manifest.ModuleId);
        Directory.CreateDirectory(root);
        var dllPath = Path.Combine(root, verified.Manifest.AssemblyFile);
        await File.WriteAllBytesAsync(dllPath, verified.Assembly, cancellationToken).ConfigureAwait(false);
        // The code shell checks the signature itself before it runs the module elevated.
        File.Copy(packagePath, dllPath + ".dhub", overwrite: true);
        File.WriteAllText(Path.Combine(root, "manifest.json"), HubJson.Serialize(verified.Manifest));
        var status = verified.SignatureTrusted ? "signed" : "developer";
        return await LoadAsync(dllPath, external: true, status, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ModuleTurn?> PollAsync(string moduleId, ModuleContext context, CancellationToken cancellationToken) =>
        await CallAsync("poll", moduleId, context, cancellationToken).ConfigureAwait(false);

    public async Task<ModuleTurn?> ApplyAsync(string moduleId, ModuleContext context, CancellationToken cancellationToken) =>
        await CallAsync("apply", moduleId, context, cancellationToken).ConfigureAwait(false);

    private async Task<ModuleTurn?> CallAsync(string type, string moduleId, ModuleContext context, CancellationToken cancellationToken)
    {
        if (_pipe is null || !_pipe.IsConnected)
            return new ModuleTurn { Failed = true, Error = HostError ?? "Module host is not connected." };

        await _call.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var id = (++_ids).ToString();
            await PipeFrames.WriteAsync(_pipe, HubJson.Serialize(new HubMessage
            {
                Id = id,
                Type = type,
                ModuleId = moduleId,
                Context = context,
            }), CancellationToken.None).ConfigureAwait(false);
            // Never stop between a request and its reply: the next call would read
            // this one's answer. On exit that call gives the mouse its buttons back.
            var reply = await ReadAsync(CancellationToken.None).ConfigureAwait(false);
            if (reply is null || reply.Id != id)
                return new ModuleTurn { Failed = true, Error = "Module host reply did not match the request." };
            if (!string.IsNullOrEmpty(reply.Error))
                return new ModuleTurn { Failed = true, Error = reply.Error };
            return reply.Turn;
        }
        finally
        {
            _call.Release();
        }
    }

    private async Task<LoadedModule?> LoadAsync(string path, bool external, string signatureStatus, CancellationToken cancellationToken)
    {
        if (!ModulePathPolicy.IsLoadAllowed(path, external))
        {
            Serilog.Log.Warning("Refused to load module path {Path}", path);
            return null;
        }

        await _call.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var id = (++_ids).ToString();
            await PipeFrames.WriteAsync(_pipe!, HubJson.Serialize(new HubMessage
            {
                Id = id,
                Type = "load",
                Path = path,
            }), cancellationToken).ConfigureAwait(false);
            var reply = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (reply is null || !string.IsNullOrEmpty(reply.Error) || string.IsNullOrEmpty(reply.ModuleId))
            {
                Serilog.Log.Warning("Module load failed for {Path}: {Error}", path, reply?.Error);
                return null;
            }

            var loaded = new LoadedModule
            {
                ModuleId = reply.ModuleId,
                DisplayName = reply.DisplayName ?? reply.ModuleId,
                Manufacturer = reply.Manufacturer ?? "",
                AssemblyPath = path,
                MatchRules = reply.MatchRules ?? [],
                VendorProcesses = reply.VendorProcesses ?? [],
                Catalog = reply.Catalog ?? new FeatureCatalog(),
                Layout = reply.Layout ?? new DeviceLayout(),
                HasBattery = reply.HasBattery ?? true,
                Capabilities = reply.Capabilities ?? new ModuleCapabilities(),
                SignatureStatus = signatureStatus,
            };
            Modules.RemoveAll(item => item.ModuleId == loaded.ModuleId);
            Modules.Add(loaded);
            Serilog.Log.Information("Loaded module {Module} from {Path} ({Status})", loaded.ModuleId, path, signatureStatus);
            return loaded;
        }
        finally
        {
            _call.Release();
        }
    }

    private async Task<HubMessage?> ReadAsync(CancellationToken cancellationToken)
    {
        var json = await PipeFrames.ReadAsync(_pipe!, cancellationToken).ConfigureAwait(false);
        return json is null ? null : HubJson.Deserialize<HubMessage>(json);
    }

    private static bool ClientIsOurHost(NamedPipeServerStream pipe, int expectedPid, string expectedPath)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid))
            return false;
        if (pid != expectedPid)
            return false;
        var image = QueryImage((int)pid);
        return string.Equals(Path.GetFullPath(image), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase);
    }

    private static string QueryImage(int pid)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero)
            return "";
        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : "";
        }
        finally
        {
            HidNative.CloseHandle(handle);
        }
    }

    public static string ResolveHostPath()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "DeviceHub.ModuleHost.exe");
        if (File.Exists(beside))
            return beside;
        var dev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "DeviceHub.ModuleHost", "bin", "Debug", "net10.0-windows10.0.19041.0", "DeviceHub.ModuleHost.exe"));
        return File.Exists(dev) ? dev : beside;
    }

    public async ValueTask DisposeAsync()
    {
        if (_pipe is not null)
            await _pipe.DisposeAsync().ConfigureAwait(false);
        try
        {
            if (_process is { HasExited: false })
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Module host had already exited.");
        }

        if (_job != IntPtr.Zero)
            HidNative.CloseHandle(_job);
        _call.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] buffer, ref int size);
}

internal static class JobObjects
{
    public static IntPtr CreateKillOnClose()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 } };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<ExtendedLimit>());
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            SetInformationJobObject(job, 9, ptr, (uint)Marshal.SizeOf<ExtendedLimit>());
            return job;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public static void Assign(IntPtr job, Process process) => AssignProcessToJobObject(job, process.Handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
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

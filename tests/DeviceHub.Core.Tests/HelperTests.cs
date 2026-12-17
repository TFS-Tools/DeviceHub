using DeviceHub.CodeShell;
using DeviceHub.Core;
using DeviceHub.Modules.AsusMonitor;
using DeviceHub.Modules.AsusTufGpu;
using DeviceHub.Modules.EvgaClc;
using DeviceHub.Modules.G604;
using DeviceHub.Modules.StandardKeyboard;
using DeviceHub.Modules.SystemBoard;
using DeviceHub.Modules.VoidPro;

namespace DeviceHub.Core.Tests;

public sealed class HelperTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("devicehub-trust").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static List<LoadedModule> Modules(params IDeviceModule[] modules) => modules.Select(TestModules.Loaded).ToList();

    [Fact]
    public void TheElevatedHelperStartsOnlyForAModuleThatNeedsIt()
    {
        Assert.Equal(HelperStep.None, new HelperNeed().Next(Modules(new StandardKeyboardModule(), new VoidProModule()), false, 0, 100_000));
        foreach (var module in new IDeviceModule[] { new SystemModule(), new G604Module(), new AsusMonitorModule(), new AsusTufGpuModule(), new EvgaClcModule() })
            Assert.Equal(HelperStep.Start, new HelperNeed().Next(Modules(module), false, 0, 100_000));
        Assert.Equal(HelperStep.None, new HelperNeed().Next(Modules(new SystemModule()), true, 0, 100_000));
    }

    [Fact]
    public void TheHelperStopsAMinuteAfterTheLastModuleWasTurnedOff()
    {
        var need = new HelperNeed();
        Assert.Equal(HelperStep.None, need.Next(Modules(new SystemModule()), true, 0, 1_000));
        Assert.Equal(HelperStep.None, need.Next([], true, 0, 2_000));
        Assert.Equal(HelperStep.None, need.Next([], true, 0, 60_000));
        Assert.Equal(HelperStep.Stop, need.Next([], true, 0, 62_000));
        // Something used it a moment ago.
        Assert.Equal(HelperStep.None, need.Next([], true, 61_000, 63_000));
        Assert.Equal(HelperStep.None, need.Next([], false, 0, 200_000));
    }

    // The equalizer needs it now and then. Stopping it would ask for permission every time.
    [Fact]
    public void TheHelperStaysForAHeadset()
    {
        var need = new HelperNeed();
        need.Next(Modules(new VoidProModule()), true, 0, 1_000);
        Assert.Equal(HelperStep.None, need.Next(Modules(new VoidProModule()), true, 0, 500_000));
    }

    private string Install(byte[] key, string content)
    {
        var dll = Path.Combine(_folder, "worker.dll");
        PackageVerifier.WritePackage(dll + ".dhub", new PackageManifest { ModuleId = "x", AssemblyFile = "worker.dll" }, System.Text.Encoding.UTF8.GetBytes(content), key);
        File.WriteAllText(dll, content);
        return dll;
    }

    [Fact]
    public void InstalledModulesComeBackAfterARestart()
    {
        var (ours, secret) = PackageVerifier.CreateKeyPair();
        var (_, stranger) = PackageVerifier.CreateKeyPair();
        string[] keys = [Convert.ToBase64String(ours)];
        Assert.Empty(PackageVerifier.Installed(Path.Combine(_folder, "missing"), keys, developerMode: false));

        var dll = Install(secret, "code");
        File.WriteAllText(dll, "changed");
        Assert.Equal([dll], PackageVerifier.Installed(_folder, keys, developerMode: false).Select(item => item.Path));
        Assert.Equal("code", File.ReadAllText(dll));

        Install(stranger, "code");
        Assert.Empty(PackageVerifier.Installed(_folder, keys, developerMode: false));
    }

    [Fact]
    public void OnlyASignedModuleRunsElevated()
    {
        var (ours, secret) = PackageVerifier.CreateKeyPair();
        var (_, stranger) = PackageVerifier.CreateKeyPair();
        Assert.Equal("code", System.Text.Encoding.UTF8.GetString(PackageTrust.Read(Install(secret, "code"), ours)!));

        Assert.Null(PackageTrust.Read(Install(stranger, "code"), ours));

        var changed = Install(secret, "code");
        File.WriteAllText(changed, "other");
        Assert.Null(PackageTrust.Read(changed, ours));

        File.Delete(changed + ".dhub");
        Assert.Null(PackageTrust.Read(changed, ours));
    }
}

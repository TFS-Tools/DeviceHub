using DeviceHub.Core;

namespace DeviceHub.Core.Tests;

// Modules from the user's folder, and which of them may run with administrator rights.
public sealed class HelperTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("devicehub-trust").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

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

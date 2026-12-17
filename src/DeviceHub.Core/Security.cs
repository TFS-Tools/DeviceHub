using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DeviceHub.ModuleSdk;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace DeviceHub.Core;

public static class PackageVerifier
{
    public static (byte[] PublicKey, byte[] PrivateKey) CreateKeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var pub = (Ed25519PublicKeyParameters)pair.Public;
        var priv = (Ed25519PrivateKeyParameters)pair.Private;
        return (pub.GetEncoded(), priv.GetEncoded());
    }

    public static byte[] Sign(byte[] privateKey, byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(privateKey));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    public static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
    {
        var signer = new Ed25519Signer();
        signer.Init(false, new Ed25519PublicKeyParameters(publicKey));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.VerifySignature(signature);
    }

    public static VerifiedPackage? TryVerify(string packagePath, IEnumerable<string> trustedPublicKeysBase64, bool developerMode, out string reason)
    {
        reason = "";
        try
        {
            using var archive = ZipFile.OpenRead(packagePath);
            var manifestEntry = archive.GetEntry("manifest.json") ?? throw new InvalidDataException("manifest.json is missing.");
            var sigEntry = archive.GetEntry("manifest.sig") ?? throw new InvalidDataException("manifest.sig is missing.");
            using var manifestStream = manifestEntry.Open();
            using var manifestReader = new MemoryStream();
            manifestStream.CopyTo(manifestReader);
            var manifestBytes = manifestReader.ToArray();
            using var sigStream = sigEntry.Open();
            using var sigReader = new StreamReader(sigStream, Encoding.UTF8);
            var signature = Convert.FromBase64String(sigReader.ReadToEnd().Trim());

            var trusted = trustedPublicKeysBase64
                .Select(value => Convert.FromBase64String(value.Trim()))
                .ToList();
            var matched = trusted.Any(key => Verify(key, manifestBytes, signature));
            if (!matched && !developerMode)
            {
                reason = "The package signature does not match a trusted key.";
                return null;
            }

            var manifest = HubJson.Deserialize<PackageManifest>(Encoding.UTF8.GetString(manifestBytes))
                ?? throw new InvalidDataException("manifest.json could not be read.");
            var dllEntry = archive.GetEntry(manifest.AssemblyFile) ?? throw new InvalidDataException("Module assembly is missing.");
            using var dllStream = dllEntry.Open();
            using var dllBuffer = new MemoryStream();
            dllStream.CopyTo(dllBuffer);
            var hash = Convert.ToHexString(SHA256.HashData(dllBuffer.ToArray()));
            if (!hash.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                reason = "The module assembly hash does not match the manifest.";
                return null;
            }

            if (!matched && developerMode)
                reason = "Developer mode accepted an unsigned or untrusted package. Hash " + hash;

            return new VerifiedPackage(manifest, dllBuffer.ToArray(), matched, hash);
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return null;
        }
    }

    // Modules from earlier installations. The file is put back to what was signed.
    public static IReadOnlyList<(string Path, bool Trusted)> Installed(string folder, IEnumerable<string> trustedKeys, bool developerMode)
    {
        var found = new List<(string, bool)>();
        if (!Directory.Exists(folder))
            return found;
        foreach (var package in Directory.EnumerateFiles(folder, "*.dll.dhub", SearchOption.AllDirectories))
        {
            if (TryVerify(package, trustedKeys, developerMode, out var reason) is not { } verified)
            {
                Serilog.Log.Warning("Installed module {Path} was skipped: {Reason}", package, reason);
                continue;
            }

            var dll = package[..^".dhub".Length];
            if (!File.Exists(dll) || !File.ReadAllBytes(dll).AsSpan().SequenceEqual(verified.Assembly))
                File.WriteAllBytes(dll, verified.Assembly);
            found.Add((dll, verified.SignatureTrusted));
        }

        return found;
    }

    public static void WritePackage(string path, PackageManifest manifest, byte[] assembly, byte[] privateKey)
    {
        manifest.Sha256 = Convert.ToHexString(SHA256.HashData(assembly));
        var manifestBytes = Encoding.UTF8.GetBytes(HubJson.Serialize(manifest));
        var signature = Convert.ToBase64String(Sign(privateKey, manifestBytes));
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(archive, "manifest.json", manifestBytes);
        WriteEntry(archive, "manifest.sig", Encoding.UTF8.GetBytes(signature));
        WriteEntry(archive, manifest.AssemblyFile, assembly);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes);
    }
}

public sealed record VerifiedPackage(PackageManifest Manifest, byte[] Assembly, bool SignatureTrusted, string Sha256);

public static class ModulePathPolicy
{
    public static IEnumerable<string> LocalModulePaths()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "modules");
        if (!Directory.Exists(folder))
            yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "DeviceHub.Modules.*.dll"))
            yield return path;
    }

    public static bool IsExclusiveDeviceModule(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("DeviceHub.Modules.", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLoadAllowed(string path, bool packageVerified)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (IsExclusiveDeviceModule(path))
        {
            var full = Path.GetFullPath(path);
            var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "modules"));
            var parent = Path.GetDirectoryName(full);
            return string.Equals(parent, folder, StringComparison.OrdinalIgnoreCase);
        }

        if (!packageVerified)
            return false;

        var modulesRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeviceHub",
            "modules"));
        return Path.GetFullPath(path).StartsWith(modulesRoot, StringComparison.OrdinalIgnoreCase);
    }
}

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace DeviceHub.CodeShell;

// This process runs as administrator, and any program of the user can write into the
// folder of installed modules. So a module from there only runs here when its package
// carries DeviceHub's own signature and the file is still the one that was signed.
internal static class PackageTrust
{
    // The checked bytes, or null. Load these, not the file: it could change in between.
    public static byte[]? Read(string assemblyPath, byte[] publicKey)
    {
        try
        {
            using var archive = ZipFile.OpenRead(assemblyPath + ".dhub");
            var manifest = Entry(archive, "manifest.json");
            var signature = Convert.FromBase64String(System.Text.Encoding.UTF8.GetString(Entry(archive, "manifest.sig")).Trim());
            var signer = new Ed25519Signer();
            signer.Init(false, new Ed25519PublicKeyParameters(publicKey));
            signer.BlockUpdate(manifest, 0, manifest.Length);
            if (!signer.VerifySignature(signature))
                return null;

            using var json = JsonDocument.Parse(manifest);
            var expected = json.RootElement.EnumerateObject()
                .FirstOrDefault(item => item.Name.Equals("sha256", StringComparison.OrdinalIgnoreCase)).Value;
            var assembly = File.ReadAllBytes(assemblyPath);
            return expected.ValueKind == JsonValueKind.String
                && Convert.ToHexString(SHA256.HashData(assembly)).Equals(expected.GetString(), StringComparison.OrdinalIgnoreCase)
                ? assembly
                : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static byte[] Entry(ZipArchive archive, string name)
    {
        using var stream = (archive.GetEntry(name) ?? throw new InvalidDataException(name + " is missing.")).Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}

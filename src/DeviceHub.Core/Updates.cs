using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeviceHub.Core;

public sealed class UpdateCheck
{
    public string Status { get; init; } = "";
    public string? Version { get; init; }
    public bool RemoteConfigured { get; init; }
}

public static class UpdateClient
{
    public static UpdateCheck LocalStatus(UpdateSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Repository))
            return new UpdateCheck { Status = "No remote is configured. Updates are local-only.", RemoteConfigured = false };
        return new UpdateCheck { Status = settings.Status, RemoteConfigured = true, Version = settings.HubChannel };
    }

    public static async Task<UpdateCheck> CheckAsync(UpdateSettings settings, string currentVersion, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Repository))
            return LocalStatus(settings);

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DeviceHub/" + currentVersion);
            var repo = settings.Repository.Trim().TrimEnd('/');
            var json = await http.GetStringAsync(new Uri($"{repo}/releases/latest"), cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() : null;
            var assets = doc.RootElement.GetProperty("assets");
            string? manifestUrl = null;
            string? packageUrl = null;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                var url = asset.GetProperty("browser_download_url").GetString();
                if (name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    manifestUrl = url;
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dhub", StringComparison.OrdinalIgnoreCase))
                    packageUrl ??= url;
            }

            if (manifestUrl is null)
                return new UpdateCheck { RemoteConfigured = true, Status = "The latest release has no signed manifest.", Version = tag };

            var manifestBytes = await http.GetByteArrayAsync(new Uri(manifestUrl), cancellationToken).ConfigureAwait(false);
            var signatureUrl = manifestUrl.Replace("manifest.json", "manifest.sig", StringComparison.OrdinalIgnoreCase);
            var signatureText = await http.GetStringAsync(new Uri(signatureUrl), cancellationToken).ConfigureAwait(false);
            var signature = Convert.FromBase64String(signatureText.Trim());
            var trusted = settings.HubChannel.Length >= 0 && FirstPartyKey.PublicKey.Length == 32
                && PackageVerifier.Verify(FirstPartyKey.PublicKey, manifestBytes, signature);
            if (!trusted)
                return new UpdateCheck { RemoteConfigured = true, Status = "The release manifest signature was rejected.", Version = tag };

            if (packageUrl is not null)
            {
                var package = await http.GetByteArrayAsync(new Uri(packageUrl), cancellationToken).ConfigureAwait(false);
                using var manifest = JsonDocument.Parse(manifestBytes);
                if (manifest.RootElement.TryGetProperty("sha256", out var hashElement))
                {
                    var actual = Convert.ToHexString(SHA256.HashData(package));
                    if (!actual.Equals(hashElement.GetString(), StringComparison.OrdinalIgnoreCase))
                        return new UpdateCheck { RemoteConfigured = true, Status = "The release file hash does not match the manifest.", Version = tag };
                }
            }

            var status = string.Equals(tag, "v" + currentVersion, StringComparison.OrdinalIgnoreCase) || tag == currentVersion
                ? "DeviceHub is up to date."
                : "Release " + tag + " is available. The previous build stays in place until you apply it from the release asset.";
            return new UpdateCheck { RemoteConfigured = true, Status = status, Version = tag };
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Update check failed.");
            return new UpdateCheck { RemoteConfigured = true, Status = "Update check failed: " + ex.Message };
        }
    }
}

public static class FirstPartyKey
{
    public static byte[] PublicKey { get; set; } = Convert.FromBase64String("/UgfKMFNQOUVwby9hxMbK9RSLFKpDUI/Iw0WdvBrN/Y=");
}

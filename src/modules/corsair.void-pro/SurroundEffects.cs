using System.Text.RegularExpressions;
using DeviceHub.ModuleSdk;
using Microsoft.Win32;

namespace DeviceHub.Modules.VoidPro;

// The surround effect that Corsair's driver offers for the playback device.
public static class SurroundEffects
{
    public const string LocalEffect = "{a68deea6-139a-42eb-b487-f766e45f28bb}";
    public const string GlobalEffect = "{4f4a5efd-6d2d-4745-b3d5-5de0a5377ef7}";

    private static bool _setupAttempted;

    public static bool Ensure(string endpointId, out string? note)
    {
        note = null;
        if (Attached(endpointId))
            return true;
        if (_setupAttempted)
        {
            note = "Corsair effects were not attached";
            return false;
        }

        _setupAttempted = true;
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "CorsairGamingAudioPO64.dll")))
        {
            note = "Corsair effects are not installed";
            return false;
        }

        var script = Path.Combine(AppContext.BaseDirectory, "scripts", "Enable-CorsairOutputEffects.ps1");
        if (!File.Exists(script))
        {
            note = "Corsair effects setup script is missing";
            return false;
        }

        var (ok, _, error) = Hub.Services.Elevated("script.run", new { name = "Enable-CorsairOutputEffects.ps1" });
        if (!ok)
        {
            Hub.Information("Corsair Audio Output Effects were not configured for {Id}: {Error}", endpointId, error);
            note = string.IsNullOrWhiteSpace(error) ? "Corsair effects setup was declined" : error;
            return false;
        }

        if (Attached(endpointId))
            return true;
        note = "Corsair effects were not attached";
        return false;
    }

    public static bool Attached(string endpointId)
    {
        var guid = EndpointGuid(endpointId);
        if (guid is null)
            return false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guid}\FxProperties");
            if (key is null)
                return false;
            var local = key.GetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1") as string;
            var global = key.GetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},2") as string;
            return string.Equals(local, LocalEffect, StringComparison.OrdinalIgnoreCase)
                && string.Equals(global, GlobalEffect, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Hub.Debug(ex, "Corsair effect registration could not be read for {Id}", endpointId);
            return false;
        }
    }

    private static string? EndpointGuid(string endpointId)
    {
        var match = Regex.Match(endpointId, @"\.\{([0-9a-fA-F-]{36})\}$");
        return match.Success ? "{" + match.Groups[1].Value + "}" : null;
    }
}

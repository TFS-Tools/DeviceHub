using System.Diagnostics;
using System.Text.Json;

namespace DeviceHub.Modules.AsusMonitor;

// Display Widget Center's light library is 32-bit. Loading it into this process
// fails with "incorrect format", so a 32-bit helper applies the effect instead.
internal static class AuraLight
{
    public static string? Apply(string? profileJson)
    {
        var helper = HelperPath();
        if (helper is null)
            return "The monitor light helper is not installed.";
        if (!File.Exists(@"C:\Program Files (x86)\ASUS\DisplayWidgetCenter\ScreenLightBarHid.dll"))
            return "Display Widget Center's light library is not installed.";

        var effect = Read(profileJson, "auraEffect") ?? "Static";
        if (effect is not ("Off" or "Static" or "Breathing" or "Strobing" or "Cycle" or "Rainbow"))
            effect = "Static";
        var red = ReadInt(profileJson, "auraR");
        var green = ReadInt(profileJson, "auraG");
        var blue = ReadInt(profileJson, "auraB");
        var start = new ProcessStartInfo
        {
            FileName = helper,
            Arguments = effect + " " + red + " " + green + " " + blue,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        using var process = Process.Start(start);
        if (process is null)
            return "The monitor light helper did not start.";
        if (!process.WaitForExit(15000))
        {
            process.Kill(entireProcessTree: true);
            return "The monitor light helper did not finish.";
        }

        if (process.ExitCode == 0)
            return null;
        var error = process.StandardError.ReadToEnd().Trim();
        return string.IsNullOrWhiteSpace(error) ? "The Aura device rejected " + effect + "." : error;
    }

    private static string? HelperPath()
    {
        var beside = Path.Combine(Path.GetDirectoryName(typeof(AuraLight).Assembly.Location) ?? "", "DeviceHub.Aura32.exe");
        if (File.Exists(beside))
            return beside;
        var shipped = Path.Combine(AppContext.BaseDirectory, "modules", "DeviceHub.Aura32.exe");
        return File.Exists(shipped) ? shipped : null;
    }

    private static string? Read(string? profileJson, string key)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
            return null;
        using var doc = JsonDocument.Parse(profileJson);
        var root = doc.RootElement;
        var settings = root.TryGetProperty("settings", out var nested) ? nested : root;
        return settings.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int ReadInt(string? profileJson, string key)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
            return 0;
        using var doc = JsonDocument.Parse(profileJson);
        var root = doc.RootElement;
        var settings = root.TryGetProperty("settings", out var nested) ? nested : root;
        return settings.TryGetProperty(key, out var value) && value.TryGetInt32(out var number) ? Math.Clamp(number, 0, 255) : 0;
    }
}

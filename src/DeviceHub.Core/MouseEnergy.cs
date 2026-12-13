using System.Text.Json;

namespace DeviceHub.Core;

public static class MouseEnergy
{
    public const string SettingKey = "energyRate";
    public const string DesktopHzKey = "energyDesktopHz";
    public const int DesktopRateMs = 4;

    public static bool Enabled(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue(SettingKey, out var value) != true)
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.TryGetInt32(out var flag) && flag != 0,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var flag) && flag,
            _ => false,
        };
    }

    public static bool Onboard(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue("storage", out var storage) != true)
            return false;
        var text = storage.ValueKind == JsonValueKind.String ? storage.GetString() : storage.ToString();
        return text is not null
            && (text.Contains("onboard", StringComparison.OrdinalIgnoreCase)
                || text.Replace(" ", "", StringComparison.Ordinal).Equals("onDevice", StringComparison.OrdinalIgnoreCase));
    }

    public static int WantedRateMs(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue("reportRateMs", out var stored) != true || !stored.TryGetInt32(out var number))
            return 0;
        return ManufacturerImport.NormalizeReportRateMs(number);
    }

    public static int DesktopFallbackMs(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue(DesktopHzKey, out var stored) == true && stored.TryGetInt32(out var hz))
        {
            return hz switch
            {
                125 => 8,
                500 => 2,
                250 => 4,
                _ => DesktopRateMs,
            };
        }

        return DesktopRateMs;
    }

    public static int EffectiveRateMs(ProfileDocument? profile, bool appFocused)
    {
        var wanted = WantedRateMs(profile);
        if (wanted <= 0)
            return 0;
        if (Onboard(profile) || !Enabled(profile) || appFocused)
            return wanted;
        return DesktopFallbackMs(profile);
    }

    public static bool PathLooksLikeGame(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var text = path.Replace('/', '\\');
        ReadOnlySpan<string> markers =
        [
            @"\steamapps\common\",
            @"\Epic Games\",
            @"\XboxGames\",
            @"\GOG Galaxy\Games\",
            @"\GOG Games\",
            @"\Ubisoft Game Launcher\games\",
            @"\Riot Games\",
            @"\Origin Games\",
            @"\EA Games\",
        ];
        foreach (var marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool ProcessLooksLikeGame(string? name, string? path) =>
        PathLooksLikeGame(path) || MatchesRegisteredGame(name, path, RegisteredGameExes());

    public static bool MatchesRegisteredGame(string? name, string? path, IEnumerable<string> registeredExes)
    {
        foreach (var exe in registeredExes)
        {
            if (string.IsNullOrWhiteSpace(exe))
                continue;
            if (!string.IsNullOrWhiteSpace(path) && path.Equals(exe, StringComparison.OrdinalIgnoreCase))
                return true;
            var registeredName = Path.GetFileNameWithoutExtension(exe);
            if (GenericRuntime(registeredName))
                continue;
            var foregroundName = Path.GetFileNameWithoutExtension(name ?? "");
            if (foregroundName.Length == 0)
                foregroundName = Path.GetFileNameWithoutExtension(path ?? "");
            if (registeredName.Length > 0 && foregroundName.Equals(registeredName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool GenericRuntime(string name) =>
        name.Equals("javaw", StringComparison.OrdinalIgnoreCase)
        || name.Equals("java", StringComparison.OrdinalIgnoreCase)
        || name.Equals("python", StringComparison.OrdinalIgnoreCase)
        || name.Equals("pythonw", StringComparison.OrdinalIgnoreCase)
        || name.Equals("node", StringComparison.OrdinalIgnoreCase);

    private static readonly object GameListGate = new();
    private static HashSet<string> _registeredGameExes = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _registeredGameExesAt = DateTime.MinValue;

    private static IReadOnlyCollection<string> RegisteredGameExes()
    {
        lock (GameListGate)
        {
            if (_registeredGameExes.Count > 0 && DateTime.UtcNow - _registeredGameExesAt < TimeSpan.FromSeconds(30))
                return _registeredGameExes;
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children");
                if (root is not null)
                {
                    foreach (var childName in root.GetSubKeyNames())
                    {
                        using var child = root.OpenSubKey(childName);
                        if (child?.GetValue("MatchedExeFullPath") is string exe && !string.IsNullOrWhiteSpace(exe))
                            next.Add(exe);
                    }
                }
            }
            catch
            {
                return _registeredGameExes;
            }

            _registeredGameExes = next;
            _registeredGameExesAt = DateTime.UtcNow;
            return _registeredGameExes;
        }
    }

    public static bool IsMediaEditor(string? processName, string? path)
    {
        var name = Path.GetFileNameWithoutExtension(processName ?? "");
        var file = path ?? "";
        if (name.Length == 0 && file.Length == 0)
            return false;
        ReadOnlySpan<string> names =
        [
            "photoshop", "illustrator", "indesign", "afterfx", "animate",
            "adobe premiere pro", "adobe media encoder", "adobe audition", "lightroom",
            "blender", "resolve", "fusion", "krita", "inkscape", "aseprite", "paintdotnet",
            "clipstudiopaint", "clipstudio", "zbrush", "maya", "3dsmax", "houdini",
            "natron", "shotcut", "kdenlive", "gimp", "gimp-2.10",
        ];
        foreach (var candidate in names)
        {
            if (name.Contains(candidate, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileNameWithoutExtension(file).Contains(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return file.Contains(@"\Affinity\", StringComparison.OrdinalIgnoreCase)
            || file.Contains(@"\Adobe Substance", StringComparison.OrdinalIgnoreCase)
            || file.Contains(@"\Cinema 4D\", StringComparison.OrdinalIgnoreCase)
            || file.Contains(@"\VEGAS\", StringComparison.OrdinalIgnoreCase);
    }
}

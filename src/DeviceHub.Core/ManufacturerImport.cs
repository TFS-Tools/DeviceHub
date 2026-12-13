using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DeviceHub.Core;

public sealed class ManufacturerImportItem
{
    public string Id { get; init; } = "";
    public string Source { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public bool CompleteProfile { get; init; }
    public string Name { get; init; } = "";
    public string ForegroundExe { get; init; } = "";
    public Dictionary<string, JsonElement> Settings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? ParentId { get; init; }
}

public static class ManufacturerImport
{
    public static IReadOnlyList<ManufacturerImportItem> Scan(string moduleId, string? importKind = null)
    {
        var items = new List<ManufacturerImportItem>();
        var kind = importKind ?? "";
        if (kind.Equals("lghub-mouse", StringComparison.OrdinalIgnoreCase)
            || moduleId.Equals("logitech.g604", StringComparison.OrdinalIgnoreCase))
            items.AddRange(ScanLgHubG604());
        if (kind.Equals("icue-headset", StringComparison.OrdinalIgnoreCase)
            || moduleId.Equals("corsair.void-pro", StringComparison.OrdinalIgnoreCase))
            items.AddRange(ScanIcueHeadset());
        return items;
    }

    private static IEnumerable<ManufacturerImportItem> ScanLgHubG604()
    {
        if (!TryReadLgHubSettings(out var root))
            yield break;

        var apps = new Dictionary<string, (string Name, string Path)>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("applications", out var applications) && applications.TryGetProperty("applications", out var listed))
        {
            foreach (var app in listed.EnumerateArray())
            {
                var id = Text(app, "applicationId");
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                apps[id] = (DisplayAppName(Text(app, "name")), FirstPath(app));
            }
        }

        var cards = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("cards", out var cardsNode) && cardsNode.TryGetProperty("cards", out var cardList))
        {
            foreach (var card in cardList.EnumerateArray())
            {
                var id = Text(card, "id");
                if (!string.IsNullOrWhiteSpace(id))
                    cards[id] = card;
            }
        }

        if (!root.TryGetProperty("profiles", out var profilesNode) || !profilesNode.TryGetProperty("profiles", out var profiles))
            yield break;

        foreach (var profile in profiles.EnumerateArray())
        {
            var assignments = profile.TryGetProperty("assignments", out var listedAssignments)
                ? listedAssignments.EnumerateArray().ToArray()
                : [];
            var g604 = assignments.Where(item =>
                    Text(item, "slotId").StartsWith("g604_", StringComparison.OrdinalIgnoreCase)
                    && !Text(item, "slotId").Contains("shifted", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (g604.Length == 0)
                continue;

            var appId = Text(profile, "applicationId");
            apps.TryGetValue(appId, out var app);
            var rawName = Text(profile, "name");
            var name = IsDefaultProfileName(rawName)
                ? (string.IsNullOrWhiteSpace(app.Name) ? "G HUB profile" : app.Name)
                : rawName;
            var settings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["storage"] = Json("software"),
            };
            var parts = new List<string>();
            JsonElement? mouse = null;
            foreach (var assignment in g604)
            {
                if (!Text(assignment, "slotId").Equals("g604_mouse_settings", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (cards.TryGetValue(Text(assignment, "cardId"), out var card) && card.TryGetProperty("mouseSettings", out var stored))
                    mouse = stored;
            }

            if (mouse is { } mouseSettings)
            {
                if (TryMouseSettings(mouseSettings, out var dpi, out var index, out var shift, out var stages, out var rateMs))
                {
                    settings["dpiStages"] = Json(stages);
                    settings["dpiIndex"] = Json(index);
                    settings["dpi"] = Json(dpi);
                    settings["dpiShift"] = Json(shift);
                    settings["reportRateMs"] = Json(rateMs);
                    parts.Add(stages.Length + " DPI stages");
                    parts.Add((1000 / Math.Max(rateMs, 1)) + " Hz");
                }
            }

            var macros = new List<HostMacro>();
            var bound = 0;
            foreach (var assignment in g604)
            {
                var slot = Text(assignment, "slotId");
                var control = MapG604Slot(slot);
                if (control is null)
                    continue;
                var cardId = Text(assignment, "cardId");
                if (string.IsNullOrWhiteSpace(cardId) || !cards.TryGetValue(cardId, out var card))
                    continue;
                if (!TryBinding(card, macros, out var binding))
                    continue;
                settings["binding." + control] = binding;
                bound++;
            }

            if (macros.Count > 0)
                settings["macros"] = Json(macros);
            if (bound > 0)
                parts.Add(bound + (bound == 1 ? " assignment" : " assignments"));
            if (parts.Count == 0)
                continue;

            var profileId = Text(profile, "id");
            if (string.IsNullOrWhiteSpace(profileId))
                profileId = Guid.NewGuid().ToString("N");
            var parentId = "lghub-profile-" + profileId;
            yield return new ManufacturerImportItem
            {
                Id = parentId,
                Source = "Logitech G HUB",
                Title = name,
                Detail = string.Join(" · ", parts),
                CompleteProfile = true,
                Name = name,
                ForegroundExe = File.Exists(app.Path) ? app.Path : "",
                Settings = settings,
            };

            if (settings.TryGetValue("dpiStages", out var stagesElement))
            {
                yield return new ManufacturerImportItem
                {
                    Id = "lghub-option-" + profileId + "-dpi",
                    ParentId = parentId,
                    Source = "Logitech G HUB",
                    Title = "DPI stages",
                    Detail = stagesElement.ToString(),
                    Name = name,
                    Settings = FilterKeys(settings, "dpiStages", "dpiIndex", "dpi", "dpiShift"),
                };
            }

            if (settings.TryGetValue("reportRateMs", out var rateElement) && rateElement.TryGetInt32(out var ms) && ms > 0)
            {
                yield return new ManufacturerImportItem
                {
                    Id = "lghub-option-" + profileId + "-rate",
                    ParentId = parentId,
                    Source = "Logitech G HUB",
                    Title = "Report rate",
                    Detail = (1000 / ms) + " Hz",
                    Name = name,
                    Settings = FilterKeys(settings, "reportRateMs"),
                };
            }

            if (settings.Keys.Any(key => key.StartsWith("binding.", StringComparison.OrdinalIgnoreCase)))
            {
                yield return new ManufacturerImportItem
                {
                    Id = "lghub-option-" + profileId + "-keys",
                    ParentId = parentId,
                    Source = "Logitech G HUB",
                    Title = "Assignments",
                    Detail = bound + (bound == 1 ? " key" : " keys"),
                    Name = name,
                    Settings = settings.Where(pair => pair.Key.StartsWith("binding.", StringComparison.OrdinalIgnoreCase) || pair.Key == "macros")
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
                };
            }
        }
    }

    private static IEnumerable<ManufacturerImportItem> ScanIcueHeadset()
    {
        foreach (var library in IcueLibraries())
        {
            XDocument document;
            try
            {
                document = XDocument.Load(library);
            }
            catch
            {
                continue;
            }

            foreach (var preset in document.Descendants().Where(node => node.Name.LocalName == "name" && node.Parent is not null))
            {
                var parent = preset.Parent!;
                var stages = parent.Elements().FirstOrDefault(node => node.Name.LocalName == "stages");
                if (stages is null)
                    continue;
                var bands = stages.Elements()
                    .Select(node => (int)Math.Clamp(Math.Round(ParseDouble(node.Value)), -12, 12))
                    .Take(10)
                    .ToArray();
                if (bands.Length < 10)
                    continue;
                var name = preset.Value.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var id = parent.Elements().FirstOrDefault(node => node.Name.LocalName == "id")?.Value.Trim('{', '}', ' ')
                    ?? name;
                yield return new ManufacturerImportItem
                {
                    Id = "icue-eq-" + id,
                    Source = "Corsair iCUE",
                    Title = "Equalizer · " + name,
                    Detail = string.Join(", ", bands.Select(band => band + " dB")),
                    Name = name,
                    Settings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["eqEnabled"] = Json(true),
                        ["eqPreset"] = Json("Custom"),
                        ["eqBands"] = Json(bands),
                    },
                };
            }
        }

        var profiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Corsair", "CUE5", "profiles");
        if (!Directory.Exists(profiles))
            yield break;
        foreach (var file in Directory.GetFiles(profiles, "*.cueprofiledata"))
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch
            {
                continue;
            }

            var name = Regex.Match(text, @"<name>([^<]+)</name>").Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            var exe = Regex.Matches(text, @"<value\d+>([^<]+\.exe)</value\d+>", RegexOptions.IgnoreCase)
                .Select(match => match.Groups[1].Value)
                .FirstOrDefault(File.Exists) ?? "";
            if (string.IsNullOrWhiteSpace(exe) && !text.Contains("<stages", StringComparison.OrdinalIgnoreCase))
                continue;
            var settings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            yield return new ManufacturerImportItem
            {
                Id = "icue-profile-" + Path.GetFileNameWithoutExtension(file).Trim('{', '}'),
                Source = "Corsair iCUE",
                    Title = name,
                Detail = string.IsNullOrWhiteSpace(exe) ? "iCUE profile" : Path.GetFileName(exe),
                CompleteProfile = true,
                Name = name,
                ForegroundExe = exe,
                Settings = settings,
            };
        }
    }

    private static IEnumerable<string> IcueLibraries()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Corsair");
        foreach (var folder in new[] { "CUE5", "CUE4" })
        {
            var dir = Path.Combine(root, folder, "eq_presets");
            if (!Directory.Exists(dir))
                continue;
            foreach (var file in Directory.GetFiles(dir, "*.cuelibrary"))
                yield return file;
        }
    }

    public static bool TryReadLgHubSettings(out JsonElement root)
    {
        root = default;
        var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LGHUB", "settings.db");
        if (!File.Exists(source))
            return false;
        try
        {
            var copy = Path.Combine(Path.GetTempPath(), "devicehub-lghub-settings.db");
            File.Copy(source, copy, true);
            foreach (var extra in new[] { "-wal", "-shm" })
            {
                if (File.Exists(source + extra))
                    File.Copy(source + extra, copy + extra, true);
            }

            if (!WinSqlite.TryReadText(copy, "SELECT file FROM data LIMIT 1", out var json) || string.IsNullOrWhiteSpace(json))
                return false;
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not read Logitech G HUB settings.");
            return false;
        }
    }

    private static bool TryMouseSettings(JsonElement mouse, out int dpi, out int index, out int shift, out int[] stages, out int rateMs)
    {
        dpi = 800;
        index = 0;
        shift = 400;
        stages = [];
        rateMs = 2;
        if (mouse.TryGetProperty("dpiTable", out var table))
        {
            stages = table.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array
                ? levels.EnumerateArray().Where(item => item.TryGetInt32(out var value) && value is >= 100 and <= 16000).Select(item => item.GetInt32()).ToArray()
                : [];
            if (table.TryGetProperty("activeDpi", out var active) && active.TryGetInt32(out var activeDpi))
                dpi = activeDpi;
            else if (table.TryGetProperty("defaultDpi", out var fallback) && fallback.TryGetInt32(out var defaultDpi))
                dpi = defaultDpi;
            if (table.TryGetProperty("shiftDpi", out var shiftElement) && shiftElement.TryGetInt32(out var shiftDpi))
                shift = shiftDpi;
            if (stages.Length > 0)
            {
                var match = Array.IndexOf(stages, dpi);
                index = match >= 0 ? match : 0;
                if (match < 0)
                    dpi = stages[0];
            }
        }

        if (mouse.TryGetProperty("reportRate", out var rate) && rate.TryGetProperty("value", out var value) && value.TryGetInt32(out var hz))
            rateMs = NormalizeReportRateMs(hz);
        return stages.Length > 0 || rateMs > 0;
    }

    public static int NormalizeReportRateMs(int value)
    {
        if (value <= 0)
            return 2;
        if (value >= 100)
            value = (int)Math.Round(1000.0 / value);
        int[] allowed = [1, 2, 4, 8];
        return allowed.MinBy(item => Math.Abs(item - value));
    }

    private static bool TryBinding(JsonElement card, List<HostMacro> macros, out JsonElement binding)
    {
        binding = default;
        if (!card.TryGetProperty("macro", out var macro) || macro.ValueKind != JsonValueKind.Object)
            return false;
        var type = Text(macro, "type");
        if (type.Equals("KEYSTROKE", StringComparison.OrdinalIgnoreCase) && macro.TryGetProperty("keystroke", out var stroke))
        {
            var usage = Usage(stroke, "code");
            var modifiers = stroke.TryGetProperty("modifiers", out var listed) && listed.ValueKind == JsonValueKind.Array
                ? listed.EnumerateArray().Select(Usage).ToArray()
                : [];
            if (HasWin(modifiers))
            {
                var steps = new List<MacroStep>();
                foreach (var modifier in modifiers.Where(IsModifier))
                    steps.Add(new MacroStep { Op = "key", Vk = ModifierVk(modifier), Down = true });
                if (usage > 0 && !IsModifier(usage))
                    steps.Add(new MacroStep { Op = "key", Vk = HidToVk(usage), Down = true });
                if (usage > 0 && !IsModifier(usage))
                    steps.Add(new MacroStep { Op = "key", Vk = HidToVk(usage), Down = false });
                foreach (var modifier in modifiers.Where(IsModifier).Reverse())
                    steps.Add(new MacroStep { Op = "key", Vk = ModifierVk(modifier), Down = false });
                return StoreMacro(card, macros, steps, out binding);
            }

            var vk = HidToVk(usage);
            if (vk == 0)
                return false;
            binding = Json(new
            {
                action = "key",
                vk,
                mods = Mods(modifiers),
            });
            return true;
        }

        if (type.Equals("SEQUENCE", StringComparison.OrdinalIgnoreCase) && TrySequence(macro, out var sequence))
            return StoreMacro(card, macros, sequence, out binding);
        return false;
    }

    private static bool StoreMacro(JsonElement card, List<HostMacro> macros, List<MacroStep> steps, out JsonElement binding)
    {
        binding = default;
        if (steps.Count == 0)
            return false;
        var macro = new HostMacro
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = FirstNonEmpty(Text(card, "name"), card.TryGetProperty("macro", out var body) ? Text(body, "actionName") : "", "G HUB macro"),
            Steps = steps,
        };
        macros.Add(macro);
        binding = Json(new { action = "macro", macroId = macro.Id, mods = 0 });
        return true;
    }

    private static bool TrySequence(JsonElement macro, out List<MacroStep> steps)
    {
        steps = [];
        if (!macro.TryGetProperty("sequence", out var sequence))
            return false;
        var simple = sequence.TryGetProperty("simpleSequence", out var listed)
            ? listed
            : sequence.TryGetProperty("pressSequence", out var press) ? press : default;
        if (simple.ValueKind != JsonValueKind.Object || !simple.TryGetProperty("components", out var components))
            return false;
        foreach (var component in components.EnumerateArray())
        {
            if (component.TryGetProperty("delay", out var delay) && delay.TryGetProperty("durationMs", out var ms) && ms.TryGetInt32(out var wait))
            {
                steps.Add(new MacroStep { Op = "delay", Ms = Math.Clamp(wait, 0, 5000) });
                continue;
            }

            if (!component.TryGetProperty("keyboard", out var keyboard))
                continue;
            var usage = Usage(keyboard, "hidUsage");
            if (usage == 0)
                usage = Usage(keyboard, "code");
            var vk = IsModifier(usage) ? ModifierVk(usage) : HidToVk(usage);
            if (vk == 0)
                continue;
            var down = !keyboard.TryGetProperty("isDown", out var flag) || flag.ValueKind != JsonValueKind.False;
            steps.Add(new MacroStep { Op = "key", Vk = vk, Down = down });
        }

        return steps.Count > 0;
    }

    private static string? MapG604Slot(string slot)
    {
        var id = slot.Replace("g604_", "", StringComparison.OrdinalIgnoreCase)
            .Replace("_m1", "", StringComparison.OrdinalIgnoreCase)
            .Replace("_shifted", "", StringComparison.OrdinalIgnoreCase);
        return id switch
        {
            "g1" => "left",
            "g2" => "right",
            "g3" => "middle",
            "g4" => "g4",
            "g5" => "g5",
            "g6" => "g6",
            "g7" => "g7",
            "g8" => "g8",
            "g9" => "g9",
            "g10" => "dpi-down",
            "g11" => "dpi-up",
            "g12" => "g12",
            "g13" => "g13",
            "g14" => "g-shift",
            "scroll1" => "scroll-up",
            "scroll2" => "scroll-down",
            "scroll_left" or "tiltleft" or "tilt_left" => "g12",
            "scroll_right" or "tiltright" or "tilt_right" => "g13",
            _ => null,
        };
    }

    public static IReadOnlyList<(string Name, string ForegroundExe, Dictionary<string, JsonElement> Settings)> Plan(
        IReadOnlyList<ManufacturerImportItem> items,
        IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var planned = new List<(string Name, string ForegroundExe, Dictionary<string, JsonElement> Settings)>();
        foreach (var parent in items.Where(item => item.CompleteProfile || string.IsNullOrWhiteSpace(item.ParentId)))
        {
            var children = items.Where(item => item.ParentId == parent.Id).ToList();
            var parentOn = wanted.Contains(parent.Id);
            var selectedChildren = children.Where(item => wanted.Contains(item.Id)).ToList();
            if (parentOn && parent.CompleteProfile)
            {
                planned.Add((parent.Name, parent.ForegroundExe, parent.Settings));
                continue;
            }

            if (selectedChildren.Count == 0 && !parentOn)
                continue;

            var settings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (parentOn)
            {
                foreach (var pair in parent.Settings)
                    settings[pair.Key] = pair.Value;
            }

            foreach (var child in selectedChildren)
            {
                foreach (var pair in child.Settings)
                    settings[pair.Key] = pair.Value;
            }

            if (settings.Count == 0 && !parent.CompleteProfile && parentOn)
            {
                foreach (var pair in parent.Settings)
                    settings[pair.Key] = pair.Value;
            }

            if (settings.Count == 0 && selectedChildren.Count == 0)
                continue;
            planned.Add((parent.Name, parent.ForegroundExe, settings));
        }

        return planned;
    }

    private static Dictionary<string, JsonElement> FilterKeys(Dictionary<string, JsonElement> source, params string[] keys)
    {
        var copy = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
        {
            if (source.TryGetValue(key, out var value))
                copy[key] = value;
        }

        return copy;
    }

    private static string DisplayAppName(string name) => name switch
    {
        "APPLICATION_NAME_DESKTOP" => "Desktop",
        _ => string.IsNullOrWhiteSpace(name) ? "Application" : name,
    };

    private static bool IsDefaultProfileName(string name) =>
        string.IsNullOrWhiteSpace(name) || name.Equals("PROFILE_NAME_DEFAULT", StringComparison.OrdinalIgnoreCase);

    private static string FirstPath(JsonElement app)
    {
        foreach (var key in new[] { "applicationPath", "path", "exePath" })
        {
            var value = Text(app, key);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        if (app.TryGetProperty("userPaths", out var paths) && paths.ValueKind == JsonValueKind.Array)
        {
            foreach (var path in paths.EnumerateArray())
            {
                var value = path.ValueKind == JsonValueKind.String ? path.GetString() : Text(path, "path");
                if (!string.IsNullOrWhiteSpace(value))
                    return value!;
            }
        }

        return "";
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static int Usage(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return 0;
        return Usage(value);
    }

    private static int Usage(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
            return parsed;
        return 0;
    }

    private static int Mods(IEnumerable<int> modifiers)
    {
        var mods = 0;
        foreach (var modifier in modifiers)
        {
            if (modifier is 224 or 228)
                mods |= HostMacros.ModCtrl;
            else if (modifier is 226 or 230)
                mods |= HostMacros.ModAlt;
            else if (modifier is 225 or 229)
                mods |= HostMacros.ModShift;
        }

        return mods;
    }

    private static bool HasWin(IEnumerable<int> modifiers) => modifiers.Any(item => item is 227 or 231);
    private static bool IsModifier(int usage) => usage is >= 224 and <= 231;
    private static int ModifierVk(int usage) => usage switch
    {
        224 => 0xA2,
        225 => 0xA0,
        226 => 0xA4,
        227 => 0x5B,
        228 => 0xA3,
        229 => 0xA1,
        230 => 0xA5,
        231 => 0x5C,
        _ => 0,
    };

    private static int HidToVk(int usage) => usage switch
    {
        >= 4 and <= 29 => 0x41 + (usage - 4),
        >= 30 and <= 38 => 0x31 + (usage - 30),
        39 => 0x30,
        40 => 0x0D,
        41 => 0x1B,
        42 => 0x08,
        43 => 0x09,
        44 => 0x20,
        45 => 0xBD,
        46 => 0xBB,
        47 => 0xDB,
        48 => 0xDD,
        49 => 0xDC,
        51 => 0xBA,
        52 => 0xDE,
        53 => 0xC0,
        54 => 0xBC,
        55 => 0xBE,
        56 => 0xBF,
        57 => 0x14,
        >= 58 and <= 69 => 0x70 + (usage - 58),
        70 => 0x2C,
        71 => 0x91,
        72 => 0x13,
        73 => 0x2D,
        74 => 0x24,
        75 => 0x21,
        76 => 0x2E,
        77 => 0x23,
        78 => 0x22,
        79 => 0x27,
        80 => 0x25,
        81 => 0x28,
        82 => 0x26,
        83 => 0x90,
        >= 84 and <= 93 => usage == 84 ? 0x6F : usage == 85 ? 0x6A : usage == 86 ? 0x6D : usage == 87 ? 0x6B : usage == 88 ? 0x6E : 0x60 + (usage - 89),
        101 => 0x2F,
        _ => 0,
    };

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static double ParseDouble(string text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value, HubJsonOptions.Indented);

    private static class WinSqlite
    {
        private const int Ok = 0;
        private const int Row = 100;
        private const int ReadOnly = 1;

        public static bool TryReadText(string path, string sql, out string text)
        {
            text = "";
            var status = sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out var db, ReadOnly, IntPtr.Zero);
            if (status != Ok)
            {
                if (db != IntPtr.Zero)
                    sqlite3_close_v2(db);
                return false;
            }

            try
            {
                if (sqlite3_prepare_v2(db, Encoding.UTF8.GetBytes(sql + "\0"), -1, out var statement, IntPtr.Zero) != Ok)
                    return false;
                try
                {
                    if (sqlite3_step(statement) != Row)
                        return false;
                    var bytes = sqlite3_column_bytes(statement, 0);
                    var pointer = sqlite3_column_blob(statement, 0);
                    if (pointer == IntPtr.Zero || bytes <= 0)
                    {
                        var utf8 = sqlite3_column_text(statement, 0);
                        if (utf8 == IntPtr.Zero)
                            return false;
                        text = Marshal.PtrToStringUTF8(utf8) ?? "";
                        return text.Length > 0;
                    }

                    var buffer = new byte[bytes];
                    Marshal.Copy(pointer, buffer, 0, bytes);
                    text = Encoding.UTF8.GetString(buffer);
                    return text.Length > 0;
                }
                finally
                {
                    sqlite3_finalize(statement);
                }
            }
            finally
            {
                sqlite3_close_v2(db);
            }
        }

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] fileName, out IntPtr db, int flags, IntPtr vfs);

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr statement, IntPtr tail);

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr statement);

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr statement);

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr statement, int column);
    }
}

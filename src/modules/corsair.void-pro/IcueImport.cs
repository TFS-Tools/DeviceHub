using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.VoidPro;

// Equalizer presets and profiles of Corsair iCUE.
public sealed class IcueImport : ModuleImport
{
    public override IEnumerable<ManufacturerImportItem> Scan()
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

    private static double ParseDouble(string text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value, HubJsonOptions.Indented);
}

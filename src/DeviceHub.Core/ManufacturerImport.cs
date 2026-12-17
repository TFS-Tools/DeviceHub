using System.Text.Json;

namespace DeviceHub.Core;

public static class ManufacturerImport
{
    public static IReadOnlyList<ManufacturerImportItem> Scan(LoadedModule module) =>
        ModuleParts.Import(module)?.Scan().ToList() ?? [];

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
}

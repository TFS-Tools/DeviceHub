using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

// What the profile asks for, in the values of the light chip.
public static class GpuLight
{
    public const string KeepCurrent = "Keep current";

    private sealed record Effect(string Name, int Id, bool Colored = false, bool Moving = false, bool Directed = false);

    private static readonly Effect[] Known =
    [
        new("Off", 0),
        new("Static", 1, Colored: true),
        new("Breathing", 2, Colored: true, Moving: true),
        new("Flashing", 3, Colored: true, Moving: true),
        new("Color cycle", 4, Moving: true),
        new("Rainbow", 5, Moving: true, Directed: true),
    ];

    // The position counts from the slow end, the chip from the fast one.
    public static readonly string[] Speeds = ["Slowest", "Slow", "Normal", "Fast", "Fastest"];
    public static readonly string[] Directions = ["Forward", "Reverse"];
    public static readonly string[] Effects = [KeepCurrent, .. Known.Select(item => item.Name)];

    // Null leaves the light alone.
    public static LightState? Wanted(JsonElement settings, LightState now)
    {
        if (Find(Text(settings, "gpuLight")) is not { } effect)
            return null;
        var speed = Array.IndexOf(Speeds, Text(settings, "gpuLightSpeed"));
        var color = Part("gpuLightR") + Part("gpuLightG") + Part("gpuLightB");
        return new LightState(
            0,
            effect.Id,
            effect.Moving ? Speeds.Length - 1 - (speed < 0 ? 2 : speed) : 0,
            effect.Directed && Text(settings, "gpuLightDirection") == "Reverse" ? 1 : 0,
            effect.Colored ? string.Concat(Enumerable.Repeat(color, now.Colors.Length / 6)) : now.Colors);

        string Part(string key) =>
            (settings.TryGetProperty(key, out var element) && HubJson.TryInt32(element, out var number) ? Math.Clamp(number, 0, 255) : 255).ToString("X2");
    }

    public static string Describe(LightState light)
    {
        var effect = Known.FirstOrDefault(item => item.Id == light.Effect);
        if (light.Direct != 0 || effect is null)
            return "Set by another program";
        return effect.Colored ? effect.Name + " #" + light.Colors[..6] : effect.Name;
    }

    public static bool Uses(string? effectName, string key) => Find(effectName) is { } effect && key switch
    {
        "gpuLightR" or "gpuLightG" or "gpuLightB" => effect.Colored,
        "gpuLightSpeed" => effect.Moving,
        "gpuLightDirection" => effect.Directed,
        _ => true,
    };

    private static Effect? Find(string? name) => Known.FirstOrDefault(item => item.Name == name);

    private static string? Text(JsonElement settings, string key) =>
        settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
}

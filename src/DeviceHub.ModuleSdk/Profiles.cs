using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeviceHub.ModuleSdk;

// Data that modules and DeviceHub both write into profiles.
public sealed class MacroStep
{
    public string Op { get; set; } = "";
    public int Vk { get; set; }
    public bool Down { get; set; } = true;
    public int Ms { get; set; }
    public string Button { get; set; } = "";
    // Numpad Enter shares VK_RETURN with the main Enter key. Ext marks the numpad key.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Ext { get; set; }
}

public sealed class HostMacro
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Repeat { get; set; } = "once";
    public List<MacroStep> Steps { get; set; } = [];
}

public static class HubJsonOptions
{
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}

public static class ReportRate
{
    // Takes Hz or milliseconds and returns the closest interval a mouse offers.
    public static int NormalizeMs(int value)
    {
        if (value <= 0)
            return 2;
        if (value >= 100)
            value = (int)Math.Round(1000.0 / value);
        int[] allowed = [1, 2, 4, 8];
        return allowed.MinBy(item => Math.Abs(item - value));
    }
}

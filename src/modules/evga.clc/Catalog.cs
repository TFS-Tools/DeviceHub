using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.EvgaClc;

public static class ClcCatalog
{
    public static FeatureCatalog Build() => new()
    {
        Pages =
        [
            Page("details", "Details",
                Field("liquidTemp", "Liquid temperature", "telemetry"),
                Field("cpuTemp", "Direct CPU", "telemetry", hint: "Motherboard package temperature. The CLC USB packet does not carry this sensor."),
                Field("fanRpm", "Fan speed", "telemetry"),
                Field("pumpRpm", "Pump speed", "telemetry")),
            Page("cooling", "Cooling",
                Field("fanMode", "Fan control", "fan-mode", hint: "Click to switch. Static holds one duty. Curve follows liquid temperature. Settings are not stored on the cooler."),
                Field("pumpDuty", "Pump duty %", "int", min: ClcFacts.PumpMin, max: ClcFacts.PumpMax),
                Field("fanDuty", "Static fan %", "int", min: ClcFacts.FanMin, max: ClcFacts.FanMax, hint: "Used when fan control is static."),
                Field("fanCurve", "Temperature curve", "fan-curve", min: ClcFacts.FanMin, max: ClcFacts.FanMax, hint: "Six liquid-temperature points. Used when fan control is curve. Temperatures must increase so the cooler does not hunt."),
                Field("apply", "Apply cooling", "command")),
            Page("lighting", "Lighting",
                Field("lightMode", "Logo", "choice", ["fixed", "rainbow", "off"], hint: "Off is a true blackout. Fixed sends a solid color and stops rainbow."),
                Field("lightR", "Red", "int", min: 0, max: 255),
                Field("lightG", "Green", "int", min: 0, max: 255),
                Field("lightB", "Blue", "int", min: 0, max: 255),
                Field("apply-light", "Apply lighting", "command")),
        ],
    };

    private static FeaturePage Page(string id, string title, params SettingField[] fields) =>
        new() { Id = id, Title = title, Fields = fields.ToList() };

    private static SettingField Field(string key, string label, string kind, List<string>? choices = null, int? min = null, int? max = null, bool profileScoped = true, string? hint = null) =>
        new()
        {
            Key = key,
            Label = label,
            Kind = kind,
            Choices = choices ?? [],
            Min = min,
            Max = max,
            ProfileScoped = profileScoped,
            Hint = hint,
        };
}

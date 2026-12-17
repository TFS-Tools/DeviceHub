using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public static class TufGpuCatalog
{
    public static FeatureCatalog Build() => new()
    {
        Pages =
        [
            Page("details", "Details",
                Field("gpuName", "GPU", "telemetry"),
                Field("driver", "Driver", "telemetry"),
                Field("gpuTemp", "GPU temperature", "telemetry"),
                Field("gpuClock", "Graphics clock", "telemetry"),
                Field("memClock", "Memory clock", "telemetry"),
                Field("power", "Utilization", "telemetry"),
                Field("fanRpm", "Side fans", "telemetry"),
                Field("fanRpm2", "Center fan", "telemetry")),
            Page("fans", "Fans",
                Field("fanRpm", "Side fans", "telemetry"),
                Field("fanRpm2", "Center fan", "telemetry"),
                Field("gpuZeroDb", "0 dB mode", "bool", hint: "Lets the card stop all fans while the GPU is cool. The card starts them itself when it gets warm. From 70 °C they run at 30% or more until it is below 60 °C, from 85 °C at 100%. When DeviceHub closes, the fans go back to automatic."),
                Field("gpuFanMode", "Fan control", "fan-mode", hint: "All three fans are linked. Static holds one duty on them. Curve follows GPU temperature. Clock and voltage stay locked."),
                Field("gpuFanDuty", "Static fan %", "int", min: TufGpuFacts.FanOff, max: TufGpuFacts.FanMax, hint: "All fans use this duty when control is static. 0% leaves them to the card, which stops them while it is cool. The next step is 30%. From 85 °C all fans run at 100%."),
                Field("gpuFanCurve", "Temperature curve", "fan-curve", min: TufGpuFacts.FanOff, max: TufGpuFacts.FanMax, hint: "All fans follow this curve. 0% leaves them to the card, which stops them while it is cool. Values between 1% and 29% snap to 0% or 30%. At 70 °C and above the minimum is 30%."),
                Field("apply", "Apply fans", "command")),
            Page("lighting", "Lighting",
                Choice("gpuLight", "GPU light", "Set directly on the card and kept in this profile. Do not set the light in GPU Tweak III or Armoury Crate at the same time. The card shows its own light again after a full power-off.",
                    GpuLight.Effects),
                Field("gpuLightR", "Red", "int", 0, 255),
                Field("gpuLightG", "Green", "int", 0, 255),
                Field("gpuLightB", "Blue", "int", 0, 255),
                Choice("gpuLightSpeed", "Speed", "", GpuLight.Speeds),
                Choice("gpuLightDirection", "Direction", "", GpuLight.Directions),
                Field("gpuLightStatus", "Light on the card", "telemetry")).OnlyWith("gpuLightReady"),
            Page("tuning", "Tuning",
                Field("oc", "Clock and voltage", "locked", hint: "Clock and voltage writes are not enabled.")),
        ],
    };

    private static FeaturePage Page(string id, string title, params SettingField[] fields) =>
        new() { Id = id, Title = title, Fields = fields.ToList() };

    private static FeaturePage OnlyWith(this FeaturePage page, string key)
    {
        page.NeedsValue = key;
        return page;
    }

    private static SettingField Choice(string key, string label, string hint, params string[] choices) =>
        new() { Key = key, Label = label, Kind = "choice", Hint = hint, Choices = choices.ToList() };

    private static SettingField Field(string key, string label, string kind, int? min = null, int? max = null, bool profileScoped = true, string? hint = null) =>
        new()
        {
            Key = key,
            Label = label,
            Kind = kind,
            Min = min,
            Max = max,
            ProfileScoped = profileScoped,
            Hint = hint,
        };
}

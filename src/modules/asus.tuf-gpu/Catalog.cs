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
                Field("fanRpm", "Fan speed", "telemetry")),
            Page("fans", "Fans",
                Field("gpuZeroDb", "0 dB mode", "bool", hint: "Stops both fans. If the GPU reaches 70 °C, 0 dB turns off and both fans go to 30%."),
                Field("gpuFanMode", "Fan control", "fan-mode", hint: "Static holds one duty on both fans. Curve follows GPU temperature. Clock and voltage stay locked."),
                Field("gpuFanDuty", "Static fan %", "int", min: TufGpuFacts.FanOff, max: TufGpuFacts.FanMax, hint: "Both fans use this duty when control is static. 0% is off (0 dB). The next step is 30%."),
                Field("gpuFanCurve", "Temperature curve", "fan-curve", min: TufGpuFacts.FanOff, max: TufGpuFacts.FanMax, hint: "Both fans follow this curve. 0% is off. Values between 1% and 29% snap to 0% or 30%. At 70 °C and above the minimum is 30%."),
                Field("apply", "Apply fans", "command")),
            Page("tuning", "Tuning",
                Field("oc", "Clock and voltage", "locked", hint: "Clock and voltage writes are not enabled.")),
        ],
    };

    private static FeaturePage Page(string id, string title, params SettingField[] fields) =>
        new() { Id = id, Title = title, Fields = fields.ToList() };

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

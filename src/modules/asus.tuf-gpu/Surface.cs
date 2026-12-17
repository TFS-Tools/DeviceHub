using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public sealed class GpuSurface : ModuleSurface
{
    public override IReadOnlyList<string> Pictures(string? viewId, string product) => ["tuf-5080.png"];

    public override void ApplyProfileContext(Dictionary<string, string> values, IReadOnlyDictionary<string, string> profileText, IReadOnlyDictionary<string, bool> profileFlags)
    {
        if (profileText.TryGetValue("gpuLight", out var effect))
            values["gpuLight"] = effect;
    }

    public override IReadOnlyList<string> SettingBlockedBy(string key, IReadOnlyDictionary<string, string> values)
    {
        if (!key.StartsWith("gpuLight", StringComparison.Ordinal) || key is "gpuLight" or "gpuLightStatus")
            return [];
        var effect = values.TryGetValue("gpuLight", out var chosen) ? chosen : GpuLight.KeepCurrent;
        return GpuLight.Uses(effect, key) ? [] : [effect];
    }
}

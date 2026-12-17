using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.EvgaClc;

public sealed class ClcSurface : ModuleSurface
{
    public override IReadOnlyList<string> Pictures(string? viewId, string product) => ["clc.png"];
}

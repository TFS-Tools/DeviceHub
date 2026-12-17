using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.StandardKeyboard;

public sealed class KeyboardSurface : ModuleSurface
{
    public override IReadOnlyList<string> Pictures(string? viewId, string product) => product.Contains("K200", StringComparison.OrdinalIgnoreCase) ? ["k200.jpg"] : [];
}

using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public static class TufGpuLayout
{
    public static DeviceLayout Build() => new()
    {
        Width = 900,
        Height = 360,
        Views =
        [
            new LayoutView
            {
                Id = "card",
                Title = "GPU",
                Width = 900,
                Height = 360,
                Photo = true,
                Targets =
                [
                    new HitTarget { ControlId = "fans", Label = "Fans", X = 80, Y = 80, W = 220, H = 180, Programmable = false },
                ],
            },
        ],
    };
}

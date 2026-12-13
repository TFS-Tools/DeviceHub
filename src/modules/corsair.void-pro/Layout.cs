using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.VoidPro;

public static class VoidLayout
{
    public static DeviceLayout Build() => new()
    {
        Width = 873,
        Height = 817,
        Views =
        [
            new LayoutView
            {
                Id = "side",
                Title = "Left",
                Width = 873,
                Height = 817,
                Photo = true,
                Targets =
                [
                    new HitTarget { ControlId = "power", Label = "Power", X = 700, Y = 500, W = 72, H = 58 },
                    new HitTarget { ControlId = "mute", Label = "Mic boom", X = 688, Y = 578, W = 72, H = 64, Programmable = false },
                    new HitTarget { ControlId = "volume", Label = "Volume wheel", X = 748, Y = 728, W = 70, H = 56 },
                ],
            },
        ],
    };
}

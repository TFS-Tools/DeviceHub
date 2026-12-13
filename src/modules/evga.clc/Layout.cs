using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.EvgaClc;

public static class ClcLayout
{
    public static DeviceLayout Build() => new()
    {
        Width = 480,
        Height = 500,
        Views =
        [
            new LayoutView
            {
                Id = "block",
                Title = "Cooler",
                Width = 480,
                Height = 500,
                Photo = true,
            },
        ],
    };
}

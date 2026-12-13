using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

public static class MonitorLayout
{
    public static DeviceLayout Build() => new()
    {
        Width = 720,
        Height = 320,
        Views =
        [
            new LayoutView
            {
                Id = "front",
                Title = "Display",
                Width = 720,
                Height = 320,
                Photo = true,
            },
        ],
    };
}

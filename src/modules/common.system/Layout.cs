using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.SystemBoard;

public static class SystemLayout
{
    public static DeviceLayout Build() => new()
    {
        Width = 720,
        Height = 320,
        Views =
        [
            new LayoutView
            {
                Id = "board",
                Title = "System",
                Width = 720,
                Height = 320,
                Photo = true,
            },
        ],
    };
}

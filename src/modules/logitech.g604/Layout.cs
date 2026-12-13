using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

public static class G604Layout
{
    public static DeviceLayout Build() => new()
    {
        Width = 1400,
        Height = 2262,
        Views =
        [
            new LayoutView
            {
                Id = "top",
                Title = "Top",
                Width = 1400,
                Height = 2262,
                Photo = true,
                Targets =
                [
                    Hit("left", "Main click", 400, 320, 350, 600),
                    Hit("right", "Secondary click", 875, 320, 390, 600),
                    Hit("dpi-up", "DPI up", 232, 400, 118, 146),
                    Hit("dpi-down", "DPI down", 218, 548, 132, 152),
                    Hit("scroll-up", "Scroll up", 762, 358, 88, 50),
                    Hit("middle", "Wheel click", 762, 408, 88, 218),
                    Hit("scroll-down", "Scroll down", 762, 626, 88, 50),
                    Hit("g12", "Scroll left", 655, 500, 70, 100),
                    Hit("g13", "Scroll right", 898, 500, 70, 100),
                    Hit("g-shift", "G-shift", 772, 800, 80, 84),
                ],
            },
            new LayoutView
            {
                Id = "side",
                Title = "Side",
                Width = 1190,
                Height = 2800,
                Photo = true,
                Targets =
                [
                    Hit("g6", "G6", 555, 1080, 220, 115),
                    Hit("g9", "G9", 745, 1055, 220, 115),
                    Hit("g5", "G5", 600, 1382, 220, 120),
                    Hit("g8", "G8", 790, 1382, 220, 120),
                    Hit("g4", "G4", 600, 1692, 220, 120),
                    Hit("g7", "G7", 790, 1716, 220, 120),
                ],
            },
        ],
    };

    private static HitTarget Hit(string id, string label, double x, double y, double w, double h) =>
        new() { ControlId = id, Label = label, X = x, Y = y, W = w, H = h };
}

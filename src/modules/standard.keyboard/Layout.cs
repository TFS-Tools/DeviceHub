using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.StandardKeyboard;

public static class StandardKeyboardLayout
{
    public const double Width = 1140;
    public const double Height = 390;

    public static DeviceLayout Build() => new()
    {
        Width = Width,
        Height = Height,
        Views =
        [
            new LayoutView
            {
                Id = "keys",
                Title = "Keys",
                Width = Width,
                Height = Height,
                Photo = false,
                Targets = Keys(),
            },
        ],
    };

    public static List<HitTarget> Keys()
    {
        const double u = 46;
        const double gap = 6;
        var keys = new List<HitTarget>();
        void Add(string id, string label, double x, double y, double w = u, double h = u) =>
            keys.Add(new HitTarget
            {
                ControlId = id,
                Label = label,
                X = x,
                Y = y,
                W = w,
                H = h,
            });

        double X(int col, double extra = 0) => 12 + col * (u + gap) + extra;
        double Y(int row) => 12 + row * (u + gap);

        Add("key-1B", "Esc", X(0), Y(0));
        for (var i = 0; i < 12; i++)
            Add("key-" + (0x70 + i).ToString("X2"), "F" + (i + 1), X(2 + i), Y(0));

        string[] digits = ["`", "1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "-", "="];
        int[] digitVk = [0xC0, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x30, 0xBD, 0xBB];
        for (var i = 0; i < digits.Length; i++)
            Add("key-" + digitVk[i].ToString("X2"), digits[i], X(i), Y(1));
        Add("key-08", "Back", X(13), Y(1), u * 2 + gap);

        Add("key-09", "Tab", X(0), Y(2), u * 1.5 + gap / 2);
        string[] row2 = ["Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P", "[", "]", "\\"];
        int[] row2Vk = [0x51, 0x57, 0x45, 0x52, 0x54, 0x59, 0x55, 0x49, 0x4F, 0x50, 0xDB, 0xDD, 0xDC];
        for (var i = 0; i < row2.Length; i++)
            Add("key-" + row2Vk[i].ToString("X2"), row2[i], X(0, u * 1.5 + gap) + i * (u + gap), Y(2));

        Add("key-14", "Caps", X(0), Y(3), u * 1.75 + gap);
        string[] row3 = ["A", "S", "D", "F", "G", "H", "J", "K", "L", ";", "'"];
        int[] row3Vk = [0x41, 0x53, 0x44, 0x46, 0x47, 0x48, 0x4A, 0x4B, 0x4C, 0xBA, 0xDE];
        for (var i = 0; i < row3.Length; i++)
            Add("key-" + row3Vk[i].ToString("X2"), row3[i], X(0, u * 1.75 + gap * 1.5) + i * (u + gap), Y(3));
        Add("key-0D", "Enter", X(0, u * 1.75 + gap * 1.5) + 11 * (u + gap), Y(3), u * 2.25);

        Add("key-A0", "Shift", X(0), Y(4), u * 2.25 + gap);
        string[] row4 = ["Z", "X", "C", "V", "B", "N", "M", ",", ".", "/"];
        int[] row4Vk = [0x5A, 0x58, 0x43, 0x56, 0x42, 0x4E, 0x4D, 0xBC, 0xBE, 0xBF];
        for (var i = 0; i < row4.Length; i++)
            Add("key-" + row4Vk[i].ToString("X2"), row4[i], X(0, u * 2.25 + gap * 2) + i * (u + gap), Y(4));
        Add("key-A1", "Shift", X(0, u * 2.25 + gap * 2) + 10 * (u + gap), Y(4), u * 2.75);

        Add("key-A2", "Ctrl", X(0), Y(5), u * 1.4);
        Add("key-5B", "Win", X(0, u * 1.4 + gap), Y(5), u * 1.2);
        Add("key-A4", "Alt", X(0, u * 2.6 + gap * 2), Y(5), u * 1.2);
        Add("key-20", "Space", X(0, u * 3.8 + gap * 3), Y(5), u * 6.2);
        Add("key-A5", "Alt", X(0, u * 10 + gap * 4), Y(5), u * 1.2);
        Add("key-5C", "Win", X(0, u * 11.2 + gap * 5), Y(5), u * 1.2);
        Add("key-5D", "Menu", X(0, u * 12.4 + gap * 6), Y(5), u * 1.2);
        Add("key-A3", "Ctrl", X(0, u * 13.6 + gap * 7), Y(5), u * 1.4);

        var nav = X(16);
        Add("key-2D", "Ins", nav, Y(1));
        Add("key-24", "Home", nav + u + gap, Y(1));
        Add("key-21", "PgUp", nav + 2 * (u + gap), Y(1));
        Add("key-2E", "Del", nav, Y(2));
        Add("key-23", "End", nav + u + gap, Y(2));
        Add("key-22", "PgDn", nav + 2 * (u + gap), Y(2));
        Add("key-26", "↑", nav + u + gap, Y(4));
        Add("key-25", "←", nav, Y(5));
        Add("key-28", "↓", nav + u + gap, Y(5));
        Add("key-27", "→", nav + 2 * (u + gap), Y(5));
        return keys;
    }
}

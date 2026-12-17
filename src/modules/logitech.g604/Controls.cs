namespace DeviceHub.Modules.G604;

// Control map for the G604 button listener (HID++ feature 0x8110).
//
// Numbering comes straight from the LG G HUB depot so DeviceHub speaks the same
// language as the hardware:
//   - devices_0002.json: mouseButtonControls.buttonCount = 13,
//     scrollControls = { scrollUp: 15, scrollDown: 14 }.
//   - metadata.json slot map: g1=left, g2=right, g3=middle, g4..g9 side buttons,
//     g10/g11 = DPI buttons, g12/g13 = thumb/tilt, scroll1/scroll2 = wheel up/down.
//
// G HUB inputId 1..13 therefore map to listener bits 0..12 in order, and the two
// scroll control ids (14 = down, 15 = up) sit at bits 13 and 14. Bit 15 is unused.
public static class G604Controls
{
    public static readonly string[] Bits =
    [
        "left", "right", "middle", "g4", "g5", "g6", "g7", "g8", "g9",
        "dpi-down", "dpi-up", "g12", "g13",
    ];

    private static readonly (int Index, string Name)[] ScrollBits =
    [
        (13, "scroll-down"),
        (14, "scroll-up"),
    ];

    // 0x8110 remap table: byte i is the native button that physical control i
    // emits to Windows. 0 = emit nothing natively; the listener still reports it.
    // The factory table is the identity (01 02 03 ...).
    //
    // Software mode keeps left/right native and silences everything else, so
    // DeviceHub alone plays those controls (bound action or default). The wheel
    // is diverted separately through 0x2121 and replayed.
    public static byte[] DivertMap()
    {
        var map = new byte[16];
        map[0] = 1;
        map[1] = 2;
        return map;
    }

    public static string DivertMapHex() => Convert.ToHexString(DivertMap());

    public static byte[] NativeMap()
    {
        var map = new byte[16];
        for (var index = 0; index < map.Length; index++)
            map[index] = (byte)(index + 1);
        return map;
    }

    public static string Label(string controlId) => controlId switch
    {
        "left" => "Left click",
        "right" => "Right click",
        "middle" => "Middle click",
        "scroll-up" => "Scroll up",
        "scroll-down" => "Scroll down",
        "g12" or "scroll-left" => "Back",
        "g13" or "scroll-right" => "Forward",
        "dpi-up" => "DPI up",
        "dpi-down" => "DPI down",
        "g4" or "g5" or "g6" or "g7" or "g8" or "g9" => "None",
        "g-shift" => "G-shift",
        "wheel-mode" => "Wheel mode",
        "profile" => "Profile",
        _ => "Unassigned",
    };

    public static string? HostAction(string controlId) => controlId switch
    {
        "middle" => "middle-click",
        "dpi-up" => "dpi-up",
        "dpi-down" => "dpi-down",
        "scroll-up" => "scroll-up",
        "scroll-down" => "scroll-down",
        "g12" or "scroll-left" => "mouse-back",
        "g13" or "scroll-right" => "mouse-forward",
        _ => null,
    };

    public static IReadOnlyList<string> FromMask(int mask)
    {
        var pressed = new List<string>();
        for (var bit = 0; bit < Bits.Length; bit++)
        {
            if ((mask & (1 << bit)) != 0)
                pressed.Add(Bits[bit]);
        }

        foreach (var (index, name) in ScrollBits)
        {
            if ((mask & (1 << index)) != 0)
                pressed.Add(name);
        }

        return pressed;
    }

    public static int ReadMask(byte[] report)
    {
        if (report.Length < 6)
            return 0;
        return (report[4] << 8) | report[5];
    }

    // 0x1D4B event 0 (software id 0): the mouse was switched on or is back in reach.
    public static bool IsReconnect(byte[] report, int featureIndex) =>
        report.Length > 4 && report[0] == 0x11 && report[2] == featureIndex && report[3] == 0x00;

    public static bool IsSpy(byte[] report, byte featureIndex) =>
        report.Length > 5 && report[0] == 0x11 && report[2] == featureIndex && (report[3] & 0xF0) == 0;
}

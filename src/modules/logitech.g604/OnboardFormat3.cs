namespace DeviceHub.Modules.G604;

public sealed record OnboardButton(int Index, string ControlId, string Summary);

public sealed record OnboardMap(int ButtonOffset, int GShiftOffset, IReadOnlyList<OnboardButton> Buttons);

public static class OnboardFormat3
{
    public const int ButtonTableOffset = 32;
    public const int GShiftTableOffset = 96;
    public const int SlotBytes = 4;
    public const int DirectoryEntryBytes = 4;
    public const int MacroAreaOffset = 160;

    // Button-table order on the G604 is the G HUB control id order (1..13, same as
    // the listener bits), followed by the wheel: the stock profile stores
    // function 0x10 (scroll down, id 14) and 0x11 (scroll up, id 15) there.
    public static readonly string[] Controls =
    [
        "left", "right", "middle", "g4", "g5", "g6", "g7", "g8", "g9",
        "dpi-down", "dpi-up", "g12", "g13", "scroll-down", "scroll-up", "button-15",
    ];

    // The onboard memory slots (profile sectors) that hold a readable format-3
    // button table, in directory order. Each entry is a sector index usable with
    // TryReadSlot / WriteRequests.
    public static IReadOnlyList<int> Slots(IReadOnlyList<string> sectorHex, int buttonCount)
    {
        var slots = new List<int>();
        if (sectorHex.Count < 2 || buttonCount is < 8 or > 16)
            return slots;
        for (var index = 1; index < sectorHex.Count; index++)
        {
            if (TryProfile(sectorHex[index], buttonCount, out _))
                slots.Add(index);
        }

        return slots;
    }

    // Decode one specific memory slot (profile sector) by its sector index.
    public static bool TryReadSlot(IReadOnlyList<string> sectorHex, int slotIndex, int buttonCount, out OnboardMap map)
    {
        map = new OnboardMap(ButtonTableOffset, GShiftTableOffset, []);
        if (slotIndex <= 0 || slotIndex >= sectorHex.Count || buttonCount is < 8 or > 16)
            return false;
        return TryProfile(sectorHex[slotIndex], buttonCount, out map);
    }

    public static bool TryRead(IReadOnlyList<string> sectorHex, int buttonCount, out OnboardMap map)
    {
        map = new OnboardMap(ButtonTableOffset, GShiftTableOffset, []);
        if (sectorHex.Count == 0 || buttonCount is < 8 or > 16)
            return false;

        var count = buttonCount;
        if (TryDirectory(sectorHex[0], out var profileIndex)
            && profileIndex > 0
            && profileIndex < sectorHex.Count
            && TryProfile(sectorHex[profileIndex], count, out var fromDirectory))
        {
            map = fromDirectory;
            return true;
        }

        for (var index = 1; index < sectorHex.Count; index++)
        {
            if (TryProfile(sectorHex[index], count, out var fromScan))
            {
                map = fromScan;
                return true;
            }
        }

        return false;
    }

    public static bool LooksLikeSlot(ReadOnlySpan<byte> slot)
    {
        if (slot.Length < SlotBytes)
            return false;
        if (slot[0] == 0xFF && slot[1] == 0xFF && slot[2] == 0xFF && slot[3] == 0xFF)
            return true;
        return slot[0] >> 4 is 0 or 1 or 2 or 8 or 9;
    }

    private static bool TryDirectory(string hex, out int profileIndex)
    {
        profileIndex = 0;
        if (!TryBytes(hex, out var bytes) || bytes.Length < DirectoryEntryBytes)
            return false;
        for (var at = 0; at + DirectoryEntryBytes <= bytes.Length - 2; at += DirectoryEntryBytes)
        {
            if (bytes[at] == 0xFF && bytes[at + 1] == 0xFF)
                return false;
            var sector = (bytes[at] << 8) | bytes[at + 1];
            var enabled = bytes[at + 2];
            if (enabled != 0 && sector > 0)
            {
                profileIndex = sector;
                return true;
            }
        }

        return false;
    }

    private static bool TryProfile(string hex, int buttonCount, out OnboardMap map)
    {
        map = new OnboardMap(ButtonTableOffset, GShiftTableOffset, []);
        if (!TryBytes(hex, out var bytes))
            return false;
        if (bytes.Length < ButtonTableOffset + (buttonCount * SlotBytes) + 2)
            return false;
        if (bytes[0] is < 1 or > 8)
            return false;

        var buttons = new List<OnboardButton>();
        var valid = 0;
        for (var index = 0; index < buttonCount; index++)
        {
            var slot = bytes.AsSpan(ButtonTableOffset + (index * SlotBytes), SlotBytes);
            if (!LooksLikeSlot(slot))
                continue;
            valid++;
            buttons.Add(new OnboardButton(index, ControlAt(index), Describe(slot)));
        }

        if (valid < Math.Max(6, buttonCount / 2))
            return false;
        map = new OnboardMap(ButtonTableOffset, GShiftTableOffset, buttons);
        return true;
    }

    public static string Describe(ReadOnlySpan<byte> slot)
    {
        if (slot.Length < SlotBytes || (slot[0] == 0xFF && slot[1] == 0xFF))
            return "Disabled";
        var behavior = slot[0] >> 4;
        return behavior switch
        {
            0 => "Macro",
            8 when slot[1] == 1 => MouseButtons((slot[2] << 8) | slot[3]),
            8 when slot[1] == 2 => KeyChord(slot[2], slot[3]),
            8 when slot[1] == 3 => Consumer((slot[2] << 8) | slot[3]),
            9 => slot[1] switch
            {
                0 => "Nothing",
                1 => "Tilt left",
                2 => "Tilt right",
                3 => "DPI up",
                4 => "DPI down",
                5 => "DPI cycle",
                6 => "DPI default",
                7 => "DPI shift",
                8 => "Next profile",
                9 => "Previous profile",
                0xA => "Cycle profile",
                0xB => "G-shift",
                0xC => "Battery status",
                0x10 => "Scroll down",
                0x11 => "Scroll up",
                _ => "Function " + slot[1],
            },
            _ => Convert.ToHexString(slot),
        };
    }

    private static string MouseButtons(int mask)
    {
        string[] names = ["Left click", "Right click", "Middle click", "Back", "Forward"];
        var parts = new List<string>();
        for (var bit = 0; bit < 16; bit++)
            if ((mask & (1 << bit)) != 0)
                parts.Add(bit < names.Length ? names[bit] : "Mouse button " + (bit + 1));
        return parts.Count == 0 ? "Nothing" : string.Join(" + ", parts);
    }

    private static string KeyChord(byte modifiers, byte usage)
    {
        string[] mods = ["Ctrl", "Shift", "Alt", "Win", "Right Ctrl", "Right Shift", "Right Alt", "Right Win"];
        var parts = new List<string>();
        for (var bit = 0; bit < 8; bit++)
            if ((modifiers & (1 << bit)) != 0)
                parts.Add(mods[bit]);
        if (usage != 0)
            parts.Add(KeyName(usage));
        return parts.Count == 0 ? "Nothing" : string.Join(" + ", parts);
    }

    // HID keyboard usage page (0x07) names.
    public static string KeyName(int usage) => usage switch
    {
        >= 0x04 and <= 0x1D => ((char)('A' + usage - 0x04)).ToString(),
        >= 0x1E and <= 0x26 => ((char)('1' + usage - 0x1E)).ToString(),
        0x27 => "0",
        0x28 => "Enter",
        0x29 => "Esc",
        0x2A => "Backspace",
        0x2B => "Tab",
        0x2C => "Space",
        0x2D => "-",
        0x2E => "=",
        0x2F => "[",
        0x30 => "]",
        0x31 => "\\",
        0x33 => ";",
        0x34 => "'",
        0x35 => "`",
        0x36 => ",",
        0x37 => ".",
        0x38 => "/",
        0x39 => "Caps Lock",
        >= 0x3A and <= 0x45 => "F" + (usage - 0x3A + 1),
        0x46 => "Print Screen",
        0x47 => "Scroll Lock",
        0x48 => "Pause",
        0x49 => "Insert",
        0x4A => "Home",
        0x4B => "Page Up",
        0x4C => "Delete",
        0x4D => "End",
        0x4E => "Page Down",
        0x4F => "Right",
        0x50 => "Left",
        0x51 => "Down",
        0x52 => "Up",
        0x53 => "Num Lock",
        0x54 => "Num /",
        0x55 => "Num *",
        0x56 => "Num -",
        0x57 => "Num +",
        0x58 => "Num Enter",
        >= 0x59 and <= 0x61 => "Num " + (usage - 0x59 + 1),
        0x62 => "Num 0",
        0x63 => "Num .",
        0x65 => "Menu",
        >= 0x68 and <= 0x73 => "F" + (usage - 0x68 + 13),
        0xE0 => "Ctrl",
        0xE1 => "Shift",
        0xE2 => "Alt",
        0xE3 => "Win",
        0xE4 => "Right Ctrl",
        0xE5 => "Right Shift",
        0xE6 => "Right Alt",
        0xE7 => "Right Win",
        _ => "Key 0x" + usage.ToString("X2"),
    };

    private static string Consumer(int usage) => usage switch
    {
        0xB5 => "Next track",
        0xB6 => "Previous track",
        0xB7 => "Stop",
        0xCD => "Play/Pause",
        0xE2 => "Mute",
        0xE9 => "Volume up",
        0xEA => "Volume down",
        0x183 => "Media player",
        0x18A => "Mail",
        0x192 => "Calculator",
        0x194 => "This PC",
        0x221 => "Search",
        0x223 => "Browser home",
        0x224 => "Browser back",
        0x225 => "Browser forward",
        0x227 => "Browser refresh",
        _ => "Media key 0x" + usage.ToString("X3"),
    };

    private static string ControlAt(int index) =>
        index >= 0 && index < Controls.Length ? Controls[index] : "button-" + index;

    private static bool TryBytes(string hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex) || hex.Length % 2 != 0)
            return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

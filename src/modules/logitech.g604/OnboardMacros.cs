using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

public sealed record OnboardPlan(
    int SectorIndex,
    byte[] Sector,
    IReadOnlyList<string> OnboardControls,
    IReadOnlyList<string> SkippedControls);

public static class OnboardMacros
{
    // Build the complete profile sector for one onboard memory slot from a
    // DeviceHub profile, the way G HUB copies a profile onto the mouse: report
    // rate, DPI stages and every button. Controls without a binding get the same
    // default DeviceHub plays in software mode. Bindings the mouse cannot store
    // (headset actions, app launches, toggles) are disabled and listed as skipped.
    public static bool TryPlanCopy(
        string? profileJson,
        IReadOnlyList<string> sectors,
        int slot,
        int buttonCount,
        int sectorSize,
        out OnboardPlan plan)
    {
        plan = new OnboardPlan(0, [], [], []);
        if (slot <= 0 || slot >= sectors.Count || !TryBytes(sectors[slot], out var source) || source.Length < 4 || source[0] is < 1 or > 8)
            return false;
        var count = buttonCount is >= 8 and <= 16 ? buttonCount : 16;
        var size = sectorSize is > 0 and <= 4096 ? sectorSize : source.Length;
        var tableEnd = OnboardFormat3.ButtonTableOffset + (count * OnboardFormat3.SlotBytes);
        if (size < tableEnd + 2)
            return false;

        var sector = new byte[size];
        Array.Fill(sector, (byte)0xFF);
        source.AsSpan(0, Math.Min(source.Length, size - 2)).CopyTo(sector);
        if (!TrySettings(profileJson, out var settings))
            settings = default;

        WriteRate(sector, settings);
        WriteDpi(sector, settings);

        var onboard = new List<string>();
        var skipped = new List<string>();
        var sequences = new List<(int Index, byte[] Bytes, string Control)>();
        for (var index = 0; index < count && index < OnboardFormat3.Controls.Length; index++)
        {
            var control = OnboardFormat3.Controls[index];
            if (control is "left" or "right")
            {
                WriteSlot(sector, index, [0x80, 0x01, 0x00, control == "left" ? (byte)0x01 : (byte)0x02]);
                continue;
            }

            if (Disabled(settings, control))
            {
                WriteSlot(sector, index, [0xFF, 0xFF, 0xFF, 0xFF]);
                onboard.Add(control);
                continue;
            }

            if (ActionSlot(BindingAction(settings, control)) is { } builtIn)
            {
                WriteSlot(sector, index, builtIn);
                onboard.Add(control);
                continue;
            }

            if (!TryAssignment(settings, control, out var steps, out var repeat, out var lane))
            {
                if (ActionSlot(G604Controls.HostAction(control)) is { } fallback)
                    WriteSlot(sector, index, fallback);
                else if (G604Controls.Bits.Contains(control))
                    WriteSlot(sector, index, [0xFF, 0xFF, 0xFF, 0xFF]);
                continue;
            }

            if (lane == Lane.Host || !TryStore(steps, repeat, out var stored, out var sequence))
            {
                WriteSlot(sector, index, [0xFF, 0xFF, 0xFF, 0xFF]);
                skipped.Add(control);
                continue;
            }

            if (stored is not null)
            {
                WriteSlot(sector, index, stored);
                onboard.Add(control);
                continue;
            }

            sequences.Add((index, sequence!, control));
        }

        // Stored macros live in this slot's own sector after the button tables.
        var cursor = OnboardFormat3.MacroAreaOffset;
        if (sequences.Count > 0)
            sector.AsSpan(cursor, size - 2 - cursor).Fill(0xFF);
        foreach (var item in sequences)
        {
            if (cursor + item.Bytes.Length > size - 2)
            {
                WriteSlot(sector, item.Index, [0xFF, 0xFF, 0xFF, 0xFF]);
                skipped.Add(item.Control);
                continue;
            }

            item.Bytes.CopyTo(sector.AsSpan(cursor));
            WriteSlot(sector, item.Index, [0x00, (byte)slot, (byte)(cursor >> 8), (byte)cursor]);
            onboard.Add(item.Control);
            cursor += item.Bytes.Length;
        }

        var crc = Crc16.CcittFalse(sector.AsSpan(0, sector.Length - 2));
        sector[^2] = (byte)(crc >> 8);
        sector[^1] = (byte)crc;
        plan = new OnboardPlan(slot, sector, onboard, skipped);
        return true;
    }

    private static string? BindingAction(JsonElement settings, string control) =>
        settings.ValueKind == JsonValueKind.Object
        && settings.TryGetProperty("binding." + control, out var binding)
        && binding.ValueKind == JsonValueKind.Object
        && binding.TryGetProperty("action", out var action)
            ? action.GetString()
            : null;

    // Built-in actions (and the software-mode defaults) as onboard slots.
    private static byte[]? ActionSlot(string? action) => action switch
    {
        "left-click" => [0x80, 0x01, 0x00, 0x01],
        "right-click" => [0x80, 0x01, 0x00, 0x02],
        "middle-click" => [0x80, 0x01, 0x00, 0x04],
        "mouse-back" => [0x80, 0x01, 0x00, 0x08],
        "mouse-forward" => [0x80, 0x01, 0x00, 0x10],
        "dpi-up" => [0x90, 0x03, 0x00, 0x00],
        "dpi-down" => [0x90, 0x04, 0x00, 0x00],
        "scroll-down" => [0x90, 0x10, 0x00, 0x00],
        "scroll-up" => [0x90, 0x11, 0x00, 0x00],
        _ => null,
    };

    // Profile byte 0 is the report interval in ms.
    private static void WriteRate(byte[] sector, JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object
            || !settings.TryGetProperty("reportRateMs", out var stored) || !stored.TryGetInt32(out var value) || value <= 0)
            return;
        var raw = value >= 100 ? (int)Math.Round(1000.0 / value) : value;
        int[] allowed = [1, 2, 4, 8];
        sector[0] = (byte)allowed.MinBy(item => Math.Abs(item - raw));
    }

    // Byte 1 is the default stage, bytes 3..12 five little-endian DPI values (0 = unused).
    private static void WriteDpi(byte[] sector, JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object
            || !settings.TryGetProperty("dpiStages", out var stagesElement) || stagesElement.ValueKind != JsonValueKind.Array)
            return;
        var stages = stagesElement.EnumerateArray()
            .Where(item => item.TryGetInt32(out var dpi) && dpi is >= 100 and <= 16000)
            .Select(item => item.GetInt32())
            .Take(5)
            .ToList();
        if (stages.Count == 0)
            return;
        for (var i = 0; i < 5; i++)
        {
            var dpi = i < stages.Count ? stages[i] : 0;
            sector[3 + (i * 2)] = (byte)dpi;
            sector[4 + (i * 2)] = (byte)(dpi >> 8);
        }

        var index = settings.TryGetProperty("dpiIndex", out var indexElement) && indexElement.TryGetInt32(out var stored) ? stored : 0;
        sector[1] = (byte)Math.Clamp(index, 0, stages.Count - 1);
    }

    private static bool TryBytes(string hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex) || hex.Length % 2 != 0)
            return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void WriteSlot(byte[] sector, int index, ReadOnlySpan<byte> slot)
    {
        var at = OnboardFormat3.ButtonTableOffset + (index * OnboardFormat3.SlotBytes);
        if (at < 0 || at + OnboardFormat3.SlotBytes > sector.Length - 2)
            return;
        slot.Slice(0, OnboardFormat3.SlotBytes).CopyTo(sector.AsSpan(at));
    }

    private enum Lane { Onboard, Host }

    private static bool TryStore(IReadOnlyList<Step> steps, string repeat, out byte[]? slot, out byte[]? sequence)
    {
        slot = null;
        sequence = null;
        if (steps.Count == 0 || repeat == "toggle")
            return false;
        if (steps.Count == 1 && steps[0].Op == "special")
        {
            slot = [0x90, (byte)steps[0].Vk, 0x00, 0x00];
            return true;
        }

        if (repeat != "hold" && TryKeySlot(steps, out var key))
        {
            slot = key;
            return true;
        }

        if (TryMouseSlot(steps, out var mouse))
        {
            slot = mouse;
            return true;
        }

        if (!TrySequence(steps, repeat, out var bytes))
            return false;
        sequence = bytes;
        return true;
    }

    private static bool TryKeySlot(IReadOnlyList<Step> steps, out byte[] slot)
    {
        slot = [];
        if (steps.Any(step => step.Op != "key"))
            return false;
        var downs = steps.Where(step => step.Down).Select(step => step.Vk).ToList();
        var ups = steps.Where(step => !step.Down).Select(step => step.Vk).ToList();
        if (downs.Count == 0 || !Same(downs, ups))
            return false;
        var mains = downs.Where(vk => !IsModifier(vk)).Distinct().ToList();
        if (mains.Count > 1)
            return false;
        byte mods = 0;
        byte hid;
        if (mains.Count == 1)
        {
            foreach (var vk in downs.Where(IsModifier))
                mods |= ModBit(vk);
            var main = steps.First(step => step.Down && step.Vk == mains[0]);
            if (!TryHid(mains[0], main.Ext, out hid))
                return false;
        }
        else
        {
            var only = downs.Distinct().ToList();
            if (only.Count != 1)
                return false;
            var onlyStep = steps.First(step => step.Down && step.Vk == only[0]);
            if (!TryHid(only[0], onlyStep.Ext, out hid))
                return false;
        }

        slot = [0x80, 0x02, mods, hid];
        return true;
    }

    private static bool TryMouseSlot(IReadOnlyList<Step> steps, out byte[] slot)
    {
        slot = [];
        if (steps.Count != 2 || steps.Any(step => step.Op != "mouse"))
            return false;
        if (!steps[0].Down || steps[1].Down || !steps[0].Button.Equals(steps[1].Button, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!MouseMask(steps[0].Button, out var mask))
            return false;
        slot = [0x80, 0x01, (byte)(mask >> 8), (byte)mask];
        return true;
    }

    private static bool TrySequence(IReadOnlyList<Step> steps, string repeat, out byte[] bytes)
    {
        bytes = [];
        var list = new List<byte>();
        if (repeat == "hold")
            list.Add(0x02);
        var mask = 0;
        var emitted = false;
        foreach (var step in steps)
        {
            if (step.Op == "delay")
            {
                var ms = Math.Clamp(step.Ms, 0, 5000);
                if (ms == 0)
                    continue;
                list.Add(0x40);
                list.Add((byte)(ms >> 8));
                list.Add((byte)ms);
                continue;
            }

            if (step.Op == "mouse")
            {
                if (!MouseMask(step.Button, out var button))
                    return false;
                list.Add(step.Down ? (byte)0x41 : (byte)0x42);
                list.Add((byte)(button >> 8));
                list.Add((byte)button);
                emitted = true;
                continue;
            }

            if (step.Op != "key")
                return false;
            if (IsModifier(step.Vk))
            {
                var bit = ModBit(step.Vk);
                if (step.Down)
                    mask |= bit;
                else
                    mask &= ~bit;
                continue;
            }

            if (!TryHid(step.Vk, step.Ext, out var hid))
                return false;
            list.Add(step.Down ? (byte)0x43 : (byte)0x44);
            list.Add((byte)mask);
            list.Add(hid);
            emitted = true;
        }

        if (!emitted)
            return false;
        list.Add(0xFF);
        bytes = list.ToArray();
        return true;
    }

    private static bool Disabled(JsonElement settings, string control) =>
        settings.ValueKind == JsonValueKind.Object
        && settings.TryGetProperty("buttonDisabled." + control, out var stored)
        && HubJson.IsTrue(stored);

    private static bool TryAssignment(JsonElement settings, string control, out List<Step> steps, out string repeat, out Lane lane)
    {
        steps = [];
        repeat = "once";
        lane = Lane.Onboard;
        if (settings.ValueKind != JsonValueKind.Object
            || !settings.TryGetProperty("binding." + control, out var binding))
            return false;
        var action = binding.TryGetProperty("action", out var actionElement) ? actionElement.GetString() : null;
        if (action is "headset" or "launch")
        {
            lane = Lane.Host;
            steps = [new Step("host", 0, true, 0, "")];
            return true;
        }

        if (action == "key" && binding.TryGetProperty("vk", out var key) && key.TryGetInt32(out var vk) && vk != 0)
        {
            var mods = binding.TryGetProperty("mods", out var modsElement) && modsElement.TryGetInt32(out var value) ? value : 0;
            var extended = binding.TryGetProperty("ext", out var extElement) && extElement.ValueKind == JsonValueKind.True;
            steps = Chord(vk, mods, extended);
            return true;
        }

        if (action is "mouse-back" or "mouse-forward")
        {
            var button = action == "mouse-back" ? "back" : "forward";
            steps = [new Step("mouse", 0, true, 0, button), new Step("mouse", 0, false, 0, button)];
            return true;
        }

        if (action == "dpi-up")
        {
            steps = [];
            return StoreSpecial(0x03, out steps, out lane);
        }

        if (action == "dpi-down")
            return StoreSpecial(0x04, out steps, out lane);
        if (action == "dpi-shift")
            return StoreSpecial(0x07, out steps, out lane);

        if (action == "macro")
        {
            var id = binding.TryGetProperty("macroId", out var idElement) ? idElement.GetString() : null;
            if (!TryMacro(settings, id, out steps, out repeat))
            {
                lane = Lane.Host;
                steps = [new Step("host", 0, true, 0, "")];
            }

            return true;
        }

        if (binding.TryGetProperty("steps", out var stored) && stored.ValueKind == JsonValueKind.Array)
        {
            steps = ReadSteps(stored);
            return steps.Count > 0;
        }

        lane = Lane.Host;
        steps = [new Step("host", 0, true, 0, "")];
        return true;
    }

    private static bool StoreSpecial(byte function, out List<Step> steps, out Lane lane)
    {
        steps = [new Step("special", function, true, 0, "")];
        lane = Lane.Onboard;
        return true;
    }

    private static bool TryMacro(JsonElement settings, string? id, out List<Step> steps, out string repeat)
    {
        steps = [];
        repeat = "once";
        if (string.IsNullOrWhiteSpace(id) || !settings.TryGetProperty("macros", out var macros) || macros.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var macro in macros.EnumerateArray())
        {
            if (!macro.TryGetProperty("id", out var stored) || stored.GetString() != id)
                continue;
            if (macro.TryGetProperty("repeat", out var repeatElement) && repeatElement.GetString() is { Length: > 0 } text)
                repeat = text;
            if (macro.TryGetProperty("steps", out var macroSteps) && macroSteps.ValueKind == JsonValueKind.Array)
                steps = ReadSteps(macroSteps);
            return steps.Count > 0;
        }

        return false;
    }

    private static List<Step> Chord(int vk, int mods, bool extended = false)
    {
        var steps = new List<Step>();
        void Down(int key, bool ext = false) => steps.Add(new Step("key", key, true, 0, "", ext));
        void Up(int key, bool ext = false) => steps.Add(new Step("key", key, false, 0, "", ext));
        if ((mods & 1) != 0)
            Down(0x11);
        if ((mods & 2) != 0)
            Down(0x12);
        if ((mods & 4) != 0)
            Down(0x10);
        Down(vk, extended);
        Up(vk, extended);
        if ((mods & 4) != 0)
            Up(0x10);
        if ((mods & 2) != 0)
            Up(0x12);
        if ((mods & 1) != 0)
            Up(0x11);
        return steps;
    }

    private static List<Step> ReadSteps(JsonElement array)
    {
        var steps = new List<Step>();
        foreach (var item in array.EnumerateArray())
        {
            var op = item.TryGetProperty("op", out var opElement) ? opElement.GetString() ?? "" : "";
            var vk = item.TryGetProperty("vk", out var vkElement) && vkElement.TryGetInt32(out var key) ? key : 0;
            var down = !item.TryGetProperty("down", out var downElement) || downElement.ValueKind != JsonValueKind.False;
            var ms = item.TryGetProperty("ms", out var msElement) && msElement.TryGetInt32(out var delay) ? delay : 0;
            var button = item.TryGetProperty("button", out var buttonElement) ? buttonElement.GetString() ?? "" : "";
            var ext = item.TryGetProperty("ext", out var extElement) && extElement.ValueKind == JsonValueKind.True;
            steps.Add(new Step(op, vk, down, ms, button, ext));
        }

        return steps;
    }

    private static bool TrySettings(string? json, out JsonElement settings)
    {
        settings = default;
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            settings = (doc.RootElement.TryGetProperty("settings", out var stored) ? stored : doc.RootElement).Clone();
            return settings.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Same(List<int> left, List<int> right)
    {
        if (left.Count != right.Count)
            return false;
        var copy = left.ToList();
        foreach (var item in right)
        {
            if (!copy.Remove(item))
                return false;
        }

        return true;
    }

    private static bool IsModifier(int vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;

    private static byte ModBit(int vk) => vk switch
    {
        0x11 or 0xA2 => 0x01,
        0xA3 => 0x10,
        0x10 or 0xA0 => 0x02,
        0xA1 => 0x20,
        0x12 or 0xA4 => 0x04,
        0xA5 => 0x40,
        0x5B => 0x08,
        0x5C => 0x80,
        _ => 0,
    };

    private static bool TryHid(int vk, bool extended, out byte hid)
    {
        if (extended && vk == 0x0D)
        {
            hid = 0x58;
            return true;
        }

        hid = vk switch
        {
            >= 0x41 and <= 0x5A => (byte)(0x04 + vk - 0x41),
            >= 0x31 and <= 0x39 => (byte)(0x1E + vk - 0x31),
            0x30 => 0x27,
            0x0D => 0x28,
            0x1B => 0x29,
            0x08 => 0x2A,
            0x09 => 0x2B,
            0x20 => 0x2C,
            0xBD => 0x2D,
            0xBB => 0x2E,
            0xDB => 0x2F,
            0xDD => 0x30,
            0xDC => 0x31,
            0xBA => 0x33,
            0xDE => 0x34,
            0xC0 => 0x35,
            0xBC => 0x36,
            0xBE => 0x37,
            0xBF => 0x38,
            0x14 => 0x39,
            0x90 => 0x53,
            0x6F => 0x54,
            0x6A => 0x55,
            0x6D => 0x56,
            0x6B => 0x57,
            >= 0x70 and <= 0x7B => (byte)(0x3A + vk - 0x70),
            >= 0x7C and <= 0x87 => (byte)(0x68 + vk - 0x7C),
            0x2C => 0x46,
            0x91 => 0x47,
            0x13 => 0x48,
            0x2D => 0x49,
            0x24 => 0x4A,
            0x21 => 0x4B,
            0x2E => 0x4C,
            0x23 => 0x4D,
            0x22 => 0x4E,
            0x27 => 0x4F,
            0x25 => 0x50,
            0x28 => 0x51,
            0x26 => 0x52,
            >= 0x61 and <= 0x69 => (byte)(0x59 + vk - 0x61),
            0x60 => 0x62,
            0x6E => 0x63,
            0x5D => 0x65,
            0xE2 => 0x64,
            0xA2 => 0xE0,
            0xA0 => 0xE1,
            0xA4 => 0xE2,
            0x5B => 0xE3,
            0xA3 => 0xE4,
            0xA1 => 0xE5,
            0xA5 => 0xE6,
            0x5C => 0xE7,
            0x11 => 0xE0,
            0x10 => 0xE1,
            0x12 => 0xE2,
            _ => 0,
        };
        return hid != 0;
    }

    private static bool MouseButton(string name, out byte id)
    {
        id = name.ToLowerInvariant() switch
        {
            "left" => 1,
            "right" => 2,
            "middle" => 3,
            "back" or "x1" => 4,
            "forward" or "x2" => 5,
            _ => 0,
        };
        return id != 0;
    }

    private static bool MouseMask(string name, out ushort mask)
    {
        if (!MouseButton(name, out var id))
        {
            mask = 0;
            return false;
        }

        mask = (ushort)(1 << (id - 1));
        return true;
    }

    private sealed record Step(string Op, int Vk, bool Down, int Ms, string Button, bool Ext = false);
}

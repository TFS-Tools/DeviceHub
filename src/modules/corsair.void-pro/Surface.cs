using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.VoidPro;

public sealed class VoidSurface : ModuleSurface
{
    public override IReadOnlyList<string> Pictures(string? viewId, string product) =>
        [viewId is "top" or "side" or "front" ? "void-elite-side.png" : "void-elite.png"];

    public override string? PromptFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Corsair", "Corsair iCUE5 Software", "sounds", "default");

    public override (bool Ready, string? Note) EnableSurround(string endpointId) =>
        SurroundEffects.Ensure(endpointId, out var note) ? (true, "Corsair Audio Output Effects") : (false, note);

    public override IEnumerable<string> Handshake(PhysicalHidDevice device, Func<HidCollectionInfo, IProtocolSession> open) =>
        device.ProductId == 0x0A51 ? VoidPro.Handshake.Headset(device, open) : [];

    public override string? ControlLabel(string controlId) => controlId switch
    {
        "mute" => "Boom mute — always follows the microphone arm",
        "volume" => "EQ / surround",
        "power" => "Headset power",
        _ => null,
    };

    public override bool TryApplyStatus(byte[] report, DeviceSnapshot snapshot)
    {
        if (report.Length < 5 || report[0] != 0x64)
            return false;
        var state = new VoidState();
        if (snapshot.Values.TryGetValue("batteryLast", out var stored) && int.TryParse(stored, out var last))
            state.LastPercent = last;
        VoidReports.Apply(report, snapshot, state);
        if (state.LastPercent > 0)
            snapshot.Values["batteryLast"] = state.LastPercent.ToString();
        snapshot.Values["micUp"] = ((report[2] & 0x80) != 0).ToString();
        return true;
    }

    public override bool OwnsInputPath(string devicePath) => Matches(devicePath);

    public override byte MediaBit(int virtualKey) => virtualKey switch
    {
        0xB0 => 0x04,
        0xB3 => 0x08,
        _ => 0,
    };

    public override bool TryReadButtons(string devicePath, byte[] report, out byte mask)
    {
        mask = 0;
        if (!Matches(devicePath) || report.Length < 1)
            return false;
        var first = report[0];
        mask = first == 0x01 && report.Length >= 2 ? report[1] : first;
        if (report.Length >= 3 && first == 0x01)
            mask |= report[2];
        return true;
    }

    public override bool HasLampEditor => true;

    public override IReadOnlyList<LightChoice> LightModes(IReadOnlyDictionary<string, string> settings) =>
    [
        new() { Id = "off", Label = "Off" },
        new() { Id = "headset", Label = "On the headset" },
        new() { Id = "solid", Label = "Solid" },
        new() { Id = "blink", Label = "Blink" },
        new() { Id = "breathe", Label = "Breathe" },
        new() { Id = "heartbeat", Label = "Heartbeat" },
        new() { Id = "offbeat", Label = "Off beat" },
        new() { Id = "rainbow", Label = "Rainbow" },
        new() { Id = "watercolor", Label = "Watercolor" },
    ];

    public override string SelectedMode(IReadOnlyDictionary<string, string> settings) => Mode(settings);

    public override IReadOnlyList<LightOptionGroup> LightOptions(IReadOnlyDictionary<string, string> settings)
    {
        var mode = Mode(settings);
        var groups = new List<LightOptionGroup>();
        if (mode == "blink")
        {
            groups.Add(new LightOptionGroup
            {
                Label = "Blink",
                Key = "variant",
                Selected = Variant(settings, mode),
                Options =
                [
                    new() { Id = "single", Label = "Single" },
                    new() { Id = "double", Label = "Double" },
                    new() { Id = "rapid", Label = "Rapid" },
                    new() { Id = "alternate", Label = "Alternating rapid" },
                ],
            });
        }

        if (mode == "rainbow")
        {
            groups.Add(new LightOptionGroup
            {
                Label = "Rainbow",
                Key = "variant",
                Selected = Variant(settings, mode) == "pulse" ? "pulse" : "steady",
                Options =
                [
                    new() { Id = "steady", Label = "Steady" },
                    new() { Id = "pulse", Label = "Pulse" },
                ],
            });
        }

        if (mode is "breathe" or "heartbeat" or "offbeat" or "rainbow" or "watercolor")
        {
            groups.Add(new LightOptionGroup
            {
                Label = "Speed",
                Key = "speed",
                Selected = Speed(settings),
                Options =
                [
                    new() { Id = "fast", Label = "Fast" },
                    new() { Id = "medium", Label = "Medium" },
                    new() { Id = "slow", Label = "Slow" },
                ],
            });
        }

        return groups;
    }

    public override bool ShowsColor(IReadOnlyDictionary<string, string> settings) =>
        Mode(settings) is "solid" or "blink" or "breathe" or "heartbeat" or "offbeat";

    public override bool ShowsSecondColor(IReadOnlyDictionary<string, string> settings)
    {
        var mode = Mode(settings);
        return mode == "offbeat" || (mode == "blink" && Variant(settings, mode) == "alternate");
    }

    public override void ChooseMode(IDictionary<string, string> settings, string mode)
    {
        var variant = Variant(Read(settings), mode);
        if (mode == "blink" && variant is not ("single" or "double" or "rapid" or "alternate"))
            variant = "single";
        if (mode == "rainbow" && variant is not ("steady" or "pulse"))
            variant = "steady";
        settings["lightMode"] = mode;
        settings["lightVariant"] = variant;
        settings["lightSpeed"] = Speed(Read(settings));
        settings["lightPreset"] = Preset(mode, variant);
    }

    public override void ChooseOption(IDictionary<string, string> settings, string key, string value)
    {
        var mode = Mode(Read(settings));
        var variant = key == "variant" ? value : Variant(Read(settings), mode);
        if (key == "speed")
            settings["lightSpeed"] = value is "fast" or "slow" ? value : "medium";
        settings["lightMode"] = mode;
        settings["lightVariant"] = variant;
        settings["lightPreset"] = Preset(mode, variant);
        settings["lightSpeed"] = Speed(Read(settings));
    }

    public override (byte R, byte G, byte B) Preview(IReadOnlyDictionary<string, string> settings, double time, int side)
    {
        var preset = Text(settings, "lightPreset", "solid");
        return Frame(settings, preset, time * Scale(preset, Speed(settings)), side);
    }

    public override bool ShouldAnimate(IReadOnlyDictionary<string, string> settings)
    {
        var preset = Text(settings, "lightPreset", "");
        return preset is not ("" or "off" or "static" or "solid" or "headset")
            && VoidFacts.AnimatedPresets.Contains(preset, StringComparer.OrdinalIgnoreCase);
    }

    public override IReadOnlyList<ProtocolRequest> LampReports(IReadOnlyDictionary<string, string> settings, double time, bool sendMode)
    {
        if (!ShouldAnimate(settings))
            return [];
        var left = Preview(settings, time, 0);
        var right = Preview(settings, time, 1);
        var frames = new List<ProtocolRequest>();
        if (sendMode)
            frames.Add(VoidProModule.SoftwareMode());
        frames.Add(VoidProModule.LampPairs(left.R, left.G, left.B, right.R, right.G, right.B));
        return frames;
    }

    private static IReadOnlyDictionary<string, string> Read(IDictionary<string, string> settings) =>
        (IReadOnlyDictionary<string, string>)settings;

    private static bool Matches(string devicePath) =>
        devicePath.Contains("VID_1B1C", StringComparison.OrdinalIgnoreCase)
        && VoidFacts.ProductIds.Any(id => devicePath.Contains("PID_" + id.ToString("X4"), StringComparison.OrdinalIgnoreCase));

    private static string Mode(IReadOnlyDictionary<string, string> settings)
    {
        var stored = Text(settings, "lightMode", "");
        if (stored is "off" or "headset" or "solid" or "blink" or "breathe" or "heartbeat" or "offbeat" or "rainbow" or "watercolor")
            return stored;
        return Text(settings, "lightPreset", "solid") switch
        {
            "off" => "off",
            "headset" or "hardware" => "headset",
            "single-blink" or "double-blink" or "rapid-blink" or "blink" or "alternate" => "blink",
            "slow-breathe" or "breathing" or "breath" or "long-breathe" => "breathe",
            "heartbeat" => "heartbeat",
            "offbeat" => "offbeat",
            "rainbow" or "rainbow-pulse" or "pulse" or "cycle" => "rainbow",
            "watercolor" or "wave" or "shift" => "watercolor",
            _ => "solid",
        };
    }

    private static string Variant(IReadOnlyDictionary<string, string> settings, string mode)
    {
        var preset = Text(settings, "lightPreset", "");
        if (settings.TryGetValue("lightVariant", out var stored) && !string.IsNullOrWhiteSpace(stored))
        {
            if (mode == "blink" && stored is "single" or "double" or "rapid" or "alternate")
                return stored;
            if (mode == "rainbow" && stored is "steady" or "pulse")
                return stored;
        }

        if (mode == "blink")
            return preset switch { "double-blink" => "double", "rapid-blink" => "rapid", "alternate" => "alternate", _ => "single" };
        if (mode == "rainbow")
            return preset is "rainbow-pulse" or "pulse" ? "pulse" : "steady";
        return "single";
    }

    private static string Speed(IReadOnlyDictionary<string, string> settings)
    {
        var stored = Text(settings, "lightSpeed", "");
        return stored is "fast" or "slow" ? stored : "medium";
    }

    private static string Preset(string mode, string variant) => mode switch
    {
        "off" => "off",
        "headset" => "headset",
        "blink" => variant switch { "double" => "double-blink", "rapid" => "rapid-blink", "alternate" => "alternate", _ => "single-blink" },
        "breathe" => "breathing",
        "heartbeat" => "heartbeat",
        "offbeat" => "offbeat",
        "rainbow" => variant == "pulse" ? "rainbow-pulse" : "rainbow",
        "watercolor" => "watercolor",
        _ => "solid",
    };

    private static double Scale(string preset, string speed)
    {
        if (preset is not ("breathing" or "heartbeat" or "offbeat" or "rainbow" or "rainbow-pulse" or "watercolor" or "slow-breathe" or "long-breathe"))
            return 1;
        return speed switch { "fast" => 1.8, "slow" => 0.55, _ => 1 };
    }

    private static (byte R, byte G, byte B) Frame(IReadOnlyDictionary<string, string> settings, string preset, double time, int side)
    {
        var red = Channel(settings, "lightR", 80);
        var green = Channel(settings, "lightG", 160);
        var blue = Channel(settings, "lightB", 255);
        var red2 = Channel(settings, "lightR2", 255);
        var green2 = Channel(settings, "lightG2", 80);
        var blue2 = Channel(settings, "lightB2", 20);
        if (preset is "alternate" or "offbeat")
        {
            var on = Math.Sin((time * (preset == "offbeat" ? 4.2 : 8)) + (side * Math.PI)) > 0;
            var chosen = side == 0 ? (red, green, blue) : (red2, green2, blue2);
            var amount = on ? 1.0 : 0.04;
            return ((byte)(chosen.Item1 * amount), (byte)(chosen.Item2 * amount), (byte)(chosen.Item3 * amount));
        }

        var level = preset switch
        {
            "off" => 0.0,
            "rainbow-pulse" or "pulse" => 0.35 + (0.65 * Math.Abs(Math.Sin(time * 3.2))),
            "slow-breathe" or "breath" => 0.12 + (0.88 * (0.5 + (0.5 * Math.Sin(time * 1.1)))),
            "breathing" => 0.08 + (0.92 * (0.5 + (0.5 * Math.Sin(time * 1.8)))),
            "long-breathe" => 0.08 + (0.92 * (0.5 + (0.5 * Math.Sin(time * 0.55)))),
            "heartbeat" => Heartbeat(time),
            "single-blink" or "blink" => Math.Sin(time * 3.5) > 0.2 ? 1 : 0.04,
            "double-blink" => DoubleBlink(time),
            "rapid-blink" => Math.Sin(time * 14) > 0 ? 1 : 0.04,
            "watercolor" or "wave" or "shift" => 0.55 + (0.45 * (0.5 + (0.5 * Math.Sin((time * 1.4) + side)))),
            _ => 1,
        };
        if (preset is "rainbow" or "cycle" or "rainbow-pulse" or "pulse" or "watercolor" or "wave" or "shift")
        {
            var hue = ((time * (preset is "watercolor" or "wave" or "shift" ? 28 : 70)) + (side * 48)) % 360;
            return Hue(hue, level);
        }

        return ((byte)(red * level), (byte)(green * level), (byte)(blue * level));
    }

    private static double Heartbeat(double time)
    {
        var phase = time % 1.15;
        if (phase < 0.12)
            return 0.2 + (0.8 * (phase / 0.12));
        if (phase < 0.28)
            return 1 - ((phase - 0.12) / 0.16 * 0.7);
        if (phase < 0.40)
            return 0.3 + ((phase - 0.28) / 0.12 * 0.7);
        if (phase < 0.62)
            return 1 - ((phase - 0.40) / 0.22);
        return 0.05;
    }

    private static double DoubleBlink(double time)
    {
        var phase = time % 1.4;
        return phase is < 0.12 or (>= 0.24 and < 0.36) ? 1 : 0.04;
    }

    private static (byte R, byte G, byte B) Hue(double hue, double amount)
    {
        var sector = hue / 60;
        var c = amount;
        var x = c * (1 - Math.Abs((sector % 2) - 1));
        (double R, double G, double B) rgb = sector switch
        {
            < 1 => (c, x, 0),
            < 2 => (x, c, 0),
            < 3 => (0, c, x),
            < 4 => (0, x, c),
            < 5 => (x, 0, c),
            _ => (c, 0, x),
        };
        return ((byte)(rgb.R * 255), (byte)(rgb.G * 255), (byte)(rgb.B * 255));
    }

    private static string Text(IReadOnlyDictionary<string, string> settings, string key, string fallback) =>
        settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

    private static int Channel(IReadOnlyDictionary<string, string> settings, string key, int fallback) =>
        settings.TryGetValue(key, out var text) && int.TryParse(text, out var number) ? Math.Clamp(number, 0, 255) : fallback;
}

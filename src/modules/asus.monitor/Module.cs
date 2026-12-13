using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

public sealed class AsusMonitorModule : IDeviceModule
{
    public string ModuleId => MonitorFacts.ModuleId;
    public string DisplayName => "ASUS display";
    public string Manufacturer => "ASUS";
    public bool HasBattery => false;

    public IReadOnlyList<DeviceMatchRule> MatchRules { get; } =
    [
        new()
        {
            VendorId = MonitorFacts.VendorId,
            RequireVendorCollection = false,
            Priority = 160,
        },
    ];

    public IReadOnlyList<VendorProcessName> VendorProcesses { get; } =
    [
        new() { Product = "ASUS Display Widget Center", ImageName = "DisplayWidgetCenter", BlocksDeviceAccess = false, Manufacturer = "ASUS" },
        new() { Product = "ASUS Display Widget Center", ImageName = "DisplayWidgetCenterLauncher", BlocksDeviceAccess = false, Manufacturer = "ASUS" },
    ];

    public FeatureCatalog Catalog { get; } = MonitorCatalog.Build();
    public DeviceLayout Layout { get; } = MonitorLayout.Build();
    public ModuleCapabilities Capabilities { get; } = MonitorFacts.Capabilities();

    public DeviceSnapshot EmptySnapshot(DeviceIdentity identity)
    {
        var official = MonitorFacts.OfficialName(identity.Product);
        return new DeviceSnapshot
        {
            Summary = official,
            Connected = false,
            Link = "disconnected",
            Values =
            {
                ["monitorName"] = official,
                ["monitorModel"] = string.IsNullOrWhiteSpace(identity.Product) ? "XG32UCWMG" : identity.Product,
                ["monitorSerial"] = identity.Serial,
                ["monitorPath"] = "Not read yet",
                ["monitorDeviceId"] = "Not read yet",
                ["monitorFirmware"] = "Not read yet",
            },
        };
    }

    public ModuleTurn Poll(ModuleContext context)
    {
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        snapshot.Link = "connected";
        var turn = new ModuleTurn { Snapshot = snapshot };
        if (context.Exchanges.FirstOrDefault(item => item.Success && item.Response.Length > 0) is { } exchange)
        {
            Publish(snapshot, Encoding.UTF8.GetString(exchange.Response));
            turn.Done = true;
        }
        else
        {
            turn.Requests.Add(StatusRequest());
        }

        return turn;
    }

    public ModuleTurn Apply(ModuleContext context)
    {
        var snapshot = EmptySnapshot(context.Identity);
        snapshot.Connected = true;
        snapshot.Link = "connected";
        var turn = new ModuleTurn { Snapshot = snapshot };
        if (context.Exchanges.FirstOrDefault(item => item.Id == "monitor.set") is { } set)
        {
            if (!set.Success)
            {
                turn.Done = true;
                return turn;
            }

            if (context.Exchanges.FirstOrDefault(item => item.Id == "monitor.get" && item.Success && item.Response.Length > 0) is { } get)
            {
                Publish(snapshot, Encoding.UTF8.GetString(get.Response));
                turn.Done = true;
                return turn;
            }

            // Read back only what was written; a full read takes seconds.
            turn.Requests.Add(StatusRequest(WrittenCodes(set.Response)));
            return turn;
        }

        var cleaning = context.Action.Equals("pixelClean", StringComparison.OrdinalIgnoreCase);
        if (context.Action is "auraEffect" or "auraR" or "auraG" or "auraB")
        {
            var aura = AuraLight.Apply(context.ProfileJson);
            if (aura is not null)
            {
                turn.Failed = true;
                turn.Error = aura;
                turn.Done = true;
                return turn;
            }
        }
        object body = cleaning
            ? new { command = "pixelClean", fd = new Dictionary<string, int> { ["0010"] = 1 } }
            : BuildApply(context.ProfileJson, context.Action);
        turn.Requests.Add(new ProtocolRequest
        {
            Id = "monitor.set",
            Kind = ReportKind.Monitor,
            HostCall = "monitor.set",
            Purpose = cleaning ? "pixel cleaning" : "monitor settings",
            TimeoutMs = 8000,
            Buffer = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body)),
        });
        return turn;
    }

    private static object BuildApply(string? profileJson, string action)
    {
        var keys = KeysFor(action);
        var vcp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Picture(string key, string code, int? value)
        {
            if (!keys.Contains(key))
                return;
            if (!PictureModes.Allows(ReadText(profileJson, "gameVisual"), ReadText(profileJson, "hdrSetting"), key))
                return;
            AddVcp(vcp, code, value);
        }

        Picture("brightness", "10", Percent(ReadInt(profileJson, "brightness")));
        Picture("contrast", "12", Percent(ReadInt(profileJson, "contrast")));
        Picture("redGain", "16", Percent(ReadInt(profileJson, "redGain")));
        Picture("greenGain", "18", Percent(ReadInt(profileJson, "greenGain")));
        Picture("blueGain", "1A", Percent(ReadInt(profileJson, "blueGain")));
        Picture("saturation", "8A", Percent(ReadInt(profileJson, "saturation")));
        Picture("axisRed", "59", Percent(ReadInt(profileJson, "axisRed")));
        Picture("axisYellow", "5A", Percent(ReadInt(profileJson, "axisYellow")));
        Picture("axisGreen", "5B", Percent(ReadInt(profileJson, "axisGreen")));
        Picture("axisCyan", "5C", Percent(ReadInt(profileJson, "axisCyan")));
        Picture("axisBlue", "5D", Percent(ReadInt(profileJson, "axisBlue")));
        Picture("axisMagenta", "5E", Percent(ReadInt(profileJson, "axisMagenta")));
        var hdrProfile = false;
        if (keys.Contains("gameVisual"))
        {
            var visual = ReadText(profileJson, "gameVisual");
            hdrProfile = PictureModes.IsHdr(visual);
            if (!hdrProfile)
                AddVcp(vcp, "DC", Map(visual, GameVisual));
            else
                AddVcp(vcp, "E2", PackHdr(Map(ReadText(profileJson, "hdrSetting"), HdrSetting)));
        }
        if (keys.Contains("colorSpace")
            && PictureModes.Allows(ReadText(profileJson, "gameVisual"), ReadText(profileJson, "hdrSetting"), "colorSpace")
            && Map(ReadText(profileJson, "colorSpace"), ColorSpace) is int space)
            AddVcp(vcp, "DC", space << 8);
        Picture("colorTemp", "14", Map(ReadText(profileJson, "colorTemp"), ColorTemp));
        Picture("gamma", "72", Map(ReadText(profileJson, "gamma"), Gamma));
        Picture("fpsCounter", "EA", Map(ReadText(profileJson, "fpsCounter"), FpsCounter));
        if (keys.Contains("hdrSetting"))
            AddVcp(vcp, "E2", PackHdr(Map(ReadText(profileJson, "hdrSetting"), HdrSetting)));
        if (keys.Contains("adjustableHdr"))
            AddVcp(vcp, "5F", IsTrue(profileJson, "adjustableHdr") ? 1 : 0);
        if (keys.Contains("screenMove"))
            AddVcp(vcp, "F9", Map(ReadText(profileJson, "screenMove"), ScreenMove));
        if (keys.Contains("pixelReminder"))
            AddVcp(vcp, "F8", Map(ReadText(profileJson, "pixelReminder"), PixelReminder));
        int? autoInput = null;
        if (keys.Contains("inputSelect"))
        {
            var input = ReadText(profileJson, "inputSelect");
            if (input is "Auto")
                autoInput = 1;
            else if (Map(input, InputSelect) is int port)
            {
                AddVcp(vcp, "60", port);
                autoInput = 0;
            }
        }
        if (keys.Contains("dpVersion") && ReadText(profileJson, "inputSelect") is "DisplayPort" or "Auto")
            AddVcp(vcp, "61", Map(ReadText(profileJson, "dpVersion"), DpVersion));
        if (keys.Contains("elmb") && Has(profileJson, "elmb")
            && !PictureModes.IsHdr(ReadText(profileJson, "gameVisual"))
            && !IsTrue(profileJson, "vrr")
            && !IsTrue(profileJson, "uniformBrightness"))
            AddVcp(vcp, "EE", IsTrue(profileJson, "elmb") ? 1 : 0);
        if (keys.Contains("kvm"))
            AddVcp(vcp, "F3", Map(ReadText(profileJson, "kvm"), Kvm));
        if (keys.Contains("crosshair"))
            AddVcp(vcp, "E3", Map(ReadText(profileJson, "crosshair"), Crosshair));
        if (keys.Contains("gameTimer"))
            AddVcp(vcp, "E4", Map(ReadText(profileJson, "gameTimer"), GameTimer));
        if (keys.Contains("displayAlignment") && Has(profileJson, "displayAlignment"))
            AddVcp(vcp, "E7", IsTrue(profileJson, "displayAlignment") ? 1 : 0);
        if (OverlayNudge.TryGetValue(action, out var nudge))
            AddVcp(vcp, "E8", nudge);
        var fd = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (PictureModes.Allows(ReadText(profileJson, "gameVisual"), ReadText(profileJson, "hdrSetting"), "uniformBrightness"))
            Flag(fd, keys, profileJson, "uniformBrightness");
        Flag(fd, keys, profileJson, "vrr");
        Flag(fd, keys, profileJson, "screenSaver");
        Flag(fd, keys, profileJson, "logoDim");
        Flag(fd, keys, profileJson, "taskbarDim");
        Flag(fd, keys, profileJson, "outerDim");
        Flag(fd, keys, profileJson, "globalDim");
        Flag(fd, keys, profileJson, "frameRateBoost");
        Flag(fd, keys, profileJson, "sniper");
        var fc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        FlagInto(fc, FcBits, keys, profileJson, "powerLed");
        if (autoInput is int autoBit)
            fc["0010"] = autoBit;

        var windows = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (keys.Contains("resolution") || keys.Contains("refreshRate") || keys.Contains("displayMode"))
        {
            if (ParseResolution(ReadText(profileJson, "resolution")) is { } size
                && ParseRefresh(ReadText(profileJson, "refreshRate")) is { } refresh)
            {
                windows["width"] = size.Width;
                windows["height"] = size.Height;
                windows["refresh"] = refresh;
            }
            else if (ParseMode(ReadText(profileJson, "displayMode")) is { } parsed)
            {
                windows["width"] = parsed.Width;
                windows["height"] = parsed.Height;
                windows["refresh"] = parsed.Refresh;
            }
        }

        if (keys.Contains("windowsHdr") && Has(profileJson, "windowsHdr"))
            windows["hdr"] = IsTrue(profileJson, "windowsHdr");

        return new { vcp, windows, fd, fc };
    }

    private static readonly HashSet<string> PictureKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "brightness", "contrast", "redGain", "greenGain", "blueGain", "saturation",
        "axisRed", "axisYellow", "axisGreen", "axisCyan", "axisBlue", "axisMagenta",
        "gameVisual", "colorTemp", "gamma", "fpsCounter",
    };

    private static HashSet<string> KeysFor(string? action)
    {
        if (string.IsNullOrWhiteSpace(action) || action is "apply" or "monitor")
            return PictureKeys;
        if (action is "resolution" or "refreshRate" or "displayMode")
            return ["resolution", "refreshRate", "displayMode"];
        return [action];
    }

    private static void Publish(DeviceSnapshot snapshot, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var model = Read(root, "model") ?? snapshot.Values["monitorModel"];
            var reported = Read(root, "officialName");
            var official = string.IsNullOrWhiteSpace(reported) || reported == model
                ? MonitorFacts.OfficialName(model)
                : reported;
            snapshot.Values["monitorName"] = official;
            snapshot.Values["monitorModel"] = model;
            snapshot.Values["monitorSerial"] = Read(root, "serial") ?? snapshot.Values["monitorSerial"];
            var path = Read(root, "device");
            if (!string.IsNullOrWhiteSpace(path))
                snapshot.Values["monitorPath"] = path;
            var deviceId = Read(root, "deviceId");
            if (!string.IsNullOrWhiteSpace(deviceId))
                snapshot.Values["monitorDeviceId"] = deviceId;
            if (root.TryGetProperty("vcpMax", out var firmwareMax) && Number(firmwareMax, "FF") is var fw && fw > 0)
            {
                var text = "MCM" + fw;
                snapshot.Values["monitorFirmware"] = text;
                snapshot.Firmware = text;
            }
            snapshot.Summary = official;
            if (Read(root, "pixelCleaning") is "True" or "true")
            {
                snapshot.Link = "pixel cleaning";
                snapshot.Values["pixelCleaning"] = "Running";
            }
            else
                snapshot.Values["pixelCleaning"] = "Idle";
            var width = Read(root, "width");
            var height = Read(root, "height");
            var refresh = Read(root, "refresh");
            snapshot.Values["screenX"] = Read(root, "x") ?? "";
            snapshot.Values["currentMode"] = width + " × " + height + " @ " + refresh + " Hz";
            snapshot.Values["resolution"] = width + " × " + height;
            snapshot.Values["refreshRate"] = refresh ?? "";
            snapshot.Values["windowsHdr"] = Read(root, "hdr") is "True" or "true" ? "true" : "false";
            snapshot.Values["hdrState"] = (Read(root, "hdr") is "True" or "true" ? "On" : "Off")
                + (Read(root, "hdrSupported") is "True" or "true" ? "" : " (not advertised)");
            if (root.TryGetProperty("modes", out var modes) && modes.ValueKind == JsonValueKind.Array)
            {
                snapshot.Values["displayModes"] = modes.GetRawText();
                NotePanelModes(snapshot, modes);
            }
            if (root.TryGetProperty("vcp", out var vcp) && vcp.ValueKind == JsonValueKind.Object)
            {
                PutInt(snapshot, "brightness", vcp, "10");
                PutInt(snapshot, "contrast", vcp, "12");
                PutInt(snapshot, "redGain", vcp, "16");
                PutInt(snapshot, "greenGain", vcp, "18");
                PutInt(snapshot, "blueGain", vcp, "1A");
                PutInt(snapshot, "saturation", vcp, "8A");
                PutInt(snapshot, "axisRed", vcp, "59");
                PutInt(snapshot, "axisYellow", vcp, "5A");
                PutInt(snapshot, "axisGreen", vcp, "5B");
                PutInt(snapshot, "axisCyan", vcp, "5C");
                PutInt(snapshot, "axisBlue", vcp, "5D");
                PutInt(snapshot, "axisMagenta", vcp, "5E");
                PutGameVisual(snapshot, vcp);
                PutColorSpace(snapshot, vcp);
                if (Number(vcp, "5F") == 1)
                    snapshot.Values["adjustableHdr"] = "true";
                else if (vcp.TryGetProperty("5F", out _))
                    snapshot.Values["adjustableHdr"] = "false";
                PutName(snapshot, "colorTemp", vcp, "14", ColorTemp);
                PutName(snapshot, "gamma", vcp, "72", Gamma);
                PutName(snapshot, "fpsCounter", vcp, "EA", FpsCounter);
                PutHdr(snapshot, root, vcp);
                PutName(snapshot, "inputSelect", vcp, "60", InputSelect);
                PutName(snapshot, "dpVersion", vcp, "61", DpVersion);
                PutName(snapshot, "kvm", vcp, "F3", Kvm);
                // A code that did not answer is left out, so the last known value stays.
                PutName(snapshot, "screenMove", vcp, "F9", ScreenMove);
                PutName(snapshot, "pixelReminder", vcp, "F8", PixelReminder);
                PutName(snapshot, "crosshair", vcp, "E3", Crosshair);
                PutName(snapshot, "gameTimer", vcp, "E4", GameTimer);
                if (vcp.TryGetProperty("E7", out _))
                    snapshot.Values["displayAlignment"] = Number(vcp, "E7") != 0 ? "true" : "false";
                if (vcp.TryGetProperty("C0", out _))
                    snapshot.Values["oledHours"] = Number(vcp, "C0") + " h";
                if (vcp.TryGetProperty("FA", out _))
                {
                    var slot = Number(vcp, "FA");
                    snapshot.Values["panelHdr"] = slot == 0 ? "None" : slot.ToString();
                }
                if (vcp.TryGetProperty("E6", out _))
                    snapshot.Values["blueLight"] = Number(vcp, "E6").ToString();
                if (vcp.TryGetProperty("EE", out _))
                    snapshot.Values["elmb"] = Number(vcp, "EE") != 0 ? "true" : "false";
                if (vcp.TryGetProperty("FC", out _))
                {
                    var packed = Number(vcp, "FC");
                    snapshot.Values["powerLed"] = (packed & 0x0001) != 0 ? "true" : "false";
                    if ((packed & 0x0010) != 0)
                        snapshot.Values["inputSelect"] = "Auto";
                }
                if (vcp.TryGetProperty("FD", out _))
                {
                    var packed = Number(vcp, "FD");
                    foreach (var (key, mask) in FdBits)
                    {
                        if (key == "sniper")
                            continue;
                        snapshot.Values[key] = FlagOn(packed, mask);
                    }
                    NoteSniper(snapshot, packed);
                }
            }
        }
        catch
        {
        }
    }

    private static void NotePanelModes(DeviceSnapshot snapshot, JsonElement modes)
    {
        var bestArea = 0;
        var bestRefresh = 0;
        string? native = null;
        var peakRefresh = 0;
        string? peakRes = null;
        foreach (var item in modes.EnumerateArray())
        {
            var label = item.GetString() ?? "";
            var digits = new List<int>();
            foreach (var part in label.Split(' ', '×', 'x', 'X', '@'))
            {
                var text = new string(part.Where(char.IsDigit).ToArray());
                if (int.TryParse(text, out var number) && number > 0)
                    digits.Add(number);
            }
            if (digits.Count < 3)
                continue;
            var area = digits[0] * digits[1];
            var res = digits[0] + " × " + digits[1];
            if (digits[2] > peakRefresh)
            {
                peakRefresh = digits[2];
                peakRes = res;
            }
            if (area > bestArea || (area == bestArea && digits[2] > bestRefresh))
            {
                bestArea = area;
                bestRefresh = digits[2];
                native = res;
            }
        }
        if (native is null)
            return;
        snapshot.Values["nativeRes"] = native;
        snapshot.Values["maxRefresh"] = peakRes is not null && peakRefresh > bestRefresh && peakRes != native
            ? bestRefresh + " Hz at " + native + ", " + peakRefresh + " Hz at " + peakRes
            : bestRefresh + " Hz";
    }

    private static void PutInt(DeviceSnapshot snapshot, string key, JsonElement vcp, string code)
    {
        if (vcp.TryGetProperty(code, out var value) && value.TryGetInt32(out var number))
            snapshot.Values[key] = number.ToString();
    }

    private static void PutHdr(DeviceSnapshot snapshot, JsonElement root, JsonElement vcp)
    {
        var raw = Number(vcp, "E2");
        var number = raw >= 0x100 ? raw & 0xFF : raw;
        var name = number switch
        {
            1 => "Cinema HDR",
            2 => "Gaming HDR",
            3 => "Console HDR",
            4 => "HDR400",
            _ => "",
        };
        if (name.Length == 0)
            return;
        snapshot.Values["hdrSetting"] = name;
        // 0x0104 is True Black 400, 0x0101 is Cinema HDR. The high byte set means
        // that picture is the mode in use.
        if (raw >= 0x100)
            snapshot.Values["gameVisual"] = "HDR";
    }

    private static int? PackHdr(int? mode) =>
        mode is > 0 and < 5 ? 0x100 | mode.Value : null;

    private static bool PutName(DeviceSnapshot snapshot, string key, JsonElement vcp, string code, IReadOnlyDictionary<string, int> table)
    {
        if (!vcp.TryGetProperty(code, out _))
            return false;
        var number = Number(vcp, code);
        var name = table.FirstOrDefault(pair => pair.Value == number).Key;
        if (string.IsNullOrWhiteSpace(name))
            return false;
        snapshot.Values[key] = name;
        return true;
    }

    private static string FlagOn(int packed, int mask) =>
        (packed & mask) != 0 ? "true" : "false";

    // The sniper bit is only on or off. A chosen magnification stays put while the
    // bit is on, and a later read that finds the bit clear puts the choice back to Off.
    private static void NoteSniper(DeviceSnapshot snapshot, int packed)
    {
        if ((packed & 0x4) == 0)
        {
            snapshot.Values["sniper"] = "Off";
            return;
        }

        if (!snapshot.Values.TryGetValue("sniper", out var current)
            || current is "Off" or "false" or "False" or "true" or "True" or "")
            snapshot.Values["sniper"] = "1.2× A";
    }

    private static int Number(JsonElement vcp, string key) =>
        vcp.TryGetProperty(key, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static string? Read(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString()
            : null;

    private static void Flag(Dictionary<string, int> fd, HashSet<string> keys, string? profileJson, string key) =>
        FlagInto(fd, FdBits, keys, profileJson, key);

    private static void FlagInto(Dictionary<string, int> bits, IReadOnlyDictionary<string, int> masks, HashSet<string> keys, string? profileJson, string key)
    {
        if (!keys.Contains(key) || !Has(profileJson, key) || !masks.TryGetValue(key, out var mask) || mask == PixelCleanBit)
            return;
        bits[mask.ToString("X4")] = IsOn(profileJson, key) ? 1 : 0;
    }

    private static void PutGameVisual(DeviceSnapshot snapshot, JsonElement vcp)
    {
        if (!vcp.TryGetProperty("DC", out _))
            return;
        var low = Number(vcp, "DC") & 0xFF;
        var name = GameVisual.FirstOrDefault(pair => pair.Value == low).Key;
        if (!string.IsNullOrWhiteSpace(name))
            snapshot.Values["gameVisual"] = name;
    }

    private static void PutColorSpace(DeviceSnapshot snapshot, JsonElement vcp)
    {
        if (!vcp.TryGetProperty("DC", out _))
            return;
        var high = (Number(vcp, "DC") >> 8) & 0xFF;
        var name = ColorSpace.FirstOrDefault(pair => pair.Value == high).Key;
        if (!string.IsNullOrWhiteSpace(name))
            snapshot.Values["colorSpace"] = name;
    }

    private static int? Percent(int? value) =>
        value is null ? null : Math.Clamp(value.Value, 0, 100);

    private static ProtocolRequest StatusRequest(int[]? codes = null) => new()
    {
        Id = "monitor.get",
        Kind = ReportKind.Monitor,
        HostCall = "monitor.get",
        Purpose = "monitor status",
        TimeoutMs = 8000,
        Buffer = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { get = codes ?? ReadCodes })),
    };

    // monitor.set answers {"written":["FD","F9","display mode",...]}.
    private static int[] WrittenCodes(byte[] response)
    {
        var codes = new List<int>();
        try
        {
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.TryGetProperty("written", out var written) && written.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in written.EnumerateArray())
                {
                    var name = item.GetString() ?? "";
                    if (name == "pixel cleaning")
                        codes.Add(0xFD);
                    else if (name.Length == 2 && int.TryParse(name, System.Globalization.NumberStyles.HexNumber, null, out var code))
                        codes.Add(code);
                }
            }
        }
        catch (JsonException)
        {
        }

        // A picture mode or HDR change makes the monitor load a whole preset.
        if (codes.Contains(0xDC) || codes.Contains(0xE2))
            return ReadCodes;
        codes.Remove(0xE8);
        return codes.Distinct().ToArray();
    }

    private static void AddVcp(Dictionary<string, int> vcp, string code, int? value)
    {
        if (value is { } number)
            vcp[code] = number;
    }

    private static int? Map(string? name, IReadOnlyDictionary<string, int> table) =>
        !string.IsNullOrWhiteSpace(name) && table.TryGetValue(name, out var value) ? value : null;

    private static bool Has(string? profileJson, string key) => ReadText(profileJson, key) is not null;

    private static bool IsTrue(string? profileJson, string key)
    {
        var text = ReadText(profileJson, key);
        return text is "true" or "True" or "1";
    }

    private static bool IsOn(string? profileJson, string key)
    {
        var text = ReadText(profileJson, key);
        if (text is "false" or "False" or "0" or "Off")
            return false;
        if (text is "true" or "True" or "1")
            return true;
        return !string.IsNullOrWhiteSpace(text) && !text.Equals("Keep current", StringComparison.OrdinalIgnoreCase);
    }

    private static int? ReadInt(string? profileJson, string key)
    {
        var text = ReadText(profileJson, key);
        return int.TryParse(text, out var number) ? number : null;
    }

    private static string? ReadText(string? profileJson, string key)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            if (!doc.RootElement.TryGetProperty("settings", out var settings)
                || !settings.TryGetProperty(key, out var value))
                return null;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height, int Refresh)? ParseMode(string? label)
    {
        if (ParseResolution(label) is not { } size)
            return null;
        return ParseRefresh(label) is { } refresh ? (size.Width, size.Height, refresh) : null;
    }

    private static (int Width, int Height)? ParseResolution(string? label)
    {
        var numbers = Digits(label);
        return numbers.Count >= 2 ? (numbers[0], numbers[1]) : null;
    }

    private static int? ParseRefresh(string? label)
    {
        var numbers = Digits(label);
        return numbers.Count == 1 ? numbers[0] : numbers.Count >= 3 ? numbers[2] : null;
    }

    private static List<int> Digits(string? label)
    {
        var numbers = new List<int>();
        if (string.IsNullOrWhiteSpace(label))
            return numbers;
        foreach (var part in label.Split('@', '×', 'x', 'X'))
        {
            var digits = new string(part.Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var number) && number > 0)
                numbers.Add(number);
        }

        return numbers;
    }

    private static readonly Dictionary<string, int> GameVisual = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cinema"] = 1, ["Scenery"] = 2, ["sRGB"] = 10, ["User"] = 4, ["Racing"] = 5,
        ["RTS / RPG"] = 6, ["FPS"] = 7, ["MOBA"] = 8, ["Night Vision"] = 9,
    };

    private static readonly Dictionary<string, int> ColorTemp = new(StringComparer.OrdinalIgnoreCase)
    {
        ["4000K"] = 3, ["5000K"] = 4, ["6500K"] = 5, ["7500K"] = 6, ["8200K"] = 7, ["9300K"] = 8, ["10000K"] = 9, ["User"] = 11,
    };

    private static readonly Dictionary<string, int> Gamma = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1.8"] = 0x50, ["2.0"] = 0x64, ["2.2"] = 0x78, ["2.4"] = 0x8C, ["2.6"] = 0xA0,
    };

    private static readonly Dictionary<string, int> FpsCounter = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0, ["Number"] = 1, ["Bar graph"] = 2,
    };

    // New-style crosshairs (Display Widget Center IsNewCrosshair); 1-6 are the older set.
    private static readonly Dictionary<string, int> Crosshair = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0, ["Blue point"] = 7, ["Green point"] = 8,
        ["Blue small Crosshair"] = 9, ["Green small Crosshair"] = 10,
        ["Blue big Crosshair"] = 11, ["Green big Crosshair"] = 12,
        ["White Dot"] = 13, ["White small Crosshair"] = 14, ["White big Crosshair"] = 15,
        ["Blue target dial"] = 9, ["Green target dial"] = 10,
        ["Blue target crosshair"] = 11, ["Green target crosshair"] = 12,
    };

    private static readonly Dictionary<string, int> GameTimer = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0, ["30 min"] = 1, ["40 min"] = 2, ["50 min"] = 3, ["60 min"] = 4, ["90 min"] = 5,
    };

    private static readonly Dictionary<string, int> OverlayNudge = new(StringComparer.OrdinalIgnoreCase)
    {
        ["overlayUp"] = 1, ["overlayDown"] = 2, ["overlayRight"] = 3, ["overlayLeft"] = 4,
    };

    private const int PixelCleanBit = 0x0010;

    private static readonly int[] ReadCodes =
    [
        0x10, 0x12, 0x14, 0x16, 0x18, 0x1A, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x5F, 0x60, 0x61, 0x72, 0x8A,
        0xC0, 0xDC, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xEA, 0xEE, 0xF3, 0xF8, 0xF9, 0xFA, 0xFC, 0xFD, 0xFF,
    ];

    private static readonly Dictionary<string, int> FdBits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vrr"] = 0x0001,
        ["sniper"] = 0x0004,
        ["screenSaver"] = 0x0008,
        ["logoDim"] = 0x0020,
        ["uniformBrightness"] = 0x0040,
        ["frameRateBoost"] = 0x0100,
        ["taskbarDim"] = 0x0800,
        ["outerDim"] = 0x2000,
        ["globalDim"] = 0x4000,
    };

    // 0xFC is a second bit field. Only these two bits are written; the rest stay as read.
    private static readonly Dictionary<string, int> FcBits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["powerLed"] = 0x0001,
    };

    private static readonly Dictionary<string, int> HdrSetting = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cinema HDR"] = 1, ["Gaming HDR"] = 2, ["Console HDR"] = 3,
        ["HDR400"] = 4, ["DisplayHDR 400 True Black"] = 4,
    };

    // Capability string on this panel: 61(01 02). The manual names those DisplayPort 1.2 and 1.4.
    private static readonly Dictionary<string, int> DpVersion = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DisplayPort 1.2"] = 1, ["DisplayPort 1.4"] = 2,
    };

    // Capability string on this panel: 60(11 12 0F 1A). HDMI-1, HDMI-2, DisplayPort, USB-C.
    private static readonly Dictionary<string, int> InputSelect = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DisplayPort"] = 0x0F, ["HDMI-1"] = 0x11, ["HDMI-2"] = 0x12, ["USB-C"] = 0x1A,
    };

    // High byte of 0xDC. A write of this value keeps the low byte at 0 so the session
    // can put the current GameVisual back.
    private static readonly Dictionary<string, int> ColorSpace = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Wide Gamut"] = 0, ["sRGB"] = 1, ["DCI-P3"] = 2,
    };

    private static readonly Dictionary<string, int> Kvm = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USB-B"] = 2, ["USB-C"] = 3, ["Auto"] = 4,
    };

    private static readonly Dictionary<string, int> ScreenMove = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0, ["Light"] = 1, ["Middle"] = 2, ["Strong"] = 3,
    };

    private static readonly Dictionary<string, int> PixelReminder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0, ["After 2 h"] = 2, ["After 4 h"] = 4, ["After 8 h"] = 8,
    };
}

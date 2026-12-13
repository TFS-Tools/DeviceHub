using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

public sealed class MonitorSurface : ModuleSurface
{
    public override bool IsSettingEditable(string key, IReadOnlyDictionary<string, string> values) =>
        PictureModes.BlockedBy(values, key).Count == 0;

    public override IReadOnlyList<string> SettingBlockedBy(string key, IReadOnlyDictionary<string, string> values) =>
        PictureModes.BlockedBy(values, key);

    public override void ApplyProfileContext(
        Dictionary<string, string> values,
        IReadOnlyDictionary<string, string> profileText,
        IReadOnlyDictionary<string, bool> profileFlags)
    {
        var liveVisual = values.TryGetValue("gameVisual", out var seen) ? seen : null;
        profileText.TryGetValue("gameVisual", out var chosenVisual);
        foreach (var key in new[] { "hdrSetting", "refreshRate", "blueLight", "inputSelect", "vrr", "uniformBrightness", "frameRateBoost", "elmb" })
        {
            if (profileText.TryGetValue(key, out var text))
                values[key] = text;
        }

        foreach (var key in new[] { "vrr", "uniformBrightness", "frameRateBoost", "elmb" })
        {
            if (profileFlags.TryGetValue(key, out var flag))
                values[key] = flag ? "true" : "false";
        }

        if (string.Equals(liveVisual, "HDR", StringComparison.OrdinalIgnoreCase)
            || string.Equals(chosenVisual, "HDR", StringComparison.OrdinalIgnoreCase))
            values["gameVisual"] = "HDR";
        else if (!string.IsNullOrWhiteSpace(chosenVisual))
            values["gameVisual"] = chosenVisual;
    }
}

public static class PictureModes
{
    // Display Widget Center, AppConfig/DisplayModeCapability_Gaming, the rows its
    // GameVisual page applies per mode. A mode lists the settings it leaves usable.
    private static readonly Dictionary<string, string> Flags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cinema"] = "brightness,contrast,saturation,shadowBoost,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain,axisRed,axisYellow,axisGreen,axisCyan,axisBlue,axisMagenta,uniformBrightness",
        ["Scenery"] = "brightness,contrast,saturation,shadowBoost,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain,axisRed,axisYellow,axisGreen,axisCyan,axisBlue,axisMagenta,uniformBrightness",
        ["sRGB"] = "brightness",
        ["User"] = "brightness,contrast,saturation,shadowBoost,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain,axisRed,axisYellow,axisGreen,axisCyan,axisBlue,axisMagenta,uniformBrightness",
        ["Racing"] = "brightness,contrast,saturation,shadowBoost,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain,axisRed,axisYellow,axisGreen,axisCyan,axisBlue,axisMagenta,uniformBrightness",
        ["RTS / RPG"] = "brightness,contrast,saturation,shadowBoost,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain,axisRed,axisYellow,axisGreen,axisCyan,axisBlue,axisMagenta,uniformBrightness",
        ["FPS"] = "brightness,contrast,saturation,shadowBoost,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain,axisRed,axisYellow,axisGreen,axisCyan,axisBlue,axisMagenta,uniformBrightness",
        ["MOBA"] = "brightness,contrast,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain",
        ["Night Vision"] = "brightness,contrast,shadowBoost,gamma,colorTemp,colorSpace,redGain,greenGain,blueGain,uniformBrightness",
    };

    // While HDR is on, Display Widget Center's LoadMode enables contrast, saturation
    // and color temperature for every HDR picture, including True Black 400, and
    // disables shadow boost and the RGB gains. Brightness stays usable: this panel
    // accepts it in True Black 400.
    private const string HdrAllowed = "brightness,contrast,saturation,colorTemp,gamma,axisRed,axisYellow,axisGreen,axisCyan,axisBlue,axisMagenta,uniformBrightness";

    private static readonly HashSet<string> Picture = new(StringComparer.OrdinalIgnoreCase)
    {
        "brightness", "contrast", "saturation", "shadowBoost", "gamma",
        "colorTemp", "colorSpace", "redGain", "greenGain", "blueGain",
        "axisRed", "axisYellow", "axisGreen", "axisCyan", "axisBlue", "axisMagenta", "uniformBrightness",
    };

    public static IReadOnlyList<string> BlockedBy(string? gameVisual, string? hdr, string key) =>
        BlockedBy(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["gameVisual"] = gameVisual ?? "",
            ["hdrSetting"] = hdr ?? "",
        }, key);

    public static IReadOnlyList<string> BlockedBy(IReadOnlyDictionary<string, string> values, string key)
    {
        var gameVisual = Text(values, "gameVisual");
        var hdr = Text(values, "hdrSetting");
        // The panel turns Sniper and ELMB off while it is showing an HDR picture.
        if (key == "sniper")
            return IsHdr(gameVisual) ? [string.IsNullOrWhiteSpace(hdr) ? "HDR" : hdr] : [];
        if (key == "elmb")
            return ElmbBlocks(values, gameVisual, hdr);
        if (key == "dpVersion" && Text(values, "inputSelect") is not ("DisplayPort" or "Auto"))
            return ["DisplayPort"];
        if (key == "vrr" && On(values, "elmb"))
            return ["ELMB"];
        if (key == "uniformBrightness" && On(values, "elmb"))
            return ["ELMB"];
        if (key is "hdrSetting" or "adjustableHdr")
            return IsHdr(gameVisual) ? [] : ["GameVisual"];
        if (!Picture.Contains(key))
            return [];
        if (IsHdr(gameVisual))
        {
            return HdrAllowed.Split(',').Contains(key, StringComparer.OrdinalIgnoreCase)
                ? []
                : [string.IsNullOrWhiteSpace(hdr) ? "HDR" : hdr];
        }

        if (string.IsNullOrWhiteSpace(gameVisual) || !Flags.TryGetValue(gameVisual, out var mode))
            return [];
        return mode.Split(',').Contains(key, StringComparer.OrdinalIgnoreCase) ? [] : ["GameVisual " + gameVisual];
    }

    // The manual allows ELMB only at 120 Hz, or at 240 Hz while Frame Rate Boost is on,
    // and turns it off while HDR, variable refresh, or uniform brightness is on.
    private static IReadOnlyList<string> ElmbBlocks(IReadOnlyDictionary<string, string> values, string? gameVisual, string? hdr)
    {
        var blocks = new List<string>();
        if (IsHdr(gameVisual))
            blocks.Add(string.IsNullOrWhiteSpace(hdr) ? "HDR" : hdr);
        if (On(values, "vrr"))
            blocks.Add("Variable refresh rate");
        if (On(values, "uniformBrightness"))
            blocks.Add("Uniform brightness");
        if (Level(values, "blueLight") > 0)
            blocks.Add("Blue Light Filter");
        var hz = Hertz(Text(values, "refreshRate"));
        if (hz is int rate)
        {
            var boost = On(values, "frameRateBoost");
            var ok = boost ? Math.Abs(rate - 240) <= 1 : Math.Abs(rate - 120) <= 1;
            if (!ok)
                blocks.Add(boost ? "240 Hz" : "120 Hz");
        }

        return blocks;
    }

    private static string? Text(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static bool On(IReadOnlyDictionary<string, string> values, string key) =>
        Text(values, key) is "true" or "True" or "1";

    private static int Level(IReadOnlyDictionary<string, string> values, string key) =>
        int.TryParse(Text(values, key), out var number) ? number : 0;

    private static int? Hertz(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var digits = new string(text.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var hz) ? hz : null;
    }

    public static bool Allows(string? gameVisual, string? hdr, string key) =>
        BlockedBy(gameVisual, hdr, key).Count == 0;

    public static bool IsHdr(string? gameVisual) =>
        string.Equals(gameVisual, "HDR", StringComparison.OrdinalIgnoreCase);
}

using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusMonitor;

public static class MonitorCatalog
{
    public static FeatureCatalog Build() => new()
    {
        Pages =
        [
            Page("picture", "Picture",
                Choice("gameVisual", "GameVisual", "Cinema", "Scenery", "Racing", "RTS / RPG", "FPS", "sRGB", "MOBA", "User", "Night Vision", "HDR"),
                Choice("hdrSetting", "HDR picture", "Cinema HDR", "Gaming HDR", "Console HDR", "HDR400"),
                Bool("adjustableHdr", "Adjustable HDR", "Lets contrast, saturation, and color temperature change the HDR curve."),
                Field("brightness", "Brightness", "int", 0, 100),
                Field("contrast", "Contrast", "int", 0, 100),
                Noted("colorSpace", "Display color space", "Wide gamut, sRGB, or DCI-P3. The panel locks this while HDR is on, and while GameVisual is sRGB.",
                    "Wide Gamut", "sRGB", "DCI-P3"),
                Choice("colorTemp", "Color temperature", "4000K", "5000K", "6500K", "7500K", "8200K", "9300K", "10000K", "User"),
                Field("redGain", "Red", "int", 0, 100),
                Field("greenGain", "Green", "int", 0, 100),
                Field("blueGain", "Blue", "int", 0, 100),
                Field("saturation", "Saturation", "int", 0, 100),
                Choice("gamma", "Gamma", "1.8", "2.0", "2.2", "2.4", "2.6"),
                Field("axisRed", "Six-axis saturation · Red", "int", 0, 100),
                Field("axisYellow", "Six-axis saturation · Yellow", "int", 0, 100),
                Field("axisGreen", "Six-axis saturation · Green", "int", 0, 100),
                Field("axisCyan", "Six-axis saturation · Cyan", "int", 0, 100),
                Field("axisBlue", "Six-axis saturation · Blue", "int", 0, 100),
                Field("axisMagenta", "Six-axis saturation · Magenta", "int", 0, 100)),
            Page("display", "Display",
                Field("resolution", "Resolution", "display-resolution"),
                Field("refreshRate", "Refresh rate", "display-refresh"),
                Bool("windowsHdr", "Windows HDR", "Windows signal only. Cinema, Gaming, Console, and HDR400 are the HDR GameVisual."),
                Field("frameRateBoost", "Frame Rate Boost", "bool", hint: "Panel timing flag. It can change which refresh rates Windows offers."),
                Bool("vrr", "Variable refresh rate"),
                Choice("inputSelect", "Input", "Keep current", "Auto", "DisplayPort", "HDMI-1", "HDMI-2", "USB-C"),
                Noted("dpVersion", "DisplayPort version", "DisplayPort 1.2 or 1.4. Changing it restarts the panel, so the picture drops for a moment.",
                    "DisplayPort 1.2", "DisplayPort 1.4"),
                Choice("kvm", "KVM", "Keep current", "USB-B", "USB-C", "Auto")),
            Page("lighting", "Lighting",
                Noted("auraEffect", "Aura effect", "Display Widget Center's monitor light effects. Off, static, breathing, strobing, cycle, and rainbow.",
                    "Off", "Static", "Breathing", "Strobing", "Cycle", "Rainbow"),
                Field("auraR", "Aura red", "int", 0, 255),
                Field("auraG", "Aura green", "int", 0, 255),
                Field("auraB", "Aura blue", "int", 0, 255)),
            Page("oled", "OLED",
                Bool("globalDim", "Global dimming", "Lowers the brightness of the whole picture a little."),
                Bool("screenSaver", "Screen dimming", "Dims the whole picture after it stops moving. This is the one that is easy to see.", waitForRead: true),
                Bool("outerDim", "Outer dimming", "Lowers the brightness around the brightest part of the picture."),
                Bool("uniformBrightness", "Uniform brightness", "Leave this on. It is the panel's own limit on a picture that stays still. Turning it off is what lets the screen dim, and the OSD has no other switch for that."),
                Noted("screenMove", "Screen move", "Shifts the picture a few pixels over time. Light, Middle, and Strong are how far it shifts. It does not jump.", true, "Off", "Light", "Middle", "Strong"),
                Bool("logoDim", "Adjust logo brightness", "Lowers a bright logo that stays in one place. A normal desktop does not show a change."),
                Bool("taskbarDim", "Taskbar detection", "Lowers the brightness of the taskbar area only.")),
            Page("extras", "Extras",
                Noted("pixelReminder", "Pixel cleaning reminder", "Shows a reminder after 2, 4, or 8 hours. Nothing changes when you select it.", "Off", "After 2 h", "After 4 h", "After 8 h"),
                Command("pixelClean", "Run pixel cleaning",
                    "Takes about 6 minutes and blacks the panel. Do not unplug power; the LED flashes orange."),
                Noted("crosshair", "Crosshair", "GamePlus overlay. Crosshair, timer, FPS counter, and display alignment share it, so choosing one turns the others off.",
                    "Off", "Blue big Crosshair", "Blue point", "Blue small Crosshair", "Green big Crosshair", "Green point", "Green small Crosshair", "White big Crosshair", "White Dot", "White small Crosshair"),
                Choice("gameTimer", "Timer", "Off", "30 min", "40 min", "50 min", "60 min", "90 min"),
                Choice("fpsCounter", "FPS counter", "Off", "Number", "Bar graph"),
                Bool("elmb", "ELMB", "Extreme Low Motion Blur. Available at 120 Hz, or at 240 Hz with Frame Rate Boost. Off while variable refresh, HDR, or uniform brightness is on."),
                Bool("powerLed", "Power LED", "The light under the panel."),
                Noted("sniper", "Sniper", "Zooms the center. A and B are the two reticles at that magnification. The panel disables this while HDR is on.",
                    "Off", "1.2× A", "1.2× B", "1.5× A", "1.5× B", "2.0× A", "2.0× B"),
                Bool("displayAlignment", "Display alignment", "Draws alignment lines on all four edges, for lining up several monitors. The lines move with the buttons under this switch."),
                Command("overlayUp", "Move overlay up"),
                Command("overlayDown", "Move overlay down"),
                Command("overlayLeft", "Move overlay left"),
                Command("overlayRight", "Move overlay right")),
            Page("details", "Details",
                Field("oledHours", "OLED time track", "telemetry", profileScoped: false),
                Field("monitorName", "Device", "telemetry", profileScoped: false),
                Field("monitorModel", "Exact model", "telemetry", profileScoped: false),
                Field("monitorSerial", "Serial", "telemetry", profileScoped: false),
                Field("monitorPath", "Windows path", "telemetry", profileScoped: false),
                Field("monitorDeviceId", "Device ID", "telemetry", profileScoped: false),
                Field("nativeRes", "Native resolution", "telemetry", profileScoped: false),
                Field("maxRefresh", "Maximum refresh", "telemetry", profileScoped: false)),
        ],
    };

    private static FeaturePage Page(string id, string title, params SettingField[] fields) =>
        new() { Id = id, Title = title, Fields = fields.ToList() };

    private static SettingField Field(string key, string label, string kind, int min = 0, int max = 100, bool profileScoped = true, string? hint = null, bool waitForRead = false) =>
        new()
        {
            Key = key,
            Label = label,
            Kind = kind,
            Min = min,
            Max = max,
            ProfileScoped = profileScoped,
            Hint = hint,
            WaitForRead = waitForRead,
        };

    private static SettingField Bool(string key, string label, string? hint = null, bool waitForRead = false) =>
        Field(key, label, "bool", hint: hint, waitForRead: waitForRead);

    private static SettingField Command(string key, string label, string? hint = null) =>
        Field(key, label, "command", hint: hint);

    private static SettingField Choice(string key, string label, params string[] choices) =>
        Noted(key, label, null, choices);

    private static SettingField Noted(string key, string label, string? hint, params string[] choices) =>
        Noted(key, label, hint, false, choices);

    private static SettingField Noted(string key, string label, string? hint, bool waitForRead, params string[] choices) =>
        new()
        {
            Key = key,
            Label = label,
            Kind = "choice",
            Hint = hint,
            WaitForRead = waitForRead,
            Choices = choices.ToList(),
        };
}

using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.VoidPro;

public static class VoidCatalog
{
    public static FeatureCatalog Build() => new()
    {
        Pages =
        [
            new FeaturePage
            {
                Id = "details",
                Title = "Details",
                Fields = [],
            },
            new FeaturePage
            {
                Id = "controls",
                Title = "Controls",
                Fields =
                [
                    Note("buttons", "Buttons", "Raising or lowering the mic boom always mutes or unmutes. Power and the volume-wheel click can send a headset action, a standard key, or a macro. Reset leaves the headset action."),
                    new SettingField { Key = "bindings", Label = "Headset keys", Kind = "bindings" },
                ],
            },
            new FeaturePage
            {
                Id = "macros",
                Title = "Macros",
                Fields =
                [
                    Note("macro", "Macros", "Create a sequence here, then assign it to power or the volume-wheel click. Headset actions such as toggle mute are in the key assignment list."),
                    new SettingField { Key = "macros", Label = "Macros", Kind = "macro-library" },
                ],
            },
            new FeaturePage
            {
                Id = "audio",
                Title = "Audio",
                Fields =
                [
                    new SettingField { Key = "sidetone", Label = "Sidetone", Kind = "int", Min = 0, Max = 100, Hint = "Headset microphone monitor level." },
                    new SettingField { Key = "captureVolume", Label = "Microphone volume", Kind = "int", Min = 0, Max = 100 },
                    new SettingField { Key = "muted", Label = "Microphone mute", Kind = "bool", Hint = "Mutes the microphone." },
                    new SettingField { Key = "surround", Label = "Surround", Kind = "surround", Hint = "Stereo or 5.1. Spatial sound is Windows Sonic." },
                    new SettingField { Key = "eq", Label = "Equalizer", Kind = "equalizer", Hint = "Ten-band EQ for the selected playback device." },
                    new SettingField { Key = "prompts", Label = "Voice prompts", Kind = "bool", Hint = "Plays a voice line when mute, surround, shutdown, battery, or the link changes." },
                    new SettingField { Key = "promptLines", Label = "Voice lines", Kind = "voice-lines", Hint = "Pick a wav, or leave empty for the installed Corsair line." },
                ],
            },
            new FeaturePage
            {
                Id = "lighting",
                Title = "Lighting",
                Fields = [new SettingField { Key = "lightPreset", Label = "Lighting", Kind = "lighting", Hint = "Off, solid, or a moving mode." }],
            },
            new FeaturePage
            {
                Id = "power",
                Title = "Power",
                Fields =
                [
                    new SettingField
                    {
                        Key = "shutdownMinutes",
                        Label = "Auto-shutdown minutes (0 off)",
                        Kind = "int",
                        Min = 0,
                        Max = 120,
                        Hint = "The headset shuts off after this many minutes with no audio. A microphone, volume, or connection change starts the timer over.",
                    },
                    new SettingField { Key = "powerOff", Label = "Shut off now", Kind = "command", Hint = "Plays the shutdown beeps, then sends the headset shutdown command." },
                ],
            },
        ],
    };

    private static SettingField Note(string key, string label, string hint) =>
        new() { Key = key, Label = label, Kind = "note", Hint = hint, ProfileScoped = false };
}

using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.StandardKeyboard;

public static class KeyboardCatalog
{
    public static FeatureCatalog Build() => new()
    {
        Pages =
        [
            new FeaturePage
            {
                Id = "details",
                Title = "Details",
                Fields =
                [
                    new SettingField
                    {
                        Key = "notice",
                        Label = "Software remaps",
                        Kind = "note",
                        ProfileScoped = false,
                        Hint = "This module remaps keys and runs macros while DeviceHub is running. Special keyboards with onboard memory or extra keys use their own module.",
                    },
                ],
            },
            new FeaturePage
            {
                Id = "macros",
                Title = "Macros",
                Fields =
                [
                    new SettingField { Key = "macros", Label = "Macros", Kind = "macro-library" },
                    new SettingField
                    {
                        Key = "trace",
                        Label = "Trace the next capture",
                        Kind = "bool",
                        Hint = "Logs one binding for a short time. The normal log records step counts, not every key.",
                    },
                ],
            },
        ],
    };
}

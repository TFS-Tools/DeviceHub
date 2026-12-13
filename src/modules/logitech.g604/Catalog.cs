using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

public static class G604Catalog
{
    public static FeatureCatalog Build() => new()
    {
        Pages =
        [
            Page("details", "Details",
                Field("reportRateMs", "Report rate", "int", null, 1, 8)),
            Page("dpi", "DPI",
                Field("dpiStages", "DPI stages", "dpi-stages")),
            Page("macros", "Macros",
                Field("macros", "Macros", "macro-library")),
            Page("onboard", "Onboard Memory",
                Field("onboardEditor", "Onboard memory", "onboard-editor", profileScoped: false)),
        ],
    };

    private static FeaturePage Page(string id, string title, params SettingField[] fields) =>
        new() { Id = id, Title = title, Fields = fields.ToList() };

    private static SettingField Field(string key, string label, string kind, List<string>? choices = null, int? min = null, int? max = null, bool profileScoped = true) =>
        new() { Key = key, Label = label, Kind = kind, Choices = choices ?? [], Min = min, Max = max, ProfileScoped = profileScoped };
}

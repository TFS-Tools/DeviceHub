using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.SystemBoard;

public static class SystemCatalog
{
    public static FeatureCatalog Build() => new()
    {
        Pages =
        [
            Page("cpu", "CPU", Field("cpu", "Processor", "spec-group")),
            Page("memory", "Memory", Field("memory", "Memory", "spec-group")),
            Page("board", "Board", Field("board", "Motherboard", "spec-group")),
            Page("os", "System", Field("os", "System", "spec-group")),
            Page("disks", "S.M.A.R.T.", Field("disks", "Disks", "smart-table")),
            Page("details", "Details",
                Field("cpuName", "CPU", "telemetry"),
                Field("boardLine", "Motherboard", "telemetry"),
                Field("memoryLine", "Memory", "telemetry"),
                Field("pageFile", "Page file", "telemetry"),
                Field("gpuName", "GPU", "telemetry"),
                Field("gpuLine", "Graphics", "telemetry"),
                Field("osName", "Operating system", "telemetry"),
                Field("osVersion", "Version", "telemetry"),
                Field("platformLine", "Platform", "telemetry")),
        ],
    };

    private static FeaturePage Page(string id, string title, params SettingField[] fields) =>
        new() { Id = id, Title = title, Fields = fields.ToList() };

    private static SettingField Field(string key, string label, string kind, int? min = null, int? max = null, bool profileScoped = true) =>
        new()
        {
            Key = key,
            Label = label,
            Kind = kind,
            Min = min,
            Max = max,
            ProfileScoped = profileScoped,
        };
}

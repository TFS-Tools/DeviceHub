namespace DeviceHub.Service;

// The service starts only DeviceHub from its own folder, which only administrators can
// change, and passes it no other arguments than this.
public static class Callers
{
    public const string AppName = "DeviceHub.exe";

    public static bool IsDeviceHub(string image, string folder) =>
        !string.IsNullOrWhiteSpace(image)
        && string.Equals(Path.GetFullPath(image), Path.GetFullPath(Path.Combine(folder, AppName)), StringComparison.OrdinalIgnoreCase);

    public static string Arguments(bool minimized) => minimized ? "--minimized" : "";
}

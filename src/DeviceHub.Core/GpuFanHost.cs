namespace DeviceHub.Core;

public static class GpuFanHost
{
    public static bool TryApply(bool auto, int duty, out string error) =>
        TryApply(auto, duty, 0, null, out error);

    public static bool TryApply(bool auto, int duty, int index, string? name, out string error) =>
        HostService.TryFanSet(auto, duty, index, name, out error);
}

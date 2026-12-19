using System.Security.Principal;

namespace DeviceHub.Core;

public static class Elevation
{
    public const string Missing = "This needs administrator rights. Install the DeviceHub Service in Settings: it starts DeviceHub with them.";

    public static bool IsAdmin { get; } = Check();

    private static bool Check()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

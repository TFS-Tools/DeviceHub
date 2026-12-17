using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

// How often a mouse is polled. Buttons and the wheel arrive on the read thread, so
// a mouse that is set up only needs a slow check. One that is not set up yet does
// nothing for the user, so it is finished in one go.
public static class MousePace
{
    private const int SettledMs = 4000;
    private const int SetupMs = 500;
    private const int SetupRounds = 6;

    // Requests in a row without any answer after which the mouse is taken as gone.
    public const int SilentLimit = 2;

    public static bool Settled(DeviceSnapshot snapshot) =>
        snapshot.Values.TryGetValue("settled", out var settled) && settled == "yes";

    public static int Rounds(DeviceSnapshot snapshot) => Settled(snapshot) ? 1 : SetupRounds;

    public static int IntervalMs(DeviceSnapshot snapshot, int configured) =>
        Settled(snapshot) ? Math.Max(configured, SettledMs) : SetupMs;

    // A HID++ event (software id 0) of the feature that reports the wireless link.
    public static bool IsReconnect(DeviceSnapshot snapshot, byte[] report) =>
        report.Length > 4 && report[0] == 0x11 && report[3] == 0
        && snapshot.Values.TryGetValue("linkFeature", out var text)
        && int.TryParse(text, out var index) && index > 0 && report[2] == index;
}

using DeviceHub.Modules.AsusMonitor;
using DeviceHub.Core;

namespace DeviceHub.Core.Tests;

// Windows keeps listing switched-off monitors under the output that is still in
// use. DeviceHub must pick the one that is on, and never a different monitor.
public class MonitorLookupTests
{
    private static MonitorInfo Monitor(string serial, string path) =>
        new() { GroupId = "monitor-" + serial, Serial = serial, DeviceName = path, DeviceId = "", Model = "XG32UCWMG", Description = "" };

    [Theory]
    [InlineData(new uint[] { 2, 3, 2, 2 }, 1)] // one ROG left on, listed after a monitor that is off
    [InlineData(new uint[] { 3 }, 0)]
    [InlineData(new uint[] { 0, 0 }, 0)] // no flag at all: keep the first as before
    public void TheActiveMonitorIsPicked(uint[] flags, int expected) =>
        Assert.Equal(expected, MonitorInventory.ActiveMonitorIndex(flags));

    [Fact]
    public void AMonitorKeepsItsSettingsWhenWindowsRenumbersIt()
    {
        MonitorInfo[] items = [Monitor("T867", @"\\.\DISPLAY1")];
        Assert.Equal("T867", MonitorInventory.Pick(items, "T867", @"\\.\DISPLAY4")?.Serial);
    }

    [Fact]
    public void ASwitchedOffMonitorIsNotReplacedByAnotherOne()
    {
        // T865 was DISPLAY1. It is off now and Windows gave that number to T867.
        MonitorInfo[] items = [Monitor("T867", @"\\.\DISPLAY1")];
        Assert.Null(MonitorInventory.Pick(items, "T865", @"\\.\DISPLAY1"));
    }

    [Fact]
    public void AMonitorWithoutASerialIsStillFoundByItsOutput()
    {
        MonitorInfo[] items = [Monitor("DISPLAY1", @"\\.\DISPLAY1")];
        Assert.NotNull(MonitorInventory.Pick(items, "T865", @"\\.\DISPLAY1"));
    }

    [Theory]
    [InlineData("UID4353", "T867")]
    [InlineData("UID4355", "T865")]
    [InlineData("UID9999", null)] // unknown output: no guess
    [InlineData("", null)] // two candidates: no guess
    public void ASerialIsNeverGuessedBetweenTwoMonitors(string uid, string? expected)
    {
        (string, string)[] rows = [("UID4355", "T865"), ("UID4353", "T867")];
        Assert.Equal(expected, MonitorInventory.SerialFor(uid, rows));
    }
}

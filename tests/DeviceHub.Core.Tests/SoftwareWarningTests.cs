using DeviceHub.Core;
using DeviceHub.Modules.AsusMonitor;
using DeviceHub.Modules.AsusTufGpu;
using DeviceHub.Modules.EvgaClc;
using DeviceHub.Modules.G604;
using Serilog.Events;

namespace DeviceHub.Core.Tests;

public sealed class SoftwareWarningTests
{
    private static List<VendorConflict> Check(string image, bool gpuOn)
    {
        var gpu = new AsusTufGpuModule();
        DeviceRecord[] records =
        [
            new() { InstanceId = "gpu", ModuleId = gpu.ModuleId, Manufacturer = "ASUS", Enabled = gpuOn },
            new() { InstanceId = "monitor", ModuleId = new AsusMonitorModule().ModuleId, Manufacturer = "ASUS", Enabled = true },
        ];
        return ManufacturerWatch.EvaluateScoped([new RunningImage(image, 7)], records,
            ManufacturerWatch.Owned(gpu.ModuleId, gpu.VendorProcesses));
    }

    [Theory]
    [InlineData("GPU Tweak III.exe")]
    [InlineData("ASUSGPUFanService.exe")]
    public void GpuTweakIsReportedForTheGpuOnly(string image)
    {
        var conflict = Assert.Single(Check(image, gpuOn: true));
        Assert.Equal("ASUS GPU Tweak III", conflict.Product);
        Assert.Contains("fans", conflict.Effect);
        Assert.True(conflict.Concerns(new DeviceRecord { ModuleId = "asus.tuf-gpu", Manufacturer = "ASUS" }));
        Assert.False(conflict.Concerns(new DeviceRecord { ModuleId = "asus.monitor", Manufacturer = "ASUS" }));
    }

    [Fact]
    public void GpuTweakIsNoProblemWhileTheGpuModuleIsOff() => Assert.Empty(Check("GPU Tweak III.exe", gpuOn: false));

    [Theory]
    [InlineData("Warning", LogEventLevel.Information, false, false)]
    [InlineData("Warning", LogEventLevel.Warning, false, true)]
    [InlineData("Warning", LogEventLevel.Information, true, true)]
    [InlineData("Warning", LogEventLevel.Debug, true, false)]
    [InlineData("Debug", LogEventLevel.Debug, false, true)]
    public void OnlyFunctionsOnTrialWriteDetails(string level, LogEventLevel entry, bool trial, bool written)
    {
        var old = HubLog.LevelSwitch.MinimumLevel;
        try
        {
            HubLog.LevelSwitch.MinimumLevel = HubLog.Parse(level);
            Assert.Equal(written, HubLog.Writes(entry, trial));
        }
        finally
        {
            HubLog.LevelSwitch.MinimumLevel = old;
        }
    }

    [Fact]
    public void ProvenModulesAreNotOnTrial()
    {
        Assert.False(new G604Module().Capabilities.OnTrial);
        Assert.True(new AsusTufGpuModule().Capabilities.OnTrial);
        Assert.True(new EvgaClcModule().Capabilities.OnTrial);
    }

    [Fact]
    public void AnOldLogLevelMovesToWarningsOnce()
    {
        var old = new LoggingSettings { Level = "Information", Version = 0 };
        old.Upgrade();
        Assert.Equal("Warning", old.Level);
        old.Level = "Debug";
        old.Upgrade();
        Assert.Equal("Debug", old.Level);
    }
}

using System.Text.RegularExpressions;
using DeviceHub.Core;
using DeviceHub.Modules.AsusMonitor;
using DeviceHub.Modules.AsusTufGpu;
using DeviceHub.Modules.EvgaClc;
using DeviceHub.Modules.G604;
using DeviceHub.Modules.StandardKeyboard;
using DeviceHub.Modules.VoidPro;
using DeviceHub.Modules.SystemBoard;
using Xunit.Abstractions;

namespace DeviceHub.Core.Tests;

public class ModuleLayoutTests(ITestOutputHelper output)
{
    private static string Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (Directory.Exists(Path.Combine(folder.FullName, "src", "DeviceHub.Core")))
                return folder.FullName;
        }

        throw new DirectoryNotFoundException("The source folder was not found.");
    }

    // DeviceHub is the window and the slots. Names of makers and models belong into the
    // modules. These numbers may only go down.
    [Theory]
    [InlineData("DeviceHub.Core", 0)]
    [InlineData("DeviceHub.App", 0)]
    public void MainAppNamesFewerDevicesThanBefore(string project, int allowed)
    {
        var names = new Regex(@"corsair|logitech|logi_|lghub|g604|icue|asus|rog strix|xg32|nvidia|nvapi|geforce|evga|asetek|usbxpress|k200|hs[5-8]0|\bvoid[- ](elite|pro)", RegexOptions.IgnoreCase);
        var counts = Directory.EnumerateFiles(Path.Combine(Root(), "src", project), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(@"\obj\") && !path.Contains(@"\bin\"))
            .Select(path => (File: Path.GetFileName(path), Count: File.ReadLines(path).Count(line => names.IsMatch(line))))
            .Where(item => item.Count > 0)
            .OrderByDescending(item => item.Count)
            .ToList();
        foreach (var (file, count) in counts)
            output.WriteLine(count + " " + file);
        var total = counts.Sum(item => item.Count);
        Assert.True(total <= allowed, $"{project}: {total} lines name a maker or model, {allowed} are allowed. " + string.Join(", ", counts));
    }

    [Theory]
    [InlineData(typeof(EvgaClcModule), typeof(ClcDriver))]
    [InlineData(typeof(AsusTufGpuModule), typeof(GpuDriver))]
    [InlineData(typeof(AsusMonitorModule), typeof(MonitorDriver))]
    [InlineData(typeof(SystemModule), typeof(SystemDriver))]
    public void DeviceHubLoadsTheDriverOfAModule(Type module, Type driver)
    {
        var loaded = TestModules.Loaded((IDeviceModule)Activator.CreateInstance(module)!);
        Assert.Equal(driver.FullName, ModuleParts.Driver(loaded)?.GetType().FullName);
        Assert.Same(ModuleParts.Driver(loaded), ModuleParts.Driver(loaded));
    }

    public static TheoryData<Type, string?, string> ModulePictures => new()
    {
        { typeof(G604Module), "side", "" }, { typeof(G604Module), null, "" },
        { typeof(VoidProModule), "top", "" }, { typeof(VoidProModule), null, "" },
        { typeof(EvgaClcModule), null, "" }, { typeof(AsusTufGpuModule), null, "" },
        { typeof(StandardKeyboardModule), null, "Logitech K200" },
    };

    [Theory]
    [MemberData(nameof(ModulePictures))]
    public void ModulesBringTheirOwnPictures(Type type, string? view, string product)
    {
        var module = TestModules.Loaded((IDeviceModule)Activator.CreateInstance(type)!);
        var name = ModuleParts.Surface(module)!.Pictures(view, product).Last();
        using var picture = ModuleParts.Picture(module, name);
        Assert.True(picture?.Length > 10_000, name);
    }

    [Fact]
    public void CoolerNeverStoresIntoItsOwnMemory()
    {
        var driver = new ClcDriver();
        Assert.True(driver.Allows(Usb([0x13, 1], [0x14, 2])));
        Assert.False(driver.Allows(Usb([0x21, 0])));
        Assert.False(driver.Allows(Usb([0x13, 1], [0x21, 0])));
        Assert.False(driver.Allows(Usb([])));
        Assert.False(driver.Allows(new ProtocolRequest { Kind = ReportKind.Output, Buffer = [0x13] }));

        static ProtocolRequest Usb(byte[] first, params byte[][] more) =>
            new() { Kind = ReportKind.UsbBulk, Buffer = first, ExtraBuffers = [.. more] };
    }

    [Theory]
    [InlineData("thermal.get", true)]
    [InlineData("cooler.set", true)]
    [InlineData("clocks.set", false)]
    [InlineData("", false)]
    public void GraphicsCardTakesReadingsAndFanSpeedOnly(string call, bool allowed) =>
        Assert.Equal(allowed, new GpuDriver().Allows(new ProtocolRequest { Kind = ReportKind.Nvapi, HostCall = call }));

    // The stored record is found again by these values.
    [Fact]
    public void FoundDevicesKeepTheirStoredIdentity()
    {
        foreach (var card in new GpuDriver().Find().Where(item => item.ProductId == 0))
        {
            Assert.StartsWith("nvapi-0-", card.GroupId);
            Assert.Equal(card.Product, card.Serial);
            Assert.Equal(card.Product, Assert.Single(card.Collections).InstanceId);
        }

        var pc = Assert.Single(new SystemDriver().Find());
        Assert.Equal(("system-board", "system-board", 0xD8B0, 1), (pc.GroupId, pc.Serial, pc.VendorId, pc.ProductId));
    }

    [Fact]
    public void ModulesRepairWhatOlderVersionsStored()
    {
        var old = new StoredDevice { Nickname = "690LC", Product = "Asetek USB Device", PollMilliseconds = 1000 };
        Assert.True(new ClcDriver().Repair(old));
        Assert.Equal(("EVGA CLC 240", "EVGA CLC 240", 250), (old.Nickname, old.Product, old.PollMilliseconds));
        Assert.False(new ClcDriver().Repair(old));
        Assert.False(new MonitorDriver().Keeps(new StoredDevice { Nickname = "PG27", Product = "PG27" }));
        Assert.True(new MonitorDriver().Keeps(new StoredDevice { Nickname = "Left", Product = "ASUS XG32UCWMG" }));
    }
}

internal static class TestModules
{
    public static LoadedModule Loaded(IDeviceModule module) => new()
    {
        ModuleId = module.ModuleId,
        DisplayName = module.DisplayName,
        Manufacturer = module.Manufacturer,
        AssemblyPath = module.GetType().Assembly.Location,
        MatchRules = module.MatchRules,
        VendorProcesses = module.VendorProcesses,
        Catalog = module.Catalog,
        Layout = module.Layout,
        Capabilities = module.Capabilities,
    };
}

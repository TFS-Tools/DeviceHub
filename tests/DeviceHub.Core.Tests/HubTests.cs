using System.Text;
using System.Text.Json;
using DeviceHub.Core;
using DeviceHub.ModuleSdk;
using DeviceHub.Modules.AsusTufGpu;
using DeviceHub.Modules.AsusMonitor;
using DeviceHub.Modules.SystemBoard;
using DeviceHub.Modules.EvgaClc;
using DeviceHub.Modules.G604;
using DeviceHub.Modules.VoidPro;

namespace DeviceHub.Core.Tests;

public class SecurityTests
{
    [Fact]
    public void FirstPartyKeyIsPinned()
    {
        Assert.Equal(32, FirstPartyKey.PublicKey.Length);
    }

    [Fact]
    public void SignedPackageVerifiesAndTamperFails()
    {
        var keys = PackageVerifier.CreateKeyPair();
        var assembly = Encoding.UTF8.GetBytes("module-bytes");
        var manifest = new PackageManifest
        {
            ModuleId = "example.module",
            Version = "1.0.0",
            AssemblyFile = "module.dll",
            EntryType = "Example",
        };
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dhub");
        PackageVerifier.WritePackage(path, manifest, assembly, keys.PrivateKey);
        var trusted = new[] { Convert.ToBase64String(keys.PublicKey) };
        var verified = PackageVerifier.TryVerify(path, trusted, developerMode: false, out var reason);
        Assert.NotNull(verified);
        Assert.True(verified!.SignatureTrusted);
        Assert.Equal("", reason);

        using (var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry("module.dll")!;
            using var stream = entry.Open();
            stream.WriteByte(1);
        }

        var rejected = PackageVerifier.TryVerify(path, trusted, developerMode: false, out var rejectReason);
        Assert.Null(rejected);
        Assert.Contains("hash", rejectReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VendorCollectionPolicyRefusesMouseAndKeyboard()
    {
        Assert.Throws<InvalidOperationException>(() => CollectionPolicy.EnsureVendorOpen(0x0001, 0x0002));
        Assert.Throws<InvalidOperationException>(() => CollectionPolicy.EnsureVendorOpen(0x0001, 0x0006));
        CollectionPolicy.EnsureVendorOpen(0xFF00, 0x0001);
    }

    [Fact]
    public void BuiltinModulePathMustStayBesideTheApp()
    {
        var outside = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "DeviceHub.Modules.G604.dll"));
        Assert.False(ModulePathPolicy.IsLoadAllowed(outside, packageVerified: false));
    }
}

public class ProfileTests
{
    [Fact]
    public void LastProfileCannotBeDeleted()
    {
        var id = "instance-" + Guid.NewGuid().ToString("N");
        var profile = ProfileLibrary.CreateDefault(id, "logitech.g604");
        var deleted = ProfileLibrary.TryDelete(id, profile.Id, remainingCount: 1, out var error);
        Assert.False(deleted);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TwoInstancesDoNotShareAFolder()
    {
        var a = ProfileLibrary.Sanitize("HID\\VID_046D&PID_4085\\a");
        var b = ProfileLibrary.Sanitize("HID\\VID_046D&PID_4085\\b");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void ManufacturerImportFindsG604ProfilesWhenGHubIsInstalled()
    {
        var db = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LGHUB", "settings.db");
        if (!File.Exists(db))
            return;
        var items = new GHubImport().Scan().ToList();
        Assert.Contains(items, item => item.CompleteProfile && item.Settings.ContainsKey("reportRateMs"));
        Assert.Contains(items, item => !item.CompleteProfile && item.Title.StartsWith("DPI stages", StringComparison.Ordinal));
        Assert.Equal(1, ReportRate.NormalizeMs(1000));
    }
}

public class WatchTests
{
    internal static readonly List<VendorProcessName> Programs =
        new IDeviceModule[] { new G604Module(), new VoidProModule(), new DeviceHub.Modules.StandardKeyboard.StandardKeyboardModule() }
            .SelectMany(module => ManufacturerWatch.Owned(module.ModuleId, module.VendorProcesses)).ToList();

    // Mouse and keyboard name the same program. Both have to be warned about.
    [Fact]
    public void OneProgramCanDisturbDevicesOfTwoModules()
    {
        DeviceRecord[] records =
        [
            new() { InstanceId = "m1", ModuleId = "logitech.g604", Enabled = true },
            new() { InstanceId = "k1", ModuleId = "standard.keyboard", Enabled = true },
        ];
        var conflicts = ManufacturerWatch.EvaluateScoped([new RunningImage("lghub.exe", 5)], records, Programs);
        Assert.All(records, record => Assert.Contains(conflicts, item => item.Concerns(record)));
    }

    [Fact]
    public void IcueIsQuietWithoutACorsairDevice()
    {
        var running = new[] { new RunningImage("iCUE.exe", 10) };
        var records = new[]
        {
            new DeviceRecord { InstanceId = "k1", ModuleId = "standard.keyboard", Manufacturer = "Logitech", Enabled = true, Product = "K200" },
        };
        var conflicts = ManufacturerWatch.EvaluateScoped(running, records, Programs);
        Assert.Empty(conflicts);
    }

    [Fact]
    public void GHubAgentBlocksWhileItIsRunning()
    {
        var running = new[] { new RunningImage("lghub_agent", 42) };
        var records = new[]
        {
            new DeviceRecord { InstanceId = "m1", ModuleId = "logitech.g604", Manufacturer = "Logitech", Enabled = true, Product = "G604" },
        };
        var conflicts = ManufacturerWatch.EvaluateScoped(running, records, Programs);
        Assert.Single(conflicts);
        Assert.Equal(42, conflicts[0].Pid);
    }

    [Fact]
    public void LgHubOverlayAlsoBlocksLogitech()
    {
        var running = new[] { new RunningImage("lghub_overlay", 88) };
        var records = new[]
        {
            new DeviceRecord { InstanceId = "m1", ModuleId = "logitech.g604", Manufacturer = "Logitech", Enabled = true, Product = "G604" },
        };
        var conflicts = ManufacturerWatch.EvaluateScoped(running, records, Programs);
        Assert.Single(conflicts);
        Assert.Equal("Logitech", conflicts[0].Manufacturer);
    }

    [Fact]
    public void GHubAgentStillBlocksAfterTheTrayIsIgnored()
    {
        var running = new[]
        {
            new RunningImage("lghub_system_tray.exe", 9),
            new RunningImage("lghub_agent.exe", 42),
        };
        var records = new[]
        {
            new DeviceRecord { InstanceId = "m1", ModuleId = "logitech.g604", Manufacturer = "Logitech", Enabled = true, Product = "G604" },
        };
        var conflicts = ManufacturerWatch.EvaluateScoped(running, records, Programs);
        Assert.Contains(conflicts, item => item.ImageName.Contains("agent", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(conflicts, item => item.ImageName.Contains("tray", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GHubTrayDoesNotBlockTheReceiver()
    {
        var running = new[] { new RunningImage("lghub_system_tray.exe", 9) };
        var records = new[]
        {
            new DeviceRecord { InstanceId = "m1", ModuleId = "logitech.g604", Manufacturer = "Logitech", Enabled = true, Product = "G604" },
        };
        var conflicts = ManufacturerWatch.EvaluateScoped(running, records, Programs);
        Assert.Empty(conflicts);
    }

    [Fact]
    public void UpdaterDoesNotBlock()
    {
        var running = new[] { new RunningImage("lghub_updater.exe", 7) };
        var records = new[]
        {
            new DeviceRecord { InstanceId = "m1", ModuleId = "logitech.g604", Manufacturer = "Logitech", Enabled = true },
        };
        var conflicts = ManufacturerWatch.EvaluateScoped(running, records, Programs);
        Assert.Empty(conflicts);
    }
}

public class DeviceModuleTests
{
    [Fact]
    public void G604PingDoesNotHardcodeFeatureIndexes()
    {
        var module = new G604Module();
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
        });
        Assert.Single(turn.Requests);
        Assert.Equal(0x11, turn.Requests[0].Buffer[0]);
        Assert.Equal(0x00, turn.Requests[0].Buffer[2]);
    }

    [Fact]
    public void G604RefusesOnboardWriteWithoutAConfirmedLayout()
    {
        // Onboard writes happen during the poll loop and only once the active sector
        // CRC is confirmed. An unconfirmed layout must never produce a flash write.
        var module = new G604Module();
        var profile = JsonSerializer.Serialize(new { settings = new { storage = "on Device", dpi = 800 } });
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = profile,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"onboardMode":1,"spyStopped":true,"profileFormat":3,"dumpComplete":true,"crcVerified":false,"features":{"33024":9}}""",
        });
        Assert.DoesNotContain(turn.Requests, request => request.Id is "sector-begin" or "sector-write" or "sector-end");
    }

    [Fact]
    public void G604ModeHostWritesOnboardModeTwo()
    {
        var module = new G604Module();
        var turn = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            ProfileJson = JsonSerializer.Serialize(new { settings = new { reportRateMs = 1 } }),
            OpaqueState = """{"identityConfirmed":true,"features":{"33024":9,"32864":5}}""",
            Action = "mode-host",
        });
        Assert.False(turn.Failed);
        Assert.Contains(turn.Requests, request => request.Id == "onboard-mode-set" && request.Buffer[4] == 2);
        Assert.Contains(turn.Requests, request => request.Id == "onboard-mode");
        Assert.DoesNotContain(turn.Requests, request => request.Id == "rate");
    }

    [Fact]
    public void G604ModeStopsAfterTheMouseGet()
    {
        var module = new G604Module();
        var turn = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            OpaqueState = """{"identityConfirmed":true,"features":{"33024":9},"onboardMode":1}""",
            Action = "mode-onboard",
            Exchanges =
            [
                new ProtocolExchange { Id = "onboard-mode-set", Success = true, Response = [0x11, 0xFF, 0x09, 0x18, 0, 0, 0] },
                new ProtocolExchange { Id = "onboard-mode", Success = true, Response = [0x11, 0xFF, 0x09, 0x28, 1, 0, 0] },
            ],
        });
        Assert.False(turn.Failed);
        Assert.True(turn.Done);
        Assert.Empty(turn.Requests);
        Assert.Equal("onboard", turn.Snapshot?.Values["onboardMode"]);
    }

    [Fact]
    public void LogLineMatchesDeviceTokens()
    {
        Assert.True(HubLog.IsDeviceLine("[WRN] [046DC539abc] ping failed"));
        Assert.True(HubLog.IsForDevice("[WRN] [046DC539abc] ping failed", "046DC539abc"));
        Assert.False(HubLog.IsDeviceLine("Module host connected. 3 modules loaded."));
        Assert.False(HubLog.IsForDevice("Module host connected. 3 modules loaded.", "046DC539abc"));
    }

    [Fact]
    public void EnergyKeepsDesktopAt125HzUntilAGameStarts()
    {
        var profile = new ProfileDocument();
        profile.Settings["storage"] = JsonSerializer.SerializeToElement("software");
        profile.Settings["reportRateMs"] = JsonSerializer.SerializeToElement(1);
        profile.Settings["energyRate"] = JsonSerializer.SerializeToElement(true);
        Assert.Equal(4, MouseEnergy.EffectiveRateMs(profile, false));
        Assert.Equal(1, MouseEnergy.EffectiveRateMs(profile, true));
        profile.Settings[MouseEnergy.DesktopHzKey] = JsonSerializer.SerializeToElement(125);
        Assert.Equal(8, MouseEnergy.EffectiveRateMs(profile, false));
        profile.Settings["energyRate"] = JsonSerializer.SerializeToElement(false);
        Assert.Equal(1, MouseEnergy.EffectiveRateMs(profile, false));
        profile.Settings["energyRate"] = JsonSerializer.SerializeToElement(true);
        profile.Settings["storage"] = JsonSerializer.SerializeToElement("on Device");
        Assert.Equal(1, MouseEnergy.EffectiveRateMs(profile, false));
        Assert.True(MouseEnergy.PathLooksLikeGame(@"C:\Program Files (x86)\Steam\steamapps\common\Game\game.exe"));
        Assert.False(MouseEnergy.PathLooksLikeGame(@"C:\Windows\explorer.exe"));
        var registered = new[]
        {
            @"C:\Program Files (x86)\StarCraft II\Versions\Base98745\SC2_x64.exe",
            @"C:\Program Files (x86)\World of Warcraft\_retail_\Wow.exe",
            @"C:\jdk\bin\javaw.exe",
        };
        Assert.True(MouseEnergy.MatchesRegisteredGame("SC2_x64", "", registered));
        Assert.True(MouseEnergy.MatchesRegisteredGame("Wow", @"C:\Program Files (x86)\World of Warcraft\_retail_\Wow.exe", registered));
        Assert.False(MouseEnergy.MatchesRegisteredGame("Cursor", @"C:\Users\TFS\AppData\Local\Programs\cursor\Cursor.exe", registered));
        Assert.False(MouseEnergy.MatchesRegisteredGame("Battle.net", @"C:\Program Files (x86)\Battle.net\Battle.net.exe", registered));
        Assert.False(MouseEnergy.MatchesRegisteredGame("javaw", "", registered));
        Assert.True(MouseEnergy.IsMediaEditor("Photoshop", @"C:\Program Files\Adobe\Adobe Photoshop 2025\Photoshop.exe"));
        Assert.True(MouseEnergy.IsMediaEditor("Resolve", @"C:\Program Files\Blackmagic Design\DaVinci Resolve\Resolve.exe"));
        Assert.False(MouseEnergy.IsMediaEditor("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"));
    }

    [Fact]
    public void G604PollWritesTheEnergyRate()
    {
        var module = new G604Module();
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            HostReportRateMs = 1,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"wheelSettled":true,"wheelWanted":1,"features":{"32864":5},"reportRateMs":"8","rateList":"1,2,4,8"}""",
        });
        Assert.False(turn.Failed);
        Assert.Contains(turn.Requests, request => request.Id == "rate" && request.Buffer[4] == 1);
        Assert.DoesNotContain(turn.Requests, request => request.Id.StartsWith("sector", StringComparison.Ordinal));
    }

    [Fact]
    public void G604PollLeavesAMatchingEnergyRateAlone()
    {
        var module = new G604Module();
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            HostReportRateMs = 8,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"33024":9,"32864":5},"reportRateMs":"8"}""",
        });
        Assert.False(turn.Failed);
        Assert.DoesNotContain(turn.Requests, request => request.Id == "rate");
    }

    [Fact]
    public void G604SoftwareRateDoesNotTouchOnboardFlash()
    {
        var module = new G604Module();
        var turn = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            ProfileJson = JsonSerializer.Serialize(new { settings = new { storage = "software", reportRateMs = 1 } }),
            OpaqueState = """{"identityConfirmed":true,"features":{"33024":9,"32864":5},"sectorHex":["00010100FFFF","02000000"]}""",
            Action = "apply",
        });
        Assert.False(turn.Failed);
        Assert.Contains(turn.Requests, request => request.Id == "rate" && request.Buffer[4] == 1);
        Assert.DoesNotContain(turn.Requests, request => request.Id.StartsWith("sector", StringComparison.Ordinal));
    }

    [Fact]
    public void G604OnboardApplyLeavesTheFlashAlone()
    {
        // Onboard slots only change when a profile is copied onto one.
        var module = new G604Module();
        var turn = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            ProfileJson = JsonSerializer.Serialize(new { settings = new { storage = "on Device", reportRateMs = 1 } }),
            OpaqueState = """{"identityConfirmed":true,"features":{"33024":9,"32864":5},"sectorHex":["00010100FFFF","02000000"],"sectorSize":4}""",
            Action = "apply",
        });
        Assert.False(turn.Failed);
        Assert.DoesNotContain(turn.Requests, request => request.Id.StartsWith("sector", StringComparison.Ordinal));
        Assert.DoesNotContain(turn.Requests, request => request.Id == "rate");
    }

    [Fact]
    public void G604PollDoesNotWriteRateOrMode()
    {
        var module = new G604Module();
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            ProfileJson = JsonSerializer.Serialize(new { settings = new { reportRateMs = 1 } }),
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"32864":5,"33024":9},"reportRateMs":"2","rateList":"1,2,4,8"}""",
        });
        Assert.DoesNotContain(turn.Requests, request => request.Id is "rate" or "onboard-mode-set");
    }

    [Fact]
    public void G604ReportRateComesOnlyFromTheMouseGet()
    {
        var module = new G604Module();
        var identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" };
        var wanted = JsonSerializer.Serialize(new { settings = new { reportRateMs = 1 } });

        var fromProfile = module.Poll(new ModuleContext
        {
            Identity = identity,
            ProfileJson = wanted,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"32864":5}}""",
        });
        Assert.False(fromProfile.Snapshot?.Values.ContainsKey("reportRateMs"));

        var fromGuess = module.Poll(new ModuleContext
        {
            Identity = identity,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"32864":5},"reportRateMs":"1000"}""",
        });
        Assert.False(fromGuess.Snapshot?.Values.ContainsKey("reportRateMs"));

        var fromSetEcho = module.Poll(new ModuleContext
        {
            Identity = identity,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"32864":5}}""",
            Exchanges =
            [
                new ProtocolExchange { Id = "rate", Success = true, Response = [0x11, 0xFF, 0x05, 0x28, 1, 0, 0] },
                new ProtocolExchange { Id = "rate-now", Success = true, Response = [0x11, 0xFF, 0x05, 0x28, 1, 0, 0] },
            ],
        });
        Assert.False(fromSetEcho.Snapshot?.Values.ContainsKey("reportRateMs"));

        var fromGet = module.Poll(new ModuleContext
        {
            Identity = identity,
            ProfileJson = wanted,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"32864":5}}""",
            Exchanges =
            [
                new ProtocolExchange { Id = "rate-now", Success = true, Response = [0x11, 0xFF, 0x05, 0x18, 2, 0, 0] },
            ],
        });
        Assert.Equal("2", fromGet.Snapshot?.Values["reportRateMs"]);
    }

    [Fact]
    public void G604SetsReportRateWithTheSetFunction()
    {
        var module = new G604Module();
        var profile = JsonSerializer.Serialize(new { settings = new { reportRateMs = 4 } });
        var turn = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            ProfileJson = profile,
            OpaqueState = """{"identityConfirmed":true,"features":{"32864":5}}""",
            Action = "apply",
        });
        Assert.False(turn.Failed);
        Assert.Contains(turn.Requests, request => request.Buffer.Length > 3 && request.Buffer[3] == 0x28 && request.Buffer[4] == 4);
        Assert.Contains(turn.Requests, request => request.Id == "rate-now");
    }

    [Fact]
    public void ReceiverStaysReadOnlyUntilTheNameIsG604()
    {
        var module = new G604Module();
        var profile = JsonSerializer.Serialize(new { settings = new { dpi = 800 } });
        var turn = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0xC539, Product = "USB Receiver" },
            ProfileJson = profile,
            Action = "apply",
        });
        Assert.True(turn.Failed);
        Assert.Contains("G604", turn.Error);
        Assert.Empty(turn.Requests);
    }

    [Fact]
    public void ConfirmedSectorCrcStillRefusesButtonWritesWithoutASector()
    {
        // A confirmed CRC is not enough on its own: without a readable active profile
        // sector the planner cannot run, so no flash write is produced.
        var module = new G604Module();
        var profile = JsonSerializer.Serialize(new { settings = new { storage = "on Device", dpi = 800 } });
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = profile,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"onboardMode":1,"spyStopped":true,"crcVerified":true,"dumpComplete":true,"profileFormat":3,"features":{"33024":9}}""",
        });
        Assert.DoesNotContain(turn.Requests, request => request.Id is "sector-begin" or "sector-write" or "sector-end");
    }

    [Fact]
    public void G604Format3ButtonTableIsAtOffset32()
    {
        var directory = new byte[32];
        directory[0] = 0x00;
        directory[1] = 0x01;
        directory[2] = 0x01;
        directory[4] = 0xFF;
        directory[5] = 0xFF;
        var profile = new byte[255];
        profile[0] = 1;
        for (var index = 0; index < 16; index++)
        {
            var at = 32 + (index * 4);
            profile[at] = 0x80;
            profile[at + 1] = 0x01;
            profile[at + 3] = 0x01;
        }

        Assert.True(OnboardFormat3.TryRead([Convert.ToHexString(directory), Convert.ToHexString(profile)], 16, out var map));
        Assert.Equal(32, map.ButtonOffset);
        Assert.Equal(96, map.GShiftOffset);
        Assert.Equal("left", map.Buttons[0].ControlId);
        Assert.Equal("g4", map.Buttons[3].ControlId);
        Assert.Equal("Left click", map.Buttons[0].Summary);
    }

    [Fact]
    public void G604CatalogHasControlsAndMacrosWithoutLightingOrVoice()
    {
        var module = new G604Module();
        Assert.DoesNotContain(module.Catalog.Pages, page => page.Id is "lighting" or "power" or "audio");
        Assert.Contains(module.Catalog.Pages, page => page.Id == "macros");
        Assert.DoesNotContain(module.Catalog.Pages, page => page.Id == "advanced");
        Assert.Contains(module.Catalog.Pages.First(page => page.Id == "dpi").Fields, field => field.Kind == "dpi-stages");
        Assert.DoesNotContain(module.Catalog.Pages.SelectMany(page => page.Fields), field => field.Kind is "note" or "bindings" || !string.IsNullOrWhiteSpace(field.Hint));
        Assert.Equal("DPI", module.Catalog.Pages.First(page => page.Id == "dpi").Title);
        Assert.Contains(module.Catalog.Pages.First(page => page.Id == "details").Fields, field => field.Key == "reportRateMs");
        Assert.DoesNotContain(module.Catalog.Pages.First(page => page.Id == "details").Fields, field => field.Key is "storage" or "pollMs");
        Assert.Contains(module.VendorProcesses, item => item.ImageName == "lghub*" && item.BlocksDeviceAccess);
        Assert.Contains(module.Catalog.Pages.First(page => page.Id == "macros").Fields, field => field.Kind == "macro-library");
        Assert.DoesNotContain(module.Catalog.Pages.First(page => page.Id == "macros").Fields, field => field.Kind == "bindings");
        var side = Assert.Single(module.Layout.Views, view => view.Id == "side");
        Assert.True(side.Photo);
        Assert.Contains(side.Targets, target => target.ControlId == "g4");
        var top = module.Layout.Views.Single(view => view.Id == "top");
        Assert.Contains(top.Targets, target => target.ControlId == "dpi-up");
        Assert.Contains(top.Targets, target => target.ControlId == "g-shift");
        Assert.Contains(top.Targets, target => target.ControlId == "g12");
        Assert.Contains(top.Targets, target => target.ControlId == "g13");
        Assert.Equal("DPI up", G604Controls.Label("dpi-up"));
        Assert.Equal("Back", G604Controls.Label("g12"));
        Assert.Equal("dpi-down", G604Controls.HostAction("dpi-down"));
        Assert.Null(G604Controls.HostAction("g4"));
        Assert.Null(G604Controls.HostAction("g5"));
        Assert.Null(G604Controls.HostAction("g6"));
        Assert.Equal("mouse-back", G604Controls.HostAction("g12"));
        Assert.Equal("mouse-forward", G604Controls.HostAction("g13"));
        Assert.Contains("dpi-down", G604Controls.FromMask(1 << 9));
        Assert.Contains("dpi-up", G604Controls.FromMask(1 << 10));
        Assert.Contains("g6", G604Controls.FromMask(1 << 5));
        Assert.Contains("g12", G604Controls.FromMask(0x0800));
        Assert.Contains("g13", G604Controls.FromMask(0x1000));
        Assert.Equal("mouse-back", G604Controls.HostAction("g12"));
        Assert.Equal("mouse-forward", G604Controls.HostAction("g13"));
        Assert.Contains("scroll-down", G604Controls.FromMask(1 << 13));
        Assert.Contains("scroll-up", G604Controls.FromMask(1 << 14));
        Assert.DoesNotContain("scroll-up", G604Controls.FromMask(1 << 15));
        // The 0x8110 map says which native button each physical button emits:
        // left/right keep their own, everything else is silenced (0) and only
        // reported to the listener. The factory map is the identity.
        Assert.Equal(new byte[] { 1, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, G604Controls.DivertMap());
        Assert.Equal(Enumerable.Range(1, 16).Select(value => (byte)value).ToArray(), G604Controls.NativeMap());
        Assert.Contains("g4", G604Controls.FromMask(1 << 3));
        Assert.Equal(0x0200, G604Controls.ReadMask([0x11, 0x01, 10, 0x00, 0x02, 0x00]));
    }

    [Fact]
    public void G604ButtonSpyStartsAndReadsTheBitmap()
    {
        var module = new G604Module();
        var start = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"33040":10}}""",
        });
        Assert.Contains(start.Requests, request => request.Id == "spy-start" && request.Buffer[2] == 10 && (request.Buffer[3] & 0xF0) == 0x10);

        var press = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"spyStarted":true,"features":{"33040":10}}""",
            Unsolicited = [[0x11, 0x01, 10, 0x00, 0x04, 0x00, 0, 0, 0]],
        });
        Assert.Equal("dpi-up", press.Snapshot?.HighlightControlId);
        Assert.Equal("dpi-up", press.Snapshot?.Values["pressedControls"]);

        var tilt = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"spyStarted":true,"features":{"33040":10}}""",
            Unsolicited = [[0x11, 0x01, 10, 0x00, 0x08, 0x00, 0, 0, 0]],
        });
        Assert.Equal("g12", tilt.Snapshot?.Values["pressedControls"]);
        Assert.False(tilt.Snapshot?.Values.ContainsKey("releasedControls"));

        var tiltUp = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = tilt.OpaqueState,
            Unsolicited = [[0x11, 0x01, 10, 0x00, 0x00, 0x00, 0, 0, 0]],
        });
        Assert.Equal("g12", tiltUp.Snapshot?.Values["releasedControls"]);
        Assert.False(tiltUp.Snapshot?.Values.ContainsKey("pressedControls"));

        var host = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = """{"settings":{"storage":"software"}}""",
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"spyStarted":true,"spyCountRead":true,"spyMapRead":true,"spyMapWritten":true,"spyMapVerified":true,"onboardMode":1,"features":{"33040":10,"33024":4}}""",
        });
        Assert.Contains(host.Requests, request => request.Id == "onboard-mode-set" && request.Buffer[4] == 2);

        var scroll = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"spyStarted":true,"features":{"33040":10}}""",
            Unsolicited = [[0x11, 0x01, 10, 0x00, 0x40, 0x00]],
        });
        Assert.Equal("scroll-up", scroll.Snapshot?.Values["pressedControls"]);
        Assert.DoesNotContain(scroll.Requests, request => request.Id is "wheel-set" or "wheel" or "wheel-index" or "wheel-native");

        var down = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = scroll.OpaqueState,
            Unsolicited = [[0x11, 0x01, 10, 0x00, 0x20, 0x00]],
        });
        Assert.Equal("scroll-down", down.Snapshot?.Values["pressedControls"]);
        Assert.Equal("scroll-up", down.Snapshot?.Values["releasedControls"]);
    }

    [Fact]
    public void G604SoftwareModeSendsTheWheelToDeviceHub()
    {
        // While the listener owns the controls the firmware drops native wheel
        // output, so software mode diverts the hi-res wheel (0x2121, mode bit0 set)
        // and the host replays it.
        var module = new G604Module();
        var map = G604Controls.DivertMapHex();
        var armedState = "{\"phase\":\"poll\",\"identityConfirmed\":true,\"spyStarted\":true,\"onboardMode\":2,\"spyMapHex\":\""
            + map + "\",\"features\":{\"33040\":10,\"8481\":2,\"33024\":4}}";
        var armed = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = armedState,
        });
        Assert.Contains(armed.Requests, request => request.Id == "wheel-mode-set" && request.Buffer[2] == 2 && request.Buffer[4] == 0x01);
        Assert.Equal("2", armed.Snapshot?.Values["wheelFeature"]);

        // The read-back confirms the divert; no further wheel request is issued.
        var confirmed = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = armed.OpaqueState,
            Exchanges =
            [
                new ProtocolExchange { Id = "wheel-mode-set", Success = true, Response = [0x11, 0xFF, 0x02, 0x2A, 0x01, 0, 0] },
                new ProtocolExchange { Id = "wheel-mode", Success = true, Response = [0x11, 0xFF, 0x02, 0x1A, 0x01, 0, 0] },
            ],
            PauseRequests = true,
        });
        var ready = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = confirmed.OpaqueState,
        });
        Assert.DoesNotContain(ready.Requests, request => request.Id is "wheel-mode-set" or "wheel-mode");
    }

    [Fact]
    public void G604OnboardModePutsTheWheelBackOnNativeScrolling()
    {
        var module = new G604Module();
        var poll = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = """{"settings":{"storage":"on Device"}}""",
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"onboardMode":1,"spyStopped":true,"dumpComplete":true,"profileFormat":3,"features":{"8481":2,"33024":4}}""",
        });
        Assert.Contains(poll.Requests, request => request.Id == "wheel-mode-set" && request.Buffer[4] == 0x00);
    }

    [Fact]
    public void G604SurfaceDecodesDivertedWheelNotches()
    {
        var surface = new G604Surface();
        Assert.True(surface.TryWheel([0x11, 0x01, 0x1D, 0x00, 0x00, 0x00, 0x01, 0, 0], 0x1D, out var up));
        Assert.Equal(120, up);
        Assert.True(surface.TryWheel([0x11, 0x01, 0x1D, 0x00, 0x00, 0xFF, 0xFF, 0, 0], 0x1D, out var down));
        Assert.Equal(-120, down);
        // A response to our own request (software id set) is not a wheel event.
        Assert.False(surface.TryWheel([0x11, 0x01, 0x1D, 0x1A, 0x01, 0x00, 0x00], 0x1D, out _));
        // Button-listener reports on another feature are left alone.
        Assert.False(surface.TryWheel([0x11, 0x01, 0x10, 0x00, 0x00, 0x04, 0x00], 0x1D, out _));
    }

    [Fact]
    public void AppProfilesMatchTheExeAndNothingElse()
    {
        var exe = @"C:\Games\Foo\Foo.exe";
        Assert.Equal(2, HubRuntime.AppMatchScore(exe, "Foo", @"c:\games\foo\foo.exe"));
        Assert.Equal(1, HubRuntime.AppMatchScore(exe, "foo", ""));
        Assert.Equal(1, HubRuntime.AppMatchScore("foo.exe", "Foo", @"D:\x\Foo.exe"));
        Assert.Equal(0, HubRuntime.AppMatchScore(exe, "Foo", @"D:\Other\Foo.exe"));
        Assert.Equal(0, HubRuntime.AppMatchScore(exe, "FooBar", ""));
        Assert.Equal(0, HubRuntime.AppMatchScore(exe, "Bar", @"C:\Games\Bar\Bar.exe"));
    }

    [Fact]
    public void G604SoftwareModeNeverWritesFlash()
    {
        var profile = Convert.FromHexString(BuildOnboardProfileSector(255, 1));
        profile.AsSpan(32, 8).Fill(0xFF);
        var crc = Crc16.CcittFalse(profile.AsSpan(0, profile.Length - 2));
        profile[^2] = (byte)(crc >> 8);
        profile[^1] = (byte)crc;
        var module = new G604Module();
        var poll = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = """{"settings":{"storage":"software"}}""",
            OpaqueState = JsonSerializer.Serialize(new
            {
                phase = "poll",
                identityConfirmed = true,
                onboardMode = 2,
                spyStarted = true,
                spyMapHex = G604Controls.DivertMapHex(),
                wheelSettled = true,
                wheelWanted = 1,
                dumpComplete = true,
                crcVerified = true,
                profileFormat = 3,
                sectorHex = new[] { "000101FFFFFFFFFF0000", Convert.ToHexString(profile) },
                features = new Dictionary<string, int> { ["33024"] = 4, ["33040"] = 10, ["8481"] = 2 },
            }),
        });
        Assert.DoesNotContain(poll.Requests, request => request.Id.StartsWith("sector", StringComparison.Ordinal));
    }

    [Fact]
    public void G604RearmsWhenTheMouseWakesWithItsFactoryButtonMap()
    {
        // After idle sleep the mouse quietly drops back to its own button map.
        // The periodic check notices and puts the software map back.
        var module = new G604Module();
        var identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" };
        var check = module.Poll(new ModuleContext
        {
            Identity = identity,
            ProfileJson = """{"settings":{"storage":"software"}}""",
            OpaqueState = JsonSerializer.Serialize(new
            {
                phase = "poll",
                identityConfirmed = true,
                onboardMode = 2,
                spyStarted = true,
                spyMapHex = G604Controls.DivertMapHex(),
                factoryMapHex = Convert.ToHexString(G604Controls.NativeMap()),
                wheelSettled = true,
                wheelWanted = 1,
                features = new Dictionary<string, int> { ["33040"] = 10, ["8481"] = 2 },
            }),
        });
        Assert.Contains(check.Requests, request => request.Id == "spy-map-check");
        Assert.Contains(check.Requests, request => request.Id == "spy-start");
        Assert.Contains(check.Requests, request => request.Id == "wheel-mode");

        var woke = module.Poll(new ModuleContext
        {
            Identity = identity,
            ProfileJson = """{"settings":{"storage":"software"}}""",
            OpaqueState = check.OpaqueState,
            Exchanges =
            [
                new ProtocolExchange { Id = "spy-map-check", Success = true, Response = [0x11, 0x01, 0x0A, 0x30, .. G604Controls.NativeMap()] },
            ],
        });
        Assert.Contains(woke.Requests, request => request.Id is "spy-map-set" or "spy-start");
    }

    [Fact]
    public void G604ResolvesTheWheelFeatureWhenTheWalkMissesIt()
    {
        // The unreliable feature walk often never reaches the hi-res wheel feature,
        // so the module resolves it directly via root (getFeature 0x2121) before it
        // can put the wheel on native scrolling.
        var module = new G604Module();
        var map = G604Controls.DivertMapHex();
        var state = "{\"phase\":\"poll\",\"identityConfirmed\":true,\"spyStarted\":true,\"onboardMode\":2,\"spyMapHex\":\""
            + map + "\",\"features\":{\"33040\":10}}";
        var poll = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            OpaqueState = state,
        });
        Assert.Contains(poll.Requests, request => request.Id == "wheel-index" && request.Buffer[2] == 0x00 && request.Buffer[4] == 0x21 && request.Buffer[5] == 0x21);
    }

    private static string BuildOnboardProfileSector(int size, byte rate)
    {
        var sector = new byte[size];
        Array.Fill(sector, (byte)0xFF);
        sector[0] = rate;
        for (var i = 1; i < OnboardFormat3.ButtonTableOffset; i++)
            sector[i] = 0x00;
        // Every control starts bound to key 'A' (HID 0x04): slot 0x80 0x02 0x00 0x04.
        for (var i = 0; i < 16; i++)
        {
            var at = OnboardFormat3.ButtonTableOffset + (i * OnboardFormat3.SlotBytes);
            sector[at] = 0x80;
            sector[at + 1] = 0x02;
            sector[at + 2] = 0x00;
            sector[at + 3] = 0x04;
        }

        var crc = Crc16.CcittFalse(sector.AsSpan(0, size - 2));
        sector[^2] = (byte)(crc >> 8);
        sector[^1] = (byte)crc;
        return Convert.ToHexString(sector);
    }

    [Fact]
    public void G604OnboardMemoryDecodesAndListsSlots()
    {
        var sectors = new List<string> { "00010100", BuildOnboardProfileSector(256, 1), BuildOnboardProfileSector(256, 2) };
        Assert.Equal(new[] { 1, 2 }, OnboardFormat3.Slots(sectors, 16).ToArray());

        Assert.True(OnboardFormat3.TryReadSlot(sectors, 2, 16, out var map));
        // Control index 3 in the format-3 table is g4; every slot reads back as key 'A' (4).
        var g4 = map.Buttons.Single(button => button.ControlId == "g4");
        Assert.Equal("A", g4.Summary);
        Assert.False(OnboardFormat3.TryReadSlot(sectors, 9, 16, out _));
    }

    [Fact]
    public void G604CopyPlanStoresAWholeProfileInASlot()
    {
        var sectors = new List<string> { "00010100", BuildOnboardProfileSector(256, 1), BuildOnboardProfileSector(256, 8) };
        var json = JsonSerializer.Serialize(new
        {
            settings = new Dictionary<string, object>
            {
                ["reportRateMs"] = 2,
                ["dpiStages"] = new[] { 800, 1600, 3200 },
                ["dpiIndex"] = 1,
                ["binding.g4"] = new { action = "key", vk = 0x1B, mods = 0 },
                ["binding.g5"] = new { action = "key", vk = 0x56, mods = 1 },
                ["binding.g6"] = new { action = "headset", headset = "toggle-mute" },
                ["binding.g7"] = new { action = "middle-click" },
                ["buttonDisabled.g9"] = true,
                ["binding.g8"] = new { action = "macro", macroId = "strat" },
                ["macros"] = new object[]
                {
                    new
                    {
                        id = "strat",
                        repeat = "once",
                        steps = new object[]
                        {
                            new { op = "key", vk = 0x11, down = true },
                            new { op = "key", vk = 0x57, down = true },
                            new { op = "key", vk = 0x57, down = false },
                            new { op = "delay", ms = 30 },
                            new { op = "key", vk = 0x41, down = true },
                            new { op = "key", vk = 0x41, down = false },
                            new { op = "key", vk = 0x11, down = false },
                        },
                    },
                },
            },
        });

        Assert.True(OnboardMacros.TryPlanCopy(json, sectors, 2, 16, 256, out var plan));
        var sector = plan.Sector;
        Assert.Equal(2, plan.SectorIndex);
        Assert.True(OnboardCrc.Matches(sector));

        // Report rate, default stage and the DPI stages (little endian, unused = 0).
        Assert.Equal(2, sector[0]);
        Assert.Equal(1, sector[1]);
        Assert.Equal(new byte[] { 0x20, 0x03, 0x40, 0x06, 0x80, 0x0C, 0, 0, 0, 0 }, sector[3..13]);

        byte[] Slot(string control)
        {
            var at = OnboardFormat3.ButtonTableOffset + (Array.IndexOf(OnboardFormat3.Controls, control) * OnboardFormat3.SlotBytes);
            return sector[at..(at + 4)];
        }

        // Primary clicks are always the mouse's own buttons (bitmask encoding).
        Assert.Equal(new byte[] { 0x80, 0x01, 0x00, 0x01 }, Slot("left"));
        Assert.Equal(new byte[] { 0x80, 0x01, 0x00, 0x02 }, Slot("right"));
        Assert.Equal(new byte[] { 0x80, 0x02, 0x00, 0x29 }, Slot("g4"));
        Assert.Equal(new byte[] { 0x80, 0x02, 0x01, 0x19 }, Slot("g5"));
        Assert.Equal(new byte[] { 0x80, 0x01, 0x00, 0x04 }, Slot("g7"));
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, Slot("g9"));
        // A headset action cannot run on the mouse: disabled and reported.
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, Slot("g6"));
        Assert.Contains("g6", plan.SkippedControls);
        // The macro lives in this slot's sector after the button tables.
        Assert.Equal(new byte[] { 0x00, 0x02, 0x00, (byte)OnboardFormat3.MacroAreaOffset }, Slot("g8"));
        Assert.NotEqual(0xFF, sector[OnboardFormat3.MacroAreaOffset]);

        // Unbound controls get the software-mode defaults.
        Assert.Equal(new byte[] { 0x80, 0x01, 0x00, 0x04 }, Slot("middle"));
        Assert.Equal(new byte[] { 0x80, 0x01, 0x00, 0x08 }, Slot("g12"));
        Assert.Equal(new byte[] { 0x80, 0x01, 0x00, 0x10 }, Slot("g13"));
        Assert.Equal(new byte[] { 0x90, 0x03, 0x00, 0x00 }, Slot("dpi-up"));
        Assert.Equal(new byte[] { 0x90, 0x04, 0x00, 0x00 }, Slot("dpi-down"));
        Assert.Equal(new byte[] { 0x90, 0x11, 0x00, 0x00 }, Slot("scroll-up"));
        Assert.Equal(new byte[] { 0x90, 0x10, 0x00, 0x00 }, Slot("scroll-down"));

        // Slot 0 is the directory and an unknown slot cannot be planned.
        Assert.False(OnboardMacros.TryPlanCopy(json, sectors, 0, 16, 256, out _));
        Assert.False(OnboardMacros.TryPlanCopy(json, sectors, 9, 16, 256, out _));
    }

    [Fact]
    public void ChordMarksNumpadEnter()
    {
        var steps = HostMacros.Chord(0x0D, 0, true);
        Assert.Equal(2, steps.Count);
        Assert.All(steps, step => Assert.True(step.Ext));
        Assert.All(HostMacros.Chord(0x0D, 0), step => Assert.False(step.Ext));
    }

    [Fact]
    public void G604CopyPlanStoresNumpadEnterAndMultiply()
    {
        var sectors = new List<string> { "00010100", BuildOnboardProfileSector(256, 1), BuildOnboardProfileSector(256, 2) };
        var json = JsonSerializer.Serialize(new
        {
            settings = new Dictionary<string, object>
            {
                ["binding.g4"] = new { action = "key", vk = 0x0D, mods = 0, ext = true },
                ["binding.g5"] = new { action = "key", vk = 0x6A, mods = 0 },
                ["binding.g6"] = new { action = "key", vk = 0x5D, mods = 0 },
            },
        });
        Assert.True(OnboardMacros.TryPlanCopy(json, sectors, 2, 16, 256, out var plan));
        byte[] Slot(string control)
        {
            var at = OnboardFormat3.ButtonTableOffset + (Array.IndexOf(OnboardFormat3.Controls, control) * OnboardFormat3.SlotBytes);
            return plan.Sector[at..(at + 4)];
        }

        Assert.Equal(new byte[] { 0x80, 0x02, 0x00, 0x58 }, Slot("g4"));
        Assert.Equal(new byte[] { 0x80, 0x02, 0x00, 0x55 }, Slot("g5"));
        Assert.Equal(new byte[] { 0x80, 0x02, 0x00, 0x65 }, Slot("g6"));
        Assert.DoesNotContain("g4", plan.SkippedControls);
    }

    [Fact]
    public void G604OnboardCopyActionFlashesTheChosenSlot()
    {
        var module = new G604Module();
        var sectors = new List<string> { "00010100", BuildOnboardProfileSector(256, 1), BuildOnboardProfileSector(256, 2) };
        var opaque = JsonSerializer.Serialize(new
        {
            identityConfirmed = true,
            features = new Dictionary<string, int> { ["33024"] = 9 },
            sectorHex = sectors,
            dumpComplete = true,
            crcVerified = true,
            profileFormat = 3,
            buttonCount = 16,
            sectorSize = 256,
        });
        var profileJson = JsonSerializer.Serialize(new
        {
            settings = new Dictionary<string, object>
            {
                ["onboardCopySlot"] = 2,
                ["binding.g4"] = new { action = "key", vk = 66, mods = 0 },
            },
        });
        var identity = new DeviceIdentity { ProductId = 0x4085 };
        var turn = module.Apply(new ModuleContext
        {
            Identity = identity,
            ProfileJson = profileJson,
            OpaqueState = opaque,
            Action = "onboard-copy",
        });
        Assert.False(turn.Failed);
        Assert.False(turn.Done);
        var begin = turn.Requests.Single(request => request.Id == "sector-begin");
        Assert.Equal(2, begin.Buffer[5]);
        Assert.Contains(turn.Requests, request => request.Id == "sector-end");

        var done = module.Apply(new ModuleContext
        {
            Identity = identity,
            ProfileJson = profileJson,
            OpaqueState = turn.OpaqueState,
            Action = "onboard-copy",
            Exchanges = [new ProtocolExchange { Id = "sector-end", Success = true, Response = [0x11, 0x01, 0x09, 0x80, 0, 0, 0] }],
        });
        Assert.True(done.Done);
        Assert.Empty(done.Requests);
        Assert.Contains("onboard slot 2", done.Snapshot!.Summary);

        // Copying with no readable onboard memory fails gracefully.
        var cold = module.Apply(new ModuleContext
        {
            Identity = identity,
            ProfileJson = profileJson,
            OpaqueState = """{"identityConfirmed":true,"features":{"33024":9}}""",
            Action = "onboard-copy",
        });
        Assert.True(cold.Failed);
    }

    [Fact]
    public void G604PublishesDecodedOnboardSlots()
    {
        var module = new G604Module();
        var sectors = new List<string> { "00010100", BuildOnboardProfileSector(256, 1), BuildOnboardProfileSector(256, 2) };
        var opaque = JsonSerializer.Serialize(new
        {
            phase = "poll",
            identityConfirmed = true,
            features = new Dictionary<string, int> { ["33024"] = 9 },
            sectorHex = sectors,
            dumpComplete = true,
            buttonCount = 16,
        });
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            OpaqueState = opaque,
            PauseRequests = true,
        });
        Assert.True(turn.Snapshot.Values.TryGetValue("onboardSlotList", out var list));
        Assert.Equal("1,2", list);
        Assert.True(turn.Snapshot.Values.TryGetValue("onboardSlots", out var json));
        Assert.Contains("\"control\":\"g4\"", json ?? "");
    }

    [Fact]
    public void G604OnboardModeHandsTheButtonsBackAndNeverWritesFlash()
    {
        var directory = new byte[256];
        Array.Fill(directory, (byte)0xFF);
        directory[0] = 0x00;
        directory[1] = 0x01;
        directory[2] = 0x01;
        var profile = new byte[256];
        Array.Fill(profile, (byte)0xFF);
        profile[0] = 1;
        var sectors = new[] { Convert.ToHexString(directory), Convert.ToHexString(profile) };
        var json = JsonSerializer.Serialize(new
        {
            settings = new Dictionary<string, object>
            {
                ["storage"] = "on Device",
                ["binding.g4"] = new { action = "key", vk = 0x1B, mods = 0 },
                ["binding.g5"] = new { action = "key", vk = 0x56, mods = 1 },
                ["binding.g6"] = new { action = "headset", headset = "toggle-mute" },
                ["binding.g8"] = new
                {
                    action = "macro",
                    macroId = "strat",
                },
                ["macros"] = new object[]
                {
                    new
                    {
                        id = "strat",
                        repeat = "once",
                        steps = new object[]
                        {
                            new { op = "key", vk = 0x11, down = true },
                            new { op = "key", vk = 0x57, down = true },
                            new { op = "key", vk = 0x57, down = false },
                            new { op = "delay", ms = 30 },
                            new { op = "key", vk = 0x41, down = true },
                            new { op = "key", vk = 0x41, down = false },
                            new { op = "key", vk = 0x11, down = false },
                        },
                    },
                },
            },
        });

        var module = new G604Module();

        // Entering onboard mode stops the listener in the same step as the mode
        // switch, so its map never sits on top of the flash profile.
        var toOnboard = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = json,
            OpaqueState = JsonSerializer.Serialize(new
            {
                phase = "poll",
                identityConfirmed = true,
                onboardMode = 2,
                spyStarted = true,
                features = new Dictionary<string, int> { ["33024"] = 4, ["33040"] = 10 },
            }),
        });
        Assert.Contains(toOnboard.Requests, request => request.Id == "onboard-mode-set" && request.Buffer[4] == 1);
        Assert.Contains(toOnboard.Requests, request => request.Id == "spy-stop");
        // The remap table goes back to native so the flash profile drives every button.
        var restore = Assert.Single(toOnboard.Requests, request => request.Id == "spy-map-restore");
        Assert.Equal(G604Controls.NativeMap(), restore.Buffer[4..20]);
        Assert.DoesNotContain(toOnboard.Requests, request => request.Id is "host-mode" or "spy-start");

        // If the stop was lost, it is retried once onboard mode is confirmed.
        var stop = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = json,
            OpaqueState = JsonSerializer.Serialize(new
            {
                phase = "poll",
                identityConfirmed = true,
                onboardMode = 1,
                spyStarted = true,
                features = new Dictionary<string, int> { ["33024"] = 4, ["33040"] = 10 },
            }),
        });
        Assert.Contains(stop.Requests, request => request.Id == "spy-stop" && (request.Buffer[3] & 0xF0) == 0x20);

        // Onboard mode plays the mouse memory as it is; nothing is written.
        var armed = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" },
            ProfileJson = json,
            OpaqueState = JsonSerializer.Serialize(new
            {
                phase = "poll",
                identityConfirmed = true,
                crcVerified = true,
                buttonTableConfirmed = true,
                dumpComplete = true,
                profileFormat = 3,
                sectorSize = 256,
                buttonCount = 16,
                onboardMode = 1,
                spyStopped = true,
                sectorHex = sectors,
                features = new Dictionary<string, int> { ["33024"] = 4, ["33040"] = 10 },
            }),
        });
        Assert.DoesNotContain(armed.Requests, request => request.Id is "sector-begin" or "sector-write" or "sector-end");
        Assert.DoesNotContain(armed.Requests, request => request.Id is "host-mode" or "spy-start");
    }

    [Fact]
    public void HostMacrosResolveAssignedStepsFromTheLibrary()
    {
        var profile = new ProfileDocument();
        var macro = new HostMacro
        {
            Id = "jump1",
            Name = "Jump",
            Steps =
            [
                new MacroStep { Op = "key", Vk = 32, Down = true },
                new MacroStep { Op = "delay", Ms = 40 },
                new MacroStep { Op = "key", Vk = 32, Down = false },
            ],
        };
        profile.Settings[HostMacros.SettingsKey] = JsonSerializer.SerializeToElement(new[] { macro }, HubJsonOptions.Indented);
        profile.Settings["binding.g5"] = JsonSerializer.SerializeToElement(new { action = "macro", macroId = "jump1" }, HubJsonOptions.Indented);
        Assert.Equal("Jump", HostMacros.Read(profile).Single().Name);
        Assert.Equal("jump1", HostMacros.AssignedId(profile, "g5"));
        Assert.Equal("g5", Assert.Single(HostMacros.AssignedControls(profile, "jump1")));
        Assert.Empty(HostMacros.AssignedControls(profile, "missing"));
        Assert.Equal(3, HostMacros.StepsForControl(profile, "g5").Count);
        Assert.Equal(40, HostMacros.StepsForControl(profile, "g5")[1].Ms);
    }

    [Fact]
    public void HostMacrosResolveASimpleKeyBinding()
    {
        var profile = new ProfileDocument();
        profile.Settings["binding.g4"] = JsonSerializer.SerializeToElement(new { action = "key", vk = 32 }, HubJsonOptions.Indented);
        Assert.Equal(32, HostMacros.AssignedKey(profile, "g4"));
        Assert.Null(HostMacros.AssignedId(profile, "g4"));
        var steps = HostMacros.StepsForControl(profile, "g4");
        Assert.Equal(2, steps.Count);
        Assert.Equal(32, steps[0].Vk);
        Assert.True(steps[0].Down);
        Assert.False(steps[1].Down);
        Assert.True(HostMacros.HasAssignment(profile, "g4"));
        Assert.False(HostMacros.HasAssignment(profile, "g5"));
    }

    [Fact]
    public void SelectorOrderKeepsSavedIdsFirst()
    {
        var ordered = HubRuntime.OrderIds(["g604", "void", "k200"], ["k200", "g604"]);
        Assert.Equal(new[] { "k200", "g604", "void" }, ordered);
        Assert.Equal(new[] { "a", "b" }, HubRuntime.OrderIds(["b", "a"], ["a", "missing", "b"]));
    }

    [Fact]
    public void HostMacrosResolveAHeadsetBinding()
    {
        var profile = new ProfileDocument();
        profile.Settings["binding.power"] = JsonSerializer.SerializeToElement(new { action = "headset", headset = "toggle-mute" }, HubJsonOptions.Indented);
        Assert.Equal("toggle-mute", HostMacros.AssignedHeadset(profile, "power"));
        Assert.True(HostMacros.HasAssignment(profile, "power"));
        Assert.False(HostMacros.HasAssignment(profile, "volume"));
        Assert.Equal("Toggle mute", HostMacros.HeadsetLabel("toggle-mute"));
        Assert.Null(HostMacros.AssignedHeadset(profile, "volume"));
    }

    [Fact]
    public void G604KeepsBatteryAndFirmwareAndDoesNotShowHidppAsLink()
    {
        var module = new G604Module();
        var identity = new DeviceIdentity { ProductId = 0x4085, Product = "G604" };
        var first = module.Poll(new ModuleContext
        {
            Identity = identity,
            Exchanges =
            [
                new ProtocolExchange { Id = "battery", Success = true, Response = [0x11, 0xFF, 0x06, 0x00, 72, 20, 0] },
                new ProtocolExchange { Id = "firmware", Success = true, Response = [0x11, 0xFF, 0x03, 0x00, 0, 0, (byte)'R', (byte)'Q', (byte)'R', 0x12, 0x01, 0x00, 0x14] },
                new ProtocolExchange { Id = "dpi", Success = true, Response = [0x11, 0xFF, 0x04, 0x00, 0x00, 0x06, 0x40] },
                new ProtocolExchange { Id = "ping", Success = true, Response = [0x11, 0xFF, 0x00, 0x10, 0x00, 0x00, 4, 2] },
            ],
        });
        Assert.Equal(72, first.Snapshot!.BatteryPercent);
        Assert.Equal("discharging", first.Snapshot.BatteryStatus);
        Assert.Equal("connected", first.Snapshot.Link);
        Assert.Equal("Bluetooth", first.Snapshot.Values["linkKind"]);
        Assert.Equal("1600", first.Snapshot.Values["dpi"]);
        Assert.Contains("RQR", first.Snapshot.Firmware);
        Assert.DoesNotContain("HID++", first.Snapshot.Link, StringComparison.OrdinalIgnoreCase);

        var second = module.Poll(new ModuleContext
        {
            Identity = identity,
            OpaqueState = first.OpaqueState,
        });
        Assert.Equal(72, second.Snapshot!.BatteryPercent);
        Assert.Equal("discharging", second.Snapshot.BatteryStatus);
        Assert.Contains("RQR", second.Snapshot.Firmware);
        Assert.Equal("connected", second.Snapshot.Link);
        Assert.Equal("1600", second.Snapshot.Values["dpi"]);
    }

    [Fact]
    public void G604FirmwareUsesTheEntityReadFromTheMouse()
    {
        var module = new G604Module();
        var turn = module.Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0xC539, Product = "G604" },
            Exchanges =
            [
                new ProtocolExchange
                {
                    Id = "firmware",
                    Success = true,
                    Response = [0x11, 0x01, 0x02, 0x10, 0x01, (byte)'B', (byte)'L', (byte)'1', 0x04, 0x01, 0x00, 0x14],
                },
            ],
        });
        Assert.Equal("BL1 4.1.20", turn.Snapshot!.Firmware);
    }

    [Fact]
    public void G604ApplyUsesTheSelectedDpiStage()
    {
        var module = new G604Module();
        var profile = JsonSerializer.Serialize(new { settings = new { dpiStages = new[] { 400, 800, 1600 }, dpiIndex = 1 } });
        var turn = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { ProductId = 0x4085 },
            ProfileJson = profile,
            OpaqueState = """{"identityConfirmed":true,"features":{"8705":4}}""",
            Action = "apply",
        });
        Assert.False(turn.Failed);
        var request = Assert.Single(turn.Requests, item => item.Id == "dpi-set");
        Assert.Equal(3, request.Buffer[3] >> 4);
        Assert.Contains(turn.Requests, item => item.Id == "dpi" && (item.Buffer[3] & 0xF0) == 0x20);
        Assert.Equal(800 >> 8, request.Buffer[5]);
        Assert.Equal(800 & 0xFF, request.Buffer[6]);
    }

    [Fact]
    public void OnboardRatePatchesTheFirstProfileByteLikeGHub()
    {
        var sectors = new[]
        {
            "000101FF000200FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF0000",
            "0204024800000000000000000000000000000000000000000000000000000000",
        };
        var body = Convert.FromHexString(sectors[1]);
        var crc = Crc16.CcittFalse(body.AsSpan(0, body.Length - 2));
        body[^2] = (byte)(crc >> 8);
        body[^1] = (byte)crc;
        sectors[1] = Convert.ToHexString(body);
        Assert.True(OnboardRate.TryActiveProfile(sectors, out var index, out var profile));
        Assert.Equal(1, index);
        Assert.Equal(2, profile[0]);
        var written = OnboardRate.WithRate(profile, 1, profile.Length);
        Assert.Equal(1, written[0]);
        Assert.Equal(profile.Length, written.Length);
        Assert.True(OnboardCrc.Matches(written));
        Assert.Contains(OnboardRate.WriteRequests(1, 9, 1, written), item => item.Buffer[3] == 0x68);
    }

    [Fact]
    public void OnboardCrcMatchesTheStoredBigEndianWord()
    {
        var body = "123456789"u8.ToArray();
        var crc = Crc16.CcittFalse(body);
        var sector = body.Concat([(byte)(crc >> 8), (byte)(crc & 0xFF)]).ToArray();
        Assert.True(OnboardCrc.Matches(sector));
        sector[^1] ^= 1;
        Assert.False(OnboardCrc.Matches(sector));
    }

    [Fact]
    public void VoidStatusReportParsesBatteryAndLink()
    {
        var snapshot = new DeviceSnapshot();
        var state = new VoidState();
        var turn = new ModuleTurn();
        VoidProModule.Parse([0x64, 0x00, 0x80 | 40, 177, 1], snapshot, state, turn);
        Assert.Equal(40, snapshot.BatteryPercent);
        Assert.True(state.MicUp);
        Assert.Equal("connected", snapshot.Link);
        Assert.Equal("discharging", snapshot.BatteryStatus);
        VoidProModule.Parse([0x64, 0x02, 40, 177, 1], snapshot, state, turn);
        Assert.Equal("mute", snapshot.HighlightControlId);
        VoidProModule.Parse([0x64, 0x01, 40, 177, 1], snapshot, state, turn);
        Assert.Equal("volume", snapshot.HighlightControlId);
        Assert.Equal("connected", VoidReports.LinkName(177));
        Assert.Equal("disconnected", VoidReports.LinkName(52));
        Assert.Equal("connected", VoidReports.LinkName(179));
        Assert.False(VendorHidSession.IsTransportLost(1167));
        Assert.True(VendorHidSession.IsTransportLost(6));
        Assert.False(VendorHidSession.IsTransportLost(31));
        Assert.False(VendorHidSession.IsTransportLost(0));
    }

    [Fact]
    public void VoidFirmwareReportParsesReceiverAndHeadset()
    {
        var snapshot = new DeviceSnapshot();
        var state = new VoidState();
        VoidProModule.Parse([0x66, 1, 2, 3, 4], snapshot, state, new ModuleTurn());
        Assert.True(state.SawFirmware);
        Assert.Equal("receiver 1.2 headset 3.4", snapshot.Firmware);
        var module = new VoidProModule();
        var layout = Assert.Single(module.Layout.Views);
        Assert.Equal("side", layout.Id);
        Assert.Equal(873, layout.Width);
        Assert.Equal(817, layout.Height);
        Assert.Contains(layout.Targets, target => target.ControlId == "power" && target.Programmable);
        Assert.Contains(layout.Targets, target => target.ControlId == "mute" && !target.Programmable);
        Assert.Contains(layout.Targets, target => target.ControlId == "volume" && target.Programmable);
        Assert.DoesNotContain(layout.Targets, target => target.ControlId == "mic");
        Assert.Contains(module.Catalog.Pages, page => page.Id == "macros");
        Assert.Contains(module.Catalog.Pages, page => page.Id == "controls");
    }

    [Fact]
    public void Crc16KnownVector()
    {
        var crc = Crc16.CcittFalse("123456789"u8);
        Assert.Equal(0x29B1, crc);
    }

    [Fact]
    public void VoidLightingPresetSendsOnOrOff()
    {
        var module = new VoidProModule();
        var state = """{"sawStatus":true}""";
        var off = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"lightPreset":"off"}}""",
            OpaqueState = state,
            Action = "apply",
        });
        Assert.Contains(off.Requests, request => request.Buffer.Length > 2 && request.Buffer[0] == 0xC8 && request.Buffer[1] == 0x01);
        var cycle = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"lightPreset":"cycle"}}""",
            OpaqueState = state,
            Action = "apply",
        });
        Assert.DoesNotContain(cycle.Requests, request => request.Buffer.Length > 0 && request.Buffer[0] == 0xCB);
        var solid = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"lightPreset":"static","lightR":10,"lightG":20,"lightB":30}}""",
            OpaqueState = state,
            Action = "apply",
        });
        Assert.Contains(solid.Requests, request => request.Buffer.Length > 13 && request.Buffer[0] == 0xCB && request.Buffer[1] == 0x06 && request.Buffer[2] == 0x1C);
    }

    [Fact]
    public void VoidSurroundAndMuteAreHeadsetReports()
    {
        var module = new VoidProModule();
        var state = """{"sawStatus":true}""";
        var wide = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"surround":"5.1","muted":true}}""",
            OpaqueState = state,
            Action = "apply",
        });
        Assert.DoesNotContain(wide.Requests, request => request.Buffer.Length > 1 && request.Buffer[0] == 0xCA && request.Buffer[1] == 0x02);
        // Mute only drives the mic light; the vendor mute command drops the headset audio.
        Assert.DoesNotContain(wide.Requests, request => request.Buffer.Length > 1 && request.Buffer[0] == 0xCA && request.Buffer[1] == 0x03);
        Assert.Contains(wide.Requests, request => request.Buffer.Length >= 4 && request.Buffer[0] == 0xCB && request.Buffer[1] == 0x01 && request.Buffer[2] == 0x1E && request.Buffer[3] == 0xFF);
        var stereo = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"surround":"stereo","muted":false}}""",
            OpaqueState = state,
            Action = "apply",
        });
        Assert.DoesNotContain(stereo.Requests, request => request.Buffer.Length > 1 && request.Buffer[0] == 0xCA && request.Buffer[1] == 0x02);
        Assert.DoesNotContain(stereo.Requests, request => request.Buffer.Length > 1 && request.Buffer[0] == 0xCA && request.Buffer[1] == 0x03);
        Assert.Contains(stereo.Requests, request => request.Buffer.Length >= 4 && request.Buffer[0] == 0xCB && request.Buffer[1] == 0x01 && request.Buffer[2] == 0x1E && request.Buffer[3] == 0x00);
    }

    [Fact]
    public void VoidAutoShutdownUsesTheHeadsetFeatureReport()
    {
        var module = new VoidProModule();
        var state = """{"sawStatus":true}""";
        var shutdown = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID", FeatureReportLength = 64 },
            OpaqueState = state,
            Action = "auto-shutdown",
        });
        Assert.False(shutdown.Failed);
        var report = Assert.Single(shutdown.Requests);
        Assert.Equal(ReportKind.FeatureSet, report.Kind);
        Assert.Equal(new byte[] { 0xFF, 0x08, 0x00, 0xFF, 0x04, 0x00, 0x01, 0x03, 0x70, 0x07, 0x00 }, report.Buffer.Take(11).ToArray());

        var saved = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"shutdownMinutes":15,"lightPreset":"off"}}""",
            OpaqueState = state,
            Action = "apply",
        });
        Assert.DoesNotContain(saved.Requests, request => request.Buffer.Length > 0 && request.Buffer[0] == 0xFF);
    }

    [Fact]
    public void VoidPowerOffUsesAutoShutdownAndPromptsSilenceBeeps()
    {
        var module = new VoidProModule();
        var state = """{"sawStatus":true}""";
        var off = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID", FeatureReportLength = 64 },
            OpaqueState = state,
            Action = "powerOff",
        });
        var power = Assert.Single(off.Requests);
        Assert.Equal(ReportKind.FeatureSet, power.Kind);
        Assert.Equal(new byte[] { 0xFF, 0x08, 0x00, 0xFF, 0x04, 0x00, 0x01, 0x03, 0x70, 0x07, 0x00 }, power.Buffer.Take(11).ToArray());
        var cut = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            OpaqueState = state,
            Action = "power-cut",
        });
        Assert.Equal(new byte[] { 0xCC, 0x02 }, Assert.Single(cut.Requests).Buffer.Take(2).ToArray());
        var onlySurround = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"surround":"5.1","lightPreset":"off","sidetone":40}}""",
            OpaqueState = state,
            Action = "surround",
        });
        Assert.Empty(onlySurround.Requests);

        var voice = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "VOID" },
            ProfileJson = """{"settings":{"prompts":true,"sidetone":0}}""",
            OpaqueState = state,
            Action = "apply",
        });
        Assert.Contains(voice.Requests, request => request.Kind == ReportKind.FeatureSet && request.Buffer.Length > 11 && request.Buffer[11] == 200);
        Assert.DoesNotContain(voice.Requests, request => request.Buffer.Length > 1 && request.Buffer[0] == 0xCA && request.Buffer[1] is 0x05 or 0x06);
    }

    [Fact]
    public void ExclusiveModuleLoadsOnlyFromTheModulesFolder()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "DeviceHub.Modules.G604.dll");
        var inside = Path.Combine(AppContext.BaseDirectory, "modules", "DeviceHub.Modules.G604.dll");
        Assert.False(ModulePathPolicy.IsLoadAllowed(beside, packageVerified: false));
        Assert.True(ModulePathPolicy.IsLoadAllowed(inside, packageVerified: false));
    }

    [Fact]
    public void DevicesAreNamedByManufacturerAndModel()
    {
        var mouse = TestModules.Loaded(new G604Module());
        var headset = TestModules.Loaded(new VoidProModule());
        var keyboard = TestModules.Loaded(new DeviceHub.Modules.StandardKeyboard.StandardKeyboardModule());
        Assert.Equal("Logitech G604", DeviceNaming.Official(mouse, "Logitech", "USB Receiver", "USB Receiver", 0x046D));
        Assert.Equal("Corsair headset", DeviceNaming.Official(headset, "Corsair", "Hid Interface", "", 0x1B1C));
        Assert.Equal("Corsair headset", DeviceNaming.Official(headset, "Corsair", "Hid Interface", "", 0x1B1C));
        Assert.Equal("Corsair VOID ELITE Wireless", DeviceNaming.Official(headset, "Corsair", "Hid Interface", "", 0x1B1C, 0x0A51));
        Assert.Equal("Corsair HS80 RGB Wireless", DeviceNaming.Official(headset, "Corsair", "Hid Interface", "", 0x1B1C, 0x0A6B));
        Assert.Equal("Corsair HS80 RGB Wireless", DeviceNaming.Official(headset, "Corsair", "HS80 RGB Wireless", "", 0x1B1C));
        Assert.Equal("Logitech K200", DeviceNaming.Official(keyboard, "Logitech", "K200", "", 0x046D));
        Assert.Equal("Logitech K200", DeviceNaming.Official(keyboard, "Logitech", "USB Keyboard", "", 0x046D, 0x031D));
        Assert.Equal("Logitech K200", DeviceNaming.Official(keyboard, "ASMedia", "USB Keyboard", "ASM107x HID\\VID_046D&PID_C31D\\6&1", 0x174C, 0x3074));
        Assert.True(DeviceNaming.IsBusNoise("ASM107x"));
        Assert.True(DeviceNaming.IsPlaceholder("ASM107x", "USB Keyboard", "ASM107x"));
        Assert.Equal("Port 4, Hub 1", DeviceNaming.FormatPort("Port_#0004.Hub_#0001"));
        Assert.True(DeviceNaming.IsPlaceholder("USB Receiver", "USB Receiver", ""));
        Assert.False(DeviceNaming.IsPlaceholder("Work mouse", "USB Receiver", ""));
    }

    [Fact]
    public void EqualizerPresetsHaveTenBands()
    {
        Assert.Equal(10, EqualizerPresets.Frequencies.Length);
        Assert.All(EqualizerPresets.Curves.Values, curve => Assert.Equal(10, curve.Length));
        Assert.Equal(0, EqualizerPresets.Get("Flat")[0]);
        Assert.True(EqualizerPresets.Get("Bass")[0] > 0);
        Assert.Equal(EqualizerPresets.Get("Flat"), EqualizerPresets.Get("missing"));
        var crossfeed = new Bs2bCrossfeed(48000);
        var (left, right) = crossfeed.Difference(0.8f, 0);
        Assert.NotEqual(0, right);
        Assert.InRange(left, -1.5f, 1.5f);
        var wet = crossfeed.Process(0.8f, 0);
        Assert.True(Math.Abs(wet.Right) > 0.01);
        static float ToneEnergy(int[] curve, int hz)
        {
            var eq = new PeakEqualizer();
            eq.Configure(48000, curve);
            var energy = 0f;
            for (var i = 0; i < 256; i++)
            {
                var sample = (float)Math.Sin(2 * Math.PI * hz * i / 48000.0);
                energy += Math.Abs(eq.Process(sample, sample).Left);
            }

            return energy;
        }

        Assert.True(ToneEnergy(EqualizerPresets.Get("Bass"), 60) > ToneEnergy(EqualizerPresets.Get("Treble"), 60));
        Assert.True(ToneEnergy(EqualizerPresets.Get("Treble"), 8000) > ToneEnergy(EqualizerPresets.Get("Bass"), 8000));
    }

    [Fact]
    public void HeadsetEqualizerIsIsolatedFromOtherApoFilters()
    {
        var foreign = "Preamp: 18.5 dB" + Environment.NewLine + "VSTPlugin: Library rnnoise_mono.dll ChunkData \"x\"";
        var wrapped = EqualizerApo.WrapUserConfig(foreign);
        Assert.Contains(EqualizerApo.BeginMarker, wrapped);
        Assert.DoesNotContain("Device:", wrapped);
        Assert.Contains("Include: " + EqualizerApo.IncludeName, wrapped);
        Assert.Contains("Include: devicehub.txt", wrapped);
        Assert.DoesNotContain("VSTPlugin", wrapped);
        Assert.Equal(wrapped, EqualizerApo.WrapUserConfig(wrapped));
        var bass = EqualizerApo.BuildHeadsetFile(true, EqualizerPresets.Get("Bass"), false);
        Assert.Contains("GraphicEQ: 31 10", bass);
        Assert.Contains("Preamp: -10 dB", bass);
        Assert.DoesNotContain("VSTPlugin", bass);
        var off = EqualizerApo.BuildHeadsetFile(false, EqualizerPresets.Get("Bass"), false);
        Assert.DoesNotContain("GraphicEQ", off);
        var feed = EqualizerApo.BuildHeadsetFile(false, [], true);
        Assert.Contains("Filter: ON LP Fc 700 Hz", feed);
        Assert.Contains("Copy: L=0.8*L+0.4*CR R=0.8*R+0.4*CL", feed);
        Assert.DoesNotContain("Filter: ON LP Fc 700 Hz", EqualizerApo.BuildHeadsetFile(true, EqualizerPresets.Get("Bass"), false));
        var named = EqualizerApo.BuildHeadsetFile(true, EqualizerPresets.Get("Bass"), false, "Headset Earphone");
        Assert.Contains("Device: Headset Earphone", named);
        var withMic = EqualizerApo.WrapUserConfig("", true);
        Assert.Contains("Include: " + EqualizerApo.MicIncludeName, withMic);
        Assert.DoesNotContain("Include: " + EqualizerApo.MicIncludeName, EqualizerApo.WrapUserConfig("", false));
        EqualizerApo.SplitFriendlyName("Headset Earphone (6- CORSAIR VOID ELITE Wireless Gaming Headset)", out var connection, out var device);
        Assert.Equal("Headset Earphone", connection);
        Assert.Equal("CORSAIR VOID ELITE Wireless Gaming Headset", device);
        var pattern = EqualizerApo.DevicePattern(
            "Headset Earphone (6- CORSAIR VOID ELITE Wireless Gaming Headset)",
            "{80D7CBD7-8C3B-4E84-8528-6B3C040563C0}");
        Assert.DoesNotContain("(", pattern);
        Assert.DoesNotContain("6-", pattern);
        Assert.Contains("Headset Earphone", pattern);
        Assert.Contains("CORSAIR VOID ELITE Wireless Gaming Headset", pattern);
        Assert.Contains("{80D7CBD7-8C3B-4E84-8528-6B3C040563C0}", pattern);
        Assert.Equal("{80D7CBD7-8C3B-4E84-8528-6B3C040563C0}", EqualizerApo.EndpointGuid(@"{0.0.0.00000000}.{80D7CBD7-8C3B-4E84-8528-6B3C040563C0}"));
        var guidOnly = EqualizerApo.DevicePattern("Headset Earphone (CORSAIR VOID ELITE Wireless Gaming Headset)", "{80D7CBD7-8C3B-4E84-8528-6B3C040563C0}");
        Assert.Contains("Headset Earphone", guidOnly);
        Assert.Contains("CORSAIR VOID ELITE Wireless Gaming Headset", guidOnly);
        Assert.False(AudioEndpoints.TryApoNames("{80D7CBD7-8C3B-4E84-8528-6B3C040563C0}", out _, out _));
        Assert.False(AudioEndpoints.TryApoNames("not-an-endpoint", out _, out _));
        Assert.False(AudioEndpoints.TryApoNames(null, out _, out _));
        foreach (var endpoint in AudioEndpoints.List())
            AudioEndpoints.TryApoNames(endpoint.Id, out _, out _);
    }

    [Fact]
    public void EqPresetCycleSkipsDisabledAndRestoreBringsStandardsBack()
    {
        var stored = new List<EqualizerPresetEntry>();
        EqualizerPresets.Materialize(stored);
        EqualizerPresets.SetCycle(stored, "Bass", false);
        EqualizerPresets.SetCycle(stored, "Treble", false);
        Assert.Equal("Vocal", EqualizerPresets.NextCycle(stored, "Flat"));
        Assert.DoesNotContain("Bass", EqualizerPresets.CycleNames(stored));
        Assert.True(EqualizerPresets.Add(stored, "Night", [4, 3, 2, 1, 0, 0, 0, 0, 0, 0]));
        Assert.Contains(stored, item => item.Name == "Night");
        Assert.True(EqualizerPresets.Remove(stored, "Game"));
        Assert.DoesNotContain(stored, item => item.Name == "Game");
        EqualizerPresets.RestoreStandard(stored);
        Assert.Contains(stored, item => item.Name == "Game" && item.Cycle);
        Assert.Contains(stored, item => item.Name == "Bass" && item.Cycle);
        Assert.Contains(stored, item => item.Name == "Night");
        Assert.Null(EqualizerPresets.NextCycle(stored.Select(item => new EqualizerPresetEntry { Name = item.Name, Bands = item.Bands, Cycle = false }), "Flat"));
    }

    [Fact]
    public void CorsairUsbCableFoldsIntoTheWirelessHeadset()
    {
        var headset = TestModules.Loaded(new VoidProModule());
        Assert.True(headset.IsCable(0x0A50));
        Assert.False(headset.IsCable(0x0A51));
        Assert.Equal("void-elite", headset.Family(0x1B1C, 0x0A50, "CORSAIR VOID ELITE Wireless Gaming Headset"));
        Assert.Equal("void-elite", headset.Family(0x1B1C, 0x0A51, "Corsair VOID ELITE Wireless"));
        var wireless = new DeviceRecord
        {
            InstanceId = "1B1C0A51dongle",
            ModuleId = headset.ModuleId,
            VendorId = 0x1B1C,
            ProductId = 0x0A51,
            Product = "Corsair VOID ELITE Wireless",
            Nickname = "Corsair VOID ELITE Wireless",
        };
        var cable = new DeviceRecord
        {
            InstanceId = "1B1C0A50cable",
            ModuleId = headset.ModuleId,
            VendorId = 0x1B1C,
            ProductId = 0x0A50,
            Product = "CORSAIR VOID ELITE Wireless Gaming Headset HID\\VID_1B1C&PID_0A50",
            Nickname = "CORSAIR VOID ELITE Wireless Gaming Headset HID\\VID_1B1C&PID_0A50",
        };
        Assert.True(headset.SameFamily(wireless, cable));
        Assert.True(headset.IsHiddenCableRecord(cable, [wireless, cable]));
        Assert.False(headset.IsHiddenCableRecord(wireless, [wireless, cable]));
        Assert.Equal("Corsair VOID ELITE Wireless", headset.OfficialName(0x1B1C, 0x0A50));
    }

    [Fact]
    public void ModuleCapabilitiesStayAlignedWithHostHelpers()
    {
        var headset = new LoadedModule
        {
            ModuleId = "corsair.void-pro",
            DisplayName = "Corsair headset",
            Manufacturer = "Corsair",
            AssemblyPath = "",
            MatchRules = [],
            VendorProcesses = [],
            Catalog = new FeatureCatalog(),
            Layout = new DeviceLayout(),
            Capabilities = new VoidProModule().Capabilities,
        };
        Assert.True(headset.IsHeadset());
        Assert.True(headset.IsCable(0x0A50));
        Assert.False(headset.IsCable(0x0A51));
        Assert.Equal("void-elite", headset.Family(0x1B1C, 0x0A51, "Corsair VOID ELITE Wireless"));
        Assert.Equal(VoidReports.LinkName(177), headset.Caps().LinkCodes["177"]);
        Assert.True(headset.Caps().BoomMute);
        Assert.True(headset.Caps().SoftwareLamps);
        Assert.True(headset.AnimatedLight("rainbow"));
        Assert.False(headset.AnimatedLight("static"));

        var mouse = new G604Module().Capabilities;
        Assert.Equal("mouse", mouse.Role);
        Assert.True(mouse.HostEnergy);
        Assert.Equal("software", mouse.DefaultSettings["storage"]);
        Assert.Equal("mouse-back", mouse.HostActions["g12"]);
        Assert.Equal("mouse-forward", mouse.HostActions["g13"]);
        Assert.Equal("dpi-up", mouse.HostActions["dpi-up"]);
        Assert.False(mouse.HostActions.ContainsKey("g4"));

        var keyboard = new DeviceHub.Modules.StandardKeyboard.StandardKeyboardModule().Capabilities;
        Assert.Equal("keyboard", keyboard.Role);
        Assert.False(keyboard.NeedsVendorSession);
        Assert.True(keyboard.ClaimsKeyboardHook);
        Assert.Contains(keyboard.KnownProducts, item => item.ProductId == 0xC31D && item.Name.Contains("K200"));

        var cooler = new EvgaClcModule().Capabilities;
        Assert.Equal("cooler", cooler.Role);
        Assert.Equal("usbxpress", cooler.Transport);
        Assert.Equal("curve", cooler.DefaultSettings["fanMode"]);
        Assert.False(cooler.DefaultSettings.ContainsKey("coolingWrites"));
        var cooling = new EvgaClcModule().Catalog.Pages.First(page => page.Id == "cooling");
        Assert.Contains(cooling.Fields, field => field.Key == "fanMode" && field.Kind == "fan-mode");
        Assert.DoesNotContain(cooling.Fields, field => field.Kind == "choice" || field.Key is "apply-static" or "apply-curve");

        var gpu = new AsusTufGpuModule().Capabilities;
        Assert.Equal("gpu", gpu.Role);
        Assert.Equal("nvapi", gpu.Transport);
        Assert.Equal("curve", gpu.DefaultSettings["gpuFanMode"]);
        Assert.False(gpu.DefaultSettings.ContainsKey("coolingWrites"));
        var fans = new AsusTufGpuModule().Catalog.Pages.First(page => page.Id == "fans");
        Assert.Contains(fans.Fields, field => field.Key == "gpuZeroDb" && field.Kind == "bool");
        Assert.Contains(fans.Fields, field => field.Key == "gpuFanMode" && field.Kind == "fan-mode");
        Assert.Contains(fans.Fields, field => field.Key == "gpuFanDuty");
        Assert.Contains(fans.Fields, field => field.Key == "gpuFanCurve");
        Assert.DoesNotContain(fans.Fields, field => field.Key is "fanDuty" or "fanDuty2" or "coolingWrites" or "fanAuto");
        Assert.DoesNotContain(new EvgaClcModule().Catalog.Pages.SelectMany(page => page.Fields), field => field.Key.StartsWith("gpu", StringComparison.OrdinalIgnoreCase));

        var system = new SystemModule();
        Assert.Equal("system", system.Capabilities.Role);
        Assert.Equal("system", system.Capabilities.Transport);
        Assert.False(system.HasBattery);
        Assert.Contains(system.Catalog.Pages, page => page.Id == "cpu" && page.Fields.Any(field => field.Kind == "spec-group"));
        Assert.Contains(system.Catalog.Pages, page => page.Id == "memory");
        Assert.Contains(system.Catalog.Pages, page => page.Id == "board");
        Assert.Contains(system.Catalog.Pages, page => page.Id == "os" && page.Fields.Any(field => field.Kind == "spec-group"));
        Assert.Contains(system.Catalog.Pages, page => page.Id == "disks" && page.Fields.Any(field => field.Kind == "smart-table"));
        Assert.True(ModulePathPolicy.IsExclusiveDeviceModule("DeviceHub.Modules.System.dll"));
        Assert.True(SystemSession.IsAllowed("system.get"));
        Assert.False(SystemSession.IsAllowed("gpu.fan.set"));
        Assert.False(SystemSession.IsAllowed("script.run"));
        Assert.False(SystemSession.IsAllowed("file.write"));
        Assert.True(SystemSession.IsAllowed("caps"));
        Assert.False(SystemSession.IsAllowed("cooler.set"));
        Assert.False(SystemSession.IsAllowed("cmd.exe"));

        var monitor = new AsusMonitorModule();
        Assert.Equal("monitor", monitor.Capabilities.Role);
        Assert.Equal("monitor", monitor.Capabilities.Transport);
        Assert.False(monitor.HasBattery);
        Assert.True(monitor.Layout.Views.All(view => view.Targets.Count == 0 || view.Targets.All(target => !target.Programmable)));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "picture" && page.Fields.Any(field => field.Key == "brightness"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "picture" && page.Fields.Any(field => field.Key == "gameVisual"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "display" && page.Fields.Any(field => field.Key == "resolution"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "display" && page.Fields.Any(field => field.Key == "refreshRate"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "display" && page.Fields.Any(field => field.Key == "windowsHdr"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "extras" && page.Fields.Any(field => field.Key == "pixelClean"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "extras" && page.Fields.Any(field => field.Key == "pixelReminder"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "details" && page.Fields.Any(field => field.Key == "oledHours"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "details" && page.Fields.Any(field => field.Key == "oledHours"));
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key == "pixelInterval");
        Assert.True(monitor.Catalog.Pages.SelectMany(page => page.Fields).First(field => field.Key == "screenSaver").WaitForRead);
        Assert.True(monitor.Catalog.Pages.SelectMany(page => page.Fields).First(field => field.Key == "screenMove").WaitForRead);
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key is "pixelCleans" or "monitorFirmware" or "monitorFirmwareLatest");
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "extras" && page.Fields.Any(field => field.Key == "crosshair"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "extras" && page.Fields.Any(field => field.Key == "fpsCounter"));
        Assert.DoesNotContain(monitor.Catalog.Pages, page => page.Id == "picture" && page.Fields.Any(field => field.Key == "fpsCounter"));
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key == "screenOff");
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "oled" && page.Fields.Any(field => field.Key == "logoDim"));
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key is "wake" or "restorePicture");
        Assert.Equal(new[] { "Cinema HDR", "Gaming HDR", "Console HDR", "HDR400" },
            monitor.Catalog.Pages.First(page => page.Id == "picture").Fields.First(field => field.Key == "hdrSetting").Choices);
        Assert.Contains("HDR", monitor.Catalog.Pages.SelectMany(page => page.Fields).First(field => field.Key == "gameVisual").Choices);
        Assert.Contains(monitor.Catalog.Pages.First(page => page.Id == "picture").Fields, field => field.Key == "adjustableHdr");
        Assert.True(PictureModes.Allows("HDR", null, "brightness"));
        Assert.True(PictureModes.Allows("HDR", "HDR400", "brightness"));
        Assert.True(PictureModes.Allows("HDR", "HDR400", "saturation"));
        Assert.True(PictureModes.Allows("HDR", "HDR400", "colorTemp"));
        Assert.True(PictureModes.Allows("HDR", "HDR400", "contrast"));
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key == "shadowBoost");
        var oled = monitor.Catalog.Pages.First(page => page.Id == "oled").Fields;
        Assert.Equal("globalDim", oled[0].Key);
        Assert.Equal("screenSaver", oled[1].Key);
        Assert.Equal("outerDim", oled[2].Key);
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key == "stopwatch");
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "extras" && page.Fields.Any(field => field.Key == "sniper"));
        Assert.False(PictureModes.Allows("HDR", "HDR400", "shadowBoost"));
        Assert.False(PictureModes.Allows("HDR", "HDR400", "sniper"));
        Assert.False(PictureModes.Allows("HDR", "HDR400", "colorSpace"));
        Assert.False(PictureModes.Allows("sRGB", null, "colorSpace"));
        Assert.True(PictureModes.Allows("Cinema", null, "colorSpace"));
        Assert.False(PictureModes.Allows("HDR", "HDR400", "elmb"));
        Assert.True(PictureModes.Allows("Cinema", null, "elmb"));
        Assert.Contains("Variable refresh rate", PictureModes.BlockedBy(new Dictionary<string, string>
        {
            ["gameVisual"] = "Racing",
            ["vrr"] = "true",
            ["refreshRate"] = "120",
        }, "elmb"));
        Assert.Contains("120 Hz", PictureModes.BlockedBy(new Dictionary<string, string>
        {
            ["gameVisual"] = "Racing",
            ["refreshRate"] = "240",
        }, "elmb"));
        Assert.Empty(PictureModes.BlockedBy(new Dictionary<string, string>
        {
            ["gameVisual"] = "Racing",
            ["frameRateBoost"] = "true",
            ["refreshRate"] = "240",
        }, "elmb"));
        Assert.Contains("DisplayPort", PictureModes.BlockedBy(new Dictionary<string, string>
        {
            ["inputSelect"] = "HDMI-1",
        }, "dpVersion"));
        Assert.Empty(PictureModes.BlockedBy(new Dictionary<string, string>
        {
            ["inputSelect"] = "DisplayPort",
        }, "dpVersion"));
        Assert.Empty(PictureModes.BlockedBy(new Dictionary<string, string>
        {
            ["inputSelect"] = "Auto",
        }, "dpVersion"));
        Assert.Contains("Auto", monitor.Catalog.Pages.First(page => page.Id == "display").Fields.First(field => field.Key == "inputSelect").Choices);
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key is "autoInput" or "currentMode" or "hdrState");
        Assert.Equal(new[] { "DisplayPort 1.2", "DisplayPort 1.4" },
            monitor.Catalog.Pages.First(page => page.Id == "display").Fields.First(field => field.Key == "dpVersion").Choices);
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "extras" && page.Fields.Any(field => field.Key == "elmb"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "extras" && page.Fields.Any(field => field.Key == "powerLed"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "lighting" && page.Fields.Any(field => field.Key == "auraEffect"));
        Assert.DoesNotContain(monitor.Catalog.Pages.SelectMany(page => page.Fields), field => field.Key is "targetMode" or "panelHdr");
        Assert.Equal(new[] { "Wide Gamut", "sRGB", "DCI-P3" },
            monitor.Catalog.Pages.SelectMany(page => page.Fields).First(field => field.Key == "colorSpace").Choices);
        Assert.Contains("White big Crosshair", monitor.Catalog.Pages.SelectMany(page => page.Fields).First(field => field.Key == "crosshair").Choices);
        Assert.Equal(0x0206u, MonitorInventory.MergeDc(0x0006, 0x0200));
        Assert.Equal(0x0106u, MonitorInventory.MergeDc(0x0206, 0x0100));
        Assert.Equal(0x0201u, MonitorInventory.MergeDc(0x0206, 1));
        Assert.True(PictureModes.Allows("Cinema", null, "sniper"));
        Assert.False(PictureModes.Allows("HDR", null, "redGain"));
        Assert.False(PictureModes.Allows("Cinema", "Gaming HDR", "hdrSetting"));
        Assert.Equal(new[] { "Off", "Light", "Middle", "Strong" },
            monitor.Catalog.Pages.SelectMany(page => page.Fields).First(field => field.Key == "screenMove").Choices);
        Assert.Equal("Cinema", monitor.Catalog.Pages.SelectMany(page => page.Fields).First(field => field.Key == "gameVisual").Choices[0]);
        Assert.Equal("UID4353", MonitorInventory.UidOf(@"MONITOR\AUSAA06\{guid}\UID4353"));
        Assert.Equal("UID4353", MonitorInventory.UidOf(@"DISPLAY\AUSAA06\5&abc&0&UID4353_0"));
        Assert.Equal("UID4353", MonitorInventory.UidOf(@"\\?\DISPLAY#AUSAA06#5&26e4defe&0&UID4353#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"));
        Assert.Contains(monitor.Catalog.Pages, page => page.Id == "details" && page.Fields.Any(field => field.Key == "monitorName"));
        Assert.Equal("ROG Strix OLED XG32UCWMG", MonitorFacts.OfficialName("XG32UCWMG"));
        Assert.Equal(0x68C1u, MonitorInventory.MergeFd(0x68C9, new Dictionary<uint, bool> { [0x0008u] = false }));
        Assert.Equal(0x68C9u, MonitorInventory.MergeFd(0x68C9, new Dictionary<uint, bool> { [0x0080u] = false }));
        Assert.Equal(0x78C1u, MonitorInventory.MergeFd(0x68C1, new Dictionary<uint, bool> { [0x1000u] = true }));
        Assert.Equal(0x68C1u, MonitorInventory.MergeFd(0x68C1, new Dictionary<uint, bool> { [0x0010u] = true }));
        Assert.Equal(0x68D1u, MonitorInventory.MergeFd(0x68C1, new Dictionary<uint, bool> { [0x0010u] = true }, allowPixelClean: true));
        Assert.True(ModulePathPolicy.IsExclusiveDeviceModule("DeviceHub.Modules.AsusMonitor.dll"));
        Assert.True(MonitorSession.IsAllowed("monitor.get"));
        Assert.True(MonitorSession.IsAllowed("monitor.set"));
        Assert.False(MonitorSession.IsAllowed("cooler.set"));
        Assert.Equal(MonitorInventory.ProductIdFor("XG32UCWMG"), MonitorInventory.ProductIdFor("xg32ucwmg"));
        Assert.NotEqual(0, MonitorInventory.ProductIdFor("XG32UCWMG"));
        Assert.False(WindowsDisplay.SetMode(@"\\.\DISPLAY99", 1920, 1080, 60));
        Assert.False(new GeneralSettings().SelectorRows);

        var whole = "(prot(monitor)type(lcd)model(XG32UCWMG)cmds(01 02)vcp(10 12 E2(00 01 02 03 04) FD(79F9) )mswhql(1))";
        var spliced = "(prot(monitor)type(lcd)model(XG32UCWMG)cmds(01 02)vcp(04 10 12 14(03 04 )vcp(04 10 12 14(03 04 )vcp(10 12 E2(00 01 02 03 04) FD(79F9) )mswhql(1))";
        Assert.True(MonitorInventory.CapabilityStringIsWhole(whole));
        Assert.False(MonitorInventory.CapabilityStringIsWhole(spliced));
        var repaired = MonitorInventory.RepairCapabilityDocument(
            "[{\"ModelName\":\"XG32UCWMG\",\"SeriesNumber\":\"A\",\"CapabilityString\":" + JsonSerializer.Serialize(whole) + "},"
            + "{\"ModelName\":\"XG32UCWMG\",\"SeriesNumber\":\"B\",\"CapabilityString\":" + JsonSerializer.Serialize(spliced) + "},"
            + "{\"ModelName\":\"FALCON\",\"SeriesNumber\":\"\",\"CapabilityString\":\"(prot(monitor)vcp(02 10)mswhql(1))\"}]");
        using var doc = JsonDocument.Parse(repaired);
        var rows = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(whole, rows[1].GetProperty("CapabilityString").GetString());
        Assert.Equal("(prot(monitor)vcp(02 10)mswhql(1))", rows[2].GetProperty("CapabilityString").GetString());

        var disabled = new DeviceRecord { ModuleId = "corsair.void-pro", Enabled = false, InstanceId = "void" };
        var enabled = new DeviceRecord { ModuleId = "corsair.void-pro", Enabled = true, InstanceId = "void" };
        RunningImage[] icue = [new("iCUE.exe", 1)];
        Assert.Empty(ManufacturerWatch.EvaluateScoped(icue, [disabled], WatchTests.Programs));
        Assert.Single(ManufacturerWatch.EvaluateScoped(icue, [enabled], WatchTests.Programs));
    }

    [Fact]
    public void CorsairHeadsetOptionsMatchOtherCorsairDevices()
    {
        var names = AudioNames.Of(TestModules.Loaded(new VoidProModule()));
        var voidElite = new AudioEndpoint("void", "Headphones (Corsair VOID ELITE Wireless)", "playback");
        var hs80 = new AudioEndpoint("hs80", "Speakers (CORSAIR HS80 RGB Wireless)", "playback");
        var speakers = new AudioEndpoint("desk", "Speakers (Realtek)", "playback");
        Assert.Equal("hs80", AudioRouting.Best([voidElite, hs80, speakers], names, "HS80 RGB Wireless")?.Id);
        Assert.Equal("void", AudioRouting.Best([voidElite, hs80, speakers], names, "VOID ELITE")?.Id);
        Assert.Equal("desk", AudioRouting.Resolve([voidElite, hs80, speakers], "desk", names)?.Id);
        Assert.Equal("desk", AudioRouting.Best([voidElite, hs80, speakers], names, "Realtek")?.Id);
        Assert.Equal(3, MicCheck.DelaySeconds);
        var module = new VoidProModule();
        Assert.Contains(module.MatchRules, rule => rule.ProductIds.Contains(0x0A6B));
        Assert.True(ModuleDiscovery.RuleMatches(
            new DeviceMatchRule { VendorId = 0x1B1C, ProductNameContains = "HS80", RequireVendorCollection = true },
            new PhysicalHidDevice
            {
                VendorId = 0x1B1C,
                ProductId = 0x0A6B,
                Product = "CORSAIR HS80 RGB Wireless Gaming Receiver",
                Collections = [new HidCollectionInfo { UsagePage = 0xFF40, Usage = 0x0006, OutputLength = 64 }],
            }));
    }

    [Fact]
    public void KeyboardModuleSendsNoReports()
    {
        var module = new DeviceHub.Modules.StandardKeyboard.StandardKeyboardModule();
        var turn = module.Apply(new ModuleContext { Identity = new DeviceIdentity { Product = "K200" } });
        Assert.Empty(turn.Requests);
        Assert.True(turn.Done);
        Assert.DoesNotContain(module.Catalog.Pages, page => page.Id == "audio");
        Assert.Contains(module.Catalog.Pages, page => page.Id == "macros");
        var keys = Assert.Single(module.Layout.Views);
        Assert.Contains(keys.Targets, target => target.ControlId == "key-1B");
        Assert.Contains(keys.Targets, target => target.ControlId == "key-20");
        Assert.True(keys.Targets.Count > 60);
        Assert.DoesNotContain(module.MatchRules, rule => rule.ProductIds.Length == 0 && string.IsNullOrWhiteSpace(rule.ProductNameContains));
        var virtualHid = new PhysicalHidDevice
        {
            VendorId = 0x046D,
            ProductId = 0xC232,
            Product = "Logitech_LGVirHid01",
            Collections = [new HidCollectionInfo { UsagePage = 0x0001, Usage = 0x0006 }],
        };
        Assert.DoesNotContain(module.MatchRules, rule => ModuleDiscovery.RuleMatches(rule, virtualHid));
        Assert.True(TestModules.Loaded(module).IsVirtual(virtualHid));
        Assert.Null(ModuleDiscovery.Match([TestModules.Loaded(module)], virtualHid));
    }

    [Fact]
    public void HidppReplyMustMatchFeatureAndFunction()
    {
        byte[] request = [0x11, 0x01, 0x0B, 0x28, 0x01, 0, 0, 0];
        byte[] rateOk = [0x11, 0x01, 0x0B, 0x28, 0x01, 0, 0, 0];
        byte[] battery = [0x11, 0x01, 0x09, 0x08, 0x50, 0, 0, 0];
        byte[] error = [0x11, 0x01, 0x8F, 0x0B, 0x28, 0x01, 0, 0];
        Assert.True(VendorHidSession.IsHidppReply(request, rateOk));
        Assert.False(VendorHidSession.IsHidppReply(request, battery));
        Assert.True(VendorHidSession.IsHidppReply(request, error));
        Assert.False(VendorHidSession.Matches(new ProtocolRequest { Buffer = request, ResponseId = 0x11 }, battery));
        Assert.True(VendorHidSession.Matches(new ProtocolRequest { Buffer = request, ResponseId = 0x11 }, rateOk));
    }

    [Fact]
    public void HostMacrosStoreTriggerModifiers()
    {
        var profile = new ProfileDocument();
        profile.Settings["binding.key-70"] = JsonSerializer.SerializeToElement(new { action = "key", vk = 0x71, mods = HostMacros.ModCtrl | HostMacros.ModShift }, HubJsonOptions.Indented);
        Assert.Equal(0x71, HostMacros.AssignedKey(profile, "key-70"));
        Assert.Equal(HostMacros.ModCtrl | HostMacros.ModShift, HostMacros.AssignedMods(profile, "key-70"));
        Assert.True(HostMacros.ModsMatch(HostMacros.ModCtrl | HostMacros.ModShift, true, false, true));
        Assert.False(HostMacros.ModsMatch(HostMacros.ModCtrl | HostMacros.ModShift, true, false, false));
        Assert.True(HostMacros.ModsMatch(0, true, false, false));
        Assert.True(HostMacros.ModsMatch(0, false, false, false));
        Assert.Equal("Ctrl + Shift + F2", HostMacros.ChordName(0x71, HostMacros.ModCtrl | HostMacros.ModShift, vk => vk == 0x71 ? "F2" : "Key"));
        var chord = HostMacros.StepsForControl(profile, "key-70");
        Assert.Contains(chord, step => step.Op == "key" && step.Vk == 0x11 && step.Down);
        Assert.Contains(chord, step => step.Op == "key" && step.Vk == 0x71 && step.Down);
        Assert.Equal("Key 70 macro", HostMacros.Read(profile).Single().Name);
    }

    [Fact]
    public void HostMacrosListDeviceKeyBindingsAndCopyChords()
    {
        var profile = new ProfileDocument();
        profile.Settings["binding.g6"] = JsonSerializer.SerializeToElement(new { action = "key", vk = 0x43, mods = HostMacros.ModCtrl }, HubJsonOptions.Indented);
        var listed = HostMacros.Read(profile);
        Assert.Equal("G6 macro", Assert.Single(listed).Name);
        Assert.Equal("g6", Assert.Single(HostMacros.AssignedControls(profile, listed[0].Id)));
        var copy = HostMacros.Chord(0x43, HostMacros.ModCtrl);
        Assert.Equal(0x11, copy[0].Vk);
        Assert.True(copy[0].Down);
        Assert.Equal(0x43, copy[1].Vk);
        Assert.False(copy[^1].Down);
        Assert.Equal(0x11, copy[^1].Vk);
        Assert.Equal(24, AudioEndpoints.MicrophoneMuteAppCommand);
    }

    [Fact]
    public void HostMacrosRepeatDefaultsToOnceAndNormalizes()
    {
        var profile = new ProfileDocument();
        var macro = new HostMacro { Id = "r1", Name = "Hold fire", Repeat = HostMacros.RepeatHold, Steps = HostMacros.Chord(0x20, 0) };
        profile.Settings[HostMacros.SettingsKey] = JsonSerializer.SerializeToElement(new[] { macro }, HubJsonOptions.Indented);
        profile.Settings["binding.g7"] = JsonSerializer.SerializeToElement(new { action = "macro", macroId = "r1" }, HubJsonOptions.Indented);
        Assert.Equal(HostMacros.RepeatHold, HostMacros.RepeatForControl(profile, "g7"));
        Assert.Equal(HostMacros.RepeatOnce, HostMacros.RepeatForControl(profile, "g8"));
        Assert.Equal("Toggle repeat", HostMacros.RepeatLabel(HostMacros.RepeatToggle));
        Assert.Equal(HostMacros.RepeatOnce, HostMacros.NormalizeRepeat("nope"));
    }

    [Fact]
    public void UnassigningOneControlLeavesTheSameMacroOnTheOther()
    {
        var profile = new ProfileDocument();
        var macro = new HostMacro { Id = "spam", Name = "LeftSpam", Repeat = HostMacros.RepeatHold, Steps = HostMacros.Chord(0x20, 0) };
        profile.Settings[HostMacros.SettingsKey] = JsonSerializer.SerializeToElement(new[] { macro }, HubJsonOptions.Indented);
        profile.Settings["binding.g9"] = JsonSerializer.SerializeToElement(new { action = "macro", macroId = "spam", mods = 0 }, HubJsonOptions.Indented);
        profile.Settings["binding.scroll-down"] = JsonSerializer.SerializeToElement(new { action = "macro", macroId = "spam", mods = 0 }, HubJsonOptions.Indented);

        var loaded = JsonSerializer.Deserialize<ProfileDocument>(
            JsonSerializer.Serialize(profile, HubJsonOptions.Indented), HubJsonOptions.Indented)!;
        Assert.Equal(new[] { "binding.g9", "binding.scroll-down" }.Select(key => key["binding.".Length..]).OrderBy(item => item),
            HostMacros.AssignedControls(loaded, "spam").OrderBy(item => item));

        var key = loaded.Settings.Keys.Single(item => item.Equals("binding.g9", StringComparison.OrdinalIgnoreCase));
        Assert.True(loaded.Settings.Remove(key));
        var again = JsonSerializer.Deserialize<ProfileDocument>(
            JsonSerializer.Serialize(loaded, HubJsonOptions.Indented), HubJsonOptions.Indented)!;
        Assert.Equal("scroll-down", Assert.Single(HostMacros.AssignedControls(again, "spam")));
        Assert.Equal(HostMacros.RepeatHold, HostMacros.RepeatForControl(again, "scroll-down"));
        Assert.Equal("LeftSpam", HostMacros.Find(again, "spam")!.Name);
        Assert.Null(HostMacros.AssignedId(again, "g9"));
    }

    [Fact]
    public void HeadsetSurroundUsesTheSevenPointOneLayoutWindowsAccepts()
    {
        var stereo = new byte[40];
        stereo[0] = 0xFE;
        stereo[1] = 0xFF;
        stereo[2] = 2;
        stereo[14] = 16;
        stereo[24] = 1;
        stereo[26] = 0x10;
        stereo[27] = 0x80;
        stereo[29] = 0xAA;
        stereo[31] = 0x38;
        stereo[32] = 0x9B;
        stereo[33] = 0x71;
        BitConverter.TryWriteBytes(stereo.AsSpan(4), 48000);
        BitConverter.TryWriteBytes(stereo.AsSpan(20), 3u);
        var same = HeadsetMixFormat.Build(stereo, false);
        Assert.True(same.Unchanged);
        var surround = HeadsetMixFormat.Build(stereo, true);
        Assert.False(surround.Unchanged);
        Assert.Equal(8, BitConverter.ToUInt16(surround.Bytes, 2));
        Assert.Equal(0x63Fu, BitConverter.ToUInt32(surround.Bytes, 20));
        Assert.Equal(16, BitConverter.ToUInt16(surround.Bytes, 12));
        Assert.Equal(1, surround.Bytes[24]);
        Assert.Equal(0x71, surround.Bytes[33]);
        var back = HeadsetMixFormat.Build(surround.Bytes, false);
        Assert.Equal(2, BitConverter.ToUInt16(back.Bytes, 2));
        Assert.Equal(3u, BitConverter.ToUInt32(back.Bytes, 20));
    }
}

public class BatteryEstimateTests
{
    [Fact]
    public void HoursTextEstimatesTimeLeftWhileDischarging()
    {
        var draining = new List<BatterySample>
        {
            new() { Utc = DateTimeOffset.UtcNow.AddHours(-2), Percent = 80 },
            new() { Utc = DateTimeOffset.UtcNow, Percent = 60 },
        };
        var charging = new List<BatterySample>
        {
            new() { Utc = DateTimeOffset.UtcNow.AddHours(-2), Percent = 20 },
            new() { Utc = DateTimeOffset.UtcNow, Percent = 60 },
        };
        Assert.Equal("6.0 h left", BatteryEstimate.HoursText(draining, 60, "discharging"));
        Assert.Equal("2.0 h to full", BatteryEstimate.HoursText(charging, 60, "charging"));
        Assert.Equal("45 min", BatteryEstimate.Format(0.75));
    }
}

public class MouseEnergyIdleTests
{
    [Fact]
    public void IdleUsesDesktopRateEvenInAGame()
    {
        var profile = new ProfileDocument();
        profile.Settings["storage"] = JsonSerializer.SerializeToElement("software");
        profile.Settings["reportRateMs"] = JsonSerializer.SerializeToElement(1);
        profile.Settings["energyRate"] = JsonSerializer.SerializeToElement(true);
        Assert.Equal(1, MouseEnergy.EffectiveRateMs(profile, true));
        profile.Settings[MouseEnergy.DesktopHzKey] = JsonSerializer.SerializeToElement(500);
        Assert.Equal(2, MouseEnergy.EffectiveRateMs(profile, false));
    }
}

public class ManufacturerImportPlanTests
{
    [Fact]
    public void FullProfileKeepsEverySettingAndPartialCreatesNamedSubset()
    {
        var parent = new ManufacturerImportItem
        {
            Id = "lghub-profile-1",
            CompleteProfile = true,
            Name = "Desktop",
            Settings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["dpi"] = JsonSerializer.SerializeToElement(800),
                ["reportRateMs"] = JsonSerializer.SerializeToElement(1),
                ["binding.g6"] = JsonSerializer.SerializeToElement("back"),
            },
        };
        var dpi = new ManufacturerImportItem
        {
            Id = "lghub-option-1-dpi",
            ParentId = parent.Id,
            Name = "Desktop",
            Settings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["dpi"] = JsonSerializer.SerializeToElement(800),
            },
        };
        var rate = new ManufacturerImportItem
        {
            Id = "lghub-option-1-rate",
            ParentId = parent.Id,
            Name = "Desktop",
            Settings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["reportRateMs"] = JsonSerializer.SerializeToElement(1),
            },
        };
        var full = ManufacturerImport.Plan([parent, dpi, rate], [parent.Id, dpi.Id, rate.Id]);
        Assert.Single(full);
        Assert.Equal("Desktop", full[0].Name);
        Assert.Equal(3, full[0].Settings.Count);

        var partial = ManufacturerImport.Plan([parent, dpi, rate], [dpi.Id]);
        Assert.Single(partial);
        Assert.Equal("Desktop", partial[0].Name);
        Assert.True(partial[0].Settings.ContainsKey("dpi"));
        Assert.False(partial[0].Settings.ContainsKey("reportRateMs"));
        Assert.False(partial[0].Settings.ContainsKey("binding.g6"));
    }
}

public class CoolingModuleTests
{
    [Fact]
    public void ClcPumpDutyNeverGoesBelowFiftyAndNeverPersists()
    {
        Assert.Equal(0x13, AsetekProtocol.PumpCommand(0)[0]);
        Assert.Equal(AsetekProtocol.MinPumpCode, AsetekProtocol.PumpCommand(0)[1]);
        Assert.Equal(AsetekProtocol.MinPumpCode, AsetekProtocol.PumpCommand(49)[1]);
        Assert.Equal(AsetekProtocol.MinPumpCode + AsetekProtocol.PumpLevels, AsetekProtocol.PumpCommand(100)[1]);
        Assert.Equal(50, AsetekProtocol.EffectivePumpDuty(0));
        Assert.Equal(100, AsetekProtocol.EffectivePumpDuty(100));
        var packets = EvgaClcModule.CoolingPackets(JsonDocument.Parse("""{"pumpDuty":0,"fanCurve":[[10,0]]}""").RootElement);
        Assert.False(AsetekProtocol.ContainsStore(packets));
        Assert.DoesNotContain(packets, packet => packet.Length > 0 && packet[0] == AsetekProtocol.StoreSettings);
        Assert.Contains(packets, packet => packet.Length > 1 && packet[0] == AsetekProtocol.PumpPwm);
        Assert.Contains(packets, packet => packet.Length > 1 && packet[0] == AsetekProtocol.FanProfile);
        Assert.DoesNotContain(packets, packet => packet.Length > 0 && packet[0] == AsetekProtocol.Runtime);
    }

    [Fact]
    public void ClcLightingStopsRainbowAndSupportsBlackout()
    {
        var fixedColor = EvgaClcModule.LightingPackets(JsonDocument.Parse("""{"lightMode":"fixed","lightR":10,"lightG":20,"lightB":30}""").RootElement);
        Assert.Equal(3, fixedColor.Count);
        Assert.Equal(new byte[] { AsetekProtocol.Effect, 0 }, fixedColor[0]);
        Assert.Equal(AsetekProtocol.Runtime, fixedColor[1][0]);
        Assert.Equal(new byte[] { 10, 20, 30 }, fixedColor[1][1..4]);
        Assert.Equal(1, fixedColor[1][13]);
        Assert.Equal(new byte[] { AsetekProtocol.Effect, 0 }, fixedColor[2]);

        var off = EvgaClcModule.LightingPackets(JsonDocument.Parse("""{"lightMode":"off"}""").RootElement);
        Assert.Equal(new byte[] { AsetekProtocol.Effect, 0 }, off[0]);
        Assert.Equal(AsetekProtocol.Runtime, off[1][0]);
        Assert.Equal(0, off[1][13]);

        var rainbow = EvgaClcModule.LightingPackets(JsonDocument.Parse("""{"lightMode":"rainbow"}""").RootElement);
        Assert.Equal(AsetekProtocol.Runtime, rainbow[0][0]);
        Assert.Equal(new byte[] { AsetekProtocol.Effect, 3 }, rainbow[1]);
    }

    [Fact]
    public void ClcFanProfileClampsAndPadsCriticalPoint()
    {
        var packet = AsetekProtocol.FanProfileCommand([(10, 0), (10, 40), (40, 50)]);
        Assert.Equal(AsetekProtocol.FanProfile, packet[0]);
        Assert.Equal(10, packet[2]);
        Assert.Equal(11, packet[3]);
        Assert.Equal(40, packet[4]);
        Assert.Equal(ClcFacts.FanMin, packet[8]);
        Assert.Equal(40, packet[9]);
        Assert.Equal(50, packet[10]);
        Assert.Equal(60, packet[7]);
        Assert.Equal(100, packet[13]);
        var temps = packet[2..8];
        for (var i = 1; i < temps.Length; i++)
            Assert.True(temps[i] > temps[i - 1], "fan profile temperatures must increase");
        var empty = AsetekProtocol.PrepareProfile([]);
        Assert.Equal(6, empty.Count);
        Assert.Equal(ClcFacts.FanMin, empty[0].Duty);
        Assert.Equal(ClcFacts.FanMax, empty[^1].Duty);
        var status = AsetekProtocol.Parse(
        [
            0x02, 0x58, 0, 0, 0, 0, 0, 0, 0x0B, 0xB8, 28, 0, 0, 0, 7, 0,
            0, 0, 0, 0, 0, 0, 0, 2, 10, 0, 0, 0, 0, 0, 0, 0,
        ]);
        Assert.NotNull(status);
        Assert.Equal(600, status!.FanRpm);
        Assert.Equal(3000, status.PumpRpm);
        Assert.Equal(28.7, status.LiquidC, 1);
        Assert.Null(status.CpuC);
        Assert.Equal("2.10.0.0", status.Firmware);
        var live = AsetekProtocol.Parse(
        [
            0x04, 0xB0, 0x00, 0xDC, 0x00, 0x06, 0x01, 0x12, 0x0B, 0x40, 0x28, 0x14, 0x00, 0x00, 0x01, 0xF8,
            0x00, 0x22, 0xEF, 0x09, 0x56, 0x53, 0x30, 0x02, 0x0A, 0x00, 0x00, 0xFF, 0xFF, 0x2E, 0xF2, 0x18,
        ]);
        Assert.NotNull(live);
        Assert.Equal(40.1, live!.LiquidC, 1);
        Assert.Null(live.CpuC);
    }

    [Fact]
    public void ClcApplyWritesCoolingWithoutLockOrStore()
    {
        var module = new EvgaClcModule();
        Assert.Equal("cooler", module.Capabilities.Role);
        Assert.Equal("usbxpress", module.Capabilities.Transport);
        Assert.False(module.HasBattery);
        var live = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "EVGA CLC", VendorId = 0x2433, ProductId = 0xB200 },
            ProfileJson = """{"settings":{"pumpDuty":80,"fanMode":"static","fanDuty":40}}""",
        });
        Assert.False(live.Failed);
        Assert.NotEmpty(live.Requests);
        Assert.All(live.Requests, request => Assert.Equal(ReportKind.UsbBulk, request.Kind));
        Assert.DoesNotContain(live.Requests, request => request.Buffer.Length > 0 && request.Buffer[0] == AsetekProtocol.StoreSettings);

        var light = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "EVGA CLC" },
            Action = "apply-light",
            ProfileJson = """{"settings":{"lightMode":"fixed","lightR":1,"lightG":2,"lightB":3}}""",
        });
        Assert.False(light.Failed);
        Assert.Single(light.Requests);
        Assert.Equal(new byte[] { AsetekProtocol.Effect, 0 }, light.Requests[0].Buffer);
        Assert.Contains(light.Requests[0].ExtraBuffers, packet => packet.Length > 0 && packet[0] == AsetekProtocol.Runtime);
        Assert.Contains("2300", light.Requests[0].HostCall);
    }

    [Fact]
    public void ClcFanModePicksStaticOrCurve()
    {
        var flat = EvgaClcModule.CoolingPackets(JsonDocument.Parse("""{"fanMode":"static","fanDuty":40,"fanCurve":[[30,20],[70,100]]}""").RootElement);
        var curve = EvgaClcModule.CoolingPackets(JsonDocument.Parse("""{"fanMode":"curve","fanDuty":40,"fanCurve":[[30,20],[40,25],[50,40],[55,55],[60,75],[70,100]]}""").RootElement);
        var fan = Assert.Single(flat, packet => packet.Length > 1 && packet[0] == AsetekProtocol.FanProfile);
        Assert.All(fan[8..13], duty => Assert.Equal(40, duty));
        var profile = Assert.Single(curve, packet => packet.Length > 1 && packet[0] == AsetekProtocol.FanProfile);
        Assert.Equal(20, profile[8]);
        Assert.Equal(100, profile[13]);
    }

    [Fact]
    public void GpuAllowlistRejectsClockAndVoltage()
    {
        Assert.True(NvapiSession.IsAllowed("thermal.get"));
        Assert.True(NvapiSession.IsAllowed("cooler.set"));
        Assert.False(NvapiSession.IsAllowed("voltage.set"));
        Assert.False(NvapiSession.IsAllowed("pstate.set"));
        Assert.False(NvapiSession.IsAllowed("clock.set"));
        Assert.False(NvapiSession.IsAllowed("i2c.write"));
        Assert.True(GpuProtocol.IsDenied("voltage.set"));
        var session = new NvapiSession("TUF 5080");
        var denied = session.Transact(new ProtocolRequest { Kind = ReportKind.Nvapi, HostCall = "voltage.set" });
        Assert.False(denied.Ok);
        Assert.Contains("not allowed", denied.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static string GpuAt(int temp) =>
        JsonSerializer.Serialize(new { SawTelemetry = true, TempC = temp, TempMs = Environment.TickCount64 });

    [Fact]
    public void GpuApplyWritesSharedFanDutyAndKeepsClocksLocked()
    {
        var module = new AsusTufGpuModule();
        Assert.Equal("gpu", module.Capabilities.Role);
        Assert.Equal("nvapi", module.Capabilities.Transport);
        Assert.Contains(module.Catalog.Pages, page => page.Id == "tuning");
        Assert.Contains(module.Catalog.Pages.SelectMany(page => page.Fields), field => field.Kind == "locked");

        var live = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "ASUS TUF Gaming GeForce RTX 5080" },
            ProfileJson = """{"settings":{"gpuFanMode":"static","gpuFanDuty":10}}""",
            OpaqueState = GpuAt(45),
        });
        Assert.False(live.Failed);
        var request = Assert.Single(live.Requests);
        Assert.Equal("cooler.set", request.HostCall);
        Assert.False(GpuProtocol.IsDenied(request.HostCall));
        var body = System.Text.Encoding.UTF8.GetString(request.Buffer);
        Assert.Contains("30", body, StringComparison.Ordinal);
        Assert.DoesNotContain("10", body, StringComparison.Ordinal);
        Assert.Equal(new[] { 30, 30 }, GpuProtocol.SharedFans(GpuProtocol.ClampFan(10)));

        var silent = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "ASUS TUF Gaming GeForce RTX 5080" },
            ProfileJson = """{"settings":{"gpuZeroDb":true,"gpuFanMode":"static","gpuFanDuty":40}}""",
            OpaqueState = GpuAt(45),
        });
        Assert.False(silent.Failed);
        Assert.Contains("\"auto\":true", System.Text.Encoding.UTF8.GetString(Assert.Single(silent.Requests).Buffer), StringComparison.Ordinal);

        var trip = module.Apply(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "ASUS TUF Gaming GeForce RTX 5080" },
            ProfileJson = """{"settings":{"gpuZeroDb":true,"gpuFanMode":"static","gpuFanDuty":40}}""",
            OpaqueState = GpuAt(71),
        });
        Assert.Contains("30", System.Text.Encoding.UTF8.GetString(Assert.Single(trip.Requests).Buffer), StringComparison.Ordinal);
    }

    [Fact]
    public void GpuCurveAllowsZeroBelow70AndClampsAtLimit()
    {
        using var settings = JsonDocument.Parse("""{"gpuFanMode":"curve","gpuFanCurve":[[40,0],[60,0],[70,20],[90,80]]}""");
        Assert.Equal(0, GpuProtocol.ResolveDuty(settings.RootElement, 40));
        Assert.Equal(0, GpuProtocol.ResolveDuty(settings.RootElement, 60));
        Assert.Equal(30, GpuProtocol.ResolveDuty(settings.RootElement, 70));
        Assert.Equal(55, GpuProtocol.ResolveDuty(settings.RootElement, 80));
        Assert.Equal(0, GpuProtocol.ClampDuty(0, allowOff: true));
        Assert.Equal(30, GpuProtocol.ClampDuty(0, allowOff: false));
        Assert.Equal(30, GpuProtocol.ClampDuty(10, allowOff: true));
        Assert.Equal(0, GpuProtocol.SnapUiDuty(0));
        Assert.Equal(0, GpuProtocol.SnapUiDuty(10));
        Assert.Equal(30, GpuProtocol.SnapUiDuty(20));
        Assert.Equal(40, GpuProtocol.SnapUiDuty(40));
        using var silent = JsonDocument.Parse("""{"gpuFanMode":"static","gpuFanDuty":0}""");
        Assert.Equal(0, GpuProtocol.ResolveDuty(silent.RootElement, 40));
    }

    [Fact]
    public void ClcAndGpuPollAskForStatusOnly()
    {
        var clc = new EvgaClcModule().Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "EVGA CLC", VendorId = 0x2433, ProductId = 0xB200 },
        });
        var status = Assert.Single(clc.Requests);
        Assert.Equal(ReportKind.UsbBulk, status.Kind);
        Assert.Equal(AsetekProtocol.Status, status.Buffer[0]);
        Assert.False(clc.Done);

        var gpu = new AsusTufGpuModule().Poll(new ModuleContext
        {
            Identity = new DeviceIdentity { Product = "NVIDIA GeForce RTX 5080" },
        });
        Assert.Equal(9, gpu.Requests.Count);
        Assert.Contains(gpu.Requests, request => request.HostCall == "light.get");
        Assert.Contains(gpu.Requests, request => request.HostCall == "vbios.get");
        Assert.Contains(gpu.Requests, request => request.HostCall == "driver.get");
        Assert.All(gpu.Requests, request =>
        {
            Assert.Equal(ReportKind.Nvapi, request.Kind);
            Assert.EndsWith(".get", request.HostCall, StringComparison.OrdinalIgnoreCase);
            Assert.False(GpuProtocol.IsDenied(request.HostCall));
        });
        Assert.False(gpu.Done);
    }

    [Fact]
    public void HubJsonReadsStringNumbersAndBoolsWithoutThrowing()
    {
        using var numbers = JsonDocument.Parse("""{"pumpDuty":"60","fanDuty":40,"coolingWrites":"false","fanAuto":true}""");
        var root = numbers.RootElement;
        Assert.True(HubJson.TryInt32(root.GetProperty("pumpDuty"), out var pump));
        Assert.Equal(60, pump);
        Assert.True(HubJson.TryInt32(root.GetProperty("fanDuty"), out var fan));
        Assert.Equal(40, fan);
        Assert.False(HubJson.IsTrue(root.GetProperty("coolingWrites")));
        Assert.True(HubJson.IsTrue(root.GetProperty("fanAuto")));
        Assert.Equal(60, HubJson.FromDefault("60").GetInt32());
        Assert.True(HubJson.FromDefault("true").GetBoolean());
        Assert.False(HubJson.FromDefault("false").GetBoolean());
        Assert.Equal("fixed", HubJson.FromDefault("fixed").GetString());
        Assert.Equal("60", HubJson.ReadString(root.GetProperty("pumpDuty")));
        Assert.Equal("40", HubJson.ReadString(root.GetProperty("fanDuty")));
    }

    [Fact]
    public void CoolerAndGpuMatchRulesStayOnTheirTransport()
    {
        var clc = new EvgaClcModule();
        var gpu = new AsusTufGpuModule();
        var cooler = new PhysicalHidDevice
        {
            VendorId = 0x2433,
            ProductId = 0xB200,
            Product = "Asetek 690LC",
            GroupId = "usb-2433-B200-test",
            Collections = [new HidCollectionInfo { UsagePage = 0xFF00, Usage = 1 }],
        };
        var tuf = new PhysicalHidDevice
        {
            VendorId = 0x10DE,
            Product = "ASUS TUF Gaming GeForce RTX 5080",
            BusReportedName = "TUF 5080",
            GroupId = "nvapi-0-TUF",
            Collections = [new HidCollectionInfo { UsagePage = 0xFF00, Usage = 1 }],
        };
        var named5080 = new PhysicalHidDevice
        {
            VendorId = 0x10DE,
            Product = "NVIDIA GeForce RTX 5080",
            GroupId = "nvapi-0-5080",
        };
        var otherGpu = new PhysicalHidDevice
        {
            VendorId = 0x10DE,
            Product = "NVIDIA GeForce RTX 4090",
            GroupId = "nvapi-1-4090",
        };
        var asetek = new PhysicalHidDevice
        {
            VendorId = 0x2433,
            ProductId = 0xB200,
            Product = "Asetek USB Device",
            GroupId = "usb-2433-B200-CCVI",
            Collections = [new HidCollectionInfo { UsagePage = 0xFF00, Usage = 1 }],
        };
        Assert.Contains(clc.MatchRules, rule => ModuleDiscovery.RuleMatches(rule, cooler));
        Assert.Contains(clc.MatchRules, rule => ModuleDiscovery.RuleMatches(rule, asetek));
        Assert.Contains(gpu.MatchRules, rule => ModuleDiscovery.RuleMatches(rule, tuf));
        Assert.Contains(gpu.MatchRules, rule => ModuleDiscovery.RuleMatches(rule, named5080));
        Assert.DoesNotContain(gpu.MatchRules, rule => ModuleDiscovery.RuleMatches(rule, otherGpu));
        Assert.True(TransportEnumerator.TryParseVidPid(@"USB\VID_2433&PID_B200\CCVI_1.0", out var vid, out var pid));
        Assert.Equal(0x2433, vid);
        Assert.Equal(0xB200, pid);
        Assert.True(TransportEnumerator.TryParseVidPid(@"PCI\VEN_10DE&DEV_2C02&SUBSYS_89D71043", out var gpuVid, out var gpuPid));
        Assert.Equal(0x10DE, gpuVid);
        Assert.Equal(0x2C02, gpuPid);
    }

    [Fact]
    public void NvapiReadsLocal5080Telemetry()
    {
        var session = new NvapiSession("5080");
        Assert.True(session.TryOpen(), session.OpenError);
        var name = session.Transact(new ProtocolRequest { Kind = ReportKind.Nvapi, HostCall = "name.get" });
        var thermal = session.Transact(new ProtocolRequest { Kind = ReportKind.Nvapi, HostCall = "thermal.get" });
        var clocks = session.Transact(new ProtocolRequest { Kind = ReportKind.Nvapi, HostCall = "clocks.get" });
        Assert.True(name.Ok);
        Assert.True(thermal.Ok);
        Assert.True(clocks.Ok);
        Assert.Contains("5080", System.Text.Encoding.UTF8.GetString(name.Response), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sensors", System.Text.Encoding.UTF8.GetString(thermal.Response), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("graphicsKhz", System.Text.Encoding.UTF8.GetString(clocks.Response), StringComparison.OrdinalIgnoreCase);
        var cooler = session.Transact(new ProtocolRequest { Kind = ReportKind.Nvapi, HostCall = "cooler.get" });
        Assert.True(cooler.Ok, cooler.Message);
        using var coolerJson = JsonDocument.Parse(cooler.Response);
        Assert.True(coolerJson.RootElement.TryGetProperty("count", out var count) && HubJson.TryInt32(count, out var fans) && fans > 0, System.Text.Encoding.UTF8.GetString(cooler.Response));
        session.Dispose();
    }

    [Fact]
    public void ModulesFindLocalClcAnd5080()
    {
        var devices = new ClcDriver().Find().Concat(new GpuDriver().Find()).ToList();
        Assert.Contains(devices, item => item.VendorId == 0x2433 && item.ProductId == 0xB200);
        Assert.Contains(devices, item => item.VendorId == 0x10DE && (item.ProductId == 0x2C02 || item.Product.Contains("5080", StringComparison.OrdinalIgnoreCase)));
        Assert.Single(devices, item =>
            item.VendorId == 0x10DE
            && (item.ProductId == 0x2C02 || item.Product.Contains("5080", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(devices, item => GpuIdentity.IsNvidiaAudio(item.Product));
    }

    [Fact]
    public void GpuIdentityUnifiesNvapiAndPci5080()
    {
        Assert.True(GpuIdentity.SameAdapter("NVIDIA GeForce RTX 5080", 0, "ASUS TUF RTX 5080", 0x2C02));
        Assert.False(GpuIdentity.SameAdapter("NVIDIA GeForce RTX 5080", 0, "NVIDIA GeForce RTX 4090", 0x2684));
        Assert.True(GpuIdentity.IsNvidiaAudio("High Definition Audio Controller"));
        var nvapi = new PhysicalHidDevice { VendorId = 0x10DE, ProductId = 0, Product = "NVIDIA GeForce RTX 5080", GroupId = "nvapi-0-5080" };
        var pci = new PhysicalHidDevice { VendorId = 0x10DE, ProductId = 0x2C02, Product = "NVIDIA GeForce RTX 5080", GroupId = "nvapi-10DE-2C02-PCI" };
        var audio = new PhysicalHidDevice { VendorId = 0x10DE, ProductId = 0x22E9, Product = "High Definition Audio Controller", GroupId = "nvapi-10DE-22E9-audio" };
        Assert.True(GpuIdentity.AlreadyListed([nvapi], pci));
        Assert.True(GpuIdentity.AlreadyListed([nvapi], audio));
        var module = new LoadedModule
        {
            ModuleId = "asus.tuf-gpu",
            DisplayName = "ASUS TUF GPU",
            Manufacturer = "ASUS",
            AssemblyPath = "",
            MatchRules = [],
            VendorProcesses = [],
            Catalog = new FeatureCatalog(),
            Layout = new DeviceLayout(),
            Capabilities = TufGpuFacts.Capabilities(),
        };
        var nvapiRecord = new DeviceRecord { ModuleId = "asus.tuf-gpu", VendorId = 0x10DE, ProductId = 0, Product = "ASUS TUF RTX 5080", Nickname = "ASUS TUF RTX 5080" };
        var pciRecord = new DeviceRecord { ModuleId = "asus.tuf-gpu", VendorId = 0x10DE, ProductId = 0x2C02, Product = "ASUS TUF RTX 5080", Nickname = "ASUS TUF RTX 5080" };
        Assert.True(module.SameFamily(nvapiRecord, pciRecord));
        Assert.Equal("tuf-5080", module.Family(0x10DE, 0x2C02, "ASUS TUF RTX 5080"));
    }

    [Fact]
    public void DeviceIdentityIgnoresTheUsbPort()
    {
        Assert.Equal("046DC539", ReportedDeviceId.Key(0x046D, 0xC539, null));
        Assert.Equal("046DC539", ReportedDeviceId.Key(0x046D, 0xC539, "5&2A6F8B8&0&4"));
        Assert.Equal("046DC539BL1-4085", ReportedDeviceId.Key(0x046D, 0xC539, "BL1-4085"));
        Assert.Null(ReportedDeviceId.SerialFromInstance(@"USB\VID_046D&PID_C539\5&2A6F8B8&0&4"));
        Assert.Equal("BL14085", ReportedDeviceId.SerialFromInstance(@"USB\VID_046D&PID_C539\BL14085"));
        Assert.Equal("usb-2433-B200", ReportedDeviceId.UsbKey(0x2433, 0xB200, "6&ABCDEF&0&2"));
        Assert.Equal("usb-2433-B200-CCVI280", ReportedDeviceId.UsbKey(0x2433, 0xB200, "CCVI280"));
    }
}

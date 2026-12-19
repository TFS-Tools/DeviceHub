using DeviceHub.Core;
using DeviceHub.Service;

namespace DeviceHub.Core.Tests;

// DeviceHub runs as one program. What needs administrator rights runs in it when the
// DeviceHub Service started it with those rights.
public sealed class OneProcessTests
{
    private sealed class Probe : IDeviceModule
    {
        public bool Throw;
        public int Seen;
        public string ModuleId => "test.probe";
        public string DisplayName => "Probe";
        public string Manufacturer => "Test";
        public bool HasBattery => false;
        public IReadOnlyList<DeviceMatchRule> MatchRules { get; } = [];
        public IReadOnlyList<VendorProcessName> VendorProcesses { get; } = [];
        public FeatureCatalog Catalog { get; } = new();
        public DeviceLayout Layout { get; } = new();
        public ModuleCapabilities Capabilities { get; } = new();
        public DeviceSnapshot EmptySnapshot(DeviceIdentity identity) => new();

        public ModuleTurn Poll(ModuleContext context)
        {
            if (Throw)
                throw new InvalidOperationException("probe broke");
            Seen = context.Exchanges.Count;
            context.Exchanges.Clear();
            return new ModuleTurn { OpaqueState = "polled" };
        }

        public ModuleTurn Apply(ModuleContext context) => new() { OpaqueState = context.Action };
    }

    [Fact]
    public async Task ModulesRunInsideDeviceHub()
    {
        var probe = new Probe();
        await using var modules = new ModuleSupervisor();
        var loaded = modules.Add(probe, "probe.dll", "exclusive");
        Assert.Equal("test.probe", loaded.ModuleId);
        Assert.Same(loaded, Assert.Single(modules.Modules));

        var context = new ModuleContext { Exchanges = [new ProtocolExchange { Id = "a", Success = true }] };
        Assert.Equal("polled", (await modules.PollAsync("test.probe", context, CancellationToken.None))!.OpaqueState);
        Assert.Equal(1, probe.Seen);
        // The module works on its own copy, as it did in the old module host.
        Assert.Single(context.Exchanges);
        Assert.Equal("hold", (await modules.ApplyAsync("test.probe", new ModuleContext { Action = "hold" }, CancellationToken.None))!.OpaqueState);
    }

    [Fact]
    public async Task AModuleThatBreaksDoesNotTakeDeviceHubWithIt()
    {
        var probe = new Probe { Throw = true };
        await using var modules = new ModuleSupervisor();
        modules.Add(probe, "probe.dll", "exclusive");
        var turn = await modules.PollAsync("test.probe", new ModuleContext(), CancellationToken.None);
        Assert.True(turn!.Failed);
        Assert.Contains("probe broke", turn.Error);
        probe.Throw = false;
        Assert.False((await modules.PollAsync("test.probe", new ModuleContext(), CancellationToken.None))!.Failed);
        Assert.True((await modules.PollAsync("test.missing", new ModuleContext(), CancellationToken.None))!.Failed);
    }

    [Fact]
    public void WithoutAdministratorRightsTheCallsNameTheService()
    {
        Assert.False(Elevation.IsAdmin, "run the tests without administrator rights");
        var reply = HostService.Invoke("cpu.temp");
        Assert.False(reply.Ok);
        Assert.Contains("DeviceHub Service", reply.Error);
        Assert.False(HostService.TrySendWheel(120, false));
        Assert.Equal("{}", HostService.ReadInventoryJson());
    }

    // The folder of installed modules can be changed by any program of the user.
    [Fact]
    public void WithAdministratorRightsOnlyDeviceHubsOwnSignatureCounts()
    {
        var security = new SecuritySettings { DeveloperMode = true, TrustedPublicKeys = ["dXNlcg=="] };
        var (keys, developer) = ModuleSupervisor.Trust(security, admin: true);
        Assert.Equal([Convert.ToBase64String(FirstPartyKey.PublicKey)], keys);
        Assert.False(developer);
        (keys, developer) = ModuleSupervisor.Trust(security, admin: false);
        Assert.Equal(2, keys.Count);
        Assert.True(developer);
    }

    [Fact]
    public void ProgramsAreOpenedWithoutAdministratorRights()
    {
        var start = Launch.Info(@"C:\Tools\game.exe", admin: true);
        Assert.Equal("explorer.exe", start.FileName);
        Assert.Equal([@"C:\Tools\game.exe"], start.ArgumentList);
        Assert.True(Launch.Info(@"C:\Tools\game.exe", admin: false).UseShellExecute);
    }

    [Fact]
    public void TheServiceStartsDeviceHubAgainOnlyAfterACrash()
    {
        var keep = new KeepAlive();
        Assert.False(keep.Restart(exitCode: 0, now: 0));
        Assert.True(keep.Restart(exitCode: -1, now: 1_000));
        Assert.True(keep.Restart(exitCode: 1, now: 2_000));
        Assert.True(keep.Restart(exitCode: 1, now: 3_000));
        // A program that keeps dying is left alone for a while.
        Assert.False(keep.Restart(exitCode: 1, now: 4_000));
        Assert.True(keep.Restart(exitCode: 1, now: 4_000 + KeepAlive.WindowMs));
    }

    // The service starts DeviceHub through Windows, not through .NET. .NET then refuses
    // the exit code, and the service did not see the crash.
    [Fact]
    public void TheServiceSeesHowAProgramItStartedEnded()
    {
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        using var watched = new Watched(OpenProcess(0x101000, false, child.Id), child.Id);
        Assert.False(watched.Ended(out _));
        child.Kill();
        child.WaitForExit();
        Assert.True(watched.Ended(out var code));
        Assert.Equal(-1, code);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int id);

    [Fact]
    public void TheServiceAnswersOnlyDeviceHubFromItsOwnFolder()
    {
        var folder = @"C:\Program Files\DeviceHub";
        Assert.True(Callers.IsDeviceHub(@"C:\PROGRAM FILES\DeviceHub\DeviceHub.exe", folder));
        Assert.False(Callers.IsDeviceHub(@"C:\Users\me\DeviceHub\DeviceHub.exe", folder));
        Assert.False(Callers.IsDeviceHub(@"C:\Program Files\DeviceHub\other.exe", folder));
        Assert.False(Callers.IsDeviceHub("", folder));
        Assert.Equal("--minimized", Callers.Arguments(minimized: true));
        Assert.Equal("", Callers.Arguments(minimized: false));
    }
}

using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using DeviceHub.Core;
using DeviceHub.Modules.AsusTufGpu;
using DeviceHub.SystemHost;

namespace DeviceHub.Core.Tests;

// The admin helper gives the graphics card its fans back when the program that set
// them was killed and can no longer do it itself.
[Collection("SystemHost pipe")]
public sealed class FanGuardTests : IDisposable
{
    private readonly List<string> _log = [];
    private readonly Process _owner = Sleeper();
    private readonly FanGuard _guard;
    private int _autoStatus;
    private long _now = 1_000;

    public FanGuardTests() => _guard = new FanGuard(
        (index, name) =>
        {
            _log.Add("auto " + index + " " + name);
            return _autoStatus;
        },
        () => _now);

    public void Dispose() => Kill(_owner);

    private static Process Sleeper() => Process.Start(new ProcessStartInfo("ping.exe", "-n 120 127.0.0.1")
    {
        CreateNoWindow = true,
        UseShellExecute = false,
    })!;

    private static void Kill(Process process)
    {
        if (!process.HasExited)
            process.Kill();
        process.WaitForExit();
    }

    private int Manual(Process owner, int status = 0) => _guard.Write(false, 1, "RTX", owner.Id, () =>
    {
        _log.Add("write");
        return status;
    });

    private int Automatic(Process owner, int status = 0) => _guard.Write(true, 1, "RTX", owner.Id, () => status);

    [Fact]
    public void KilledOwnerGivesTheFansBackOnce()
    {
        Assert.False(_guard.Watching);
        Assert.Equal(0, Manual(_owner));
        Assert.True(_guard.Watching);
        _guard.Check();
        Assert.Equal(["write"], _log);

        Kill(_owner);
        _guard.Check();
        _guard.Check();
        Assert.Equal(["write", "auto 1 RTX"], _log);
    }

    [Fact]
    public void FansAlreadyAutomaticAreLeftAlone()
    {
        Manual(_owner);
        Automatic(_owner);
        Kill(_owner);
        _guard.Check();
        Assert.Equal(["write"], _log);
    }

    [Fact]
    public void FailedReleaseIsTriedAgain()
    {
        Manual(_owner);
        Automatic(_owner, status: -1);
        Kill(_owner);
        _autoStatus = -1;
        _guard.Check();
        _autoStatus = 0;
        _guard.Check();
        _guard.Check();
        Assert.Equal(["write", "auto 1 RTX", "auto 1 RTX"], _log);
    }

    [Fact]
    public void HungOwnerThatStopsRenewingLosesTheFans()
    {
        Manual(_owner);
        _now += FanGuard.RenewMs - 1;
        _guard.Check();
        Manual(_owner);
        _now += FanGuard.RenewMs - 1;
        _guard.Check();
        Assert.Equal(["write", "write"], _log);

        _now += 1;
        _guard.Check();
        Assert.Equal(["write", "write", "auto 1 RTX"], _log);
    }

    [Fact]
    public void RestartedDeviceHubKeepsItsFansWhenTheOldOneEnds()
    {
        var next = Sleeper();
        try
        {
            Manual(_owner);
            Manual(next);
            Kill(_owner);
            _guard.Check();
            Assert.Equal(["write", "write"], _log);
            Kill(next);
            _guard.Check();
            Assert.Equal(["write", "write", "auto 1 RTX"], _log);
        }
        finally
        {
            Kill(next);
        }
    }

    [Fact]
    public void RequestFromAProcessThatIsGoneIsNotWritten()
    {
        Kill(_owner);
        Assert.Equal(FanGuard.OwnerGone, Manual(_owner));
        Assert.Empty(_log);
    }

    [Theory]
    [InlineData(false, "gpu.fan.guard auto=False index=1 name=RTX", "write")]
    [InlineData(true, "write", "gpu.fan.guard auto=True index=1 name=RTX")]
    public async Task DirectWritesAreRegisteredWithTheHelper(bool auto, string first, string second)
    {
        var old = HostService.PipeName;
        HostService.PipeName = "DeviceHub.Test." + Guid.NewGuid().ToString("N");
        try
        {
            var log = new List<string>();
            await using var pipe = new NamedPipeServerStream(HostService.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var helper = Task.Run(async () =>
            {
                await pipe.WaitForConnectionAsync(stop.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                using var doc = JsonDocument.Parse((await reader.ReadLineAsync(stop.Token))!);
                var root = doc.RootElement;
                lock (log)
                    log.Add(root.GetProperty("call").GetString() + " auto=" + root.GetProperty("auto").GetBoolean()
                        + " index=" + root.GetProperty("index").GetInt32() + " name=" + root.GetProperty("name").GetString());
                await pipe.WriteAsync(Encoding.UTF8.GetBytes("{\"Ok\":true}\n"), stop.Token);
            });
            var result = FanHelper.Guarded(auto, 1, "RTX", () =>
            {
                lock (log)
                    log.Add("write");
                return 7;
            });
            try { await helper; } catch (OperationCanceledException) { }
            Assert.Equal(7, result);
            Assert.Equal([first, second], log);
        }
        finally
        {
            HostService.PipeName = old;
        }
    }
}

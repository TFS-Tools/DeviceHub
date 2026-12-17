using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using DeviceHub.Core;
using DeviceHub.ModuleSdk;
using DeviceHub.Modules.AsusTufGpu;
using DeviceHub.Modules.EvgaClc;

namespace DeviceHub.Core.Tests;

// What the GPU and cooler modules leave behind when something goes wrong or
// DeviceHub closes, and how they take the user's settings back.
public class FanSafetyTests
{
    private const string Curve = """{"settings":{"gpuFanMode":"curve","gpuFanCurve":[[40,30],[50,40],[60,50],[70,60],[80,70],[90,80]]}}""";
    private const string Silent = """{"settings":{"gpuZeroDb":true,"gpuFanMode":"static","gpuFanDuty":40}}""";
    private const string StaticOff = """{"settings":{"gpuFanMode":"static","gpuFanDuty":0}}""";
    private const string Cooling = """{"settings":{"pumpDuty":100,"fanMode":"curve","fanCurve":[[38,35],[42,38],[50,40],[55,55],[60,75],[70,100]]}}""";

    // ----- a simulated GPU

    private sealed class Gpu(string profile)
    {
        private readonly AsusTufGpuModule _module = new();
        private static readonly DeviceIdentity Identity = new() { Product = "ASUS TUF Gaming GeForce RTX 5080" };
        public int? Temp = 45;
        public bool Refuses;
        public string Fans = "auto";
        public int Writes;
        public string? State;

        public void Poll()
        {
            var ask = _module.Poll(new ModuleContext { Identity = Identity, OpaqueState = State });
            State = ask.OpaqueState;
            var answers = ask.Requests.Select(Answer).ToList();
            State = _module.Poll(new ModuleContext { Identity = Identity, OpaqueState = State, Exchanges = answers }).OpaqueState;
        }

        public bool Run(string action)
        {
            List<ProtocolExchange> exchanges = [];
            for (var round = 0; round < 4; round++)
            {
                var turn = _module.Apply(new ModuleContext
                {
                    Identity = Identity, OpaqueState = State, Action = action, ProfileJson = profile, Exchanges = exchanges,
                });
                State = turn.OpaqueState;
                if (turn.Requests.Count == 0)
                    return true;
                exchanges = turn.Requests.Select(Answer).ToList();
                if (exchanges.Any(item => !item.Success))
                    return false;
                if (turn.Done)
                    return true;
            }

            return false;
        }

        // Pretend the last readings are this old.
        public void Age(int milliseconds)
        {
            var state = System.Text.Json.Nodes.JsonNode.Parse(State!)!.AsObject();
            foreach (var key in state.Select(pair => pair.Key).Where(key => key.EndsWith("Ms", StringComparison.Ordinal)).ToList())
                state[key] = state[key]!.GetValue<long>() - milliseconds;
            State = state.ToJsonString();
        }

        private ProtocolExchange Answer(ProtocolRequest request)
        {
            if (request.HostCall == "cooler.set")
            {
                if (Refuses)
                    return new ProtocolExchange { Id = request.Id, Error = "refused" };
                using var args = JsonDocument.Parse(request.Buffer);
                // Measured on the card: a fixed 0% becomes 30%. Only automatic mode stops the fans.
                var levels = args.RootElement.TryGetProperty("levels", out var list) ? list.EnumerateArray().Select(item => Math.Max(30, item.GetInt32())).ToArray() : [];
                Fans = args.RootElement.GetProperty("auto").GetBoolean() ? "auto" : string.Join(",", levels.Distinct());
                if (Fans != "auto")
                    Assert.Equal(2, levels.Length);
                Writes++;
                return Good(request, "{\"applied\":true}");
            }

            if (request.HostCall == "thermal.get")
                return Good(request, Temp is int temp ? $$"""{"sensors":[{"current":{{temp}},"max":88}]}""" : """{"sensors":[]}""");
            return Good(request, "{\"rpm\":0}");
        }

        private static ProtocolExchange Good(ProtocolRequest request, string json) =>
            new() { Id = request.Id, Success = true, Response = Encoding.UTF8.GetBytes(json) };
    }

    [Theory]
    [InlineData(Curve, "35")]
    [InlineData(Silent, "auto")]
    [InlineData(StaticOff, "auto")]
    [InlineData("""{"settings":{"gpuFanMode":"static","gpuFanDuty":42}}""", "42")]
    public void GpuTakesTheStoredSettingsAtStartInEveryMode(string profile, string duty)
    {
        var gpu = new Gpu(profile);
        gpu.Poll();
        Assert.True(gpu.Run("hold"));
        Assert.Equal(duty, gpu.Fans);
        gpu.Poll();
        gpu.Run("hold");
        Assert.Equal(1, gpu.Writes);
    }

    [Theory]
    [InlineData(Curve)]
    [InlineData("""{"settings":{"gpuFanMode":"static","gpuFanDuty":42}}""")]
    public void GpuFansAreAutomaticAfterClosing(string profile)
    {
        var gpu = new Gpu(profile);
        gpu.Poll();
        gpu.Run("hold");
        Assert.NotEqual("auto", gpu.Fans);
        Assert.True(gpu.Run("release"));
        Assert.Equal("auto", gpu.Fans);
        gpu.Run("hold");
        Assert.NotEqual("auto", gpu.Fans);
    }

    [Theory]
    [InlineData(Curve)]
    [InlineData(Silent)]
    [InlineData(StaticOff)]
    public void GpuFansRunFullAtTheCriticalTemperature(string profile)
    {
        var gpu = new Gpu(profile) { Temp = TufGpuFacts.CriticalC };
        gpu.Poll();
        gpu.Run("hold");
        Assert.Equal("100", gpu.Fans);
        gpu.Temp = TufGpuFacts.CriticalC - 1;
        gpu.Poll();
        gpu.Run("hold");
        Assert.Equal("100", gpu.Fans);
        gpu.Temp = 65;
        gpu.Poll();
        gpu.Run("hold");
        Assert.NotEqual("100", gpu.Fans);
    }

    [Theory]
    [InlineData(Silent)]
    [InlineData(StaticOff)]
    public void GpuFanlessModeEndsWhenHotAndComesBackWhenCool(string profile)
    {
        var gpu = new Gpu(profile);
        gpu.Poll();
        gpu.Run("hold");
        Assert.Equal("auto", gpu.Fans);
        foreach (var (temp, fans) in new[] { (70, "30"), (66, "30"), (55, "auto") })
        {
            gpu.Temp = temp;
            gpu.Poll();
            gpu.Run("hold");
            Assert.Equal(fans, gpu.Fans);
        }
    }

    [Fact]
    public void GpuWithoutAFreshTemperatureGoesBackToAutomatic()
    {
        var gpu = new Gpu(Curve);
        gpu.Run("hold");
        Assert.Equal("auto", gpu.Fans);
        gpu.Poll();
        gpu.Run("hold");
        Assert.Equal("35", gpu.Fans);
        gpu.Temp = null;
        gpu.Age(30_000);
        gpu.Poll();
        gpu.Run("hold");
        Assert.Equal("auto", gpu.Fans);
    }

    [Fact]
    public void GpuDutyCountsOnlyAfterItWasWritten()
    {
        var gpu = new Gpu(Curve) { Refuses = true };
        gpu.Poll();
        Assert.False(gpu.Run("hold"));
        gpu.Refuses = false;
        Assert.True(gpu.Run("hold"));
        Assert.Equal("35", gpu.Fans);
    }

    // The driver goes back to automatic on its own after sleep or a driver restart.
    [Fact]
    public void GpuDutyIsWrittenAgainAfterAWhile()
    {
        var gpu = new Gpu(Curve);
        gpu.Poll();
        gpu.Run("hold");
        gpu.Fans = "auto";
        gpu.Age(120_000);
        gpu.Poll();
        gpu.Run("hold");
        Assert.Equal("35", gpu.Fans);
    }

    [Fact]
    public void BothFanChannelsAreShownOnDetailsAndFans()
    {
        var module = new AsusTufGpuModule();
        Dictionary<string, string> Shown(string answer) => module.Poll(new ModuleContext
        {
            Exchanges = [new ProtocolExchange { Id = "tach.get", Success = true, Response = Encoding.UTF8.GetBytes(answer) }],
        }).Snapshot!.Values;

        var both = Shown("""{"rpm":1373,"count":2,"fans":[{"rpm":1373,"level":50},{"rpm":1379,"level":51}]}""");
        Assert.Equal("1373 rpm (50%)", both["fanRpm"]);
        Assert.Equal("1379 rpm (51%)", both["fanRpm2"]);
        var still = Shown("""{"rpm":0,"count":2,"fans":[{"rpm":0,"level":0},{"rpm":0,"level":0}]}""");
        Assert.Equal("0 rpm (0%)", still["fanRpm2"]);
        var one = Shown("""{"rpm":700}""");
        Assert.Equal("700 rpm", one["fanRpm"]);
        Assert.Equal("Not reported", one["fanRpm2"]);

        foreach (var id in new[] { "details", "fans" })
        {
            var fields = module.Catalog.Pages.Single(page => page.Id == id).Fields;
            Assert.Equal("Side fans", fields.Single(field => field.Key == "fanRpm").Label);
            Assert.Equal("Center fan", fields.Single(field => field.Key == "fanRpm2").Label);
        }
    }

    // ----- a simulated cooler

    private sealed class Cooler(string profile)
    {
        private readonly EvgaClcModule _module = new();
        private static readonly DeviceIdentity Identity = new() { Product = "EVGA CLC", VendorId = 0x2433, ProductId = 0xB200 };
        public byte[]? Fan;
        public byte[]? Pump;
        public int Writes;
        public string? State;

        public void Poll()
        {
            var ask = _module.Poll(new ModuleContext { Identity = Identity, OpaqueState = State });
            State = _module.Poll(new ModuleContext
            {
                Identity = Identity, OpaqueState = ask.OpaqueState, Exchanges = ask.Requests.Select(Answer).ToList(),
            }).OpaqueState;
        }

        public void Run(string action)
        {
            List<ProtocolExchange> exchanges = [];
            for (var round = 0; round < 4; round++)
            {
                var turn = _module.Apply(new ModuleContext
                {
                    Identity = Identity, OpaqueState = State, Action = action, ProfileJson = profile, Exchanges = exchanges,
                });
                State = turn.OpaqueState;
                if (turn.Requests.Count == 0)
                    return;
                exchanges = turn.Requests.Select(Answer).ToList();
                if (turn.Done)
                    return;
            }
        }

        public void PowerLoss()
        {
            Fan = Pump = null;
            var state = System.Text.Json.Nodes.JsonNode.Parse(State!)!.AsObject();
            foreach (var key in state.Select(pair => pair.Key).Where(key => key.EndsWith("Ms", StringComparison.Ordinal)).ToList())
                state[key] = state[key]!.GetValue<long>() - 60_000;
            State = state.ToJsonString();
        }

        private ProtocolExchange Answer(ProtocolRequest request)
        {
            if (request.Buffer[0] == AsetekProtocol.FanProfile)
                Fan = request.Buffer;
            if (request.Buffer[0] == AsetekProtocol.PumpPwm)
                Pump = request.Buffer;
            if (request.Buffer[0] != AsetekProtocol.Status)
                Writes++;
            return new ProtocolExchange { Id = request.Id, Success = true, Response = new byte[32] };
        }

        public int FanAt(int temp)
        {
            var duty = (int)Fan![8];
            for (var i = 0; i < 6; i++)
            {
                if (Fan[2 + i] <= temp)
                    duty = Fan[8 + i];
            }

            return duty;
        }
    }

    [Fact]
    public void CoolerTakesTheStoredSettingsAtStartAndAfterAPowerLoss()
    {
        var cooler = new Cooler(Cooling);
        cooler.Poll();
        cooler.Run("hold");
        Assert.Equal(35, cooler.FanAt(38));
        Assert.Equal(55, cooler.FanAt(55));
        Assert.Equal(AsetekProtocol.PumpCommand(100), cooler.Pump);
        var writes = cooler.Writes;
        cooler.Poll();
        cooler.Run("hold");
        Assert.Equal(writes, cooler.Writes);
        cooler.PowerLoss();
        cooler.Poll();
        cooler.Run("hold");
        Assert.NotNull(cooler.Fan);
        Assert.NotNull(cooler.Pump);
    }

    [Theory]
    [InlineData(Cooling)]
    [InlineData("""{"settings":{"fanMode":"static","fanDuty":20}}""")]
    [InlineData("""{"settings":{"fanMode":"curve","fanCurve":[[30,20],[35,25],[40,30],[45,35],[50,40],[55,45]]}}""")]
    [InlineData("""{"settings":{"fanMode":"curve","fanCurve":[[90,20]]}}""")]
    [InlineData("{}")]
    public void CoolerFansRunFullAtTheCriticalTemperature(string profile)
    {
        var cooler = new Cooler(profile);
        cooler.Run("apply");
        Assert.Equal(100, cooler.FanAt(AsetekProtocol.CriticalTemp));
        for (var i = 3; i < 8; i++)
            Assert.True(cooler.Fan![i] > cooler.Fan[i - 1], "fan profile temperatures must increase");
    }

    // The cooler keeps running what was sent last, so it gets its standard curve.
    [Fact]
    public void CoolerRunsItsStandardCurveAfterClosing()
    {
        var cooler = new Cooler("""{"settings":{"pumpDuty":50,"fanMode":"static","fanDuty":20}}""");
        cooler.Poll();
        cooler.Run("hold");
        Assert.Equal(20, cooler.FanAt(50));
        cooler.Run("release");
        Assert.Equal(40, cooler.FanAt(50));
        Assert.Equal(AsetekProtocol.PumpCommand(60), cooler.Pump);
        cooler.Run("hold");
        Assert.Equal(20, cooler.FanAt(50));
    }

    // ----- connections to the helpers

    [Fact]
    public async Task OneMissedConnectionDoesNotDisableTheElevatedHelper()
    {
        var old = HostService.PipeName;
        HostService.PipeName = "DeviceHub.Test." + Guid.NewGuid().ToString("N");
        try
        {
            Assert.False(HostService.TrySendWheel(120, false));
            var answered = Task.Run(AnswerOnce);
            await Task.Delay(1100);
            var clock = Stopwatch.StartNew();
            Assert.True(HostService.Invoke("ping").Ok);
            Assert.True(clock.ElapsedMilliseconds < 2000, "took " + clock.ElapsedMilliseconds + " ms");
            await answered;
        }
        finally
        {
            HostService.PipeName = old;
        }
    }

    [Fact]
    public async Task ABusyHelperIsWaitedFor()
    {
        var old = HostService.PipeName;
        HostService.PipeName = "DeviceHub.Test." + Guid.NewGuid().ToString("N");
        try
        {
            var answered = Task.Run(async () =>
            {
                await Task.Delay(900);
                await AnswerOnce();
            });
            Assert.True(HostService.Invoke("ping").Ok);
            await answered;
        }
        finally
        {
            HostService.PipeName = old;
        }
    }

    private static async Task AnswerOnce()
    {
        await using var pipe = new NamedPipeServerStream(HostService.PipeName, PipeDirection.InOut, 1);
        using var limit = new CancellationTokenSource(15000);
        await pipe.WaitForConnectionAsync(limit.Token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
        await reader.ReadLineAsync(limit.Token);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes("{\"Ok\":true,\"Body\":\"pong\"}\n"));
        await pipe.FlushAsync();
        pipe.WaitForPipeDrain();
    }

    [Fact]
    public async Task AHungCoolerHostIsReplaced()
    {
        var folder = Directory.CreateTempSubdirectory("devicehub-test").FullName;
        var first = Path.Combine(folder, "started");
        var host = Path.Combine(folder, "host.cmd");
        // The first process answers OPEN and then hangs, the second one works.
        File.WriteAllText(host, string.Join("\r\n",
            "@echo off",
            "set /p line=",
            "echo OK",
            "set /p line=",
            $"if not exist \"{first}\" (echo x> \"{first}\" & ping -n 30 127.0.0.1 >nul)",
            "echo DATA 0102",
            "set /p line="));
        using var session = new UsbXpressSession(0xFFFF, 0xFFFF) { HostPath = host };
        Assert.True(session.TryOpen(), session.OpenError);
        var request = new ProtocolRequest { Kind = ReportKind.UsbBulk, Buffer = [0x14, 0, 0, 0], TimeoutMs = 500 };
        var hung = Task.Run(() => session.Transact(request));
        Assert.Same(hung, await Task.WhenAny(hung, Task.Delay(8000)));
        Assert.False((await hung).Ok);
        Assert.Equal(new byte[] { 1, 2 }, session.Transact(request).Response);
    }
}

using System.Text;
using System.Text.Json;
using DeviceHub.Modules.AsusTufGpu;

namespace DeviceHub.Core.Tests;

public sealed class GpuLightTests
{
    // Behaves like the chip on the card: a pointer, then one value at that place. What was
    // written to the effect registers shows only after "apply".
    private sealed class Chip : ILightBus
    {
        public readonly Dictionary<int, byte> Registers = [];
        public readonly List<(int Register, byte Value)> Written = [];
        public bool Signature = true;
        public bool Dead;
        public int Deaf;
        private int _pointer;

        public Chip(string name = "AUMA0-E6K5-1107", byte leds = 4)
        {
            var text = Encoding.ASCII.GetBytes(name);
            for (var i = 0; i < 16; i++)
                Registers[0x1000 + i] = i < text.Length ? text[i] : (byte)0;
            Registers[0x1C03] = leds;
            Registers[0x8021] = 5;
        }

        public bool Read(byte command, byte[] data)
        {
            if (Dead)
                return false;
            data[0] = command is >= 0xA0 and < 0xB0 ? (byte)(Signature ? command - 0xA0 : 0xFF) : Registers.GetValueOrDefault(_pointer);
            return true;
        }

        public bool Write(byte command, byte[] data)
        {
            if (Dead)
                return false;
            if (command == 0x00)
                _pointer = data[0] << 8 | data[1];
            else
            {
                Assert.Equal(0x01, command);
                Written.Add((_pointer, data[0]));
                if (Deaf > 0)
                    Deaf--;
                else
                    Registers[_pointer] = data[0];
            }

            return true;
        }
    }

    private static readonly LightState Rainbow = new(0, 5, 0, 0, string.Concat(Enumerable.Repeat("000000", 4)));
    private static readonly LightState Orange = new(0, 1, 0, 0, string.Concat(Enumerable.Repeat("FF8001", 4)));

    [Fact]
    public void ReadsTheLightWithoutChangingIt()
    {
        var chip = new Chip();
        var reply = new LightChip(chip).Read();
        Assert.Equal("", reply.Problem);
        Assert.Equal(4, reply.Leds);
        Assert.Equal(Rainbow, reply.Light);
        Assert.Empty(chip.Written);
    }

    [Fact]
    public void SetsColorsInTheOrderOfTheChipAndNeverSaves()
    {
        var chip = new Chip();
        var reply = new LightChip(chip).Set(Orange);
        Assert.Equal(Orange, reply.Light);
        // Red, blue, green.
        Assert.Equal(new byte[] { 0xFF, 0x01, 0x80 }, Enumerable.Range(0x8160, 3).Select(at => chip.Registers[at]));
        Assert.Equal((0x80A0, (byte)1), chip.Written[^1]);
        Assert.All(chip.Written, item => Assert.True(
            item.Register is >= 0x8160 and < 0x8160 + 12 or >= 0x8020 and <= 0x8023 || item == (0x80A0, (byte)1), item.ToString()));
    }

    [Fact]
    public void AnUnknownChipIsNeverWritten()
    {
        foreach (var chip in new[] { new Chip("AUMA0-E6K5-9999"), new Chip(leds: 0), new Chip(leds: 200), new Chip { Signature = false }, new Chip { Dead = true } })
        {
            var light = new LightChip(chip);
            Assert.Null(light.Read().Light);
            Assert.NotEqual("", light.Read().Problem);
            Assert.Null(light.Set(Orange).Light);
            Assert.Empty(chip.Written);
        }
    }

    [Fact]
    public void AChipThatStopsAnsweringIsNotWrittenBlindly()
    {
        var chip = new Chip();
        var light = new LightChip(chip);
        Assert.NotNull(light.Read().Light);
        chip.Signature = false;
        Assert.Null(light.Set(Orange).Light);
        Assert.Empty(chip.Written);
    }

    [Fact]
    public void ALostWriteIsRepeatedOnce()
    {
        var chip = new Chip { Deaf = 1 };
        Assert.Equal(Orange, new LightChip(chip).Set(Orange).Light);
        Assert.Equal(Rainbow with { }, new LightChip(new Chip { Deaf = 1000 }).Set(Orange).Light);
    }

    [Fact]
    public void RefusesValuesTheChipDoesNotKnow()
    {
        var chip = new Chip();
        var light = new LightChip(chip);
        foreach (var bad in new[] { Orange with { Effect = 99 }, Orange with { Direction = 2 }, Orange with { Direct = 5 }, Orange with { Speed = 300 }, Orange with { Colors = "FF" }, Orange with { Colors = new string('X', 24) } })
            Assert.NotEqual("", light.Set(bad).Problem);
        Assert.Empty(chip.Written);
    }

    // The module and the chip together, as DeviceHub runs them.
    private sealed class Bench
    {
        public readonly Chip Chip = new();
        public readonly AsusTufGpuModule Module = new();
        public readonly List<string> Calls = [];
        public string State = "";
        public string Profile = "{}";
        public Dictionary<string, string> Values = [];
        private LightChip? _light;

        public void Poll() => Run(context => Module.Poll(context), "");
        public void Hold(string action = "hold") => Run(context => Module.Apply(context), action);

        public void Light(object settings) => Profile = JsonSerializer.Serialize(new { settings });

        private void Run(Func<ModuleContext, ModuleTurn> step, string action)
        {
            var context = new ModuleContext { Action = action, ProfileJson = Profile, OpaqueState = State };
            for (var round = 0; round < 12; round++)
            {
                var turn = step(context);
                Assert.False(turn.Failed);
                context.OpaqueState = State = turn.OpaqueState!;
                foreach (var pair in turn.Snapshot!.Values)
                    Values[pair.Key] = pair.Value;
                foreach (var request in turn.Requests)
                {
                    Assert.True(new GpuDriver().Allows(request), request.HostCall);
                    Calls.Add(request.HostCall);
                    context.Exchanges.Add(new ProtocolExchange { Id = request.Id, Success = true, Response = Encoding.UTF8.GetBytes(Answer(request)) });
                }

                if (turn.Done || turn.Requests.Count == 0)
                    return;
            }

            Assert.Fail("did not finish: " + string.Join(", ", Calls));
        }

        private string Answer(ProtocolRequest request) => request.HostCall switch
        {
            "thermal.get" => """{"sensors":[{"current":45}]}""",
            "light.get" or "light.set" => LightCalls.Answer(_light ??= new LightChip(Chip), request.HostCall, request.Buffer),
            _ => "{}",
        };

        public int Count(string call) => Calls.Count(item => item == call);
    }

    [Fact]
    public void KeepCurrentLeavesTheLightAlone()
    {
        var bench = new Bench();
        bench.Poll();
        bench.Hold();
        bench.Poll();
        bench.Hold("release");
        Assert.Equal(1, bench.Count("light.get"));
        Assert.Equal(0, bench.Count("light.set"));
        Assert.Equal("true", bench.Values["gpuLightReady"]);
        Assert.Contains("Rainbow", bench.Values["gpuLightStatus"]);
    }

    [Fact]
    public void TheChosenLightIsSetOnceAndKeepCurrentPutsTheOldOneBack()
    {
        var bench = new Bench();
        bench.Poll();
        bench.Light(new { gpuLight = "Static", gpuLightR = 255, gpuLightG = 128, gpuLightB = 1 });
        bench.Hold();
        bench.Hold();
        Assert.Equal(1, bench.Count("light.set"));
        Assert.Equal(Orange, new LightChip(bench.Chip).Read().Light);

        bench.Light(new { gpuLight = "Breathing", gpuLightR = 255, gpuLightG = 128, gpuLightB = 1, gpuLightSpeed = "Slowest" });
        bench.Hold();
        Assert.Equal(Orange with { Effect = 2, Speed = 4 }, new LightChip(bench.Chip).Read().Light);

        bench.Light(new { gpuLight = "Keep current" });
        bench.Hold();
        bench.Hold();
        Assert.Equal(3, bench.Count("light.set"));
        Assert.Equal(Rainbow, new LightChip(bench.Chip).Read().Light);
    }

    [Fact]
    public void ClosingDeviceHubGivesTheFansBackButKeepsTheLight()
    {
        var bench = new Bench();
        bench.Poll();
        bench.Light(new { gpuLight = "Rainbow", gpuLightSpeed = "Fast", gpuLightDirection = "Reverse" });
        bench.Hold();
        bench.Hold("release");
        Assert.Equal(1, bench.Count("light.set"));
        Assert.Equal((5, 1, 1), (bench.Chip.Registers[0x8021], bench.Chip.Registers[0x8022], bench.Chip.Registers[0x8023]));
        Assert.Equal("cooler.set", bench.Calls[^1]);
    }

    // A failed request would end the round and with it the fan control.
    [Fact]
    public void ADeadLightChipNeverStopsTheFans()
    {
        var bench = new Bench { Chip = { Dead = true } };
        bench.Poll();
        bench.Light(new { gpuLight = "Static" });
        bench.Hold();
        Assert.Equal(1, bench.Count("cooler.set"));
        Assert.Equal(0, bench.Count("light.set"));
        Assert.False(bench.Values.ContainsKey("gpuLightReady"));

        bench = new Bench();
        bench.Poll();
        bench.Chip.Dead = true;
        bench.Light(new { gpuLight = "Static" });
        bench.Hold();
        bench.Hold();
        bench.Hold();
        Assert.Equal("cooler.set", bench.Calls.First(call => call.EndsWith(".set")));
        Assert.Equal(1, bench.Count("light.set"));
        Assert.Contains("answer", bench.Values["gpuLightStatus"]);
    }

    [Fact]
    public void ACardThatIgnoresTheLightIsNotAskedEverySecond()
    {
        var bench = new Bench { Chip = { Deaf = 1000 } };
        bench.Poll();
        bench.Light(new { gpuLight = "Static" });
        for (var i = 0; i < 5; i++)
            bench.Hold();
        Assert.Equal(1, bench.Count("light.set"));
        Assert.Contains("did not take", bench.Values["gpuLightStatus"]);
    }

    [Fact]
    public void ThePageFollowsTheEffectInTheProfile()
    {
        var values = new Dictionary<string, string>();
        new GpuSurface().ApplyProfileContext(values, new Dictionary<string, string> { ["gpuLight"] = "Static" }, new Dictionary<string, bool>());
        Assert.Empty(new GpuSurface().SettingBlockedBy("gpuLightR", values));
        Assert.Equal(["Static"], new GpuSurface().SettingBlockedBy("gpuLightSpeed", values));
    }

    [Fact]
    public void ThePageOffersOnlyWhatTheEffectUses()
    {
        var page = new AsusTufGpuModule().Catalog.Pages.Single(item => item.Id == "lighting");
        Assert.Equal("gpuLightReady", page.NeedsValue);
        Assert.Equal(["Keep current", "Off", "Static", "Breathing", "Flashing", "Color cycle", "Rainbow"], page.Fields.Single(item => item.Key == "gpuLight").Choices);
        Assert.Equal(["Slowest", "Slow", "Normal", "Fast", "Fastest"], page.Fields.Single(item => item.Key == "gpuLightSpeed").Choices);

        string Open(string effect) => string.Join(" ", page.Fields.Where(item => item.Kind != "telemetry")
            .Where(item => new GpuSurface().SettingBlockedBy(item.Key, new Dictionary<string, string> { ["gpuLight"] = effect }).Count == 0)
            .Select(item => item.Key["gpuLight".Length..]));
        Assert.Equal("", Open("Keep current").Trim());
        Assert.Equal("", Open("Off").Trim());
        Assert.Equal("R G B", Open("Static").Trim());
        Assert.Equal("R G B Speed", Open("Breathing").Trim());
        Assert.Equal("Speed", Open("Color cycle").Trim());
        Assert.Equal("Speed Direction", Open("Rainbow").Trim());
        Assert.Empty(new GpuSurface().SettingBlockedBy("gpuFanDuty", new Dictionary<string, string>()));
    }
}

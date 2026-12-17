using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceHub.Core;
using DeviceHub.ModuleSdk;
using DeviceHub.Modules.G604;

namespace DeviceHub.Core.Tests;

// The whole way from a fresh start to a mouse that DeviceHub plays, against a
// simulated G604 that answers like the real one behind its Lightspeed receiver.
public class MouseTakeoverTests
{
    private const string Software = """{"settings":{"storage":"software"}}""";

    // Feature indexes as read from the real mouse.
    private sealed class SimulatedMouse
    {
        private static readonly Dictionary<int, byte> Index = new()
        {
            [0x0001] = 1, [0x0003] = 2, [0x0005] = 3, [0x1D4B] = 4, [0x1000] = 6,
            [0x8100] = 9, [0x8110] = 10, [0x8060] = 11, [0x2201] = 12, [0x2121] = 29,
        };
        private const string Name = "G604 Wireless Gaming Mouse";

        public byte Mode = 1;
        public bool Spying;
        public byte[] Map = G604Controls.NativeMap();
        public byte Wheel;
        public bool HidesItsMode;
        public int LoseEvery;
        public bool Off;
        public int Sent;
        public readonly List<byte[]> Events = [];

        public bool PlayedByDeviceHub =>
            Mode == 2 && Spying && Wheel == 1 && Map.SequenceEqual(G604Controls.DivertMap());

        public bool PlaysAlone =>
            Mode == 1 && !Spying && Wheel == 0 && Map.SequenceEqual(G604Controls.NativeMap());

        public void Restart(bool announced)
        {
            Reset(1);
            if (announced)
                Events.Add([0x11, 0x01, 4, 0x00, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        }

        private void Reset(byte mode)
        {
            Mode = mode;
            Spying = false;
            Map = G604Controls.NativeMap();
            Wheel = 0;
        }

        public ProtocolExchange Answer(ProtocolRequest request)
        {
            Sent++;
            if (Off || (LoseEvery > 0 && Sent % LoseEvery == 0))
                return new ProtocolExchange { Id = request.Id, Error = "no answer" };
            var sent = request.Buffer;
            var reply = new byte[20];
            sent.AsSpan(0, 4).CopyTo(reply);
            var data = reply.AsSpan(4);
            var feature = sent[2] == 0 ? 0 : Index.First(item => item.Value == sent[2]).Key;
            switch (feature, sent[3] >> 4)
            {
                case (0x0000, 0):
                    data[0] = Index.GetValueOrDefault((sent[4] << 8) | sent[5]);
                    break;
                case (0x0000, 1):
                    data[0] = 4;
                    data[1] = 2;
                    break;
                case (0x0001, 0):
                    data[0] = 33;
                    break;
                case (0x0001, 1):
                    var id = Index.FirstOrDefault(item => item.Value == sent[4]).Key;
                    data[0] = (byte)(id >> 8);
                    data[1] = (byte)id;
                    break;
                case (0x0005, 0):
                    data[0] = (byte)Name.Length;
                    break;
                case (0x0005, 1):
                    var rest = System.Text.Encoding.ASCII.GetBytes(Name[Math.Min(sent[4], Name.Length)..]);
                    rest.AsSpan(0, Math.Min(16, rest.Length)).CopyTo(data);
                    break;
                case (0x1000, 0):
                    data[0] = 80;
                    break;
                case (0x8100, 0):
                    new byte[] { 1, 3, 1, 5, 1, 13, 16, 0, 255, 0 }.CopyTo(data);
                    break;
                case (0x8100, 1):
                    if (!HidesItsMode && Mode != sent[4])
                        Reset(sent[4]);
                    break;
                case (0x8100, 2) when HidesItsMode:
                    return new ProtocolExchange { Id = request.Id, Error = "no answer" };
                case (0x8100, 2):
                    data[0] = Mode;
                    break;
                case (0x8110, 1):
                    Spying = true;
                    break;
                case (0x8110, 2):
                    Spying = false;
                    break;
                case (0x8110, 4):
                    Map = sent[4..20];
                    break;
                case (0x2121, 2):
                    Wheel = sent[4];
                    break;
            }

            if (feature == 0x8110 && sent[3] >> 4 is 3 or 4)
                Map.CopyTo(data);
            if (feature == 0x2121)
                data[0] = Wheel;
            if (feature == 0x8060)
                data[0] = 1;
            return new ProtocolExchange { Id = request.Id, Success = true, Response = reply };
        }
    }

    // Does what the hub does with a mouse on each poll.
    private sealed class Hub(SimulatedMouse mouse)
    {
        private readonly G604Module _module = new();
        public DeviceSnapshot Snapshot = new();
        public string? State;

        public void Poll()
        {
            var context = Context();
            for (var round = 0; round < MousePace.Rounds(Snapshot); round++)
            {
                var turn = _module.Poll(context);
                Snapshot = turn.Snapshot!;
                State = turn.OpaqueState;
                if (turn.Requests.Count == 0)
                    return;
                context = Context(turn.Requests.Select(mouse.Answer));
            }

            context.PauseRequests = true;
            var last = _module.Poll(context);
            Snapshot = last.Snapshot!;
            State = last.OpaqueState;
        }

        private ModuleContext Context(IEnumerable<ProtocolExchange>? exchanges = null)
        {
            var answers = exchanges?.ToList() ?? [];
            var events = mouse.Events.ToList();
            mouse.Events.Clear();
            return new ModuleContext
            {
                Identity = new DeviceIdentity { ProductId = 0xC539, Product = "USB Receiver" },
                ProfileJson = Software,
                OpaqueState = State,
                Exchanges = answers,
                Unsolicited = events,
            };
        }

        public string Mode => Snapshot.Values.GetValueOrDefault("onboardMode", "");

        public string Value(string key) => JsonNode.Parse(State!)![key]!.ToString();

        public void SkipTheWaitForTheNextCheck()
        {
            var node = JsonNode.Parse(State!)!;
            node["verifyAt"] = 0;
            State = node.ToJsonString();
        }
    }

    [Fact]
    public void TheFirstPollTakesOverButtonsAndWheel()
    {
        var mouse = new SimulatedMouse();
        var hub = new Hub(mouse);
        hub.Poll();
        Assert.True(mouse.PlayedByDeviceHub);
        Assert.Equal("host", hub.Mode);
        Assert.Equal("10", hub.Snapshot.Values["spyIndex"]);
        Assert.Equal("29", hub.Snapshot.Values["wheelFeature"]);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(11)]
    public void LostRepliesOnlyDelayTheTakeover(int loseEvery)
    {
        var mouse = new SimulatedMouse { LoseEvery = loseEvery };
        var hub = new Hub(mouse);
        for (var poll = 0; poll < 4; poll++)
            hub.Poll();
        Assert.True(mouse.PlayedByDeviceHub);
        Assert.Equal("host", hub.Mode);
    }

    [Fact]
    public void AMouseThatIsOffShowsNoModeAndIsTakenOverWhenItReturns()
    {
        var mouse = new SimulatedMouse();
        var hub = new Hub(mouse);
        hub.Poll();
        Assert.Equal("yes", hub.Snapshot.Values["settled"]);
        mouse.Off = true;
        hub.SkipTheWaitForTheNextCheck();
        hub.Poll();
        hub.Poll();
        Assert.Equal("", hub.Mode);
        Assert.Equal("no", hub.Snapshot.Values["settled"]);

        mouse.Off = false;
        mouse.Restart(announced: true);
        hub.Poll();
        Assert.True(mouse.PlayedByDeviceHub);
    }

    [Fact]
    public void ARestartedMouseIsTakenOverWhileTheMemoryIsStillRead()
    {
        var mouse = new SimulatedMouse();
        var hub = new Hub(mouse);
        for (var poll = 0; poll < 20 && !mouse.PlayedByDeviceHub; poll++)
            hub.Poll();
        hub.Poll();
        Assert.Equal("False", hub.Value("dumpComplete"), ignoreCase: true);

        mouse.Restart(announced: true);
        hub.Poll();
        Assert.True(mouse.PlayedByDeviceHub);
        Assert.Equal("host", hub.Mode);
    }

    [Fact]
    public void ARestartWithoutAnEventIsFoundByTheNextCheck()
    {
        var mouse = new SimulatedMouse();
        var hub = new Hub(mouse);
        for (var poll = 0; poll < 20 && !mouse.PlayedByDeviceHub; poll++)
            hub.Poll();

        mouse.Restart(announced: false);
        hub.SkipTheWaitForTheNextCheck();
        hub.Poll();
        hub.Poll();
        Assert.True(mouse.PlayedByDeviceHub);
    }

    [Fact]
    public void SoftwareModeIsNeverShownWithoutTheMouseSayingSo()
    {
        var mouse = new SimulatedMouse { HidesItsMode = true };
        var hub = new Hub(mouse);
        for (var poll = 0; poll < 25; poll++)
        {
            hub.Poll();
            Assert.NotEqual("host", hub.Mode);
        }
    }

    [Fact]
    public async Task ClosingLeavesTheMouseInOnboardMode()
    {
        var mouse = new SimulatedMouse();
        var hub = new Hub(mouse);
        for (var poll = 0; poll < 20 && !mouse.PlayedByDeviceHub; poll++)
            hub.Poll();
        Assert.True(mouse.PlayedByDeviceHub);

        var module = new G604Module();
        var rounds = 0;
        var confirmed = await HandBack.RunAsync(
            exchanges =>
            {
                var turn = module.Apply(new ModuleContext
                {
                    Identity = new DeviceIdentity { ProductId = 0xC539, Product = "USB Receiver" },
                    Action = "listener-stop",
                    OpaqueState = hub.State,
                    Exchanges = exchanges,
                });
                hub.State = turn.OpaqueState;
                return Task.FromResult<ModuleTurn?>(turn);
            },
            requests =>
            {
                rounds++;
                return Task.FromResult(requests.Select(mouse.Answer).ToList());
            });
        Assert.True(confirmed);
        Assert.True(mouse.PlaysAlone);
        Assert.InRange(rounds, 1, 3);
    }
}

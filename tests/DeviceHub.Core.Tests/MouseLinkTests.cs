using System.Text.Json;
using DeviceHub.Core;
using DeviceHub.ModuleSdk;
using DeviceHub.Modules.G604;

namespace DeviceHub.Core.Tests;

// The G604 receiver drops and delays replies. These tests pin what DeviceHub may
// conclude from a late reply, an error reply, or no reply.
public class MouseLinkTests
{
    private const byte Spy = 10;
    private static readonly DeviceIdentity Mouse = new() { ProductId = 0x4085, Product = "G604" };

    private static string Json(ModuleTurn turn, string key)
    {
        using var doc = JsonDocument.Parse(turn.OpaqueState!);
        return doc.RootElement.GetProperty(key).ToString();
    }

    private static ProtocolExchange Failed(string id, byte[]? response = null) =>
        new() { Id = id, Success = false, Response = response ?? [], Error = "failed" };

    private static byte[] Rejection(byte feature, byte function, byte code) =>
        [0x11, 0xFF, 0xFF, feature, (byte)((function << 4) | 0x08), code, 0, 0];

    // ----- item 1: replies belong to one request

    [Fact]
    public void ReplyWithAnotherSoftwareIdIsNotAnAnswer()
    {
        byte[] request = [0x11, 0x01, 0x02, 0x15, 0x05, 0, 0, 0];
        Assert.True(VendorHidSession.IsHidppReply(request, [0x11, 0x01, 0x02, 0x15, 0x22, 0x01, 0, 0]));
        Assert.False(VendorHidSession.IsHidppReply(request, [0x11, 0x01, 0x02, 0x14, 0x22, 0x01, 0, 0]));
    }

    [Fact]
    public void ErrorForAnotherRequestIsNotAnAnswer()
    {
        byte[] request = [0x11, 0x01, 0x02, 0x15, 0x05, 0, 0, 0];
        Assert.True(VendorHidSession.IsHidppReply(request, [0x11, 0x01, 0xFF, 0x02, 0x15, 0x02, 0, 0]));
        Assert.False(VendorHidSession.IsHidppReply(request, [0x11, 0x01, 0xFF, 0x02, 0x14, 0x02, 0, 0]));
        Assert.False(VendorHidSession.IsHidppReply(request, [0x11, 0x01, 0xFF, 0x02, 0x25, 0x02, 0, 0]));
    }

    [Fact]
    public void FeatureWalkStaysAlignedAfterALateReply()
    {
        var queue = new Queue<byte[]>();
        var found = new List<int>();
        var id = 0;
        var late = true;
        for (var index = 1; index <= 6;)
        {
            var sent = Hidpp.Request("feature-id", 1, 2, 1, [(byte)index], "feature id").Buffer;
            id = VendorHidSession.NextSoftwareId(id);
            VendorHidSession.StampSoftwareId(sent, id);
            queue.Enqueue([0x11, 0x01, 0x02, sent[3], 0x20, (byte)index, 0, 0]);
            if (index == 3 && late)
            {
                late = false;
                continue;
            }

            byte[] reply;
            do reply = queue.Dequeue();
            while (!VendorHidSession.IsHidppReply(sent, reply));
            found.Add(reply[5]);
            index++;
        }

        Assert.Equal([1, 2, 3, 4, 5, 6], found);
    }

    [Fact]
    public void SoftwareIdNeverLooksLikeAnEvent()
    {
        var id = 0;
        var seen = new HashSet<int>();
        for (var i = 0; i < 40; i++)
        {
            id = VendorHidSession.NextSoftwareId(id);
            Assert.InRange(id, 1, 15);
            seen.Add(id);
        }

        Assert.Equal(15, seen.Count);
    }

    [Fact]
    public void OnlyFeatureRequestsAreStamped()
    {
        byte[] register = [0x10, 0xFF, 0x81, 0x02, 0, 0, 0];
        VendorHidSession.StampSoftwareId(register, 5);
        Assert.Equal(0x02, register[3]);
        byte[] feature = [0x11, 0x01, 0x0B, 0x28, 1];
        VendorHidSession.StampSoftwareId(feature, 5);
        Assert.Equal(0x25, feature[3]);
    }

    [Fact]
    public void LateRepliesAreDroppedButEventsAreKept()
    {
        Assert.True(VendorHidSession.IsLateReply([0x11, 0x01, 0x02, 0x18, 0, 0]));
        Assert.True(VendorHidSession.IsLateReply([0x11, 0x01, 0xFF, 0x02, 0x18, 5]));
        Assert.False(VendorHidSession.IsLateReply([0x11, 0x01, Spy, 0x00, 0x04, 0x00]));
        Assert.False(VendorHidSession.IsLateReply([0x10, 0x01, 0x41, 0x0C, 0x52, 0x85, 0x40]));
    }

    // ----- item 4: an error reply is an answer, not a lost link

    [Fact]
    public void RejectedRateIsNotAskedAgainRightAway()
    {
        var module = new G604Module();
        const string opaque = """{"phase":"poll","identityConfirmed":true,"wheelSettled":true,"wheelWanted":1,"lastWantedRate":1,"features":{"32864":5},"reportRateMs":"8"}""";
        ModuleContext Context(int wanted, string state, params ProtocolExchange[] exchanges) =>
            new() { Identity = Mouse, HostReportRateMs = wanted, OpaqueState = state, Exchanges = [.. exchanges] };

        var rejected = module.Poll(Context(1, opaque, Failed("rate", Rejection(5, 2, 2))));
        Assert.DoesNotContain(rejected.Requests, request => request.Id == "rate");
        Assert.Contains(rejected.DebugLines, line => line.Contains("error on rate code 2", StringComparison.Ordinal));

        var other = module.Poll(Context(2, rejected.OpaqueState!));
        Assert.Contains(other.Requests, request => request.Id == "rate" && request.Buffer[4] == 2);
    }

    [Fact]
    public void RejectionsDoNotRestartTheListener()
    {
        var turn = new G604Module().Poll(new ModuleContext
        {
            Identity = Mouse,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"32864":5}}""",
            Exchanges = [Failed("rate", Rejection(5, 2, 2)), Failed("firmware", Rejection(3, 2, 7)), Failed("rate", Rejection(5, 2, 2))],
        });
        Assert.Equal("poll", Json(turn, "phase"));
    }

    [Theory]
    [InlineData(0xFF, 6)] // the mouse does not know that feature index: walk again
    [InlineData(0x8F, 9)] // the receiver answers for a mouse it cannot reach
    public void StaleIndexAndLostLinkStillReconnect(byte kind, byte code)
    {
        var reply = Rejection(5, 2, code);
        reply[2] = kind;
        var turn = new G604Module().Poll(new ModuleContext
        {
            Identity = Mouse,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"features":{"32864":5}}""",
            Exchanges = [Failed("rate", reply), Failed("rate-now", reply), Failed("rate", reply)],
        });
        Assert.Equal("ping", Json(turn, "phase"));
    }

    // ----- item 5: the shown rate is what the mouse has now

    [Theory]
    [InlineData("onboard-mode-set", 2)]
    [InlineData("onboard-mode-set", 1)]
    [InlineData("onboard-mode", 1)]
    public void ModeChangeForgetsTheReportRate(string id, byte mode)
    {
        var before = mode == 1 ? 2 : 1;
        var turn = new G604Module().Poll(new ModuleContext
        {
            Identity = Mouse,
            PauseRequests = true,
            OpaqueState = "{\"phase\":\"poll\",\"identityConfirmed\":true,\"onboardMode\":" + before + ",\"rateReads\":3,\"features\":{\"33024\":9,\"32864\":5},\"reportRateMs\":\"2\"}",
            Exchanges = [new ProtocolExchange { Id = id, Success = true, Response = [0x11, 0xFF, 9, 0x28, mode, 0, 0] }],
        });
        Assert.False(turn.Snapshot!.Values.ContainsKey("reportRateMs"));
        Assert.Equal("0", Json(turn, "rateReads"));
    }

    [Fact]
    public void AnUnchangedModeKeepsTheReportRate()
    {
        var turn = new G604Module().Poll(new ModuleContext
        {
            Identity = Mouse,
            PauseRequests = true,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"onboardMode":2,"features":{"33024":9,"32864":5},"reportRateMs":"2"}""",
            Exchanges = [new ProtocolExchange { Id = "onboard-mode", Success = true, Response = [0x11, 0xFF, 9, 0x28, 2, 0, 0] }],
        });
        Assert.Equal("2", turn.Snapshot!.Values["reportRateMs"]);
    }

    [Fact]
    public void SoftwareCheckReadsTheReportRateBack()
    {
        var turn = new G604Module().Poll(new ModuleContext
        {
            Identity = Mouse,
            OpaqueState = JsonSerializer.Serialize(new
            {
                phase = "poll", identityConfirmed = true, onboardMode = 2, spyStarted = true,
                spyMapHex = G604Controls.DivertMapHex(), wheelSettled = true, wheelWanted = 1,
                dumpComplete = true, crcVerified = true, profileFormat = 3, firmware = "x", reportRateMs = "8",
                features = new Dictionary<string, int> { ["33024"] = 9, ["33040"] = Spy, ["32864"] = 5, ["8481"] = 2 },
            }),
        });
        Assert.Contains(turn.Requests, request => request.Id == "spy-map-check");
        Assert.Contains(turn.Requests, request => request.Id == "rate-now");
    }

    [Fact]
    public void ARateTheMouseNeverTakesIsRetriedSlowly()
    {
        var module = new G604Module();
        var state = """{"phase":"poll","identityConfirmed":true,"wheelSettled":true,"wheelWanted":1,"features":{"32864":5},"reportRateMs":"8"}""";
        var writes = 0;
        for (var poll = 0; poll < 10; poll++)
        {
            var turn = module.Poll(new ModuleContext { Identity = Mouse, HostReportRateMs = 1, OpaqueState = state });
            writes += turn.Requests.Count(request => request.Id == "rate");
            state = turn.OpaqueState!;
        }

        Assert.Equal(3, writes);
    }

    [Fact]
    public void AConfirmedRateEndsTheSlowRetry()
    {
        var turn = new G604Module().Poll(new ModuleContext
        {
            Identity = Mouse,
            PauseRequests = true,
            OpaqueState = """{"phase":"poll","identityConfirmed":true,"lastWantedRate":1,"rateAttempts":3,"rateRetryAt":99999999999,"features":{"32864":5}}""",
            Exchanges = [new ProtocolExchange { Id = "rate-now", Success = true, Response = [0x11, 0xFF, 5, 0x18, 1, 0, 0] }],
        });
        Assert.Equal("0", Json(turn, "rateAttempts"));
        Assert.Equal("0", Json(turn, "rateRetryAt"));
    }

    // ----- item 3: the buttons are back only when the mouse says so

    private static string Armed(int mode) => JsonSerializer.Serialize(new
    {
        phase = "poll", identityConfirmed = true, onboardMode = mode, spyStarted = true, spyMapHex = G604Controls.DivertMapHex(),
        wheelSettled = true, wheelWanted = 1,
        features = new Dictionary<string, int> { ["33024"] = 9, ["33040"] = Spy, ["8481"] = 2 },
    });

    private static readonly string Onboard = JsonSerializer.Serialize(new { settings = new { storage = "onboard" } });

    [Fact]
    public void LostHandBackIsRepeated()
    {
        var module = new G604Module();
        var first = module.Poll(new ModuleContext { Identity = Mouse, ProfileJson = Onboard, OpaqueState = Armed(1) });
        Assert.Contains(first.Requests, request => request.Id == "spy-map-restore");

        var again = module.Poll(new ModuleContext
        {
            Identity = Mouse, ProfileJson = Onboard, OpaqueState = first.OpaqueState,
            Exchanges = [Failed("spy-stop"), Failed("spy-map-restore")],
        });
        Assert.Contains(again.Requests, request => request.Id == "spy-stop");
        Assert.Contains(again.Requests, request => request.Id == "spy-map-restore");
    }

    [Fact]
    public void SilencedButtonsReadBackAreRestoredAgain()
    {
        var module = new G604Module();
        var first = module.Poll(new ModuleContext { Identity = Mouse, ProfileJson = Onboard, OpaqueState = Armed(1) });
        var check = module.Poll(new ModuleContext
        {
            Identity = Mouse, ProfileJson = Onboard, OpaqueState = first.OpaqueState,
            Exchanges = [Ack("spy-stop"), Ack("spy-map-restore")],
        });
        Assert.DoesNotContain(check.Requests, request => request.Id == "spy-map-restore");
        Assert.Contains(check.Requests, request => request.Id == "spy-map-verify");

        var silenced = module.Poll(new ModuleContext
        {
            Identity = Mouse, ProfileJson = Onboard, OpaqueState = check.OpaqueState,
            Exchanges = [new ProtocolExchange { Id = "spy-map-verify", Success = true, Response = [0x11, 1, Spy, 0x38, .. G604Controls.DivertMap()] }],
        });
        Assert.Contains(silenced.Requests, request => request.Id == "spy-map-restore");
    }

    private static ProtocolExchange Ack(string id) => new() { Id = id, Success = true, Response = [0x11, 1, Spy, 0x28, 0, 0, 0] };

    // A mouse that loses chosen requests and keeps its own button map and wheel mode.
    private sealed class FakeMouse(int lose)
    {
        private int _lose = lose;
        public byte[] Map = G604Controls.DivertMap();
        public bool Spying = true;
        public byte Wheel = 1;
        public byte Mode = 2;
        public int Rounds;

        public Task<List<ProtocolExchange>> Send(IReadOnlyList<ProtocolRequest> requests)
        {
            Rounds++;
            var replies = new List<ProtocolExchange>();
            foreach (var request in requests)
            {
                if (_lose-- > 0)
                {
                    replies.Add(Failed(request.Id));
                    continue;
                }

                var sent = request.Buffer;
                var function = sent[3] >> 4;
                var reply = new byte[20];
                sent.AsSpan(0, 4).CopyTo(reply);
                if (sent[2] == Spy && function == 2)
                    Spying = false;
                if (sent[2] == Spy && function == 4)
                    Map = sent[4..20];
                if (sent[2] == Spy && function is 3 or 4)
                    Map.CopyTo(reply, 4);
                if (sent[2] == 2 && function == 2)
                    Wheel = sent[4];
                if (sent[2] == 2)
                    reply[4] = Wheel;
                if (sent[2] == 9 && function == 1)
                    Mode = sent[4];
                if (sent[2] == 9 && function == 2)
                    reply[4] = Mode;
                replies.Add(new ProtocolExchange { Id = request.Id, Success = true, Response = reply });
            }

            return Task.FromResult(replies);
        }
    }

    private static Task<bool> HandBack(FakeMouse mouse, string state)
    {
        var module = new G604Module();
        return Core.HandBack.RunAsync(
            exchanges =>
            {
                var turn = module.Apply(new ModuleContext { Identity = Mouse, Action = "listener-stop", OpaqueState = state, Exchanges = exchanges });
                state = turn.OpaqueState!;
                return Task.FromResult<ModuleTurn?>(turn);
            },
            mouse.Send);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task ExitGivesButtonsAndWheelBack(int lost)
    {
        var mouse = new FakeMouse(lost);
        Assert.True(await HandBack(mouse, Armed(2)));
        Assert.Equal(G604Controls.NativeMap(), mouse.Map);
        Assert.False(mouse.Spying);
        Assert.Equal(0, mouse.Wheel);
        Assert.Equal(1, mouse.Mode);
    }

    [Fact]
    public async Task ExitGivesUpOnASleepingMouseAfterTwoSilentRounds()
    {
        var mouse = new FakeMouse(int.MaxValue);
        Assert.False(await HandBack(mouse, Armed(2)));
        Assert.Equal(2, mouse.Rounds);
    }
}

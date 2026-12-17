using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

// Logitech G604 (Lightspeed / Bluetooth) over HID++ 2.0.
//
// The module has exactly two mutually exclusive ways to run macros, chosen by the
// profile "storage" setting:
//
//   software  -> the mouse is put in host mode (feature 0x8100 = 2), the button
//                listener (feature 0x8110) is started and told to divert every
//                remappable control, and DeviceHub plays each binding on the PC.
//                The scroll wheel is diverted the same way and replayed as wheel
//                events. Nothing is written to the mouse's flash.
//
//   on Device -> the listener is stopped, the mouse is put in onboard mode
//                (feature 0x8100 = 1) and it plays its own memory. DeviceHub does
//                not divert or interpret any button while onboard mode is active.
//                The same happens when DeviceHub closes or the module is turned off.
//
// A connection goes ping -> features -> poll. Every reconnect starts at ping, and
// the mouse is shown in a mode only after it reported that mode itself.
//
// The two paths never run together. Control numbering and defaults come from the
// installed LG G HUB depot (see G604Controls / G604Catalog).
public sealed class G604Module : IDeviceModule
{
    public string ModuleId => "logitech.g604";
    public string DisplayName => "Logitech G604";
    public string Manufacturer => "Logitech";

    public IReadOnlyList<DeviceMatchRule> MatchRules { get; } =
    [
        new() { VendorId = 0x046D, ProductIds = [0x4085], Priority = 100 },
        new() { VendorId = 0x046D, ProductNameContains = "G604", Priority = 90 },
        new() { VendorId = 0x046D, ProductIds = [0xC539], Priority = 70 },
    ];

    public IReadOnlyList<VendorProcessName> VendorProcesses { get; } =
    [
        new() { Product = "Logitech G HUB", ImageName = "lghub*updater*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*tray*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*crashpad*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*software_manager*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*sso*", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logitech G HUB", ImageName = "lghub*", Manufacturer = "Logitech" },
        new() { Product = "Logi Options+", ImageName = "logioptionsplus.exe", Manufacturer = "Logitech" },
        new() { Product = "Logi Options+", ImageName = "logioptionsplus_agent.exe", Manufacturer = "Logitech" },
        new() { Product = "Logitech Gaming Software", ImageName = "LCore*", Manufacturer = "Logitech" },
        new() { Product = "Logitech Gaming Software", ImageName = "LGS.exe", Manufacturer = "Logitech" },
    ];

    public FeatureCatalog Catalog { get; } = G604Catalog.Build();
    public DeviceLayout Layout { get; } = G604Layout.Build();
    public ModuleCapabilities Capabilities { get; } = G604Facts.Capabilities();

    // HID++ feature ids this module speaks.
    private const int FeatureName = 0x0005;
    private const int FeatureBattery = 0x1000;
    private const int FeatureWheel = 0x2121;
    private const int FeatureDpi = 0x2201;
    private const int FeatureDeviceInfo = 0x0003;
    private const int FeatureRate = 0x8060;
    private const int FeatureOnboard = 0x8100;
    private const int FeatureSpy = 0x8110;
    private const int FeatureLink = 0x1D4B;

    // The features this module uses, the ones that bring the mouse to life first.
    // Each index is asked for directly; index 0 means the mouse does not have it.
    private static readonly (string Request, int Feature)[] Wanted =
    [
        ("spy-index", FeatureSpy),
        ("onboard-index", FeatureOnboard),
        ("wheel-index", FeatureWheel),
        ("name-index", FeatureName),
        ("link-index", FeatureLink),
        ("battery-index", FeatureBattery),
        ("rate-index", FeatureRate),
        ("dpi-index", FeatureDpi),
        ("fw-index", FeatureDeviceInfo),
    ];

    // 0x8100 profile mode values (HID++ onboard profiles, as used by Solaar/libratbag).
    private const byte ModeOnboard = 1;
    private const byte ModeHost = 2;

    private const int RetryPauseMs = 30000;

    // Short, so a lost reply still leaves time for a retry while DeviceHub closes.
    private const int HandBackTimeoutMs = 600;

    private static string ModeName(int mode) => mode == ModeHost ? "host" : "onboard";

    public DeviceSnapshot EmptySnapshot(DeviceIdentity identity) => new()
    {
        Summary = identity.Product,
        Connected = false,
        Link = "disconnected",
        Values = { ["linkKind"] = identity.ProductId == 0xC539 ? "Lightspeed" : "Bluetooth" },
    };

    public ModuleTurn Poll(ModuleContext context)
    {
        var state = State.Load(context.OpaqueState, context.Identity);
        var snapshot = EmptySnapshot(context.Identity);
        var turn = new ModuleTurn { Snapshot = snapshot };
        Consume(state, context, snapshot, turn);

        // The host re-enters Poll with PauseRequests set only to drain the previous
        // round's responses; never schedule new work in that pass.
        if (!context.PauseRequests)
            Schedule(state, context, turn);

        Publish(state, context, snapshot);
        turn.OpaqueState = state.Save();
        return turn;
    }

    public ModuleTurn Apply(ModuleContext context)
    {
        var state = State.Load(context.OpaqueState, context.Identity);
        var snapshot = EmptySnapshot(context.Identity);
        var turn = new ModuleTurn { Snapshot = snapshot, OpaqueState = state.Save() };
        Consume(state, context, snapshot, turn);

        switch (context.Action)
        {
            case "identify":
                turn.Done = true;
                snapshot.Summary = "Identify uses the device view.";
                return Finish(state, turn);
            case "listener-stop":
                // Asked again with the replies until the mouse confirmed everything.
                QueueHandBack(state, turn, now: true);
                QueueNativeWheel(state, turn);
                if (state.OnboardMode != ModeOnboard)
                    QueueMode(state, turn, ModeOnboard, HandBackTimeoutMs);
                turn.Done = turn.Requests.Count == 0;
                return Finish(state, turn);
            case "mode-host":
            case "mode-onboard":
                return ApplyMode(context, state, snapshot, turn);
            case "onboard-read":
                // Force a fresh dump of onboard memory on the next poll cycles.
                state.DumpComplete = false;
                state.DumpSector = 0;
                state.DumpOffset = 0;
                state.DumpBuffer = [];
                state.SectorHex.Clear();
                state.CrcVerified = false;
                state.ButtonTableConfirmed = false;
                turn.Done = true;
                snapshot.Summary = "Reading onboard memory.";
                return Finish(state, turn);
            case "onboard-copy":
                return ApplyOnboardCopy(context, state, snapshot, turn);
        }

        if (context.Identity.ProductId == 0xC539 && !state.IdentityConfirmed)
        {
            turn.Failed = true;
            turn.Error = "This Lightspeed receiver has not reported a G604 name. No settings were written.";
            return Finish(state, turn);
        }

        if (!TryParseProfile(context.ProfileJson, out var profile))
        {
            turn.Failed = true;
            turn.Error = "Profile document is missing.";
            return Finish(state, turn);
        }

        var onboard = WantsOnboard(profile);
        var wantedDpi = TryResolveDpi(profile, out var dpi);
        var wantedRate = TryResolveReportRateMs(profile, out var rateMs);

        if (context.Action is not ("dpi-shift" or "dpi-restore") && wantedDpi
            && !context.Exchanges.Any(item => item.Id is "dpi-set" or "dpi")
            && state.TryIndex(FeatureDpi, out var dpiIndex))
        {
            turn.Requests.Add(Hidpp.Request("dpi-set", state.DeviceIndex, dpiIndex, 3, [0x00, (byte)(dpi >> 8), (byte)(dpi & 0xFF)], "set dpi"));
            turn.Requests.Add(Hidpp.Request("dpi", state.DeviceIndex, dpiIndex, 2, [0x00], "read dpi"));
        }

        if (context.Action == "dpi-shift" && profile.TryGetProperty("dpiShift", out var shiftElement)
            && shiftElement.TryGetInt32(out var shift) && state.TryIndex(FeatureDpi, out var shiftIndex))
            turn.Requests.Add(Hidpp.Request("dpi-shift", state.DeviceIndex, shiftIndex, 3, [0x00, (byte)(shift >> 8), (byte)(shift & 0xFF)], "dpi shift"));
        else if (context.Action == "dpi-restore" && wantedDpi && state.TryIndex(FeatureDpi, out var restoreIndex))
            turn.Requests.Add(Hidpp.Request("dpi", state.DeviceIndex, restoreIndex, 3, [0x00, (byte)(dpi >> 8), (byte)(dpi & 0xFF)], "restore dpi"));

        // Report rate is best effort: a reject or a missing feature never fails the
        // apply and never pauses polling.
        if (wantedRate && !onboard)
            QueueHostRate(context, state, turn, rateMs, now: true);

        if (!string.IsNullOrWhiteSpace(state.RateList))
            snapshot.Values["rateList"] = state.RateList;
        PublishMouseRate(state, snapshot);
        turn.Done = turn.Requests.Count == 0;
        snapshot.Summary = onboard ? "Onboard profile applied." : "Software profile applied.";
        return Finish(state, turn);
    }

    private static ModuleTurn Finish(State state, ModuleTurn turn)
    {
        turn.OpaqueState = state.Save();
        return turn;
    }

    private static ModuleTurn ApplyMode(ModuleContext context, State state, DeviceSnapshot snapshot, ModuleTurn turn)
    {
        if (context.Identity.ProductId == 0xC539 && !state.IdentityConfirmed)
        {
            turn.Failed = true;
            turn.Error = "This Lightspeed receiver has not reported a G604 name. No settings were written.";
            return Finish(state, turn);
        }

        if (!state.TryIndex(FeatureOnboard, out _))
        {
            turn.Failed = true;
            turn.Error = "The mouse has not reported onboard mode yet.";
            return Finish(state, turn);
        }

        var host = context.Action == "mode-host";
        var mode = host ? ModeHost : ModeOnboard;
        if (!context.Exchanges.Any(item => item.Id == "onboard-mode" && item.Success))
        {
            if (!host)
                QueueHandBack(state, turn, now: true);
            QueueMode(state, turn, mode);
            return Finish(state, turn);
        }

        if (state.OnboardMode is not (ModeOnboard or ModeHost))
        {
            turn.Failed = true;
            turn.Error = "The mouse did not report software or onboard mode.";
            return Finish(state, turn);
        }

        if (state.OnboardMode != mode)
        {
            turn.Failed = true;
            turn.Error = "The mouse stayed in " + (state.OnboardMode == ModeHost ? "software" : "onboard") + " mode.";
            return Finish(state, turn);
        }

        snapshot.Values["onboardMode"] = ModeName(state.OnboardMode);
        turn.Done = true;
        snapshot.Summary = state.OnboardMode == ModeHost ? "Software mode." : "Onboard mode.";
        return Finish(state, turn);
    }

    // ----- onboard memory -----------------------------------------------------------

    // Store a whole DeviceHub profile in one onboard memory slot. The host passes
    // that profile with "onboardCopySlot" set to the target slot (sector index).
    private static ModuleTurn ApplyOnboardCopy(ModuleContext context, State state, DeviceSnapshot snapshot, ModuleTurn turn)
    {
        if (!TryParseProfile(context.ProfileJson, out var settings))
        {
            turn.Failed = true;
            turn.Error = "Profile document is missing.";
            return Finish(state, turn);
        }

        var slot = settings.TryGetProperty("onboardCopySlot", out var slotElement) && slotElement.TryGetInt32(out var slotValue) ? slotValue : 0;
        if (!state.TryIndex(FeatureOnboard, out var feature))
        {
            turn.Failed = true;
            turn.Error = "The mouse has not reported onboard memory yet.";
            return Finish(state, turn);
        }

        if (!state.DumpComplete || !state.CrcVerified || state.ProfileFormat != 3 || slot <= 0 || slot >= state.SectorHex.Count)
        {
            turn.Failed = true;
            turn.Error = "Onboard memory has not been read yet.";
            return Finish(state, turn);
        }

        if (context.Exchanges.Any(item => item.Id.StartsWith("sector", StringComparison.Ordinal) && !item.Success))
        {
            state.MacroPending = "";
            turn.Failed = true;
            turn.Error = "The mouse did not confirm the write to onboard slot " + slot + ". Try again.";
            return Finish(state, turn);
        }

        var count = state.ButtonCount is >= 8 and <= 16 ? state.ButtonCount : 16;
        if (!OnboardMacros.TryPlanCopy(context.ProfileJson, state.SectorHex, slot, count, state.SectorSize, out var plan))
        {
            turn.Failed = true;
            turn.Error = "Onboard slot " + slot + " cannot hold a profile.";
            return Finish(state, turn);
        }

        var target = Convert.ToHexString(plan.Sector);
        if (context.Exchanges.Any(item => item.Id == "sector-end" && item.Success)
            || state.SectorHex[slot].Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            state.SectorHex[slot] = target;
            state.MacroPending = "";
            DecodeOnboardSlots(state);
            turn.Done = true;
            snapshot.Summary = plan.SkippedControls.Count == 0
                ? "Profile stored in onboard slot " + slot + "."
                : "Profile stored in onboard slot " + slot + ". Not stored (the mouse cannot play them): "
                    + string.Join(", ", plan.SkippedControls.Select(control =>
                        G604Controls.Label(control) is "None" or "Unassigned" ? control.ToUpperInvariant() : G604Controls.Label(control))) + ".";
            return Finish(state, turn);
        }

        foreach (var request in OnboardRate.WriteRequests(state.DeviceIndex, feature, slot, plan.Sector))
            turn.Requests.Add(request);
        state.MacroPending = "onboard-copy-" + slot;
        state.PendingSectorIndex = slot;
        state.PendingSectorHex = target;
        snapshot.Summary = "Storing the profile in onboard slot " + slot + ".";
        return Finish(state, turn);
    }

    // ----- report rate (best effort) -------------------------------------------------

    private static void QueueHostRate(ModuleContext context, State state, ModuleTurn turn, int rateMs, bool now = false)
    {
        if (!state.TryIndex(FeatureRate, out var rateIndex))
            return;
        // A rate the mouse rejects, or reports back differently, is not asked on
        // every poll. A new rate or the Apply button does not wait.
        if (state.LastWantedRate != rateMs)
            state.RateAttempts = 0;
        else if (!now && Environment.TickCount64 < state.RateRetryAt)
            return;
        if (context.Exchanges.Any(item => item.Id == "rate-now" && item.Success))
            return;
        turn.Requests.Add(Hidpp.Request("rate", state.DeviceIndex, rateIndex, 2, [(byte)rateMs], "set report rate"));
        turn.Requests.Add(Hidpp.Request("rate-now", state.DeviceIndex, rateIndex, 1, [], "read report rate"));
        state.LastWantedRate = rateMs;
        state.RateAttempts++;
        state.RateRetryAt = state.RateAttempts >= 3 ? Environment.TickCount64 + RetryPauseMs : 0;
    }

    // The mouse can change its rate with its mode or after sleep, so the last read
    // is worth nothing then.
    private static void ForgetRate(State state)
    {
        state.ReportRateMs = "";
        state.RateReads = 0;
        state.RateAttempts = 0;
        state.RateRetryAt = 0;
    }

    // A mode switch can reset the listener, the button map and the wheel.
    private static void NoteMode(State state, int mode)
    {
        if (state.OnboardMode == mode)
            return;
        state.OnboardMode = mode;
        ForgetRate(state);
        state.SpyMapHex = "";
        state.SpyStarted = false;
        state.WheelSettled = false;
        state.WheelAttempts = 0;
        state.WheelRetryAt = 0;
        if (mode != ModeOnboard)
            return;
        state.ArmAttempts = 0;
        state.ArmRetryAt = 0;
    }

    private static void QueueMode(State state, ModuleTurn turn, byte mode, int timeoutMs = 1500)
    {
        if (!state.TryIndex(FeatureOnboard, out var index))
            return;
        turn.Requests.Add(Hidpp.Request("onboard-mode-set", state.DeviceIndex, index, 1, [mode], "set " + ModeName(mode) + " profile mode", timeoutMs));
        turn.Requests.Add(Hidpp.Request("onboard-mode", state.DeviceIndex, index, 2, [], "read onboard mode", timeoutMs));
    }

    // ----- response handling ---------------------------------------------------------

    private static void Consume(State state, ModuleContext context, DeviceSnapshot snapshot, ModuleTurn turn)
    {
        // A mouse that was switched on or came back announces it with a wireless
        // status event. It has dropped host mode, the listener and the wheel divert.
        if (state.TryIndex(FeatureLink, out var link)
            && context.Unsolicited.Any(report => G604Controls.IsReconnect(report, link)))
            Rearm(state, turn, "the mouse reconnected");

        var listened = Listening(state);

        foreach (var exchange in context.Exchanges)
        {
            if (IsRejection(exchange.Response, out var code))
            {
                OnRejected(state, exchange, code, turn);
                continue;
            }

            if (!exchange.Success || exchange.Response.Length < 7)
            {
                OnFailedExchange(state, exchange, turn);
                state.ConsecutiveFails++;
                if (state.ConsecutiveFails >= 3 && state.Phase != "ping")
                    Rearm(state, turn, "the mouse stopped answering");
                continue;
            }

            state.ConsecutiveFails = 0;
            Apply(state, snapshot, turn, exchange);
        }

        if (!listened && Listening(state))
        {
            state.ArmAttempts = 0;
            state.ArmRetryAt = 0;
            turn.DebugLines.Add("G604 host pipe has the mouse in software mode and plays its buttons.");
        }

        ReadSpy(state, context, turn);
    }

    // 0xFF is an error from the mouse. 0x8F comes from the receiver; codes 4, 8 and
    // 9 there mean it could not reach the mouse, which is a lost reply.
    private static bool IsRejection(byte[] response, out byte code)
    {
        code = response.Length > 5 ? response[5] : (byte)0;
        return response.Length > 5 && (response[2] == 0xFF || (response[2] == 0x8F && code is not (4 or 8 or 9)));
    }

    private static void OnRejected(State state, ProtocolExchange exchange, byte code, ModuleTurn turn)
    {
        turn.DebugLines.Add("HID++ error on " + exchange.Id + " code " + code + " " + Convert.ToHexString(exchange.Response));
        OnFailedExchange(state, exchange, turn);
        if (exchange.Id == "rate")
            state.RateRetryAt = Environment.TickCount64 + RetryPauseMs;

        // The mouse answered, so the link is fine. Only "no such feature index"
        // (6) says the feature list is stale; reconnecting reads it again.
        state.ConsecutiveFails = code == 6 ? state.ConsecutiveFails + 1 : 0;
        if (state.ConsecutiveFails >= 3 && state.Phase != "ping")
        {
            state.Features.Clear();
            Rearm(state, turn, "the mouse does not know the feature list");
        }
    }

    // Nothing the mouse was told survives a reconnect, so forget all of it. What
    // cannot change stays: the feature list, the name and a finished memory dump.
    private static void Rearm(State state, ModuleTurn turn, string reason)
    {
        turn.DebugLines.Add("G604 host pipe re-arms because " + reason + ".");
        state.Phase = "ping";
        state.PingFails = 0;
        state.PingNextAt = 0;
        state.ConsecutiveFails = 0;
        state.OnboardMode = 0;
        ForgetRate(state);
        state.SpyStarted = false;
        state.SpyStopped = false;
        state.SpyMapHex = "";
        state.SpyMask = 0;
        state.WheelSettled = false;
        state.WheelAttempts = 0;
        state.WheelRetryAt = 0;
        state.ArmAttempts = 0;
        state.ArmRetryAt = 0;
        state.LookupTries = 0;
        state.LookupRetryAt = 0;
        state.NameAttempts = 0;
        state.InfoFails = 0;
        state.SectorReadFails = 0;
        if (state.DumpComplete)
            return;
        state.ProfileFormat = -1;
        state.DumpSector = 0;
        state.DumpOffset = 0;
        state.DumpBuffer = [];
        state.SectorHex.Clear();
        state.CrcVerified = false;
        state.DumpRetries = 0;
    }

    private static void OnFailedExchange(State state, ProtocolExchange exchange, ModuleTurn turn)
    {
        switch (exchange.Id)
        {
            case "sector-read":
                state.SectorReadFails++;
                if (state.SectorReadFails >= 8)
                    state.DumpComplete = true;
                break;
            case "battery":
                state.BatteryNextAt = Environment.TickCount64 + 60000;
                break;
            case "ping":
                state.PingFails++;
                state.PingNextAt = Environment.TickCount64 + Math.Min(1000L * state.PingFails, 5000L);
                break;
            case "onboard-info":
                state.InfoFails++;
                break;
            case "sector-begin":
            case "sector-write":
            case "sector-end":
                state.MacroPending = "";
                break;
        }

        turn.DebugLines.Add("HID++ " + exchange.Id + " failed: " + exchange.Error);
    }

    private static void Apply(State state, DeviceSnapshot snapshot, ModuleTurn turn, ProtocolExchange exchange)
    {
        var payload = exchange.Response.AsSpan(4);
        var lookup = Array.Find(Wanted, item => item.Request == exchange.Id);
        if (lookup.Feature != 0)
        {
            state.Features[lookup.Feature] = payload[0];
            return;
        }

        switch (exchange.Id)
        {
            case "ping":
                state.Phase = "features";
                state.PingFails = 0;
                state.PingNextAt = 0;
                if (payload.Length > 3)
                    state.Protocol = "HID++ " + payload[2] + "." + payload[3];
                snapshot.Connected = true;
                snapshot.Link = "connected";
                break;
            case "battery" when payload.Length >= 1:
                state.BatteryPercent = payload[0];
                state.BatteryStatus = (payload.Length > 2 ? payload[2] : (byte)0) switch
                {
                    0 => "discharging",
                    1 or 2 => "charging",
                    3 => "full",
                    _ => "discharging",
                };
                snapshot.BatteryPercent = state.BatteryPercent;
                snapshot.BatteryStatus = state.BatteryStatus;
                break;
            case "dpi" when payload.Length >= 3 && (exchange.Response[3] & 0xF0) != 0x30:
                var readDpi = (payload[1] << 8) | payload[2];
                if (readDpi is >= 100 and <= 16000)
                {
                    state.Dpi = readDpi.ToString();
                    snapshot.Values["dpi"] = state.Dpi;
                }
                break;
            case "rate-now":
                if (TryMouseRateGet(exchange, out var mouseMs) && mouseMs is 1 or 2 or 4 or 8)
                {
                    state.ReportRateMs = mouseMs.ToString();
                    if (mouseMs == state.LastWantedRate)
                    {
                        state.RateAttempts = 0;
                        state.RateRetryAt = 0;
                    }
                    snapshot.Values["reportRateMs"] = state.ReportRateMs;
                }
                break;
            case "spy-start":
                state.SpyStarted = true;
                state.SpyStopped = false;
                break;
            case "spy-stop":
                state.SpyStopped = true;
                state.SpyStarted = false;
                state.SpyMapHex = "";
                break;
            case "spy-map-restore":
                state.MapRestored = true;
                state.MapChecks = 0;
                break;
            case "spy-map-verify" when payload.Length >= 16:
                // Anything silenced here would stay dead without DeviceHub.
                var left = Convert.ToHexString(payload[..16]);
                state.MapChecked = IsFactoryMap(left);
                state.MapRestored = state.MapChecked;
                if (state.MapChecked)
                    state.HandBackAttempts = 0;
                else
                    turn.DebugLines.Add("G604 host pipe gives the buttons back again, the mouse still has " + left + ".");
                break;
            case "spy-map-set":
                state.SpyMapHex = G604Controls.DivertMapHex();
                state.MapRestored = false;
                state.VerifyAt = Environment.TickCount64 + 1000;
                break;
            case "spy-map-read" or "spy-map-check" when payload.Length >= 16:
                var read = Convert.ToHexString(payload[..16]);
                if (state.FactoryMapHex.Length == 0 && IsFactoryMap(read))
                {
                    state.FactoryMapHex = read;
                    turn.DebugLines.Add("G604 host pipe found the mouse's own button map " + read + ".");
                }

                if (exchange.Id == "spy-map-check" && Listening(state)
                    && !read.Equals(G604Controls.DivertMapHex(), StringComparison.OrdinalIgnoreCase))
                {
                    // The mouse reset the table (idle sleep or reconnect): arm again.
                    state.SpyMapHex = "";
                    state.SpyStarted = false;
                    state.WheelSettled = false;
                    state.WheelAttempts = 0;
                    ForgetRate(state);
                    turn.DebugLines.Add("G604 host pipe re-arms because the mouse reset its button map to " + read + ".");
                }

                break;
            case "wheel-mode" when payload.Length >= 1:
                // mode byte bit0 = target: 0 = native HID, 1 = HID++ wheel reports.
                var wasSettled = state.WheelSettled;
                state.WheelModeByte = payload[0];
                state.WheelSettled = state.WheelWanted >= 0 && (payload[0] & 0x01) == (state.WheelWanted & 0x01);
                if (!wasSettled && state.WheelSettled)
                    state.VerifyAt = Math.Max(state.VerifyAt, Environment.TickCount64 + 1000);
                if (!wasSettled || !state.WheelSettled)
                    turn.DebugLines.Add("G604 wheel feature mode byte 0x" + payload[0].ToString("X2")
                        + " (" + ((payload[0] & 0x01) == 0 ? "native scrolling" : "DeviceHub replays the wheel") + ")"
                        + (wasSettled && !state.WheelSettled ? "; something changed it, setting it again." : "."));
                break;
            case "sector-end" when state.MacroPending.Length > 0:
                if (state.PendingSectorIndex > 0 && state.PendingSectorIndex < state.SectorHex.Count && state.PendingSectorHex.Length > 0)
                    state.SectorHex[state.PendingSectorIndex] = state.PendingSectorHex;
                state.MacroPending = "";
                turn.DebugLines.Add("G604 profile stored in onboard slot " + state.PendingSectorIndex + ".");
                break;
            case "onboard-mode" or "onboard-mode-set" when payload.Length >= 1 && payload[0] is ModeOnboard or ModeHost:
                if (payload[0] == ModeOnboard && Listening(state))
                    turn.DebugLines.Add("G604 host pipe re-arms because the mouse fell back to onboard mode.");
                NoteMode(state, payload[0]);
                snapshot.Values["onboardMode"] = ModeName(state.OnboardMode);
                break;
            case "onboard-info" when payload.Length >= 10:
                state.MemoryModel = payload[0];
                state.ProfileFormat = payload[1];
                state.MacroFormat = payload[2];
                state.ProfileCount = payload[3];
                state.ButtonCount = payload[5];
                state.SectorCount = payload[6];
                state.SectorSize = (payload[7] << 8) | payload[8];
                snapshot.Values["onboardRaw"] = Convert.ToHexString(payload);
                break;
            case "sector-read" when payload.Length >= 16 && state.SectorSize > 2:
                ConsumeSector(state, snapshot, turn, payload);
                break;
            case "name-count" when payload.Length >= 1:
                state.NameLength = payload[0];
                state.Name = "";
                state.NameOffset = 0;
                break;
            case "name":
                var chunk = System.Text.Encoding.ASCII.GetString(payload).TrimEnd('\0');
                state.Name += chunk;
                state.NameOffset += chunk.Length == 0 ? Math.Max(state.NameLength, 1) : chunk.Length;
                if (state.Name.Contains("G604", StringComparison.OrdinalIgnoreCase))
                    state.IdentityConfirmed = true;
                break;
            case "firmware" when payload.Length >= 7:
                if (FormatFirmware(payload) is { } firmware)
                    state.Firmware = firmware;
                break;
        }
    }

    private static void ConsumeSector(State state, DeviceSnapshot snapshot, ModuleTurn turn, ReadOnlySpan<byte> payload)
    {
        if (!AppendSectorChunk(state, payload))
        {
            state.DumpComplete = true;
            turn.DebugLines.Add("Onboard sector read stopped because the chunk was short.");
            return;
        }

        state.SectorReadFails = 0;
        if (state.DumpOffset < state.SectorSize)
            return;

        var sector = state.DumpBuffer;
        var crcOk = OnboardCrc.Matches(sector);
        if (state.DumpSector == 0)
            state.CrcVerified = crcOk && state.ProfileFormat == 3;
        state.SectorHex.Add(Convert.ToHexString(sector));
        turn.DebugLines.Add($"Sector {state.DumpSector} CRC {(crcOk ? "matches" : "does not match")}.");
        state.DumpBuffer = [];
        state.DumpOffset = 0;
        state.DumpSector++;
        // Read every sector so the Onboard Memory editor can list and edit all
        // profile slots (not just the active one). Invalid/empty sectors are simply
        // skipped by the format-3 decoder.
        if (state.DumpSector < state.SectorCount)
            return;

        state.DumpComplete = true;
        if (state.ProfileFormat == 3 && state.DumpSector > 1)
            state.CrcVerified = true;
        ReadButtonTable(state, snapshot, turn);
        if (!state.DumpSaved)
        {
            turn.BackupDocument = JsonSerializer.Serialize(new
            {
                profileFormat = state.ProfileFormat,
                directoryCrcOk = state.CrcVerified,
                buttonTable = state.ButtonTableConfirmed ? state.ButtonTableOffset : (int?)null,
                sectors = state.SectorHex,
            });
            state.DumpSaved = true;
        }
    }

    private static void ReadSpy(State state, ModuleContext context, ModuleTurn turn)
    {
        state.Pressed.Clear();
        state.Released.Clear();
        if (!state.TryIndex(FeatureSpy, out var spy))
            return;

        foreach (var report in context.Unsolicited)
        {
            if (!G604Controls.IsSpy(report, spy))
                continue;
            var mask = G604Controls.ReadMask(report);
            var rising = mask & ~state.SpyMask;
            var falling = state.SpyMask & ~mask;
            state.SpyMask = mask;
            foreach (var control in G604Controls.FromMask(rising))
            {
                if (control is "left" or "right")
                    continue;
                state.Pressed.Add(control);
                turn.DebugLines.Add("G604 press " + control + " mask " + mask.ToString("X4"));
            }

            foreach (var control in G604Controls.FromMask(falling))
            {
                if (control is "left" or "right")
                    continue;
                state.Released.Add(control);
                turn.DebugLines.Add("G604 release " + control + " mask " + mask.ToString("X4"));
            }
        }
    }

    // ----- scheduling ----------------------------------------------------------------

    private static void Schedule(State state, ModuleContext context, ModuleTurn turn)
    {
        if (state.Phase == "ping")
        {
            // A sleeping mouse ignores pings; back off so the link and the log stay quiet.
            if (Environment.TickCount64 >= state.PingNextAt)
                turn.Requests.Add(Hidpp.Request("ping", state.DeviceIndex, 0x00, 1, [0x00, 0x00, 0x00], "ping"));
            return;
        }

        if (state.Phase == "features")
        {
            if (state.LookupTries < 3 && LookUp(state, turn))
                return;
            state.Phase = "poll";
        }

        // Nothing is written to a receiver before the mouse behind it said its name.
        var known = context.Identity.ProductId != 0xC539 || state.IdentityConfirmed;
        var onboard = ProfileWantsOnboard(context);
        if (!known)
            ReadName(state, turn);
        else if (onboard)
        {
            if (EnterOnboard(state, turn))
                return;
            EnsureWheel(state, turn, onboard);
        }
        else
        {
            if (Arm(state, turn))
                return;
            EnsureWheel(state, turn, onboard);
            SyncHostRate(state, context, turn);
            VerifySoftware(state, turn);
        }

        if (Environment.TickCount64 >= state.LookupRetryAt)
        {
            state.LookupRetryAt = Environment.TickCount64 + 5000;
            LookUp(state, turn);
        }

        ReadDeviceFacts(state, turn);
        ReadBattery(state, turn);
        if (known)
            DumpStep(state, turn);
    }

    // Ask for every feature index that is still missing. The receiver can drop a
    // reply, so a missing answer is asked again; an index of 0 is an answer.
    private static bool LookUp(State state, ModuleTurn turn)
    {
        state.LookupTries++;
        var missing = Wanted.Where(item => !state.Features.ContainsKey(item.Feature)).ToList();
        foreach (var (id, feature) in missing)
            turn.Requests.Add(Hidpp.Request(id, state.DeviceIndex, 0x00, 0, [(byte)(feature >> 8), (byte)feature], "look up feature " + feature.ToString("X4"), 800));
        return missing.Count > 0;
    }

    private static void ReadName(State state, ModuleTurn turn)
    {
        if (state.NameAttempts >= 8 || !state.TryIndex(FeatureName, out var name))
            return;
        state.NameAttempts++;
        if (state.NameLength < 0 || state.NameOffset >= state.NameLength)
        {
            state.NameOffset = 0;
            turn.Requests.Add(Hidpp.Request("name-count", state.DeviceIndex, name, 0, [], "device name length"));
        }

        turn.Requests.Add(Hidpp.Request("name", state.DeviceIndex, name, 1, [(byte)Math.Min(state.NameOffset, 255)], "device name"));
    }

    // While energy saving is on, the poll is told the rate to use. Write it
    // here, on the session that already has the mouse, until the mouse reports it.
    private static void SyncHostRate(State state, ModuleContext context, ModuleTurn turn)
    {
        if (context.HostReportRateMs is int desired and (1 or 2 or 4 or 8) && state.ReportRateMs != desired.ToString())
            QueueHostRate(context, state, turn, desired);
    }

    // Read the onboard memory so onboard mode can plan the active profile sector and
    // the Onboard Memory editor can list every slot. Queues a batch of sector reads
    // per poll (into turn) so the dump finishes in a few cycles on this slow receiver
    // link instead of one 16-byte read every couple of polls.
    private static void DumpStep(State state, ModuleTurn turn)
    {
        if (state.DumpComplete && !state.CrcVerified && state.DumpRetries < 3 && Environment.TickCount64 >= state.DumpRetryAt)
        {
            state.DumpComplete = false;
            state.DumpSector = 0;
            state.DumpOffset = 0;
            state.DumpBuffer = [];
            state.SectorHex.Clear();
            state.DumpRetries++;
            state.DumpRetryAt = Environment.TickCount64 + 20000;
        }

        if (!state.TryIndex(FeatureOnboard, out var onboardIdx))
            return;

        // The onboard-info read is the gate for the whole dump, so keep retrying it
        // through transient link drops instead of giving up after a couple of misses.
        if (state.ProfileFormat < 0)
        {
            if (state.InfoFails >= 12 || Environment.TickCount64 < state.InfoRetryAt)
                return;
            state.InfoRetryAt = Environment.TickCount64 + 1500;
            turn.Requests.Add(Hidpp.Request("onboard-info", state.DeviceIndex, onboardIdx, 0, [], "onboard info", 1000));
            return;
        }

        if (state.DumpComplete)
            return;
        if (state.SectorSize is < 18 or > 512 || state.SectorCount is < 1 or > 32)
        {
            state.DumpComplete = true;
            return;
        }

        // Batch the remaining reads of the current sector. Responses arrive in order,
        // so ConsumeSector advances the offset per chunk; a dropped read misaligns the
        // sector, but the per-sector CRC check then fails and the dump retries.
        var simOffset = state.DumpOffset;
        for (var n = 0; n < 8 && simOffset < state.SectorSize; n++)
        {
            var offset = simOffset < state.SectorSize - 15 ? simOffset : Math.Max(0, state.SectorSize - 16);
            turn.Requests.Add(Hidpp.Request(
                "sector-read",
                state.DeviceIndex,
                onboardIdx,
                5,
                [(byte)(state.DumpSector >> 8), (byte)state.DumpSector, (byte)(offset >> 8), (byte)offset],
                "read onboard sector"));
            simOffset += 16;
        }
    }

    // ----- software (listener) mode --------------------------------------------------

    private static bool Listening(State state)
    {
        if (!state.TryIndex(FeatureSpy, out _) || !state.SpyStarted)
            return false;
        if (state.TryIndex(FeatureOnboard, out _) && state.OnboardMode != ModeHost)
            return false;
        if (!state.SpyMapHex.Equals(G604Controls.DivertMapHex(), StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    // Take the mouse over in one go: host mode, the button listener, the map that
    // silences what DeviceHub plays (left/right stay native), and the wheel. The
    // order matters, a mode switch resets the rest. Returns true when queued.
    private static bool Arm(State state, ModuleTurn turn)
    {
        if (Listening(state) || !state.TryIndex(FeatureSpy, out var spy) || Environment.TickCount64 < state.ArmRetryAt)
            return false;
        CountAttempt(state);

        QueueMode(state, turn, ModeHost);
        // Remember the mouse's own map so leaving software mode can put it back.
        if (state.FactoryMapHex.Length == 0)
            turn.Requests.Add(Hidpp.Request("spy-map-read", state.DeviceIndex, spy, 3, [], "read button spy map", 800));
        turn.Requests.Add(Hidpp.Request("spy-start", state.DeviceIndex, spy, 1, [], "start button spy"));
        turn.Requests.Add(Hidpp.Request("spy-map-set", state.DeviceIndex, spy, 4, G604Controls.DivertMap(), "set button spy map"));
        // Even without an answer the mouse may have taken them.
        state.SpyStopped = false;
        state.MapRestored = false;
        state.MapChecked = false;
        state.WheelSettled = false;
        state.WheelRetryAt = 0;
        EnsureWheel(state, turn, onboard: false);
        return true;
    }

    // A mouse that refuses a mode is asked again, but not all the time.
    private static void CountAttempt(State state)
    {
        state.ArmAttempts++;
        state.ArmRetryAt = state.ArmAttempts >= 3 ? Environment.TickCount64 + 5000 : 0;
    }

    // Put the hi-res wheel (0x2121) where the mode needs it. mode byte bit0 =
    // target: 0 = native HID, 1 = HID++ wheel-movement reports.
    //   software: while the button listener owns the controls the firmware drops
    //             native wheel output, so (like G HUB) the wheel is diverted and
    //             DeviceHub replays every notch from the HID read thread.
    //   onboard:  the flash profile plays the wheel natively.
    private static void EnsureWheel(State state, ModuleTurn turn, bool onboard)
    {
        var wanted = onboard ? 0x00 : 0x01;
        if (state.WheelWanted != wanted)
        {
            state.WheelWanted = wanted;
            state.WheelSettled = false;
            state.WheelAttempts = 0;
        }

        if (state.WheelSettled || Environment.TickCount64 < state.WheelRetryAt || !state.TryIndex(FeatureWheel, out var wheel))
            return;

        // The receiver drops requests; keep retrying, but slow down after a few misses.
        state.WheelAttempts++;
        state.WheelRetryAt = Environment.TickCount64 + (state.WheelAttempts >= 3 ? 10000 : 1000);
        turn.Requests.Add(Hidpp.Request("wheel-mode-set", state.DeviceIndex, wheel, 2, [(byte)wanted],
            wanted == 0 ? "set wheel to native scrolling" : "send wheel to DeviceHub"));
        turn.Requests.Add(Hidpp.Request("wheel-mode", state.DeviceIndex, wheel, 1, [], "read wheel mode", 800));
        turn.DebugLines.Add(wanted == 0
            ? "G604 wheel feature set to native scrolling."
            : "G604 wheel feature sends the wheel to DeviceHub.");
    }

    // ----- onboard (on-device) mode --------------------------------------------------

    // Stop the listener and switch the mouse into onboard playback. Returns true
    // while a transition request is still outstanding.
    private static bool EnterOnboard(State state, ModuleTurn turn)
    {
        if (state.TryIndex(FeatureOnboard, out _) && state.OnboardMode != ModeOnboard)
        {
            if (Environment.TickCount64 < state.ArmRetryAt)
                return false;
            CountAttempt(state);
            // Hand the buttons back in the same step: the software map must never
            // sit on top of the flash profile, or those controls go silent.
            QueueHandBack(state, turn, now: true);
            QueueMode(state, turn, ModeOnboard);
            turn.DebugLines.Add("G604 host pipe hands the buttons to onboard memory.");
            return true;
        }

        return QueueHandBack(state, turn);
    }

    // Stop the listener and put the mouse's own remap table back, so every
    // button emits natively again. Only the replies mark it as done: a lost write
    // is sent again, and the table is read back once. Returns true when requests
    // were queued.
    private static bool QueueHandBack(State state, ModuleTurn turn, bool now = false)
    {
        if (!state.TryIndex(FeatureSpy, out var spy))
            return false;
        if (state.MapRestored && state.SpyStopped)
        {
            if (state.MapChecked || state.MapChecks >= 3)
                return false;
            state.MapChecks++;
            turn.Requests.Add(Hidpp.Request("spy-map-verify", state.DeviceIndex, spy, 3, [], "check the buttons are back", HandBackTimeoutMs));
            return true;
        }

        // A mouse that does not answer must not hold up everything else.
        if (!now && Environment.TickCount64 < state.HandBackRetryAt)
            return false;
        state.HandBackAttempts++;
        state.HandBackRetryAt = state.HandBackAttempts >= 3 ? Environment.TickCount64 + RetryPauseMs : 0;
        state.MapChecked = false;
        turn.Requests.Add(Hidpp.Request("spy-stop", state.DeviceIndex, spy, 2, [], "stop button spy", HandBackTimeoutMs));
        turn.Requests.Add(Hidpp.Request("spy-map-restore", state.DeviceIndex, spy, 4, RestoreMap(state), "give the buttons back to the mouse", HandBackTimeoutMs));
        state.SpyStarted = false;
        state.SpyStopped = false;
        state.SpyMapHex = "";
        state.MapRestored = false;
        return true;
    }

    private static void QueueNativeWheel(State state, ModuleTurn turn)
    {
        if (!state.TryIndex(FeatureWheel, out var wheel))
            return;
        if (state.WheelWanted != 0)
        {
            state.WheelWanted = 0;
            state.WheelSettled = false;
        }

        if (state.WheelSettled)
            return;
        turn.Requests.Add(Hidpp.Request("wheel-mode-set", state.DeviceIndex, wheel, 2, [0x00], "set wheel to native scrolling", HandBackTimeoutMs));
        turn.Requests.Add(Hidpp.Request("wheel-mode", state.DeviceIndex, wheel, 1, [], "read wheel mode", HandBackTimeoutMs));
    }

    private static byte[] RestoreMap(State state) =>
        IsFactoryMap(state.FactoryMapHex) ? Convert.FromHexString(state.FactoryMapHex) : G604Controls.NativeMap();

    // A table the mouse can have on its own: left/right native and no silenced
    // physical button. Anything else was left behind by host software.
    private static bool IsFactoryMap(string hex)
    {
        if (hex.Length != 32)
            return false;
        var map = Convert.FromHexString(hex);
        return map[0] == 1 && map[1] == 2 && map.Take(G604Controls.Bits.Length).All(value => value != 0);
    }

    // In software mode the mouse can silently fall back to onboard mode (idle
    // sleep, link drop) without the receiver telling this collection. Read the
    // profile mode and the remap table now and then; a mismatch re-arms.
    private static void VerifySoftware(State state, ModuleTurn turn)
    {
        if (!Listening(state) || !state.TryIndex(FeatureSpy, out var spy) || Environment.TickCount64 < state.VerifyAt)
            return;
        state.VerifyAt = Environment.TickCount64 + 5000;
        if (state.TryIndex(FeatureOnboard, out var mode))
            turn.Requests.Add(Hidpp.Request("onboard-mode", state.DeviceIndex, mode, 2, [], "check onboard mode", 800));
        turn.Requests.Add(Hidpp.Request("spy-map-check", state.DeviceIndex, spy, 3, [], "check button spy map", 800));
        // The spy has no state read, and the mouse can stop reporting with the map
        // intact (seen while a game was in front). Starting it again is harmless.
        turn.Requests.Add(Hidpp.Request("spy-start", state.DeviceIndex, spy, 1, [], "keep button spy running", 800));
        if (state.WheelSettled && state.TryIndex(FeatureWheel, out var wheel))
            turn.Requests.Add(Hidpp.Request("wheel-mode", state.DeviceIndex, wheel, 1, [], "check wheel mode", 800));
        // The shown rate is what the mouse has, and energy saving acts on it.
        if (state.TryIndex(FeatureRate, out var rate))
            turn.Requests.Add(Hidpp.Request("rate-now", state.DeviceIndex, rate, 1, [], "check report rate", 800));
    }

    // A dry read of this G604 returned the firmware from HID++ 0x0003 function 1
    // (entity 0): prefix, major, minor, build. Function 2 is rejected. Function 1
    // is asked first; function 2 remains for the older layout.
    // HID++ 0x8060 function 1 is the live report rate on /mouse/{id}/report_rate.
    private static void ReadDeviceFacts(State state, ModuleTurn turn)
    {
        if (string.IsNullOrEmpty(state.Firmware) && state.FirmwareTries < 6 && state.TryIndex(FeatureDeviceInfo, out var info))
        {
            var function = (byte)(state.FirmwareTries % 2 == 0 ? 1 : 2);
            state.FirmwareTries++;
            turn.Requests.Add(Hidpp.Request("firmware", state.DeviceIndex, info, function, [0x00], "read firmware"));
        }

        if (string.IsNullOrEmpty(state.ReportRateMs) && state.RateReads < 3 && state.TryIndex(FeatureRate, out var rate)
            && !turn.Requests.Any(request => request.Id == "rate-now"))
        {
            state.RateReads++;
            turn.Requests.Add(Hidpp.Request("rate-now", state.DeviceIndex, rate, 1, [], "read report rate"));
        }
    }

    private static string? FormatFirmware(ReadOnlySpan<byte> payload)
    {
        var shifted = Letters(payload, 2);
        if (shifted is not null && payload.Length >= 9)
        {
            var build = (payload[7] << 8) | payload[8];
            return $"{shifted}{payload[5]:X2}.{payload[6]:X2}.B{build:D4}";
        }

        var named = Letters(payload, 1);
        if (named is not null && payload.Length >= 8)
        {
            var build = (payload[6] << 8) | payload[7];
            return named + " " + payload[4] + "." + payload[5] + "." + build;
        }

        return null;
    }

    private static string? Letters(ReadOnlySpan<byte> payload, int at)
    {
        if (payload.Length < at + 3)
            return null;
        var text = System.Text.Encoding.ASCII.GetString(payload.Slice(at, 3)).Trim('\0', ' ');
        return text.Length == 3 && text.All(char.IsLetterOrDigit) ? text : null;
    }

    private static void ReadBattery(State state, ModuleTurn turn)
    {
        if (Environment.TickCount64 < state.BatteryNextAt || !state.TryIndex(FeatureBattery, out var battery))
            return;
        state.BatteryNextAt = Environment.TickCount64 + 60000;
        turn.Requests.Add(Hidpp.Request("battery", state.DeviceIndex, battery, 0, [], "battery", 800));
    }

    // ----- snapshot ------------------------------------------------------------------

    private void Publish(State state, ModuleContext context, DeviceSnapshot snapshot)
    {
        snapshot.Values["profileFormat"] = state.ProfileFormat.ToString();
        snapshot.Values["sectorCount"] = state.SectorCount.ToString();
        snapshot.Values["sectorSize"] = state.SectorSize.ToString();
        snapshot.Values["buttonCount"] = state.ButtonCount.ToString();
        if (state.ButtonTableConfirmed)
        {
            snapshot.Values["buttonTable"] = state.ButtonTableOffset.ToString();
            snapshot.Values["buttonMap"] = state.ButtonMap;
        }

        snapshot.Values["writesAllowed"] = state.ButtonTableConfirmed
            ? "crc-ok-button-table-" + state.ButtonTableOffset
            : state.CrcVerified ? "crc-ok-button-map-unconfirmed" : "read-only-until-crc";
        snapshot.Firmware = state.Firmware;
        snapshot.BatteryPercent = state.BatteryPercent;
        if (!string.IsNullOrWhiteSpace(state.BatteryStatus))
            snapshot.BatteryStatus = state.BatteryStatus;

        var transport = context.Identity.ProductId == 0xC539 ? "Lightspeed" : "Bluetooth";
        snapshot.Values["linkKind"] = transport;
        if (!string.IsNullOrWhiteSpace(state.Dpi))
            snapshot.Values["dpi"] = state.Dpi;
        if (state.OnboardMode is ModeOnboard or ModeHost)
            snapshot.Values["onboardMode"] = ModeName(state.OnboardMode);
        PublishMouseRate(state, snapshot);
        if (!string.IsNullOrWhiteSpace(state.RateList))
            snapshot.Values["rateList"] = state.RateList;
        if (state.TryIndex(FeatureSpy, out var spyIndex))
            snapshot.Values["spyIndex"] = spyIndex.ToString();
        snapshot.Values["phase"] = state.Phase;
        // Nothing is left to set up: the hub may poll slowly now.
        var wheelDone = state.WheelSettled || !state.TryIndex(FeatureWheel, out _);
        snapshot.Values["settled"] = wheelDone && (Listening(state) || (state.OnboardMode == ModeOnboard && state.MapRestored)) ? "yes" : "no";
        if (state.TryIndex(FeatureLink, out var linkIndex))
            snapshot.Values["linkFeature"] = linkIndex.ToString();
        // Diagnostics surfaced into the periodic "Macro watch" log so the real
        // steady-state of the wheel and the listener map is observable even when
        // request responses are drained on a paused pass.
        snapshot.Values["wheelNative"] = state.WheelSettled ? "settled" : "pending";
        snapshot.Values["wheelIndex"] = state.TryIndex(FeatureWheel, out var wheelIdx) ? "0x" + wheelIdx.ToString("X2") : "?";
        if (wheelIdx != 0)
            snapshot.Values["wheelFeature"] = wheelIdx.ToString();
        snapshot.Values["wheelMode"] = state.WheelModeByte < 0 ? "?" : "0x" + state.WheelModeByte.ToString("X2");
        snapshot.Values["spyMapOk"] = state.SpyMapHex.Equals(G604Controls.DivertMapHex(), StringComparison.OrdinalIgnoreCase) ? "yes" : "no";
        snapshot.Values["spyMap"] = string.IsNullOrEmpty(state.SpyMapHex) ? "(none)" : state.SpyMapHex;
        snapshot.Values["dumpComplete"] = state.DumpComplete ? "yes" : "no";
        snapshot.Values["dumpDiag"] = "fmt=" + state.ProfileFormat + " info=" + state.InfoFails
            + " onboardIdx=" + (state.TryIndex(FeatureOnboard, out var obIdx) ? "0x" + obIdx.ToString("X2") : "?")
            + " sec=" + state.DumpSector + "/" + state.SectorCount + " off=" + state.DumpOffset + "/" + state.SectorSize
            + " sectors=" + state.SectorHex.Count + " crc=" + (state.CrcVerified ? "ok" : "no");
        PublishOnboardSlots(state, snapshot);
        if (state.Pressed.Count > 0)
        {
            snapshot.Values["pressedControls"] = string.Join(",", state.Pressed);
            snapshot.HighlightControlId = state.Pressed[0];
        }

        if (state.Released.Count > 0)
            snapshot.Values["releasedControls"] = string.Join(",", state.Released);

        var online = snapshot.BatteryPercent is not null
            || !string.IsNullOrWhiteSpace(state.Protocol)
            || !string.IsNullOrWhiteSpace(state.Firmware)
            || state.Features.Count > 0;
        snapshot.Connected = online;
        snapshot.Link = online ? "connected" : "disconnected";
        if (!string.IsNullOrWhiteSpace(state.Protocol))
            snapshot.Values["protocol"] = state.Protocol;
        snapshot.Summary = string.IsNullOrWhiteSpace(state.Name) ? "Logitech G604" : state.Name;
        if (snapshot.BatteryPercent is not null)
            snapshot.BatteryStatus ??= "discharging";
    }

    // Decode every readable onboard memory slot and publish it for the Onboard
    // Memory editor. onboardSlotList is a comma list of slot indices; onboardSlots
    // is JSON: [{ "slot":N, "buttons":[{ "index":i, "control":"g4", "summary":"key 4" }] }].
    private static void PublishOnboardSlots(State state, DeviceSnapshot snapshot)
    {
        if (state.DumpComplete && state.SectorHex.Count >= 2)
            DecodeOnboardSlots(state);
        // While a re-read is in flight, keep showing the last decoded slots.
        if (state.SlotList.Length == 0)
            return;
        snapshot.Values["onboardSlots"] = state.SlotsJson;
        snapshot.Values["onboardSlotList"] = state.SlotList;
    }

    private static void DecodeOnboardSlots(State state)
    {
        var count = state.ButtonCount is >= 8 and <= 16 ? state.ButtonCount : 16;
        var slots = OnboardFormat3.Slots(state.SectorHex, count);
        if (slots.Count == 0)
            return;

        var payload = new List<object>();
        foreach (var slot in slots)
        {
            if (!OnboardFormat3.TryReadSlot(state.SectorHex, slot, count, out var map))
                continue;
            payload.Add(new
            {
                slot,
                buttons = map.Buttons
                    .Select(button => new { index = button.Index, control = button.ControlId, summary = button.Summary })
                    .ToList(),
            });
        }

        if (payload.Count == 0)
            return;
        state.SlotsJson = JsonSerializer.Serialize(payload);
        state.SlotList = string.Join(",", slots);
    }

    // ----- helpers -------------------------------------------------------------------

    private static bool TryParseProfile(string? json, out JsonElement profile)
    {
        profile = default;
        if (string.IsNullOrWhiteSpace(json))
            return false;
        using var doc = JsonDocument.Parse(json);
        profile = (doc.RootElement.TryGetProperty("settings", out var settings) ? settings : doc.RootElement).Clone();
        return true;
    }

    private static bool ProfileWantsOnboard(ModuleContext context) =>
        TryParseProfile(context.ProfileJson, out var profile) && WantsOnboard(profile);

    private static bool AppendSectorChunk(State state, ReadOnlySpan<byte> payload)
    {
        var requested = state.DumpOffset < state.SectorSize - 15 ? state.DumpOffset : Math.Max(0, state.SectorSize - 16);
        var takeFrom = state.DumpOffset - requested;
        var remaining = state.SectorSize - state.DumpOffset;
        if (takeFrom < 0 || takeFrom >= 16 || remaining <= 0 || payload.Length < takeFrom + Math.Min(16 - takeFrom, remaining))
            return false;
        var count = Math.Min(16 - takeFrom, remaining);
        var next = new byte[state.DumpBuffer.Length + count];
        state.DumpBuffer.CopyTo(next, 0);
        payload.Slice(takeFrom, count).CopyTo(next.AsSpan(state.DumpBuffer.Length));
        state.DumpBuffer = next;
        state.DumpOffset += count;
        return true;
    }

    private static void ReadButtonTable(State state, DeviceSnapshot snapshot, ModuleTurn turn)
    {
        if (!OnboardFormat3.TryRead(state.SectorHex, state.ButtonCount > 0 ? state.ButtonCount : 16, out var map))
        {
            turn.DebugLines.Add("Onboard format-3 button table was not found.");
            return;
        }

        state.ButtonTableConfirmed = true;
        state.ButtonTableOffset = map.ButtonOffset;
        state.ButtonMap = string.Join("; ", map.Buttons.Select(item => item.ControlId + "=" + item.Summary));
        snapshot.Values["buttonTable"] = map.ButtonOffset.ToString();
        snapshot.Values["buttonMap"] = state.ButtonMap;
        turn.DebugLines.Add("Onboard button table at offset " + map.ButtonOffset + " with " + map.Buttons.Count + " slots.");
    }

    private static bool TryResolveDpi(JsonElement profile, out int dpi)
    {
        dpi = 0;
        if (profile.TryGetProperty("dpiStages", out var stagesElement) && stagesElement.ValueKind == JsonValueKind.Array)
        {
            var stages = stagesElement.EnumerateArray()
                .Where(item => item.TryGetInt32(out var value) && value is >= 100 and <= 16000)
                .Select(item => item.GetInt32())
                .ToArray();
            if (stages.Length > 0)
            {
                var index = 0;
                if (profile.TryGetProperty("dpiIndex", out var indexElement) && indexElement.TryGetInt32(out var stored))
                    index = stored;
                dpi = stages[Math.Clamp(index, 0, stages.Length - 1)];
                return true;
            }
        }

        if (profile.TryGetProperty("dpi", out var dpiElement) && dpiElement.TryGetInt32(out var single))
        {
            dpi = single;
            return true;
        }

        return false;
    }

    private static void PublishMouseRate(State state, DeviceSnapshot snapshot)
    {
        if (int.TryParse(state.ReportRateMs, out var ms) && IsMouseReportRate(ms))
            snapshot.Values["reportRateMs"] = ms.ToString();
        else
            snapshot.Values.Remove("reportRateMs");
    }

    private static bool TryMouseRateGet(ProtocolExchange exchange, out int ms)
    {
        ms = 0;
        if (exchange.Id != "rate-now" || !exchange.Success || exchange.Response.Length < 5)
            return false;
        if ((exchange.Response[3] & 0xF0) != 0x10)
            return false;
        ms = exchange.Response[4];
        return IsMouseReportRate(ms);
    }

    private static bool IsMouseReportRate(int ms) => ms is 1 or 2 or 4 or 8;

    private static bool TryResolveReportRateMs(JsonElement profile, out int ms)
    {
        ms = 0;
        if (!profile.TryGetProperty("reportRateMs", out var stored) || !stored.TryGetInt32(out var value) || value <= 0)
            return false;
        var raw = value >= 100 ? (int)Math.Round(1000.0 / value) : value;
        int[] allowed = [1, 2, 4, 8];
        ms = allowed.MinBy(item => Math.Abs(item - raw));
        return ms > 0;
    }

    private static bool WantsOnboard(JsonElement profile) =>
        profile.TryGetProperty("storage", out var storage) && storage.GetString() is { } text
        && (text.Contains("onboard", StringComparison.OrdinalIgnoreCase)
            || text.Replace(" ", "", StringComparison.Ordinal).Equals("onDevice", StringComparison.OrdinalIgnoreCase));

    private sealed class State
    {
        public string Phase { get; set; } = "ping";
        public byte DeviceIndex { get; set; } = 0xFF;
        public Dictionary<int, byte> Features { get; set; } = [];

        public int ProfileFormat { get; set; } = -1;
        public int SectorCount { get; set; }
        public int SectorSize { get; set; }
        public int ButtonCount { get; set; }
        public bool CrcVerified { get; set; }
        public bool ButtonTableConfirmed { get; set; }
        public int ButtonTableOffset { get; set; }
        public string ButtonMap { get; set; } = "";
        public int MemoryModel { get; set; }
        public int MacroFormat { get; set; }
        public int ProfileCount { get; set; }

        public byte[] DumpBuffer { get; set; } = [];
        public List<string> SectorHex { get; set; } = [];
        public int DumpSector { get; set; }
        public int DumpOffset { get; set; }
        public bool DumpComplete { get; set; }
        public bool DumpSaved { get; set; }
        public int DumpRetries { get; set; }
        public long DumpRetryAt { get; set; }
        public int SectorReadFails { get; set; }
        public string SlotsJson { get; set; } = "";
        public string SlotList { get; set; } = "";
        public int InfoFails { get; set; }
        public long InfoRetryAt { get; set; }
        public int WheelModeByte { get; set; } = -1;

        public bool IdentityConfirmed { get; set; }

        public long BatteryNextAt { get; set; }
        public int? BatteryPercent { get; set; }
        public string BatteryStatus { get; set; } = "";

        public string Firmware { get; set; } = "";
        public int FirmwareTries { get; set; }
        public int FirmwareFn { get; set; }
        public string Name { get; set; } = "";
        public int NameLength { get; set; } = -1;
        public int NameOffset { get; set; }
        public int NameAttempts { get; set; }
        public string Protocol { get; set; } = "";

        public string Dpi { get; set; } = "";
        public string ReportRateMs { get; set; } = "";
        public int RateReads { get; set; }
        public string RateList { get; set; } = "";
        public int RateAttempts { get; set; }
        public long RateRetryAt { get; set; }
        public int LastWantedRate { get; set; }

        public int OnboardMode { get; set; }
        public int ArmAttempts { get; set; }
        public long ArmRetryAt { get; set; }
        public int LookupTries { get; set; }
        public long LookupRetryAt { get; set; }

        public bool SpyStarted { get; set; }
        public bool SpyStopped { get; set; }
        public string SpyMapHex { get; set; } = "";
        public bool WheelSettled { get; set; }
        public int WheelWanted { get; set; } = -1;
        public long WheelRetryAt { get; set; }
        public int ConsecutiveFails { get; set; }
        public int PingFails { get; set; }
        public long PingNextAt { get; set; }
        public long VerifyAt { get; set; }
        public string FactoryMapHex { get; set; } = "";
        public bool MapRestored { get; set; }
        public bool MapChecked { get; set; }
        public int MapChecks { get; set; }
        public int HandBackAttempts { get; set; }
        public long HandBackRetryAt { get; set; }
        public int WheelAttempts { get; set; }
        public int SpyMask { get; set; }

        public string MacroPending { get; set; } = "";
        public string PendingSectorHex { get; set; } = "";
        public int PendingSectorIndex { get; set; }

        public List<string> Pressed { get; set; } = [];
        public List<string> Released { get; set; } = [];

        public static State Load(string? json, DeviceIdentity identity)
        {
            State state;
            if (string.IsNullOrWhiteSpace(json))
                state = new State();
            else
                state = JsonSerializer.Deserialize<State>(json, HubJson.Options) ?? new State();
            state.DeviceIndex = identity.ProductId == 0xC539 ? (byte)0x01 : (byte)0xFF;
            if (identity.ProductId == 0x4085 || state.Name.Contains("G604", StringComparison.OrdinalIgnoreCase))
                state.IdentityConfirmed = true;
            if (!state.IdentityConfirmed && state.NameLength == 0 && state.Name.Length == 0)
                state.NameLength = -1;
            if (!int.TryParse(state.ReportRateMs, out var storedMs) || !IsMouseReportRate(storedMs))
                state.ReportRateMs = "";
            state.MacroPending ??= "";
            state.PendingSectorHex ??= "";
            state.SpyMapHex ??= "";
            state.FactoryMapHex ??= "";
            if (state.FirmwareFn != 1)
            {
                state.FirmwareFn = 1;
                if (string.IsNullOrEmpty(state.Firmware))
                    state.FirmwareTries = 0;
            }

            return state;
        }

        public bool TryIndex(int feature, out byte index) =>
            Features.TryGetValue(feature, out index) && index != 0;

        public string Save() => JsonSerializer.Serialize(this, HubJson.Options);
    }
}

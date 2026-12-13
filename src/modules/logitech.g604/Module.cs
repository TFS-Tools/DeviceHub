using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.G604;

// Logitech G604 (Lightspeed / Bluetooth) over HID++ 2.0.
//
// The module has exactly two mutually exclusive ways to run macros, chosen by the
// profile "storage" setting:
//
//   software  -> the mouse is put in host mode (feature 0x8100 = 1), the button
//                listener (feature 0x8110) is started and told to divert every
//                remappable control, and DeviceHub plays each binding on the PC.
//                The scroll wheel is diverted the same way and replayed as wheel
//                events. Nothing is written to the mouse's flash.
//
//   on Device -> the listener is stopped, the mouse is put in onboard mode
//                (feature 0x8100 = 2) and the active profile sector is written so
//                the mouse plays everything by itself. DeviceHub does not divert or
//                interpret any button while onboard mode is active.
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
        new() { Product = "Logitech G HUB", ImageName = "lghub.exe", Manufacturer = "Logitech" },
        new() { Product = "Logitech G HUB", ImageName = "lghub_agent.exe", Manufacturer = "Logitech" },
        new() { Product = "Logitech G HUB", ImageName = "lghub_system_tray.exe", Manufacturer = "Logitech", BlocksDeviceAccess = false },
        new() { Product = "Logi Options+", ImageName = "logioptionsplus.exe", Manufacturer = "Logitech" },
        new() { Product = "Logi Options+", ImageName = "logioptionsplus_agent.exe", Manufacturer = "Logitech" },
        new() { Product = "Logitech Gaming Software", ImageName = "LCore.exe", Manufacturer = "Logitech" },
        new() { Product = "Logitech Gaming Software", ImageName = "LGS.exe", Manufacturer = "Logitech" },
    ];

    public FeatureCatalog Catalog { get; } = G604Catalog.Build();
    public DeviceLayout Layout { get; } = G604Layout.Build();
    public ModuleCapabilities Capabilities { get; } = G604Facts.Capabilities();

    // HID++ feature ids this module speaks.
    private const int FeatureRoot = 0x0000;
    private const int FeatureName = 0x0005;
    private const int FeatureBattery = 0x1000;
    private const int FeatureWheel = 0x2121;
    private const int FeatureDpi = 0x2201;
    private const int FeatureDeviceInfo = 0x0003;
    private const int FeatureRate = 0x8060;
    private const int FeatureOnboard = 0x8100;
    private const int FeatureSpy = 0x8110;

    // 0x8100 profile mode values (HID++ onboard profiles, as used by Solaar/libratbag).
    private const byte ModeOnboard = 1;
    private const byte ModeHost = 2;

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
        if (!context.PauseRequests && turn.Requests.Count == 0 && Schedule(state, context, turn) is { } request)
            turn.Requests.Add(request);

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
                QueueHandBack(state, turn);
                if (state.Features.TryGetValue(FeatureWheel, out var stopWheel))
                    turn.Requests.Add(Hidpp.Request("wheel-mode-set", state.DeviceIndex, stopWheel, 2, [0x00], "set wheel to native scrolling"));
                state.WheelSettled = false;
                turn.Done = true;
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
            && state.Features.TryGetValue(FeatureDpi, out var dpiIndex))
        {
            turn.Requests.Add(Hidpp.Request("dpi-set", state.DeviceIndex, dpiIndex, 3, [0x00, (byte)(dpi >> 8), (byte)(dpi & 0xFF)], "set dpi"));
            turn.Requests.Add(Hidpp.Request("dpi", state.DeviceIndex, dpiIndex, 2, [0x00], "read dpi"));
        }

        if (context.Action == "dpi-shift" && profile.TryGetProperty("dpiShift", out var shiftElement)
            && shiftElement.TryGetInt32(out var shift) && state.Features.TryGetValue(FeatureDpi, out var shiftIndex))
            turn.Requests.Add(Hidpp.Request("dpi-shift", state.DeviceIndex, shiftIndex, 3, [0x00, (byte)(shift >> 8), (byte)(shift & 0xFF)], "dpi shift"));
        else if (context.Action == "dpi-restore" && wantedDpi && state.Features.TryGetValue(FeatureDpi, out var restoreIndex))
            turn.Requests.Add(Hidpp.Request("dpi", state.DeviceIndex, restoreIndex, 3, [0x00, (byte)(dpi >> 8), (byte)(dpi & 0xFF)], "restore dpi"));

        // Report rate is best effort: a reject or a missing feature never fails the
        // apply and never pauses polling.
        if (wantedRate && !onboard)
            QueueHostRate(context, state, turn, rateMs);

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

        if (!state.Features.TryGetValue(FeatureOnboard, out var modeIndex))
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
                QueueHandBack(state, turn);
            turn.Requests.Add(Hidpp.Request("onboard-mode-set", state.DeviceIndex, modeIndex, 1, [mode], host ? "set host profile mode" : "set onboard profile mode"));
            turn.Requests.Add(Hidpp.Request("onboard-mode", state.DeviceIndex, modeIndex, 2, [], "read onboard mode"));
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
        if (!state.Features.TryGetValue(FeatureOnboard, out var feature))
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
        if (state.OnboardMode == ModeOnboard && state.ActiveProfileIndex == slot)
            turn.Requests.Add(Hidpp.Request("onboard-profile-set", state.DeviceIndex, feature, 3, [0x00, (byte)slot], "reload the active onboard profile"));
        state.MacroPending = "onboard-copy-" + slot;
        state.PendingSectorIndex = slot;
        state.PendingSectorHex = target;
        snapshot.Summary = "Storing the profile in onboard slot " + slot + ".";
        return Finish(state, turn);
    }

    // ----- report rate (best effort) -------------------------------------------------

    private static void QueueHostRate(ModuleContext context, State state, ModuleTurn turn, int rateMs)
    {
        if (!state.Features.TryGetValue(FeatureRate, out var rateIndex))
            return;
        if (state.RateRejected && state.LastWantedRate == rateMs)
            return;
        if (context.Exchanges.Any(item => item.Id == "rate-now" && item.Success))
            return;
        turn.Requests.Add(Hidpp.Request("rate", state.DeviceIndex, rateIndex, 2, [(byte)rateMs], "set report rate"));
        turn.Requests.Add(Hidpp.Request("rate-now", state.DeviceIndex, rateIndex, 1, [], "read report rate"));
        state.LastWantedRate = rateMs;
    }

    // ----- response handling ---------------------------------------------------------

    private static void Consume(State state, ModuleContext context, DeviceSnapshot snapshot, ModuleTurn turn)
    {
        // The receiver reports a (re)connected mouse with HID++ 1.0 notification
        // 0x41. A reconnected mouse has dropped host mode, the listener and the
        // wheel divert, so start over from ping.
        if (state.Phase == "poll" && context.Unsolicited.Any(report => report.Length > 4 && report[0] == 0x10 && report[2] == 0x41))
            Rearm(state, turn, "the mouse reconnected to the receiver");

        foreach (var exchange in context.Exchanges)
        {
            if (!exchange.Success || exchange.Response.Length < 7)
            {
                OnFailedExchange(state, exchange, turn);
                state.ConsecutiveFails++;
                if (state.ConsecutiveFails >= 3 && state.Phase == "poll")
                    Rearm(state, turn, "the mouse stopped answering");
                continue;
            }

            state.ConsecutiveFails = 0;

            var response = exchange.Response;
            if (response.Length > 2 && response[2] is 0x8F or 0xFF)
            {
                var code = response.Length > 5 ? response[5] : (byte)0;
                turn.DebugLines.Add("HID++ error on " + exchange.Id + " code " + code + " " + Convert.ToHexString(response));
                if (exchange.Id == "rate")
                    state.RateRejected = true;
                if (exchange.Id == "battery")
                    state.BatteryNextAt = Environment.TickCount64 + 60000;
                if (exchange.Id is "spy-index" or "battery-index")
                    NoteEarlyMiss(state, exchange.Id);
                if (exchange.Id is "sector-begin" or "sector-write" or "sector-end")
                {
                    state.MacroPending = "";
                    state.MacroRetryAt = Environment.TickCount64 + 20000;
                }
                continue;
            }

            Apply(state, snapshot, turn, exchange);
        }

        ReadSpy(state, context, turn);
    }

    private static void Rearm(State state, ModuleTurn turn, string reason)
    {
        state.Phase = "ping";
        state.ConsecutiveFails = 0;
        state.ReportRateMs = "";
        state.RateReads = 0;
        turn.DebugLines.Add("G604 host pipe re-arms because " + reason + ".");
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
            case "spy-index":
            case "battery-index":
                NoteEarlyMiss(state, exchange.Id);
                break;
            case "onboard-info":
                state.InfoFails++;
                break;
            case "spy-stop":
                state.SpyStopped = true;
                break;
            case "sector-begin":
            case "sector-write":
            case "sector-end":
                state.MacroPending = "";
                state.MacroRetryAt = Environment.TickCount64 + 20000;
                break;
        }

        turn.DebugLines.Add("HID++ " + exchange.Id + " failed: " + exchange.Error);
    }

    private static void Apply(State state, DeviceSnapshot snapshot, ModuleTurn turn, ProtocolExchange exchange)
    {
        var payload = exchange.Response.AsSpan(4);
        switch (exchange.Id)
        {
            case "spy-index" when payload.Length >= 1 && payload[0] != 0:
                state.Features[FeatureSpy] = payload[0];
                state.EarlySpyIndex = true;
                break;
            case "battery-index" when payload.Length >= 1 && payload[0] != 0:
                state.Features[FeatureBattery] = payload[0];
                state.EarlyBatteryIndex = true;
                break;
            case "wheel-index":
                // Resolve the hi-res wheel feature directly (the full feature walk
                // is unreliable on this receiver). Index 0 means unsupported.
                if (payload.Length >= 1 && payload[0] != 0)
                {
                    state.Features[FeatureWheel] = payload[0];
                    turn.DebugLines.Add("G604 wheel feature resolved at index " + payload[0] + ".");
                }
                else
                {
                    state.WheelSettled = true;
                    turn.DebugLines.Add("G604 wheel feature not supported; leaving scrolling native.");
                }
                break;
            case "ping":
                state.Phase = "feature-set";
                state.PingFails = 0;
                state.PingNextAt = 0;
                if (payload.Length > 3)
                    state.Protocol = "HID++ " + payload[2] + "." + payload[3];
                snapshot.Connected = true;
                snapshot.Link = "connected";
                // A (re)connect can silently reset the button-listener map and the
                // wheel mode on the mouse. The receiver on this device reconnects
                // often, so never trust a previous connection's arming: force the
                // listener map and the native-wheel assertion to be re-applied from
                // scratch this connection.
                state.SpyStarted = false;
                state.SpyStopped = false;
                state.SpyMapHex = "";
                state.SpyMapPending = "";
                state.SpyMapVerified = false;
                state.WheelSettled = false;
                state.WheelAttempts = 0;
                state.WheelRetryAt = 0;
                state.WheelIndexTries = 0;
                state.HostModeAttempts = 0;
                state.OnboardMode = 0;
                state.ConsecutiveFails = 0;
                state.InfoFails = 0;
                state.SectorReadFails = 0;
                // A finished dump stays valid across a reconnect (the flash does not
                // change while the link is down), so the Onboard Memory editor keeps
                // its data. Only a partial dump restarts.
                if (!state.DumpComplete)
                {
                    state.ProfileFormat = -1;
                    state.DumpSector = 0;
                    state.DumpOffset = 0;
                    state.DumpBuffer = [];
                    state.SectorHex.Clear();
                    state.CrcVerified = false;
                    state.DumpRetries = 0;
                }
                break;
            case "feature-set-index":
                state.FeatureSetIndex = payload[0];
                state.Phase = "feature-count";
                break;
            case "feature-count":
                state.FeatureCount = payload[0];
                state.FeatureCursor = 0;
                state.Phase = "feature-id";
                break;
            case "feature-id" when payload.Length >= 2:
                var id = (payload[0] << 8) | payload[1];
                state.Features[id] = (byte)state.FeatureCursor;
                state.FeatureCursor++;
                if (state.FeatureCursor >= state.FeatureCount)
                    state.Phase = "poll";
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
            case "spy-map-set":
                state.SpyMapHex = state.SpyMapPending.Length > 0 ? state.SpyMapPending : G604Controls.DivertMapHex();
                state.MapRestored = false;
                state.VerifyAt = Environment.TickCount64 + 5000;
                turn.DebugLines.Add("G604 host pipe set button spy map " + state.SpyMapHex + ".");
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
                    turn.DebugLines.Add("G604 host pipe re-arms because the mouse reset its button map to " + read + ".");
                }

                break;
            case "wheel-mode" when payload.Length >= 1:
                // mode byte bit0 = target: 0 = native HID, 1 = HID++ wheel reports.
                var wasSettled = state.WheelSettled;
                state.WheelModeByte = payload[0];
                state.WheelSettled = state.WheelWanted >= 0 && (payload[0] & 0x01) == (state.WheelWanted & 0x01);
                if (!wasSettled || !state.WheelSettled)
                    turn.DebugLines.Add("G604 wheel feature mode byte 0x" + payload[0].ToString("X2")
                        + " (" + ((payload[0] & 0x01) == 0 ? "native scrolling" : "DeviceHub replays the wheel") + ")"
                        + (wasSettled && !state.WheelSettled ? "; something changed it, setting it again." : "."));
                break;
            case "wheel-mode-set":
                // The read-back that follows decides WheelSettled.
                turn.DebugLines.Add("G604 wheel feature set request acknowledged.");
                break;
            case "sector-end" when state.MacroPending.Length > 0:
                if (state.PendingSectorIndex > 0 && state.PendingSectorIndex < state.SectorHex.Count && state.PendingSectorHex.Length > 0)
                    state.SectorHex[state.PendingSectorIndex] = state.PendingSectorHex;
                state.MacroPending = "";
                turn.DebugLines.Add("G604 profile stored in onboard slot " + state.PendingSectorIndex + ".");
                break;
            case "onboard-mode" when payload.Length >= 1 && payload[0] is ModeOnboard or ModeHost:
                if (state.OnboardMode == ModeHost && payload[0] == ModeOnboard && Listening(state))
                    turn.DebugLines.Add("G604 host pipe re-arms because the mouse fell back to onboard mode.");
                state.OnboardMode = payload[0];
                state.HostModeAttempts = 0;
                snapshot.Values["onboardMode"] = ModeName(state.OnboardMode);
                break;
            case "onboard-mode-set" when payload.Length >= 1 && payload[0] is ModeOnboard or ModeHost:
                state.OnboardMode = payload[0];
                snapshot.Values["onboardMode"] = ModeName(state.OnboardMode);
                // A mode switch can reset the wheel and the listener; arm both again.
                state.WheelSettled = false;
                state.WheelAttempts = 0;
                if (payload[0] == ModeHost)
                {
                    state.SpyMapHex = "";
                    state.SpyStarted = false;
                }

                break;
            case "host-mode" when payload.Length >= 1 && payload[0] == ModeHost:
                state.OnboardMode = ModeHost;
                state.HostModeAttempts = 0;
                snapshot.Values["onboardMode"] = "host";
                // Switching profile mode can reset the listener and the wheel;
                // re-arm both next pass.
                state.SpyMapHex = "";
                state.SpyStarted = false;
                state.WheelSettled = false;
                state.WheelAttempts = 0;
                break;
            case "onboard-profile" when payload.Length >= 2:
                state.ActiveProfileIndex = payload[1] > 0 ? payload[1] : payload[0];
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
            case "fw-index" when payload.Length >= 1 && payload[0] != 0:
                state.Features[FeatureDeviceInfo] = payload[0];
                state.FirmwareTries = 0;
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
        if (!state.Features.TryGetValue(FeatureSpy, out var spy))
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

    // The button listener and the first battery read go out before the rest of the
    // feature walk so the mouse attaches fast. Battery then repeats once a minute.
    private static ProtocolRequest? Schedule(State state, ModuleContext context, ModuleTurn turn)
    {
        var onboard = ProfileWantsOnboard(context);
        if (Attach(state, context, turn, onboard) is { } early)
            return early;
        if (turn.Requests.Count > 0)
            return null;
        if (Connect(state) is { } connect)
            return connect;
        if (onboard)
        {
            // Leave software mode (stop the listener, enter onboard mode) before
            // anything else, so the host never diverts while the mouse plays macros.
            var ready = context.Identity.ProductId != 0xC539 || state.IdentityConfirmed;
            if (ready && state.Phase == "poll" && EnterOnboard(state, turn))
                return null;
            if (DumpStep(state, turn))
                return null;
        }

        if (Maintain(state, context, turn, onboard))
            return null;

        // The wheel follows the mode once the listener is armed / onboard mode is
        // settled. The listener keeps priority so buttons arm fast.
        var wheelReady = context.Identity.ProductId != 0xC539 || state.IdentityConfirmed;
        if (wheelReady && EnsureWheel(state, turn, onboard))
            return null;
        if (!onboard && SyncHostRate(state, context, turn))
            return null;

        // A memory dump would otherwise sit in front of the firmware read for a
        // long time. Ask for the firmware first, then dump. A due listener check
        // with no dump waiting still goes out on this pass.
        if (!onboard && DumpAhead(state) && state.Phase == "poll" && ReadDeviceFacts(state) is { } earlyFacts)
            return earlyFacts;
        if (!onboard && wheelReady && DumpStep(state, turn))
            return null;
        if (!onboard && VerifySoftware(state, turn))
            return null;
        if (state.Phase == "poll" && ReadDeviceFacts(state) is { } facts)
            return facts;

        return Live(state);
    }

    // While energy saving is on, the poll is told the rate to use. Write it
    // here, on the session that already has the mouse, until the mouse reports it.
    private static bool SyncHostRate(State state, ModuleContext context, ModuleTurn turn)
    {
        if (context.HostReportRateMs is not int desired || desired is not (1 or 2 or 4 or 8))
            return false;
        if (state.Phase != "poll" || !state.Features.TryGetValue(FeatureRate, out _))
            return false;
        if (state.ReportRateMs == desired.ToString())
            return false;
        QueueHostRate(context, state, turn, desired);
        return turn.Requests.Count > 0;
    }

    private static ProtocolRequest? Attach(State state, ModuleContext context, ModuleTurn turn, bool onboard)
    {
        if (state.Phase is not ("feature-set" or "feature-count" or "feature-id"))
            return null;

        if (!state.EarlySpyIndex && !state.Features.ContainsKey(FeatureSpy))
        {
            state.EarlySpyIndex = true;
            return Hidpp.Request("spy-index", state.DeviceIndex, 0x00, 0, [0x81, 0x10], "button listener", 800);
        }

        // Firmware does not depend on the button listener. Read it before the
        // rest of the walk so the details page is not waiting on the memory dump.
        if (string.IsNullOrEmpty(state.Firmware) && ReadDeviceFacts(state) is { } facts)
            return facts;

        // Only software mode arms the listener early; onboard mode needs the memory
        // dump first and sets up during the poll phase.
        if (!onboard && state.Features.ContainsKey(FeatureSpy) && !Listening(state) && EnsureListener(state, turn))
            return null;

        if (!state.EarlyBatteryIndex && !state.Features.ContainsKey(FeatureBattery))
        {
            state.EarlyBatteryIndex = true;
            return Hidpp.Request("battery-index", state.DeviceIndex, 0x00, 0, [0x10, 0x00], "battery feature", 800);
        }

        return Live(state);
    }

    private static ProtocolRequest? Connect(State state)
    {
        if (state.Phase == "ping")
        {
            // A sleeping mouse ignores pings; back off so the link and the log stay quiet.
            if (Environment.TickCount64 < state.PingNextAt)
                return null;
            return Hidpp.Request("ping", state.DeviceIndex, 0x00, 1, [0x00, 0x00, 0x00], "ping");
        }
        if (state.Phase == "feature-set")
            return Hidpp.Request("feature-set-index", state.DeviceIndex, 0x00, 0, [0x00, 0x01], "resolve feature set");
        if (state.Phase == "feature-count")
            return Hidpp.Request("feature-count", state.DeviceIndex, state.FeatureSetIndex, 0, [], "feature count");
        if (state.Phase == "feature-id")
            return Hidpp.Request("feature-id", state.DeviceIndex, state.FeatureSetIndex, 1, [(byte)state.FeatureCursor], "feature id");
        if (state.Phase == "poll"
            && !state.IdentityConfirmed
            && state.NameAttempts < 8
            && state.Features.TryGetValue(FeatureName, out var nameFeature)
            && (state.NameLength < 0 || state.NameOffset < state.NameLength))
        {
            state.NameAttempts++;
            if (state.NameLength < 0)
                return Hidpp.Request("name-count", state.DeviceIndex, nameFeature, 0, [], "device name length");
            return Hidpp.Request("name", state.DeviceIndex, nameFeature, 1, [(byte)Math.Min(state.NameOffset, 255)], "device name");
        }

        return null;
    }

    // Read the onboard memory so onboard mode can plan the active profile sector and
    // the Onboard Memory editor can list every slot. Queues a batch of sector reads
    // per poll (into turn) so the dump finishes in a few cycles on this slow receiver
    // link instead of one 16-byte read every couple of polls. Returns true when it
    // queued work.
    private static bool DumpAhead(State state)
    {
        if (state.Phase != "poll" || !state.Features.ContainsKey(FeatureOnboard))
            return false;
        if (state.ProfileFormat < 0)
            return state.InfoFails < 12 && Environment.TickCount64 >= state.InfoRetryAt;
        if (state.DumpComplete || state.SectorSize is < 18 or > 512 || state.SectorCount is < 1 or > 32)
            return false;
        return true;
    }

    private static bool DumpStep(State state, ModuleTurn turn)
    {
        if (state.Phase != "poll")
            return false;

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

        if (!state.Features.TryGetValue(FeatureOnboard, out var onboardIdx))
            return false;

        // The onboard-info read is the gate for the whole dump, so keep retrying it
        // through transient link drops instead of giving up after a couple of misses.
        if (state.ProfileFormat < 0)
        {
            if (state.InfoFails >= 12 || Environment.TickCount64 < state.InfoRetryAt)
                return false;
            state.InfoRetryAt = Environment.TickCount64 + 1500;
            turn.Requests.Add(Hidpp.Request("onboard-info", state.DeviceIndex, onboardIdx, 0, [], "onboard info", 1000));
            return true;
        }

        if (state.DumpComplete)
            return false;
        if (state.SectorSize is < 18 or > 512 || state.SectorCount is < 1 or > 32)
        {
            state.DumpComplete = true;
            return false;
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

        return turn.Requests.Count > 0;
    }

    // Keep the chosen mode in force: software arms the listener. Onboard mode plays
    // the mouse's own memory, which only changes when a profile is copied onto a
    // slot. Returns true when a request was queued.
    private static bool Maintain(State state, ModuleContext context, ModuleTurn turn, bool onboard)
    {
        if (state.Phase != "poll" || Environment.TickCount64 < state.MacroRetryAt)
            return false;
        if (context.Identity.ProductId == 0xC539 && !state.IdentityConfirmed)
            return false;
        if (!state.Features.ContainsKey(FeatureOnboard) && !state.Features.ContainsKey(FeatureSpy))
            return false;
        if (state.MacroPending.Length > 0)
            return false;

        return !onboard && EnsureSoftware(state, context, turn);
    }

    // ----- software (listener) mode --------------------------------------------------

    private static bool EnsureSoftware(State state, ModuleContext context, ModuleTurn turn)
    {
        if (context.ListenerHeard)
        {
            if (state.OnboardMode == 0)
                state.OnboardMode = ModeHost;
            state.SpyStarted = true;
            state.SpyStopped = false;
        }

        if (Listening(state))
            return false;
        return EnsureListener(state, turn);
    }

    private static bool Listening(State state)
    {
        if (!state.Features.ContainsKey(FeatureSpy) || !state.SpyStarted)
            return false;
        if (state.Features.ContainsKey(FeatureOnboard) && state.OnboardMode != ModeHost)
            return false;
        if (!state.SpyMapHex.Equals(G604Controls.DivertMapHex(), StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool EnsureListener(State state, ModuleTurn turn)
    {
        // 1. Put the mouse in host mode so DeviceHub owns the buttons.
        if (state.Features.TryGetValue(FeatureOnboard, out var mode) && state.OnboardMode != ModeHost)
        {
            if (state.OnboardMode == 0 && state.HostModeAttempts < 2)
            {
                state.HostModeAttempts++;
                turn.Requests.Add(Hidpp.Request("onboard-mode", state.DeviceIndex, mode, 2, [], "read onboard mode"));
                return true;
            }

            if (state.HostModeAttempts >= 6)
            {
                // The receiver keeps dropping the mode exchange; arm the listener anyway.
                state.OnboardMode = ModeHost;
            }
            else
            {
                state.HostModeAttempts++;
                turn.Requests.Add(Hidpp.Request("host-mode", state.DeviceIndex, mode, 1, [ModeHost], "set host profile mode"));
                turn.Requests.Add(Hidpp.Request("onboard-mode", state.DeviceIndex, mode, 2, [], "read onboard mode"));
                turn.DebugLines.Add("G604 host pipe is playing the DeviceHub macros.");
                return true;
            }
        }

        if (!state.Features.TryGetValue(FeatureSpy, out var spy))
            return false;

        // 2. Start the button listener.
        if (!state.SpyStarted)
        {
            turn.Requests.Add(Hidpp.Request("spy-start", state.DeviceIndex, spy, 1, [], "start button spy"));
            return true;
        }

        // 3. Remember the mouse's own remap table so leaving software mode can put it back.
        if (state.FactoryMapHex.Length == 0 && state.FactoryReads < 2)
        {
            state.FactoryReads++;
            turn.Requests.Add(Hidpp.Request("spy-map-read", state.DeviceIndex, spy, 3, [], "read button spy map", 800));
            return true;
        }

        // 4. Silence every control DeviceHub plays (left/right stay native).
        var wanted = G604Controls.DivertMapHex();
        if (!state.SpyMapHex.Equals(wanted, StringComparison.OrdinalIgnoreCase))
        {
            state.SpyMapPending = wanted;
            turn.Requests.Add(Hidpp.Request("spy-map-set", state.DeviceIndex, spy, 4, G604Controls.DivertMap(), "set button spy map"));
            turn.DebugLines.Add("G604 host pipe is playing the DeviceHub macros.");
            return true;
        }

        return false;
    }

    // Put the hi-res wheel (0x2121) where the mode needs it. mode byte bit0 =
    // target: 0 = native HID, 1 = HID++ wheel-movement reports.
    //   software: while the button listener owns the controls the firmware drops
    //             native wheel output, so (like G HUB) the wheel is diverted and
    //             DeviceHub replays every notch from the HID read thread.
    //   onboard:  the flash profile plays the wheel natively.
    private static bool EnsureWheel(State state, ModuleTurn turn, bool onboard)
    {
        var wanted = onboard ? 0x00 : 0x01;
        if (state.WheelWanted != wanted)
        {
            state.WheelWanted = wanted;
            state.WheelSettled = false;
            state.WheelAttempts = 0;
        }

        if (state.Phase != "poll" || state.WheelSettled || Environment.TickCount64 < state.WheelRetryAt)
            return false;
        if (!state.Features.TryGetValue(FeatureWheel, out var wheel))
        {
            // Resolve the hi-res wheel feature index via root, since the feature
            // walk often does not reach it on this receiver. Retry a few times
            // because the receiver link drops requests.
            if (state.WheelIndexTries >= 3)
                return false;
            state.WheelIndexTries++;
            turn.Requests.Add(Hidpp.Request("wheel-index", state.DeviceIndex, 0x00, 0, [0x21, 0x21], "hi-res wheel feature", 800));
            return true;
        }

        // The receiver drops requests; keep retrying, but slow down after a few misses.
        state.WheelAttempts++;
        state.WheelRetryAt = Environment.TickCount64 + (state.WheelAttempts >= 3 ? 10000 : 1000);
        turn.Requests.Add(Hidpp.Request("wheel-mode-set", state.DeviceIndex, wheel, 2, [(byte)wanted],
            wanted == 0 ? "set wheel to native scrolling" : "send wheel to DeviceHub"));
        turn.Requests.Add(Hidpp.Request("wheel-mode", state.DeviceIndex, wheel, 1, [], "read wheel mode", 800));
        turn.DebugLines.Add(wanted == 0
            ? "G604 wheel feature set to native scrolling."
            : "G604 wheel feature sends the wheel to DeviceHub.");
        return true;
    }

    // ----- onboard (on-device) mode --------------------------------------------------

    // Stop the listener and switch the mouse into onboard playback. Returns true
    // while a transition request is still outstanding.
    private static bool EnterOnboard(State state, ModuleTurn turn)
    {
        // Switch the mouse into onboard playback FIRST and only stop the software
        // listener once onboard mode is actually confirmed. If the mode switch is
        // flaky, the listener keeps playing the assignments instead of leaving the
        // mouse stranded with nothing active.
        if (state.Features.TryGetValue(FeatureOnboard, out var onboard) && state.OnboardMode != ModeOnboard)
        {
            // Hand the buttons back in the same step: the software map must never
            // sit on top of the flash profile, or those controls go silent.
            QueueHandBack(state, turn);
            turn.Requests.Add(Hidpp.Request("onboard-mode-set", state.DeviceIndex, onboard, 1, [ModeOnboard], "set onboard profile mode"));
            turn.Requests.Add(Hidpp.Request("onboard-mode", state.DeviceIndex, onboard, 2, [], "read onboard mode"));
            turn.DebugLines.Add("G604 host pipe hands the buttons to onboard memory.");
            return true;
        }

        return QueueHandBack(state, turn);
    }

    // Stop the listener and put the mouse's own remap table back, so every
    // button emits natively again. Returns true when requests were queued.
    private static bool QueueHandBack(State state, ModuleTurn turn)
    {
        if (!state.Features.TryGetValue(FeatureSpy, out var spy) || (state.MapRestored && state.SpyStopped))
            return false;
        turn.Requests.Add(Hidpp.Request("spy-stop", state.DeviceIndex, spy, 2, [], "stop button spy"));
        turn.Requests.Add(Hidpp.Request("spy-map-restore", state.DeviceIndex, spy, 4, RestoreMap(state), "give the buttons back to the mouse"));
        state.SpyStarted = false;
        state.SpyStopped = true;
        state.SpyMapHex = "";
        state.MapRestored = true;
        return true;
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
    private static bool VerifySoftware(State state, ModuleTurn turn)
    {
        if (state.Phase != "poll" || !Listening(state) || Environment.TickCount64 < state.VerifyAt)
            return false;
        state.VerifyAt = Environment.TickCount64 + 5000;
        if (!state.Features.TryGetValue(FeatureSpy, out var spy))
            return false;
        if (state.Features.TryGetValue(FeatureOnboard, out var mode))
            turn.Requests.Add(Hidpp.Request("onboard-mode", state.DeviceIndex, mode, 2, [], "check onboard mode", 800));
        turn.Requests.Add(Hidpp.Request("spy-map-check", state.DeviceIndex, spy, 3, [], "check button spy map", 800));
        // The spy has no state read, and the mouse can stop reporting with the map
        // intact (seen while a game was in front). Starting it again is harmless.
        turn.Requests.Add(Hidpp.Request("spy-start", state.DeviceIndex, spy, 1, [], "keep button spy running", 800));
        if (state.WheelSettled && state.Features.TryGetValue(FeatureWheel, out var wheel))
            turn.Requests.Add(Hidpp.Request("wheel-mode", state.DeviceIndex, wheel, 1, [], "check wheel mode", 800));
        return true;
    }

    // A dry read of this G604 returned the firmware from HID++ 0x0003 function 1
    // (entity 0): prefix, major, minor, build. Function 2 is rejected. Function 1
    // is asked first; function 2 remains for the older layout.
    // HID++ 0x8060 function 1 is the live report rate on /mouse/{id}/report_rate.
    private static ProtocolRequest? ReadDeviceFacts(State state)
    {
        if (string.IsNullOrEmpty(state.Firmware) && state.FirmwareTries < 6)
        {
            if (!state.Features.TryGetValue(FeatureDeviceInfo, out var info) || info == 0)
            {
                state.FirmwareTries++;
                return Hidpp.Request("fw-index", state.DeviceIndex, 0x00, 0, [0x00, 0x03], "firmware feature");
            }

            var function = (byte)(state.FirmwareTries % 2 == 0 ? 1 : 2);
            state.FirmwareTries++;
            return Hidpp.Request("firmware", state.DeviceIndex, info, function, [0x00], "read firmware");
        }

        if (string.IsNullOrEmpty(state.ReportRateMs) && state.RateReads < 3
            && state.Features.TryGetValue(FeatureRate, out var rate))
        {
            state.RateReads++;
            return Hidpp.Request("rate-now", state.DeviceIndex, rate, 1, [], "read report rate");
        }

        return null;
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

    private static ProtocolRequest? Live(State state)
    {
        if (state.Phase == "ping")
            return null;
        if (state.Features.TryGetValue(FeatureBattery, out var battery) && battery != 0 && Environment.TickCount64 >= state.BatteryNextAt)
        {
            state.BatteryNextAt = Environment.TickCount64 + 60000;
            return Hidpp.Request("battery", state.DeviceIndex, battery, 0, [], "battery", 800);
        }

        return null;
    }

    private static void NoteEarlyMiss(State state, string id)
    {
        if (id == "spy-index")
            state.EarlySpyIndex = true;
        else if (id == "battery-index")
            state.EarlyBatteryIndex = true;
    }

    // ----- snapshot ------------------------------------------------------------------

    private void Publish(State state, ModuleContext context, DeviceSnapshot snapshot)
    {
        snapshot.Values["featureCount"] = state.Features.Count.ToString();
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
        if (state.Features.TryGetValue(FeatureSpy, out var spyIndex))
            snapshot.Values["spyIndex"] = spyIndex.ToString();
        snapshot.Values["phase"] = state.Phase;
        snapshot.Values["hidQuiet"] = Environment.TickCount64 < state.HidQuietUntil ? "yes" : "no";
        // Diagnostics surfaced into the periodic "Macro watch" log so the real
        // steady-state of the wheel and the listener map is observable even when
        // request responses are drained on a paused pass.
        snapshot.Values["wheelNative"] = state.WheelSettled ? "settled" : "pending";
        snapshot.Values["wheelIndex"] = state.Features.TryGetValue(FeatureWheel, out var wheelIdx) ? "0x" + wheelIdx.ToString("X2") : "?";
        if (state.Features.ContainsKey(FeatureWheel))
            snapshot.Values["wheelFeature"] = wheelIdx.ToString();
        snapshot.Values["wheelMode"] = state.WheelModeByte < 0 ? "?" : "0x" + state.WheelModeByte.ToString("X2");
        snapshot.Values["spyMapOk"] = state.SpyMapHex.Equals(G604Controls.DivertMapHex(), StringComparison.OrdinalIgnoreCase) ? "yes" : "no";
        snapshot.Values["spyMap"] = string.IsNullOrEmpty(state.SpyMapHex) ? "(none)" : state.SpyMapHex;
        snapshot.Values["dumpComplete"] = state.DumpComplete ? "yes" : "no";
        snapshot.Values["dumpDiag"] = "fmt=" + state.ProfileFormat + " info=" + state.InfoFails
            + " onboardIdx=" + (state.Features.TryGetValue(FeatureOnboard, out var obIdx) ? "0x" + obIdx.ToString("X2") : "?")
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
        public byte FeatureSetIndex { get; set; }
        public int FeatureCount { get; set; }
        public int FeatureCursor { get; set; }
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
        public bool EarlySpyIndex { get; set; }
        public bool EarlyBatteryIndex { get; set; }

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
        public bool RateRejected { get; set; }
        public int LastWantedRate { get; set; }

        public int OnboardMode { get; set; }
        public int HostModeAttempts { get; set; }
        public int ActiveProfileIndex { get; set; }

        public bool SpyStarted { get; set; }
        public bool SpyStopped { get; set; }
        public bool SpyMapVerified { get; set; }
        public string SpyMapHex { get; set; } = "";
        public bool WheelSettled { get; set; }
        public int WheelWanted { get; set; } = -1;
        public long WheelRetryAt { get; set; }
        public int ConsecutiveFails { get; set; }
        public int PingFails { get; set; }
        public long PingNextAt { get; set; }
        public long VerifyAt { get; set; }
        public string FactoryMapHex { get; set; } = "";
        public int FactoryReads { get; set; }
        public bool MapRestored { get; set; }
        public int WheelAttempts { get; set; }
        public int WheelIndexTries { get; set; }
        public string SpyMapPending { get; set; } = "";
        public int SpyMask { get; set; }

        public string MacroPending { get; set; } = "";
        public string PendingSectorHex { get; set; } = "";
        public int PendingSectorIndex { get; set; }
        public long MacroRetryAt { get; set; }
        public long HidQuietUntil { get; set; }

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
            state.SpyMapPending ??= "";
            state.FactoryMapHex ??= "";
            if (state.FirmwareFn != 1)
            {
                state.FirmwareFn = 1;
                if (string.IsNullOrEmpty(state.Firmware))
                    state.FirmwareTries = 0;
            }

            return state;
        }

        public string Save() => JsonSerializer.Serialize(this, HubJson.Options);
    }
}

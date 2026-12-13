using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

public sealed record ApplyResult(bool WrittenToDevice, bool Failed, string Text)
{
    public static ApplyResult Applied(string name, IReadOnlyList<string> actions) =>
        new(true, false, "Applied to " + name + ".");

    public static ApplyResult Playing(string name, string profile) =>
        new(true, false, profile + " is on " + name + ".");

    public static ApplyResult Saved(string name) =>
        new(false, false, "Saved for " + name + ". Nothing was written to the device.");

    public static ApplyResult NotApplied(string name, string reason) =>
        new(false, true, "Not applied to " + name + ". " + reason);
}

public sealed class LiveDevice
{
    public required PhysicalHidDevice Hardware { get; set; }
    public required LoadedModule Module { get; init; }
    public required DeviceRecord Record { get; set; }
    public DeviceSnapshot Snapshot { get; set; } = new();
    public string? OpaqueState { get; set; }
    public IProtocolSession? Session { get; set; }
    public bool MonitorReadOnce { get; set; }
    public string? LastError { get; set; }
    public bool CollectionBusy { get; set; }
    public DateTime SilenceSinceUtc { get; set; } = DateTime.UtcNow;
    public bool ShutdownSent { get; set; }
    public int ArmedShutdownMinutes { get; set; }
    public string? ActivitySignature { get; set; }
    public string? PlaybackEndpointId { get; set; }
    public DateTime NextPollUtc { get; set; }
    public bool Present { get; set; } = true;
    public bool VendorHeld { get; set; }
    public bool ModuleActive => Record.Enabled;
    public DateTime QuietLinkPromptUntilUtc { get; set; }
    public List<BatterySample> BatteryHistory { get; } = [];
    // Presses and releases share one queue so a quick tap is never handled release-first.
    public ConcurrentQueue<(string Control, bool Pressed)> PendingInputs { get; } = new();
    public bool CableAttached { get; set; }
    public PhysicalHidDevice? CableHardware { get; set; }
    public bool EnergySleeping { get; set; }
    public bool LightsSleeping { get; set; }
    public bool Hidden { get; set; }
    public bool? LastBoomUp { get; set; }
    public DateTime BoomMuteUtc { get; set; }
    public bool? BoomPending { get; set; }
    public DateTime BoomPendingUtc { get; set; }
    public bool HeadsetOnline { get; set; }
    public bool HeadsetQuiet { get; set; }
    public DateTime LinkDownSinceUtc { get; set; }
    public DateTime MissingSinceUtc { get; set; }
    public DateTime HidRetryUtc { get; set; }
    public int HeadsetWriteMisses { get; set; }
    public DateTime HeadsetWriteMissUtc { get; set; }
    public int MouseSpyMask { get; set; }
    public DateTime LastButtonUtc { get; set; }
    public string LastButton { get; set; } = "";
    public bool SpyHeard { get; set; }
    // Reports read from the mouse since the last macro watch line: button spy,
    // wheel, and everything else keyed by feature index.
    public int SpyReports;
    public int WheelReports;
    public ConcurrentDictionary<string, int> OtherReports { get; } = new();
    public DateTime LastMacroUtc { get; set; }
    public string LastMacroNote { get; set; } = "";
    public int HidTimeouts { get; set; }
}

public sealed class BatterySample
{
    public DateTimeOffset Utc { get; set; }
    public int Percent { get; set; }
}

public sealed partial class HubRuntime : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<LiveDevice> _live = [];
    private ModuleSupervisor? _modules;
    private Task? _loop;
    private Task? _vendorWatch;
    private readonly object _buttonGate = new();
    private byte _headsetButtons;
    private DateTime _wheelDownUtc;
    private bool _wheelLongSent;
    private DateTime _lastMicUtc;
    private DateTime _lastWheelUtc;
    private LiveDevice? _scrollHoldDevice;
    private string _scrollHoldControl = "";
    private long _scrollHoldUntil;
    private int _scrollHoldGate;
    private string _scrollToggleKey = "";
    private long _scrollToggleAt;
    private DateTime _nextEnumUtc;
    private DateTime _macroWatchUtc;
    private DateTime _uiPulseUtc;
    private DateTime _energyUtc;
    private string? _viewInstance;
    private string? _viewTab;
    private readonly Dictionary<string, string> _gpuFollowTemp = new(StringComparer.OrdinalIgnoreCase);
    public AppSettings Settings { get; private set; } = new();
    public IReadOnlyList<LiveDevice> Devices => _live;
    public IReadOnlyList<LoadedModule> Modules => _modules?.Modules ?? [];
    public List<VendorConflict> Conflicts { get; } = [];
    public string? HostError => _modules?.HostError;
    public bool CaptureActive { get; set; }
    public event Action? Changed;
    public event Action? HostActionsReady;

    public string? PendingPrompt { get; private set; }
    public string? PendingAdoptFrom { get; private set; }
    public string? PendingAdoptTo { get; private set; }
    public bool NeedsClaimReview => !Settings.General.DevicesReviewed && _live.Any(item => !IsUserIgnored(item.Record.InstanceId));
    private readonly Dictionary<string, DateTimeOffset> _autoSwitchAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _deviceIo = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _conflictGate = new();

    public async Task StartAsync()
    {
        Settings = SettingsStore.Load();
        HubLog.Start(Settings.Logging);
        HostService.EnsureRunning();
        ForgetIgnoredDevices();
        StartupRegistration.Apply(Settings.General.StartWithWindows, Settings.General.StartMinimized);
        _modules = new ModuleSupervisor();
        await _modules.StartAsync(_stop.Token).ConfigureAwait(false);
        LoadShellWorkers();
        _loop = Task.Run(() => Loop(_stop.Token));
        _vendorWatch = Task.Run(() => WatchVendorSoftware(_stop.Token));
        Serilog.Log.Information("DeviceHub runtime started.");
    }

    // The code shell starts empty. A module's background code is loaded only
    // when that module is installed.
    private void LoadShellWorkers()
    {
        if (_modules is null)
            return;
        var workers = _modules.Modules.Where(module => !string.IsNullOrWhiteSpace(module.Capabilities.ShellWorker)).ToList();
        if (workers.Count == 0)
            return;
        CodeShellClient.Ensure();
        foreach (var module in workers)
            CodeShellClient.Load(module.ModuleId, module.AssemblyPath, module.Capabilities.ShellWorker);
    }

    public void NoteView(string? instanceId, string? tab)
    {
        _viewInstance = instanceId;
        _viewTab = tab;
    }

    private static string SystemSection(string? tab) => tab switch
    {
        "Memory" => "memory",
        "Board" => "board",
        "System" => "os",
        "S.M.A.R.T." => "disks",
        _ => "cpu",
    };

    private static int? HostEnergyRate(LiveDevice device, ProfileDocument? profile)
    {
        if (!device.Module.Caps().HostEnergy || !MouseEnergy.Enabled(profile) || MouseEnergy.Onboard(profile))
            return null;
        var ms = MouseEnergy.EffectiveRateMs(profile, ForegroundProcess.WantsFullRate());
        return ms is 1 or 2 or 4 or 8 ? ms : null;
    }

    // The poll already owns the mouse. Ask for one as soon as the wanted rate
    // changes; the normal poll interval retries it after that.
    private readonly Dictionary<string, int> _energyWanted = new(StringComparer.OrdinalIgnoreCase);

    private void MaybeEnergyRates()
    {
        if (DateTime.UtcNow < _energyUtc)
            return;
        _energyUtc = DateTime.UtcNow.AddMilliseconds(400);
        foreach (var device in _live)
        {
            if (!device.Module.Caps().HostEnergy || !device.ModuleActive || !device.Present)
                continue;
            var ms = HostEnergyRate(device, ActiveProfile(device));
            var id = device.Record.InstanceId;
            if (ms is null)
            {
                _energyWanted.Remove(id);
                continue;
            }

            if (_energyWanted.TryGetValue(id, out var wanted) && wanted == ms.Value)
                continue;
            _energyWanted[id] = ms.Value;
            if (device.Snapshot.Values.TryGetValue("reportRateMs", out var shown) && shown == ms.Value.ToString())
                continue;
            device.NextPollUtc = DateTime.UtcNow;
        }
    }

    public void Save() => SettingsStore.Save(Settings);

    public LiveDevice? Find(string instanceId) => _live.FirstOrDefault(item => item.Record.InstanceId == instanceId);

    public IReadOnlyList<LiveDevice> LinkCandidates(LiveDevice device) =>
        _live.Where(item =>
            item.Module.ModuleId.Equals(device.Module.ModuleId, StringComparison.OrdinalIgnoreCase)
            && !item.Record.InstanceId.Equals(device.Record.InstanceId, StringComparison.OrdinalIgnoreCase)
            && !item.Module.IsSystem()).ToList();

    public IReadOnlyList<LiveDevice> LinkedMembers(LiveDevice device)
    {
        if (string.IsNullOrWhiteSpace(device.Record.LinkGroupId))
            return [];
        return _live.Where(item =>
            item.Record.LinkGroupId.Equals(device.Record.LinkGroupId, StringComparison.OrdinalIgnoreCase)
            && !item.Record.InstanceId.Equals(device.Record.InstanceId, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public bool IsLinkSecondary(LiveDevice device)
    {
        if (string.IsNullOrWhiteSpace(device.Record.LinkGroupId))
            return false;
        var group = _live
            .Where(item => item.Record.LinkGroupId.Equals(device.Record.LinkGroupId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => item.Record.LinkPrimary)
            .ThenBy(item => item.Record.InstanceId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return group.Count > 1 && group[0].Record.InstanceId != device.Record.InstanceId;
    }

    public void LinkDevices(IReadOnlyList<string> instanceIds)
    {
        var devices = instanceIds
            .Select(Find)
            .Where(item => item is not null)
            .Cast<LiveDevice>()
            .Where(item => !item.Module.IsSystem())
            .ToList();
        if (devices.Count < 2)
            return;
        var moduleId = devices[0].Module.ModuleId;
        if (devices.Any(item => !item.Module.ModuleId.Equals(moduleId, StringComparison.OrdinalIgnoreCase)))
            return;
        var group = Guid.NewGuid().ToString("N");
        for (var i = 0; i < devices.Count; i++)
        {
            devices[i].Record.LinkGroupId = group;
            devices[i].Record.LinkPrimary = i == 0;
            if (i > 0)
                CopyLinkedSettings(devices[0], devices[i]);
        }

        Save();
        Touch();
    }

    public void UnlinkDevice(string instanceId)
    {
        var device = Find(instanceId);
        if (device is null || string.IsNullOrWhiteSpace(device.Record.LinkGroupId))
            return;
        var group = device.Record.LinkGroupId;
        device.Record.LinkGroupId = "";
        device.Record.LinkPrimary = false;
        var rest = _live.Where(item => item.Record.LinkGroupId.Equals(group, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rest.Count <= 1)
        {
            foreach (var item in rest)
            {
                item.Record.LinkGroupId = "";
                item.Record.LinkPrimary = false;
            }
        }
        else if (!rest.Any(item => item.Record.LinkPrimary))
            rest[0].Record.LinkPrimary = true;
        Save();
        Touch();
    }

    public void UnlinkGroup(string instanceId)
    {
        var device = Find(instanceId);
        if (device is null || string.IsNullOrWhiteSpace(device.Record.LinkGroupId))
            return;
        var group = device.Record.LinkGroupId;
        foreach (var item in _live.Where(live => live.Record.LinkGroupId.Equals(group, StringComparison.OrdinalIgnoreCase)))
        {
            item.Record.LinkGroupId = "";
            item.Record.LinkPrimary = false;
        }

        Save();
        Touch();
    }

    public bool IsSplit(LiveDevice device, string key) => Split(device, key);

    public void SetSplit(string instanceId, string key, bool split)
    {
        var device = Find(instanceId);
        if (device is null || string.IsNullOrWhiteSpace(key))
            return;
        var group = string.IsNullOrWhiteSpace(device.Record.LinkGroupId)
            ? [device]
            : _live.Where(item => item.Record.LinkGroupId.Equals(device.Record.LinkGroupId, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var member in group)
        {
            member.Record.SplitSettings ??= [];
            var has = member.Record.SplitSettings.Contains(key, StringComparer.OrdinalIgnoreCase);
            if (split && !has)
                member.Record.SplitSettings.Add(key);
            if (!split && has)
                member.Record.SplitSettings.RemoveAll(item => item.Equals(key, StringComparison.OrdinalIgnoreCase));
        }

        if (!split)
        {
            var primary = group.FirstOrDefault(item => item.Record.LinkPrimary) ?? device;
            foreach (var member in group)
            {
                if (member.Record.InstanceId != primary.Record.InstanceId)
                    CopyOne(primary, member, key);
            }
        }

        Save();
        Touch();
    }

    private static bool SettingAction(string action) =>
        !string.IsNullOrWhiteSpace(action) && action is not ("apply" or "monitor");

    private static bool Split(LiveDevice device, string key) =>
        device.Record.SplitSettings?.Contains(key, StringComparer.OrdinalIgnoreCase) == true;

    private static void CopyOne(LiveDevice from, LiveDevice to, string key)
    {
        var source = ProfileLibrary.Load(from.Record.InstanceId, from.Record.ActiveProfileId);
        var dest = ProfileLibrary.Load(to.Record.InstanceId, to.Record.ActiveProfileId);
        if (source is null || dest is null || !source.Settings.TryGetValue(key, out var value))
            return;
        dest.Settings[key] = JsonSerializer.Deserialize<JsonElement>(value.GetRawText());
        ProfileLibrary.Save(to.Record.InstanceId, dest);
    }

    private static void CopyLinkedSettings(LiveDevice from, LiveDevice to)
    {
        var source = ProfileLibrary.Load(from.Record.InstanceId, from.Record.ActiveProfileId);
        var dest = ProfileLibrary.Load(to.Record.InstanceId, to.Record.ActiveProfileId);
        if (source is null || dest is null)
            return;
        foreach (var pair in source.Settings)
        {
            if (Split(from, pair.Key) || Split(to, pair.Key))
                continue;
            dest.Settings[pair.Key] = JsonSerializer.Deserialize<JsonElement>(pair.Value.GetRawText());
        }
        ProfileLibrary.Save(to.Record.InstanceId, dest);
        to.Record.Dirty = true;
    }

    public async Task SetEnabledAsync(string instanceId, bool enabled)
    {
        var device = Find(instanceId);
        if (device is null)
            return;
        if (!enabled && device.Module.IsMouse())
            await StopMouseListenerAsync(device).ConfigureAwait(true);
        device.Record.Enabled = enabled;
        if (!enabled)
        {
            ReleaseDevice(device, "Module off. Device released.");
        }
        else if (TryAcquireSession(device, out var error))
        {
            device.LastError = null;
            device.VendorHeld = false;
            if (device.Module.UsesHid())
                Serilog.Log.Information("Locked {Instance} HID because the module is on", device.Record.InstanceId);
        }
        else
        {
            device.LastError = error;
            Serilog.Log.Warning("Could not lock {Instance} HID: {Error}", device.Record.InstanceId, error);
        }

        Save();
        Touch();
    }

    private async Task StopMouseListenerAsync(LiveDevice device)
    {
        if (_modules is null || device.Session is not { IsOpen: true })
            return;
        var turn = await _modules.ApplyAsync(device.Module.ModuleId, new ModuleContext
        {
            Identity = ToIdentity(device),
            OpaqueState = device.OpaqueState,
            Action = "listener-stop",
        }, CancellationToken.None).ConfigureAwait(true);
        if (turn is null)
            return;
        if (device.Session is { IsOpen: true })
        {
            foreach (var request in turn.Requests)
                device.Session.Transact(request);
        }

        device.SpyHeard = false;

        if (!string.IsNullOrWhiteSpace(turn.OpaqueState))
            device.OpaqueState = turn.OpaqueState;
    }

    public void SetShowHiddenDevices(bool show)
    {
        Settings.General.ShowHiddenDevices = show;
        Save();
        RefreshDevices();
        Touch();
    }

    public bool IsSelectorHidden(string instanceId) =>
        Settings.General.SelectorHidden.Contains(instanceId, StringComparer.OrdinalIgnoreCase);

    public void SetSelectorHidden(string instanceId, bool hidden)
    {
        Settings.General.SelectorHidden.RemoveAll(item => item.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        if (hidden)
            Settings.General.SelectorHidden.Add(instanceId);
        Save();
        Touch();
    }

    public void ReorderSelector(string fromId, string toId)
    {
        if (string.Equals(fromId, toId, StringComparison.OrdinalIgnoreCase))
            return;
        var order = OrderIds(_live.Select(item => item.Record.InstanceId), Settings.General.DeviceOrder).ToList();
        var from = order.FindIndex(item => item.Equals(fromId, StringComparison.OrdinalIgnoreCase));
        var to = order.FindIndex(item => item.Equals(toId, StringComparison.OrdinalIgnoreCase));
        if (from < 0 || to < 0)
            return;
        order.RemoveAt(from);
        if (to > from)
            to--;
        order.Insert(to, fromId);
        Settings.General.DeviceOrder = order;
        Save();
        Touch();
    }

    public IEnumerable<LiveDevice> DevicesForSelector()
    {
        var show = Settings.General.ShowHiddenDevices;
        var items = _live.Where(item =>
            show || (!IsHidden(item) && !IsSelectorHidden(item.Record.InstanceId) && !IsLinkSecondary(item)));
        var order = OrderIds(items.Select(item => item.Record.InstanceId), Settings.General.DeviceOrder);
        var rank = order
            .Select((id, index) => (id, index))
            .ToDictionary(item => item.id, item => item.index, StringComparer.OrdinalIgnoreCase);
        return items.OrderBy(item => rank.TryGetValue(item.Record.InstanceId, out var index) ? index : int.MaxValue)
            .ThenBy(item => item.Record.Nickname, StringComparer.OrdinalIgnoreCase);
    }

    public static List<string> OrderIds(IEnumerable<string> ids, IReadOnlyList<string>? order)
    {
        var remaining = ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var ranked = new List<string>();
        foreach (var id in order ?? [])
        {
            var match = remaining.FirstOrDefault(item => item.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                continue;
            ranked.Add(match);
            remaining.Remove(match);
        }

        ranked.AddRange(remaining);
        return ranked;
    }

    public void RestoreInstance(string instanceId)
    {
        Settings.General.IgnoredInstances.RemoveAll(item => item.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        var device = Find(instanceId);
        if (device is not null)
        {
            device.Hidden = false;
            device.Record.Enabled = true;
        }

        Save();
        RefreshDevices();
        Touch();
    }

    public bool IsHidden(LiveDevice device) =>
        device.Hidden
        || IsUserIgnored(device.Record.InstanceId)
        || DeviceNaming.IsVendorVirtualHid(device.Record.VendorId, device.Record.ProductId, device.Record.Product, device.Record.Nickname, device.Record.InstanceId)
        || (device.Module.IsHiddenCableRecord(device.Record, Settings.Devices));

    public void SetNickname(string instanceId, string nickname)
    {
        var device = Find(instanceId);
        if (device is null)
            return;
        device.Record.Nickname = nickname;
        Save();
        Touch();
    }

    public IReadOnlyList<ProfileDocument> Profiles(string instanceId) => ProfileLibrary.List(instanceId);

    public ProfileDocument? ActiveProfile(LiveDevice device) =>
        ProfileLibrary.Load(device.Record.InstanceId, device.Record.ActiveProfileId);

    public ProfileDocument CreateProfile(string instanceId, string name)
    {
        var device = Find(instanceId) ?? throw new InvalidOperationException("Device is not connected.");
        var profile = new ProfileDocument
        {
            Id = Guid.NewGuid().ToString("N"),
            ModuleId = device.Module.ModuleId,
            Name = string.IsNullOrWhiteSpace(name) ? "Profile" : name,
        };
        var current = ActiveProfile(device);
        if (current is not null)
            profile.Settings = new Dictionary<string, JsonElement>(current.Settings, StringComparer.OrdinalIgnoreCase);
        ProfileLibrary.Save(instanceId, profile);
        device.Record.ProfileOrder.Add(profile.Id);
        Save();
        Touch();
        return profile;
    }

    public ProfileDocument DuplicateProfile(string instanceId, string profileId)
    {
        var source = ProfileLibrary.Load(instanceId, profileId) ?? throw new InvalidOperationException("Profile is missing.");
        source.Id = Guid.NewGuid().ToString("N");
        source.Name += " copy";
        source.Activation = "manual";
        ProfileLibrary.Save(instanceId, source);
        Find(instanceId)?.Record.ProfileOrder.Add(source.Id);
        Save();
        Touch();
        return source;
    }

    public void RenameProfile(string instanceId, string profileId, string name)
    {
        var profile = ProfileLibrary.Load(instanceId, profileId) ?? throw new InvalidOperationException("Profile is missing.");
        profile.Name = name;
        ProfileLibrary.Save(instanceId, profile);
        Touch();
    }

    public string? DeleteProfile(string instanceId, string profileId)
    {
        var device = Find(instanceId);
        var count = ProfileLibrary.List(instanceId).Count;
        if (!ProfileLibrary.TryDelete(instanceId, profileId, count, out var error))
            return error;
        device?.Record.ProfileOrder.Remove(profileId);
        if (device?.Record.ActiveProfileId == profileId)
            device.Record.ActiveProfileId = device.Record.ProfileOrder.FirstOrDefault() ?? "";
        Save();
        Touch();
        return null;
    }

    public async Task<ApplyResult> SwitchProfileAsync(string instanceId, string profileId)
    {
        var device = Find(instanceId);
        if (device is null)
            return ApplyResult.NotApplied("that device", "Device is not connected.");
        var previous = device.Record.ActiveProfileId;
        device.Record.ActiveProfileId = profileId;
        var result = await ApplyActiveAsync(device).ConfigureAwait(false);
        if (result.Failed)
        {
            device.Record.ActiveProfileId = previous;
            Serilog.Log.Warning("Profile apply failed for {Instance}: {Error}", instanceId, result.Text);
        }
        else
        {
            device.Record.Dirty = false;
            Serilog.Log.Information("Active profile for {Instance} is {Profile}", instanceId, profileId);
        }

        Save();
        Touch();
        if (result.Failed)
            return result;
        var profile = ProfileLibrary.Load(instanceId, profileId);
        return ApplyResult.Playing(device.Record.Nickname, profile?.Name ?? "Profile");
    }

    public void UpdateSetting(string instanceId, string key, JsonElement value)
    {
        var device = Find(instanceId);
        if (device is null)
            return;
        var profile = ActiveProfile(device);
        if (profile is null)
            return;
        profile.Settings[key] = value;
        ProfileLibrary.Save(instanceId, profile);
        device.Record.Dirty = true;
        foreach (var peer in LinkedMembers(device))
            CopyLinkedSettings(device, peer);
        Save();
    }

    public Task<ApplyResult> ApplyActiveAsync(LiveDevice device) => ApplyActiveAsync(device, "apply");

    public async Task<ApplyResult> ApplyActiveAsync(LiveDevice device, string action)
    {
        if (QueuesApplies(device))
            return await ApplyQueuedAsync(device, action).ConfigureAwait(false);
        var result = await ApplyActiveCore(device, action).ConfigureAwait(false);
        foreach (var peer in LinkedMembers(device))
        {
            if (SettingAction(action) && (Split(device, action) || Split(peer, action)))
                continue;
            CopyLinkedSettings(device, peer);
            await ApplyActiveCore(peer, action).ConfigureAwait(false);
        }

        return result;
    }

    // Store a whole profile in one of the device's onboard memory slots. The
    // module receives that profile (not the active one) with "onboardCopySlot".
    public Task<ApplyResult> CopyProfileToOnboardAsync(LiveDevice device, string profileId, int slot)
    {
        var source = ProfileLibrary.Load(device.Record.InstanceId, profileId);
        if (source is null)
            return Task.FromResult(ApplyResult.NotApplied(device.Record.Nickname, "Profile is missing."));
        var copy = new ProfileDocument
        {
            SchemaVersion = source.SchemaVersion,
            ModuleId = source.ModuleId,
            Id = source.Id,
            Name = source.Name,
            Settings = new Dictionary<string, JsonElement>(source.Settings, StringComparer.OrdinalIgnoreCase)
            {
                ["onboardCopySlot"] = JsonSerializer.SerializeToElement(slot),
            },
        };
        return ApplyActiveCore(device, "onboard-copy", copy);
    }

    private async Task<ApplyResult> ApplyActiveCore(LiveDevice device, string action, ProfileDocument? profileOverride = null)
    {
        var name = device.Record.Nickname;
        if (_modules is null)
            return ApplyResult.NotApplied(name, HostError ?? "The module host is not running.");
        Serilog.Log.Information("Apply {Action} to {Instance} {Name}", action, device.Record.InstanceId, name);
        if (device.Module.IsHeadset() && device.HidRetryUtc > DateTime.UtcNow)
        {
            if (device.Session is { IsOpen: true })
                return ApplyResult.NotApplied(name, "The headset link is busy. Writes are paused.");
            device.HidRetryUtc = default;
        }
        if (!AllowsWrites(device))
            return ApplyResult.NotApplied(name, "Cooler and GPU writes stay off.");
        if (!TryAcquireSession(device, out var hold))
        {
            Serilog.Log.Warning("Apply {Action} could not open HID: {Hold}", action, hold);
                    return ApplyResult.NotApplied(name, hold ?? "No device session is open.");
        }

        var io = DeviceIo(device);
        await io.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
        var profile = profileOverride ?? ActiveProfile(device);
        var profileJson = profileOverride is not null
            ? JsonSerializer.Serialize(profileOverride, HubJsonOptions.Indented)
            : ProfileJsonForApply(device, profile);
        var context = new ModuleContext
        {
            Identity = ToIdentity(device),
            ProfileJson = profileJson,
            OpaqueState = device.OpaqueState,
            Action = action,
            DeveloperMode = Settings.Security.DeveloperMode,
        };
        if (device.Module.IsHeadset())
            device.QuietLinkPromptUntilUtc = DateTime.UtcNow.AddSeconds(4);
        var written = new List<string>();

        for (var round = 0; round < 12; round++)
        {
            var turn = await _modules.ApplyAsync(device.Module.ModuleId, context, _stop.Token).ConfigureAwait(false);
            if (turn is null)
                return ApplyResult.NotApplied(name, "Module host did not answer.");
            if (!string.IsNullOrEmpty(turn.BackupDocument))
            {
                ProfileLibrary.WriteBackup(device.Record.InstanceId, turn.BackupDocument);
                if (turn.CommitBackupBeforeSend)
                    Serilog.Log.Information("Backup committed before write for {Instance}", device.Record.InstanceId);
            }

            device.OpaqueState = turn.OpaqueState ?? device.OpaqueState;
            if (turn.Snapshot is not null)
                AbsorbTelemetry(device.Snapshot, turn.Snapshot);
                if (device.Module.IsMonitor())
                    StampMonitorPaths(device);
            if (turn.Failed)
            {
                if (turn.RestoreBackup)
                {
                    var backup = ProfileLibrary.LatestBackup(device.Record.InstanceId);
                    Serilog.Log.Warning("Apply failed for {Instance}. Latest backup is {Path}", device.Record.InstanceId, backup ?? "(none)");
                }

                return ApplyResult.NotApplied(name, turn.Error ?? "Apply failed.");
            }

            if (turn.Requests.Count > 0)
            {
                if (device.Session is null)
                    return ApplyResult.NotApplied(name, device.LastError ?? "No device session is open.");
                var next = await ExecuteAsync(device, turn.Requests).ConfigureAwait(false);
                context.Exchanges.AddRange(next);
                context.OpaqueState = device.OpaqueState;
                for (var i = 0; i < turn.Requests.Count; i++)
                {
                    var exchange = context.Exchanges.ElementAtOrDefault(i);
                    if (exchange is null || !exchange.Success || HidppRejected(device, exchange.Response))
                    {
                        if (turn.Requests[i].Id.StartsWith("sector", StringComparison.Ordinal))
                        {
                            Serilog.Log.Warning("Onboard sector step {Purpose} failed: {Error}", turn.Requests[i].Purpose, exchange?.Error ?? "rejected");
                            continue;
                        }

                        return ApplyResult.NotApplied(name, exchange?.Error ?? "The device rejected " + turn.Requests[i].Purpose + ".");
                    }
                    written.Add(turn.Requests[i].Purpose);
                }
            }

            if (turn.Done || turn.Requests.Count == 0)
            {
                if (device.Module.Caps().BoomMute && !action.Equals("mic-mute", StringComparison.OrdinalIgnoreCase))
                    ApplyStoredMicrophoneMute(device);
                var layoutError = ApplyHeadsetLayout(device, action, written);
                if (layoutError is not null)
                    return ApplyResult.NotApplied(name, layoutError);
                if (written.Count == 0)
                    return ApplyResult.Saved(name);
                if (action == "apply" && ActiveProfile(device) is { } playing)
                    return ApplyResult.Playing(name, playing.Name);
                return ApplyResult.Applied(name, written);
            }
        }

        return ApplyResult.NotApplied(name, "Apply did not finish.");
        }
        finally
        {
            io.Release();
            ReleaseTransientSession(device);
        }
    }

    private SemaphoreSlim DeviceIo(LiveDevice device) =>
        _deviceIo.GetOrAdd(device.Record.InstanceId, _ => new SemaphoreSlim(1, 1));

    public async Task<bool> WriteOutputsAsync(LiveDevice device, IReadOnlyList<ProtocolRequest> requests)
    {
        if (requests.Count == 0 || !AllowsWrites(device) || !TryAcquireSession(device, out _))
            return false;
        try
        {
            var exchanges = await ExecuteAsync(device, requests).ConfigureAwait(false);
            return exchanges.All(item => item.Success);
        }
        finally
        {
            ReleaseTransientSession(device);
        }
    }

    private static bool HidppRejected(LiveDevice device, byte[] response) =>
        device.Module.UsesHid()
        && response.Length > 2
        && response[0] is 0x10 or 0x11 or 0x12
        && response[2] is 0x8F or 0xFF;

    private static void AbsorbTelemetry(DeviceSnapshot live, DeviceSnapshot incoming)
    {
        if (incoming.BatteryPercent is int battery)
            live.BatteryPercent = battery;
        if (!string.IsNullOrWhiteSpace(incoming.BatteryStatus))
            live.BatteryStatus = incoming.BatteryStatus;
        if (!string.IsNullOrWhiteSpace(incoming.Firmware))
            live.Firmware = incoming.Firmware;
        if (incoming.Connected)
        {
            live.Connected = true;
            if (!string.IsNullOrWhiteSpace(incoming.Link) && incoming.Link != "disconnected")
                live.Link = incoming.Link;
        }

        foreach (var pair in incoming.Values)
        {
            if (string.IsNullOrWhiteSpace(pair.Value))
                continue;
            live.Values[pair.Key] = pair.Value;
        }
    }

    public async Task IdentifyAsync(string instanceId)
    {
        var device = Find(instanceId);
        if (device is null || _modules is null || !AllowsWrites(device))
            return;
        if (!TryAcquireSession(device, out _))
            return;
        try
        {
            var turn = await _modules.ApplyAsync(device.Module.ModuleId, new ModuleContext
            {
                Identity = ToIdentity(device),
                Action = "identify",
                OpaqueState = device.OpaqueState,
            }, _stop.Token).ConfigureAwait(false);
            if (turn?.Requests.Count > 0)
                await ExecuteAsync(device, turn.Requests).ConfigureAwait(false);
            PendingPrompt = device.Record.Nickname + " — " + (turn?.Snapshot?.Summary ?? "identify");
            Touch();
        }
        finally
        {
            ReleaseTransientSession(device);
        }
    }

    public void CopyAllProfiles(string fromInstance, string toInstance)
    {
        var from = Find(fromInstance);
        var to = Find(toInstance);
        if (from is null || to is null || from.Module.ModuleId != to.Module.ModuleId)
            throw new InvalidOperationException("Copy stays inside one module.");
        var activeName = ActiveProfile(from)?.Name;
        foreach (var profile in ProfileLibrary.List(fromInstance))
        {
            var copy = JsonSerializer.Deserialize<ProfileDocument>(JsonSerializer.Serialize(profile, HubJsonOptions.Indented), HubJsonOptions.Indented);
            if (copy is null)
                continue;
            copy.Id = Guid.NewGuid().ToString("N");
            ProfileLibrary.Save(toInstance, copy);
            to.Record.ProfileOrder.Add(copy.Id);
            if (activeName is not null && copy.Name == activeName)
                to.Record.ActiveProfileId = copy.Id;
        }

        if (string.IsNullOrWhiteSpace(to.Record.ActiveProfileId))
            to.Record.ActiveProfileId = to.Record.ProfileOrder.FirstOrDefault() ?? "";
        Save();
        Touch();
    }

    public void IgnoreInstance(string instanceId)
    {
        if (!Settings.General.IgnoredInstances.Contains(instanceId, StringComparer.OrdinalIgnoreCase))
            Settings.General.IgnoredInstances.Add(instanceId);
        var live = Find(instanceId);
        if (live is not null)
        {
            live.Session?.Dispose();
            _live.Remove(live);
        }

        ClearAdoptIf(instanceId);
        Save();
        Touch();
    }

    public void FinishClaimReview()
    {
        Settings.General.DevicesReviewed = true;
        Save();
        Touch();
    }

    public void AdoptDevice(string fromInstance, string toInstance)
    {
        CopyAllProfiles(fromInstance, toInstance);
        var from = Find(fromInstance);
        if (from is not { Present: true })
            IgnoreInstance(fromInstance);
        ClearAdopt();
        Settings.General.DevicesReviewed = true;
        Save();
        Touch();
    }

    public void DismissAdopt()
    {
        if (!string.IsNullOrWhiteSpace(PendingAdoptTo))
            IgnoreInstance(PendingAdoptTo);
        ClearAdopt();
        Save();
        Touch();
    }

    public string CloseVendorSoftware(string manufacturer)
    {
        var closed = 0;
        foreach (var group in Conflicts.Where(item => item.Manufacturer.Equals(manufacturer, StringComparison.OrdinalIgnoreCase)).GroupBy(item => item.Pid))
        {
            try
            {
                using var process = Process.GetProcessById(group.Key);
                process.CloseMainWindow();
                if (!process.WaitForExit(1500))
                    process.Kill(entireProcessTree: true);
                closed++;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Could not close {Product}", group.First().Product);
            }
        }

        return closed == 0 ? "Nothing was closed." : "Asked " + manufacturer + " to close.";
    }

    private void ClearAdoptIf(string instanceId)
    {
        if (string.Equals(PendingAdoptFrom, instanceId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(PendingAdoptTo, instanceId, StringComparison.OrdinalIgnoreCase))
            ClearAdopt();
    }

    private void ClearAdopt()
    {
        PendingAdoptFrom = null;
        PendingAdoptTo = null;
    }

    public void ExportProfile(string instanceId, string profileId, string path)
    {
        var profile = ProfileLibrary.Load(instanceId, profileId) ?? throw new InvalidOperationException("Profile is missing.");
        File.WriteAllText(path, JsonSerializer.Serialize(profile, HubJsonOptions.Indented));
    }

    public string? ImportProfile(string instanceId, string path)
    {
        var device = Find(instanceId) ?? throw new InvalidOperationException("Device is not connected.");
        var profile = JsonSerializer.Deserialize<ProfileDocument>(File.ReadAllText(path), HubJsonOptions.Indented)
            ?? throw new InvalidDataException("Profile file is empty.");
        if (profile.SchemaVersion != 1 || profile.ModuleId != device.Module.ModuleId)
            return "The profile schema or module does not match this device.";
        profile.Id = Guid.NewGuid().ToString("N");
        ProfileLibrary.Save(instanceId, profile);
        device.Record.ProfileOrder.Add(profile.Id);
        Save();
        Touch();
        return null;
    }

    public IReadOnlyList<ManufacturerImportItem> ScanManufacturerSettings(string instanceId)
    {
        var device = Find(instanceId);
        return device is null ? [] : ManufacturerImport.Scan(device.Module.ModuleId, device.Module.Caps().ImportKind);
    }

    public string ImportManufacturerItems(string instanceId, IEnumerable<string> ids)
    {
        var device = Find(instanceId) ?? throw new InvalidOperationException("Device is not connected.");
        var wanted = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return "Nothing was selected.";
        var planned = ManufacturerImport.Plan(ManufacturerImport.Scan(device.Module.ModuleId, device.Module.Caps().ImportKind).ToList(), wanted);
        if (planned.Count == 0)
            return "None of the selected items could be imported.";
        foreach (var item in planned)
            SaveImportedProfile(device, item.Name, item.ForegroundExe, item.Settings);
        Save();
        Touch();
        return planned.Count + (planned.Count == 1 ? " profile added." : " profiles added.");
    }

    private void SaveImportedProfile(LiveDevice device, string name, string foregroundExe, Dictionary<string, JsonElement> settings)
    {
        var profile = new ProfileDocument
        {
            Id = Guid.NewGuid().ToString("N"),
            ModuleId = device.Module.ModuleId,
            Name = string.IsNullOrWhiteSpace(name) ? "Imported profile" : name,
            Activation = string.IsNullOrWhiteSpace(foregroundExe) ? "manual" : "app",
            ForegroundExe = foregroundExe ?? "",
            Settings = new Dictionary<string, JsonElement>(settings, StringComparer.OrdinalIgnoreCase),
        };
        ApplyModuleDefaults(device.Module, profile);
        ProfileLibrary.Save(device.Record.InstanceId, profile);
        device.Record.ProfileOrder.Add(profile.Id);
    }

    public Task<string> SendRawAsync(string instanceId, byte[] report)
    {
        if (!Settings.Security.DeveloperMode || !Settings.Security.RawConsoleEnabled)
            return Task.FromResult("The raw console is locked.");
        var device = Find(instanceId);
        if (device?.Session is null)
            return Task.FromResult("No vendor collection is open.");
        Serilog.Log.Warning("Developer raw report on {Instance}: {Hex}", instanceId, Convert.ToHexString(report));
        var result = device.Session.Transact(new ProtocolRequest
        {
            Id = "raw",
            Kind = ReportKind.Output,
            Buffer = report,
            ResponseLength = 20,
            Purpose = "developer raw",
        });
        return Task.FromResult(result.Ok ? Convert.ToHexString(result.Response) : result.Message ?? "Raw report failed.");
    }

    public async Task<LoadedModule?> InstallAsync(string packagePath, IEnumerable<string> trustedKeys)
    {
        if (_modules is null)
            return null;
        return await _modules.InstallPackageAsync(packagePath, trustedKeys, Settings.Security.DeveloperMode, _stop.Token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ApplyResult>> ApplySceneAsync(string name)
    {
        var scene = Settings.General.Scenes.FirstOrDefault(item => item.Name == name);
        var results = new List<ApplyResult>();
        if (scene is null)
            return results;
        foreach (var pair in scene.Pairs)
        {
            var device = Find(pair.InstanceId);
            if (device is null)
            {
                results.Add(ApplyResult.NotApplied(pair.InstanceId, "Device is not connected."));
                continue;
            }

            device.Record.ActiveProfileId = pair.ProfileId;
            results.Add(await ApplyActiveAsync(device).ConfigureAwait(false));
        }

        Save();
        Touch();
        return results;
    }

    public IReadOnlyList<string> LogTail() => HubLog.Tail().ToList();

    public IReadOnlyList<string> DeviceLog(string? instanceId = null) => HubLog.DeviceLines(instanceId);

    public IReadOnlyList<string> AppLog() => HubLog.AppLines();

    public void ClearLog(string? instanceId = null) => HubLog.Clear(instanceId);

    public void ExportDiagnostics(string path)
    {
        var dir = Path.Combine(Path.GetTempPath(), "devicehub-diag");
        Directory.CreateDirectory(dir);
        var snapshot = JsonSerializer.Serialize(new
        {
            Settings.SchemaVersion,
            Conflicts,
            HostError,
            Devices = _live.Select(item => new
            {
                item.Record.InstanceId,
                item.Record.Nickname,
                item.Record.ModuleId,
                item.Snapshot.Summary,
                item.Snapshot.Firmware,
                item.LastError,
                item.CollectionBusy,
            }),
        }, HubJsonOptions.Indented);
        File.WriteAllText(Path.Combine(dir, "snapshot.json"), snapshot);
        File.WriteAllLines(Path.Combine(dir, "logs.txt"), HubLog.Tail(5000));
        if (File.Exists(path))
            File.Delete(path);
        System.IO.Compression.ZipFile.CreateFromDirectory(dir, path);
    }

    private async Task Loop(CancellationToken cancellationToken)
    {
        var previousConflicts = new HashSet<string>();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                RefreshDevices();
                RefreshConflicts(previousConflicts);
                foreach (var device in _live.ToArray())
                {
                    if (!device.ModuleActive || device.Hidden || IsHidden(device) || !device.Present || _modules is null)
                        continue;
                    if (device.Module.IsMonitor() && MonitorInventory.WidgetCenterOwnsBus())
                    {
                        MonitorDdc.Release();
                        device.NextPollUtc = DateTime.UtcNow.AddSeconds(2);
                        continue;
                    }
                    if (device.Module.IsHeadset() && device.HidRetryUtc > DateTime.UtcNow)
                        continue;

                    if (device.Module.IsHeadset() && device.HeadsetQuiet && device.Session?.HasUnsolicited != true)
                        continue;

                    var interval = device.Record.PollMilliseconds <= 0 ? DefaultPollMilliseconds(device.Module) : Math.Clamp(device.Record.PollMilliseconds, 50, 5000);
                    if (device.Module.IsHeadset())
                        interval = Math.Max(interval, 30000);
                    // Monitor values only change from DeviceHub (which reads back what it
                    // writes) or the OSD joystick, so a slow background read is enough.
                    if (device.Module.IsMonitor())
                        interval = Math.Max(interval, device.MonitorReadOnce ? 300000 : 15000);
                    if (device.Module.IsMouse())
                        interval = Math.Max(interval, 4000);
                    if (device.Module.IsSystem())
                        interval = Math.Max(interval, 2000);
                    if (!device.Module.UsesHid() && !device.Module.IsCooler())
                        interval = Math.Max(interval, 1000);
                    var due = DateTime.UtcNow >= device.NextPollUtc;
                    // Buttons and the wheel are handled on the read thread. A queued
                    // HID++ report must not start another full poll, or each answer
                    // schedules the next one.
                    var pendingInput = !device.Module.IsMouse() && device.Session?.HasUnsolicited == true;
                    if (!due && !pendingInput)
                        continue;
                    if (!TryAcquireSession(device, out _))
                        continue;
                    if (device.Session is null && device.Module.Caps().NeedsVendorSession)
                        continue;

                    if (device.Module.IsMonitor() && HasQueuedApply(device))
                        continue;
                    if (due)
                        device.NextPollUtc = DateTime.UtcNow.AddMilliseconds(interval);
                    var io = DeviceIo(device);
                    if (!await io.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                        continue;
                    // A monitor read takes seconds; run it beside the loop so other
                    // devices (and the other monitor) keep their pace.
                    if (device.Module.IsMonitor())
                    {
                        var polled = device;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await PollAsync(polled, cancellationToken).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                            {
                                Serilog.Log.Warning(ex, "Monitor poll failed for {Name}", polled.Record.Nickname);
                            }
                            finally
                            {
                                io.Release();
                                ReleaseTransientSession(polled);
                            }
                        }, CancellationToken.None);
                        continue;
                    }
                    try
                    {
                        await PollAsync(device, cancellationToken).ConfigureAwait(false);
                        if (device.CableAttached)
                            ApplyCorsairCableLink(device);
                    }
                    finally
                    {
                        io.Release();
                        ReleaseTransientSession(device);
                    }
                    NoteBattery(device);
                    NoteGpuZeroDb(device);
                    NoteGpuFollow(device);
                    await WatchShutdownAsync(device).ConfigureAwait(false);
                    Touch();
                }

                MaybeAutoSwitch();
                MaybeIdleLights();
                NoteMacroWatch();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Serilog.Log.Error(ex, "Hub loop error.");
            }

            if (DateTime.UtcNow >= _uiPulseUtc)
            {
                _uiPulseUtc = DateTime.UtcNow.AddMilliseconds(500);
                Touch();
            }
            MaybeEnergyRates();
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void RefreshDevices()
    {
        if (_modules is null)
            return;
        if (DateTime.UtcNow < _nextEnumUtc)
            return;
        _nextEnumUtc = DateTime.UtcNow.AddSeconds(2);
        ForgetIgnoredDevices();
        foreach (var device in _live)
        {
            device.CableAttached = false;
            device.CableHardware = null;
        }

        var showHidden = Settings.General.ShowHiddenDevices;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hardware in HidEnumerator.Enumerate(showHidden).Concat(TransportEnumerator.Enumerate()))
        {
            if (!showHidden && DeviceNaming.IsVendorVirtualHid(hardware.VendorId, hardware.ProductId, hardware.Product, hardware.BusReportedName))
                continue;
            if (!showHidden && IsUserIgnored(hardware.GroupId))
                continue;
            var module = ModuleDiscovery.Match(_modules.Modules, hardware, showHidden);
            if (module is null)
                continue;
            if (!TransportFits(module, hardware))
                continue;
            if (TryAttachCorsairCable(module, hardware, seen) && !showHidden)
                continue;
            var id = hardware.GroupId;
            seen.Add(id);
            var existing = _live.FirstOrDefault(item =>
                    item.Record.InstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)
                    || SameReportedDevice(item.Record, module, hardware))
                ?? FindGpuTwin(module, hardware);
            if (existing is not null)
            {
                seen.Add(existing.Record.InstanceId);
                existing.MissingSinceUtc = default;
                if (existing.Record.InstanceId != id
                    && existing.Present
                    && existing.Hardware.ProductId == 0
                    && hardware.ProductId != 0)
                {
                    if (AbsorbGpuIdentity(existing.Record, hardware) | NormalizeCoolerPoll(existing.Record))
                        Save();
                    continue;
                }

                if (existing.Session is not null && VendorPathChanged(existing.Hardware, hardware))
                {
                    existing.Session.Dispose();
                    existing.Session = null;
                }

                existing.Hardware = hardware;
                existing.Present = true;
                existing.Hidden = IsHiddenHardware(hardware, existing.Record.InstanceId);
                if (!existing.Module.IsHeadset() && !existing.Snapshot.Connected)
                {
                    existing.Snapshot.Connected = true;
                    if (string.IsNullOrWhiteSpace(existing.Snapshot.Link) || existing.Snapshot.Link == "disconnected")
                        existing.Snapshot.Link = "connected";
                }

                var renamed = DeviceNaming.Official(module.DisplayName, existing.Record.Manufacturer, hardware.Product, NamingHint(hardware), hardware.VendorId, hardware.ProductId);
                var changed = false;
                if (existing.Record.Nickname is "Corsair Void Pro" or "Corsair VOID" or "Corsair headset" && !renamed.Equals(existing.Record.Nickname, StringComparison.Ordinal))
                {
                    existing.Record.Nickname = renamed;
                    existing.Record.Product = renamed;
                    changed = true;
                }

                if (module.IsMonitor() && (DeviceNaming.IsGeneric(existing.Record.Nickname) || existing.Record.Nickname.Equals("ASUS display", StringComparison.OrdinalIgnoreCase)))
                {
                    existing.Record.Nickname = module.NamedModel(hardware.Product) ?? hardware.Product;
                    existing.Record.Product = existing.Record.Nickname;
                    changed = true;
                }

                changed |= AbsorbGpuIdentity(existing.Record, hardware);
                changed |= NormalizeCoolerPoll(existing.Record);
                if (changed)
                    Save();

                continue;
            }

            var record = Settings.Devices.FirstOrDefault(item => item.InstanceId.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? FindReportedRecord(module, hardware)
                ?? FindGpuRecord(module, hardware);
            var maker = ManufacturerFor(module, hardware);
            var official = module.IsMonitor()
                ? module.NamedModel(hardware.Product) ?? hardware.Product
                : module.OfficialName(hardware.VendorId, hardware.ProductId)
                    ?? DeviceNaming.Official(module.DisplayName, maker, hardware.Product, NamingHint(hardware), hardware.VendorId, hardware.ProductId);
            if (record is null)
            {
                record = new DeviceRecord
                {
                    InstanceId = id,
                    ModuleId = module.ModuleId,
                    Manufacturer = maker,
                    Product = official,
                    VendorId = hardware.VendorId,
                    ProductId = hardware.ProductId,
                    Nickname = official,
                    Enabled = true,
                    PollMilliseconds = DefaultPollMilliseconds(module),
                };
                var previous = module.IsMonitor()
                    ? null
                    : Settings.Devices.FirstOrDefault(item =>
                        item.ModuleId.Equals(module.ModuleId, StringComparison.OrdinalIgnoreCase)
                        && (item.ProductId == hardware.ProductId || module.SameFamily(item, hardware))
                        && !_live.Any(live => live.Record.InstanceId == item.InstanceId));
                var profile = ProfileLibrary.CreateDefault(id, module.ModuleId);
                ApplyModuleDefaults(module, profile);
                ProfileLibrary.Save(id, profile);
                record.ActiveProfileId = profile.Id;
                record.ProfileOrder.Add(profile.Id);
                Settings.Devices.Add(record);
                Save();
                Serilog.Log.Information("Device arrived {Name} {Instance}", record.Nickname, id);
                if (!module.IsGpu() && !module.IsMonitor())
                    NotePossibleAdopt(record, previous);
            }
            else if (ApplyOfficialName(record, maker, official, hardware) | AbsorbGpuIdentity(record, hardware) | NormalizeCoolerPoll(record))
            {
                Save();
            }

            seen.Add(record.InstanceId);
            _live.Add(new LiveDevice
            {
                Hardware = hardware,
                Module = module,
                Record = record,
                Snapshot = new DeviceSnapshot { Summary = record.Nickname, Connected = true, Link = "connected" },
                Hidden = IsHiddenHardware(hardware, record.InstanceId),
            });
        }

        foreach (var live in _live.Where(item => item.CableAttached))
            ApplyCorsairCableLink(live);

        foreach (var gone in _live.Where(item => !seen.Contains(item.Record.InstanceId) && !item.CableAttached))
        {
            if (gone.MissingSinceUtc == default)
                gone.MissingSinceUtc = DateTime.UtcNow;
            if (DateTime.UtcNow - gone.MissingSinceUtc < TimeSpan.FromSeconds(3))
                continue;
            if (gone.Snapshot.Connected)
                Serilog.Log.Information("Device left {Instance}", gone.Record.InstanceId);
            gone.Session?.Dispose();
            gone.Session = null;
            gone.Present = false;
            gone.Snapshot.Connected = false;
            gone.Snapshot.Link = "disconnected";
            NoteHeadsetLink(gone);
        }

        RememberAbsentDevices();
        FoldGpuGhosts();
    }

    private void RememberAbsentDevices()
    {
        if (_modules is null)
            return;
        var stale = Settings.Devices
            .Where(item => item.InstanceId.StartsWith("monitor-DISPLAY", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (stale.Count > 0)
        {
            foreach (var record in stale)
                Settings.Devices.Remove(record);
            Save();
        }

        foreach (var record in Settings.Devices)
        {
            if (!Settings.General.ShowHiddenDevices && (IsIgnoredRecord(record) || IsUserIgnored(record.InstanceId)))
                continue;
            if (_live.Any(item => item.Record.InstanceId == record.InstanceId))
                continue;
            if (_live.Any(item => item.Present && SameReportedDevice(item.Record, record)))
                continue;
            var module = _modules.Modules.FirstOrDefault(item => item.ModuleId.Equals(record.ModuleId, StringComparison.OrdinalIgnoreCase));
            if (module is null)
                continue;
            _live.Add(new LiveDevice
            {
                Hardware = new PhysicalHidDevice
                {
                    GroupId = record.InstanceId,
                    VendorId = record.VendorId,
                    ProductId = record.ProductId,
                    Product = record.Product,
                    Manufacturer = record.Manufacturer,
                },
                Module = module,
                Record = record,
                Snapshot = new DeviceSnapshot { Summary = record.Nickname, Connected = false, Link = "disconnected" },
                Present = false,
                Hidden = IsUserIgnored(record.InstanceId) || IsIgnoredRecord(record),
            });
        }
    }

    private DeviceRecord? FindReportedRecord(LoadedModule module, PhysicalHidDevice hardware)
    {
        if (module.IsMonitor() || module.IsGpu() || hardware.VendorId == 0 || hardware.ProductId == 0)
            return null;
        return Settings.Devices.FirstOrDefault(item =>
            SameReportedDevice(item, module, hardware)
            && !_live.Any(live => live.Present && live.Record.InstanceId.Equals(item.InstanceId, StringComparison.OrdinalIgnoreCase)));
    }

    // The same vendor and product id is the same device, whichever USB port it is on.
    private static bool SameReportedDevice(DeviceRecord record, LoadedModule module, PhysicalHidDevice hardware) =>
        !module.IsMonitor()
        && !module.IsGpu()
        && record.VendorId != 0
        && record.ProductId != 0
        && record.VendorId == hardware.VendorId
        && record.ProductId == hardware.ProductId
        && record.ModuleId.Equals(module.ModuleId, StringComparison.OrdinalIgnoreCase);

    private static bool SameReportedDevice(DeviceRecord present, DeviceRecord stored)
    {
        if (present.InstanceId.StartsWith("monitor-", StringComparison.OrdinalIgnoreCase)
            || stored.InstanceId.StartsWith("monitor-", StringComparison.OrdinalIgnoreCase))
            return false;
        return present.VendorId != 0
            && present.ProductId != 0
            && present.VendorId == stored.VendorId
            && present.ProductId == stored.ProductId
            && present.ModuleId.Equals(stored.ModuleId, StringComparison.OrdinalIgnoreCase);
    }

    private LiveDevice? FindGpuTwin(LoadedModule module, PhysicalHidDevice hardware)
    {
        if (!module.IsGpu())
            return null;
        return _live.FirstOrDefault(item =>
            item.Module.IsGpu()
            && SameGpuCard(item.Record, module, hardware));
    }

    private DeviceRecord? FindGpuRecord(LoadedModule module, PhysicalHidDevice hardware)
    {
        if (!module.IsGpu())
            return null;
        return Settings.Devices.FirstOrDefault(item =>
            item.ModuleId.Equals(module.ModuleId, StringComparison.OrdinalIgnoreCase)
            && SameGpuCard(item, module, hardware)
            && !_live.Any(live => live.Present && live.Record.InstanceId == item.InstanceId));
    }

    private bool SameGpuCard(DeviceRecord left, DeviceRecord right)
    {
        if (left.InstanceId.Equals(right.InstanceId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!left.ModuleId.Equals(right.ModuleId, StringComparison.OrdinalIgnoreCase))
            return false;
        var module = ModuleOf(left.ModuleId);
        if (module is not null && module.IsGpu() && module.SameFamily(left, right))
            return true;
        return GpuIdentity.SameAdapter(left.Product, left.ProductId, right.Product, right.ProductId)
            || GpuIdentity.SameAdapter(left.Nickname, left.ProductId, right.Nickname, right.ProductId);
    }

    private static bool SameGpuCard(DeviceRecord record, LoadedModule module, PhysicalHidDevice hardware)
    {
        if (!module.IsGpu())
            return false;
        if (module.SameFamily(record, hardware))
            return true;
        return GpuIdentity.SameAdapter(record.Product, record.ProductId, hardware.Product, hardware.ProductId)
            || GpuIdentity.SameAdapter(record.Nickname, record.ProductId, hardware.Product, hardware.ProductId);
    }

    private static bool AbsorbGpuIdentity(DeviceRecord record, PhysicalHidDevice hardware)
    {
        if (record.ProductId != 0 || hardware.ProductId == 0)
            return false;
        record.ProductId = hardware.ProductId;
        return true;
    }

    private void FoldGpuGhosts()
    {
        var present = _live.Where(item => item.Present && item.Module.IsGpu()).ToList();
        if (present.Count == 0)
            return;
        var ghosts = _live.Where(item =>
            !item.Present
            && item.Module.IsGpu()
            && present.Any(host => SameGpuCard(host.Record, item.Record))).ToList();
        if (ghosts.Count == 0)
            return;
        foreach (var ghost in ghosts)
        {
            var host = present.First(item => SameGpuCard(item.Record, ghost.Record));
            AbsorbGpuGhost(host, ghost);
        }

        Save();
    }

    private void AbsorbGpuGhost(LiveDevice host, LiveDevice ghost)
    {
        if (host.Record.ProductId == 0 && ghost.Record.ProductId != 0)
            host.Record.ProductId = ghost.Record.ProductId;
        try
        {
            foreach (var profile in ProfileLibrary.List(ghost.Record.InstanceId))
            {
                var copy = JsonSerializer.Deserialize<ProfileDocument>(
                    JsonSerializer.Serialize(profile, HubJsonOptions.Indented),
                    HubJsonOptions.Indented);
                if (copy is null)
                    continue;
                copy.Id = Guid.NewGuid().ToString("N");
                ProfileLibrary.Save(host.Record.InstanceId, copy);
                host.Record.ProfileOrder.Add(copy.Id);
                if (string.IsNullOrWhiteSpace(host.Record.ActiveProfileId))
                    host.Record.ActiveProfileId = copy.Id;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "GPU ghost profiles could not be copied from {From} to {To}", ghost.Record.InstanceId, host.Record.InstanceId);
        }

        Serilog.Log.Information("Unified GPU {Ghost} into {Host}", ghost.Record.InstanceId, host.Record.InstanceId);
        RemoveStoredDevice(ghost.Record);
    }

    private void RemoveStoredDevice(DeviceRecord record)
    {
        Settings.Devices.Remove(record);
        var live = _live.FirstOrDefault(item => item.Record.InstanceId == record.InstanceId);
        if (live is not null)
        {
            live.Session?.Dispose();
            _live.Remove(live);
        }

        ClearAdoptIf(record.InstanceId);
        ProfileLibrary.DeleteDevice(record.InstanceId);
    }

    private static bool TransportFits(LoadedModule module, PhysicalHidDevice hardware)
    {
        var transport = module.Caps().Transport;
        if (hardware.GroupId.StartsWith("usb-", StringComparison.OrdinalIgnoreCase))
            return transport.Equals("usbxpress", StringComparison.OrdinalIgnoreCase);
        if (hardware.GroupId.StartsWith("nvapi-", StringComparison.OrdinalIgnoreCase)
            || hardware.GroupId.StartsWith("pci-", StringComparison.OrdinalIgnoreCase))
            return transport.Equals("nvapi", StringComparison.OrdinalIgnoreCase);
        if (hardware.GroupId.StartsWith("system-", StringComparison.OrdinalIgnoreCase))
            return transport.Equals("system", StringComparison.OrdinalIgnoreCase);
        if (hardware.GroupId.StartsWith("monitor-", StringComparison.OrdinalIgnoreCase))
            return transport.Equals("monitor", StringComparison.OrdinalIgnoreCase);
        return module.UsesHid();
    }

    private bool IsHiddenHardware(PhysicalHidDevice hardware, string instanceId) =>
        IsUserIgnored(instanceId)
        || DeviceNaming.IsVendorVirtualHid(hardware.VendorId, hardware.ProductId, hardware.Product, hardware.BusReportedName);

    private void ForgetIgnoredDevices()
    {
        if (Settings.General.ShowHiddenDevices)
            return;
        var drop = Settings.Devices.Where(IsIgnoredRecord).ToList();
        if (drop.Count == 0)
            return;
        foreach (var record in drop)
        {
            Settings.Devices.Remove(record);
            var live = _live.FirstOrDefault(item => item.Record.InstanceId == record.InstanceId);
            if (live is not null)
            {
                live.Session?.Dispose();
                _live.Remove(live);
            }

            ProfileLibrary.DeleteDevice(record.InstanceId);

            Serilog.Log.Information("Removed ignored virtual device {Product} {Instance}", record.Product, record.InstanceId);
        }

        Save();
    }

    private bool IsIgnoredRecord(DeviceRecord record) =>
        DeviceNaming.IsVendorVirtualHid(record.VendorId, record.ProductId, record.Product, record.Nickname, record.InstanceId)
        || (ModuleOf(record.ModuleId)?.IsHiddenCableRecord(record, Settings.Devices) ?? false);

    private bool IsUserIgnored(string instanceId) =>
        Settings.General.IgnoredInstances.Contains(instanceId, StringComparer.OrdinalIgnoreCase);

    private void NotePossibleAdopt(DeviceRecord arrived, DeviceRecord? previous)
    {
        if (ModuleOf(arrived.ModuleId)?.IsMonitor() == true)
            return;
        var twin = previous ?? Settings.Devices.FirstOrDefault(item =>
            item.InstanceId != arrived.InstanceId
            && !IsUserIgnored(item.InstanceId)
            && item.ModuleId.Equals(arrived.ModuleId, StringComparison.OrdinalIgnoreCase)
            && (item.ProductId == arrived.ProductId || (ModuleOf(arrived.ModuleId)?.SameFamily(item, arrived) ?? false)));
        if (twin is null)
            return;
        if (_live.Any(live => live.Present && live.Record.InstanceId.Equals(twin.InstanceId, StringComparison.OrdinalIgnoreCase)))
            return;
        PendingAdoptFrom = twin.InstanceId;
        PendingAdoptTo = arrived.InstanceId;
        Serilog.Log.Information("New {Name} port {Instance} can take settings from {From}", arrived.Nickname, arrived.InstanceId, twin.InstanceId);
    }

    private bool TryAttachCorsairCable(LoadedModule module, PhysicalHidDevice hardware, HashSet<string> seen)
    {
        if (!module.IsHeadset() || !module.IsCable(hardware.ProductId))
            return false;
        var host = FindCorsairHost(hardware, module);
        if (host is null)
            return false;
        host.CableAttached = true;
        host.CableHardware = hardware;
        host.Present = true;
        ApplyCorsairCableLink(host);
        seen.Add(host.Record.InstanceId);
        return true;
    }

    private LiveDevice? FindCorsairHost(PhysicalHidDevice hardware, LoadedModule module)
    {
        var live = _live.FirstOrDefault(item =>
            item.Module.IsHeadset()
            && !item.Module.IsCable(item.Record.ProductId)
            && item.Module.SameFamily(item.Record, hardware));
        if (live is not null)
            return live;
        var record = Settings.Devices.FirstOrDefault(item =>
            item.ModuleId.Equals(module.ModuleId, StringComparison.OrdinalIgnoreCase)
            && !module.IsCable(item.ProductId)
            && module.SameFamily(item, hardware));
        return record is null ? null : EnsureLive(record, module);
    }

    private LiveDevice EnsureLive(DeviceRecord record, LoadedModule module)
    {
        var existing = _live.FirstOrDefault(item => item.Record.InstanceId == record.InstanceId);
        if (existing is not null)
            return existing;
        var live = new LiveDevice
        {
            Hardware = new PhysicalHidDevice
            {
                GroupId = record.InstanceId,
                VendorId = record.VendorId,
                ProductId = record.ProductId,
                Product = record.Product,
                Manufacturer = record.Manufacturer,
            },
            Module = module,
            Record = record,
            Snapshot = new DeviceSnapshot { Summary = record.Nickname, Connected = false, Link = "disconnected" },
            Present = false,
        };
        _live.Add(live);
        return live;
    }

    private static void ApplyCorsairCableLink(LiveDevice device)
    {
        device.Present = true;
    }

    public bool HasModule(string moduleId) =>
        Modules.Any(item => item.ModuleId.Equals(moduleId, StringComparison.OrdinalIgnoreCase));

    public bool HasRole(string role) =>
        Modules.Any(item => item.RoleIs(role));

    private LoadedModule? ModuleOf(string moduleId) =>
        Modules.FirstOrDefault(item => item.ModuleId.Equals(moduleId, StringComparison.OrdinalIgnoreCase));

    private static void ApplyModuleDefaults(LoadedModule module, ProfileDocument profile)
    {
        foreach (var pair in module.Caps().DefaultSettings)
        {
            if (profile.Settings.ContainsKey(pair.Key))
                continue;
            profile.Settings[pair.Key] = HubJson.FromDefault(pair.Value);
        }
    }

    private static bool ApplyOfficialName(DeviceRecord record, string maker, string official, PhysicalHidDevice hardware)
    {
        var changed = false;
        if (!record.Manufacturer.Equals(maker, StringComparison.OrdinalIgnoreCase))
        {
            record.Manufacturer = maker;
            changed = true;
        }

        if (DeviceNaming.IsGeneric(record.Product) || string.IsNullOrWhiteSpace(record.Product))
        {
            record.Product = official;
            changed = true;
        }

        if (DeviceNaming.IsPlaceholder(record.Nickname, hardware.Product, hardware.BusReportedName))
        {
            record.Nickname = official;
            changed = true;
        }

        return changed;
    }

    private static string NamingHint(PhysicalHidDevice hardware) =>
        string.Join(" ", new[] { hardware.BusReportedName, hardware.Product }.Concat(hardware.Collections.Select(item => item.InstanceId)));

    private static string ManufacturerFor(LoadedModule module, PhysicalHidDevice hardware)
    {
        if (module.KnownProduct(hardware.VendorId, hardware.ProductId) is { } known
            && !string.IsNullOrWhiteSpace(known.Manufacturer))
            return known.Manufacturer;
        if (module.IsKeyboard())
            return string.IsNullOrWhiteSpace(hardware.Manufacturer) || DeviceNaming.IsBusNoise(hardware.Manufacturer)
                ? module.Manufacturer
                : hardware.Manufacturer;
        return module.Manufacturer;
    }

    private DateTime _conflictUtc;

    private void RefreshConflicts(HashSet<string> previous)
    {
        if (DateTime.UtcNow < _conflictUtc)
            return;
        _conflictUtc = DateTime.UtcNow.AddSeconds(2);
        lock (_conflictGate)
        {
        var running = SafeProcesses();
        var connected = _live.Select(item => item.Record.InstanceId).ToHashSet();
        var extra = _modules?.Modules.SelectMany(item => item.VendorProcesses) ?? [];
        var now = ManufacturerWatch.EvaluateScoped(running, Settings.Devices.Where(item => connected.Contains(item.InstanceId) || item.Enabled), connected, extra);
        var ids = now.Select(item => item.Manufacturer).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!ids.SetEquals(previous))
        {
            if (ids.Count > 0 && previous.Count == 0)
                Serilog.Log.Information("Manufacturer software is running: {Names}", string.Join(", ", now.Select(item => item.ImageName + " pid " + item.Pid).Distinct()));
            else if (ids.Count == 0 && previous.Count > 0)
                Serilog.Log.Information("Manufacturer software exited.");

            previous.Clear();
            foreach (var id in ids)
                previous.Add(id);
        }

        Conflicts.Clear();
        Conflicts.AddRange(now);

        foreach (var device in _live)
        {
            if (!device.ModuleActive || device.Hidden || IsHidden(device))
            {
                if (device.Session is not null)
                    ReleaseDevice(device, "Module off. Device released.");
                device.VendorHeld = false;
                continue;
            }

            device.VendorHeld = UsesSharedVendorHid(device)
                && device.Session is not { IsOpen: true }
                && (VendorSoftwareBlocking(device) || device.CollectionBusy);
        }
        }
    }

    private static bool UsesSharedVendorHid(LiveDevice device) =>
        device.Module.Caps().NeedsVendorSession;

    private static List<RunningImage> SafeProcesses()
    {
        var list = new List<RunningImage>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                list.Add(new RunningImage(ManufacturerWatch.Normalize(process.ProcessName), process.Id));
            }
            catch
            {
                // Some processes refuse a name query.
            }
            finally
            {
                process.Dispose();
            }
        }

        return list;
    }

    private static (HidCollectionInfo? Output, HidCollectionInfo? Features) SelectCollections(LiveDevice device)
    {
        var source = device.Hardware;
        if (device.CableAttached && device.CableHardware is { } cable
            && cable.Collections.Any(item => item.Vendor)
            && !device.Hardware.Collections.Any(item => item.Vendor))
            source = cable;
        var vendors = source.Collections.Where(item => item.Vendor).ToList();
        var caps = device.Module.Caps();
        if (caps.PreferredOutputLength > 0)
        {
            var output = vendors.FirstOrDefault(item => item.OutputLength == caps.PreferredOutputLength)
                ?? vendors.FirstOrDefault(item => item.OutputLength >= caps.PreferredOutputLength);
            return (output, null);
        }

        if (caps.VendorUsagePages.Length > 0)
        {
            var output = vendors.FirstOrDefault(item => caps.VendorUsagePages.Contains(item.UsagePage))
                ?? vendors.FirstOrDefault(item => item.OutputLength is >= 5 and <= 32);
            var features = caps.FeatureUsagePage == 0
                ? null
                : vendors.FirstOrDefault(item => item.UsagePage == caps.FeatureUsagePage && item.FeatureLength >= 32)
                    ?? vendors.FirstOrDefault(item => item.UsagePage == caps.FeatureUsagePage && item.OutputLength >= 32);
            return (output, features);
        }

        var fallback = vendors.FirstOrDefault(item => item.OutputLength >= 7) ?? vendors.FirstOrDefault();
        return (fallback, null);
    }

    private static bool AllowsWrites(LiveDevice device) =>
        device.Module.UsesHid() || device.Module.IsCooler() || device.Module.IsGpu() || device.Module.IsSystem() || device.Module.IsMonitor();

    private static bool IsAllowedRequest(LoadedModule module, ProtocolRequest request)
    {
        if (module.UsesHid())
            return true;
        if (request.Kind == ReportKind.Nvapi)
            return NvapiSession.IsAllowed(request.HostCall)
                && (request.HostCall.EndsWith(".get", StringComparison.OrdinalIgnoreCase)
                    || request.HostCall.Equals("cooler.set", StringComparison.OrdinalIgnoreCase));
        if (request.Kind == ReportKind.System)
            return HostService.IsAllowed(request.HostCall);
        if (request.Kind == ReportKind.Monitor)
            return MonitorSession.IsAllowed(request.HostCall);
        if (request.Kind != ReportKind.UsbBulk || request.Buffer.Length == 0)
            return false;
        return AllowedAsetek(request.Buffer)
            && (request.ExtraBuffers ?? []).All(AllowedAsetek);
    }

    private static bool AllowedAsetek(byte[] packet) =>
        packet.Length > 0
        && packet[0] is 0x14 or 0x13 or 0x11 or 0x10 or 0x23
        && packet[0] != AsetekStore;

    private const byte AsetekStore = 0x21;

    private bool TryAcquireSession(LiveDevice device, out string? error)
    {
        if (!device.Module.Caps().NeedsVendorSession)
        {
            error = null;
            return true;
        }

        if (!device.ModuleActive || device.Hidden || IsHidden(device))
        {
            ReleaseDevice(device, "Module off. Device released.");
            error = "This module is off. The device is released.";
            return false;
        }

        EnsureSession(device);
        if (device.Session is { IsOpen: true })
        {
            device.VendorHeld = false;
            error = null;
            return true;
        }

        device.VendorHeld = device.CollectionBusy || VendorSoftwareBlocking(device);
        error = device.LastError
            ?? (device.VendorHeld
                ? "Could not lock the device. Another program still has the collection."
                : "No device session is open.");
        return false;
    }

    private bool VendorSoftwareBlocking(LiveDevice device)
    {
        if (!UsesSharedVendorHid(device))
            return false;
        var extra = _modules?.Modules.SelectMany(item => item.VendorProcesses) ?? [];
        return ManufacturerWatch.EvaluateScoped(
            SafeProcesses(),
            [device.Record],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { device.Record.InstanceId },
            extra).Any(item => item.Manufacturer.Equals(device.Record.Manufacturer, StringComparison.OrdinalIgnoreCase));
    }

    private async Task WatchVendorSoftware(CancellationToken cancellationToken)
    {
        var previous = new HashSet<string>();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                RefreshConflicts(previous);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Serilog.Log.Debug(ex, "Vendor process watch failed.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static void ReleaseTransientSession(LiveDevice device)
    {
        if (device.ModuleActive)
            return;
        ReleaseDevice(device, "Module off. Device released.");
    }

    private static void ReleaseDevice(LiveDevice device, string reason)
    {
        if (device.Session is null)
        {
            device.LastError = reason;
            return;
        }

        Serilog.Log.Information("Released {Instance} HID: {Reason}", device.Record.InstanceId, reason);
        device.Session.Dispose();
        device.Session = null;
        device.CollectionBusy = false;
        device.VendorHeld = false;
        device.LastError = reason;
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static bool VendorPathChanged(PhysicalHidDevice before, PhysicalHidDevice after)
    {
        var left = before.Collections.FirstOrDefault(item => item.Vendor)?.DevicePath;
        var right = after.Collections.FirstOrDefault(item => item.Vendor)?.DevicePath;
        return !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && !left.Equals(right, StringComparison.OrdinalIgnoreCase);
    }

    private void NoteHeadsetWriteMiss(LiveDevice device)
    {
        var now = DateTime.UtcNow;
        if (now - device.HeadsetWriteMissUtc > TimeSpan.FromSeconds(90))
            device.HeadsetWriteMisses = 0;
        device.HeadsetWriteMisses++;
        device.HeadsetWriteMissUtc = now;
        DropDeadSession(device, 1167);
        if (device.HeadsetWriteMisses <= 2)
        {
            Serilog.Log.Information("Headset HID write returned 1167. Reopening the vendor collection.");
            return;
        }

        device.HidRetryUtc = now.AddSeconds(60);
        Serilog.Log.Information("Headset HID left closed for 60s after repeated Win32 1167");
    }

    private void DropDeadSession(LiveDevice device, int error)
    {
        Serilog.Log.Information("HID dropped {Instance} Win32 {Error}", device.Record.InstanceId, error);
        device.Session?.Dispose();
        device.Session = null;
        device.CollectionBusy = false;
        device.HidRetryUtc = DateTime.UtcNow.AddSeconds(1);
        device.LastError = "HID disconnected (Win32 " + error + ").";
        if (!device.Module.IsHeadset())
            return;
        device.Snapshot.Connected = false;
        device.Snapshot.Link = "lost";
        NoteHeadsetLink(device);
    }

    private void EnsureSession(LiveDevice device)
    {
        if (device.Session is { IsOpen: true })
            return;
        if (device.HidRetryUtc > DateTime.UtcNow)
            return;
        var transport = device.Module.Caps().Transport;
        if (transport.Equals("usbxpress", StringComparison.OrdinalIgnoreCase))
        {
            OpenTransport(device, new UsbXpressSession(device.Hardware.VendorId, device.Hardware.ProductId, device.Hardware.Collections.FirstOrDefault()?.DevicePath));
            return;
        }

        if (transport.Equals("nvapi", StringComparison.OrdinalIgnoreCase))
        {
            OpenTransport(device, new NvapiSession(device.Hardware.Product, GpuIndex(device.Hardware)));
            return;
        }

        if (transport.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            OpenTransport(device, new SystemSession());
            return;
        }

        if (transport.Equals("monitor", StringComparison.OrdinalIgnoreCase))
        {
            var path = device.Hardware.Collections.FirstOrDefault()?.DevicePath;
            OpenTransport(device, new MonitorSession(device.Hardware.Serial,
                string.IsNullOrWhiteSpace(path) ? device.Hardware.GroupId : path));
            return;
        }

        var (vendor, features) = SelectCollections(device);
        if (vendor is null)
            return;
        device.Session?.Dispose();
        var session = new VendorHidSession(vendor, features);
        if (!session.TryOpen())
        {
            device.CollectionBusy = session.Busy;
            device.LastError = session.OpenError;
            device.Snapshot.CollectionBusy = session.Busy;
            device.Snapshot.LastError = session.OpenError;
            session.Dispose();
            if (session.Busy && Conflicts.Count == 0)
                PendingPrompt = "A device is in use by another program. " + session.OpenError;
            return;
        }

        device.Session = session;
        device.CollectionBusy = false;
        device.LastError = null;
        if (device.Module.IsMouse())
            session.ClaimReport = report => TryMouseButton(device, report);
        var caps = device.Module.Caps();
        if (caps.BoomMute || caps.StatusReportId != 0)
            session.OnReport = report =>
            {
                if (ModuleSurfaces.For(device.Module)?.TryApplyStatus(report, device.Snapshot) == true)
                {
                    if (device.Module.IsHeadset())
                        NoteHeadsetLink(device);
                }
                else
                {
                    if (caps.ReadLink(report) is { } link)
                        device.Snapshot.Link = link;
                    if (device.Module.IsHeadset() && report.Length >= 5 && report[0] == 0x66)
                        device.Snapshot.Firmware = "receiver " + report[1] + "." + report[2] + " headset " + report[3] + "." + report[4];
                    if (report.Length >= 5 && report[0] == caps.StatusReportId)
                    {
                        device.Snapshot.BatteryPercent = report[2] & 0x7F;
                        device.Snapshot.BatteryStatus = report[4] switch
                        {
                            0 => "unavailable",
                            1 => "discharging",
                            2 => "low",
                            3 => "critical",
                            4 => "full",
                            5 => "charging",
                            _ => "status " + report[4],
                        };
                    }
                }
                if (caps.TryReadBoom(report, out var boomUp))
                {
                    device.Snapshot.Values["micUp"] = boomUp.ToString();
                    NoteBoomMute(device, boomUp);
                }
                if (device.Module.IsHeadset())
                    NoteHeadsetLink(device);
            };
    }

    private void OpenTransport(LiveDevice device, IProtocolSession session)
    {
        device.Session?.Dispose();
        if (!session.TryOpen())
        {
            device.CollectionBusy = session.Busy;
            device.LastError = session.OpenError;
            device.Snapshot.CollectionBusy = session.Busy;
            device.Snapshot.LastError = session.OpenError;
            session.Dispose();
            if (session.Busy && Conflicts.Count == 0)
                PendingPrompt = "A device is in use by another program. " + session.OpenError;
            return;
        }

        device.Session = session;
        device.CollectionBusy = false;
        device.LastError = null;
    }

    private async Task PollAsync(LiveDevice device, CancellationToken cancellationToken)
    {
        if (_modules is null)
            return;
        var profileDoc = ActiveProfile(device);
        var context = new ModuleContext
        {
            Identity = ToIdentity(device),
            OpaqueState = device.OpaqueState,
            ProfileJson = profileDoc is null ? null : JsonSerializer.Serialize(profileDoc, HubJsonOptions.Indented),
            Unsolicited = device.Session?.Drain().ToList() ?? [],
            DeveloperMode = Settings.Security.DeveloperMode,
            ListenerHeard = device.SpyHeard,
            Action = device.Module.IsSystem() ? SystemSection(_viewTab) : "apply",
            HostReportRateMs = HostEnergyRate(device, profileDoc),
        };

        var mouseReady = device.Module.IsMouse()
            && device.Snapshot.Values.TryGetValue("phase", out var phase)
            && phase == "poll";
        var rounds = device.Module.IsHeadset() ? 3 : mouseReady ? 1 : 4;
        List<byte[]> pending = [];
        for (var round = 0; round < rounds; round++)
        {
            var turn = await _modules.PollAsync(device.Module.ModuleId, context, cancellationToken).ConfigureAwait(false);
            if (turn is null)
                return;
            foreach (var line in turn.DebugLines)
            {
                if (line.Contains("host pipe", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("onboard macro", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("macros stored", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("wheel feature", StringComparison.OrdinalIgnoreCase))
                    Serilog.Log.Information("[{Instance}] {Line}", device.Record.InstanceId, line);
                else
                    Serilog.Log.Debug("[{Instance}] {Line}", device.Record.InstanceId, line);
            }
            device.OpaqueState = turn.OpaqueState ?? device.OpaqueState;
            if (!string.IsNullOrEmpty(turn.BackupDocument))
            {
                ProfileLibrary.WriteBackup(device.Record.InstanceId, turn.BackupDocument);
                Serilog.Log.Information("Onboard sector dump saved for {Instance}. Directory CRC confirmed: {Crc}", device.Record.InstanceId, turn.BackupDocument.Contains("\"directoryCrcOk\":true", StringComparison.Ordinal));
            }
            // A monitor's first round only asks for the read; its placeholder snapshot
            // would blank the details until the answer lands.
            if (turn.Snapshot is not null && !(device.Module.IsMonitor() && !turn.Done))
            {
                if (!device.Module.IsHeadset())
                    turn.Snapshot.Connected = device.Snapshot.Connected || turn.Snapshot.Connected;
                var keptBattery = device.Snapshot.BatteryPercent;
                var keptBatteryStatus = device.Snapshot.BatteryStatus;
                var keptFirmware = device.Snapshot.Firmware;
                var keptValues = device.Snapshot.Values;
                device.Snapshot = turn.Snapshot;
                // A monitor read can stop early for a queued write; keep what it skipped.
                if (device.Module.IsMonitor())
                {
                    foreach (var pair in keptValues)
                        device.Snapshot.Values.TryAdd(pair.Key, pair.Value);
                    StampMonitorPaths(device);
                }
                if (device.Module.IsHeadset())
                {
                    var quiet = device.Snapshot.Link is "charging" or "disconnected" or "lost" or "searching" or "offline";
                    if (!quiet && device.Snapshot.BatteryPercent is null && keptBattery is not null)
                    {
                        device.Snapshot.BatteryPercent = keptBattery;
                        if (string.IsNullOrWhiteSpace(device.Snapshot.BatteryStatus))
                            device.Snapshot.BatteryStatus = keptBatteryStatus;
                    }
                    if (string.IsNullOrWhiteSpace(device.Snapshot.Firmware) && !string.IsNullOrWhiteSpace(keptFirmware))
                        device.Snapshot.Firmware = keptFirmware;
                }
                if (device.Module.IsMonitor() && turn.Done)
                    HydrateMonitorProfile(device);
                if (device.Module.IsCooler())
                    NoteCpuTemp(device);
                NoteHeadsetLink(device);
                NoteBoomMute(device);
                QueuePressed(device, turn.Snapshot);
            }

            var finished = turn.Done;
            if (turn.Requests.Count == 0 || device.Session is null)
                break;
            context.Exchanges = await ExecuteAsync(device, turn.Requests).ConfigureAwait(false);
            pending = device.Session?.Drain().ToList() ?? [];
            context.Unsolicited = pending;
            context.OpaqueState = device.OpaqueState;
            context.ListenerHeard = device.SpyHeard;
            if (finished)
                break;
        }

        if (pending.Count > 0 && device.Session is VendorHidSession hid)
            hid.Requeue(pending);
        if (device.Module.IsMouse() && context.Exchanges.Count > 0)
        {
            context.PauseRequests = true;
            context.OpaqueState = device.OpaqueState;
            var applied = await _modules.PollAsync(device.Module.ModuleId, context, cancellationToken).ConfigureAwait(false);
            if (applied?.Snapshot is not null)
            {
                applied.Snapshot.Connected = device.Snapshot.Connected || applied.Snapshot.Connected;
                device.OpaqueState = applied.OpaqueState ?? device.OpaqueState;
                device.Snapshot = applied.Snapshot;
                QueuePressed(device, applied.Snapshot);
            }
        }
    }

    private async Task<List<ProtocolExchange>> ExecuteAsync(LiveDevice device, IReadOnlyList<ProtocolRequest> requests)
    {
        var results = new List<ProtocolExchange>();
        foreach (var request in requests)
        {
            if (device.Session is null)
            {
                results.Add(new ProtocolExchange { Id = request.Id, Error = "No device session." });
                continue;
            }

            if (!IsAllowedRequest(device.Module, request))
            {
                results.Add(new ProtocolExchange { Id = request.Id, Error = "That cooler or GPU write is not allowed." });
                continue;
            }

            var result = await Task.Run(() => device.Session.Transact(request)).ConfigureAwait(false);
            if (device.Module.IsMouse() && request.Id is "spy-stop" or "host-mode" or "onboard-mode-set")
                device.SpyHeard = false;
            var rejected = result.Ok && HidppRejected(device, result.Response);
            var ok = result.Ok && !rejected;
            if (!ok && device.Module.IsMouse() && request.Id is not "battery")
            {
                device.HidTimeouts++;
                if (device.HidTimeouts == 2 || device.HidTimeouts % 30 == 0)
                    Serilog.Log.Information(
                        "Mouse {Name} HID++ {Purpose} timed out ({Timeouts} total).",
                        device.Record.Nickname,
                        request.Purpose,
                        device.HidTimeouts);
            }
            if (ok && device.Module.IsHeadset())
                device.HeadsetWriteMisses = 0;
            if (!ok && device.Module.IsHeadset() && result.Error is 31 or 121 or 995)
            {
                device.HidRetryUtc = DateTime.UtcNow.AddSeconds(60);
                Serilog.Log.Information("Headset status paused for 60s after Win32 {Error}", result.Error);
                results.Add(new ProtocolExchange
                {
                    Id = request.Id,
                    Success = false,
                    Win32Error = result.Error,
                    Error = result.Message,
                });
                break;
            }

            if (!ok && device.Module.IsHeadset() && result.Error == 1167)
            {
                NoteHeadsetWriteMiss(device);
                results.Add(new ProtocolExchange
                {
                    Id = request.Id,
                    Success = false,
                    Win32Error = result.Error,
                    Error = result.Message,
                });
                break;
            }
            if (!ok && VendorHidSession.IsTransportLost(result.Error))
            {
                results.Add(new ProtocolExchange
                {
                    Id = request.Id,
                    Success = false,
                    Win32Error = result.Error,
                    Response = result.Response,
                    Error = result.Message,
                });
                DropDeadSession(device, result.Error);
                break;
            }
            if (!ok && ShouldLogFailure(device.Record.InstanceId + "|" + request.Purpose, out var repeats))
                Serilog.Log.Warning(
                    "[{Instance}] {Purpose} failed: {Error} {Hex}{Repeats}",
                    device.Record.InstanceId,
                    request.Purpose,
                    rejected ? "HID++ reject" : result.Message ?? "no reply",
                    result.Response.Length == 0 ? "" : Convert.ToHexString(result.Response),
                    repeats > 0 ? " (" + repeats + " more since the last report)" : "");
            else if (request.Kind is ReportKind.UsbBulk or ReportKind.UsbControl)
            {
                var status = request.Id.Equals("status", StringComparison.OrdinalIgnoreCase)
                    || request.Purpose.Contains("status", StringComparison.OrdinalIgnoreCase);
                if (status)
                    Serilog.Log.Debug(
                        "[{Instance}] {Purpose} {Hex} -> {Reply}",
                        device.Record.InstanceId,
                        request.Purpose,
                        Convert.ToHexString(request.Buffer),
                        result.Response.Length == 0 ? "ok" : Convert.ToHexString(result.Response));
                else
                    Serilog.Log.Information(
                        "[{Instance}] {Purpose} {Hex} -> {Reply}",
                        device.Record.InstanceId,
                        request.Purpose,
                        Convert.ToHexString(request.Buffer),
                        result.Response.Length == 0 ? "ok" : Convert.ToHexString(result.Response));
            }
            else
                Serilog.Log.Debug(
                    "[{Instance}] {Purpose} ok {Ok} {Hex}",
                    device.Record.InstanceId,
                    request.Purpose,
                    ok,
                    result.Response.Length == 0 ? "" : Convert.ToHexString(result.Response));
            results.Add(new ProtocolExchange
            {
                Id = request.Id,
                Success = ok,
                Win32Error = result.Error,
                Response = result.Response,
                Error = rejected ? "The device rejected " + request.Purpose + "." : result.Message,
            });
        }

        return results;
    }

    private static void StampMonitorPaths(LiveDevice device)
    {
        var windowsPath = device.Hardware.Collections.FirstOrDefault()?.DevicePath;
        if (!string.IsNullOrWhiteSpace(windowsPath))
            device.Snapshot.Values["monitorPath"] = windowsPath;
    }

    private static DeviceIdentity ToIdentity(LiveDevice device)
    {
        var vendor = device.Hardware.Collections.FirstOrDefault(item => item.Vendor);
        var input = device.Hardware.Collections.FirstOrDefault(item => item.ProtectedInput)
            ?? device.Hardware.Collections.FirstOrDefault();
        return new DeviceIdentity
        {
            InstanceId = device.Record.InstanceId,
            VendorId = device.Hardware.VendorId,
            ProductId = device.Hardware.ProductId,
            Product = device.Hardware.Product,
            ManufacturerName = device.Hardware.Manufacturer,
            Serial = device.Hardware.Serial,
            ContainerId = device.Hardware.ContainerId,
            HasVendorCollection = vendor is not null,
            VendorUsagePage = vendor?.UsagePage ?? 0,
            VendorUsage = vendor?.Usage ?? 0,
            FeatureReportLength = vendor?.FeatureLength ?? 0,
            OutputReportLength = vendor?.OutputLength ?? 0,
            InputReportLength = vendor?.InputLength ?? 0,
            VendorDevicePath = vendor?.DevicePath ?? "",
            InputDevicePath = input?.DevicePath ?? "",
            Transport = string.IsNullOrWhiteSpace(device.Module.Caps().Transport)
                ? (device.Module.IsReceiver(device.Hardware.ProductId) ? "receiver" : "direct")
                : device.Module.Caps().Transport,
        };
    }

    private static int DefaultPollMilliseconds(LoadedModule module) =>
        module.UsesHid() || module.IsCooler() ? 250 : 1000;

    private static readonly string[] MonitorLiveKeys =
    [
        "brightness", "contrast", "redGain", "greenGain", "blueGain", "saturation",
        "axisRed", "axisYellow", "axisGreen", "axisCyan", "axisBlue", "axisMagenta",
        "gameVisual", "colorTemp", "colorSpace", "gamma", "fpsCounter",
        "uniformBrightness", "screenSaver", "screenMove", "logoDim", "pixelReminder",
        "vrr", "taskbarDim", "outerDim", "globalDim", "frameRateBoost",
        "crosshair", "gameTimer", "sniper", "displayAlignment", "elmb", "powerLed", "inputSelect", "dpVersion",
    ];

    // Raised once per monitor and start, after its first full read has been copied
    // into the active profile, so the UI can rebuild its editors with real values.
    public event Action<string>? MonitorSettingsLoaded;

    // The monitor is the truth: on every start its first full read replaces the
    // profile's values, so each tab shows what the panel is really set to.
    private void HydrateMonitorProfile(LiveDevice device)
    {
        if (device.MonitorReadOnce)
            return;
        var profile = ActiveProfile(device);
        if (profile is null)
            return;
        if (!device.Snapshot.Values.TryGetValue("brightness", out var brightness) || string.IsNullOrWhiteSpace(brightness)
            || !device.Snapshot.Values.ContainsKey("screenSaver")
            || !device.Snapshot.Values.ContainsKey("screenMove"))
            return;
        CopyLiveIntoProfile(device, profile);
        profile.Settings.Remove("proximity");
        profile.Settings.Remove("proximityDistance");
        profile.Settings.Remove("targetMode");
        profile.Settings["monitorHydrated"] = HubJson.FromDefault("true");
        profile.Settings["monitorVcp"] = HubJson.FromDefault("2");
        ProfileLibrary.Save(device.Record.InstanceId, profile);
        device.MonitorReadOnce = true;
        SplitDifferingMonitors(device);
        MonitorSettingsLoaded?.Invoke(device.Record.InstanceId);
    }

    private bool CopyLiveIntoProfile(LiveDevice device, ProfileDocument profile)
    {
        var changed = false;
        foreach (var key in MonitorLiveKeys)
        {
            if (SettingStillQueued(device, key))
                continue;
            if (!device.Snapshot.Values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value) || value == "Not read yet")
                continue;
            if (profile.Settings.TryGetValue(key, out var stored)
                && string.Equals(HubJson.ReadString(stored), value, StringComparison.OrdinalIgnoreCase))
                continue;
            profile.Settings[key] = HubJson.FromDefault(value);
            changed = true;
        }

        return changed;
    }

    // After a write the panel may have changed more than was asked (choosing a
    // crosshair turns the FPS counter off); keep the profile equal to the panel.
    private void SyncMonitorProfile(LiveDevice device)
    {
        if (!device.MonitorReadOnce || ActiveProfile(device) is not { } profile)
            return;
        if (CopyLiveIntoProfile(device, profile))
            ProfileLibrary.Save(device.Record.InstanceId, profile);
    }

    // Linked monitors that really differ on an option get that option split, so
    // neither panel is overwritten with the other's value.
    private void SplitDifferingMonitors(LiveDevice device)
    {
        var members = new List<LiveDevice> { device };
        members.AddRange(LinkedMembers(device));
        if (members.Count < 2 || members.Any(member => !member.MonitorReadOnce))
            return;
        var split = new List<string>();
        foreach (var key in MonitorLiveKeys)
        {
            var values = members
                .Select(member => member.Snapshot.Values.TryGetValue(key, out var value) ? value : null)
                .ToList();
            if (values.Any(value => string.IsNullOrWhiteSpace(value) || value == "Not read yet"))
                continue;
            if (values.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
                continue;
            foreach (var member in members)
            {
                member.Record.SplitSettings ??= [];
                if (!member.Record.SplitSettings.Contains(key, StringComparer.OrdinalIgnoreCase))
                    member.Record.SplitSettings.Add(key);
            }

            split.Add(key);
        }

        if (split.Count == 0)
            return;
        Serilog.Log.Information("Linked monitors differ on {Keys}; those options are now split", string.Join(", ", split));
        Save();
    }

    private static int GpuIndex(PhysicalHidDevice hardware)
    {
        var id = hardware.GroupId;
        if (!id.StartsWith("nvapi-", StringComparison.OrdinalIgnoreCase))
            return 0;
        var rest = id["nvapi-".Length..];
        var dash = rest.IndexOf('-');
        return dash > 0 && int.TryParse(rest[..dash], out var index) ? index : 0;
    }

    private static bool NormalizeCoolerPoll(DeviceRecord record)
    {
        if (!record.ModuleId.Equals("evga.clc", StringComparison.OrdinalIgnoreCase))
            return false;
        var changed = false;
        if (record.PollMilliseconds == 1000)
        {
            record.PollMilliseconds = 250;
            changed = true;
        }

        if (record.Nickname is "EVGA CLC" or "Asetek USB Device" or "690LC")
        {
            record.Nickname = "EVGA CLC 240";
            changed = true;
        }

        if (record.Product is "EVGA CLC" or "Asetek USB Device" or "690LC")
        {
            record.Product = "EVGA CLC 240";
            changed = true;
        }

        return changed;
    }

    private static void NoteCpuTemp(LiveDevice device)
    {
        device.Snapshot.Values["cpuTemp"] = CpuThermal.ReadCelsius() is double celsius
            ? celsius.ToString("0.0") + " °C"
            : "not read";
    }

    private void NoteGpuZeroDb(LiveDevice device)
    {
        if (!device.Module.IsGpu() || !device.Present || !device.ModuleActive)
            return;
        var profile = ActiveProfile(device);
        if (profile?.Settings.TryGetValue("gpuZeroDb", out var flag) != true || !HubJson.IsTrue(flag))
            return;
        if (!device.Snapshot.Values.TryGetValue("gpuTemp", out var text) || !TryGpuTemp(text, out var temp) || temp < 70)
            return;
        UpdateSetting(device.Record.InstanceId, "gpuZeroDb", JsonSerializer.SerializeToElement(false));
        UpdateSetting(device.Record.InstanceId, "gpuFanDuty", JsonSerializer.SerializeToElement(30));
        Serilog.Log.Information("GPU 0 dB ended at {Temp} °C on {Name}", temp, device.Record.Nickname);
        Observe(ApplyActiveAsync(device), "gpu 0db trip");
    }

    private void NoteGpuFollow(LiveDevice device)
    {
        if (!device.Module.IsGpu() || !device.Present || !device.ModuleActive)
            return;
        var profile = ActiveProfile(device);
        if (profile is null)
            return;
        var zero = profile.Settings.TryGetValue("gpuZeroDb", out var flag) && HubJson.IsTrue(flag);
        var mode = profile.Settings.TryGetValue("gpuFanMode", out var modeElement) && modeElement.ValueKind == JsonValueKind.String
            ? modeElement.GetString() ?? ""
            : "";
        if (!zero && !mode.Equals("curve", StringComparison.OrdinalIgnoreCase))
            return;
        var temp = device.Snapshot.Values.TryGetValue("gpuTemp", out var text) ? text : "";
        if (_gpuFollowTemp.TryGetValue(device.Record.InstanceId, out var last) && last == temp)
            return;
        _gpuFollowTemp[device.Record.InstanceId] = temp;
        Observe(ApplyActiveAsync(device), "gpu follow");
    }

    private static bool TryGpuTemp(string text, out int tempC)
    {
        tempC = 0;
        var digits = new string(text.TakeWhile(ch => char.IsDigit(ch) || ch is '-' or '.').ToArray());
        if (!double.TryParse(digits, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
            return false;
        tempC = (int)Math.Round(value);
        return true;
    }

    private void NoteBattery(LiveDevice device)
    {
        if (device.Snapshot.BatteryPercent is not int percent)
            return;
        var last = device.BatteryHistory.LastOrDefault();
        if (last is not null && last.Percent == percent && DateTimeOffset.UtcNow - last.Utc < TimeSpan.FromMinutes(10))
            return;
        device.BatteryHistory.Add(new BatterySample { Utc = DateTimeOffset.UtcNow, Percent = percent });
        while (device.BatteryHistory.Count > 0 && DateTimeOffset.UtcNow - device.BatteryHistory[0].Utc > TimeSpan.FromDays(1))
            device.BatteryHistory.RemoveAt(0);
    }

    private async Task WatchShutdownAsync(LiveDevice device)
    {
        if (!device.Module.IsHeadset())
            return;
        var profile = ActiveProfile(device);
        if (profile is null || !profile.Settings.TryGetValue("shutdownMinutes", out var minutesElement) || !minutesElement.TryGetInt32(out var minutes) || minutes <= 0)
        {
            device.SilenceSinceUtc = DateTime.UtcNow;
            device.ShutdownSent = false;
            device.ArmedShutdownMinutes = 0;
            return;
        }

        if (device.ArmedShutdownMinutes != minutes)
        {
            device.ArmedShutdownMinutes = minutes;
            device.SilenceSinceUtc = DateTime.UtcNow;
            device.ShutdownSent = false;
        }

        var endpoint = HeadsetPlayback(device);
        if (string.IsNullOrWhiteSpace(endpoint))
            return;
        var level = AudioEndpoints.ReadVolume(endpoint);
        var volume = level.Volume;
        device.Snapshot.Values["playbackVolume"] = Math.Round(level.Volume * 100).ToString();

        var mic = device.Snapshot.Values.TryGetValue("micUp", out var micValue) ? micValue : "";
        var surround = profile.Settings.TryGetValue("surround", out var surroundElement) ? surroundElement.ToString() : "";
        var capture = profile.Settings.TryGetValue("captureVolume", out var captureElement) && captureElement.TryGetInt32(out var captureLevel) ? captureLevel.ToString() : "";
        var signature = device.Snapshot.Link + "|" + device.Snapshot.BatteryStatus + "|" + mic + "|" + volume.ToString("0.00") + "|" + surround + "|" + capture;
        var active = AudioEndpoints.Peak(endpoint) > 0.01f;
        if (active || (device.ActivitySignature is not null && device.ActivitySignature != signature))
        {
            device.SilenceSinceUtc = DateTime.UtcNow;
            device.ShutdownSent = false;
        }

        device.ActivitySignature = signature;
        if (device.ShutdownSent || DateTime.UtcNow - device.SilenceSinceUtc < TimeSpan.FromMinutes(minutes))
            return;

        device.ShutdownSent = true;
        var result = await ShutdownHeadsetAsync(device).ConfigureAwait(false);
        PendingPrompt = result.Failed
            ? device.Record.Nickname + " stayed on. " + result.Text
            : device.Record.Nickname + " shut off after " + minutes + " minutes without audio.";
    }

    private bool TryMouseButton(LiveDevice device, byte[] report)
    {
        var surface = ModuleSurfaces.For(device.Module);
        if (surface is null)
            return false;
        if (device.Snapshot.Values.TryGetValue("wheelFeature", out var wheelText)
            && int.TryParse(wheelText, out var wheelIndex))
        {
            if (surface.TryWheel(report, wheelIndex, out var wheelDelta))
            {
                Interlocked.Increment(ref device.WheelReports);
                ReplayWheel(device, wheelDelta);
                return true;
            }

            if (report.Length > 3 && report[2] == wheelIndex
                && Interlocked.Increment(ref _wheelOther) <= 5)
                Serilog.Log.Information("Wheel watch: undecoded wheel-feature report {Report}", Convert.ToHexString(report));
        }
        var spy = -1;
        if (device.Snapshot.Values.TryGetValue("spyIndex", out var text))
            int.TryParse(text, out spy);
        var mask = device.MouseSpyMask;
        if (!surface.TrySpy(report, spy, ref mask, out var spyPressed, out var spyReleased))
        {
            if (report.Length > 3)
                device.OtherReports.AddOrUpdate(report[0].ToString("X2") + "/" + report[2].ToString("X2") + "/" + (report[3] >> 4).ToString("X"), 1, (_, count) => count + 1);
            return false;
        }
        if (spy >= 0 && report.Length > 2 && report[2] == spy)
        {
            Interlocked.Increment(ref device.SpyReports);
            device.MouseSpyMask = mask;
            device.SpyHeard = true;
        }
        var pressed = spyPressed.Where(name => name is not ("left" or "right")).ToList();
        var released = spyReleased.Where(name => name is not ("left" or "right")).ToList();
        if (pressed.Count > 2)
        {
            Serilog.Log.Information(
                "Mouse {Name} ignored combined mask {Mask:X4} ({Buttons}) so a startup report does not run several macros",
                device.Record.Nickname,
                mask,
                string.Join(",", pressed));
            return true;
        }
        if (pressed.Count > 0)
        {
            device.LastButtonUtc = DateTime.UtcNow;
            device.LastButton = string.Join(",", pressed);
            Serilog.Log.Information(
                "Mouse {Name} saw {Buttons} while {Foreground} is in front",
                device.Record.Nickname,
                device.LastButton,
                ForegroundProcess.Name());
        }
        foreach (var name in pressed)
        {
            if (!ButtonSettingDisabled(device, name))
                device.PendingInputs.Enqueue((name, true));
        }
        foreach (var name in released)
            device.PendingInputs.Enqueue((name, false));
        if (pressed.Count > 0 || released.Count > 0)
            HostActionsReady?.Invoke();
        return true;
    }

    // Runs on the HID read thread so scrolling has no poll latency. A custom
    // scroll-up/scroll-down binding plays through the normal host-action queue;
    // otherwise the notch is sent straight back to Windows.
    private void ReplayWheel(LiveDevice device, int wheelDelta)
    {
        if (wheelDelta == 0)
            return;
        Interlocked.Increment(ref _replayedNotches);
        var control = wheelDelta > 0 ? "scroll-up" : "scroll-down";
        if (CustomScrollBinding(device, control))
        {
            var repeat = HostMacros.RepeatForControl(ActiveProfile(device), control);
            var now = Environment.TickCount64;
            if (repeat == HostMacros.RepeatToggle)
            {
                // A flick is many notches. Keep one edge for the whole burst,
                // then the next burst toggles the repeat off.
                var key = device.Record.InstanceId + "\n" + control;
                var bursting = key == _scrollToggleKey && now - _scrollToggleAt < 280;
                _scrollToggleKey = key;
                _scrollToggleAt = now;
                if (bursting)
                    return;
                if (!ButtonSettingDisabled(device, control))
                    device.PendingInputs.Enqueue((control, true));
                HostActionsReady?.Invoke();
                return;
            }

            if (repeat == HostMacros.RepeatHold)
            {
                var due = Volatile.Read(ref _scrollHoldUntil);
                var switched = _scrollHoldDevice != device || _scrollHoldControl != control;
                if (switched && _scrollHoldDevice is not null && _scrollHoldControl.Length > 0 && now < due)
                    _scrollHoldDevice.PendingInputs.Enqueue((_scrollHoldControl, false));
                var idle = due == 0 || now >= due || switched;
                _scrollHoldDevice = device;
                _scrollHoldControl = control;
                Volatile.Write(ref _scrollHoldUntil, now + 200);
                if (idle && !ButtonSettingDisabled(device, control))
                    device.PendingInputs.Enqueue((control, true));
                if (Interlocked.CompareExchange(ref _scrollHoldGate, 1, 0) == 0)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            while (!_stop.IsCancellationRequested)
                            {
                                var due = Volatile.Read(ref _scrollHoldUntil);
                                var wait = due - Environment.TickCount64;
                                if (due == 0 || wait > 0)
                                {
                                    await Task.Delay(wait > 0 ? (int)Math.Clamp(wait, 20, 200) : 400, _stop.Token).ConfigureAwait(false);
                                    continue;
                                }

                                await Task.Delay(40, _stop.Token).ConfigureAwait(false);
                                var seen = Volatile.Read(ref _scrollHoldUntil);
                                if (seen == 0 || Environment.TickCount64 < seen)
                                    continue;
                                if (Interlocked.CompareExchange(ref _scrollHoldUntil, 0, seen) != seen)
                                    continue;
                                var heldDevice = _scrollHoldDevice;
                                var heldControl = _scrollHoldControl;
                                if (heldDevice is not null && !string.IsNullOrEmpty(heldControl))
                                {
                                    heldDevice.PendingInputs.Enqueue((heldControl, false));
                                    HostActionsReady?.Invoke();
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _scrollHoldGate, 0);
                        }
                    });
                }

                HostActionsReady?.Invoke();
                return;
            }

            if (!ButtonSettingDisabled(device, control))
                device.PendingInputs.Enqueue((control, true));
            device.PendingInputs.Enqueue((control, false));
            HostActionsReady?.Invoke();
            return;
        }

        if (!ButtonSettingDisabled(device, control))
            MacroEngine.SendWheelDelta(wheelDelta);
    }

    private bool CustomScrollBinding(LiveDevice device, string control)
    {
        var profile = ActiveProfile(device);
        if (profile?.Settings.TryGetValue("binding." + control, out var binding) != true)
            return false;
        return !(binding.ValueKind == JsonValueKind.Object
            && binding.TryGetProperty("action", out var action)
            && action.GetString() is "scroll-up" or "scroll-down");
    }

    private bool ButtonSettingDisabled(LiveDevice device, string controlId)
    {
        var profile = ActiveProfile(device);
        return profile?.Settings.TryGetValue("buttonDisabled." + controlId, out var stored) == true && HubJson.IsTrue(stored);
    }

    private void QueuePressed(LiveDevice device, DeviceSnapshot snapshot)
    {
        if (snapshot.Values.TryGetValue("releasedControls", out var released) && !string.IsNullOrWhiteSpace(released))
        {
            foreach (var control in released.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                device.PendingInputs.Enqueue((control, false));
            HostActionsReady?.Invoke();
        }

        if (snapshot.Values.TryGetValue("pressedControls", out var list) && !string.IsNullOrWhiteSpace(list))
        {
            foreach (var control in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (control == "mute" && DateTime.UtcNow - device.BoomMuteUtc <= TimeSpan.FromMilliseconds(400))
                    continue;
                device.PendingInputs.Enqueue((control, true));
            }
            HostActionsReady?.Invoke();
            return;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.HighlightControlId)
            && snapshot.HighlightControlId is not "left" and not "right" and not "middle"
            && (snapshot.HighlightControlId != "mute" || DateTime.UtcNow - device.BoomMuteUtc > TimeSpan.FromMilliseconds(400)))
        {
            device.PendingInputs.Enqueue((snapshot.HighlightControlId, true));
            HostActionsReady?.Invoke();
        }
    }

    public void NoteHeadsetButtons(byte mask)
    {
        byte pressed;
        byte released;
        var now = DateTime.UtcNow;
        bool mic;
        bool wheelDown;
        bool wheelUp;
        bool wheelLong;
        lock (_buttonGate)
        {
            pressed = (byte)((mask ^ _headsetButtons) & mask);
            released = (byte)((mask ^ _headsetButtons) & _headsetButtons);
            _headsetButtons = mask;
            mic = (pressed & 0x08) != 0 && now - _lastMicUtc > TimeSpan.FromMilliseconds(300);
            if (mic)
                _lastMicUtc = now;
            wheelDown = (pressed & 0x04) != 0;
            if (wheelDown)
            {
                _wheelDownUtc = now;
                _wheelLongSent = false;
            }

            wheelLong = (mask & 0x04) != 0 && !_wheelLongSent && now - _wheelDownUtc >= TimeSpan.FromMilliseconds(700);
            if (wheelLong)
            {
                _wheelLongSent = true;
                _lastWheelUtc = now;
            }

            wheelUp = (released & 0x04) != 0 && !_wheelLongSent && now - _lastWheelUtc > TimeSpan.FromMilliseconds(300);
            if (wheelUp)
                _lastWheelUtc = now;
        }

        if (mic)
            Observe(HeadsetMicButtonAsync(), "headset mute button");
        if (wheelLong)
            Observe(HeadsetActionButtonAsync(true), "headset action hold");
        else if (wheelUp)
            Observe(HeadsetActionButtonAsync(false), "headset action");
    }

    public void RaisePrompt(string instanceId, string name)
    {
        var device = Find(instanceId);
        if (device is null || string.IsNullOrWhiteSpace(name))
            return;
        device.Snapshot.Values["promptEvent"] = name;
        Touch();
    }

    public Task HeadsetPowerButtonAsync()
    {
        var device = HeadsetDevice();
        if (device is null)
            return Task.CompletedTask;
        TryHostBinding(device, "power");
        return Task.CompletedTask;
    }

    private bool TryHostBinding(LiveDevice device, string controlId)
    {
        if (!HostMacros.HasAssignment(ActiveProfile(device), controlId))
            return false;
        device.Snapshot.HighlightControlId = controlId;
        HostActionsReady?.Invoke();
        Touch();
        return true;
    }

    public async Task HeadsetMicButtonAsync()
    {
        lock (_buttonGate)
        {
            if (DateTime.UtcNow - _lastMicUtc < TimeSpan.FromMilliseconds(300))
                return;
            _lastMicUtc = DateTime.UtcNow;
        }

        var device = HeadsetDevice();
        if (device is null)
            return;
        if (TryHostBinding(device, "mute"))
            return;
        // On boom-mute headsets this press is the boom arm itself; the headset mutes
        // in hardware and NoteBoomMute follows the arm. Toggling here as well would
        // fight the arm and broadcast a mute toggle to every app.
        if (device.Module.Caps().BoomMute)
            return;
        await ToggleMicrophoneMuteAsync(device).ConfigureAwait(false);
    }

    private void NoteHeadsetLink(LiveDevice device)
    {
        if (!device.Module.IsHeadset())
            return;
        if (device.Snapshot.Link is "starting")
            return;
        var online = device.Present && CorsairAudio.LinkOnline(device.Snapshot.Link);
        if (!online)
        {
            if (device.LinkDownSinceUtc == default)
                device.LinkDownSinceUtc = DateTime.UtcNow;
            if (DateTime.UtcNow - device.LinkDownSinceUtc < TimeSpan.FromSeconds(2))
                return;
        }
        else
            device.LinkDownSinceUtc = default;
        device.HeadsetQuiet = !online && device.Snapshot.Link is not ("unknown" or "" or "starting");
        if (device.HeadsetOnline == online)
            return;

        device.HeadsetOnline = online;
        Serilog.Log.Information(online
            ? "Headset link up {Instance} {Link}"
            : "Headset link down {Instance} {Link}", device.Record.InstanceId, device.Snapshot.Link);
    }

    private static bool TryReadBoom(LiveDevice device, out bool boomUp)
    {
        boomUp = false;
        if (!device.Snapshot.Values.TryGetValue("micUp", out var raw) || raw is not ("True" or "False"))
            return false;
        boomUp = raw.Equals("True", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private void NoteBoomMute(LiveDevice device)
    {
        if (!TryReadBoom(device, out var boomUp))
            return;
        NoteBoomMute(device, boomUp);
    }

    private void NoteBoomMute(LiveDevice device, bool boomUp)
    {
        if (!device.Module.Caps().BoomMute)
            return;
        if (device.Snapshot.BatteryPercent is null || !device.HeadsetOnline)
            return;
        if (device.HidRetryUtc > DateTime.UtcNow)
            return;
        var now = DateTime.UtcNow;
        if (device.BoomPending != boomUp)
        {
            device.BoomPending = boomUp;
            device.BoomPendingUtc = now;
            return;
        }

        if (now - device.BoomPendingUtc < TimeSpan.FromSeconds(2))
            return;
        if (device.LastBoomUp == boomUp)
            return;
        device.LastBoomUp = boomUp;
        device.BoomMuteUtc = now;
        UpdateSetting(device.Record.InstanceId, "muted", JsonSerializer.SerializeToElement(boomUp));
        AudioEndpoints.ApplyMicrophoneMute(boomUp, HeadsetCaptureId(device), notifyApps: false, endpointOnly: true);
        Observe(ApplyActiveAsync(device, "mic-mute"), "boom mute apply");
    }

    public Task RunHeadsetActionAsync(LiveDevice source, string? action)
    {
        var device = source.Module.IsHeadset() ? source : HeadsetDevice();
        if (device is null || string.IsNullOrWhiteSpace(action))
            return Task.CompletedTask;
        return action switch
        {
            "toggle-mute" => ToggleMicrophoneMuteAsync(device),
            "mute" => ApplyMicrophoneMuteAsync(device, true),
            "unmute" => ApplyMicrophoneMuteAsync(device, false),
            "eq-cycle" => CycleHeadsetEqAsync(device),
            "surround" => CycleHeadsetSurroundAsync(device),
            "power-off" => ShutdownHeadsetAsync(device),
            _ => Task.CompletedTask,
        };
    }

    private async Task ToggleMicrophoneMuteAsync(LiveDevice device)
    {
        var profile = ActiveProfile(device);
        var muted = profile?.Settings.TryGetValue("muted", out var element) == true && element.ValueKind == JsonValueKind.True;
        await ApplyMicrophoneMuteAsync(device, !muted).ConfigureAwait(false);
    }

    private async Task ApplyMicrophoneMuteAsync(LiveDevice device, bool muted)
    {
        SetMicrophoneMuted(device, muted, notifyApps: true);
        await ApplyActiveAsync(device, "mic-mute").ConfigureAwait(false);
    }

    public void SetMicrophoneMuted(LiveDevice device, bool muted, bool notifyApps, bool endpointOnly = false)
    {
        UpdateSetting(device.Record.InstanceId, "muted", JsonSerializer.SerializeToElement(muted));
        RaisePrompt(device.Record.InstanceId, muted ? "mic-off" : "mic-on");
        AudioEndpoints.ApplyMicrophoneMute(muted, HeadsetCaptureId(device), notifyApps, endpointOnly);
    }

    private void ApplyStoredMicrophoneMute(LiveDevice device)
    {
        var profile = ActiveProfile(device);
        var muted = profile?.Settings.TryGetValue("muted", out var element) == true && element.ValueKind == JsonValueKind.True;
        AudioEndpoints.ApplyMicrophoneMute(muted, HeadsetCaptureId(device), notifyApps: false);
    }

    public async Task HeadsetActionButtonAsync(bool longPress)
    {
        lock (_buttonGate)
        {
            if (DateTime.UtcNow - _lastWheelUtc < TimeSpan.FromMilliseconds(300))
                return;
            _lastWheelUtc = DateTime.UtcNow;
        }

        var device = HeadsetDevice();
        if (device is null)
            return;
        if (TryHostBinding(device, "volume"))
            return;
        if (longPress)
        {
            await CycleHeadsetSurroundAsync(device).ConfigureAwait(false);
            return;
        }

        await CycleHeadsetEqAsync(device).ConfigureAwait(false);
    }

    private async Task CycleHeadsetSurroundAsync(LiveDevice device)
    {
        var surround = ActiveProfile(device)?.Settings.TryGetValue("surround", out var stored) == true
            && (stored.ValueKind == JsonValueKind.True || (stored.ValueKind == JsonValueKind.String && stored.GetString() is "5.1" or "on"));
        var next = surround ? "stereo" : "5.1";
        UpdateSetting(device.Record.InstanceId, "surround", JsonSerializer.SerializeToElement(next));
        RaisePrompt(device.Record.InstanceId, next == "5.1" ? "surround-on" : "surround-off");
        await ApplyActiveAsync(device, "surround").ConfigureAwait(false);
    }

    private Task CycleHeadsetEqAsync(LiveDevice device)
    {
        var profile = ActiveProfile(device);
        var filter = profile?.Settings.TryGetValue("audioFilter", out var filterElement) == true ? filterElement.GetString() : "windows";
        if (filter is not "apo" and not "crossfeed")
            return Task.CompletedTask;

        var current = profile?.Settings.TryGetValue("eqPreset", out var preset) == true ? preset.GetString() : "Flat";
        var chosen = EqualizerPresets.NextCycle(Settings.General.EqualizerPresets, current);
        if (string.IsNullOrWhiteSpace(chosen))
            return Task.CompletedTask;
        var curve = EqualizerPresets.Get(chosen, Settings.General.EqualizerPresets);
        UpdateSetting(device.Record.InstanceId, "eqPreset", JsonSerializer.SerializeToElement(chosen));
        UpdateSetting(device.Record.InstanceId, "eqBands", JsonSerializer.SerializeToElement(curve));
        UpdateSetting(device.Record.InstanceId, "eqEnabled", JsonSerializer.SerializeToElement(true));
        ApplyHeadsetFilter(device);
        Touch();
        return Task.CompletedTask;
    }

    private LiveDevice? HeadsetDevice() =>
        _live.FirstOrDefault(device => device.ModuleActive && device.Module.IsHeadset());

    public async Task<ApplyResult> ShutdownHeadsetAsync(LiveDevice device)
    {
        device.Snapshot.Values["promptEvent"] = "shutdown";
        Touch();
        var beep = await ApplyActiveAsync(device, "auto-shutdown").ConfigureAwait(false);
        if (beep.Failed)
            return beep;
        await Task.Delay(1600).ConfigureAwait(false);
        var cut = await ApplyActiveAsync(device, "power-cut").ConfigureAwait(false);
        return cut.Failed ? cut : ApplyResult.Applied(device.Record.Nickname, ["shutdown beeps", "headset shutdown"]);
    }

    private string? ApplyHeadsetLayout(LiveDevice device, string action, List<string> written)
    {
        if (!device.Module.IsHeadset() || action is not ("apply" or "surround"))
            return null;
        var profile = ActiveProfile(device);
        var surround = false;
        if (profile?.Settings.TryGetValue("surround", out var stored) == true)
        {
            surround = stored.ValueKind == JsonValueKind.True
                || (stored.ValueKind == JsonValueKind.String && stored.GetString() is "5.1" or "on");
        }

        var endpoint = HeadsetPlayback(device);
        if (string.IsNullOrWhiteSpace(endpoint))
            return action == "surround" ? "The headset playback device was not found." : null;
        var effectsReady = false;
        string? effectsNote = null;
        if (surround && !EqualizerApo.InstalledOn(endpoint))
            effectsReady = CorsairOutputEffects.Ensure(endpoint, out effectsNote);
        var error = AudioEndpoints.SetSpeakerLayout(endpoint, surround, out var changed);
        if (error is not null)
            return action == "surround" ? error : null;
        if (changed || action == "surround")
            written.Add(surround ? "surround layout" : "stereo layout");
        if (surround && effectsReady)
            written.Add("Corsair Audio Output Effects");
        else if (action == "surround" && !string.IsNullOrWhiteSpace(effectsNote))
            written.Add(effectsNote);
        // Every full apply re-checks the filter so a profile switch brings its own
        // curve; unchanged files are not rewritten.
        var filter = ApplyHeadsetFilter(device);
        if (filter.Failed)
            return action == "surround" ? filter.Text : null;
        if (filter.WrittenToDevice)
            written.Add("equalizer");
        return null;
    }

    public ApplyResult ApplyHeadsetFilter(LiveDevice device)
    {
        try
        {
            return ApplyHeadsetFilterCore(device);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Headset filter was not applied for {Instance}", device.Record.InstanceId);
            return ApplyResult.NotApplied(device.Record.Nickname, "The equalizer could not be applied. " + ex.Message);
        }
    }

    private ApplyResult ApplyHeadsetFilterCore(LiveDevice device)
    {
        CrossfeedEngine.Stop();
        var profile = ActiveProfile(device);
        var filter = profile?.Settings.TryGetValue("audioFilter", out var filterElement) == true ? filterElement.GetString() : "windows";
        var enabled = profile?.Settings.TryGetValue("eqEnabled", out var flag) == true && flag.ValueKind == JsonValueKind.True;
        var micApo = profile?.Settings.TryGetValue("micApo", out var micFlag) == true && micFlag.ValueKind == JsonValueKind.True;
        var bands = ReadEqBands(profile);
        var endpoint = HeadsetPlayback(device);
        var endpoints = AudioEndpoints.List();
        var name = endpoints.FirstOrDefault(item => item.Id == endpoint)?.Name ?? device.Record.Nickname;
        if (micApo)
        {
            var capture = HeadsetCaptureId(device);
            var captureName = endpoints.FirstOrDefault(item => item.Id == capture)?.Name;
            if (!string.IsNullOrWhiteSpace(capture) && EqualizerApo.Installed)
            {
                try { EqualizerApo.EnsureMicConfig(captureName, capture); }
                catch (Exception ex) { Serilog.Log.Debug(ex, "Microphone Equalizer APO file was not written"); }
            }
        }
        if (filter is not "apo" and not "crossfeed")
        {
            if (EqualizerApo.Installed)
                EqualizerApo.Disable(micApo);
            return enabled
                ? ApplyResult.Saved(device.Record.Nickname) with { Text = device.Record.Nickname + " — the curve is saved. Windows cannot apply these ten bands, so the sound is unchanged." }
                : ApplyResult.Saved(device.Record.Nickname);
        }

        if (string.IsNullOrWhiteSpace(endpoint) || !EqualizerApo.InstalledOn(endpoint))
            return ApplyResult.Saved(device.Record.Nickname) with { Text = device.Record.Nickname + " — the curve is saved. Attach Equalizer APO to this device in System settings." };

        var enhancements = false;
        if (enabled || filter == "crossfeed")
        {
            var blocked = AudioEndpoints.EnsureEnhancements(endpoint, out enhancements);
            if (blocked is not null)
                return ApplyResult.NotApplied(device.Record.Nickname, blocked);
        }

        var text = EqualizerApo.ApplyPlayback(name, enabled, bands, filter == "crossfeed", false, endpoint, false);
        if (text == "applied")
            return ApplyResult.Applied(device.Record.Nickname, enhancements
                ? ["Windows audio enhancements", filter == "crossfeed" ? "crossfeed" : "equalizer"]
                : [filter == "crossfeed" ? "crossfeed" : "equalizer"]);
        if (text.StartsWith("Removed", StringComparison.OrdinalIgnoreCase) || text == "removed")
            return ApplyResult.Applied(device.Record.Nickname, [filter == "crossfeed" ? "crossfeed off" : "equalizer off"]);
        return ApplyResult.NotApplied(device.Record.Nickname, text);
    }

    private int[] ReadEqBands(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue("eqBands", out var element) == true && element.ValueKind == JsonValueKind.Array)
        {
            var values = element.EnumerateArray().Select(item => item.TryGetInt32(out var number) ? number : 0).ToArray();
            if (values.Length == EqualizerPresets.Frequencies.Length)
                return values;
        }

        var preset = profile?.Settings.TryGetValue("eqPreset", out var name) == true ? name.GetString() : "Flat";
        return EqualizerPresets.Get(preset, Settings.General.EqualizerPresets);
    }

    public IReadOnlyList<EqualizerPresetEntry> EqPresets() =>
        EqualizerPresets.Library(Settings.General.EqualizerPresets);

    public void AddEqPreset(string name, IReadOnlyList<int> bands)
    {
        if (!EqualizerPresets.Add(Settings.General.EqualizerPresets, name, bands))
            throw new InvalidOperationException("Give the preset a name.");
        Save();
        Touch();
    }

    public void RemoveEqPreset(string name)
    {
        EqualizerPresets.Remove(Settings.General.EqualizerPresets, name);
        Save();
        Touch();
    }

    public void SetEqPresetCycle(string name, bool cycle)
    {
        EqualizerPresets.SetCycle(Settings.General.EqualizerPresets, name, cycle);
        Save();
        Touch();
    }

    public void RestoreStandardEqPresets()
    {
        EqualizerPresets.Materialize(Settings.General.EqualizerPresets);
        EqualizerPresets.RestoreStandard(Settings.General.EqualizerPresets);
        Save();
        Touch();
    }

    public string SetMicrophoneApo(string instanceId, bool on)
    {
        var device = Find(instanceId) ?? throw new InvalidOperationException("Device is not connected.");
        UpdateSetting(instanceId, "micApo", JsonSerializer.SerializeToElement(on));
        if (!on)
        {
            ApplyHeadsetFilter(device);
            return "Equalizer APO is off for this microphone.";
        }

        if (!EqualizerApo.Installed)
            return "Equalizer APO is not installed.";
        var capture = HeadsetCaptureId(device);
        if (string.IsNullOrWhiteSpace(capture))
            return "No microphone endpoint was found.";
        var attached = EqualizerApo.InstalledOn(capture) ? null : EqualizerApo.EnsureInstalled(capture);
        if (attached is not null)
            return attached;
        var captureName = AudioEndpoints.List().FirstOrDefault(item => item.Id == capture)?.Name ?? "Microphone";
        EqualizerApo.EnsureMicConfig(captureName, capture);
        ApplyHeadsetFilter(device);
        return "Equalizer APO is on this microphone.";
    }

    public string OpenApoEditor(string instanceId, bool microphone)
    {
        var device = Find(instanceId) ?? throw new InvalidOperationException("Device is not connected.");
        if (!EqualizerApo.Installed)
            return "Equalizer APO is not installed.";
        var endpoints = AudioEndpoints.List();
        var playback = HeadsetPlayback(device);
        var capture = HeadsetCaptureId(device);
        var playbackName = endpoints.FirstOrDefault(item => item.Id == playback)?.Name ?? device.Record.Nickname;
        var captureName = endpoints.FirstOrDefault(item => item.Id == capture)?.Name ?? "Microphone";
        if (microphone)
        {
            if (string.IsNullOrWhiteSpace(capture))
                return "No microphone endpoint was found.";
            if (!EqualizerApo.InstalledOn(capture))
            {
                var attached = EqualizerApo.EnsureInstalled(capture);
                if (attached is not null)
                    return attached;
            }

            EqualizerApo.EnsureMicConfig(captureName, capture);
            UpdateSetting(instanceId, "micApo", JsonSerializer.SerializeToElement(true));
        }
        else
        {
            if (string.IsNullOrWhiteSpace(playback))
                return "No playback endpoint was found.";
            if (!EqualizerApo.InstalledOn(playback))
            {
                var attached = EqualizerApo.EnsureInstalled(playback);
                if (attached is not null)
                    return attached;
            }

            UpdateSetting(instanceId, "audioFilter", JsonSerializer.SerializeToElement("apo"));
        }

        ApplyHeadsetFilter(device);
        var files = new List<string>();
        if (microphone)
            files.Add(EqualizerApo.MicIncludeName);
        else
            files.Add(EqualizerApo.IncludeName);
        var profile = ActiveProfile(device);
        var playbackOn = profile?.Settings.TryGetValue("audioFilter", out var filter) == true && filter.GetString() is "apo" or "crossfeed";
        var micOn = profile?.Settings.TryGetValue("micApo", out var micFlag) == true && micFlag.ValueKind == JsonValueKind.True;
        if (microphone && playbackOn)
            files.Add(EqualizerApo.IncludeName);
        if (!microphone && micOn)
            files.Add(EqualizerApo.MicIncludeName);
        return EqualizerApo.OpenEditor([.. files]) ?? "";
    }

    public string? HeadsetPlaybackId(LiveDevice device) => HeadsetPlayback(device);

    private string? HeadsetPlayback(LiveDevice device)
    {
        var endpoints = AudioEndpoints.List().Where(item => item.Flow == "playback").ToList();
        var saved = ActiveProfile(device)?.Settings.TryGetValue("playbackEndpoint", out var stored) == true
            ? stored.GetString()
            : device.PlaybackEndpointId;
        var match = AudioRouting.Resolve(
            endpoints,
            saved,
            device.Record.Nickname,
            device.Record.Product,
            device.Hardware.Product,
            device.Hardware.BusReportedName,
            DeviceNaming.KnownModel(device.Hardware.VendorId, device.Hardware.ProductId));
        device.PlaybackEndpointId = match?.Id ?? "";
        return string.IsNullOrWhiteSpace(device.PlaybackEndpointId) ? null : device.PlaybackEndpointId;
    }

    public string? HeadsetCaptureId(LiveDevice device)
    {
        var endpoints = AudioEndpoints.List().Where(item => item.Flow == "capture").ToList();
        var saved = ActiveProfile(device)?.Settings.TryGetValue("captureEndpoint", out var stored) == true
            ? stored.GetString()
            : null;
        return AudioRouting.Resolve(
            endpoints,
            saved,
            device.Record.Nickname,
            device.Record.Product,
            device.Hardware.Product,
            device.Hardware.BusReportedName,
            DeviceNaming.KnownModel(device.Hardware.VendorId, device.Hardware.ProductId))?.Id;
    }

    private string? ProfileJsonForApply(LiveDevice device, ProfileDocument? profile)
    {
        if (profile is null)
            return null;
        if (!device.Module.Caps().HostEnergy)
            return JsonSerializer.Serialize(profile, HubJsonOptions.Indented);

        var energyMs = MouseEnergy.EffectiveRateMs(profile, ForegroundProcess.WantsFullRate());
        var wanted = MouseEnergy.WantedRateMs(profile);
        if (energyMs <= 0 || energyMs == wanted)
            return JsonSerializer.Serialize(profile, HubJsonOptions.Indented);

        var settings = new Dictionary<string, JsonElement>(profile.Settings, StringComparer.OrdinalIgnoreCase)
        {
            ["reportRateMs"] = JsonSerializer.SerializeToElement(energyMs),
        };
        var clone = new ProfileDocument
        {
            SchemaVersion = profile.SchemaVersion,
            ModuleId = profile.ModuleId,
            Id = profile.Id,
            Name = profile.Name,
            Activation = profile.Activation,
            Hotkey = profile.Hotkey,
            ForegroundExe = profile.ForegroundExe,
            Settings = settings,
        };
        return JsonSerializer.Serialize(clone, HubJsonOptions.Indented);
    }

    private static int _wheelNotches;
    private static long _lastWheelTicks;
    private static int _replayedNotches;
    private static int _wheelOther;

    // The same failing request (a sleeping mouse, an unplugged display) is
    // logged once, then at most every five minutes with a repeat count.
    private static readonly Dictionary<string, (DateTime LastUtc, int Suppressed)> FailureLog = [];

    private static bool ShouldLogFailure(string key, out int repeats)
    {
        lock (FailureLog)
        {
            var now = DateTime.UtcNow;
            if (FailureLog.TryGetValue(key, out var entry) && now - entry.LastUtc < TimeSpan.FromMinutes(5))
            {
                FailureLog[key] = (entry.LastUtc, entry.Suppressed + 1);
                repeats = 0;
                return false;
            }

            repeats = entry.Suppressed;
            FailureLog[key] = (now, 0);
            return true;
        }
    }

    // Physical wheel notches Windows received from a Logitech mouse (raw input, not
    // DeviceHub's own injected wheel events). Diagnostic for the G604 wheel.
    public static void NoteHardwareWheel(short delta)
    {
        var count = Interlocked.Increment(ref _wheelNotches);
        var now = DateTime.UtcNow.Ticks;
        var previous = Interlocked.Exchange(ref _lastWheelTicks, now);
        if (previous == 0 || now - previous > TimeSpan.TicksPerSecond * 20)
            Serilog.Log.Information("Wheel watch: hardware scrolling seen (notch {Count}, delta {Delta})", count, delta);
    }

    private void NoteMacroWatch()
    {
        if (DateTime.UtcNow < _macroWatchUtc)
            return;
        _macroWatchUtc = DateTime.UtcNow.AddMinutes(2);
        var lastWheel = Interlocked.Read(ref _lastWheelTicks);
        Serilog.Log.Information("Wheel watch: {Count} native wheel notches since start, last {Age}; {Replayed} replayed by DeviceHub",
            Volatile.Read(ref _wheelNotches), Age(lastWheel == 0 ? default : new DateTime(lastWheel, DateTimeKind.Utc)),
            Volatile.Read(ref _replayedNotches));
        foreach (var device in _live.Where(item => item.Module.IsMouse() && item.ModuleActive))
        {
            var phase = device.Snapshot.Values.TryGetValue("phase", out var phaseText) ? phaseText : "";
            var mode = device.Snapshot.Values.TryGetValue("onboardMode", out var modeText) ? modeText : "";
            var spy = device.Snapshot.Values.TryGetValue("spyIndex", out var spyText) ? spyText : "";
            string Val(string key) => device.Snapshot.Values.TryGetValue(key, out var text) ? text : "";
            Serilog.Log.Information(
                "Macro watch {Name}: phase {Phase}, mode {Mode}, spy {Spy}, wheelNative {WheelNative} (idx {WheelIndex} mode {WheelMode}), mapOk {MapOk} {Map}, dump {Dump} [{DumpDiag}], slots {Slots}, hid quiet {Quiet}, paused {Paused}, foreground {Foreground}, last button {Button} {ButtonAge}, last macro {MacroAge}, HID timeouts {Timeouts}",
                device.Record.Nickname,
                phase,
                mode,
                spy,
                Val("wheelNative"),
                Val("wheelIndex"),
                Val("wheelMode"),
                Val("spyMapOk"),
                Val("spyMap"),
                Val("dumpComplete"),
                Val("dumpDiag"),
                Val("onboardSlotList"),
                device.Snapshot.Values.TryGetValue("hidQuiet", out var quiet) ? quiet : "",
                Settings.General.Paused,
                ForegroundProcess.Name(),
                string.IsNullOrWhiteSpace(device.LastButton) ? "none" : device.LastButton,
                Age(device.LastButtonUtc),
                Age(device.LastMacroUtc),
                device.HidTimeouts);
            var other = device.OtherReports.ToArray();
            device.OtherReports.Clear();
            Serilog.Log.Information(
                "Mouse reports {Name} in the last 2 min: spy {Spy}, wheel {Wheel}, other {Other}",
                device.Record.Nickname,
                Interlocked.Exchange(ref device.SpyReports, 0),
                Interlocked.Exchange(ref device.WheelReports, 0),
                other.Length == 0 ? "none" : string.Join(" ", other.OrderBy(item => item.Key).Select(item => item.Key + "x" + item.Value)));
        }
    }

    private static string Age(DateTime utc) =>
        utc == default ? "never" : Math.Max(0, (int)(DateTime.UtcNow - utc).TotalSeconds) + "s ago";

    private void MaybeIdleLights()
    {
        if (Settings.General.Paused || CaptureActive)
            return;
        var energyOn = _live.Any(item =>
            item.Module.Caps().HostEnergy
            && MouseEnergy.Enabled(ActiveProfile(item)));
        if (!energyOn)
            return;
        var idle = UserIdle.IsIdle();
        foreach (var device in _live)
        {
            if (!device.Module.Caps().SoftwareLamps || !device.ModuleActive || !device.Present)
                continue;
            if (idle && !device.LightsSleeping)
            {
                device.LightsSleeping = true;
                Observe(ApplyActiveAsync(device, "light:off"), "idle lights off");
            }
            else if (!idle && device.LightsSleeping)
            {
                device.LightsSleeping = false;
                Observe(ApplyActiveAsync(device), "idle lights on");
            }
        }
    }

    private void MaybeAutoSwitch()
    {
        if (Settings.General.Paused || CaptureActive)
            return;
        var foreground = ForegroundProcess.Name();
        if (foreground.Length == 0 || foreground.Contains("DeviceHub", StringComparison.OrdinalIgnoreCase))
            return;
        string? foregroundPath = null;
        foreach (var device in _live)
        {
            if (device.Record.ProfileLocked)
                continue;
            ProfileDocument? match = null;
            var bestScore = 0;
            foreach (var profile in ProfileLibrary.List(device.Record.InstanceId))
            {
                if (profile.Activation != "app" || string.IsNullOrWhiteSpace(profile.ForegroundExe))
                    continue;
                foregroundPath ??= ForegroundProcess.ImagePath();
                var score = AppMatchScore(profile.ForegroundExe, foreground, foregroundPath);
                if (score > bestScore)
                {
                    bestScore = score;
                    match = profile;
                }
            }

            // An app without its own profile keeps whatever profile is active now;
            // there is no fallback to a default profile.
            if (match is null || match.Id == device.Record.ActiveProfileId)
                continue;
            if (_autoSwitchAt.TryGetValue(device.Record.InstanceId, out var switched) && DateTimeOffset.UtcNow - switched < TimeSpan.FromSeconds(2))
                continue;
            _autoSwitchAt[device.Record.InstanceId] = DateTimeOffset.UtcNow;
            Observe(SwitchProfileAsync(device.Record.InstanceId, match.Id), "app profile switch");
        }
    }

    // 2 = same exe path, 1 = same exe name (path unknown or the profile stores a
    // bare name), 0 = no match. A different path with the same name is no match.
    public static int AppMatchScore(string profileExe, string foregroundName, string? foregroundPath)
    {
        var stored = profileExe.Trim().Trim('"');
        if (stored.Length == 0 || foregroundName.Length == 0)
            return 0;
        var storedName = Path.GetFileNameWithoutExtension(stored);
        if (!storedName.Equals(foregroundName, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (!Path.IsPathRooted(stored) || string.IsNullOrWhiteSpace(foregroundPath))
            return 1;
        return string.Equals(Path.GetFullPath(stored), Path.GetFullPath(foregroundPath), StringComparison.OrdinalIgnoreCase) ? 2 : 0;
    }

    public string? ConsumePrompt()
    {
        var prompt = PendingPrompt;
        PendingPrompt = null;
        return prompt;
    }

    private void Touch() => Changed?.Invoke();

    private static async void Observe(Task task, string what)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "{What} failed.", what);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { /* shutting down */ }
        }
        if (_vendorWatch is not null)
        {
            try { await _vendorWatch.ConfigureAwait(false); } catch { /* shutting down */ }
        }

        foreach (var device in _live.Where(item => item.Module.IsMouse() && item.ModuleActive))
        {
            // Hand the buttons and the wheel back to the mouse, or it stays silent
            // until it reconnects.
            try { await StopMouseListenerAsync(device).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception ex) { Serilog.Log.Debug(ex, "Mouse listener was not stopped on exit"); }
        }

        foreach (var device in _live)
        {
            device.Session?.Dispose();
            device.Session = null;
        }
        CrossfeedEngine.Stop();
        if (_modules is not null)
            await _modules.DisposeAsync().ConfigureAwait(false);
        Serilog.Log.CloseAndFlush();
    }
}

public static class ForegroundProcess
{
    public static string Name()
    {
        var hwnd = GetForegroundWindow();
        return hwnd == IntPtr.Zero ? "" : NameFrom(hwnd);
    }

    // Full image path of the foreground process. Works for elevated games too
    // (limited query rights), unlike Process.MainModule.
    public static string ImagePath()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return "";
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero)
            return "";
        try
        {
            var buffer = new System.Text.StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static uint _elevatedPid;
    private static bool _elevatedAnswer;
    private static long _elevatedUntil;
    private static readonly bool SelfElevated = IsElevated((uint)Environment.ProcessId) == true;

    // Windows drops injected input aimed at an elevated window (Task Manager, MMC,
    // admin consoles) when it comes from a normal process. The wheel goes to the
    // window under the cursor, so that is the one checked.
    public static bool ElevatedUnderCursor()
    {
        if (SelfElevated || !GetCursorPos(out var point))
            return false;
        var hwnd = WindowFromPoint(point);
        if (hwnd == IntPtr.Zero)
            return false;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == _elevatedPid && Environment.TickCount64 < _elevatedUntil)
            return _elevatedAnswer;
        // A process whose token cannot be read from here is elevated or a system process.
        var answer = IsElevated(pid) != false;
        _elevatedPid = pid;
        _elevatedAnswer = answer;
        _elevatedUntil = Environment.TickCount64 + 2000;
        return answer;
    }

    private static bool? IsElevated(uint pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero)
            return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out var token))
                return null;
            try
            {
                return GetTokenInformation(token, 20, out var elevated, sizeof(int), out _) ? elevated != 0 : null;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(CursorPoint point);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int value, int length, out int returned);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int size);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public static bool WantsFullRate() =>
        (LooksLikeGame() || IsMediaEditor()) && !UserIdle.IsIdle(TimeSpan.FromMinutes(1));

    public static bool LooksLikeGame()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == GetDesktopWindow() || hwnd == GetShellWindow())
            return false;
        var name = NameFrom(hwnd);
        if (IsDesktopShell(name) || IsLauncher(name))
            return false;
        // Borderless fullscreen, or a game that lives in a store folder. This is
        // the check that was in place while the rate followed the game.
        var path = PathFrom(hwnd);
        if (IsBorderlessFullscreen(hwnd) || MouseEnergy.PathLooksLikeGame(path))
            return true;
        if (IsOrdinaryDesktopApp(name))
            return false;
        return MouseEnergy.ProcessLooksLikeGame(name, path);
    }

    private static bool IsBorderlessFullscreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var window))
            return false;
        var monitor = MonitorFromWindow(hwnd, 2);
        if (monitor == IntPtr.Zero)
            return false;
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
            return false;
        var covers = Math.Abs(window.Left - info.Monitor.Left) <= 2
            && Math.Abs(window.Top - info.Monitor.Top) <= 2
            && Math.Abs(window.Right - info.Monitor.Right) <= 2
            && Math.Abs(window.Bottom - info.Monitor.Bottom) <= 2;
        if (!covers)
            return false;
        const int caption = 0x00C00000;
        var style = GetWindowLong(hwnd, -16);
        return (style & caption) == 0;
    }

    public static bool IsMediaEditor()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == GetDesktopWindow() || hwnd == GetShellWindow())
            return false;
        return MouseEnergy.IsMediaEditor(NameFrom(hwnd), PathFrom(hwnd));
    }

    private static string NameFrom(IntPtr hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        try
        {
            return Process.GetProcessById((int)pid).ProcessName;
        }
        catch
        {
            return "";
        }
    }

    private static string PathFrom(IntPtr hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return "";
        // MainModule cannot be read for an elevated game. The limited query can.
        var process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero)
            return "";
        try
        {
            var buffer = new System.Text.StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? buffer.ToString() : "";
        }
        catch
        {
            return "";
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static bool IsDesktopShell(string name) =>
        name.Equals("explorer", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SearchHost", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
        || name.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)
        || name.Equals("LockApp", StringComparison.OrdinalIgnoreCase);

    private static bool IsOrdinaryDesktopApp(string name)
    {
        ReadOnlySpan<string> names =
        [
            "chrome", "msedge", "firefox", "opera", "brave", "cursor", "code", "devenv",
            "windowsterminal", "wt", "discord", "spotify", "slack", "teams", "notepad",
            "winword", "excel", "powerpnt", "outlook", "olk", "systemsettings",
            "applicationframehost", "vlc", "mpc-hc", "mpv",
        ];
        foreach (var candidate in names)
        {
            if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsLauncher(string name)
    {
        ReadOnlySpan<string> names =
        [
            "Battle.net", "Agent", "steam", "steamwebhelper", "EpicGamesLauncher",
            "GalaxyClient", "RiotClientUx", "RiotClientServices", "EADesktop", "Origin",
        ];
        foreach (var candidate in names)
        {
            if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public int Flags;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}

public static class Probe
{
    public static string Run()
    {
        var lines = new List<string>
        {
            "# Hardware bring-up",
            "",
            "Generated " + DateTimeOffset.Now.ToString("u"),
            "",
            "Secure Boot and memory integrity were not changed.",
            "",
            "## HID collections",
            "",
        };
        var devices = HidEnumerator.Enumerate();
        var g604 = 0;
        var voids = 0;
        var k200 = 0;
        foreach (var device in devices)
        {
            var vendor = device.Collections.Any(item => item.Vendor);
            var text = $"- {device.VendorId:X4}:{device.ProductId:X4} {device.Manufacturer} {device.Product} vendor={vendor} collections={device.Collections.Count}";
            lines.Add(text);
            if (device.VendorId == 0x046D && (device.ProductId is 0x4085 or 0xC539 || device.Product.Contains("G604", StringComparison.OrdinalIgnoreCase)))
                g604++;
            if (CorsairAudio.IsHeadset(device.VendorId, device.ProductId, device.Product))
                voids++;
            if (device.Product.Contains("K200", StringComparison.OrdinalIgnoreCase) || device.ProductId == 0x031D)
                k200++;
            if (device.VendorId is 0x046D or 0x1B1C)
            {
                lines.Add("  collections: " + string.Join(", ", device.Collections.Select(item => $"{item.UsagePage:X4}:{item.Usage:X4} in {item.InputLength} out {item.OutputLength}")));
            }
        }

        lines.Add("");
        lines.Add("## Read-only handshake");
        lines.Add("");
        foreach (var device in devices)
        {
            if (device.VendorId == 0x046D && device.ProductId == 0xC539)
                lines.AddRange(HandshakeReceiver(device));
            if (device.VendorId == 0x1B1C && device.ProductId == 0x0A51)
                lines.AddRange(HandshakeVoid(device));
        }

        lines.Add("");
        lines.Add("## Targets");
        lines.Add("");
        lines.Add($"- G604 or Lightspeed receiver interfaces seen: {g604}. A C539 receiver is claimed only after its HID++ name contains G604. Duplicate mice need two receivers or one receiver and one Bluetooth radio.");
        lines.Add($"- Corsair headset interfaces seen: {voids}.");
        lines.Add($"- K200 interfaces seen: {k200}. Other keyboards are not claimed.");
        lines.Add("");
        lines.Add("## Not confirmed on hardware in this pass");
        lines.Add("");
        lines.Add("- G604 onboard writes. Format 3 button tables are read at offset 32. Slot bytes are not written yet.");
        lines.Add("- Void auto-shutdown. No command is sent.");
        lines.Add("- Wired Void sidetone when the wireless feature report is rejected.");
        lines.Add("- Equalizer APO convolution. No commercial impulse response is bundled.");
        if (g604 == 0)
            lines.Add("- No G604 was connected, so HID++ readback was not captured.");
        if (voids == 0)
            lines.Add("- No Void headset was connected, so status, sidetone, and lights were not captured.");
        if (k200 == 0)
            lines.Add("- No K200 was connected. Software macros were not exercised on that keyboard.");
        lines.Add("- No update repository is configured. Signed Release checks run only after the Updates repository is set. Extra modules install from a .dhub file.");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static IEnumerable<string> HandshakeReceiver(PhysicalHidDevice device)
    {
        var vendors = device.Collections.Where(item => item.Vendor && item.OutputLength >= 20).ToList();
        if (vendors.Count == 0)
            vendors = device.Collections.Where(item => item.Vendor && item.OutputLength >= 7).ToList();
        if (vendors.Count == 0)
            return ["- C539 has no vendor output collection."];
        var lines = new List<string>();
        foreach (var vendor in vendors)
        {
            using var session = new VendorHidSession(vendor);
            if (!session.TryOpen())
            {
                lines.Add($"- C539 {vendor.UsagePage:X4}:{vendor.Usage:X4}: {session.OpenError}");
                continue;
            }

            var answered = false;
            foreach (var index in new byte[] { 0xFF, 0x01 })
            {
                foreach (var reportId in new byte[] { 0x10, 0x11 })
                {
                if ((reportId == 0x10 && vendor.OutputLength < 7) || (reportId == 0x11 && vendor.OutputLength < 20))
                    continue;
                var buffer = new byte[reportId == 0x10 ? 7 : 20];
                buffer[0] = reportId;
                    buffer[1] = index;
                    buffer[2] = 0x00;
                    buffer[3] = 0x18;
                    var result = session.Transact(new DeviceHub.ModuleSdk.ProtocolRequest
                    {
                        Id = "probe-ping",
                        Kind = DeviceHub.ModuleSdk.ReportKind.Output,
                        Buffer = buffer,
                        ResponseLength = buffer.Length,
                        Purpose = "probe ping",
                        TimeoutMs = 400,
                    });
                    var errorPacket = result.Ok && result.Response.Length > 2 && result.Response[2] == 0x8F;
                    lines.Add(result.Ok
                        ? $"- HID++ ping {vendor.UsagePage:X4}:{vendor.Usage:X4} report {reportId:X2} index {index:X2} {(errorPacket ? "error" : "answered")} {Convert.ToHexString(result.Response.Take(Math.Min(8, result.Response.Length)).ToArray())}"
                        : $"- HID++ ping {vendor.UsagePage:X4}:{vendor.Usage:X4} report {reportId:X2} index {index:X2}: {result.Message}");
                    answered |= result.Ok && !errorPacket;
                    if (result.Ok && !errorPacket && reportId == 0x11 && index == 0x01)
                        lines.Add(ReadReceiverName(session, index));
                }
            }

            if (answered)
                break;
        }

        return lines;
    }

    private static string ReadReceiverName(VendorHidSession session, byte index)
    {
        var lookup = new byte[20];
        lookup[0] = 0x11;
        lookup[1] = index;
        lookup[3] = 0x08;
        lookup[4] = 0x00;
        lookup[5] = 0x05;
        var feature = session.Transact(new DeviceHub.ModuleSdk.ProtocolRequest
        {
            Id = "probe-name-index",
            Kind = DeviceHub.ModuleSdk.ReportKind.Output,
            Buffer = lookup,
            ResponseLength = 20,
            Purpose = "probe name index",
            TimeoutMs = 500,
        });
        if (!feature.Ok || feature.Response.Length < 5 || feature.Response[2] == 0x8F)
            return "- Device name was not read.";
        var nameIndex = feature.Response[4];
        var query = new byte[20];
        query[0] = 0x11;
        query[1] = index;
        query[2] = nameIndex;
        query[3] = 0x18;
        var name = session.Transact(new DeviceHub.ModuleSdk.ProtocolRequest
        {
            Id = "probe-name",
            Kind = DeviceHub.ModuleSdk.ReportKind.Output,
            Buffer = query,
            ResponseLength = 20,
            Purpose = "probe name",
            TimeoutMs = 500,
        });
        if (!name.Ok || name.Response.Length < 6 || name.Response[2] == 0x8F)
            return "- Device name was not read.";
        var text = System.Text.Encoding.ASCII.GetString(name.Response, 4, name.Response.Length - 4).TrimEnd('\0', ' ');
        return "- Paired device name: " + text;
    }

    private static IEnumerable<string> HandshakeVoid(PhysicalHidDevice device)
    {
        var vendors = device.Collections.Where(item => item.Vendor).ToList();
        if (vendors.Count == 0)
            return ["- 0A51 has no vendor collection."];
        var lines = new List<string>();
        foreach (var vendor in vendors)
        {
            using var session = new VendorHidSession(vendor);
            if (!session.TryOpen())
            {
                lines.Add($"- 0A51 {vendor.UsagePage:X4}:{vendor.Usage:X4}: {session.OpenError}");
                continue;
            }

            var output = new byte[Math.Max(vendor.OutputLength, 2)];
            output[0] = 0xC9;
            output[1] = 0x64;
            var result = session.Transact(new DeviceHub.ModuleSdk.ProtocolRequest
            {
                Id = "probe-status",
                Kind = DeviceHub.ModuleSdk.ReportKind.Output,
                Buffer = output,
                ResponseLength = 5,
                Purpose = "probe status",
                TimeoutMs = 700,
            });
            var report = result.Response;
            if (report.Length < 5 || report[0] != 0x64)
                report = session.Drain().FirstOrDefault(item => item.Length >= 5 && item[0] == 0x64) ?? report;
            if (report.Length < 5 || report[0] != 0x64)
            {
                lines.Add($"- 0A51 {vendor.UsagePage:X4}:{vendor.Usage:X4} status: {result.Message ?? "no 0x64 report"}");
                continue;
            }

            var capacity = report[2] & 0x7F;
            var mic = (report[2] & 0x80) != 0;
            var link = CorsairAudio.LinkName(report[3]);
            lines.Add($"- Void status on {vendor.UsagePage:X4}:{vendor.Usage:X4}: battery {capacity}%, link {link}, micUp {mic}.");
            break;
        }

        return lines;
    }
}

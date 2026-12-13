using System.Collections.Concurrent;
using System.Text.Json;

namespace DeviceHub.Core;

public enum QueuedApplyState
{
    Waiting,
    Running,
    Done,
    Failed,
}

public sealed class QueuedApply
{
    public required string InstanceId { get; init; }
    public required string Action { get; init; }
    public string Label { get; internal set; } = "";
    public QueuedApplyState State { get; internal set; }
    public string? Error { get; internal set; }
    public string? SavedJson { get; internal set; }
    public DateTime FinishedUtc { get; internal set; }
    internal Task<ApplyResult> Work { get; set; } = Task.FromResult(new ApplyResult(false, false, ""));
}

// Monitor writes are slow (DDC), so each monitor gets its own queue: one monitor
// never waits for another, and the UI can show what is still pending.
public sealed partial class HubRuntime
{
    public static readonly TimeSpan QueueKeepFinished = TimeSpan.FromSeconds(3);
    private readonly ConcurrentDictionary<string, List<QueuedApply>> _queues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lanes = new(StringComparer.OrdinalIgnoreCase);

    public event Action? QueueChanged;

    public static bool QueuesApplies(LiveDevice device) => device.Module.IsMonitor();

    public IReadOnlyList<QueuedApply> QueueFor(string instanceId)
    {
        if (!_queues.TryGetValue(instanceId, out var items))
            return [];
        lock (items)
        {
            items.RemoveAll(item => item.State is QueuedApplyState.Done or QueuedApplyState.Failed
                && DateTime.UtcNow - item.FinishedUtc > QueueKeepFinished);
            return items.ToList();
        }
    }

    public bool HasQueuedApply(LiveDevice device)
    {
        if (!_queues.TryGetValue(device.Record.InstanceId, out var items))
            return false;
        lock (items)
            return items.Any(item => item.State is QueuedApplyState.Waiting or QueuedApplyState.Running);
    }

    private async Task<ApplyResult> ApplyQueuedAsync(LiveDevice device, string action)
    {
        // Alignment lines are nudged on one panel at a time.
        if (action is "overlayUp" or "overlayDown" or "overlayLeft" or "overlayRight")
            return await Enqueue(device, action).ConfigureAwait(false);

        var together = action.Equals("displayAlignment", StringComparison.OrdinalIgnoreCase);
        var work = new List<Task<ApplyResult>> { Enqueue(device, action) };
        foreach (var peer in LinkedMembers(device))
        {
            if (!together && SettingAction(action) && (Split(device, action) || Split(peer, action)))
                continue;
            CopyLinkedSettings(device, peer);
            work.Add(Enqueue(peer, action));
        }

        var results = await Task.WhenAll(work).ConfigureAwait(false);
        return results.FirstOrDefault(item => item.Failed) ?? results[0];
    }

    private Task<ApplyResult> Enqueue(LiveDevice device, string action)
    {
        var items = _queues.GetOrAdd(device.Record.InstanceId, _ => []);
        var label = QueueLabel(device, action);
        QueuedApply entry;
        lock (items)
        {
            // A waiting write reads the profile when it runs, so a second change to the
            // same setting rides along instead of queueing another write.
            // Commands (pixel cleaning, overlay nudges) are one-shot, so each click counts.
            var waiting = IsCommand(device, action)
                ? null
                : items.FirstOrDefault(item => item.State == QueuedApplyState.Waiting
                    && item.Action.Equals(action, StringComparison.OrdinalIgnoreCase));
            if (waiting is not null)
            {
                waiting.Label = label;
                Remember(device, waiting);
                QueueChanged?.Invoke();
                return waiting.Work;
            }

            entry = new QueuedApply { InstanceId = device.Record.InstanceId, Action = action, Label = label };
            Remember(device, entry);
            items.Add(entry);
            entry.Work = RunQueued(device, entry);
        }

        QueueChanged?.Invoke();
        return entry.Work;
    }

    private async Task<ApplyResult> RunQueued(LiveDevice device, QueuedApply entry)
    {
        await Task.Yield();
        var path = device.Hardware.Collections.FirstOrDefault()?.DevicePath ?? "";
        var lane = _lanes.GetOrAdd(device.Record.InstanceId, _ => new SemaphoreSlim(1, 1));
        MonitorInventory.NoteWriteWaiting(path, 1);
        ApplyResult result;
        try
        {
            await lane.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                entry.State = QueuedApplyState.Running;
                QueueChanged?.Invoke();
                Restore(device, entry);
                result = await ApplyActiveCore(device, entry.Action).ConfigureAwait(false);
                // HDR picture keeps reporting the previous value for a while after the
                // write has been stored. Putting that echo into the profile is what
                // snaps the choice back; the value that was sent is the one a restart reads.
                if (!result.Failed && entry.Action is "hdrSetting" or "gameVisual" or "sniper")
                    KeepSentPicture(device, entry);
                if (!result.Failed && !OthersWaiting(device, entry))
                    SyncMonitorProfile(device);
            }
            finally
            {
                lane.Release();
            }
        }
        catch (Exception ex)
        {
            result = ApplyResult.NotApplied(device.Record.Nickname, ex.Message);
        }
        finally
        {
            MonitorInventory.NoteWriteWaiting(path, -1);
        }

        entry.Error = result.Failed ? result.Text : null;
        entry.FinishedUtc = DateTime.UtcNow;
        entry.State = result.Failed ? QueuedApplyState.Failed : QueuedApplyState.Done;
        QueueChanged?.Invoke();
        _ = ClearFinishedLater();
        return result;
    }

    private async Task ClearFinishedLater()
    {
        try
        {
            await Task.Delay(QueueKeepFinished + TimeSpan.FromMilliseconds(100), _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        QueueChanged?.Invoke();
    }

    private void Remember(LiveDevice device, QueuedApply entry)
    {
        if (IsCommand(device, entry.Action))
            return;
        if (ActiveProfile(device)?.Settings.TryGetValue(entry.Action, out var value) == true)
            entry.SavedJson = value.GetRawText();
    }

    // A later click can land in the profile and then be overwritten by the read-back
    // of the command already running. Put the clicked value back before this one writes.
    private void Restore(LiveDevice device, QueuedApply entry)
    {
        if (entry.SavedJson is null || ActiveProfile(device) is not { } profile)
            return;
        profile.Settings[entry.Action] = JsonSerializer.Deserialize<JsonElement>(entry.SavedJson);
        ProfileLibrary.Save(device.Record.InstanceId, profile);
    }

    // The HDR register echoes the previous picture for several seconds after the
    // write is stored. A restart reads the sent value, so that echo must not
    // replace it.
    private static void KeepSentPicture(LiveDevice device, QueuedApply entry)
    {
        if (entry.SavedJson is null)
            return;
        var text = JsonSerializer.Deserialize<JsonElement>(entry.SavedJson);
        var shown = text.ValueKind == JsonValueKind.String ? text.GetString() : text.ToString();
        if (!string.IsNullOrWhiteSpace(shown))
            device.Snapshot.Values[entry.Action] = shown;
    }

    private bool SettingStillQueued(LiveDevice device, string key)
    {
        if (!_queues.TryGetValue(device.Record.InstanceId, out var items))
            return false;
        lock (items)
            return items.Any(item => item.State == QueuedApplyState.Waiting
                && item.Action.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    private bool OthersWaiting(LiveDevice device, QueuedApply current)
    {
        if (!_queues.TryGetValue(device.Record.InstanceId, out var items))
            return false;
        lock (items)
            return items.Any(item => !ReferenceEquals(item, current) && item.State == QueuedApplyState.Waiting);
    }

    private static bool IsCommand(LiveDevice device, string action) =>
        device.Module.Catalog.Pages
            .SelectMany(page => page.Fields)
            .Any(item => item.Kind == "command" && item.Key.Equals(action, StringComparison.OrdinalIgnoreCase));

    private string QueueLabel(LiveDevice device, string action)
    {
        if (IsCommand(device, action))
        {
            return device.Module.Catalog.Pages
                .SelectMany(page => page.Fields)
                .First(item => item.Key.Equals(action, StringComparison.OrdinalIgnoreCase)).Label;
        }

        switch (action)
        {
            case "apply":
                return "All settings";
            case "pixelClean":
                return "Pixel cleaning";
            case "displayMode":
                var settings = ActiveProfile(device)?.Settings;
                var resolution = settings?.TryGetValue("resolution", out var res) == true ? Text(res) : "";
                var refresh = settings?.TryGetValue("refreshRate", out var hz) == true ? Text(hz) : "";
                return "Display mode: " + resolution + (refresh.Length > 0 ? " @ " + refresh + " Hz" : "");
        }

        var field = device.Module.Catalog.Pages
            .SelectMany(page => page.Fields)
            .FirstOrDefault(item => item.Key.Equals(action, StringComparison.OrdinalIgnoreCase));
        var name = field?.Label ?? action;
        return ActiveProfile(device)?.Settings.TryGetValue(action, out var value) == true
            ? name + ": " + Text(value)
            : name;

        static string Text(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.True => "On",
            JsonValueKind.False => "Off",
            JsonValueKind.String => value.GetString() is "true" ? "On" : value.GetString() is "false" ? "Off" : value.GetString() ?? "",
            _ => value.ToString(),
        };
    }
}

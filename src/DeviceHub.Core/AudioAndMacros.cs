using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DeviceHub.Core;

public sealed class MacroStep
{
    public string Op { get; set; } = "";
    public int Vk { get; set; }
    public bool Down { get; set; } = true;
    public int Ms { get; set; }
    public string Button { get; set; } = "";
    // Numpad Enter shares VK_RETURN with the main Enter key. Ext marks the numpad key.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Ext { get; set; }
}

public sealed class HostMacro
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Repeat { get; set; } = "once";
    public List<MacroStep> Steps { get; set; } = [];
}

public static class HostMacros
{
    public const string SettingsKey = "macros";
    public const string RepeatOnce = "once";
    public const string RepeatHold = "hold";
    public const string RepeatToggle = "toggle";

    public static string NormalizeRepeat(string? value) =>
        value is RepeatHold or RepeatToggle ? value : RepeatOnce;

    public static string RepeatLabel(string? value) =>
        NormalizeRepeat(value) switch
        {
            RepeatHold => "Repeat until release",
            RepeatToggle => "Toggle repeat",
            _ => "Once per press",
        };

    public static List<HostMacro> Read(ProfileDocument? profile)
    {
        var macros = profile?.Settings.TryGetValue(SettingsKey, out var stored) == true && stored.ValueKind == JsonValueKind.Array
            ? stored.Deserialize<List<HostMacro>>(HubJsonOptions.Indented) ?? []
            : [];
        if (profile is null)
            return macros;
        foreach (var pair in profile.Settings.Where(item => item.Key.StartsWith("binding.", StringComparison.OrdinalIgnoreCase)))
        {
            var control = pair.Key["binding.".Length..];
            if (pair.Value.TryGetProperty("macroId", out var idElement))
            {
                var id = idElement.GetString();
                if (!string.IsNullOrWhiteSpace(id) && macros.All(item => item.Id != id))
                {
                    var steps = pair.Value.TryGetProperty("steps", out var orphan) && orphan.ValueKind == JsonValueKind.Array
                        ? orphan.Deserialize<List<MacroStep>>(HubJsonOptions.Indented) ?? []
                        : [];
                    macros.Add(new HostMacro
                    {
                        Id = id,
                        Name = BindingName(control),
                        Steps = steps,
                    });
                }
            }
            else if (pair.Value.TryGetProperty("action", out var action) && action.GetString() == "key"
                && pair.Value.TryGetProperty("vk", out var key) && key.TryGetInt32(out var vk) && vk != 0)
            {
                var id = BindingMacroId(control);
                if (macros.Any(item => item.Id == id))
                    continue;
                var mods = pair.Value.TryGetProperty("mods", out var modsElement) && modsElement.TryGetInt32(out var value) ? value : 0;
                var extended = pair.Value.TryGetProperty("ext", out var extElement) && extElement.ValueKind == JsonValueKind.True;
                macros.Add(new HostMacro
                {
                    Id = id,
                    Name = BindingName(control),
                    Steps = Chord(vk, mods, extended),
                });
            }
            else if (pair.Value.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array && steps.GetArrayLength() > 0)
            {
                var id = BindingMacroId(control);
                if (macros.Any(item => item.Id == id))
                    continue;
                macros.Add(new HostMacro
                {
                    Id = id,
                    Name = BindingName(control),
                    Steps = steps.Deserialize<List<MacroStep>>(HubJsonOptions.Indented) ?? [],
                });
            }
        }

        return macros;
    }

    public static string BindingMacroId(string controlId) => "binding-" + controlId;

    public static string? BindingControlId(string macroId) =>
        macroId.StartsWith("binding-", StringComparison.OrdinalIgnoreCase) ? macroId["binding-".Length..] : null;

    public static string BindingName(string controlId)
    {
        var name = controlId.Replace("key-", "Key ", StringComparison.OrdinalIgnoreCase);
        return string.IsNullOrWhiteSpace(name) ? "Device macro" : char.ToUpperInvariant(name[0]) + name[1..] + " macro";
    }

    public static List<MacroStep> Chord(int vk, int mods, bool extended = false)
    {
        var steps = new List<MacroStep>();
        void Down(int key, bool ext = false) => steps.Add(new MacroStep { Op = "key", Vk = key, Down = true, Ext = ext });
        void Up(int key, bool ext = false) => steps.Add(new MacroStep { Op = "key", Vk = key, Down = false, Ext = ext });
        if ((mods & ModCtrl) != 0)
            Down(0x11);
        if ((mods & ModAlt) != 0)
            Down(0x12);
        if ((mods & ModShift) != 0)
            Down(0x10);
        Down(vk, extended);
        Up(vk, extended);
        if ((mods & ModShift) != 0)
            Up(0x10);
        if ((mods & ModAlt) != 0)
            Up(0x12);
        if ((mods & ModCtrl) != 0)
            Up(0x11);

        return steps;
    }

    public static HostMacro? Find(ProfileDocument? profile, string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Read(profile).FirstOrDefault(item => item.Id == id);

    public static string? AssignedId(ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var binding) != true)
            return null;
        if (binding.TryGetProperty("action", out var action) && action.GetString() == "macro"
            && binding.TryGetProperty("macroId", out var id))
            return id.GetString();
        return null;
    }

    public static bool HasAssignment(ProfileDocument? profile, string controlId) =>
        AssignedKey(profile, controlId) is not null
        || !string.IsNullOrWhiteSpace(AssignedId(profile, controlId))
        || !string.IsNullOrWhiteSpace(AssignedHeadset(profile, controlId))
        || StepsForControl(profile, controlId).Count > 0;

    public static IReadOnlyList<(string Id, string Label)> HeadsetActions { get; } =
    [
        ("toggle-mute", "Toggle mute"),
        ("mute", "Mute microphone"),
        ("unmute", "Unmute microphone"),
        ("eq-cycle", "Next EQ preset"),
        ("surround", "Toggle surround"),
        ("power-off", "Shut off headset"),
    ];

    public static string HeadsetLabel(string? id) =>
        HeadsetActions.FirstOrDefault(item => item.Id == id).Label is { Length: > 0 } label
            ? label
            : "Headset action";

    public static string? AssignedHeadset(ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var binding) != true)
            return null;
        if (binding.TryGetProperty("action", out var action) && action.GetString() == "headset"
            && binding.TryGetProperty("headset", out var stored))
        {
            var id = stored.GetString();
            return HeadsetActions.Any(item => item.Id == id) ? id : null;
        }

        return null;
    }

    public const int ModCtrl = 1;
    public const int ModAlt = 2;
    public const int ModShift = 4;

    public static int? AssignedKey(ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var binding) != true)
            return null;
        if (binding.TryGetProperty("action", out var action) && action.GetString() == "key"
            && binding.TryGetProperty("vk", out var stored) && stored.TryGetInt32(out var vk) && vk != 0)
            return vk;
        return null;
    }

    public static bool AssignedExt(ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var binding) != true)
            return false;
        return binding.TryGetProperty("ext", out var stored) && stored.ValueKind == JsonValueKind.True;
    }

    public static int AssignedMods(ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var binding) != true)
            return 0;
        if (binding.TryGetProperty("mods", out var stored) && stored.TryGetInt32(out var mods))
            return mods;
        return 0;
    }

    public static bool ModsMatch(int required, bool ctrl, bool alt, bool shift)
    {
        if (required == 0)
            return true;
        if ((required & ModCtrl) != 0 && !ctrl)
            return false;
        if ((required & ModAlt) != 0 && !alt)
            return false;
        if ((required & ModShift) != 0 && !shift)
            return false;
        return true;
    }

    public static string ChordName(int vk, int mods, Func<int, string> keyName)
    {
        var parts = new List<string>();
        if ((mods & ModCtrl) != 0)
            parts.Add("Ctrl");
        if ((mods & ModAlt) != 0)
            parts.Add("Alt");
        if ((mods & ModShift) != 0)
            parts.Add("Shift");
        parts.Add(keyName(vk));
        return string.Join(" + ", parts);
    }

    public static IReadOnlyList<string> AssignedControls(ProfileDocument? profile, string macroId)
    {
        if (profile is null || string.IsNullOrWhiteSpace(macroId))
            return [];
        var bound = BindingControlId(macroId);
        return profile.Settings
            .Where(pair =>
            {
                if (!pair.Key.StartsWith("binding.", StringComparison.OrdinalIgnoreCase))
                    return false;
                var control = pair.Key["binding.".Length..];
                if (pair.Value.TryGetProperty("action", out var action) && action.GetString() == "macro"
                    && pair.Value.TryGetProperty("macroId", out var id) && id.GetString() == macroId)
                    return true;
                // A key binding is listed as its own macro. Another control that
                // merely shares the name must not be treated as the same assignment.
                if (bound is null || !control.Equals(bound, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (pair.Value.TryGetProperty("action", out var other) && other.GetString() == "macro")
                    return false;
                return pair.Value.TryGetProperty("vk", out _) || pair.Value.TryGetProperty("steps", out _);
            })
            .Select(pair => pair.Key["binding.".Length..])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<MacroStep> StepsForControl(ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var binding) != true)
            return [];
        var action = binding.TryGetProperty("action", out var actionElement) ? actionElement.GetString() : null;
        if (action == "macro")
        {
            var id = binding.TryGetProperty("macroId", out var stored) ? stored.GetString() : null;
            return Find(profile, id)?.Steps ?? [];
        }

        if (action == "key" && binding.TryGetProperty("vk", out var key) && key.TryGetInt32(out var vk) && vk != 0)
        {
            var mods = binding.TryGetProperty("mods", out var stored) && stored.TryGetInt32(out var value) ? value : 0;
            var extended = binding.TryGetProperty("ext", out var extElement) && extElement.ValueKind == JsonValueKind.True;
            return Chord(vk, mods, extended);
        }

        if (binding.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            return steps.Deserialize<List<MacroStep>>(HubJsonOptions.Indented) ?? [];
        return [];
    }

    public static string RepeatForControl(ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var binding) != true)
            return RepeatOnce;
        var action = binding.TryGetProperty("action", out var actionElement) ? actionElement.GetString() : null;
        if (action == "macro")
        {
            var id = binding.TryGetProperty("macroId", out var stored) ? stored.GetString() : null;
            return NormalizeRepeat(Find(profile, id)?.Repeat);
        }

        return RepeatOnce;
    }
}

public static class MacroEngine
{
    public static bool TraceOne { get; set; }
    public static DateTime TraceUntilUtc { get; set; }

    public static Task PlayAsync(IReadOnlyList<MacroStep> steps, CancellationToken cancellationToken) =>
        Task.Run(() => Play(steps, cancellationToken));

    private static void Play(IReadOnlyList<MacroStep> steps, CancellationToken cancellationToken)
    {
        var trace = TraceOne && DateTime.UtcNow < TraceUntilUtc;
        Serilog.Log.Information("Playing software macro with {Count} steps.", steps.Count);
        var group = new List<(int Vk, bool Down, bool Ext)>();
        var downKeys = new HashSet<(int Vk, bool Ext)>();
        var downButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool? direction = null;
        void Flush()
        {
            if (group.Count == 0)
                return;
            SendKeys(group);
            if (trace)
            {
                foreach (var key in group)
                    Serilog.Log.Debug("Trace binding key vk {Vk} down {Down}", key.Vk, key.Down);
            }

            group.Clear();
            direction = null;
        }

        void ReleasePartial()
        {
            Flush();
            foreach (var button in downButtons)
                SendMouse(button, false);
            if (downKeys.Count > 0)
                SendKeys(downKeys.Select(item => (item.Vk, false, item.Ext)).ToList());
            downButtons.Clear();
            downKeys.Clear();
        }

        try
        {
            foreach (var step in steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (step.Op == "key")
                {
                    if (direction is not null && direction != step.Down)
                    {
                        Flush();
                        if (!step.Down)
                            Thread.Sleep(5);
                    }

                    group.Add((step.Vk, step.Down, step.Ext));
                    if (step.Down)
                        downKeys.Add((step.Vk, step.Ext));
                    else
                        downKeys.Remove((step.Vk, step.Ext));
                    direction = step.Down;
                    continue;
                }

                Flush();
                if (step.Op == "delay")
                {
                    var left = Math.Clamp(step.Ms, 0, 5000);
                    while (left > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var slice = Math.Min(left, 30);
                        Thread.Sleep(slice);
                        left -= slice;
                    }
                }
                else if (step.Op == "mouse")
                {
                    SendMouse(step.Button, step.Down);
                    if (step.Down)
                        downButtons.Add(step.Button);
                    else
                        downButtons.Remove(step.Button);
                }
                else if (step.Op == "wheel")
                {
                    SendWheel(step.Ms == 0 ? 1 : step.Ms, step.Button.Equals("horizontal", StringComparison.OrdinalIgnoreCase));
                }
            }

            Flush();
        }
        catch (OperationCanceledException)
        {
            ReleasePartial();
            throw;
        }
    }

    public static void SendKeys(IReadOnlyList<(int Vk, bool Down)> keys) =>
        SendKeys(keys.Select(item => (item.Vk, item.Down, false)).ToList());

    public static void SendKeys(IReadOnlyList<(int Vk, bool Down, bool Ext)> keys)
    {
        if (keys.Count == 0)
            return;
        var inputs = new Input[keys.Count];
        for (var index = 0; index < keys.Count; index++)
            inputs[index] = KeyInput(keys[index].Vk, keys[index].Down, keys[index].Ext);
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent == inputs.Length)
            return;
        Serilog.Log.Warning("Key injection delivered {Sent} of {Count}. Win32 {Error}.", sent, inputs.Length, Marshal.GetLastPInvokeError());
    }

    public static void SendKey(int vk, bool down, bool extended = false) =>
        SendKeys([(vk, down, extended)]);

    private static Input KeyInput(int vk, bool down, bool extended)
    {
        var scan = (ushort)MapVirtualKey((uint)vk, 0);
        uint flags = down ? 0u : 2u;
        // Numpad Enter is VK_RETURN with the extended flag. Every other extended key has its own vk.
        if (extended || IsExtendedKey(vk))
            flags |= 1;
        return new Input
        {
            Type = 1,
            Ki = new KeybdInput
            {
                Vk = (ushort)vk,
                Scan = scan,
                Flags = flags,
            },
        };
    }

    private static bool IsExtendedKey(int vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2C or 0x2D or 0x2E
            or 0x6F or 0xA3 or 0xA5 or 0x5B or 0x5C or 0x5D
            or >= 0xA6 and <= 0xB7;

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    public static void SendMouse(string button, bool down)
    {
        var name = button.ToLowerInvariant();
        uint flag = name switch
        {
            "left" => down ? 0x0002u : 0x0004u,
            "right" => down ? 0x0008u : 0x0010u,
            "middle" => down ? 0x0020u : 0x0040u,
            "back" or "x1" => down ? 0x0080u : 0x0100u,
            "forward" or "x2" => down ? 0x0080u : 0x0100u,
            _ => 0,
        };
        if (flag == 0)
            return;
        uint data = name is "forward" or "x2" ? 2u : name is "back" or "x1" ? 1u : 0u;
        var input = new Input { Type = 0, Mi = new MouseInput { Flags = flag, MouseData = data } };
        _ = SendInput(1, [input], Marshal.SizeOf<Input>());
    }

    public static void ClickMouse(string button)
    {
        SendMouse(button, true);
        SendMouse(button, false);
    }

    public static void SendWheel(int ticks, bool horizontal) =>
        SendWheelDelta((Math.Clamp(ticks, -20, 20) == 0 ? 1 : Math.Clamp(ticks, -20, 20)) * 120, horizontal);

    public static void SendWheelDelta(int wheelDelta, bool horizontal = false)
    {
        if (wheelDelta == 0)
            return;
        wheelDelta = Math.Clamp(wheelDelta, -2400, 2400);
        if (ForegroundProcess.ElevatedUnderCursor() && HostService.TrySendWheel(wheelDelta, horizontal))
            return;
        var input = new Input
        {
            Type = 0,
            Mi = new MouseInput
            {
                MouseData = unchecked((uint)wheelDelta),
                Flags = horizontal ? 0x1000u : 0x0800u,
            },
        };
        var sent = SendInput(1, [input], Marshal.SizeOf<Input>());
        if (sent == 0)
            Serilog.Log.Warning("SendWheel failed error {Error} size {Size}", Marshal.GetLastPInvokeError(), Marshal.SizeOf<Input>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mi;
        [FieldOffset(8)] public KeybdInput Ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }
}

// A bound key or mouse button that stays down while the physical button is held,
// like a real keyboard: key down on press, typematic repeats at the Windows
// keyboard delay/rate, key up on release.
public static class HeldInputs
{
    private sealed class Held
    {
        public int Vk;
        public bool Ext;
        public int[] Mods = [];
        public string? Mouse;
        public CancellationTokenSource? Repeat;
    }

    private static readonly Dictionary<string, Held> Active = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public static bool IsHeld(string key)
    {
        lock (Gate)
            return Active.ContainsKey(key);
    }

    public static void PressKey(string key, int vk, int mods, bool extended = false)
    {
        var modKeys = new List<int>();
        if ((mods & HostMacros.ModCtrl) != 0)
            modKeys.Add(0x11);
        if ((mods & HostMacros.ModAlt) != 0)
            modKeys.Add(0x12);
        if ((mods & HostMacros.ModShift) != 0)
            modKeys.Add(0x10);
        var held = new Held { Vk = vk, Ext = extended, Mods = modKeys.ToArray(), Repeat = new CancellationTokenSource() };
        lock (Gate)
        {
            if (Active.ContainsKey(key))
                return;
            Active[key] = held;
        }

        MacroEngine.SendKeys(modKeys.Select(item => (item, true, false)).Append((vk, true, extended)).ToList());
        var token = held.Repeat.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var (delay, interval) = Typematic();
                await Task.Delay(delay, token).ConfigureAwait(false);
                while (true)
                {
                    lock (held)
                    {
                        if (token.IsCancellationRequested)
                            return;
                        MacroEngine.SendKey(vk, true, extended);
                    }

                    await Task.Delay(interval, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public static void PressMouse(string key, string button)
    {
        lock (Gate)
        {
            if (Active.ContainsKey(key))
                return;
            Active[key] = new Held { Mouse = button };
        }

        MacroEngine.SendMouse(button, true);
    }

    public static bool Release(string key)
    {
        Held? held;
        lock (Gate)
        {
            if (!Active.Remove(key, out held))
                return false;
        }

        Up(held);
        return true;
    }

    public static void ReleaseAll()
    {
        List<Held> all;
        lock (Gate)
        {
            all = Active.Values.ToList();
            Active.Clear();
        }

        foreach (var held in all)
            Up(held);
    }

    private static void Up(Held held)
    {
        if (held.Repeat is { } repeat)
        {
            lock (held)
            {
                try { repeat.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        if (held.Mouse is { } button)
        {
            MacroEngine.SendMouse(button, false);
            return;
        }

        MacroEngine.SendKeys(new[] { (held.Vk, false, held.Ext) }.Concat(held.Mods.Reverse().Select(item => (item, false, false))).ToList());
    }

    // Windows keyboard settings: delay 0..3 = 250..1000 ms, speed 0..31 = ~2.5..30 per second.
    private static (int DelayMs, int IntervalMs) Typematic()
    {
        var delay = 1;
        var speed = 31;
        _ = SystemParametersInfo(0x0016, 0, ref delay, 0);
        _ = SystemParametersInfo(0x000A, 0, ref speed, 0);
        var perSecond = 2.5 + (Math.Clamp(speed, 0, 31) * 27.5 / 31);
        return (250 * (Math.Clamp(delay, 0, 3) + 1), (int)Math.Round(1000 / perSecond));
    }

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);
}

public static class AudioEndpoints
{
    public static IReadOnlyList<AudioEndpoint> List()
    {
        var result = new List<AudioEndpoint>();
        try
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            Collect(enumerator, 0, result);
            Collect(enumerator, 1, result);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Audio endpoints could not be listed.");
        }

        return result;
    }

    public static string? DefaultId(string flow, int role = 0)
    {
        try
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            var dataFlow = flow == "capture" ? 1 : 0;
            if (enumerator.GetDefaultAudioEndpoint(dataFlow, role, out var device) != 0)
                return null;
            device.GetId(out var id);
            return id;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "The default {Flow} endpoint was not read.", flow);
            return null;
        }
    }

    public static IReadOnlyList<string> DefaultCaptureIds()
    {
        var ids = new List<string>();
        foreach (var role in new[] { 0, 1, 2 })
        {
            if (DefaultId("capture", role) is not { Length: > 0 } id)
                continue;
            if (ids.Any(item => item.Equals(id, StringComparison.OrdinalIgnoreCase)))
                continue;
            ids.Add(id);
        }

        return ids;
    }

    public static void SetMute(string id, bool mute)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id) || !TryGetVolume(id, out var volume) || volume is null)
                return;
            volume.SetMute(mute, Guid.Empty);
            Serilog.Log.Information("Set microphone mute {Mute} for {Id}", mute, id);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Microphone mute was not set for {Id}", id);
        }
    }

    public static void ApplyMicrophoneMute(bool mute, string? endpointId, bool notifyApps = true, bool endpointOnly = false)
    {
        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(endpointId))
            targets.Add(endpointId);
        if (!endpointOnly)
            targets.AddRange(DefaultCaptureIds());
        var ids = targets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var id in ids)
            SetMute(id, mute);
        if (!notifyApps)
            return;
        NotifyMicrophoneApps();
        foreach (var id in ids)
            SetMute(id, mute);
    }

    public const int MicrophoneMuteAppCommand = 24;

    public static void NotifyMicrophoneApps()
    {
        var lParam = (IntPtr)(MicrophoneMuteAppCommand << 16);
        _ = SendMessageTimeoutW((IntPtr)0xFFFF, 0x0319, IntPtr.Zero, lParam, 0x0002, 80, out _);
        Serilog.Log.Information("Broadcast microphone mute to communication apps.");
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr window, int msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    public static string? SetSpeakerLayout(string id, bool surround, out bool changed)
    {
        changed = false;
        IntPtr current = IntPtr.Zero;
        IntPtr proposed = IntPtr.Zero;
        try
        {
            var policy = (IPolicyConfigWin7)(object)new PolicyConfigClient();
            var read = policy.GetDeviceFormat(id, 0, out current);
            if (read != 0 || current == IntPtr.Zero)
                return "Windows did not return the headset mix format.";
            var header = new byte[18];
            Marshal.Copy(current, header, 0, header.Length);
            var extra = BitConverter.ToUInt16(header, 16);
            var total = Math.Clamp(18 + extra, 18, 64);
            var source = new byte[total];
            Marshal.Copy(current, source, 0, total);
            var next = HeadsetMixFormat.Build(source, surround);
            if (next.Unchanged)
                return null;
            proposed = Marshal.AllocHGlobal(next.Bytes.Length);
            Marshal.Copy(next.Bytes, 0, proposed, next.Bytes.Length);
            var write = policy.SetDeviceFormat(id, proposed, IntPtr.Zero);
            if (write != 0)
            {
                Serilog.Log.Warning("Headset speaker layout was refused for {Id} with code {Code}", id, write.ToString("X8"));
                return "Windows did not change the headset speaker layout (" + write.ToString("X8") + ").";
            }
            changed = true;
            Serilog.Log.Information("Headset mix for {Id} is now {Layout}", id, surround ? "7.1 surround" : "stereo");
            return null;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Headset speaker layout was not changed for {Id}", id);
            return "Windows did not change the headset speaker layout.";
        }
        finally
        {
            if (current != IntPtr.Zero)
                Marshal.FreeCoTaskMem(current);
            if (proposed != IntPtr.Zero)
                Marshal.FreeHGlobal(proposed);
        }
    }

    // Windows loads no APO (Equalizer APO included) on an endpoint whose "Audio
    // enhancements" are off (PKEY_AudioEndpoint_Disable_SysFx = 1). Turn them on
    // through the same policy call the Sound control panel uses; no admin needed.
    // Windows restarts the endpoint once when this changes.
    public static string? EnsureEnhancements(string id, out bool changed)
    {
        changed = false;
        var guid = EqualizerApo.EndpointGuid(id);
        if (guid is null)
            return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guid}\FxProperties");
            if (key?.GetValue(DisableSysFxName) is not int disabled || disabled == 0)
                return null;
            var policy = (IPolicyConfigWin7)(object)new PolicyConfigClient();
            var property = PropertyKeys.DisableSysFx;
            var value = new PropVariant { Vt = 19, UintVal = 0 };
            var result = policy.SetPropertyValue(id, 1, ref property, ref value);
            if (result != 0)
            {
                Serilog.Log.Warning("Audio enhancements were not turned on for {Id}: {Code}", id, result.ToString("X8"));
                return "Windows audio enhancements are off for the headset, so Equalizer APO cannot run. Turn on \"Audio enhancements\" for it in Windows sound settings.";
            }

            changed = true;
            Serilog.Log.Information("Turned on audio enhancements for {Id} so Equalizer APO loads.", id);
            return null;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Audio enhancements state was not changed for {Id}", id);
            return "Windows audio enhancements are off for the headset, so Equalizer APO cannot run. Turn on \"Audio enhancements\" for it in Windows sound settings.";
        }
    }

    private const string DisableSysFxName = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";

    public static void SetVolume(string id, float scalar, bool? mute)
    {
        try
        {
            if (TryGetVolume(id, out var volume) && volume is not null)
            {
                volume.SetMasterVolumeLevelScalar(Math.Clamp(scalar, 0, 1), Guid.Empty);
                if (mute is bool muted)
                    volume.SetMute(muted, Guid.Empty);
                Serilog.Log.Information("Set endpoint volume for {Id}", id);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Endpoint volume was not set for {Id}", id);
        }
    }

    public static (float Volume, bool Mute) ReadVolume(string id)
    {
        try
        {
            if (!TryGetVolume(id, out var volume) || volume is null)
                return (1, false);
            volume.GetMasterVolumeLevelScalar(out var level);
            volume.GetMute(out var mute);
            return (level, mute);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Endpoint volume was not read for {Id}", id);
            return (1, false);
        }
    }

    public static float Peak(string id)
    {
        try
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            enumerator.GetDevice(id, out var device);
            var iid = typeof(IAudioMeterInformation).GUID;
            device.Activate(ref iid, 1, IntPtr.Zero, out var obj);
            var meter = (IAudioMeterInformation)obj;
            meter.GetPeakValue(out var peak);
            return peak;
        }
        catch
        {
            return 0;
        }
    }

    private static void Collect(IDeviceEnumerator enumerator, int flow, List<AudioEndpoint> result)
    {
        enumerator.EnumAudioEndpoints(flow, 1, out var collection);
        collection.GetCount(out var count);
        for (uint i = 0; i < count; i++)
        {
            collection.Item(i, out var device);
            device.GetId(out var id);
            device.OpenPropertyStore(0, out var store);
            var key = PropertyKeys.Name;
            result.Add(new AudioEndpoint(id, ReadProperty(store, key) is { Length: > 0 } name ? name : id, flow == 0 ? "playback" : "capture"));
        }
    }

    public static bool TryApoNames(string? endpointId, out string connection, out string device)
    {
        connection = "";
        device = "";
        if (string.IsNullOrWhiteSpace(endpointId) || !LooksLikeEndpointId(endpointId))
            return false;
        try
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            if (enumerator.GetDevice(endpointId, out var mm) != 0 || mm is null)
                return false;
            if (mm.OpenPropertyStore(0, out var store) != 0 || store is null)
                return false;
            connection = ReadProperty(store, PropertyKeys.DeviceDesc);
            device = ReadProperty(store, PropertyKeys.InterfaceFriendlyName);
            if (string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(connection))
            {
                var friendly = ReadProperty(store, PropertyKeys.Name);
                EqualizerApo.SplitFriendlyName(friendly, out var parsedConnection, out var parsedDevice);
                if (string.IsNullOrWhiteSpace(connection))
                    connection = parsedConnection;
                if (string.IsNullOrWhiteSpace(device))
                    device = parsedDevice;
            }

            return !string.IsNullOrWhiteSpace(connection) || !string.IsNullOrWhiteSpace(device);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Equalizer APO names were not read for {Id}", endpointId);
            return false;
        }
    }

    private static bool LooksLikeEndpointId(string id) =>
        id[0] == '{' && id.Contains("}.{", StringComparison.Ordinal);

    private static string ReadProperty(IPropertyStore store, PropertyKey key)
    {
        var value = new PropVariant();
        var hr = store.GetValue(ref key, out value);
        try
        {
            if (hr != 0 || value.Vt != 31 || value.PwszVal == IntPtr.Zero)
                return "";
            return Marshal.PtrToStringUni(value.PwszVal) ?? "";
        }
        finally
        {
            if (hr == 0)
                PropVariantClear(ref value);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    private static bool TryGetVolume(string id, out IAudioEndpointVolume? volume)
    {
        volume = null;
        try
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            enumerator.GetDevice(id, out var device);
            var iid = typeof(IAudioEndpointVolume).GUID;
            device.Activate(ref iid, 1, IntPtr.Zero, out var obj);
            volume = (IAudioEndpointVolume)obj;
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Endpoint {Id} has no volume control.", id);
            return false;
        }
    }
}

public sealed record AudioEndpoint(string Id, string Name, string Flow);

public static class SpatialAudioControl
{
    public static bool IsOn(string endpointId) => Active(ReadFormat(endpointId));

    private static bool Active(string? format) =>
        !string.IsNullOrWhiteSpace(format)
        && !format.Contains("00000000-0000-0000-0000-000000000000", StringComparison.OrdinalIgnoreCase);

    public static string? ReadFormat(string endpointId)
    {
        foreach (var id in DeviceIds(endpointId))
        {
            try
            {
                var config = Windows.Media.Audio.SpatialAudioDeviceConfiguration.GetForDeviceId(id);
                if (config is null)
                    continue;
                return config.DefaultSpatialAudioFormat;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Spatial format could not be read for {Id}", id);
            }
        }

        return null;
    }

    public static async Task<string> RequestSonicAsync(string endpointId)
    {
        foreach (var id in DeviceIds(endpointId))
        {
            try
            {
                var config = Windows.Media.Audio.SpatialAudioDeviceConfiguration.GetForDeviceId(id);
                if (config is null)
                    continue;
                var result = await config.SetDefaultSpatialAudioFormatAsync(Windows.Media.Audio.SpatialAudioFormatSubtype.WindowsSonic);
                if (result.Status == Windows.Media.Audio.SetDefaultSpatialAudioFormatStatus.Succeeded)
                    return "selected";
                Serilog.Log.Information("Windows Sonic result {Result} for {Id}", result.Status, id);
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Windows declined Sonic for {Id}", id);
            }
        }

        OpenSoundSettings();
        return "pending";
    }

    private static IEnumerable<string> DeviceIds(string endpointId)
    {
        if (!endpointId.Contains("MMDEVAPI", StringComparison.OrdinalIgnoreCase))
            yield return @"\\?\SWD#MMDEVAPI#" + endpointId + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        yield return endpointId;
    }

    public static async Task<string> RequestOffAsync(string endpointId)
    {
        foreach (var id in DeviceIds(endpointId))
        {
            try
            {
                var config = Windows.Media.Audio.SpatialAudioDeviceConfiguration.GetForDeviceId(id);
                if (config is null)
                    continue;
                var result = await config.SetDefaultSpatialAudioFormatAsync("{00000000-0000-0000-0000-000000000000}");
                if (result.Status == Windows.Media.Audio.SetDefaultSpatialAudioFormatStatus.Succeeded)
                    return "off";
                Serilog.Log.Information("Spatial off result {Result} for {Id}", result.Status, id);
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Windows declined to turn spatial sound off for {Id}", id);
            }
        }

        OpenSoundSettings();
        return "pending";
    }

    public static void OpenSoundSettings()
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ms-settings:sound",
            UseShellExecute = true,
        });
    }

    public static void OpenDolbyStore()
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ms-windows-store://pdp/?PFN=DolbyLaboratories.DolbyAccess_rz1tebttyb220",
            UseShellExecute = true,
        });
    }

    public static bool DolbyAccessInstalled()
    {
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            return manager.FindPackagesForUser(string.Empty).Any(package =>
                package.Id.Name.Contains("DolbyAccess", StringComparison.OrdinalIgnoreCase)
                || package.Id.Publisher.Contains("Dolby", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }
}

public static class EqualizerPresets
{
    public static readonly int[] Frequencies = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    public static IReadOnlyList<EqualizerPresetEntry> Standard { get; } =
    [
        new() { Name = "Flat", Bands = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0] },
        new() { Name = "Bass", Bands = [10, 8, 6, 3, 0, -1, -2, -2, -1, 0] },
        new() { Name = "Treble", Bands = [-2, -1, 0, 0, 1, 3, 6, 8, 10, 10] },
        new() { Name = "Vocal", Bands = [-2, -2, -1, 2, 5, 6, 4, 1, 0, -1] },
        new() { Name = "Game", Bands = [6, 4, 1, -2, 0, 3, 5, 4, 2, 0] },
        new() { Name = "Movie", Bands = [8, 6, 2, 0, 0, 2, 4, 6, 4, 2] },
        new() { Name = "Music", Bands = [4, 2, 0, 1, 3, 3, 2, 4, 6, 4] },
    ];

    public static IReadOnlyDictionary<string, int[]> Curves { get; } =
        Standard.ToDictionary(item => item.Name, item => item.Bands, StringComparer.OrdinalIgnoreCase);

    public static List<EqualizerPresetEntry> Library(IEnumerable<EqualizerPresetEntry>? stored)
    {
        var list = stored?
            .Where(item => !string.IsNullOrWhiteSpace(item.Name))
            .Select(Clone)
            .ToList() ?? [];
        return list.Count == 0 ? Standard.Select(Clone).ToList() : list;
    }

    public static void Materialize(List<EqualizerPresetEntry> stored)
    {
        if (stored.Count > 0)
            return;
        foreach (var item in Standard)
            stored.Add(Clone(item));
    }

    public static IReadOnlyList<string> CycleNames(IEnumerable<EqualizerPresetEntry>? stored) =>
        Library(stored).Where(item => item.Cycle).Select(item => item.Name).ToList();

    public static string? NextCycle(IEnumerable<EqualizerPresetEntry>? stored, string? current)
    {
        var library = Library(stored);
        if (library.All(item => !item.Cycle))
            return null;
        var start = library.FindIndex(item => string.Equals(item.Name, current, StringComparison.OrdinalIgnoreCase));
        for (var step = 1; step <= library.Count; step++)
        {
            var item = library[(Math.Max(start, -1) + step) % library.Count];
            if (item.Cycle)
                return item.Name;
        }

        return null;
    }

    public static int[] Get(string? name, IEnumerable<EqualizerPresetEntry>? stored = null)
    {
        foreach (var item in Library(stored))
        {
            if (string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
                return ClampBands(item.Bands);
        }

        return (int[])Curves["Flat"].Clone();
    }

    public static bool Add(List<EqualizerPresetEntry> stored, string name, IReadOnlyList<int> bands)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            return false;
        Materialize(stored);
        var existing = stored.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Bands = ClampBands(bands);
            existing.Name = name;
            return true;
        }

        stored.Add(new EqualizerPresetEntry { Name = name, Bands = ClampBands(bands), Cycle = true });
        return true;
    }

    public static bool Remove(List<EqualizerPresetEntry> stored, string name)
    {
        Materialize(stored);
        return stored.RemoveAll(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public static void SetCycle(List<EqualizerPresetEntry> stored, string name, bool cycle)
    {
        Materialize(stored);
        var item = stored.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            item.Cycle = cycle;
    }

    public static void RestoreStandard(List<EqualizerPresetEntry> stored)
    {
        foreach (var standard in Standard)
        {
            var existing = stored.FirstOrDefault(item => item.Name.Equals(standard.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                stored.Add(Clone(standard));
            else
            {
                existing.Bands = (int[])standard.Bands.Clone();
                existing.Cycle = true;
            }
        }
    }

    public static int[] ClampBands(IReadOnlyList<int> bands)
    {
        var copy = new int[Frequencies.Length];
        for (var i = 0; i < copy.Length; i++)
            copy[i] = i < bands.Count ? Math.Clamp(bands[i], -12, 12) : 0;
        return copy;
    }

    private static EqualizerPresetEntry Clone(EqualizerPresetEntry item) =>
        new()
        {
            Name = item.Name,
            Bands = ClampBands(item.Bands),
            Cycle = item.Cycle,
        };
}

public static class EqualizerApo
{
    public const string IncludeName = "devicehub.txt";
    public const string MicIncludeName = "devicehub-mic.txt";
    public const string BeginMarker = "# DeviceHub-begin";
    public const string EndMarker = "# DeviceHub-end";
    public const string BackupName = "config.txt.devicehub.bak";
    public const string PreMixClass = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";

    public static string? ConfiguredDirectory { get; set; }

    public static string? ConfigDirectory()
    {
        foreach (var candidate in FolderCandidates())
        {
            if (File.Exists(Path.Combine(candidate, "config.txt")))
                return candidate;
            var nested = Path.Combine(candidate, "config");
            if (File.Exists(Path.Combine(nested, "config.txt")))
                return nested;
        }

        return null;
    }

    private static IEnumerable<string> FolderCandidates()
    {
        if (!string.IsNullOrWhiteSpace(ConfiguredDirectory))
            yield return ConfiguredDirectory.Trim();
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EqualizerAPO", "config");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EqualizerAPO");
    }

    public static bool Installed => ConfigDirectory() is not null;

    public static string? EnsureInstalled(string endpointId)
    {
        if (!Installed)
            return "Equalizer APO is not installed, so it cannot be attached to a device.";
        if (InstalledOn(endpointId))
            return null;
        var script = Path.Combine(AppContext.BaseDirectory, "scripts", "Enable-HeadsetEqualizer.ps1");
        if (!File.Exists(script))
            return "The headset equalizer setup script is missing.";
        if (!HostService.TryRunScript("Enable-HeadsetEqualizer.ps1", endpointId, out var error))
        {
            Serilog.Log.Information("Equalizer APO was not attached for {Id}: {Error}", endpointId, error);
            return string.IsNullOrWhiteSpace(error)
                ? "Administrator permission was not granted for the headset equalizer."
                : error;
        }

        return InstalledOn(endpointId) ? null : "Equalizer APO was not attached to the selected device.";
    }

    public static bool InstalledOn(string endpointId)
    {
        var guid = EndpointGuid(endpointId);
        if (guid is null)
            return false;
        foreach (var flow in new[] { "Render", "Capture" })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flow}\{guid}\FxProperties");
                var local = key?.GetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1") as string;
                if (string.Equals(local, PreMixClass, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Equalizer APO registration could not be read for {Id} {Flow}", endpointId, flow);
            }
        }

        return false;
    }

    public static string? EndpointGuid(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return null;
        var match = Regex.Match(endpointId, @"\{([0-9a-fA-F-]{36})\}(?!.*\{)");
        return match.Success ? "{" + match.Groups[1].Value + "}" : null;
    }

    public static void SplitFriendlyName(string? friendlyName, out string connection, out string device)
    {
        connection = "";
        device = "";
        var text = (friendlyName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text))
            return;
        var match = Regex.Match(text, @"^(?<conn>.+?)\s+\((?:(?<idx>\d+)\s*-\s*)?(?<dev>.+)\)$");
        if (match.Success)
        {
            connection = match.Groups["conn"].Value.Trim();
            device = match.Groups["dev"].Value.Trim();
            return;
        }

        device = text;
    }

    public static string DevicePattern(string? friendlyName, string? endpointId = null)
    {
        var guid = EndpointGuid(endpointId) ?? EndpointGuid(friendlyName);
        string connection;
        string device;
        try
        {
            if (!AudioEndpoints.TryApoNames(endpointId, out connection, out device))
                SplitFriendlyName(friendlyName, out connection, out device);
        }
        catch
        {
            SplitFriendlyName(friendlyName, out connection, out device);
        }
        device = Regex.Replace(device ?? "", @"^\d+\s*-\s*", "");
        var parts = new[] { connection, device, guid }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(part => Regex.Replace(part!, @"[()]", " "))
            .Select(part => Regex.Replace(part, @"\s+", " ").Trim())
            .Where(part => part.Length > 0);
        return string.Join(" ", parts);
    }

    public static string GraphicEqCommand(IReadOnlyList<int> bands)
    {
        var parts = new List<string>();
        for (var i = 0; i < EqualizerPresets.Frequencies.Length && i < bands.Count; i++)
            parts.Add(EqualizerPresets.Frequencies[i] + " " + Math.Clamp(bands[i], -12, 12));
        return "GraphicEQ: " + string.Join("; ", parts);
    }

    public static string BuildHeadsetFile(bool equalizer, IReadOnlyList<int> bands, bool crossfeed, string? deviceName = null)
    {
        var lines = new List<string> { "# DeviceHub headset filter." };
        if (!string.IsNullOrWhiteSpace(deviceName))
            lines.Add("Device: " + deviceName.Trim());
        lines.Add("Channel: all");
        if (equalizer && bands.Count > 0)
        {
            var peak = bands.Max();
            if (peak > 0)
                lines.Add("Preamp: -" + peak + " dB");
            lines.Add(GraphicEqCommand(bands));
        }

        if (crossfeed)
            lines.AddRange(Bs2bCrossfeed.ApoCommands());
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    public static string ExtractUserConfig(string existing)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return "";
        var begin = existing.IndexOf(BeginMarker, StringComparison.OrdinalIgnoreCase);
        var elseAt = existing.IndexOf("Else:", StringComparison.OrdinalIgnoreCase);
        var endIf = existing.LastIndexOf("EndIf", StringComparison.OrdinalIgnoreCase);
        if (begin >= 0 && elseAt > begin && endIf > elseAt)
            return existing[(elseAt + "Else:".Length)..endIf].Trim();
        return existing.Trim();
    }

    public static string WrapUserConfig(string existing, bool includeMic = false)
    {
        _ = existing;
        var lines = new List<string>
        {
            BeginMarker,
            "Include: " + IncludeName,
        };
        if (includeMic)
            lines.Add("Include: " + MicIncludeName);
        lines.Add(EndMarker);
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    public static string ApplyPlayback(string endpointName, bool equalizer, IReadOnlyList<int> bands, bool crossfeed, bool surround, string? endpointId = null, bool includeMic = false)
    {
        includeMic = false;
        if (!Installed)
            return "Equalizer APO is not installed, so the headset curve was saved and the sound was not changed.";
        var pattern = DevicePattern(endpointName, endpointId);
        if (string.IsNullOrWhiteSpace(pattern))
            return "The headset playback device could not be isolated, so Equalizer APO was not changed.";
        try
        {
            WriteFiles(BuildHeadsetFile(equalizer || surround, bands, crossfeed, pattern), includeMic);
            Serilog.Log.Information("Wrote headset Equalizer APO config. Equalizer {Eq}, crossfeed {Cross}, device {Device}, pattern {Pattern}, mic {Mic}", equalizer, crossfeed, endpointName, pattern, includeMic);
            return equalizer || crossfeed || surround ? "applied" : "removed";
        }
        catch (UnauthorizedAccessException)
        {
            try
            {
                WriteElevated(BuildHeadsetFile(equalizer || surround, bands, crossfeed, pattern), WrapUserConfig(ReadMainOrEmpty(), includeMic));
                return "Windows asked for administrator permission to write the Equalizer APO config.";
            }
            catch (Exception ex)
            {
                return "The headset config was not written. " + ex.Message;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Headset audio config was not written");
            return "The headset config was not written. " + ex.Message;
        }
    }

    public static string Disable(bool includeMic = false)
    {
        try
        {
            WriteFiles(BuildHeadsetFile(false, [], false), includeMic);
            return "removed";
        }
        catch (UnauthorizedAccessException)
        {
            return "Removing the config needs administrator permission. DeviceHub left the file in place.";
        }
        catch (Exception ex)
        {
            return "The headset config was not written. " + ex.Message;
        }
    }

    private static string ReadMainOrEmpty()
    {
        var dir = ConfigDirectory();
        if (dir is null)
            return "";
        var main = Path.Combine(dir, "config.txt");
        return File.Exists(main) ? File.ReadAllText(main) : "";
    }

    public static string EnsureMicConfig(string? friendlyName, string? endpointId = null)
    {
        var dir = ConfigDirectory() ?? throw new InvalidOperationException("Equalizer APO is not installed.");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, MicIncludeName);
        var deviceLine = "Device: " + DevicePattern(friendlyName, endpointId);
        if (!File.Exists(path))
        {
            File.WriteAllText(path,
                "# DeviceHub microphone. Playback EQ and crossfeed stay off this path." + Environment.NewLine
                + deviceLine + Environment.NewLine
                + "Channel: all" + Environment.NewLine);
            return path;
        }

        var lines = File.ReadAllLines(path)
            .Where(line =>
                !line.StartsWith("GraphicEQ", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("Preamp:", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Include:", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Crossfeed", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Copy:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var index = lines.FindIndex(line => line.StartsWith("Device:", StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            lines[index] = deviceLine;
        else
            lines.Insert(0, deviceLine);
        if (!lines.Any(line => line.StartsWith("Channel:", StringComparison.OrdinalIgnoreCase)))
            lines.Add("Channel: all");
        File.WriteAllLines(path, lines);
        return path;
    }

    public static string? EditorPath()
    {
        foreach (var folder in FolderCandidates())
        {
            var root = folder.EndsWith("config", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(folder)
                : folder;
            if (string.IsNullOrWhiteSpace(root))
                continue;
            var editor = Path.Combine(root, "Editor.exe");
            if (File.Exists(editor))
                return editor;
        }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EqualizerAPO", "Editor.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    public static string? OpenEditor(params string[] files)
    {
        var editor = EditorPath();
        var dir = ConfigDirectory();
        if (editor is null)
            return "Equalizer APO's Configuration Editor was not found.";
        var names = files
            .Where(file => !string.IsNullOrWhiteSpace(file))
            .Select(file => Path.IsPathRooted(file) ? file : Path.Combine(dir ?? "", file))
            .Where(File.Exists)
            .Select(Path.GetFileName)
            .Where(name => !string.Equals(name, "config.txt", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0)
            return "The Equalizer APO config file was not found.";
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = editor,
                WorkingDirectory = dir ?? Path.GetDirectoryName(editor),
                UseShellExecute = false,
            };
            foreach (var name in names)
                start.ArgumentList.Add(name!);
            Process.Start(start);
            return null;
        }
        catch (Exception ex)
        {
            return "The Configuration Editor did not start. " + ex.Message;
        }
    }

    private static void WriteFiles(string headset, bool includeMic = false)
    {
        var dir = ConfigDirectory() ?? throw new InvalidOperationException("Equalizer APO is not installed.");
        Directory.CreateDirectory(dir);
        var main = Path.Combine(dir, "config.txt");
        var touched = false;
        if (File.Exists(main))
        {
            var current = File.ReadAllText(main);
            var backup = Path.Combine(dir, BackupName);
            if (!current.Contains(BeginMarker, StringComparison.OrdinalIgnoreCase) && !File.Exists(backup))
                File.WriteAllText(backup, current);
            var wrapped = WrapUserConfig(current, includeMic);
            if (!SameText(current, wrapped))
            {
                File.WriteAllText(main, wrapped);
                touched = true;
            }
        }
        else
        {
            File.WriteAllText(main, WrapUserConfig("", includeMic));
            touched = true;
        }

        var include = Path.Combine(dir, IncludeName);
        if (!File.Exists(include) || !SameText(File.ReadAllText(include), headset))
        {
            File.WriteAllText(include, headset);
            if (!touched)
                File.SetLastWriteTimeUtc(main, DateTime.UtcNow);
        }
    }

    private static bool SameText(string left, string right) =>
        string.Equals(left.Replace("\r\n", "\n"), right.Replace("\r\n", "\n"), StringComparison.Ordinal);

    private static void WriteElevated(string headset, string mainText)
    {
        var dir = ConfigDirectory() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EqualizerAPO", "config");
        var headsetPath = Path.Combine(dir, IncludeName);
        var mainPath = Path.Combine(dir, "config.txt");
        if (!HostService.TryWriteFile(headsetPath, headset, out var headsetError))
            throw new UnauthorizedAccessException(headsetError);
        if (!HostService.TryWriteFile(mainPath, mainText, out var mainError))
            throw new UnauthorizedAccessException(mainError);
    }
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal sealed class DeviceEnumeratorCom { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IDeviceCollection devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMmDevice endpoint);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMmDevice device);
    [PreserveSig] int NotImpl1();
    [PreserveSig] int NotImpl2();
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out IMmDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMmDevice
{
    [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activation, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetState(out uint state);
}

[ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out PropertyKey key);
    [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    [PreserveSig] int NotImpl1();
    [PreserveSig] int NotImpl2();
    [PreserveSig] int GetChannelCount(out uint count);
    [PreserveSig] int SetMasterVolumeLevel(float level, Guid context);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, Guid context);
    [PreserveSig] int GetMasterVolumeLevel(out float level);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    [PreserveSig] int SetChannelVolumeLevel(uint index, float level, Guid context);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint index, float level, Guid context);
    [PreserveSig] int GetChannelVolumeLevel(uint index, out float level);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint index, out float level);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, Guid context);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float peak);
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey
{
    public Guid Fmtid;
    public uint Pid;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort Vt;
    [FieldOffset(8)] public IntPtr PwszVal;
    [FieldOffset(8)] public uint UintVal;
}

internal static class PropertyKeys
{
    public static PropertyKey Name = new()
    {
        Fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        Pid = 14,
    };

    public static PropertyKey DeviceDesc = new()
    {
        Fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        Pid = 2,
    };

    public static PropertyKey DisableSysFx = new()
    {
        Fmtid = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"),
        Pid = 5,
    };

    public static PropertyKey InterfaceFriendlyName = new()
    {
        Fmtid = new Guid("026e516e-b814-414b-83cd-856d6fef4822"),
        Pid = 2,
    };
}

[ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
internal sealed class PolicyConfigClient { }

public static class CorsairOutputEffects
{
    public const string LocalEffect = "{a68deea6-139a-42eb-b487-f766e45f28bb}";
    public const string GlobalEffect = "{4f4a5efd-6d2d-4745-b3d5-5de0a5377ef7}";

    private static bool _setupAttempted;

    public static bool Ensure(string endpointId, out string? note)
    {
        note = null;
        if (Attached(endpointId))
            return true;
        if (_setupAttempted)
        {
            note = "Corsair effects were not attached";
            return false;
        }

        _setupAttempted = true;
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "CorsairGamingAudioPO64.dll")))
        {
            note = "Corsair effects are not installed";
            return false;
        }

        var script = Path.Combine(AppContext.BaseDirectory, "scripts", "Enable-CorsairOutputEffects.ps1");
        if (!File.Exists(script))
        {
            note = "Corsair effects setup script is missing";
            return false;
        }

        if (!HostService.TryRunScript("Enable-CorsairOutputEffects.ps1", null, out var error))
        {
            Serilog.Log.Information("Corsair Audio Output Effects were not configured for {Id}: {Error}", endpointId, error);
            note = string.IsNullOrWhiteSpace(error) ? "Corsair effects setup was declined" : error;
            return false;
        }

        if (Attached(endpointId))
            return true;
        note = "Corsair effects were not attached";
        return false;
    }

    public static bool Attached(string endpointId)
    {
        var guid = EndpointGuid(endpointId);
        if (guid is null)
            return false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guid}\FxProperties");
            if (key is null)
                return false;
            var local = key.GetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1") as string;
            var global = key.GetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},2") as string;
            return string.Equals(local, LocalEffect, StringComparison.OrdinalIgnoreCase)
                && string.Equals(global, GlobalEffect, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Corsair effect registration could not be read for {Id}", endpointId);
            return false;
        }
    }

    private static string? EndpointGuid(string endpointId)
    {
        var match = Regex.Match(endpointId, @"\.\{([0-9a-fA-F-]{36})\}$");
        return match.Success ? "{" + match.Groups[1].Value + "}" : null;
    }
}

public static class HeadsetMixFormat
{
    public static (byte[] Bytes, bool Unchanged) Build(byte[] source, bool surround)
    {
        var channels = surround ? (ushort)8 : (ushort)2;
        var mask = surround ? 0x63Fu : 3u;
        var rate = source.Length >= 8 ? BitConverter.ToUInt32(source, 4) : 48000u;
        if (rate < 8000 || rate > 384000)
            rate = 48000;
        var bits = source.Length >= 16 ? BitConverter.ToUInt16(source, 14) : (ushort)32;
        if (bits is not (16 or 24 or 32))
            bits = 32;
        var tag = source.Length >= 2 ? BitConverter.ToUInt16(source, 0) : (ushort)0xFFFE;
        var currentChannels = source.Length >= 4 ? BitConverter.ToUInt16(source, 2) : (ushort)0;
        var currentMask = tag == 0xFFFE && source.Length >= 24 ? BitConverter.ToUInt32(source, 20) : 0u;
        if (currentChannels == channels && (tag != 0xFFFE || currentMask == mask))
            return (source, true);

        var bytesPerSample = (ushort)Math.Max(1, bits / 8);
        var block = (ushort)(channels * bytesPerSample);
        var bytes = new byte[40];
        if (tag == 0xFFFE && source.Length >= 40)
            source.AsSpan(0, 40).CopyTo(bytes);
        BitConverter.TryWriteBytes(bytes.AsSpan(0), (ushort)0xFFFE);
        BitConverter.TryWriteBytes(bytes.AsSpan(2), channels);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), rate);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), rate * block);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), block);
        BitConverter.TryWriteBytes(bytes.AsSpan(14), bits);
        BitConverter.TryWriteBytes(bytes.AsSpan(16), (ushort)22);
        BitConverter.TryWriteBytes(bytes.AsSpan(18), bits);
        BitConverter.TryWriteBytes(bytes.AsSpan(20), mask);
        if (source.Length < 40 || tag != 0xFFFE)
        {
            var pcm = bits != 32;
            bytes[24] = pcm ? (byte)1 : (byte)3;
            bytes[26] = 0x10;
            bytes[27] = 0x80;
            bytes[29] = 0xAA;
            bytes[31] = 0x38;
            bytes[32] = 0x9B;
            bytes[33] = 0x71;
        }

        return (bytes, false);
    }
}

[ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfigWin7
{
    void Unused1();
    [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultFormat, out IntPtr format);
    void Unused3();
    [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
    void Unused5();
    void Unused6();
    void Unused7();
    void Unused8();
    [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, ref PropertyKey key, out PropVariant value);
    [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, ref PropertyKey key, ref PropVariant value);
    void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    void SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.I2)] short visible);
}

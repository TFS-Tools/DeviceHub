using System.Runtime.InteropServices;

namespace DeviceHub.Core;

public static class CrossfeedEngine
{
    private const uint Loopback = 0x00020000;
    private const uint EventCallback = 0x00040000;
    private const uint AutoConvertPcm = 0x80000000;
    private const uint SrcDefaultQuality = 0x08000000;
    private const uint OfficialFlags = Loopback | EventCallback | AutoConvertPcm;

    private static readonly object Gate = new();
    private static CancellationTokenSource? _cancel;
    private static Task? _task;
    private static string? _endpoint;
    private static int[] _bands = EqualizerPresets.Get("Flat");

    public static string? SetRunning(bool enabled, string? endpointId, IReadOnlyList<int>? bands = null)
    {
        _ = enabled;
        _ = bands;
        if (!string.IsNullOrWhiteSpace(endpointId))
            _endpoint = endpointId;
        Stop();
        return null;
    }

    public static void Stop()
    {
        lock (Gate)
            StopLocked();
    }

    private static IntPtr WaveStereo(int rate, int bits, bool ieeeFloat)
    {
        var bytes = (bits / 8) * 2;
        var format = new WaveFormatEx
        {
            FormatTag = (ushort)(ieeeFloat ? 3 : 1),
            Channels = 2,
            SampleRate = (uint)rate,
            AvgBytesPerSec = (uint)(rate * bytes),
            BlockAlign = (ushort)bytes,
            BitsPerSample = (ushort)bits,
            ExtraSize = 0,
        };
        var memory = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
        Marshal.StructureToPtr(format, memory, false);
        return memory;
    }

    private static void StopLocked()
    {
        _cancel?.Cancel();
        try { _task?.Wait(400); } catch { /* stopping */ }
        _cancel?.Dispose();
        _cancel = null;
        _task = null;
        SessionDucker.Restore(_endpoint);
    }

    private static void Run(string endpointId, IReadOnlyList<int> bands, CancellationToken cancellationToken, TaskCompletionSource<string?> started)
    {
        CaptureSession? capture = null;
        RenderSession? render = null;
        SessionDucker? ducked = null;
        try
        {
            CoInitializeEx(IntPtr.Zero, 0);
            capture = CaptureSession.Open(endpointId);
            if (capture is null)
            {
                started.TrySetResult("Windows did not open the crossfeed capture.");
                return;
            }

            render = RenderSession.Open(endpointId, capture.SampleRate);
            if (render is null)
            {
                started.TrySetResult("Windows did not open the headset for crossfeed playback.");
                return;
            }

            ducked = SessionDucker.TryOpen(endpointId, render.Volume, render.SessionId);
            var replace = ducked?.HasMuted == true && CaptureHasSignal(capture);
            if (ducked is not null && !replace)
            {
                Serilog.Log.Warning("Crossfeed mute silenced the capture; the original mix was restored.");
                ducked.Dispose();
                ducked = null;
            }

            var crossfeed = new Bs2bCrossfeed(capture.SampleRate);
            var equalizer = new PeakEqualizer();
            equalizer.Configure(capture.SampleRate, bands);
            var channels = capture.Channels;
            Serilog.Log.Information("Crossfeed started at {Rate} Hz, {Channels} channels, replace {Replace}", capture.SampleRate, channels, replace);
            started.TrySetResult(null);
            var lastDuck = DateTime.UtcNow;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (replace && DateTime.UtcNow - lastDuck > TimeSpan.FromMilliseconds(400))
                {
                    ducked?.Refresh();
                    lastDuck = DateTime.UtcNow;
                }

                var packet = capture.Read();
                if (packet is null)
                {
                    Thread.Sleep(2);
                    continue;
                }

                var output = new float[packet.Length];
                for (var frame = 0; frame + 1 < packet.Length; frame += channels)
                {
                    var left = packet[frame];
                    var right = packet[frame + 1];
                    var shaped = equalizer.Process(left, right);
                    var wet = crossfeed.Process(shaped.Left, shaped.Right);
                    output[frame] = Clamp(replace ? wet.Left : wet.Left - left);
                    output[frame + 1] = Clamp(replace ? wet.Right : wet.Right - right);
                }

                render.Write(output, channels);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Crossfeed stopped.");
            started.TrySetResult("Crossfeed stopped. " + ex.Message);
        }
        finally
        {
            ducked?.Dispose();
            render?.Dispose();
            capture?.Dispose();
        }
    }

    private static float Clamp(float value) => Math.Clamp(value, -1f, 1f);

    private static bool CaptureHasSignal(CaptureSession capture)
    {
        var peak = 0f;
        var until = DateTime.UtcNow.AddMilliseconds(220);
        while (DateTime.UtcNow < until)
        {
            var packet = capture.Read();
            if (packet is null)
            {
                Thread.Sleep(2);
                continue;
            }

            foreach (var sample in packet)
                peak = Math.Max(peak, Math.Abs(sample));
            if (peak > 0.003f)
                return true;
        }

        return false;
    }

    private sealed class CaptureSession : IDisposable
    {
        private ICrossfeedAudioClient? _client;
        private ICrossfeedCaptureClient? _capture;
        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        private int _bits = 16;
        private bool _ieeeFloat;
        private IntPtr _mixFormat;
        private IntPtr _ready;

        public static CaptureSession? Open(string endpointId)
        {
            foreach (var attempt in new[]
            {
                (Rate: 48000, Bits: 32, Float: true, Flags: OfficialFlags),
                (Rate: 48000, Bits: 16, Float: false, Flags: OfficialFlags),
                (Rate: 44100, Bits: 16, Float: false, Flags: OfficialFlags),
                (Rate: 48000, Bits: 32, Float: true, Flags: Loopback | AutoConvertPcm | SrcDefaultQuality),
            })
            {
                var session = TryProcessLoopback(WaveStereo(attempt.Rate, attempt.Bits, attempt.Float), attempt.Flags);
                if (session is not null)
                    return session;
            }

            return TryDeviceLoopback(endpointId);
        }

        private static CaptureSession? TryProcessLoopback(IntPtr format, uint flags)
        {
            var parameters = new AudioClientActivationParams
            {
                ActivationType = 1,
                TargetProcessId = (uint)Environment.ProcessId,
                ProcessLoopbackMode = 1,
            };
            var blob = Marshal.AllocHGlobal(Marshal.SizeOf<AudioClientActivationParams>());
            Marshal.StructureToPtr(parameters, blob, false);
            var variant = new AudioPropVariant { Vt = 65, BlobSize = Marshal.SizeOf<AudioClientActivationParams>(), BlobData = blob };
            var iid = typeof(ICrossfeedAudioClient).GUID;
            var ready = CreateEventW(IntPtr.Zero, false, false, null);
            var handler = new ActivationHandler
            {
                Format = format,
                Flags = flags,
                ReadyEvent = (flags & EventCallback) != 0 ? ready : IntPtr.Zero,
            };
            IntPtr operation = IntPtr.Zero;
            try
            {
                var hr = ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref iid, ref variant, handler, out operation);
                var finished = hr == 0 && handler.Ready.Wait(TimeSpan.FromSeconds(2));
                if (!finished || handler.Client is null || handler.Capture is null)
                {
                    Serilog.Log.Warning("Crossfeed process capture failed with {Code} flags {Flags}",
                        (handler.Result != 0 ? handler.Result : hr).ToString("X8"), flags.ToString("X8"));
                    Marshal.FreeCoTaskMem(format);
                    if (ready != IntPtr.Zero)
                        CloseHandle(ready);
                    return null;
                }

                var session = new CaptureSession
                {
                    _client = handler.Client,
                    _capture = handler.Capture,
                    _mixFormat = format,
                    _ready = handler.ReadyEvent,
                };
                session.ReadFormat(format);
                session._client.Start();
                Serilog.Log.Information("Crossfeed process capture is {Rate} Hz {Bits}-bit {Kind}", session.SampleRate, session._bits, session._ieeeFloat ? "float" : "pcm");
                return session;
            }
            finally
            {
                Marshal.FreeHGlobal(blob);
                if (operation != IntPtr.Zero)
                    Marshal.Release(operation);
            }
        }

        private static CaptureSession? TryDeviceLoopback(string endpointId)
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            var found = enumerator.GetDevice(endpointId, out var device);
            if (found != 0)
            {
                Serilog.Log.Warning("Crossfeed device {Id} was not opened ({Code}).", endpointId, found.ToString("X8"));
                found = enumerator.GetDefaultAudioEndpoint(0, 0, out device);
                if (found != 0)
                    return null;
            }

            var iid = typeof(ICrossfeedAudioClient).GUID;
            var activate = device.Activate(ref iid, 1, IntPtr.Zero, out var instance);
            if (activate != 0 || instance is not ICrossfeedAudioClient client)
            {
                Serilog.Log.Warning("Crossfeed device activate failed with {Code}", activate.ToString("X8"));
                return null;
            }

            client.GetMixFormat(out var format);
            if (format == IntPtr.Zero)
                format = WaveStereo(48000, 32, true);
            var init = client.Initialize(0, Loopback | AutoConvertPcm, 200000, 0, format, IntPtr.Zero);
            if (init != 0)
            {
                Serilog.Log.Warning("Crossfeed device loopback initialize failed with {Code}", init.ToString("X8"));
                if (format != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(format);
                return null;
            }

            var session = new CaptureSession { _client = client, _mixFormat = format };
            session.ReadFormat(format);
            var service = typeof(ICrossfeedCaptureClient).GUID;
            client.GetService(ref service, out var capture);
            session._capture = (ICrossfeedCaptureClient)capture;
            client.Start();
            Serilog.Log.Information("Crossfeed device capture is {Rate} Hz {Channels} ch", session.SampleRate, session.Channels);
            return session;
        }

        public float[]? Read()
        {
            if (_capture is null)
                return null;
            if (_ready != IntPtr.Zero && WaitForSingleObject(_ready, 20) != 0)
                return null;

            List<float>? values = null;
            while (true)
            {
                _capture.GetNextPacketSize(out var frames);
                if (frames == 0)
                    break;
                _capture.GetBuffer(out var data, out frames, out var flags, out _, out _);
                values ??= new List<float>((int)frames * Channels);
                if ((flags & 2) != 0)
                {
                    values.AddRange(new float[frames * Channels]);
                    _capture.ReleaseBuffer(frames);
                    continue;
                }

                if (_ieeeFloat)
                {
                    var buffer = new float[frames * Channels];
                    Marshal.Copy(data, buffer, 0, buffer.Length);
                    values.AddRange(buffer);
                }
                else
                {
                    var bytes = new byte[frames * Channels * (_bits / 8)];
                    Marshal.Copy(data, bytes, 0, bytes.Length);
                    if (_bits >= 32)
                    {
                        for (var i = 0; i + 3 < bytes.Length; i += 4)
                            values.Add(BitConverter.ToInt32(bytes, i) / 2147483648f);
                    }
                    else
                    {
                        for (var i = 0; i + 1 < bytes.Length; i += 2)
                            values.Add(BitConverter.ToInt16(bytes, i) / 32768f);
                    }
                }

                _capture.ReleaseBuffer(frames);
            }

            return values is { Count: > 0 } ? values.ToArray() : null;
        }

        private void ReadFormat(IntPtr format)
        {
            if (format == IntPtr.Zero)
            {
                Channels = 2;
                SampleRate = 44100;
                return;
            }

            var header = new byte[18];
            Marshal.Copy(format, header, 0, header.Length);
            Channels = Math.Max(2, (int)BitConverter.ToUInt16(header, 2));
            SampleRate = BitConverter.ToInt32(header, 4);
            _bits = Math.Max(16, (int)BitConverter.ToUInt16(header, 14));
            var tag = BitConverter.ToUInt16(header, 0);
            _ieeeFloat = tag == 3;
            if (tag == 0xFFFE && Marshal.SizeOf<WaveFormatEx>() + 22 <= 40)
            {
                var extra = new byte[22];
                try { Marshal.Copy(format + 18, extra, 0, extra.Length); _ieeeFloat = extra[6] == 0x03; }
                catch { _ieeeFloat = true; }
            }

            if (SampleRate < 8000)
                SampleRate = 44100;
        }

        public void Dispose()
        {
            try { _client?.Stop(); } catch { /* already stopped */ }
            if (_mixFormat != IntPtr.Zero)
                Marshal.FreeCoTaskMem(_mixFormat);
            if (_ready != IntPtr.Zero)
                CloseHandle(_ready);
        }
    }

    private sealed class RenderSession : IDisposable
    {
        private ICrossfeedAudioClient? _client;
        private ICrossfeedRenderClient? _render;
        private int _channels;
        private int _limit;
        private readonly Queue<float> _pending = new();
        public ISimpleAudioVolume? Volume { get; private set; }
        public string? SessionId { get; private set; }

        public static RenderSession? Open(string endpointId, int sampleRate)
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            var found = enumerator.GetDevice(endpointId, out var device);
            if (found != 0)
                return null;
            var iid = typeof(ICrossfeedAudioClient).GUID;
            device.Activate(ref iid, 1, IntPtr.Zero, out var instance);
            if (instance is not ICrossfeedAudioClient client)
                return null;
            var format = WaveStereo(sampleRate, 32, true);
            var init = client.Initialize(0, AutoConvertPcm | SrcDefaultQuality, 200_000, 0, format, IntPtr.Zero);

            var header = new byte[18];
            Marshal.Copy(format, header, 0, header.Length);
            var channels = Math.Max(1, (int)BitConverter.ToUInt16(header, 2));
            Marshal.FreeCoTaskMem(format);
            if (init != 0)
            {
                Serilog.Log.Warning("Crossfeed playback initialize failed with {Code}", init.ToString("X8"));
                return null;
            }

            var service = typeof(ICrossfeedRenderClient).GUID;
            client.GetService(ref service, out var render);
            client.Start();
            var volumeId = typeof(ISimpleAudioVolume).GUID;
            client.GetService(ref volumeId, out var volumeObj);
            var sessionId = typeof(IAudioSessionControl2).GUID;
            client.GetService(ref sessionId, out var sessionObj);
            string? id = null;
            if (sessionObj is IAudioSessionControl2 control)
                control.GetSessionInstanceIdentifier(out id);
            Serilog.Log.Information("Crossfeed playback is {Rate} Hz {Channels} ch float", sampleRate, channels);
            return new RenderSession
            {
                _client = client,
                _render = (ICrossfeedRenderClient)render,
                _channels = channels,
                _limit = sampleRate * channels / 5,
                Volume = volumeObj as ISimpleAudioVolume,
                SessionId = id,
            };
        }

        public void Write(float[] samples, int sourceChannels)
        {
            if (_render is null || _client is null)
                return;
            for (var i = 0; i + 1 < samples.Length; i += sourceChannels)
            {
                _pending.Enqueue(samples[i]);
                _pending.Enqueue(samples[i + 1]);
                for (var extra = 2; extra < _channels; extra++)
                    _pending.Enqueue(0);
            }

            while (_pending.Count > _limit)
                _pending.Dequeue();

            for (var attempt = 0; attempt < 3; attempt++)
            {
                _client.GetBufferSize(out var buffer);
                _client.GetCurrentPadding(out var padding);
                var available = (int)buffer - (int)padding;
                var frames = Math.Min(available, _pending.Count / _channels);
                if (frames <= 0)
                {
                    Thread.Sleep(2);
                    continue;
                }

                _render.GetBuffer((uint)frames, out var data);
                var interleaved = new float[frames * _channels];
                for (var i = 0; i < interleaved.Length && _pending.Count > 0; i++)
                    interleaved[i] = _pending.Dequeue();
                Marshal.Copy(interleaved, 0, data, interleaved.Length);
                _render.ReleaseBuffer((uint)frames, 0);
                if (_pending.Count < _channels)
                    break;
            }
        }

        public void Dispose()
        {
            try { _client?.Stop(); } catch { /* already stopped */ }
        }
    }

    private sealed class SessionDucker : IDisposable
    {
        private readonly Dictionary<string, (ISimpleAudioVolume Volume, bool Mute)> _muted = new(StringComparer.Ordinal);
        private IAudioSessionManager2? _manager;
        private ISimpleAudioVolume? _selfVolume;
        private string? _selfSessionId;
        private readonly uint _self = (uint)Environment.ProcessId;
        public bool HasMuted => _muted.Count > 0;
        public int MutedCount => _muted.Count;

        public static void Restore(string? endpointId)
        {
            if (string.IsNullOrWhiteSpace(endpointId))
                return;
            try
            {
                var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
                if (enumerator.GetDevice(endpointId, out var device) != 0)
                    return;
                var iid = typeof(IAudioSessionManager2).GUID;
                device.Activate(ref iid, 23, IntPtr.Zero, out var instance);
                if (instance is not IAudioSessionManager2 manager || manager.GetSessionEnumerator(out var sessions) != 0)
                    return;
                sessions.GetCount(out var count);
                for (var i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out var pointer) != 0 || pointer == IntPtr.Zero)
                        continue;
                    try
                    {
                        var volume = Query<ISimpleAudioVolume>(pointer);
                        if (volume is null)
                            continue;
                        var context = Guid.Empty;
                        volume.GetMasterVolume(out var level);
                        if (level <= 0.001f)
                            volume.SetMasterVolume(1, ref context);
                        context = Guid.Empty;
                        volume.SetMute(false, ref context);
                    }
                    finally
                    {
                        Marshal.Release(pointer);
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Crossfeed could not restore headset sessions.");
            }
        }

        public static SessionDucker? TryOpen(string endpointId, ISimpleAudioVolume? selfVolume, string? selfSessionId)
        {
            try
            {
                Restore(endpointId);
                var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
                if (enumerator.GetDevice(endpointId, out var device) != 0)
                    return null;
                var iid = typeof(IAudioSessionManager2).GUID;
                device.Activate(ref iid, 23, IntPtr.Zero, out var instance);
                if (instance is not IAudioSessionManager2 manager)
                    return null;
                var ducker = new SessionDucker { _manager = manager, _selfVolume = selfVolume, _selfSessionId = selfSessionId };
                ducker.Refresh();
                ducker.KeepSelfAudible();
                Serilog.Log.Information("Crossfeed muted {Count} other playback sessions.", ducker._muted.Count);
                return ducker;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Crossfeed could not mute other playback sessions.");
                return null;
            }
        }

        public void Refresh()
        {
            if (_manager is null)
                return;
            var listed = _manager.GetSessionEnumerator(out var sessions);
            if (listed != 0)
            {
                Serilog.Log.Debug("Crossfeed session list failed with {Code}", listed.ToString("X8"));
                return;
            }

            sessions.GetCount(out var count);
            for (var i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var pointer) != 0 || pointer == IntPtr.Zero)
                    continue;
                try
                {
                    var control = Query<IAudioSessionControl2>(pointer);
                    var volume = Query<ISimpleAudioVolume>(pointer);
                    uint process = 0;
                    var processHr = control?.GetProcessId(out process) ?? -1;
                    var id = i.ToString();
                    if (control?.GetSessionInstanceIdentifier(out var instanceId) == 0 && !string.IsNullOrWhiteSpace(instanceId))
                        id = instanceId;
                    if (!string.IsNullOrWhiteSpace(_selfSessionId) && string.Equals(id, _selfSessionId, StringComparison.Ordinal))
                        continue;
                    if (processHr == 0 && process == _self)
                        continue;
                    if (volume is null)
                    {
                        Serilog.Log.Debug("Crossfeed session {Index} pid {Pid} has no volume interface.", i, process);
                        continue;
                    }

                    if (_muted.ContainsKey(id))
                        continue;
                    volume.GetMute(out var mute);
                    if (mute)
                        continue;
                    var context = Guid.Empty;
                    if (volume.SetMute(true, ref context) != 0)
                        continue;
                    _muted[id] = (volume, mute);
                    Serilog.Log.Information("Crossfeed muted session {Index} pid {Pid}.", i, process);
                }
                finally
                {
                    Marshal.Release(pointer);
                }
            }

            KeepSelfAudible();
        }

        private void KeepSelfAudible()
        {
            if (_selfVolume is null)
                return;
            var context = Guid.Empty;
            _selfVolume.SetMute(false, ref context);
        }

        private static T? Query<T>(IntPtr unknown) where T : class
        {
            var iid = typeof(T).GUID;
            if (Marshal.QueryInterface(unknown, ref iid, out var typed) != 0 || typed == IntPtr.Zero)
                return null;
            try
            {
                return (T)Marshal.GetObjectForIUnknown(typed);
            }
            finally
            {
                Marshal.Release(typed);
            }
        }

        public void Dispose()
        {
            foreach (var item in _muted.Values)
            {
                try
                {
                    var context = Guid.Empty;
                    item.Volume.SetMute(item.Mute, ref context);
                }
                catch { /* restoring */ }
            }

            _muted.Clear();
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public ICrossfeedAudioClient? Client { get; private set; }
        public ICrossfeedCaptureClient? Capture { get; private set; }
        public int Result { get; private set; }
        public IntPtr Format { get; init; }
        public uint Flags { get; init; }
        public IntPtr ReadyEvent { get; init; }
        public ManualResetEventSlim Ready { get; } = new(false);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out var hr, out var activated);
                Result = hr;
                if (hr != 0 || activated is not ICrossfeedAudioClient client)
                    return;

                Client = client;
                var duration = (Flags & EventCallback) != 0 ? 0L : 200000L;
                var init = client.Initialize(0, Flags, duration, 0, Format, IntPtr.Zero);
                Result = init;
                if (init != 0)
                    return;
                if ((Flags & EventCallback) != 0 && ReadyEvent != IntPtr.Zero)
                    client.SetEventHandle(ReadyEvent);
                var service = typeof(ICrossfeedCaptureClient).GUID;
                client.GetService(ref service, out var capture);
                Capture = (ICrossfeedCaptureClient)capture;
            }
            catch (Exception ex)
            {
                Result = ex.HResult;
                Serilog.Log.Warning(ex, "Crossfeed capture activation callback failed.");
            }
            finally
            {
                Ready.Set();
            }
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr security, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref AudioPropVariant activationParams,
        IActivateAudioInterfaceCompletionHandler handler,
        out IntPtr operation);
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatEx
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SampleRate;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort ExtraSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct AudioClientActivationParams
{
    public int ActivationType;
    public uint TargetProcessId;
    public int ProcessLoopbackMode;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct AudioPropVariant
{
    [FieldOffset(0)] public ushort Vt;
    [FieldOffset(8)] public int BlobSize;
    [FieldOffset(16)] public IntPtr BlobData;
}

[ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAgileObject
{
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICrossfeedAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICrossfeedCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICrossfeedRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    [PreserveSig] int GetAudioSessionControl(ref Guid session, uint flags, out IAudioSessionControl2 control);
    [PreserveSig] int GetSimpleAudioVolume(ref Guid session, uint flags, out ISimpleAudioVolume volume);
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    [PreserveSig] int RegisterSessionNotification(IntPtr notification);
    [PreserveSig] int UnregisterSessionNotification(IntPtr notification);
    [PreserveSig] int RegisterDuckNotification(IntPtr name, IntPtr notification);
    [PreserveSig] int UnregisterDuckNotification(IntPtr notification);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetSession(int index, out IntPtr session);
}

[ComImport, Guid("BFBDC956-C278-4796-8C71-0842C6EB25BF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, Guid context);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, Guid context);
    [PreserveSig] int GetGroupingParam(out Guid grouping);
    [PreserveSig] int SetGroupingParam(Guid grouping, Guid context);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
    [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetProcessId(out uint process);
    [PreserveSig] int IsSystemSoundsSession();
    [PreserveSig] int SetDuckingPreference(bool optOut);
}

[ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, ref Guid context);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute(bool mute, ref Guid context);
    [PreserveSig] int GetMute(out bool mute);
}

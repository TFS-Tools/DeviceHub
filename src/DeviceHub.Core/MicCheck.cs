using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeviceHub.Core;

public static class MicCheck
{
    public const int DelaySeconds = 3;
    private const uint AutoConvert = 0x80000000 | 0x08000000;
    private const int Rate = 48000;
    private const int Channels = 2;

    public static async Task<string> RunAsync(string? captureId, string? playbackId, CancellationToken cancellationToken)
    {
        return await Task.Run(() => Run(captureId, playbackId, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public static string Run(string? captureId, string? playbackId, CancellationToken cancellationToken)
    {
        var capture = Open(captureId, 1);
        if (capture is null)
            return "Windows did not open the microphone.";
        float[] samples;
        try
        {
            samples = Record(capture, cancellationToken);
        }
        finally
        {
            capture.Dispose();
        }

        if (samples.Length == 0)
            return "The microphone did not send audio.";

        cancellationToken.ThrowIfCancellationRequested();
        var playback = Open(playbackId, 0);
        if (playback is null)
            return "Windows did not open the playback device.";
        try
        {
            Play(playback, samples, cancellationToken);
        }
        finally
        {
            playback.Dispose();
        }

        return "ok";
    }

    private static float[] Record(Client session, CancellationToken cancellationToken)
    {
        session.Audio.Start();
        var frames = Rate * DelaySeconds;
        var samples = new float[frames * Channels];
        var written = 0;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(DelaySeconds + 0.4) && written < samples.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.Capture!.GetNextPacketSize(out var ready);
            if (ready == 0)
            {
                Thread.Sleep(5);
                continue;
            }

            session.Capture.GetBuffer(out var data, out var count, out _, out _, out _);
            var take = Math.Min((int)count, (samples.Length - written) / Channels);
            CopyIn(data, take, samples, written);
            written += take * Channels;
            session.Capture.ReleaseBuffer(count);
        }

        session.Audio.Stop();
        if (written < samples.Length)
            Array.Resize(ref samples, written);
        return samples;
    }

    private static void Play(Client session, float[] samples, CancellationToken cancellationToken)
    {
        session.Audio.Start();
        var offset = 0;
        var clock = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(DelaySeconds + 2);
        while (offset < samples.Length && clock.Elapsed < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.Audio.GetCurrentPadding(out var padding);
            var room = (int)session.BufferFrames - (int)padding;
            if (room <= 0)
            {
                Thread.Sleep(5);
                continue;
            }

            var frames = Math.Min(room, (samples.Length - offset) / Channels);
            session.Render!.GetBuffer((uint)frames, out var data);
            Marshal.Copy(samples, offset, data, frames * Channels);
            session.Render.ReleaseBuffer((uint)frames, 0);
            offset += frames * Channels;
        }

        while (clock.Elapsed < limit)
        {
            session.Audio.GetCurrentPadding(out var padding);
            if (padding == 0)
                break;
            Thread.Sleep(10);
        }

        session.Audio.Stop();
    }

    private static void CopyIn(IntPtr data, int frames, float[] dest, int offset)
    {
        var count = frames * Channels;
        if (offset + count > dest.Length)
            count = dest.Length - offset;
        if (count <= 0)
            return;
        Marshal.Copy(data, dest, offset, count);
    }

    private static Client? Open(string? endpointId, int flow)
    {
        IntPtr format = IntPtr.Zero;
        try
        {
            var enumerator = (IDeviceEnumerator)(object)new DeviceEnumeratorCom();
            IMmDevice device;
            if (string.IsNullOrWhiteSpace(endpointId) || enumerator.GetDevice(endpointId, out device) != 0)
            {
                if (enumerator.GetDefaultAudioEndpoint(flow, 0, out device) != 0)
                    return null;
            }

            var iid = typeof(ICrossfeedAudioClient).GUID;
            if (device.Activate(ref iid, 1, IntPtr.Zero, out var instance) != 0 || instance is not ICrossfeedAudioClient client)
                return null;
            format = StereoFloat();
            var init = client.Initialize(0, AutoConvert, 1_000_000, 0, format, IntPtr.Zero);
            if (init != 0)
            {
                Serilog.Log.Information("Mic check initialize failed with {Code} flow {Flow}", init.ToString("X8"), flow);
                return null;
            }

            if (flow == 1)
            {
                var captureId = typeof(ICrossfeedCaptureClient).GUID;
                if (client.GetService(ref captureId, out var capture) != 0)
                    return null;
                client.GetBufferSize(out var frames);
                var opened = new Client(client, format, (ICrossfeedCaptureClient)capture, null, frames);
                format = IntPtr.Zero;
                return opened;
            }

            var renderId = typeof(ICrossfeedRenderClient).GUID;
            if (client.GetService(ref renderId, out var render) != 0)
                return null;
            client.GetBufferSize(out var buffer);
            var session = new Client(client, format, null, (ICrossfeedRenderClient)render, buffer);
            format = IntPtr.Zero;
            return session;
        }
        catch (Exception ex)
        {
            Serilog.Log.Information(ex, "Mic check did not open a {Flow} stream.", flow);
            return null;
        }
        finally
        {
            if (format != IntPtr.Zero)
                Marshal.FreeCoTaskMem(format);
        }
    }

    private static IntPtr StereoFloat()
    {
        var format = new WaveFormatEx
        {
            FormatTag = 3,
            Channels = Channels,
            SampleRate = Rate,
            BitsPerSample = 32,
            BlockAlign = 8,
            AvgBytesPerSec = Rate * 8,
        };
        var memory = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
        Marshal.StructureToPtr(format, memory, false);
        return memory;
    }

    private sealed class Client : IDisposable
    {
        public Client(ICrossfeedAudioClient audio, IntPtr format, ICrossfeedCaptureClient? capture, ICrossfeedRenderClient? render, uint bufferFrames)
        {
            Audio = audio;
            Format = format;
            Capture = capture;
            Render = render;
            BufferFrames = bufferFrames;
        }

        public ICrossfeedAudioClient Audio { get; }
        public IntPtr Format { get; }
        public ICrossfeedCaptureClient? Capture { get; }
        public ICrossfeedRenderClient? Render { get; }
        public uint BufferFrames { get; }

        public void Dispose()
        {
            try { Audio.Stop(); } catch { /* already stopped */ }
            if (Format != IntPtr.Zero)
                Marshal.FreeCoTaskMem(Format);
        }
    }
}

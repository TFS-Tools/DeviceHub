using System.Collections.Concurrent;
using DeviceHub.ModuleSdk;
using Microsoft.Win32.SafeHandles;

namespace DeviceHub.Core;

public sealed class VendorHidSession : IProtocolSession
{
    private readonly HidCollectionInfo _collection;
    private readonly HidCollectionInfo? _features;
    private readonly ConcurrentQueue<byte[]> _unsolicited = new();
    private readonly object _gate = new();
    private FileStream? _stream;
    private SafeFileHandle? _featureHandle;
    private SafeFileHandle? _outputHandle;
    private CancellationTokenSource? _readerCancel;
    private Task? _reader;
    private int _lastError;
    private int _lost;
    private int _readMisses;
    private int _softwareId;

    public VendorHidSession(HidCollectionInfo collection, HidCollectionInfo? features = null)
    {
        CollectionPolicy.EnsureVendorOpen(collection.UsagePage, collection.Usage);
        if (features is not null)
            CollectionPolicy.EnsureVendorOpen(features.UsagePage, features.Usage);
        _collection = collection;
        _features = features;
    }

    public bool IsOpen => _stream is not null && _lost == 0;

    public static bool IsTransportLost(int error) =>
        error is 2 or 6 or 433;
    public bool HasUnsolicited => !_unsolicited.IsEmpty;
    public bool Busy { get; private set; }
    public string? OpenError { get; private set; }
    public Action<byte[]>? OnReport { get; set; }
    public Func<byte[], bool>? ClaimReport { get; set; }

    public bool TryOpen()
    {
        var handle = HidNative.CreateFile(
            _collection.DevicePath,
            HidNative.GenericRead | HidNative.GenericWrite,
            HidNative.FileShareRead | HidNative.FileShareWrite,
            IntPtr.Zero,
            HidNative.OpenExisting,
            0x40000000,
            IntPtr.Zero);
        if (handle == HidNative.InvalidHandle)
        {
            _lastError = MarshalGetLastError();
            Busy = _lastError is 5 or 32;
            OpenError = Busy
                ? $"Vendor collection is busy (Win32 {_lastError})."
                : $"Vendor collection did not open (Win32 {_lastError}).";
            Serilog.Log.Warning("HID open failed for {Product} {Path}: {Error}", _collection.Product, _collection.DevicePath, OpenError);
            return false;
        }

        _stream = new FileStream(new SafeFileHandle(handle, ownsHandle: true), FileAccess.ReadWrite, 64, isAsync: true);
        var output = HidNative.CreateFile(
            _collection.DevicePath,
            HidNative.GenericRead | HidNative.GenericWrite,
            HidNative.FileShareRead | HidNative.FileShareWrite,
            IntPtr.Zero,
            HidNative.OpenExisting,
            0,
            IntPtr.Zero);
        if (output != HidNative.InvalidHandle)
            _outputHandle = new SafeFileHandle(output, ownsHandle: true);
        _lost = 0;
        Busy = false;
        OpenError = null;
        _readerCancel = new CancellationTokenSource();
        _reader = Task.Run(() => ReadLoop(_readerCancel.Token));
        if (_features is not null && !string.Equals(_features.DevicePath, _collection.DevicePath, StringComparison.OrdinalIgnoreCase))
        {
            var feature = HidNative.CreateFile(
                _features.DevicePath,
                HidNative.GenericRead | HidNative.GenericWrite,
                HidNative.FileShareRead | HidNative.FileShareWrite,
                IntPtr.Zero,
                HidNative.OpenExisting,
                0,
                IntPtr.Zero);
            if (feature != HidNative.InvalidHandle)
                _featureHandle = new SafeFileHandle(feature, ownsHandle: true);
        }

        Serilog.Log.Information("Opened vendor collection {Vendor:X4}:{Product:X4} usage {Page:X4}/{Usage:X4}", _collection.VendorId, _collection.ProductId, _collection.UsagePage, _collection.Usage);
        return true;
    }

    public IReadOnlyList<byte[]> Drain()
    {
        var list = new List<byte[]>();
        while (_unsolicited.TryDequeue(out var item))
            list.Add(item);
        return list;
    }

    public void Requeue(IReadOnlyList<byte[]> reports)
    {
        foreach (var report in reports)
            _unsolicited.Enqueue(report);
    }

    public (bool Ok, byte[] Response, int Error, string? Message) Transact(DeviceHub.ModuleSdk.ProtocolRequest request)
    {
        var stream = _stream;
        if (stream is null || _lost != 0)
            return (false, [], _lastError, OpenError ?? "Collection is closed.");

        lock (_gate)
        {
            try
            {
                var featureHandle = _featureHandle is { IsInvalid: false } ? _featureHandle.DangerousGetHandle() : stream.SafeFileHandle.DangerousGetHandle();
                var handle = request.Kind is DeviceHub.ModuleSdk.ReportKind.FeatureSet or DeviceHub.ModuleSdk.ReportKind.FeatureGet
                    ? featureHandle
                    : stream.SafeFileHandle.DangerousGetHandle();
                var buffer = Fit(request.Buffer, request.Kind == DeviceHub.ModuleSdk.ReportKind.FeatureSet || request.Kind == DeviceHub.ModuleSdk.ReportKind.FeatureGet
                    ? _collection.FeatureLength
                    : request.Kind == DeviceHub.ModuleSdk.ReportKind.Output
                        ? _collection.OutputLength
                        : _collection.InputLength);
                if (_collection.VendorId == 0x046D && request.Kind == DeviceHub.ModuleSdk.ReportKind.Output && request.ResponseLength > 0)
                {
                    _softwareId = NextSoftwareId(_softwareId);
                    StampSoftwareId(buffer, _softwareId);
                    DropLateReplies();
                }

                Serilog.Log.Verbose("HID {Kind} {Purpose} {Hex}", request.Kind, request.Purpose, Convert.ToHexString(buffer));

                bool ok;
                if (request.Kind == DeviceHub.ModuleSdk.ReportKind.FeatureSet)
                    ok = HidNative.HidD_SetFeature(handle, buffer, buffer.Length);
                else if (request.Kind == DeviceHub.ModuleSdk.ReportKind.FeatureGet)
                {
                    ok = HidNative.HidD_GetFeature(handle, buffer, buffer.Length);
                    return ok
                        ? (true, buffer, 0, null)
                        : (false, [], MarshalGetLastError(), "Feature read failed.");
                }
                else if (request.Kind == DeviceHub.ModuleSdk.ReportKind.Output)
                {
                    var output = _outputHandle is { IsInvalid: false } ? _outputHandle.DangerousGetHandle() : handle;
                    ok = WriteOutput(output, buffer);
                }
                else
                {
                    return (false, [], 0, "Input is delivered on the vendor read loop.");
                }

                if (!ok)
                {
                    var error = MarshalGetLastError();
                    if (IsTransportLost(error))
                        NoteLost(error);
                    return (false, [], error, "HID write failed with Win32 " + error);
                }

                if (request.ResponseLength <= 0)
                    return (true, [], 0, null);

                var skipped = new List<byte[]>();
                var deadline = Environment.TickCount64 + request.TimeoutMs;
                while (Environment.TickCount64 < deadline)
                {
                    if (_unsolicited.TryDequeue(out var queued))
                    {
                        if (Matches(buffer, request.ResponseId, queued))
                        {
                            foreach (var item in skipped)
                                _unsolicited.Enqueue(item);
                            Serilog.Log.Verbose("HID reply {Purpose} {Hex}", request.Purpose, Convert.ToHexString(queued));
                            return (true, queued, 0, null);
                        }

                        skipped.Add(queued);
                        continue;
                    }

                    Thread.Sleep(10);
                }

                foreach (var item in skipped)
                    _unsolicited.Enqueue(item);
                var sample = skipped.Count == 0
                    ? ""
                    : " Saw " + skipped.Count + " other reports: " + string.Join(" ", skipped.Take(3).Select(item => Convert.ToHexString(item.AsSpan(0, Math.Min(item.Length, 8)))));
                return (false, [], 1460, "The device did not answer in time." + sample);
            }
            catch (Exception ex)
            {
                var error = Win32Of(ex);
                if (IsTransportLost(error))
                    NoteLost(error);
                return (false, [], error, ex.Message);
            }
        }
    }

    private bool RefreshOutput()
    {
        _outputHandle?.Dispose();
        _outputHandle = null;
        var output = HidNative.CreateFile(
            _collection.DevicePath,
            HidNative.GenericRead | HidNative.GenericWrite,
            HidNative.FileShareRead | HidNative.FileShareWrite,
            IntPtr.Zero,
            HidNative.OpenExisting,
            0,
            IntPtr.Zero);
        if (output == HidNative.InvalidHandle)
            return false;
        _outputHandle = new SafeFileHandle(output, ownsHandle: true);
        return true;
    }

    private bool WriteOutput(IntPtr handle, byte[] buffer)
    {
        if (HidNative.HidD_SetOutputReport(handle, buffer, buffer.Length))
            return true;
        var error = MarshalGetLastError();
        if (error is not (1 or 1167))
            return false;
        if (error == 1167 && RefreshOutput())
        {
            handle = _outputHandle is { IsInvalid: false } ? _outputHandle.DangerousGetHandle() : handle;
            if (HidNative.HidD_SetOutputReport(handle, buffer, buffer.Length))
                return true;
        }

        return HidNative.WriteFile(handle, buffer, buffer.Length, out _, IntPtr.Zero);
    }

    public static bool Matches(ProtocolRequest request, byte[] queued) =>
        Matches(request.Buffer, request.ResponseId, queued);

    private static bool Matches(byte[] sent, byte responseId, byte[] queued)
    {
        if (sent.Length == 0 || queued.Length == 0)
            return false;
        var expected = responseId != 0 ? responseId : sent[0];
        if (queued[0] != expected)
            return false;
        if (queued[0] is 0x10 or 0x11 or 0x12)
            return IsHidppReply(sent, queued);
        return true;
    }

    // Byte 3 carries the function and the software id of the request. Both must
    // come back, or a reply that missed its own timeout answers the next request.
    public static bool IsHidppReply(byte[] request, byte[] response)
    {
        if (request.Length < 4 || response.Length < 5)
            return false;
        if (response[1] != request[1])
            return false;
        if (response[2] is 0x8F or 0xFF)
            return response[3] == request[2] && response[4] == request[3];
        return response[2] == request[2] && response[3] == request[3];
    }

    // 0 marks an event the mouse sends by itself, so requests use 1 to 15.
    public static int NextSoftwareId(int current) => current is < 1 or >= 15 ? 1 : current + 1;

    // Only HID++ 2.0 feature requests have a software id. In a receiver register
    // request (0x80 and up) the same byte is the register address.
    public static void StampSoftwareId(byte[] buffer, int softwareId)
    {
        if (buffer.Length > 3 && buffer[0] is 0x10 or 0x11 or 0x12 && buffer[2] < 0x80 && (buffer[3] & 0x0F) != 0)
            buffer[3] = (byte)((buffer[3] & 0xF0) | softwareId);
    }

    // A reply nobody waits for any more. Events have software id 0, and receiver
    // notifications (short reports, 0x40 and up) are not replies.
    public static bool IsLateReply(byte[] report)
    {
        if (report.Length < 5 || report[0] is not (0x10 or 0x11 or 0x12))
            return false;
        if (report[2] is 0x8F or 0xFF)
            return true;
        return report[0] != 0x10 && report[2] < 0x80 && (report[3] & 0x0F) != 0;
    }

    private void DropLateReplies()
    {
        for (var left = _unsolicited.Count; left > 0 && _unsolicited.TryDequeue(out var report); left--)
        {
            if (!IsLateReply(report))
                _unsolicited.Enqueue(report);
        }
    }

    private byte[] Fit(byte[] source, int length)
    {
        if (length <= 0)
            length = Math.Max(source.Length, 1);
        var buffer = new byte[Math.Max(length, source.Length)];
        source.CopyTo(buffer, 0);
        return buffer;
    }

    private async Task ReadLoop(CancellationToken cancellationToken)
    {
        var stream = _stream;
        if (stream is null)
            return;
        var length = Math.Max(_collection.InputLength, 8);
        while (!cancellationToken.IsCancellationRequested)
        {
            var buffer = new byte[length];
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                var error = Win32Of(ex);
                if (!IsTransportLost(error))
                {
                    _readMisses++;
                    Serilog.Log.Debug("HID read glitch {Product} Win32 {Error}", _collection.Product, error);
                    if (_readMisses >= 40)
                    {
                        NoteLost(error == 0 ? 1167 : error);
                        break;
                    }

                    try { await Task.Delay(50, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                NoteLost(error);
                break;
            }

            if (read <= 0)
            {
                try { await Task.Delay(50, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            _readMisses = 0;

            var report = buffer.Take(read).ToArray();
            var claimed = false;
            try
            {
                claimed = ClaimReport?.Invoke(report) == true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "HID report was not claimed.");
            }

            if (claimed)
                continue;
            _unsolicited.Enqueue(report);
            OnReport?.Invoke(report);
        }
    }

    private void NoteLost(int error)
    {
        if (error == 0)
            error = 1167;
        if (System.Threading.Interlocked.Exchange(ref _lost, 1) != 0)
            return;
        _lastError = error;
        OpenError = "HID disconnected (Win32 " + error + ").";
        Serilog.Log.Information("HID disconnected {Product} {Path} Win32 {Error}", _collection.Product, _collection.DevicePath, error);
    }

    private static int Win32Of(Exception ex) =>
        ex is IOException && (ex.HResult & 0xFFFF) != 0 ? ex.HResult & 0xFFFF : MarshalGetLastError();

    public void Dispose()
    {
        _readerCancel?.Cancel();
        try
        {
            if (_stream is { } stream)
                HidNative.CancelIoEx(stream.SafeFileHandle.DangerousGetHandle(), IntPtr.Zero);
            if (_featureHandle is { IsInvalid: false })
                HidNative.CancelIoEx(_featureHandle.DangerousGetHandle(), IntPtr.Zero);
        }
        catch
        {
            // Closing handles while a read is pending is the point of this path.
        }

        try { _reader?.Wait(400); }
        catch { /* reader is shutting down */ }

        lock (_gate)
        {
            _featureHandle?.Dispose();
            _featureHandle = null;
            _outputHandle?.Dispose();
            _outputHandle = null;
            _stream?.Dispose();
            _stream = null;
        }
    }

    private static int MarshalGetLastError() => System.Runtime.InteropServices.Marshal.GetLastWin32Error();
}

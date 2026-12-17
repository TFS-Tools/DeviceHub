using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Modules.AsusTufGpu;

public sealed class NvapiSession : IProtocolSession
{
    public static readonly IReadOnlySet<string> AllowedCalls = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "enum", "name.get", "vbios.get", "driver.get", "thermal.get", "tach.get", "cooler.get", "cooler.set", "clocks.get", "power.get", "light.get", "light.set",
    };

    private static readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase)
    {
        "pstate.set", "voltage.set", "clock.set", "clocks.set", "i2c.write", "setpstates", "setvoltage",
    };

    private readonly string _nameHint;
    private readonly int _indexHint;
    private IntPtr _gpu;
    private LightChip? _light;

    public NvapiSession(string? nameHint = null, int indexHint = 0)
    {
        _nameHint = nameHint ?? "";
        _indexHint = indexHint;
    }

    public bool IsOpen { get; private set; }
    public bool Busy => false;
    public bool HasUnsolicited => false;
    public string? OpenError { get; private set; }
    public Action<byte[]>? OnReport { get; set; }

    public static bool IsAllowed(string? hostCall)
    {
        if (string.IsNullOrWhiteSpace(hostCall))
            return false;
        if (Denied.Contains(hostCall) || hostCall.Contains("voltage", StringComparison.OrdinalIgnoreCase)
            || hostCall.Contains("pstate", StringComparison.OrdinalIgnoreCase) && hostCall.Contains("set", StringComparison.OrdinalIgnoreCase)
            || hostCall.Contains("clock.set", StringComparison.OrdinalIgnoreCase)
            || hostCall.Contains("i2c.write", StringComparison.OrdinalIgnoreCase))
            return false;
        return AllowedCalls.Contains(hostCall);
    }

    public bool TryOpen()
    {
        if (IsOpen)
            return true;
        if (!Nvapi.TryInitialize(out var error))
        {
            OpenError = error;
            return false;
        }

        if (!Nvapi.TrySelectGpu(_nameHint, _indexHint, out _gpu, out var name, out error))
        {
            OpenError = error;
            return false;
        }

        IsOpen = true;
        OpenError = null;
        Hub.Trial("Opened NVAPI GPU {Name}", name);
        return true;
    }

    public IReadOnlyList<byte[]> Drain() => [];

    public (bool Ok, byte[] Response, int Error, string? Message) Transact(ProtocolRequest request)
    {
        if (!IsAllowed(request.HostCall))
            return (false, [], 0, "NVAPI call '" + request.HostCall + "' is not allowed.");
        if (!IsOpen && !TryOpen())
            return (false, [], 0, OpenError ?? "NVAPI is not available.");
        try
        {
            var json = request.Buffer.Length == 0 ? "{}" : Encoding.UTF8.GetString(request.Buffer);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var args = doc.RootElement;
            var result = request.HostCall.ToLowerInvariant() switch
            {
                "enum" => Nvapi.EnumJson(),
                "name.get" => JsonSerializer.Serialize(new { name = Nvapi.FullName(_gpu) }),
                "vbios.get" => Nvapi.VbiosJson(_gpu),
                "driver.get" => Nvapi.DriverJson(),
                "thermal.get" => Nvapi.ThermalsJson(_gpu),
                "tach.get" => Nvapi.TachJson(_gpu),
                "cooler.get" => Nvapi.CoolersJson(_gpu),
                "cooler.set" => Nvapi.SetCoolers(_gpu, args, _indexHint, _nameHint),
                "clocks.get" => Nvapi.ClocksJson(_gpu),
                "power.get" => Nvapi.PowerJson(_gpu),
                "light.get" or "light.set" => LightCalls.Answer(_light ??= Nvapi.Light(_gpu), request.HostCall, request.Buffer),
                _ => throw new InvalidOperationException("NVAPI call is not allowed."),
            };
            return (true, Encoding.UTF8.GetBytes(result), 0, null);
        }
        catch (Exception ex)
        {
            Hub.Warning(ex, "NVAPI {Call} failed", request.HostCall);
            return (false, [], 0, ex.Message);
        }
    }

    public void Dispose()
    {
        IsOpen = false;
        _gpu = IntPtr.Zero;
        _light = null;
    }
}

internal static class Nvapi
{
    private const int MaxGpus = 64;
    private const int ShortString = 64;
    private const int GraphicsClock = 0;
    private const int MemoryClock = 4;
    private const int FanMin = 30;
    private const int FanMax = 100;

    private static readonly object Gate = new();
    private static bool _ready;
    private static string? _error;
    private static NvInitialize? _initialize;
    private static NvEnumGpus? _enum;
    private static NvGetName? _name;
    private static NvThermals? _thermals;
    private static NvTach? _tach;
    private static NvCoolers? _coolers;
    private static NvSetCoolers? _setCoolers;
    private static NvFanControl? _getFanControl;
    private static NvFanControl? _setFanControl;
    private static NvClocks? _clocks;
    private static NvDynamic? _dynamic;
    private static NvFanStatus? _fanStatus;
    private static NvShortName? _vbios;
    private static NvDriver? _driver;
    private static NvPciIds? _pciIds;
    private static NvI2c? _i2cRead;
    private static NvI2c? _i2cWrite;

    public static bool TryInitialize(out string error)
    {
        lock (Gate)
        {
            if (_ready)
            {
                error = "";
                return true;
            }

            if (_error is not null)
            {
                error = _error;
                return false;
            }

            try
            {
                var lib = LoadLibrary("nvapi64.dll");
                if (lib == IntPtr.Zero)
                {
                    _error = "nvapi64.dll was not found.";
                    error = _error;
                    return false;
                }

                var query = Marshal.GetDelegateForFunctionPointer<NvQuery>(GetProcAddress(lib, "nvapi_QueryInterface"));
                _initialize = Query<NvInitialize>(query, 0x0150E828);
                _enum = Query<NvEnumGpus>(query, 0xE5AC921F);
                _name = Query<NvGetName>(query, 0xCEEE8E9F);
                _thermals = Query<NvThermals>(query, 0xE3640A56);
                _tach = Query<NvTach>(query, 0x5F608315);
                _coolers = Query<NvCoolers>(query, 0xDA141340);
                _setCoolers = Query<NvSetCoolers>(query, 0x891FA0AE);
                _getFanControl = Query<NvFanControl>(query, 0x814B209F);
                _setFanControl = Query<NvFanControl>(query, 0xA58971A5);
                _clocks = Query<NvClocks>(query, 0xDCB616C3);
                _dynamic = Query<NvDynamic>(query, 0x60DED2ED);
                _fanStatus = Query<NvFanStatus>(query, 0x35AED5E8);
                _vbios = Query<NvShortName>(query, 0xA561FD7D);
                _driver = Query<NvDriver>(query, 0x2926AAAD);
                _pciIds = Query<NvPciIds>(query, 0x2DDFB66E);
                // Not documented by NVIDIA. Its public pair answers "not supported" here.
                _i2cRead = Query<NvI2c>(query, 0x4D7B0709);
                _i2cWrite = Query<NvI2c>(query, 0x283AC65A);
                if (_initialize is null)
                {
                    _error = "NVAPI initialize is missing.";
                    error = _error;
                    return false;
                }

                var status = _initialize();
                if (status != 0)
                {
                    _error = "NVAPI initialize failed (" + status + ").";
                    error = _error;
                    return false;
                }

                _ready = true;
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                _error = "NVAPI could not be loaded. " + ex.Message;
                error = _error;
                return false;
            }
        }
    }

    public static IReadOnlyList<(IntPtr Handle, string Name, int Index)> ListGpus()
    {
        if (!TryInitialize(out _))
            return [];
        var handles = new IntPtr[MaxGpus];
        if (_enum!(handles, out var count) != 0)
            return [];
        var list = new List<(IntPtr, string, int)>();
        for (var i = 0; i < count && i < handles.Length; i++)
            list.Add((handles[i], FullName(handles[i]), i));
        return list;
    }

    public static bool TrySelectGpu(string nameHint, int indexHint, out IntPtr gpu, out string name, out string error)
    {
        gpu = IntPtr.Zero;
        name = "";
        var gpus = ListGpus();
        if (gpus.Count == 0)
        {
            error = "No NVIDIA GPU was found.";
            return false;
        }

        var match = gpus.FirstOrDefault(item =>
            !string.IsNullOrWhiteSpace(nameHint)
            && item.Name.Contains(nameHint, StringComparison.OrdinalIgnoreCase));
        if (match.Handle == IntPtr.Zero && indexHint >= 0 && indexHint < gpus.Count)
            match = gpus[indexHint];
        if (match.Handle == IntPtr.Zero)
            match = gpus[0];
        gpu = match.Handle;
        name = match.Name;
        error = "";
        return gpu != IntPtr.Zero;
    }

    public static string VbiosJson(IntPtr gpu)
    {
        var buffer = new byte[ShortString];
        var status = _vbios == null ? -1 : _vbios(gpu, buffer);
        var vbios = status == 0 ? Encoding.ASCII.GetString(buffer).TrimEnd('\0') : "";
        return JsonSerializer.Serialize(new { vbios });
    }

    public static string DriverJson()
    {
        var branch = new byte[ShortString];
        uint version = 0;
        var status = _driver == null ? -1 : _driver(out version, branch);
        var text = status == 0
            ? (version / 100).ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "." + (version % 100).ToString("00", System.Globalization.CultureInfo.InvariantCulture)
                + " " + Encoding.ASCII.GetString(branch).TrimEnd('\0')
            : "";
        return JsonSerializer.Serialize(new { driver = text.Trim() });
    }

    public static string FullName(IntPtr gpu)
    {
        var buffer = new byte[ShortString];
        return _name != null && _name(gpu, buffer) == 0
            ? Encoding.ASCII.GetString(buffer).TrimEnd('\0')
            : "";
    }

    public static string EnumJson() =>
        JsonSerializer.Serialize(ListGpus().Select(item => new { index = item.Index, name = item.Name }));

    public static string ThermalsJson(IntPtr gpu)
    {
        var settings = new ThermalSettings { Sensors = new ThermalSensor[3] };
        settings.Version = VersionOf<ThermalSettings>(2);
        var status = _thermals == null ? -1 : _thermals(gpu, 0, ref settings);
        if (status != 0)
        {
            Hub.Information("NVAPI thermal.get status {Status}", status);
            return JsonSerializer.Serialize(new { sensors = Array.Empty<object>() });
        }

        var sensors = new List<object>();
        for (var i = 0; i < settings.Count && i < settings.Sensors.Length; i++)
            sensors.Add(new { current = settings.Sensors[i].CurrentTemp, max = settings.Sensors[i].DefaultMaxTemp });
        return JsonSerializer.Serialize(new { sensors });
    }

    public static string TachJson(IntPtr gpu)
    {
        if (TryFanStatus(gpu, out var status))
        {
            var fans = status.Coolers.Take((int)Math.Min(status.Count, (uint)status.Coolers.Length))
                .Select(item => new { rpm = item.Rpm, level = item.CurrentLevel }).ToArray();
            return JsonSerializer.Serialize(new { fans[0].rpm, count = status.Count, fans });
        }

        if (_tach != null && _tach(gpu, out var rpm) == 0)
            return JsonSerializer.Serialize(new { rpm });

        Hub.Debug("NVAPI tach.get was not available");
        return JsonSerializer.Serialize(new { rpm = 0 });
    }

    public static string CoolersJson(IntPtr gpu)
    {
        if (TryFanControl(gpu, out var control) && control.Count > 0)
        {
            var levels = control.Items.Take((int)control.Count).Select(item => (int)item.Level).ToArray();
            return JsonSerializer.Serialize(new { count = control.Count, levels });
        }

        if (TryFanStatus(gpu, out var fans) && fans.Count > 0)
        {
            var levels = fans.Coolers.Take((int)fans.Count).Select(item => (int)item.CurrentLevel).ToArray();
            return JsonSerializer.Serialize(new { count = fans.Count, levels, rpm = fans.Coolers[0].Rpm });
        }

        var settings = new CoolerSettings { Coolers = new Cooler[3] };
        settings.Version = VersionOf<CoolerSettings>(2);
        var status = _coolers == null ? -1 : _coolers(gpu, 0, ref settings);
        if (status != 0)
            return JsonSerializer.Serialize(new { count = 0, levels = Array.Empty<int>() });

        var legacy = settings.Coolers.Take(Math.Min((int)settings.Count, settings.Coolers.Length)).Select(item => (int)item.CurrentLevel).ToArray();
        return JsonSerializer.Serialize(new { count = settings.Count, levels = legacy });
    }

    public static string SetCoolers(IntPtr gpu, JsonElement args, int indexHint = 0, string? nameHint = null)
    {
        var auto = args.TryGetProperty("auto", out var autoElement) && autoElement.ValueKind == JsonValueKind.True;
        var levels = new List<int>();
        if (args.TryGetProperty("levels", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.TryGetInt32(out var number))
                    levels.Add(number);
            }
        }

        if (!auto)
        {
            for (var i = 0; i < levels.Count; i++)
                levels[i] = levels[i] <= 0 ? 0 : Math.Clamp(levels[i], FanMin, FanMax);
        }

        var duty = levels.Count == 0 ? FanMin : levels[0];
        return FanHelper.Guarded(auto, indexHint, nameHint, () => WriteFans(gpu, auto, duty, levels.Count, indexHint, nameHint));
    }

    private static string WriteFans(IntPtr gpu, bool auto, int duty, int levelCount, int indexHint, string? nameHint)
    {
        string? hostError = null;
        if (TrySetClientFans(gpu, auto, duty, out var clientStatus))
            return JsonSerializer.Serialize(new { auto, levels = new[] { duty, duty }, applied = true, api = "client" });
        if (clientStatus == -137 && FanHelper.TryApply(auto, duty, indexHint, nameHint, out hostError))
            return JsonSerializer.Serialize(new { auto, levels = new[] { duty, duty }, applied = true, api = "host" });

        var payload = new CoolerLevels { Coolers = new CoolerLevel[3] };
        payload.Version = VersionOf<CoolerLevels>(1);
        var count = Math.Max(1, Math.Min(Math.Max(levelCount, 1), payload.Coolers.Length));
        for (var i = 0; i < count; i++)
        {
            payload.Coolers[i].CurrentLevel = auto ? 0u : (uint)duty;
            payload.Coolers[i].Policy = auto ? 32u : 1u;
        }

        var status = _setCoolers == null ? -1 : _setCoolers(gpu, 0, ref payload);
        if (status != 0)
            throw new InvalidOperationException("NVAPI cooler set failed (client " + clientStatus + ", " + (hostError ?? "no host") + ", legacy " + status + ").");
        return JsonSerializer.Serialize(new { auto, levels = new[] { duty, duty }, applied = true, api = "legacy" });
    }

    private static bool TrySetClientFans(IntPtr gpu, bool auto, int duty, out int status)
    {
        status = -1;
        if (_setFanControl is null)
            return false;
        if (!TryFanControl(gpu, out var control) || control.Count == 0)
        {
            control = EmptyFanControl();
            if (TryFanStatus(gpu, out var fans) && fans.Count > 0)
            {
                control.Count = fans.Count;
                for (var i = 0; i < control.Count && i < control.Items.Length; i++)
                    control.Items[i].CoolerId = fans.Coolers[i].CoolerId;
            }
        }

        if (control.Count == 0)
            return false;
        for (var i = 0; i < control.Count && i < control.Items.Length; i++)
        {
            control.Items[i].Level = auto ? 0u : (uint)duty;
            control.Items[i].ControlMode = auto ? 0u : 1u;
        }

        status = _setFanControl(gpu, ref control);
        if (status != 0)
            Hub.Trial("NVAPI ClientFanCoolersSetControl status {Status}", status);
        return status == 0;
    }

    private static bool TryFanControl(IntPtr gpu, out FanCoolerControl control)
    {
        control = EmptyFanControl();
        if (_getFanControl is null)
            return false;
        var status = _getFanControl(gpu, ref control);
        return status == 0 && control.Count > 0;
    }

    private static bool TryFanStatus(IntPtr gpu, out FanCoolersStatus fans)
    {
        fans = EmptyFanStatus();
        if (_fanStatus is null)
            return false;
        var status = _fanStatus(gpu, ref fans);
        return status == 0 && fans.Count > 0;
    }

    private static FanCoolerControl EmptyFanControl()
    {
        var control = new FanCoolerControl
        {
            Reserved2 = new uint[8],
            Items = new FanCoolerControlItem[32],
        };
        for (var i = 0; i < control.Items.Length; i++)
            control.Items[i].Reserved = new uint[8];
        control.Version = VersionOf<FanCoolerControl>(1);
        return control;
    }

    private static FanCoolersStatus EmptyFanStatus()
    {
        var fans = new FanCoolersStatus { Coolers = new FanCoolerStatusItem[32] };
        for (var i = 0; i < fans.Coolers.Length; i++)
            fans.Coolers[i].Reserved = new uint[8];
        fans.Version = VersionOf<FanCoolersStatus>(1);
        return fans;
    }

    public static string ClocksJson(IntPtr gpu)
    {
        var clocks = new ClockFrequencies { Domain = new ClockDomain[32] };
        clocks.Version = VersionOf<ClockFrequencies>(2);
        var status = _clocks == null ? -1 : _clocks(gpu, ref clocks);
        if (status != 0)
        {
            Hub.Information("NVAPI clocks.get status {Status}", status);
            return JsonSerializer.Serialize(new { graphicsKhz = 0, memoryKhz = 0 });
        }

        return JsonSerializer.Serialize(new
        {
            graphicsKhz = clocks.Domain[GraphicsClock].Frequency,
            memoryKhz = clocks.Domain[MemoryClock].Frequency,
        });
    }

    public static string PowerJson(IntPtr gpu)
    {
        var info = new DynamicPstates { Utilization = new Utilization[8] };
        info.Version = VersionOf<DynamicPstates>(1);
        var status = _dynamic == null ? -1 : _dynamic(gpu, ref info);
        if (status != 0)
        {
            Hub.Information("NVAPI power.get status {Status}", status);
            return JsonSerializer.Serialize(new { utilization = 0 });
        }

        return JsonSerializer.Serialize(new { utilization = info.Utilization[0].Percentage });
    }

    // Only for the card this was tried on: NVIDIA RTX 5080, ASUS board 89D7.
    public static LightChip? Light(IntPtr gpu) =>
        _i2cRead is not null && _i2cWrite is not null && _pciIds is not null
        && _pciIds(gpu, out var device, out var board, out _, out _) == 0
        && device == 0x2C0210DE && board == 0x89D71043
            ? new LightChip(new LightBus(gpu))
            : null;

    private sealed class LightBus(IntPtr gpu) : ILightBus
    {
        private const byte Address = 0x67;
        private const byte Port = 1;

        public bool Read(byte command, byte[] data) => Transfer(_i2cRead!, command, data);

        public bool Write(byte command, byte[] data) => Transfer(_i2cWrite!, command, data);

        private bool Transfer(NvI2c call, byte command, byte[] data)
        {
            var register = GCHandle.Alloc(new[] { command }, GCHandleType.Pinned);
            var bytes = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var info = new I2cInfo
                {
                    Version = VersionOf<I2cInfo>(3),
                    Address = Address << 1,
                    Register = register.AddrOfPinnedObject(),
                    RegisterSize = 1,
                    Data = bytes.AddrOfPinnedObject(),
                    Size = (uint)data.Length,
                    Speed = 0xFFFF,
                    Port = Port,
                    PortIsSet = 1,
                };
                uint unknown = 0;
                return call(gpu, ref info, ref unknown) == 0;
            }
            finally
            {
                bytes.Free();
                register.Free();
            }
        }
    }

    private static uint VersionOf<T>(uint revision) => (uint)Marshal.SizeOf<T>() | (revision << 16);

    private static T? Query<T>(NvQuery query, uint id) where T : class, Delegate
    {
        var pointer = query(id);
        return pointer == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(pointer);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private delegate IntPtr NvQuery(uint id);
    private delegate int NvInitialize();
    private delegate int NvEnumGpus([Out] IntPtr[] gpus, out int count);
    private delegate int NvGetName(IntPtr gpu, byte[] name);
    private delegate int NvShortName(IntPtr gpu, byte[] name);
    private delegate int NvDriver(out uint version, byte[] branch);
    private delegate int NvThermals(IntPtr gpu, int index, ref ThermalSettings settings);
    private delegate int NvTach(IntPtr gpu, out uint rpm);
    private delegate int NvCoolers(IntPtr gpu, int index, ref CoolerSettings settings);
    private delegate int NvSetCoolers(IntPtr gpu, int index, ref CoolerLevels levels);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvFanControl(IntPtr gpu, ref FanCoolerControl control);
    private delegate int NvClocks(IntPtr gpu, ref ClockFrequencies clocks);
    private delegate int NvDynamic(IntPtr gpu, ref DynamicPstates info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvFanStatus(IntPtr gpu, ref FanCoolersStatus status);

    private delegate int NvPciIds(IntPtr gpu, out uint device, out uint board, out uint revision, out uint extended);
    private delegate int NvI2c(IntPtr gpu, ref I2cInfo info, ref uint unknown);

    [StructLayout(LayoutKind.Sequential)]
    private struct I2cInfo
    {
        public uint Version;
        public uint DisplayMask;
        public byte IsDisplayPort;
        public byte Address;
        public IntPtr Register;
        public uint RegisterSize;
        public IntPtr Data;
        public uint Size;
        public uint Speed;
        public uint SpeedKhz;
        public byte Port;
        public uint PortIsSet;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThermalSensor
    {
        public int Controller;
        public int DefaultMinTemp;
        public int DefaultMaxTemp;
        public int CurrentTemp;
        public int Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThermalSettings
    {
        public uint Version;
        public uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public ThermalSensor[] Sensors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Cooler
    {
        public int Type;
        public int Controller;
        public int DefaultMin;
        public int DefaultMax;
        public int CurrentMin;
        public int CurrentMax;
        public int CurrentLevel;
        public int DefaultPolicy;
        public int CurrentPolicy;
        public int Target;
        public int ControlType;
        public int Active;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CoolerSettings
    {
        public uint Version;
        public uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public Cooler[] Coolers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CoolerLevel
    {
        public uint CurrentLevel;
        public uint Policy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CoolerLevels
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public CoolerLevel[] Coolers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClockDomain
    {
        public uint BIsPresent;
        public uint Frequency;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClockFrequencies
    {
        public uint Version;
        public uint ClockType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public ClockDomain[] Domain;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization
    {
        public uint BIsPresent;
        public uint Percentage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DynamicPstates
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public Utilization[] Utilization;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct FanCoolerControl
    {
        public uint Version;
        public uint Reserved;
        public uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public uint[] Reserved2;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public FanCoolerControlItem[] Items;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct FanCoolerControlItem
    {
        public uint CoolerId;
        public uint Level;
        public uint ControlMode;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public uint[] Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct FanCoolerStatusItem
    {
        public uint CoolerId;
        public uint Rpm;
        public uint MinLevel;
        public uint MaxLevel;
        public uint CurrentLevel;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public uint[] Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct FanCoolersStatus
    {
        public uint Version;
        public uint Count;
        public ulong Reserved1;
        public ulong Reserved2;
        public ulong Reserved3;
        public ulong Reserved4;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public FanCoolerStatusItem[] Coolers;
    }
}

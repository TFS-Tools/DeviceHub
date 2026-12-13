using System.Runtime.InteropServices;

namespace DeviceHub.SystemHost;

internal static class GpuFans
{
    public static long LastSeq;
    private const int FanMin = 30;
    private const int FanMax = 100;

    public static int Apply(bool auto, int duty, int index = 0, string? name = null)
    {
        if (!Nv.TryReady(index, name, out var gpu))
            return -1;
        var control = Nv.EmptyControl();
        var status = Nv.GetControl(gpu, ref control);
        if (status != 0 || control.Count == 0)
        {
            var fans = Nv.EmptyStatus();
            status = Nv.GetStatus(gpu, ref fans);
            if (status != 0 || fans.Count == 0)
                return status == 0 ? -1 : status;
            control.Count = fans.Count;
            for (var i = 0; i < control.Count && i < control.Items.Length; i++)
                control.Items[i].CoolerId = fans.Coolers[i].CoolerId;
        }

        var level = auto ? 0 : duty <= 0 ? 0 : Math.Clamp(duty, FanMin, FanMax);
        for (var i = 0; i < control.Count && i < control.Items.Length; i++)
        {
            control.Items[i].Level = (uint)level;
            control.Items[i].ControlMode = auto ? 0u : 1u;
        }

        return Nv.SetControl(gpu, ref control);
    }

    private static class Nv
    {
        private static bool _ready;
        private static IntPtr _gpu;
        private static NvFanControl? _getControl;
        private static NvFanControl? _setControl;
        private static NvFanStatus? _getStatus;

        public static bool TryReady(int index, string? name, out IntPtr gpu)
        {
            gpu = IntPtr.Zero;
            var lib = LoadLibrary("nvapi64.dll");
            if (lib == IntPtr.Zero)
                return false;
            var query = Marshal.GetDelegateForFunctionPointer<NvQuery>(GetProcAddress(lib, "nvapi_QueryInterface"));
            var init = Marshal.GetDelegateForFunctionPointer<NvInit>(query(0x0150E828));
            if (!_ready && init() != 0)
                return false;
            _getControl = Load<NvFanControl>(query, 0x814B209F);
            _setControl = Load<NvFanControl>(query, 0xA58971A5);
            _getStatus = Load<NvFanStatus>(query, 0x35AED5E8);
            var namePtr = query(0xCEEE8E9F);
            var getName = namePtr == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<NvName>(namePtr);
            var gpus = new IntPtr[64];
            var enumerate = Marshal.GetDelegateForFunctionPointer<NvEnum>(query(0xE5AC921F));
            if (enumerate(gpus, out var count) != 0 || count <= 0)
                return false;
            var pick = index >= 0 && index < count ? index : 0;
            if (!string.IsNullOrWhiteSpace(name) && getName is not null)
            {
                for (var i = 0; i < count; i++)
                {
                    var buffer = new byte[64];
                    if (getName(gpus[i], buffer) == 0)
                    {
                        var full = System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0');
                        if (full.Contains(name, StringComparison.OrdinalIgnoreCase))
                        {
                            pick = i;
                            break;
                        }
                    }
                }
            }

            _gpu = gpus[pick];
            gpu = _gpu;
            _ready = true;
            return _gpu != IntPtr.Zero;
        }

        public static int GetControl(IntPtr gpu, ref FanCoolerControl control) =>
            _getControl?.Invoke(gpu, ref control) ?? -1;

        public static int SetControl(IntPtr gpu, ref FanCoolerControl control) =>
            _setControl?.Invoke(gpu, ref control) ?? -1;

        public static int GetStatus(IntPtr gpu, ref FanCoolersStatus status) =>
            _getStatus?.Invoke(gpu, ref status) ?? -1;

        public static FanCoolerControl EmptyControl()
        {
            var control = new FanCoolerControl { Reserved2 = new uint[8], Items = new FanCoolerControlItem[32] };
            for (var i = 0; i < control.Items.Length; i++)
                control.Items[i].Reserved = new uint[8];
            control.Version = (uint)Marshal.SizeOf<FanCoolerControl>() | (1u << 16);
            return control;
        }

        public static FanCoolersStatus EmptyStatus()
        {
            var fans = new FanCoolersStatus { Coolers = new FanCoolerStatusItem[32] };
            for (var i = 0; i < fans.Coolers.Length; i++)
                fans.Coolers[i].Reserved = new uint[8];
            fans.Version = (uint)Marshal.SizeOf<FanCoolersStatus>() | (1u << 16);
            return fans;
        }

        private static T? Load<T>(NvQuery query, uint id) where T : class, Delegate
        {
            var pointer = query(id);
            return pointer == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(pointer);
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string path);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        private delegate IntPtr NvQuery(uint id);
        private delegate int NvInit();
        private delegate int NvEnum([Out] IntPtr[] gpus, out int count);
        private delegate int NvName(IntPtr gpu, byte[] name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvFanControl(IntPtr gpu, ref FanCoolerControl control);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvFanStatus(IntPtr gpu, ref FanCoolersStatus status);

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct FanCoolerControl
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
        public struct FanCoolerControlItem
        {
            public uint CoolerId;
            public uint Level;
            public uint ControlMode;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public uint[] Reserved;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct FanCoolerStatusItem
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
        public struct FanCoolersStatus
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
}

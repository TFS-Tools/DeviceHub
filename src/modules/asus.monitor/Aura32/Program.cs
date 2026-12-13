using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

internal static class Program
{
    private static int Main(string[] args)
    {
        var folder = @"C:\Program Files (x86)\ASUS\DisplayWidgetCenter";
        if (!System.IO.File.Exists(System.IO.Path.Combine(folder, "ScreenLightBarHid.dll")))
        {
            Console.Error.WriteLine("Display Widget Center's light library is not installed.");
            return 2;
        }

        SetDllDirectory(folder);
        var devices = Enumerate(0x0B05, 0x1C8A);
        if (devices.Length == 0)
        {
            Console.Error.WriteLine("No monitor Aura device answered.");
            return 3;
        }

        if (args.Length == 0)
        {
            foreach (var serial in devices)
            {
                byte effect;
                byte red;
                byte green;
                byte blue;
                var effectStatus = GetRgbEffectID(serial, out effect);
                var colorStatus = GetRgbLight(serial, out red, out green, out blue);
                Console.WriteLine(serial + " effect " + effect + " rgb " + red + " " + green + " " + blue + " rc " + effectStatus + " " + colorStatus);
            }

            return 0;
        }

        var name = args[0];
        byte r = Arg(args, 1);
        byte g = Arg(args, 2);
        byte b = Arg(args, 3);
        foreach (var serial in devices)
        {
            int status;
            if (name == "Off")
                status = SetRgbEffectStatic(serial, 0, 0, 0);
            else if (name == "Breathing")
                status = SetRgbEffectBreath(serial, r, g, b);
            else if (name == "Strobing")
                status = SetRgbEffectStrobe(serial, r, g, b);
            else if (name == "Cycle")
                status = SetRgbEffectCycle(serial);
            else if (name == "Rainbow")
                status = SetRgbEffectRainbow(serial);
            else
                status = SetRgbEffectStatic(serial, r, g, b);
            if (status != 0)
            {
                Console.Error.WriteLine(serial + " rejected " + name + " (" + status + ").");
                return 4;
            }

            Console.WriteLine(serial + " accepted " + name);
        }

        return 0;
    }

    private static byte Arg(string[] args, int index)
    {
        int value;
        if (index >= args.Length || !int.TryParse(args[index], out value))
            return 0;
        if (value < 0)
            return 0;
        if (value > 255)
            return 255;
        return (byte)value;
    }

    private static string[] Enumerate(int vendor, int product)
    {
        var count = 0;
        EnumDevices(null, vendor, product, ref count);
        if (count <= 0)
            return new string[0];
        var slots = new IntPtr[count];
        var size = Marshal.SizeOf(typeof(AuraDevice));
        for (var i = 0; i < count; i++)
            slots[i] = Marshal.AllocHGlobal(size);
        try
        {
            EnumDevices(slots, vendor, product, ref count);
            var serials = new List<string>();
            for (var i = 0; i < count && i < slots.Length; i++)
            {
                var device = (AuraDevice)Marshal.PtrToStructure(slots[i], typeof(AuraDevice));
                if (!string.IsNullOrWhiteSpace(device.SerialNumber))
                    serials.Add(device.SerialNumber);
            }

            return serials.ToArray();
        }
        finally
        {
            foreach (var slot in slots)
            {
                if (slot != IntPtr.Zero)
                    Marshal.FreeHGlobal(slot);
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string path);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_EnumDevices")]
    private static extern int EnumDevices(IntPtr[] devices, int vendorId, int productId, ref int count);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_SetRgbEffectStatic", CharSet = CharSet.Unicode)]
    private static extern int SetRgbEffectStatic(string serial, byte red, byte green, byte blue);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_SetRgbEffectBreath", CharSet = CharSet.Unicode)]
    private static extern int SetRgbEffectBreath(string serial, byte red, byte green, byte blue);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_SetRgbEffectStrobe", CharSet = CharSet.Unicode)]
    private static extern int SetRgbEffectStrobe(string serial, byte red, byte green, byte blue);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_SetRgbEffectCycle", CharSet = CharSet.Unicode)]
    private static extern int SetRgbEffectCycle(string serial);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_SetRgbEffectRainbow", CharSet = CharSet.Unicode)]
    private static extern int SetRgbEffectRainbow(string serial);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_GetRgbEffectID")]
    private static extern int GetRgbEffectID([MarshalAs(UnmanagedType.LPWStr)] string serial, out byte effect);

    [DllImport("ScreenLightBarHid.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SLB_GetRgbLight")]
    private static extern int GetRgbLight([MarshalAs(UnmanagedType.LPWStr)] string serial, out byte red, out byte green, out byte blue);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct AuraDevice
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DevicePath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProductName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ModelName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Manufacturer;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string SerialNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string BootloaderVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string FirmwareVersion;
        public byte ReportId;
    }
}

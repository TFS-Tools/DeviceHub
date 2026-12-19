using System.Globalization;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace DeviceHub.Core;

// The hardware sensors. They are read in the background while somebody looks at them and
// rest after ten seconds without a question. They need administrator rights.
internal static class SystemSensors
{
    public const int IdleMs = 10_000;

    private static readonly object Gate = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static long _asked = Environment.TickCount64;
    private static Thread? _thread;
    private static volatile string _cpu = "";
    private static volatile string _inventory = "{}";
    private static IList<IHardware>? _hardware;

    public static string CpuText()
    {
        Ask();
        return _cpu;
    }

    public static string Inventory()
    {
        Ask();
        return _inventory;
    }

    public static string Section(string name)
    {
        Ask();
        return _hardware is { } hardware ? DeviceHub.Core.Inventory.Section(hardware, name) : "{}";
    }

    private static bool Wanted => Environment.TickCount64 - Interlocked.Read(ref _asked) <= IdleMs;

    private static void Ask()
    {
        if (Environment.TickCount64 - Interlocked.Exchange(ref _asked, Environment.TickCount64) > IdleMs)
            Wake.Set();
        lock (Gate)
        {
            if (_thread is not null)
                return;
            _thread = new Thread(Run) { IsBackground = true, Name = "DeviceHub sensors" };
            _thread.Start();
        }
    }

    private static void Run()
    {
        Computer computer;
        try
        {
            LoadPawnIo();
            computer = new Computer
            {
                IsCpuEnabled = true,
                IsMemoryEnabled = true,
                IsMotherboardEnabled = true,
                IsStorageEnabled = true,
                IsGpuEnabled = true,
                IsControllerEnabled = true,
            };
            computer.Open();
            _hardware = computer.Hardware;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "The hardware sensors were not opened.");
            return;
        }

        var visitor = new UpdateVisitor();
        var nextInventory = DateTime.UtcNow;
        while (true)
        {
            if (!Wanted)
            {
                Wake.WaitOne(1000);
                continue;
            }

            try
            {
                computer.Accept(visitor);
                if (DeviceHub.Core.Inventory.BestCpuTemp(computer.Hardware) is double celsius)
                    _cpu = celsius.ToString("0.0", CultureInfo.InvariantCulture) + " " + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (DateTime.UtcNow >= nextInventory)
                {
                    _inventory = DeviceHub.Core.Inventory.Build(computer.Hardware);
                    nextInventory = DateTime.UtcNow.AddSeconds(60);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "The hardware sensors were not read.");
            }

            Wake.WaitOne(500);
        }
    }

    private static void LoadPawnIo()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");
        if (File.Exists(path))
            NativeLibrary.TryLoad(path, out _);
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var child in hardware.SubHardware)
                child.Accept(this);
        }

        public void VisitSensor(ISensor sensor)
        {
        }

        public void VisitParameter(IParameter parameter)
        {
        }
    }
}

using System.Globalization;
using System.Runtime.InteropServices;
using DeviceHub.SystemHost;
using LibreHardwareMonitor.Hardware;

using var mutex = new Mutex(true, @"Global\DeviceHub.SystemHost", out var created);
if (!created)
    return;

EnsurePawnIo();
Dispatcher.RemoveLegacyFiles();
var computer = new Computer
{
    IsCpuEnabled = true,
    IsMemoryEnabled = true,
    IsMotherboardEnabled = true,
    IsStorageEnabled = true,
    IsGpuEnabled = true,
    IsControllerEnabled = true,
};
computer.Open();
Dispatcher.Sensors = computer.Hardware;
var visitor = new UpdateVisitor();
var nextInventory = DateTime.UtcNow;
Dispatcher.Start();

// Sensor readings live in memory and are served over the pipe; nothing here
// touches the disk.
while (!Dispatcher.Stopping)
{
    if (!Dispatcher.SensorsWanted)
    {
        Dispatcher.Wake.WaitOne(1000);
        continue;
    }

    try
    {
        computer.Accept(visitor);
        if (Inventory.BestCpuTemp(computer.Hardware) is double celsius)
            Dispatcher.CpuText = celsius.ToString("0.0", CultureInfo.InvariantCulture) + " " + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (DateTime.UtcNow >= nextInventory)
        {
            Dispatcher.InventoryJson = Inventory.Build(computer.Hardware);
            nextInventory = DateTime.UtcNow.AddSeconds(60);
        }
    }
    catch
    {
    }

    Dispatcher.Wake.WaitOne(500);
}

// The answer to "stop" is still on its way.
Thread.Sleep(200);
computer.Close();

static void EnsurePawnIo()
{
    var dest = Path.Combine(AppContext.BaseDirectory, "PawnIOLib.dll");
    if (!File.Exists(dest))
    {
        var src = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");
        if (File.Exists(src))
            File.Copy(src, dest, overwrite: false);
    }

    if (File.Exists(dest))
        NativeLibrary.TryLoad(dest, out _);
}

sealed class UpdateVisitor : IVisitor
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

using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace DeviceHub.Core;

public static class CpuThermal
{
    private static readonly object Gate = new();
    private static Computer? _computer;
    private static bool _openFailed;
    private static DateTime _retryUtc = DateTime.MinValue;
    private static bool _warned;

    public static double? ReadCelsius()
    {
        try
        {
            var hwinfo = ReadHwinfo();
            if (hwinfo is not null)
                return hwinfo;
            var host = ReadHost();
            if (host is not null || HostOwnsSensors())
                return host;
            return ReadMonitor() ?? ReadLibreWmi() ?? ReadOpenHardware();
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "CPU temperature was not read");
            return null;
        }
    }

    private static double? ReadMonitor()
    {
        lock (Gate)
        {
            if (!EnsureComputer())
                return null;

            try
            {
                _computer!.Accept(new UpdateVisitor());
                return BestCpu(_computer.Hardware);
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "LibreHardwareMonitor CPU read failed");
                return null;
            }
        }
    }

    private static bool EnsureComputer()
    {
        if (_computer is not null)
            return true;
        if (_openFailed && DateTime.UtcNow < _retryUtc)
            return false;

        try
        {
            EnsurePawnIo();
            var computer = new Computer { IsCpuEnabled = true };
            computer.Open();
            _computer = computer;
            _openFailed = false;
            return true;
        }
        catch (Exception ex)
        {
            _openFailed = true;
            _retryUtc = DateTime.UtcNow.AddSeconds(60);
            if (!_warned)
            {
                _warned = true;
                Serilog.Log.Warning(ex, "CPU package temperature is unavailable. Direct CPU needs LibreHardwareMonitor access.");
            }

            return false;
        }
    }

    private static bool HostOwnsSensors() => HostService.IsAlive();

    private static double? ReadHost()
    {
        try
        {
            if (HostService.ReadCpuText() is { } text)
            {
                var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var celsius)
                    && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var unix)
                    && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - unix < 3000
                    && celsius is >= 15 and <= 110)
                    return celsius;
            }
        }
        catch
        {
        }

        HostService.EnsureRunning();
        return null;
    }

    public static void EnsureFanHost() => HostService.EnsureRunning();

    private static void EnsurePawnIo()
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

    private static double? BestCpu(IEnumerable<IHardware> hardware)
    {
        double? best = null;
        var bestScore = 0;
        Collect(hardware, ref best, ref bestScore);
        return best;
    }

    private static void Collect(IEnumerable<IHardware> hardware, ref double? best, ref int bestScore)
    {
        foreach (var item in hardware)
        {
            if (item.HardwareType == HardwareType.Cpu)
            {
                foreach (var sensor in item.Sensors)
                    Consider(sensor.Name, sensor.SensorType == SensorType.Temperature ? sensor.Value : null, ref best, ref bestScore);
            }

            if (item.SubHardware.Length > 0)
                Collect(item.SubHardware, ref best, ref bestScore);
        }
    }

    private static void Consider(string name, float? value, ref double? best, ref int bestScore)
    {
        if (value is not float raw)
            return;
        Consider(name, (double)raw, ref best, ref bestScore);
    }

    private static void Consider(string name, double value, ref double? best, ref int bestScore)
    {
        if (value is < 15 or > 110)
            return;
        var score = Score(name);
        if (score <= 0 || score < bestScore)
            return;
        best = value;
        bestScore = score;
    }

    private static int Score(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;
        var text = name.ToLowerInvariant();
        if (text.Contains("distance to tj", StringComparison.Ordinal)
            || text.Contains("hotspot", StringComparison.Ordinal)
            || text.Contains("motherboard", StringComparison.Ordinal)
            || text.Contains("chipset", StringComparison.Ordinal)
            || text.Contains("vrm", StringComparison.Ordinal)
            || text.Contains("ambient", StringComparison.Ordinal)
            || text.Contains("liquid", StringComparison.Ordinal)
            || text.Contains("water", StringComparison.Ordinal)
            || text.Contains("memory", StringComparison.Ordinal)
            || text.Contains("gpu", StringComparison.Ordinal))
            return 0;
        if (text.Contains("package", StringComparison.Ordinal))
            return 100;
        if (text.Contains("tctl", StringComparison.Ordinal))
            return 90;
        if (text.Contains("tdie", StringComparison.Ordinal) && text.Contains("cpu", StringComparison.Ordinal))
            return 80;
        if (text.Contains("core max", StringComparison.Ordinal))
            return 70;
        if (text is "cpu" or "cpu die")
            return 60;
        return 0;
    }

    private static double? ReadHwinfo()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SHARED_MEM_FILE", MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (view.ReadUInt32(0) != 0x53695748)
                return null;
            var offset = view.ReadUInt32(32);
            var size = view.ReadUInt32(36);
            var count = view.ReadUInt32(40);
            if (size < 300 || count == 0 || count > 4096)
                return null;

            double? best = null;
            var bestScore = 0;
            var label = new byte[128];
            for (var i = 0u; i < count; i++)
            {
                var at = offset + i * size;
                if (view.ReadInt32(at) != 1)
                    continue;
                view.ReadArray(at + 12, label, 0, label.Length);
                var name = Encoding.ASCII.GetString(label).TrimEnd('\0');
                var value = view.ReadDouble(at + 12 + 128 + 128 + 16);
                Consider(name, value, ref best, ref bestScore);
            }

            return best;
        }
        catch
        {
            return null;
        }
    }

    private static double? ReadLibreWmi() =>
        ReadWmiSensor(@"root\LibreHardwareMonitor");

    private static double? ReadOpenHardware() =>
        ReadWmiSensor(@"root\OpenHardwareMonitor");

    private static double? ReadWmiSensor(string ns)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(ns, "SELECT Name, Value FROM Sensor WHERE SensorType = 'Temperature'");
            double? best = null;
            var bestScore = 0;
            foreach (var row in searcher.Get())
            {
                var name = Convert.ToString(row["Name"], CultureInfo.InvariantCulture) ?? "";
                if (row["Value"] is not IConvertible value)
                    continue;
                Consider(name, value.ToDouble(CultureInfo.InvariantCulture), ref best, ref bestScore);
            }

            return best;
        }
        catch
        {
            return null;
        }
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

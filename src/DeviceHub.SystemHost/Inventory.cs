using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace DeviceHub.SystemHost;

internal static class Inventory
{
    public static string Build(IList<IHardware> hardware)
    {
        var cpu = ReadCpu(hardware);
        var memory = ReadMemory(hardware);
        var board = ReadBoard(hardware);
        var os = ReadOs();
        var disks = ReadDisks(hardware);
        return JsonSerializer.Serialize(new
        {
            updatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            cpu,
            memory,
            board,
            os,
            disks,
        });
    }

    public static double? BestCpuTemp(IEnumerable<IHardware> hardware)
    {
        double? best = null;
        var score = 0;
        foreach (var item in Walk(hardware))
        {
            if (item.HardwareType != HardwareType.Cpu)
                continue;
            foreach (var sensor in item.Sensors.Where(sensor => sensor.SensorType == SensorType.Temperature && sensor.Value is float))
            {
                var value = sensor.Value!.Value;
                if (value is < 0.1f or > 125f)
                    continue;
                var next = TempScore(sensor.Name);
                if (next <= 0 || next < score)
                    continue;
                best = value;
                score = next;
            }
        }

        return best;
    }

    private static object ReadCpu(IList<IHardware> hardware)
    {
        var wmi = WmiFirst("Win32_Processor", "Name", "Manufacturer", "NumberOfCores", "NumberOfLogicalProcessors",
            "MaxClockSpeed", "CurrentClockSpeed", "L2CacheSize", "L3CacheSize", "Architecture", "Family", "Model",
            "Stepping", "SocketDesignation", "ProcessorId", "AddressWidth", "ExtClock", "Revision",
            "VirtualizationFirmwareEnabled", "SecondLevelAddressTranslationExtensions", "VMMonitorModeExtensions");
        var chip = Walk(hardware).FirstOrDefault(item => item.HardwareType == HardwareType.Cpu);
        var name = First(wmi, "Name") ?? chip?.Name ?? Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "CPU";
        var sensors = CpuSensors(hardware).ToList();
        var packageTemp = ShownTemp(Pick(sensors, SensorType.Temperature, "package", "tctl", "tdie", "core max"));
        packageTemp ??= ShownTemp(Max(sensors, SensorType.Temperature, "core"));
        packageTemp ??= ShownTemp(Pick(sensors, SensorType.Temperature, "package", "tctl", "cpu package", "cpu"));
        var voltage = SaneVoltage(Pick(AllSensors(hardware), SensorType.Voltage, "vcore", "cpu core", "core voltage", "vid", "vddcr"));
        var currentClock = Pick(sensors, SensorType.Clock, "core #1", "cpu core", "core") ?? Number(wmi, "CurrentClockSpeed");
        var baseClock = Number(wmi, "MaxClockSpeed");
        var bus = Pick(sensors, SensorType.Clock, "bus", "base");
        var multiplier = bus is > 0 && currentClock is > 0 ? (currentClock.Value / bus.Value).ToString("0.00", CultureInfo.InvariantCulture) + "x" : "";
        var groups = new List<object>
        {
            Group("Identity",
                Row("Name", name),
                Row("Manufacturer", First(wmi, "Manufacturer")),
                Row("Cores", First(wmi, "NumberOfCores")),
                Row("Threads", First(wmi, "NumberOfLogicalProcessors")),
                Row("Architecture", ArchitectureName(First(wmi, "Architecture"))),
                Row("Family / model / stepping", Join(" / ", First(wmi, "Family"), First(wmi, "Model"), First(wmi, "Stepping"))),
                Row("Socket", First(wmi, "SocketDesignation")),
                Row("Processor ID", First(wmi, "ProcessorId")),
                Row("Address width", First(wmi, "AddressWidth") is { } bits ? bits + " bit" : "")),
            Group("Firmware",
                Row("Microcode", Microcode()),
                Row("Identifier", CpuIdentifier()),
                Row("Revision", First(wmi, "Revision"))),
            Group("Clocks",
                Row("Base", Mhz(baseClock)),
                Row("Current", Mhz(currentClock)),
                Row("Bus", Mhz(bus)),
                Row("External clock", Mhz(Number(wmi, "ExtClock"))),
                Row("Multiplier", multiplier),
                Row("Load", Percent(Pick(sensors, SensorType.Load, "cpu total", "total")))),
            Group("Thermals and power",
                Row("Package", Celsius(packageTemp)),
                Row("Core max", Celsius(ShownTemp(Max(sensors, SensorType.Temperature, "core")))),
                Row("Package power", Watts(Pick(sensors, SensorType.Power, "package", "cpu"))),
                Row("Core voltage", Volts(voltage))),
            Group("Cache",
                Row("L2", Kb(First(wmi, "L2CacheSize"))),
                Row("L3", Kb(First(wmi, "L3CacheSize")))),
            Group("Features",
                Row("Instruction sets", FeatureList()),
                Row("Virtualization firmware", YesNo(First(wmi, "VirtualizationFirmwareEnabled"))),
                Row("SLAT", YesNo(First(wmi, "SecondLevelAddressTranslationExtensions"))),
                Row("VM monitor mode", YesNo(First(wmi, "VMMonitorModeExtensions")))),
        };
        var temperatures = TemperatureRows(sensors);
        if (temperatures.Length > 0)
            groups.Add(Group("Temperatures", temperatures));
        return new { name, temp = Celsius(packageTemp), groups };
    }

    private static Dictionary<string, string> ReadDetails(IList<IHardware> hardware)
    {
        var cpu = WmiFirst("Win32_Processor", "Name");
        var board = WmiFirst("Win32_BaseBoard", "Manufacturer", "Product");
        var os = WmiFirst("Win32_OperatingSystem", "Caption", "Version", "BuildNumber", "TotalVisibleMemorySize", "FreePhysicalMemory");
        var modules = WmiRows("Win32_PhysicalMemory", "Capacity", "Speed", "ConfiguredClockSpeed", "SMBIOSMemoryType");
        var installed = modules.Sum(module => Bytes(First(module, "Capacity")));
        var configured = modules.Select(module => Number(module, "ConfiguredClockSpeed") ?? Number(module, "Speed")).OfType<double>().DefaultIfEmpty(0).Max();
        var rated = modules.Select(module => Number(module, "Speed")).OfType<double>().DefaultIfEmpty(0).Max();
        var memoryType = MemoryType(modules.Select(module => First(module, "SMBIOSMemoryType")).FirstOrDefault());
        var visible = Number(os, "TotalVisibleMemorySize");
        var free = Number(os, "FreePhysicalMemory");
        var usedBytes = visible is > 0 && free is not null ? Math.Max(0, visible.Value - free.Value) * 1024d : 0;
        var gpu = PrimaryGpu();
        var gpuHardware = MatchGpu(hardware, gpu is null ? null : First(gpu, "Name"));
        var core = gpuHardware is null ? null : PickNamed(gpuHardware.Sensors, SensorType.Clock, "gpu core");
        var memoryTotal = gpuHardware is null ? null : GpuMemoryGb(gpuHardware);
        var memoryKind = gpuHardware is null ? "" : GpuMemoryKind(gpuHardware);
        var bus = gpu is null ? "" : PciLink(First(gpu, "PNPDeviceID"));
        var profile = MemoryProfile(memoryType, configured, rated);
        var profileText = profile switch
        {
            "EXPO" => "EXPO on",
            "XMP" => "XMP on",
            "JEDEC" => "Off",
            _ => "",
        };
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["cpu"] = (First(cpu, "Name") ?? "").Trim(),
            ["board"] = Join(" ", First(board, "Manufacturer"), First(board, "Product")),
            ["memory"] = Join(" · ",
                modules.Count > 0 ? modules.Count + (modules.Count == 1 ? " DIMM" : " DIMMs") : "",
                configured > 0 ? configured.ToString("0", CultureInfo.InvariantCulture) + " MHz" : "",
                profileText,
                usedBytes > 0 && installed > 0 ? Gb(usedBytes) + " / " + Gb(installed) : Gb(installed)),
            ["pageFile"] = PageFileSize(),
            ["gpu"] = gpu is null ? "" : First(gpu, "Name") ?? "",
            ["graphics"] = Join(" · ",
                core is > 0 ? core.Value.ToString("0", CultureInfo.InvariantCulture) + " MHz" : "",
                memoryKind,
                memoryTotal is > 0 ? memoryTotal.Value.ToString("0.#", CultureInfo.InvariantCulture) + " GB" : "",
                bus),
            ["os"] = First(os, "Caption") ?? "",
            ["version"] = First(os, "Version") ?? "",
            ["platform"] = Join(" · ",
                FirmwareType(),
                SecureBoot() is { Length: > 0 } boot ? "Secure Boot " + boot.ToLowerInvariant() : "",
                KernelDma() is { Length: > 0 } dma ? "Kernel DMA protection " + dma.ToLowerInvariant() : ""),
        };
    }

    private static string PageFileSize()
    {
        var rows = WmiRows("Win32_PageFileUsage", "AllocatedBaseSize");
        var allocated = rows.Sum(row => Number(row, "AllocatedBaseSize") ?? 0);
        if (allocated <= 0)
            return "";
        return allocated >= 1024
            ? (allocated / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " GB"
            : allocated.ToString("0", CultureInfo.InvariantCulture) + " MB";
    }

    private static Dictionary<string, string>? PrimaryGpu()
    {
        var rows = WmiRows("Win32_VideoController", "Name", "PNPDeviceID", "AdapterRAM")
            .Where(row => First(row, "Name") is { } name && !name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var discrete = rows.FirstOrDefault(row => First(row, "Name") is { } name
            && (name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Arc ", StringComparison.OrdinalIgnoreCase)));
        if (discrete is not null)
            return discrete;
        return rows.FirstOrDefault(row => First(row, "Name") is { } name && !name.Contains("Graphics", StringComparison.OrdinalIgnoreCase))
            ?? rows.FirstOrDefault();
    }

    private static IHardware? MatchGpu(IList<IHardware> hardware, string? name)
    {
        var gpus = Walk(hardware).Where(item => item.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel).ToList();
        if (!string.IsNullOrWhiteSpace(name))
        {
            var named = gpus.FirstOrDefault(item =>
                name.Contains(item.Name, StringComparison.OrdinalIgnoreCase)
                || item.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (named is not null)
                return named;
        }

        return gpus.FirstOrDefault(item => item.HardwareType == HardwareType.GpuNvidia) ?? gpus.FirstOrDefault();
    }

    private static double? GpuMemoryGb(IHardware gpu)
    {
        foreach (var sensor in gpu.Sensors)
        {
            if (sensor.Value is not float value || value <= 0)
                continue;
            if (sensor.SensorType is not (SensorType.Data or SensorType.SmallData))
                continue;
            var text = sensor.Name;
            if (!text.Contains("memory", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!text.Contains("total", StringComparison.OrdinalIgnoreCase) && !text.Contains("dedicated", StringComparison.OrdinalIgnoreCase))
                continue;
            return value > 64 ? value / 1024d : value;
        }

        return null;
    }

    private static string GpuMemoryKind(IHardware gpu)
    {
        foreach (var sensor in gpu.Sensors.Concat(gpu.SubHardware.SelectMany(item => item.Sensors)))
        {
            foreach (var word in new[] { "GDDR7", "GDDR6X", "GDDR6", "GDDR5X", "GDDR5", "HBM3", "HBM2", "HBM" })
            {
                if (sensor.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
                    return word;
            }
        }

        foreach (var word in new[] { "GDDR7", "GDDR6X", "GDDR6", "GDDR5X", "GDDR5", "HBM3", "HBM2", "HBM" })
        {
            if (gpu.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
                return word;
        }

        return "";
    }

    private static string PciLink(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return "";
        var list = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, 6);
        if (list == IntPtr.Zero || list == new IntPtr(-1))
            return "";
        try
        {
            var info = new SpDevinfoData { cbSize = Marshal.SizeOf<SpDevinfoData>() };
            if (!SetupDiOpenDeviceInfo(list, instanceId, IntPtr.Zero, 0, ref info))
                return "";
            var speedKey = new DevPropKey { Fmtid = new Guid("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62"), Pid = 9 };
            var widthKey = new DevPropKey { Fmtid = speedKey.Fmtid, Pid = 10 };
            var speed = DevicePropertyInt(list, ref info, ref speedKey);
            var width = DevicePropertyInt(list, ref info, ref widthKey);
            var gen = speed switch
            {
                1 => "1.0",
                2 => "2.0",
                3 => "3.0",
                4 => "4.0",
                5 => "5.0",
                6 => "6.0",
                _ => "",
            };
            return gen.Length == 0 || width is null or <= 0 ? "" : "PCIe " + gen + " x" + width.Value;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(list);
        }
    }

    private static int? DevicePropertyInt(IntPtr list, ref SpDevinfoData info, ref DevPropKey key)
    {
        var buffer = new byte[4];
        if (!SetupDiGetDeviceProperty(list, ref info, ref key, out _, buffer, buffer.Length, out _, 0))
            return null;
        return BitConverter.ToInt32(buffer, 0);
    }

    private static string KernelDma()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\DeviceGuard", "SELECT AvailableSecurityProperties FROM Win32_DeviceGuard");
            foreach (var raw in searcher.Get())
            {
                if (raw["AvailableSecurityProperties"] is not System.Collections.IEnumerable values)
                    return "Off";
                foreach (var item in values)
                {
                    if (Convert.ToInt32(item, CultureInfo.InvariantCulture) == 3)
                        return "On";
                }

                return "Off";
            }
        }
        catch
        {
        }

        return "";
    }

    public static string Section(IList<IHardware> hardware, string section)
    {
        var key = section is "memory" or "board" or "os" or "disks" ? section : "cpu";
        object body = key switch
        {
            "memory" => ReadMemory(hardware),
            "board" => ReadBoard(hardware),
            "os" => ReadOs(),
            "disks" => ReadDisks(hardware),
            _ => ReadCpu(hardware),
        };
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [key] = body,
            ["details"] = ReadDetails(hardware),
        });
    }

    private static object ReadMemory(IList<IHardware> hardware)
    {
        var ram = Walk(hardware).FirstOrDefault(item => item.HardwareType == HardwareType.Memory);
        var used = ram is null ? null : Pick(ram.Sensors, SensorType.Data, "used memory", "memory used");
        var available = ram is null ? null : Pick(ram.Sensors, SensorType.Data, "available memory", "memory available");
        var load = ram is null ? null : Pick(ram.Sensors, SensorType.Load, "memory");
        var modules = WmiRows("Win32_PhysicalMemory", "DeviceLocator", "BankLabel", "Manufacturer", "PartNumber",
            "SerialNumber", "Capacity", "Speed", "ConfiguredClockSpeed", "ConfiguredVoltage", "SMBIOSMemoryType",
            "FormFactor", "DataWidth", "TotalWidth");
        var total = modules.Sum(module => Bytes(First(module, "Capacity")));
        var configured = modules.Select(module => Number(module, "ConfiguredClockSpeed") ?? Number(module, "Speed")).OfType<double>().DefaultIfEmpty(0).Max();
        var rated = modules.Select(module => Number(module, "Speed")).OfType<double>().DefaultIfEmpty(0).Max();
        var type = MemoryType(modules.Select(module => First(module, "SMBIOSMemoryType")).FirstOrDefault());
        var profile = MemoryProfile(type, configured, rated);
        var array = WmiFirst("Win32_PhysicalMemoryArray", "MemoryDevices", "MaxCapacity", "ErrorCorrectionType");
        var groups = new List<object>
        {
            Group("Overview",
                Row("Installed", Gb(total)),
                Row("In use", used is null ? "" : used.Value.ToString("0.0", CultureInfo.InvariantCulture) + " GB"),
                Row("Available", available is null ? "" : available.Value.ToString("0.0", CultureInfo.InvariantCulture) + " GB"),
                Row("Load", Percent(load)),
                Row("Type", type),
                Row("Profile", profile),
                Row("Configured", Mt(configured)),
                Row("Rated", Mt(rated)),
                Row("Slots used", modules.Count + (First(array, "MemoryDevices") is { } slots ? " / " + slots : "")),
                Row("Max capacity", array is null ? "" : Gb(Bytes(First(array, "MaxCapacity")) * 1024)),
                Row("Error correction", Ecc(First(array, "ErrorCorrectionType")))),
        };
        var index = 1;
        foreach (var module in modules)
        {
            groups.Add(Group("DIMM " + index + " · " + (First(module, "DeviceLocator") ?? First(module, "BankLabel") ?? "slot"),
                Row("Manufacturer", First(module, "Manufacturer")),
                Row("Part number", First(module, "PartNumber")),
                Row("Serial", First(module, "SerialNumber")),
                Row("Size", Gb(Bytes(First(module, "Capacity")))),
                Row("Configured", Mt(Number(module, "ConfiguredClockSpeed"))),
                Row("Rated", Mt(Number(module, "Speed"))),
                Row("Voltage", module.TryGetValue("ConfiguredVoltage", out var mv) && double.TryParse(mv, CultureInfo.InvariantCulture, out var milli) && milli > 0
                    ? (milli >= 100 ? (milli / 1000).ToString("0.00", CultureInfo.InvariantCulture) : milli.ToString("0.00", CultureInfo.InvariantCulture)) + " V"
                    : ""),
                Row("Form factor", FormFactor(First(module, "FormFactor"))),
                Row("Width", Join(" / ", Width(First(module, "DataWidth")), Width(First(module, "TotalWidth"))))));
            index++;
        }

        return new { name = Gb(total) + " · " + Mt(configured) + (string.IsNullOrWhiteSpace(profile) ? "" : " · " + profile), groups };
    }

    private static object ReadBoard(IList<IHardware> hardware)
    {
        var board = WmiFirst("Win32_BaseBoard", "Manufacturer", "Product", "Version", "SerialNumber");
        var bios = WmiFirst("Win32_BIOS", "Manufacturer", "SMBIOSBIOSVersion", "ReleaseDate", "SerialNumber", "SMBIOSMajorVersion", "SMBIOSMinorVersion");
        var system = WmiFirst("Win32_ComputerSystem", "Manufacturer", "Model", "SystemType", "HypervisorPresent", "TotalPhysicalMemory");
        var chip = Walk(hardware).FirstOrDefault(item => item.HardwareType == HardwareType.Motherboard);
        var boardSensors = Walk(hardware)
            .Where(IsBoardHost)
            .SelectMany(item => item.Sensors.Select(sensor => (item, sensor)))
            .Where(pair => pair.sensor.Value is float)
            .ToList();
        var groups = new List<object>
        {
            Group("Motherboard",
                Row("Product", First(board, "Product") ?? chip?.Name),
                Row("Manufacturer", First(board, "Manufacturer") ?? First(system, "Manufacturer")),
                Row("Version", First(board, "Version")),
                Row("Serial", First(board, "SerialNumber")),
                Row("System", Join(" · ", First(system, "Manufacturer"), First(system, "Model"))),
                Row("System type", First(system, "SystemType"))),
            Group("Firmware",
                Row("BIOS", First(bios, "SMBIOSBIOSVersion")),
                Row("BIOS vendor", First(bios, "Manufacturer")),
                Row("BIOS date", BiosDate(First(bios, "ReleaseDate"))),
                Row("SMBIOS", Join(".", First(bios, "SMBIOSMajorVersion"), First(bios, "SMBIOSMinorVersion"))),
                Row("Firmware type", FirmwareType()),
                Row("Secure Boot", SecureBoot()),
                Row("Hypervisor present", YesNo(First(system, "HypervisorPresent"))),
                Row("TPM", TpmStatus())),
        };
        var displays = WmiRows("Win32_VideoController", "Name", "DriverVersion", "DriverDate", "AdapterRAM", "VideoModeDescription", "CurrentRefreshRate", "PNPDeviceID");
        if (displays.Count > 0)
        {
            groups.Add(Group("Display adapters", displays.SelectMany(row => new[]
            {
                Row(First(row, "Name") ?? "GPU", Join(" · ",
                    First(row, "AdapterRAM") is { } ram && double.TryParse(ram, CultureInfo.InvariantCulture, out var bytes) ? Gb(bytes) : "",
                    First(row, "VideoModeDescription"),
                    First(row, "CurrentRefreshRate") is { } hz ? hz + " Hz" : "",
                    First(row, "DriverVersion"))),
            }).ToArray()));
        }
        var temperatures = boardSensors
            .Where(pair => pair.sensor.SensorType == SensorType.Temperature && ShownTemp(pair.sensor.Value) is not null)
            .Select(pair => Row(BoardSensorLabel(pair.item, pair.sensor), Celsius(pair.sensor.Value)))
            .ToArray();
        if (temperatures.Length > 0)
            groups.Add(Group("Board temperatures", temperatures));

        foreach (var extra in Walk(hardware).Where(item => item.HardwareType == HardwareType.Cooler || item.Name.Contains("superio", StringComparison.OrdinalIgnoreCase)))
        {
            var rows = extra.Sensors.Where(sensor => sensor.Value is float && sensor.SensorType != SensorType.Temperature)
                .Select(sensor => Row(sensor.Name, FormatSensor(sensor)))
                .Take(16)
                .ToArray();
            if (rows.Length > 0)
                groups.Add(Group(extra.Name, rows));
        }

        return new { name = First(board, "Product") ?? chip?.Name ?? First(system, "Model") ?? "Motherboard", groups };
    }

    private static object ReadOs()
    {
        var os = WmiFirst("Win32_OperatingSystem", "Caption", "Version", "BuildNumber", "OSArchitecture", "InstallDate",
            "LastBootUpTime", "RegisteredUser", "SerialNumber", "TotalVisibleMemorySize", "FreePhysicalMemory");
        var cs = WmiFirst("Win32_ComputerSystem", "Name", "Manufacturer", "Model", "SystemType", "Domain", "UserName",
            "NumberOfProcessors", "NumberOfLogicalProcessors", "HypervisorPresent", "TotalPhysicalMemory");
        var nics = WmiRows("Win32_NetworkAdapter", "NetConnectionID", "Name", "MACAddress", "Speed", "AdapterType", "NetEnabled", "PNPDeviceID")
            .Where(row => First(row, "NetEnabled") is "True" or "true")
            .ToList();
        var groups = new List<object>
        {
            Group("Operating system",
                Row("Edition", First(os, "Caption")),
                Row("Version", Join(" · ", First(os, "Version"), First(os, "BuildNumber") is { } build ? "build " + build : "")),
                Row("Architecture", First(os, "OSArchitecture")),
                Row("Installed", BiosDate(First(os, "InstallDate"))),
                Row("Booted", BiosDate(First(os, "LastBootUpTime"))),
                Row("Uptime", Uptime(First(os, "LastBootUpTime"))),
                Row("Computer", First(cs, "Name")),
                Row("User", First(cs, "UserName")),
                Row("Domain", First(cs, "Domain")),
                Row("Logical processors", First(cs, "NumberOfLogicalProcessors")),
                Row("Firmware type", FirmwareType()),
                Row("Secure Boot", SecureBoot()),
                Row("TPM", TpmStatus()),
                Row("Chassis", ChassisName()),
                Row("Time zone", TimeZoneInfo.Local.DisplayName),
                Row("Locale", CultureInfo.CurrentCulture.DisplayName),
                Row("Page file", PageFile())),
        };
        if (nics.Count > 0)
        {
            groups.Add(Group("Network", nics.Select(row =>
                Row(First(row, "NetConnectionID") ?? First(row, "Name") ?? "Adapter",
                    Join(" · ", First(row, "AdapterType"), NicSpeed(First(row, "Speed")), First(row, "MACAddress")))).ToArray()));
        }

        return new { name = First(os, "Caption") ?? Environment.OSVersion.ToString(), groups };
    }

    private static List<object> ReadDisks(IList<IHardware> hardware)
    {
        var disks = new List<object>();
        var wmi = WmiRows("Win32_DiskDrive", "Model", "Size", "InterfaceType", "MediaType", "SerialNumber", "Status", "PNPDeviceID");
        var physical = PhysicalDisks();
        foreach (var storage in Walk(hardware).Where(item => item.HardwareType == HardwareType.Storage))
        {
            var sensors = storage.Sensors.Where(sensor => sensor.Value is float).ToList();
            var temp = Pick(sensors, SensorType.Temperature, "composite")
                ?? sensors.FirstOrDefault(sensor =>
                    sensor.SensorType == SensorType.Temperature
                    && sensor.Value is float
                    && !sensor.Name.Contains("warning", StringComparison.OrdinalIgnoreCase)
                    && !sensor.Name.Contains("critical", StringComparison.OrdinalIgnoreCase))?.Value;
            var totalGb = Pick(sensors, SensorType.Data, "total space", "total");
            var match = BestDisk(wmi, storage.Name, totalGb);
            var phys = MatchPhysical(physical, storage.Name, First(match, "SerialNumber"));
            var iface = StorageInterface(match, phys, storage.Name);
            var media = StorageMedia(match, phys, storage.Name);
            var groups = new List<object>
            {
                Group("Drive",
                    Row("Model", storage.Name),
                    Row("Size", totalGb is > 10 ? totalGb.Value.ToString("0.0", CultureInfo.InvariantCulture) + " GB" : Gb(Bytes(First(match, "Size")))),
                    Row("Interface", iface),
                    Row("Media", media),
                    Row("Serial", First(match, "SerialNumber") ?? First(phys, "SerialNumber")),
                    Row("Health", DiskHealth(First(phys, "HealthStatus") ?? First(match, "Status"))),
                    Row("Temperature", Celsius(temp))),
            };
            var warnTemp = PickNamed(sensors, SensorType.Temperature, "warning temperature");
            var critTemp = PickNamed(sensors, SensorType.Temperature, "critical temperature");
            var spareLimit = PickNamed(sensors, SensorType.Level, "available spare threshold")
                ?? PickNamed(sensors, SensorType.Load, "available spare threshold");
            var smart = sensors
                .Where(sensor => sensor.SensorType is not SensorType.Throughput && IsSmartAttribute(sensor.Name))
                .Select(sensor => SmartRow(sensor, warnTemp, critTemp, spareLimit))
                .ToArray();
            if (smart.Length > 0)
                groups.Add(new { title = "S.M.A.R.T.", rows = smart });
            disks.Add(new
            {
                name = storage.Name,
                summary = Join(" · ", Celsius(temp), iface, media, DiskHealth(First(phys, "HealthStatus") ?? First(match, "Status")), totalGb is > 10 ? totalGb.Value.ToString("0.0", CultureInfo.InvariantCulture) + " GB" : Gb(Bytes(First(match, "Size")))),
                groups,
            });
        }

        if (disks.Count > 0)
            return disks;
        foreach (var row in wmi)
        {
            var phys = MatchPhysical(physical, First(row, "Model"), First(row, "SerialNumber"));
            var iface = StorageInterface(row, phys, First(row, "Model"));
            disks.Add(new
            {
                name = First(row, "Model") ?? "Disk",
                summary = Join(" · ", First(row, "Status"), iface, Gb(Bytes(First(row, "Size")))),
                groups = new List<object>
                {
                    Group("Drive",
                        Row("Model", First(row, "Model")),
                        Row("Size", Gb(Bytes(First(row, "Size")))),
                        Row("Interface", iface),
                        Row("Media", StorageMedia(row, phys, First(row, "Model"))),
                        Row("Serial", First(row, "SerialNumber")),
                        Row("Status", First(row, "Status"))),
                },
            });
        }

        return disks;
    }

    private static IEnumerable<IHardware> Walk(IEnumerable<IHardware> hardware)
    {
        foreach (var item in hardware)
        {
            yield return item;
            foreach (var child in Walk(item.SubHardware))
                yield return child;
        }
    }

    private static List<Dictionary<string, string>> PhysicalDisks()
    {
        try
        {
            return WmiRowsNs(@"root\Microsoft\Windows\Storage", "MSFT_PhysicalDisk",
                "FriendlyName", "SerialNumber", "BusType", "MediaType", "HealthStatus", "SpindleSpeed", "Size", "UniqueId");
        }
        catch
        {
            return [];
        }
    }

    private static Dictionary<string, string>? BestDisk(List<Dictionary<string, string>> disks, string? name, double? totalGb)
    {
        var named = disks.Where(row => NamesOverlap(First(row, "Model"), name)).ToList();
        if (named.Count == 1)
            return named[0];
        if (named.Count > 1 && totalGb is > 10)
        {
            return named
                .Select(row => (row, gb: Bytes(First(row, "Size")) / 1024d / 1024d / 1024d))
                .Where(item => item.gb > 0)
                .OrderBy(item => Math.Abs(item.gb - totalGb.Value))
                .Select(item => item.row)
                .FirstOrDefault() ?? named[0];
        }

        return named.FirstOrDefault();
    }

    private static Dictionary<string, string>? MatchPhysical(List<Dictionary<string, string>> disks, string? name, string? serial)
    {
        var want = NormId(serial);
        if (!string.IsNullOrWhiteSpace(want))
        {
            var exact = disks.FirstOrDefault(row =>
                NormId(First(row, "SerialNumber")) == want
                || NormId(First(row, "UniqueId")).Contains(want, StringComparison.Ordinal));
            if (exact is not null)
                return exact;
        }

        return disks.FirstOrDefault(row => NamesOverlap(First(row, "FriendlyName"), name));
    }

    private static string StorageInterface(Dictionary<string, string>? wmi, Dictionary<string, string>? phys, string? name)
    {
        var bus = First(phys, "BusType");
        var mapped = bus switch
        {
            "17" => "NVMe",
            "11" => "SATA",
            "10" => "SAS",
            "8" => "RAID",
            "7" => "USB",
            "3" => "ATA",
            "1" => "SCSI",
            _ => "",
        };
        if (mapped is "NVMe" or "SATA" or "SAS" or "RAID" or "USB")
            return mapped;
        var blob = Join(" ", First(wmi, "PNPDeviceID"), First(wmi, "InterfaceType"), name, First(phys, "FriendlyName"));
        if (blob.Contains("NVME", StringComparison.OrdinalIgnoreCase) || blob.Contains("VEN_NVME", StringComparison.OrdinalIgnoreCase)
            || blob.Contains("NVM EXPRESS", StringComparison.OrdinalIgnoreCase))
            return "NVMe";
        if (blob.Contains("USBSTOR", StringComparison.OrdinalIgnoreCase))
            return "USB";
        if (blob.Contains("RAID", StringComparison.OrdinalIgnoreCase))
            return "RAID";
        if (blob.Contains("SATA", StringComparison.OrdinalIgnoreCase) || blob.Contains(@"ATA\", StringComparison.OrdinalIgnoreCase))
            return "SATA";
        var reported = First(wmi, "InterfaceType");
        if (reported is "IDE" or "ATA")
            return "SATA";
        if (reported is "SCSI" && StorageMedia(wmi, phys, name).Contains("SSD", StringComparison.OrdinalIgnoreCase))
            return "NVMe";
        if (!string.IsNullOrWhiteSpace(mapped))
            return mapped;
        return reported ?? "";
    }

    private static string StorageMedia(Dictionary<string, string>? wmi, Dictionary<string, string>? phys, string? name = null)
    {
        var media = First(phys, "MediaType");
        if (media == "4" || First(phys, "SpindleSpeed") == "0")
            return "SSD";
        if (media == "3" && First(phys, "SpindleSpeed") is { } rpm && rpm is not "0")
            return "HDD";
        var blob = Join(" ", First(wmi, "MediaType"), First(wmi, "Model"), name, First(phys, "FriendlyName"));
        if (blob.Contains("SSD", StringComparison.OrdinalIgnoreCase) || blob.Contains("NVME", StringComparison.OrdinalIgnoreCase)
            || blob.Contains("solid", StringComparison.OrdinalIgnoreCase))
            return "SSD";
        if (blob.Contains("HDD", StringComparison.OrdinalIgnoreCase) || blob.Contains("RPM", StringComparison.OrdinalIgnoreCase))
            return "HDD";
        var text = First(wmi, "MediaType") ?? "";
        return text.Contains("Fixed hard", StringComparison.OrdinalIgnoreCase) ? "" : text;
    }

    private static bool IsSmartAttribute(string name)
    {
        var text = name.ToLowerInvariant();
        if (text.Contains("activity", StringComparison.Ordinal) || text.Contains("used space", StringComparison.Ordinal)
            || text.Contains("free space", StringComparison.Ordinal) || text.Contains("total space", StringComparison.Ordinal)
            || text.Contains("warning temperature", StringComparison.Ordinal) || text.Contains("critical temperature", StringComparison.Ordinal)
            || text.Contains("threshold", StringComparison.Ordinal))
            return false;
        return true;
    }

    private static object[] SmartRow(ISensor sensor, double? warnTemp, double? critTemp, double? spareLimit)
    {
        var value = sensor.Value is float current ? current : 0;
        var min = sensor.Min;
        var max = sensor.Max;
        var (critical, flag) = SmartFlag(sensor.Name, sensor.SensorType, value, warnTemp, critTemp, spareLimit);
        return [sensor.Name, FormatSensor(sensor), FormatBound(sensor.SensorType, sensor.Name, min), FormatBound(sensor.SensorType, sensor.Name, max), critical, flag];
    }

    private static (string Critical, string Flag) SmartFlag(string name, SensorType type, double value, double? warnTemp, double? critTemp, double? spareLimit)
    {
        var text = name.ToLowerInvariant();
        if (text.Contains("warning temperature", StringComparison.Ordinal) || text.Contains("critical temperature", StringComparison.Ordinal)
            || text.Contains("available spare threshold", StringComparison.Ordinal))
            return ("", "");

        if (text.Contains("critical warning", StringComparison.Ordinal))
            return value > 0 ? ("0", "crit") : ("0", "");

        if (type == SensorType.Temperature || text.Contains("temperature", StringComparison.Ordinal))
        {
            var warn = warnTemp is > 40 and < 120 ? warnTemp.Value : 70;
            var crit = critTemp is > 40 and < 130 ? critTemp.Value : 80;
            if (value >= crit)
                return (crit.ToString("0", CultureInfo.InvariantCulture) + " °C", "crit");
            if (value >= warn)
                return (warn.ToString("0", CultureInfo.InvariantCulture) + " °C", "warn");
            return (crit.ToString("0", CultureInfo.InvariantCulture) + " °C", "");
        }

        if (text == "life" || text.Contains("remaining", StringComparison.Ordinal) && text.Contains("life", StringComparison.Ordinal)
            || text.Contains("percentage remaining", StringComparison.Ordinal))
        {
            if (value <= 10)
                return ("10 %", "crit");
            if (value <= 20)
                return ("20 %", "warn");
            return ("10 %", "");
        }

        if (text.Contains("available spare", StringComparison.Ordinal))
        {
            var limit = spareLimit is > 0 and < 50 ? spareLimit.Value : 10;
            if (value <= limit)
                return (limit.ToString("0", CultureInfo.InvariantCulture) + " %", "crit");
            if (value <= limit + 10)
                return (limit.ToString("0", CultureInfo.InvariantCulture) + " %", "warn");
            return (limit.ToString("0", CultureInfo.InvariantCulture) + " %", "");
        }

        if (text.Contains("percentage used", StringComparison.Ordinal) || text.Contains("wear", StringComparison.Ordinal) && !text.Contains("remaining", StringComparison.Ordinal))
        {
            if (value >= 90)
                return ("90 %", "crit");
            if (value >= 80)
                return ("80 %", "warn");
            return ("90 %", "");
        }

        if (text.Contains("reallocated", StringComparison.Ordinal) || text.Contains("retired", StringComparison.Ordinal)
            || text.Contains("pending", StringComparison.Ordinal) || text.Contains("uncorrect", StringComparison.Ordinal)
            || text.Contains("media error", StringComparison.Ordinal) || text.Contains("crc", StringComparison.Ordinal)
            || text.Contains("used reserved", StringComparison.Ordinal))
        {
            if (value >= 10)
                return ("0", "crit");
            if (value > 0)
                return ("0", "warn");
            return ("0", "");
        }

        return ("", "");
    }

    private static string FormatBound(SensorType type, string name, float? bound)
    {
        if (bound is not float value)
            return "";
        return FormatValue(type, name, value);
    }

    private static string DiskHealth(string? value) => value switch
    {
        "0" or "Healthy" => "Healthy",
        "1" or "Warning" => "Warning",
        "2" or "Unhealthy" => "Unhealthy",
        "3" or "Unknown" => "Unknown",
        _ => value ?? "",
    };

    private static string Ecc(string? value) => value switch
    {
        "5" => "Single-bit ECC",
        "6" => "Multi-bit ECC",
        "4" => "CRC",
        "3" => "None",
        _ => value ?? "",
    };

    private static string ChassisName()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT ChassisTypes FROM Win32_SystemEnclosure");
            foreach (var raw in searcher.Get())
            {
                if (raw["ChassisTypes"] is not Array types)
                    continue;
                foreach (var item in types)
                {
                    var name = Convert.ToInt32(item, CultureInfo.InvariantCulture) switch
                    {
                        3 => "Desktop",
                        4 => "Low-profile desktop",
                        6 => "Mini tower",
                        7 => "Tower",
                        8 => "Portable",
                        9 => "Laptop",
                        10 => "Notebook",
                        13 => "All-in-one",
                        30 => "Tablet",
                        31 => "Convertible",
                        32 => "Detachable",
                        35 => "Mini PC",
                        36 => "Stick PC",
                        _ => "",
                    };
                    if (!string.IsNullOrWhiteSpace(name))
                        return name;
                }
            }
        }
        catch
        {
        }

        return "";
    }

    private static string PageFile()
    {
        var rows = WmiRows("Win32_PageFileUsage", "Name", "AllocatedBaseSize", "CurrentUsage");
        if (rows.Count == 0)
            return "";
        var allocated = rows.Sum(row => Number(row, "AllocatedBaseSize") ?? 0);
        var used = rows.Sum(row => Number(row, "CurrentUsage") ?? 0);
        if (allocated <= 0)
            return "";
        return used.ToString("0", CultureInfo.InvariantCulture) + " / " + allocated.ToString("0", CultureInfo.InvariantCulture) + " MB";
    }

    private static string NormId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : new string(value.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    private static string TpmStatus()
    {
        try
        {
            var tpm = WmiRowsNs(@"root\CIMV2\Security\MicrosoftTpm", "Win32_Tpm", "SpecVersion", "IsEnabled_InitialValue", "IsActivated_InitialValue")
                .FirstOrDefault();
            if (tpm is null)
                return "";
            var spec = First(tpm, "SpecVersion")?.Split(',')[0]?.Trim();
            return Join(" · ",
                spec,
                First(tpm, "IsEnabled_InitialValue") is "True" or "true" ? "enabled" : "disabled",
                First(tpm, "IsActivated_InitialValue") is "True" or "true" ? "activated" : "");
        }
        catch
        {
            return "";
        }
    }

    private static string Uptime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 14)
            return "";
        if (!DateTime.TryParseExact(raw[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var boot))
            return "";
        var span = DateTime.Now - boot;
        if (span.TotalMinutes < 1)
            return "just now";
        if (span.TotalHours < 24)
            return ((int)span.TotalHours) + "h " + span.Minutes + "m";
        return ((int)span.TotalDays) + "d " + span.Hours + "h";
    }

    private static string NicSpeed(string? bits)
    {
        if (string.IsNullOrWhiteSpace(bits) || !double.TryParse(bits, CultureInfo.InvariantCulture, out var value) || value <= 0)
            return "";
        if (value >= 1_000_000_000)
            return (value / 1_000_000_000).ToString("0", CultureInfo.InvariantCulture) + " Gbps";
        if (value >= 1_000_000)
            return (value / 1_000_000).ToString("0", CultureInfo.InvariantCulture) + " Mbps";
        return value.ToString("0", CultureInfo.InvariantCulture) + " bps";
    }

    private static Dictionary<string, string>? WmiFirst(string cls, params string[] fields) =>
        WmiRows(cls, fields).FirstOrDefault();

    private static List<Dictionary<string, string>> WmiRowsNs(string ns, string cls, params string[] fields)
    {
        var rows = new List<Dictionary<string, string>>();
        try
        {
            using var searcher = new ManagementObjectSearcher(ns, "SELECT * FROM " + cls);
            foreach (var raw in searcher.Get())
            {
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in fields)
                {
                    try
                    {
                        var value = raw[field];
                        if (value is not null)
                            row[field] = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? "";
                    }
                    catch
                    {
                    }
                }

                if (row.Count > 0)
                    rows.Add(row);
            }
        }
        catch
        {
        }

        return rows;
    }

    private static List<Dictionary<string, string>> WmiRows(string cls, params string[] fields)
    {
        var rows = new List<Dictionary<string, string>>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT * FROM " + cls);
            foreach (var raw in searcher.Get())
            {
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in fields)
                {
                    try
                    {
                        var value = raw[field];
                        if (value is not null)
                            row[field] = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? "";
                    }
                    catch
                    {
                    }
                }

                if (row.Count > 0)
                    rows.Add(row);
            }
        }
        catch
        {
        }

        return rows;
    }

    private static object Group(string title, params object[] rows) =>
        new { title, rows = rows.Where(row => row is object[] pair && pair[1] is string text && !string.IsNullOrWhiteSpace(text)).ToArray() };

    private static object[] Row(string label, string? value) => [label, value ?? ""];

    private static string? First(Dictionary<string, string>? row, string key) =>
        row is not null && row.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static double? Number(Dictionary<string, string>? row, string key) =>
        First(row, key) is { } text && double.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static double? PickNamed(IEnumerable<ISensor> sensors, SensorType type, params string[] names)
    {
        foreach (var name in names)
        {
            var match = sensors.FirstOrDefault(sensor =>
                sensor.SensorType == type
                && sensor.Value is float
                && sensor.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (match?.Value is float value)
                return value;
        }

        return null;
    }

    private static double? Pick(IEnumerable<ISensor> sensors, SensorType type, params string[] names)
    {
        foreach (var name in names)
        {
            var match = sensors.FirstOrDefault(sensor =>
                sensor.SensorType == type
                && sensor.Value is float
                && sensor.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (match?.Value is float value)
                return value;
        }

        var any = sensors.FirstOrDefault(sensor => sensor.SensorType == type && sensor.Value is float);
        return any?.Value;
    }

    private static double? Max(IEnumerable<ISensor> sensors, SensorType type, string name) =>
        sensors.Where(sensor => sensor.SensorType == type && sensor.Value is float && sensor.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(sensor => (double)sensor.Value!.Value)
            .DefaultIfEmpty()
            .Max() is double value and > 0
            ? value
            : null;

    private static string Celsius(double? value) => value is null ? "" : value.Value.ToString("0.0", CultureInfo.InvariantCulture) + " °C";
    private static string Mhz(double? value) => value is null or 0 ? "" : value.Value.ToString("0", CultureInfo.InvariantCulture) + " MHz";
    private static string Mt(double? value) => value is null or 0 ? "" : value.Value.ToString("0", CultureInfo.InvariantCulture) + " MT/s";
    private static string Watts(double? value) => value is null ? "" : value.Value.ToString("0.0", CultureInfo.InvariantCulture) + " W";
    private static string Volts(double? value) => value is null ? "" : value.Value.ToString("0.000", CultureInfo.InvariantCulture) + " V";

    private static IEnumerable<ISensor> AllSensors(IList<IHardware> hardware) =>
        Walk(hardware).SelectMany(item => item.Sensors.Where(sensor => sensor.Value is float));

    private static double? ShownTemp(double? value) => value is >= 0.1 and <= 125 ? value : null;

    private static IEnumerable<ISensor> CpuSensors(IEnumerable<IHardware> hardware) =>
        Walk(hardware).Where(item => Hosts(item, HardwareType.Cpu)).SelectMany(item => item.Sensors.Where(sensor => sensor.Value is float));

    private static object[] TemperatureRows(IEnumerable<ISensor> sensors) =>
        sensors.Where(sensor => sensor.SensorType == SensorType.Temperature && ShownTemp(sensor.Value) is not null)
            .Select(sensor => Row(sensor.Name, Celsius(sensor.Value)))
            .ToArray();

    private static bool IsBoardHost(IHardware item)
    {
        if (item.HardwareType == HardwareType.Cpu || Hosts(item, HardwareType.Cpu))
            return false;
        if (item.HardwareType is HardwareType.SuperIO or HardwareType.EmbeddedController)
            return true;
        return Hosts(item, HardwareType.Motherboard);
    }

    private static bool Hosts(IHardware item, HardwareType type)
    {
        for (var cursor = item; cursor is not null; cursor = cursor.Parent)
        {
            if (cursor.HardwareType == type)
                return true;
        }

        return false;
    }

    private static string BoardSensorLabel(IHardware item, ISensor sensor) =>
        item.HardwareType == HardwareType.Motherboard ? sensor.Name : item.Name + " · " + sensor.Name;

    private static string Microcode()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("Update Revision") is byte[] bytes && bytes.Length >= 4)
            {
                var start = bytes.Length >= 8 ? 4 : 0;
                return "0x" + BitConverter.ToUInt32(bytes, start).ToString("X8");
            }
        }
        catch
        {
        }

        return "";
    }

    private static string CpuIdentifier()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("Identifier") is string identifier && !string.IsNullOrWhiteSpace(identifier))
                return identifier.Trim();
        }
        catch
        {
        }

        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
    }

    private static double? SaneVoltage(double? value)
    {
        if (value is null or <= 0)
            return null;
        var volts = value.Value;
        if (volts > 3 && volts < 3000)
            volts /= 1000d;
        return volts is > 0.4 and < 2.5 ? volts : null;
    }
    private static string Percent(double? value) => value is null ? "" : value.Value.ToString("0.0", CultureInfo.InvariantCulture) + " %";
    private static string Width(string? bits) => string.IsNullOrWhiteSpace(bits) ? "" : bits + " bit";

    private static string Kb(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !double.TryParse(text, CultureInfo.InvariantCulture, out var kb) || kb <= 0)
            return "";
        return kb >= 1024 ? (kb / 1024).ToString("0", CultureInfo.InvariantCulture) + " MB" : kb.ToString("0", CultureInfo.InvariantCulture) + " KB";
    }

    private static double Bytes(string? text) =>
        string.IsNullOrWhiteSpace(text) || !double.TryParse(text, CultureInfo.InvariantCulture, out var value) ? 0 : value;

    private static string Gb(double bytes) =>
        bytes <= 0 ? "" : (bytes / 1024d / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    private static string Join(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(part => !string.IsNullOrWhiteSpace(part)));

    private static string YesNo(string? value) =>
        value is "True" or "true" or "1" ? "Yes" : value is "False" or "false" or "0" ? "No" : value ?? "";

    private static string ArchitectureName(string? value) => value switch
    {
        "0" => "x86",
        "9" => "x64",
        "12" => "ARM64",
        _ => value ?? "",
    };

    private static string MemoryType(string? value) => value switch
    {
        "20" => "DDR",
        "21" => "DDR2",
        "24" => "DDR3",
        "26" => "DDR4",
        "34" => "DDR5",
        _ => string.IsNullOrWhiteSpace(value) ? "" : "Type " + value,
    };

    private static string FormFactor(string? value) => value switch
    {
        "8" => "DIMM",
        "12" => "SODIMM",
        _ => value ?? "",
    };

    private static string MemoryProfile(string type, double configured, double rated)
    {
        if (configured <= 0)
            return "";
        var overclocked = rated > 0 && configured > rated + 50
            || type.Contains("DDR5", StringComparison.OrdinalIgnoreCase) && configured > 4800
            || type.Contains("DDR4", StringComparison.OrdinalIgnoreCase) && configured > 3200;
        if (!overclocked)
            return "JEDEC";
        var cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
        return cpu.Contains("AMD", StringComparison.OrdinalIgnoreCase) || cpu.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase)
            ? "EXPO"
            : "XMP";
    }

    private static string BiosDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 8)
            return raw ?? "";
        return DateTime.TryParseExact(raw[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : raw;
    }

    private static string FirmwareType()
    {
        try
        {
            return GetFirmwareType(out var type) && type == 2 ? "UEFI" : "Legacy BIOS";
        }
        catch
        {
            return "";
        }
    }

    private static string SecureBoot()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            var value = key?.GetValue("UEFISecureBootEnabled");
            return value is int number ? number == 1 ? "Enabled" : "Disabled" : "";
        }
        catch
        {
            return "";
        }
    }

    private static string FormatSensor(ISensor sensor) =>
        sensor.Value is float value ? FormatValue(sensor.SensorType, sensor.Name, value) : "";

    private static string FormatValue(SensorType type, string name, float value)
    {
        var text = name.ToLowerInvariant();
        if (text.Contains("count", StringComparison.Ordinal) || text.Contains("hour", StringComparison.Ordinal))
            return value.ToString("0", CultureInfo.InvariantCulture);
        return type switch
        {
            SensorType.Temperature => Celsius(value),
            SensorType.Clock => Mhz(value),
            SensorType.Load or SensorType.Level or SensorType.Control => Percent(value),
            SensorType.Power => Watts(value),
            SensorType.Voltage => Volts(value),
            SensorType.Data => value.ToString("0.0", CultureInfo.InvariantCulture),
            SensorType.SmallData => value.ToString("0.000", CultureInfo.InvariantCulture),
            SensorType.Factor => value.ToString("0.00", CultureInfo.InvariantCulture) + "x",
            SensorType.Throughput => value.ToString("0.0", CultureInfo.InvariantCulture),
            _ => value.ToString("0.###", CultureInfo.InvariantCulture),
        };
    }

    private static string FeatureList()
    {
        var names = new List<string>();
        Add(names, 6, "SSE");
        Add(names, 10, "SSE2");
        Add(names, 13, "SSE3");
        Add(names, 36, "SSE4.1");
        Add(names, 37, "SSE4.2");
        Add(names, 39, "AVX");
        Add(names, 40, "AVX2");
        var cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
        if (!cpu.Contains("AMD", StringComparison.OrdinalIgnoreCase))
            Add(names, 41, "AVX-512");
        Add(names, 3, "MMX");
        Add(names, 12, "NX");
        Add(names, 17, "XSAVE");
        Add(names, 28, "RDRAND");
        return string.Join(", ", names);
    }

    private static void Add(List<string> names, int feature, string label)
    {
        try
        {
            if (IsProcessorFeaturePresent(feature))
                names.Add(label);
        }
        catch
        {
        }
    }

    private static bool NamesOverlap(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        if (left.Contains(right, StringComparison.OrdinalIgnoreCase) || right.Contains(left, StringComparison.OrdinalIgnoreCase))
            return true;
        var leftTokens = Tokens(left);
        var rightTokens = Tokens(right);
        if (leftTokens.Count == 0 || rightTokens.Count == 0)
            return false;
        return leftTokens.Intersect(rightTokens, StringComparer.OrdinalIgnoreCase).Count() >= Math.Min(2, Math.Min(leftTokens.Count, rightTokens.Count));
    }

    private static readonly HashSet<string> NameNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "SSD", "HDD", "NVME", "SATA", "SCSI", "IDE", "DISK", "DRIVE", "WITH", "THE", "AND", "FOR",
        "SAMSUNG", "SOLID", "STATE", "HEATSINK",
    };

    private static List<string> Tokens(string text) =>
        text.Split([' ', '_', '-', '.', '/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length >= 3 && !NameNoise.Contains(token))
            .ToList();

    private static int TempScore(string name)
    {
        var text = name.ToLowerInvariant();
        if (text.Contains("package", StringComparison.Ordinal))
            return 100;
        if (text.Contains("tctl", StringComparison.Ordinal))
            return 90;
        if (text.Contains("tdie", StringComparison.Ordinal))
            return 80;
        if (text.Contains("core max", StringComparison.Ordinal))
            return 70;
        if (text.Contains("core", StringComparison.Ordinal))
            return 40;
        return 0;
    }

    [DllImport("kernel32.dll")]
    private static extern bool IsProcessorFeaturePresent(int processorFeature);

    [DllImport("kernel32.dll")]
    private static extern bool GetFirmwareType(out int firmwareType);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiOpenDeviceInfo(IntPtr deviceInfo, string instanceId, IntPtr hwnd, uint flags, ref SpDevinfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceProperty(IntPtr deviceInfo, ref SpDevinfoData deviceInfoData, ref DevPropKey key, out int propertyType, byte[] buffer, int bufferSize, out int required, int flags);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid Fmtid;
        public uint Pid;
    }
}

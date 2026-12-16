using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace W1sleyEdition;

public sealed class SystemMonitorService
{
    private ulong _previousIdle;
    private ulong _previousKernel;
    private ulong _previousUser;
    private DateTime _lastGpuQuery = DateTime.MinValue;
    private DateTime _lastCpuTemperatureQuery = DateTime.MinValue;
    private GpuData _gpu = new("Algılanmadı", null, null, null, null, null, null, null);
    private CpuTemperatureData _cpuTemperature = new(null, "CPU sıcaklık sensörü Windows'a sunulmuyor");

    public async Task<SystemSnapshot> CaptureAsync()
    {
        var cpu = ReadCpuUsage();
        var memory = ReadMemory();
        var mhzTask = Task.Run(ReadCpuMhz);
        if (DateTime.UtcNow - _lastCpuTemperatureQuery > TimeSpan.FromSeconds(5))
        {
            _lastCpuTemperatureQuery = DateTime.UtcNow;
            _cpuTemperature = await Task.Run(ReadCpuTemperature);
        }
        if (DateTime.UtcNow - _lastGpuQuery > TimeSpan.FromSeconds(5))
        {
            _lastGpuQuery = DateTime.UtcNow;
            _gpu = await ReadNvidiaGpuAsync();
        }
        var mhz = await mhzTask;

        return new SystemSnapshot
        {
            CpuPercent = cpu,
            CpuMhz = mhz,
            CpuTemperature = _cpuTemperature.Value,
            CpuTemperatureSource = _cpuTemperature.Source,
            MemoryPercent = memory.Percent,
            UsedMemoryMb = memory.UsedMb,
            TotalMemoryMb = memory.TotalMb,
            AvailableMemoryMb = memory.AvailableMb,
            GpuName = _gpu.Name,
            GpuPercent = _gpu.Usage,
            GpuTemperature = _gpu.Temp,
            GpuMemoryUsedMb = _gpu.Used,
            GpuMemoryTotalMb = _gpu.Total,
            GpuCoreClockMhz = _gpu.CoreClock,
            GpuMemoryClockMhz = _gpu.MemoryClock,
            GpuPowerWatts = _gpu.PowerWatts
        };
    }

    public static (double Percent, long UsedMb, long TotalMb, long AvailableMb) ReadMemory()
    {
        var status = new MemoryStatusEx();
        if (!GlobalMemoryStatusEx(status)) return (0, 0, 0, 0);
        var total = (long)(status.TotalPhys / 1024 / 1024);
        var available = (long)(status.AvailPhys / 1024 / 1024);
        return (status.MemoryLoad, total - available, total, available);
    }

    private double ReadCpuUsage()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        var idleValue = idle.ToUInt64();
        var kernelValue = kernel.ToUInt64();
        var userValue = user.ToUInt64();
        if (_previousKernel == 0)
        {
            _previousIdle = idleValue;
            _previousKernel = kernelValue;
            _previousUser = userValue;
            return 0;
        }

        var idleDelta = idleValue - _previousIdle;
        var kernelDelta = kernelValue - _previousKernel;
        var userDelta = userValue - _previousUser;
        var total = kernelDelta + userDelta;
        _previousIdle = idleValue;
        _previousKernel = kernelValue;
        _previousUser = userValue;
        return total == 0 ? 0 : Math.Clamp((1d - idleDelta / (double)total) * 100d, 0, 100);
    }

    private static int ReadCpuMhz()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\cimv2",
                "SELECT ProcessorFrequency, PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'");
            using var results = searcher.Get();
            var sample = results.Cast<ManagementObject>().FirstOrDefault();
            if (sample is not null)
            {
                var baseMhz = Convert.ToDouble(sample["ProcessorFrequency"] ?? 0);
                var performancePercent = Convert.ToDouble(sample["PercentProcessorPerformance"] ?? 0);
                var estimatedMhz = baseMhz * performancePercent / 100d;
                if (estimatedMhz is >= 400 and <= 5000) return (int)Math.Round(estimatedMhz);
            }
        }
        catch { }

        return ReadCpuMhzFromPowerInformation();
    }

    private static int ReadCpuMhzFromPowerInformation()
    {
        var count = Environment.ProcessorCount;
        var size = Marshal.SizeOf<ProcessorPowerInformation>();
        var buffer = Marshal.AllocHGlobal(size * count);
        try
        {
            var status = CallNtPowerInformation(11, IntPtr.Zero, 0, buffer, (uint)(size * count));
            if (status != 0) return 0;
            var maximum = 0u;
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<ProcessorPowerInformation>(buffer + index * size);
                maximum = Math.Max(maximum, item.CurrentMhz);
            }
            return (int)maximum;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static CpuTemperatureData ReadCpuTemperature()
    {
        // Prefer real CPU package/core sensors exposed by an already-installed
        // hardware monitor. This reads its WMI data only; it does not install a driver.
        foreach (var namespacePath in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
        {
            var fromProvider = ReadHardwareMonitorCpuTemperature(namespacePath);
            if (fromProvider.Value is not null) return fromProvider;
        }

        // Some systems expose a processor probe through the Windows thermal WMI classes.
        var fromProbe = ReadCpuProbeTemperature();
        return fromProbe.Value is not null
            ? fromProbe
            : new(null, "CPU sensörü Windows'a sunulmuyor");
    }

    private static CpuTemperatureData ReadHardwareMonitorCpuTemperature(string namespacePath)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                namespacePath,
                "SELECT Name, Value FROM Sensor WHERE SensorType='Temperature'");
            using var results = searcher.Get();
            var sensors = new List<(string Name, double Value)>();
            foreach (ManagementObject sensor in results)
            {
                using (sensor)
                {
                    var name = Convert.ToString(sensor["Name"]) ?? "";
                    var rawValue = sensor["Value"];
                    if (rawValue is null or DBNull || !IsCpuTemperatureSensor(name)) continue;
                    var value = Convert.ToDouble(rawValue);
                    if (value is >= 1 and <= 125) sensors.Add((name, value));
                }
            }

            if (sensors.Count == 0) return new(null, "Sensör sağlayıcısı CPU sıcaklığı bildirmiyor");

            var packageSensor = sensors.FirstOrDefault(sensor =>
                sensor.Name.Contains("package", StringComparison.OrdinalIgnoreCase) ||
                sensor.Name.Contains("tctl", StringComparison.OrdinalIgnoreCase) ||
                sensor.Name.Contains("tdie", StringComparison.OrdinalIgnoreCase));
            var selected = packageSensor.Name is not null ? packageSensor : sensors.MaxBy(sensor => sensor.Value);
            var source = namespacePath.EndsWith("LibreHardwareMonitor", StringComparison.OrdinalIgnoreCase)
                ? "LibreHardwareMonitor • " + selected.Name
                : "Open Hardware Monitor • " + selected.Name;
            return new(selected.Value, source);
        }
        catch
        {
            return new(null, "Sensör sağlayıcısı bulunamadı");
        }
    }

    private static CpuTemperatureData ReadCpuProbeTemperature()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\cimv2",
                "SELECT Name, Description, CurrentReading FROM Win32_TemperatureProbe WHERE CurrentReading IS NOT NULL");
            using var results = searcher.Get();
            foreach (ManagementObject probe in results)
            {
                using (probe)
                {
                    var name = $"{Convert.ToString(probe["Name"])} {Convert.ToString(probe["Description"])}";
                    if (!IsCpuTemperatureSensor(name) || probe["CurrentReading"] is null or DBNull) continue;

                    var rawValue = Convert.ToDouble(probe["CurrentReading"]);
                    var celsius = rawValue > 200 ? rawValue / 10d - 273.15d : rawValue;
                    if (celsius is >= 1 and <= 125) return new(celsius, "Windows işlemci sıcaklık probu");
                }
            }
        }
        catch { }

        return new(null, "Windows işlemci sıcaklık probu bulunamadı");
    }

    private static bool IsCpuTemperatureSensor(string name)
    {
        if (name.Contains("gpu", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("graphics", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("video", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("vram", StringComparison.OrdinalIgnoreCase)) return false;

        return name.Contains("cpu", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("processor", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("core", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("package", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("tctl", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("tdie", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<GpuData> ReadNvidiaGpuAsync()
    {
        try
        {
            var result = await ProcessRunner.RunAsync("nvidia-smi.exe", "--query-gpu=name,utilization.gpu,temperature.gpu,memory.used,memory.total,clocks.current.graphics,clocks.current.memory,power.draw --format=csv,noheader,nounits");
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output)) return new("Algılanmadı", null, null, null, null, null, null, null);
            var values = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Split(',').Select(value => value.Trim()).ToArray();
            return values.Length >= 8
                ? new(values[0], ParseInt(values[1]), ParseTemperature(values[2]), ParseLong(values[3]), ParseLong(values[4]), ParseInt(values[5]), ParseInt(values[6]), ParseDouble(values[7]))
                : new(values[0], null, null, null, null, null, null, null);
        }
        catch { return new("Algılanmadı", null, null, null, null, null, null, null); }
    }

    private static int? ParseInt(string value) => int.TryParse(value, out var parsed) ? parsed : null;
    private static int? ParseTemperature(string value)
    {
        var temperature = ParseDouble(value);
        return temperature is >= -20 and <= 150 ? (int)Math.Round(temperature.Value) : null;
    }
    private static long? ParseLong(string value) => long.TryParse(value, out var parsed) ? parsed : null;
    private static double? ParseDouble(string value) => double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private sealed record GpuData(string Name, int? Usage, int? Temp, long? Used, long? Total, int? CoreClock, int? MemoryClock, double? PowerWatts);
    private sealed record CpuTemperatureData(double? Value, string Source);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MemoryStatusEx
    {
        public uint Length = (uint)Marshal.SizeOf<MemoryStatusEx>();
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx buffer);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferSize, IntPtr outputBuffer, uint outputBufferSize);
}

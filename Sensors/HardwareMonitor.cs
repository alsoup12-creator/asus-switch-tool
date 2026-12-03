using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace AsusMonitor.Sensors;

// A null value means the source could not supply a reliable value. In particular,
// battery flow is not wall power and component power must never be summed into it.
public sealed record SensorSnapshot
{
    public DateTimeOffset Timestamp { get; init; }
    public bool? IsOnAcPower { get; init; }
    public double? CpuPercent { get; init; }
    public double? CpuWatts { get; init; }
    public double? CpuTemperature { get; init; }
    public double? IntegratedGpuPercent { get; init; }
    public double? IntegratedGpuWatts { get; init; }
    public double? IntegratedGpuTemperature { get; init; }
    public double? DiscreteGpuPercent { get; init; }
    public double? DiscreteGpuWatts { get; init; }
    public double? DiscreteGpuTemperature { get; init; }
    // Framebuffer allocation including driver/firmware reservation, not NVML's memory-controller utilization.
    public double? VramUsedGb { get; init; }
    public double? VramTotalGb { get; init; }
    public double? VramPercent { get; init; }
    public double? MemoryUsedGb { get; init; }
    public double? MemoryTotalGb { get; init; }
    public double? MemoryPercent { get; init; }
    // Positive = battery charging, negative = discharging, null = unknown.
    public double? BatteryRateWatts { get; init; }
}

public sealed class HardwareMonitor : IDisposable
{
    private Computer? computer;
    private ulong? oldIdle, oldKernel, oldUser;
    private bool nvmlInitialized;
    private bool? gpuSourcesEnabled;
    private readonly GpuEngineMonitor gpuEngine = new();

    public void Start()
    {
        if (computer != null) return;
        ConfigureComputer(IsAcPower());
        gpuEngine.Start();
        SampleCpu(); // Establish the first CPU baseline.
    }

    public SensorSnapshot Read()
    {
        bool? ac = IsAcPower();
        if (gpuSourcesEnabled != (ac == true && PollDiscreteGpu)) ConfigureComputer(ac);
        if ((ac != true || !PollDiscreteGpu) && nvmlInitialized)
        {
            try { Native.nvmlShutdown(); } catch { }
            nvmlInitialized = false;
        }
        var cpu = SampleCpu();
        double? cpuW = null, cpuTemp = null, igpu = null, igpuW = null, igpuTemp = null;
        if (computer != null)
        {
            foreach (var hw in computer.Hardware)
            {
                // Avoid updating Nvidia (which may wake a suspended device).
                if (hw.HardwareType == HardwareType.GpuNvidia) continue;
                try
                {
                    hw.Update();
                    if (hw.HardwareType == HardwareType.Cpu)
                    {
                        var watts = Find(hw, SensorType.Power, "CPU Package", "Package");
                        var temp = Find(hw, SensorType.Temperature, "CPU Package", "CPU (Tctl/Tdie)", "Core (Tctl/Tdie)");
                        // A running CPU cannot have zero package power or temperature.
                        cpuW = watts > 0 ? watts : null;
                        cpuTemp = temp > 0 ? temp : null;
                    }
                    if (hw.HardwareType == HardwareType.GpuAmd)
                    {
                        igpu = Find(hw, SensorType.Load, "GPU Core", "GPU D3D 3D", "D3D 3D");
                        // Prefer a GPU-specific sensor; CPU/APU package power is not an iGPU reading.
                        var gpuWatts = Find(hw, SensorType.Power, "GPU Core", "GPU Power");
                        var gpuTemperature = Find(hw, SensorType.Temperature, "GPU Core");
                        igpuW = gpuWatts > 0 ? gpuWatts : null;
                        igpuTemp = gpuTemperature > 0 && gpuTemperature < 130 ? gpuTemperature : null;
                    }
                }
                catch { /* A failed source is unavailable, not zero. */ }
            }
        }
        igpu ??= gpuEngine.ReadIntegratedGpuPercent();
        double? dgpu = null, dgpuW = null, dgpuTemp = null, vramUsed = null, vramTotal = null;
        // Disabled entirely on DC. AC telemetry can still wake a runtime-idle dGPU;
        // caller may disable it with PollDiscreteGpu = false when that matters.
        if (ac == true && PollDiscreteGpu)
            (dgpu, dgpuW, dgpuTemp, vramUsed, vramTotal) = ReadNvml();

        var memory = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        bool hasMem = Native.GlobalMemoryStatusEx(ref memory);
        var battery = default(Native.SYSTEM_BATTERY_STATE);
        double? batteryW = null;
        if (Native.CallNtPowerInformation(5, IntPtr.Zero, 0, ref battery, Marshal.SizeOf<Native.SYSTEM_BATTERY_STATE>()) == 0 &&
            battery.BatteryPresent != 0 && battery.Rate != int.MinValue)
            batteryW = battery.Rate / 1000.0;
        const double gb = 1024.0 * 1024 * 1024;
        return new SensorSnapshot {
            Timestamp = DateTimeOffset.Now, IsOnAcPower = ac, CpuPercent = cpu, CpuWatts = cpuW, CpuTemperature = cpuTemp,
            IntegratedGpuPercent = igpu, IntegratedGpuWatts = igpuW, IntegratedGpuTemperature = igpuTemp,
            DiscreteGpuPercent = dgpu, DiscreteGpuWatts = dgpuW, DiscreteGpuTemperature = dgpuTemp,
            VramUsedGb = vramUsed, VramTotalGb = vramTotal,
            VramPercent = vramUsed.HasValue && vramTotal > 0 ? 100.0 * vramUsed.Value / vramTotal.Value : null,
            MemoryTotalGb = hasMem ? memory.ullTotalPhys / gb : null,
            MemoryUsedGb = hasMem ? (memory.ullTotalPhys - memory.ullAvailPhys) / gb : null,
            MemoryPercent = hasMem ? memory.dwMemoryLoad : null, BatteryRateWatts = batteryW
        };
    }

    public bool PollDiscreteGpu { get; set; } = true;

    private static bool? IsAcPower() => Native.GetSystemPowerStatus(out var p) ? p.ACLineStatus switch { 0 => false, 1 => true, _ => null } : null;

    private void ConfigureComputer(bool? ac)
    {
        computer?.Close();
        gpuSourcesEnabled = ac == true && PollDiscreteGpu;
        // GPU discovery may wake the discrete GPU; omit all LHM GPU sources on battery.
        computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = gpuSourcesEnabled.Value };
        try { computer.Open(); } catch { computer.Close(); computer = null; }
    }

    private static double? Find(IHardware hw, SensorType type, params string[] names)
    {
        foreach (string name in names)
            foreach (var s in hw.Sensors)
                if (s.SensorType == type && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && s.Value is float value && float.IsFinite(value))
                    return value;
        return null;
    }

    private double? SampleCpu()
    {
        if (!Native.GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) return null;
        double? result = null;
        if (oldIdle.HasValue && idle >= oldIdle && kernel >= oldKernel && user >= oldUser)
        {
            ulong dIdle = idle - oldIdle.Value, total = kernel - oldKernel!.Value + user - oldUser!.Value;
            if (total > 0 && dIdle <= total) result = 100.0 * (total - dIdle) / total;
        }
        oldIdle = idle; oldKernel = kernel; oldUser = user;
        return result;
    }

    private (double?, double?, double?, double?, double?) ReadNvml()
    {
        try
        {
            if (!nvmlInitialized) nvmlInitialized = Native.nvmlInit_v2() == 0;
            if (!nvmlInitialized || Native.nvmlDeviceGetHandleByIndex_v2(0, out var device) != 0) return (null, null, null, null, null);
            double? load = Native.nvmlDeviceGetUtilizationRates(device, out var utilization) == 0 ? utilization.Gpu : null;
            double? watts = Native.nvmlDeviceGetPowerUsage(device, out uint milliwatts) == 0 ? milliwatts / 1000.0 : null;
            double? temp = Native.nvmlDeviceGetTemperature(device, 0, out uint degrees) == 0 ? degrees : null;
            double? used = null, total = null;
            try
            {
                if (Native.nvmlDeviceGetMemoryInfo(device, out var memory) == 0 && memory.Total > 0 && memory.Used <= memory.Total)
                {
                    const double bytesPerGiB = 1024.0 * 1024 * 1024;
                    used = memory.Used / bytesPerGiB;
                    total = memory.Total / bytesPerGiB;
                }
            }
            catch (EntryPointNotFoundException) { /* Preserve other GPU readings. */ }
            return (load, watts, temp, used, total);
        }
        catch (DllNotFoundException) { return (null, null, null, null, null); }
        catch (EntryPointNotFoundException) { return (null, null, null, null, null); }
    }

    public void Dispose()
    {
        if (nvmlInitialized) { try { Native.nvmlShutdown(); } catch { } nvmlInitialized = false; }
        gpuEngine.Dispose();
        computer?.Close(); computer = null;
    }

    private static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
        [DllImport("powrprof.dll")] internal static extern uint CallNtPowerInformation(int level, IntPtr input, int inputSize, ref SYSTEM_BATTERY_STATE output, int outputSize);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int nvmlInit_v2();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int nvmlShutdown();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NVML_UTILIZATION utilization);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint power);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensor, out uint temp);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NVML_MEMORY memory);
        [StructLayout(LayoutKind.Sequential)] internal struct NVML_UTILIZATION { internal uint Gpu, Memory; }
        [StructLayout(LayoutKind.Sequential)] internal struct NVML_MEMORY { internal ulong Total, Free, Used; }
        [StructLayout(LayoutKind.Sequential)] internal struct SYSTEM_POWER_STATUS { internal byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; internal uint BatteryLifeTime, BatteryFullLifeTime; }
        [StructLayout(LayoutKind.Sequential)] internal struct MEMORYSTATUSEX { internal uint dwLength, dwMemoryLoad; internal ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
        [StructLayout(LayoutKind.Sequential)] internal struct SYSTEM_BATTERY_STATE { internal byte AcOnLine, BatteryPresent, Charging, Discharging; internal byte Spare1, Spare2, Spare3, Tag; internal uint MaxCapacity, RemainingCapacity; internal int Rate; internal uint EstimatedTime, DefaultAlert1, DefaultAlert2; }
    }
}

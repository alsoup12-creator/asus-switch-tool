namespace HardwareUi;

/// <summary>Formatted values. Use an em dash or a descriptive state when a measurement is unavailable.</summary>
public sealed record MonitorSnapshot
{
    public string CpuLoad { get; init; } = "—";
    public string CpuTemperature { get; init; } = "—";
    public string CpuPower { get; init; } = "—";
    public string Memory { get; init; } = "—";
    public string MemoryLoad { get; init; } = "—";
    public string IntegratedGpuLoad { get; init; } = "—";
    public string IntegratedGpuTemperature { get; init; } = "—";
    public string IntegratedGpuPower { get; init; } = "—";
    public string DiscreteGpuLoad { get; init; } = "—";
    public string DiscreteGpuTemperature { get; init; } = "—";
    public string DiscreteGpuPower { get; init; } = "—";
    public string VramLoad { get; init; } = "—";
    public string VramAmount { get; init; } = "—";
    public string BatteryChargePower { get; init; } = "—";
    public string TotalPower { get; init; } = "—";
    public string TotalPowerLabel { get; init; } = "整机功耗";
    public string GpuStatus { get; init; } = "正在读取";
    public string SupplyStatus { get; init; } = "电源状态未知";
    public string ModeStatus { get; init; } = "模式未知";
    public string PerformanceStatus { get; init; } = "模式未知";
    public string PerformanceMessage { get; init; } = "";
    public GraphicsMode? ActiveGraphicsMode { get; init; }
    public PerformanceMode? RequestedPerformanceMode { get; init; }
    public string Message { get; init; } = "正在读取硬件数据";
}

public enum GraphicsMode { Hybrid, Integrated, Discrete }
public enum PerformanceMode { Silent, Performance, Turbo }

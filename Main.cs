using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using AsusGpuControl;
using AsusMonitor.Sensors;
using HardwareUi;
using UiPerformanceMode = HardwareUi.PerformanceMode;
using DevicePerformanceMode = AsusGpuControl.PerformanceMode;

namespace AsusMonitor;

internal static class EntryPoint
{
    [STAThread] public static void Main()
    {
        using var single = new System.Threading.Mutex(true, @"Local\AsusMonitorSingleInstance", out bool created);
        if (!created) { System.Windows.MessageBox.Show("工具已在运行，请从系统托盘打开。", "华硕切换小工具"); return; }
        new MonitorApplication().Run();
    }
}

internal sealed class MonitorApplication : System.Windows.Application
{
    private readonly HardwareMonitor sensors = new();
    private AsusGpuController? gpu;
    private AsusPerformanceController? performance;
    private MonitorWindow? window;
    private TrayController? tray;
    private ThemeController? theme;
    private LogonStartup? startup;
    private string? executablePath;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool closing, reading, switching, auto;
    private bool? lastPower;
    private Supply lastSupply;
    private enum Supply { Unknown, Battery, UsbPd, MainAdapter, UnidentifiedAc }
    private bool refreshPending;
    private Supply? manualRefreshSupply;
    private int refreshSelectionVersion;
    private DateTimeOffset refreshRetry;
    private string refreshMessage = "";
    private int manualPerformanceVersion, manualGpuVersion;
    private UiPerformanceMode? requestedPerformance;
    private bool? requestedPerformancePower;
    private bool restoredPerformance;
    private DateTimeOffset powerChanged;
    private bool automationPending;
    private bool performancePending, performanceSwitching;
    private DateTimeOffset performanceRetry;
    private UiPerformanceMode acPerformance = UiPerformanceMode.Performance;
    private string performanceMessage = "尚未验证当前运行模式";
    private DateTimeOffset nextRetry;
    private string? restartPending;
    private string message = "正在读取硬件数据";
    private static readonly string ConfigFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AsusMonitor", "settings.json");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var config = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigFile));
            auto = config?.Auto ?? false;
            if (config != null && Enum.IsDefined(config.AcPerformance)) acPerformance = config.AcPerformance;
            if (IsCurrentBoot(config?.PendingBootUtc)) restartPending = "待重启生效";
            if (config?.LastPerformance is { } remembered && Enum.IsDefined(remembered) &&
                IsCurrentBoot(config.PerformanceBootUtc) && config.PerformanceOnAc is bool power && ReadPower() == power)
            {
                requestedPerformance = remembered;
                requestedPerformancePower = power;
                restoredPerformance = true;
                performanceMessage = "已恢复上次选择。华硕接口未确认当前档位。";
            }
        }
        catch { }
        try { sensors.Start(); } catch (Exception ex) { message = "传感器启动失败：" + ex.Message; }
        try { gpu = new AsusGpuController(); } catch (Exception ex) { message = "显卡控制不可用：" + ex.Message; }
        try { performance = new AsusPerformanceController(); } catch (Exception ex) { performanceMessage = "运行模式不可用：" + ex.Message; }
        window = new MonitorWindow();
        try
        {
            using var appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            if (appIcon != null)
                window.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(appIcon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }
        catch { /* Windows can fall back to its default window icon. */ }
        try { startup = new LogonStartup(); executablePath = Environment.ProcessPath; RefreshStartupState(); }
        catch (Exception ex) { window.SetStartupState(false, "无法读取自启动设置：" + ex.Message, false); }
        window.StartupEnabledChanged += enabled => SetStartup(enabled);
        window.SetAutoSwitch(auto);
        window.SetAcPerformanceMode(acPerformance);
        window.ModeRequested += async mode => await SwitchAsync(mode switch { GraphicsMode.Hybrid => GpuMode.Hybrid, GraphicsMode.Integrated => GpuMode.Integrated, _ => GpuMode.Dedicated }, false);
        window.PerformanceModeRequested += async mode => await SwitchPerformanceAsync(mode, false);
        window.RefreshRateRequested += SetManualRefreshRate;
        window.AcPerformanceModeChanged += mode =>
        {
            acPerformance = mode;
            Save();
            if (auto && lastSupply == Supply.MainAdapter)
            {
                performancePending = true;
                performanceRetry = DateTimeOffset.MinValue;
            }
        };
        window.AutoSwitchChanged += enabled =>
        {
            auto = enabled;
            manualRefreshSupply = null;
            Save();
            SchedulePowerPolicy();
        };
        window.Closing += (_, args) => { if (!closing) { args.Cancel = true; window.Hide(); } };
        tray = new TrayController();
        theme = new ThemeController(window.ThemePanel, tray);
        tray.ShowRequested += () => { window.Show(); window.WindowState = WindowState.Normal; window.Activate(); };
        tray.ExitRequested += async () => await ExitApplicationAsync();
        window.Show();
        if (e.Args.Any(arg => string.Equals(arg, "--startup", StringComparison.OrdinalIgnoreCase))) window.Hide();
        window.Overlay.Show();
        timer.Tick += async (_, _) => await RefreshAsync();
        Microsoft.Win32.SystemEvents.PowerModeChanged += PowerModeChanged;
        timer.Start();
        _ = RefreshAsync();
    }

    private void RefreshStartupState()
    {
        if (startup == null || string.IsNullOrWhiteSpace(executablePath)) { window?.SetStartupState(false, "无法确定程序路径。", false); return; }
        try { var status = startup.GetStatus(executablePath); window?.SetStartupState(status.Enabled && status.ConfiguredCorrectly, status.Message); }
        catch (Exception ex) { window?.SetStartupState(false, "无法读取自启动设置：" + ex.Message); }
    }

    private void SetStartup(bool enabled)
    {
        if (startup == null || string.IsNullOrWhiteSpace(executablePath)) { window?.SetStartupState(false, "无法确定程序路径。", false); return; }
        try { startup.SetEnabled(enabled, executablePath); RefreshStartupState(); }
        catch (Exception ex)
        {
            bool actual = false; try { actual = startup.GetStatus(executablePath).Enabled; } catch { }
            window?.SetStartupState(actual, "自启动设置失败：" + ex.Message);
        }
    }

    private async Task RefreshAsync()
    {
        if (reading) return;
        reading = true;
        try
        {
            int displayVersion = refreshSelectionVersion;
            var data = await Task.Run(() => { var sample = sensors.Read(); GpuState? state = null; string? error = null; try { state = gpu?.ReadState(); } catch (Exception ex) { error = ex.Message; } return (sample, state, error, supply: ReadSupply(), display: InternalDisplayRefresh.Read()); });
            var s = data.sample;
            if (displayVersion == refreshSelectionVersion && lastSupply != data.supply)
            {
                lastSupply = data.supply;
                if (lastSupply != Supply.Unknown && lastSupply != manualRefreshSupply)
                    manualRefreshSupply = null;
                lastPower = lastSupply switch { Supply.Battery => false, Supply.Unknown => null, _ => true };
                if (requestedPerformance is not null && requestedPerformancePower != lastPower && lastPower.HasValue)
                {
                    requestedPerformance = null;
                    restoredPerformance = false;
                    performanceMessage = "供电状态已变化，当前运行模式未确认。";
                    Save();
                }
                SchedulePowerPolicy();
            }
            if (data.error != null) message = "显卡状态读取失败：" + data.error;
            window?.Update(new MonitorSnapshot {
                CpuLoad = Percent(s.CpuPercent), CpuPower = Watts(s.CpuWatts),
                Memory = s.MemoryUsedGb is double used && s.MemoryTotalGb is double total ? $"{used:F1} / {total:F1} GB" : "—", MemoryLoad = Percent(s.MemoryPercent),
                IntegratedGpuLoad = Percent(s.IntegratedGpuPercent), IntegratedGpuPower = Watts(s.IntegratedGpuWatts), IntegratedGpuTemperature = Temperature(s.IntegratedGpuTemperature), DiscreteGpuLoad = Percent(s.DiscreteGpuPercent), DiscreteGpuPower = Watts(s.DiscreteGpuWatts),
                VramLoad = Percent(s.VramPercent), VramAmount = s.VramUsedGb is double vramUsed && s.VramTotalGb is double vramTotal ? $"{vramUsed:F1} / {vramTotal:F1} GB" : "—",
                BatteryChargePower = s.IsOnAcPower == true && s.BatteryRateWatts is double batteryRate ? Watts(Math.Max(0, batteryRate)) : "—",
                TotalPower = s.IsOnAcPower == false && s.BatteryRateWatts is double rate && rate < 0 ? Watts(-rate) : s.IsOnAcPower == true && s.CpuWatts is double cpuWatts && s.DiscreteGpuWatts is double gpuWatts ? Watts(cpuWatts + gpuWatts) : "不可用",
                TotalPowerLabel = s.IsOnAcPower == false && s.BatteryRateWatts is double discharge && discharge < 0 ? "电池放电" : s.IsOnAcPower == true && s.CpuWatts.HasValue && s.DiscreteGpuWatts.HasValue ? "CPU+独显" : "功耗参考", GpuStatus = restartPending ?? StateLabel(data.state), ModeStatus = restartPending ?? StateLabel(data.state),
                CpuTemperature = Temperature(s.CpuTemperature), DiscreteGpuTemperature = Temperature(s.DiscreteGpuTemperature),
                SupplyStatus = SupplyLabel(lastSupply), Message = message,
                ActiveGraphicsMode = restartPending is null ? data.state?.Mode switch
                {
                    GpuMode.Hybrid => GraphicsMode.Hybrid,
                    GpuMode.Integrated => GraphicsMode.Integrated,
                    GpuMode.Dedicated => GraphicsMode.Discrete,
                    _ => null
                } : null,
                PerformanceStatus = requestedPerformance is { } requested ? $"{(restoredPerformance ? "上次选择" : "已请求")} · {ProfileLabel(requested)}" : "当前模式未确认", PerformanceMessage = performanceMessage, RequestedPerformanceMode = requestedPerformance
            });
            if (displayVersion == refreshSelectionVersion)
                window?.SetRefreshState(data.display.Current, data.display.Rates, refreshMessage);
            if (auto && performancePending && lastPower.HasValue && DateTimeOffset.Now - powerChanged >= TimeSpan.FromSeconds(5) && DateTimeOffset.Now >= performanceRetry)
            {
                performancePending = false;
                var target = lastSupply switch
                {
                    Supply.Battery => UiPerformanceMode.Silent,
                    Supply.MainAdapter => acPerformance,
                    _ => UiPerformanceMode.Performance
                };
                await SwitchPerformanceAsync(target, true);
            }
            if (auto && automationPending && lastPower.HasValue && DateTimeOffset.Now - powerChanged >= TimeSpan.FromSeconds(5) && DateTimeOffset.Now >= nextRetry)
            { automationPending = false; await SwitchAsync(lastPower.Value ? GpuMode.Hybrid : GpuMode.Integrated, true); }
            if (auto && manualRefreshSupply is null && refreshPending && lastPower.HasValue && !switching &&
                DateTimeOffset.Now - powerChanged >= TimeSpan.FromSeconds(5) && DateTimeOffset.Now >= refreshRetry)
            {
                var expectedSupply = lastSupply;
                var result = InternalDisplayRefresh.Apply(expectedSupply == Supply.MainAdapter, () => ReadSupply() == expectedSupply);
                refreshPending = !result.Applied;
                refreshRetry = DateTimeOffset.Now.AddSeconds(15);
                refreshMessage = result.Message;
                UpdateRefreshState();
            }
        }
        catch (Exception ex) { message = "读取失败：" + ex.Message; }
        finally { reading = false; }
    }

    private void SetManualRefreshRate(int rate)
    {
        manualRefreshSupply = ReadSupply();
        refreshSelectionVersion++;
        refreshPending = false;
        var result = InternalDisplayRefresh.Apply(false, () => true, rate);
        refreshMessage = result.Applied && auto
            ? "手动选择优先，供电来源变化后恢复自动"
            : result.Message;
        UpdateRefreshState();
    }

    private void UpdateRefreshState()
    {
        var display = InternalDisplayRefresh.Read();
        window?.SetRefreshState(display.Current, display.Rates, refreshMessage);
    }

    private void SchedulePowerPolicy()
    {
        powerChanged = DateTimeOffset.Now;
        nextRetry = performanceRetry = refreshRetry = DateTimeOffset.MinValue;
        automationPending = performancePending = auto;
        refreshPending = auto && manualRefreshSupply is null;
        if (manualRefreshSupply is null) refreshMessage = "";
    }

    private Supply ReadSupply() => ReadPower() switch
    {
        false => Supply.Battery,
        true => performance?.ReadChargerMode() switch
        {
            1 or 3 => Supply.MainAdapter,
            2 => Supply.UsbPd,
            _ => Supply.UnidentifiedAc
        },
        _ => Supply.Unknown
    };

    private static string SupplyLabel(Supply supply) => supply switch
    {
        Supply.MainAdapter => "主电源线",
        Supply.UsbPd => "USB-C PD 供电",
        Supply.Battery => "使用电池",
        Supply.UnidentifiedAc => "已插电（来源未识别）",
        _ => "电源状态未知"
    };

    private async Task SwitchPerformanceAsync(UiPerformanceMode mode, bool automatic)
    {
        int version = automatic ? manualPerformanceVersion : ++manualPerformanceVersion;
        if (!automatic)
        {
            performancePending = false;
            while (performanceSwitching && !closing) await Task.Delay(30);
            if (closing || version != manualPerformanceVersion) return;
        }
        if (performanceSwitching) { if (automatic) { performancePending = true; performanceRetry = DateTimeOffset.Now.AddSeconds(5); } return; }
        if (performance == null) { performanceMessage = "运行模式接口不可用"; return; }
        bool? expected = automatic ? lastPower : null;
        if (automatic && (!auto || !expected.HasValue || ReadSupply() != lastSupply)) { performancePending = auto; return; }
        performanceSwitching = true;
        try
        {
            var target = mode switch { UiPerformanceMode.Silent => DevicePerformanceMode.Silent, UiPerformanceMode.Turbo => DevicePerformanceMode.Turbo, _ => DevicePerformanceMode.Performance };
            performanceMessage = $"正在请求{ProfileLabel(mode)}模式…";
            window?.SetPerformanceFeedback(performanceMessage);
            var result = await performance.ApplyAsync(target, expectedAc: expected);
            if (result.Status == PerformanceStatus.Requested)
            {
                requestedPerformance = mode;
                requestedPerformancePower = ReadPower();
                restoredPerformance = false;
                Save();
            }
            performanceMessage = (automatic ? "自动切换：" : "") + ProfileLabel(mode) + "模式：" + result.Message;
            if (automatic && version == manualPerformanceVersion && result.Status == PerformanceStatus.Deferred) { performancePending = auto; performanceRetry = DateTimeOffset.Now.AddSeconds(30); }
        }
        catch (Exception ex) { performanceMessage = "运行模式切换失败：" + ex.Message; }
        finally { performanceSwitching = false; window?.SetPerformanceFeedback(performanceMessage); }
    }

    private async Task SwitchAsync(GpuMode mode, bool automatic)
    {
        int version = automatic ? manualGpuVersion : ++manualGpuVersion;
        if (!automatic)
        {
            automationPending = false;
            while (switching && !closing) await Task.Delay(30);
            if (closing || version != manualGpuVersion) return;
        }
        if (switching) { message = "正在切换，请稍候"; if (automatic) { automationPending = true; nextRetry = DateTimeOffset.Now.AddSeconds(5); } return; }
        if (gpu == null) { message = "显卡控制不可用，请检查华硕驱动及权限"; return; }
        if (restartPending != null) { message = "显卡连接设置待重启生效，请重启电脑后再切换。"; return; }
        if (!automatic && mode == GpuMode.Dedicated && System.Windows.MessageBox.Show("独显直连可能需要重启才能生效。现在请求切换吗？", "显卡模式", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
        switching = true;
        try
        {
            var state = gpu.ReadState();
            if (automatic && state.ConfiguredMode == GpuMode.Dedicated) { message = "独显直连时自动切换已暂缓，切回混合模式需要重启"; return; }
            var activity = mode == GpuMode.Integrated && !automatic && state.Mode != GpuMode.Integrated
                ? await Task.Run(NvidiaActivity.Check)
                : null;
            if (automatic && version != manualGpuVersion) return;
            if (automatic && (!auto || ReadPower() != (mode == GpuMode.Hybrid)))
            {
                message = "电源状态已变化，重新确认后再切换";
                automationPending = auto; powerChanged = DateTimeOffset.Now; return;
            }
            var result = await gpu.ApplyAsync(mode, new GpuSafety(activity?.IsIdle), expectedAc: automatic ? mode == GpuMode.Hybrid : null);
            message = (automatic ? "自动切换：" : "") + result.Message;
            if (auto && manualRefreshSupply is null && result.Status == SwitchStatus.Applied)
            {
                refreshPending = true;
                refreshRetry = DateTimeOffset.MinValue;
            }
            if (result.Status == SwitchStatus.RestartRequired) { restartPending = "待重启生效"; Save(); }
            if (result.Status == SwitchStatus.Deferred && activity is not null) message += " " + activity.Message;
            if (automatic && version == manualGpuVersion && result.Status == SwitchStatus.Deferred) { automationPending = true; nextRetry = DateTimeOffset.Now.AddSeconds(30); }
            if (!automatic && mode == GpuMode.Dedicated && result.Status == SwitchStatus.RestartRequired) { auto = false; window?.SetAutoSwitch(false); Save(); message += " 自动切换已暂停。"; }
        }
        catch (Exception ex) { message = "切换失败：" + ex.Message; }
        finally { switching = false; }
    }
    private static string ProfileLabel(UiPerformanceMode mode) => mode switch { UiPerformanceMode.Silent => "安静", UiPerformanceMode.Turbo => "增强", _ => "性能" };
    private static string Percent(double? value) => value.HasValue ? $"{value:F0}%" : "—";
    private static string Watts(double? value) => value.HasValue ? $"{value:F1} W" : "—";
    private static string Temperature(double? value) => value.HasValue ? $"{value:F0} °C" : "—";
    private static string ModeLabel(GpuMode? mode) => mode switch { GpuMode.Hybrid => "混合模式", GpuMode.Integrated => "集显模式", GpuMode.Dedicated => "独显直连", _ => "模式未知" };
    private static string StateLabel(GpuState? state) => state?.ConfiguredMode == GpuMode.Dedicated ? "已配置独显直连（实际路径待确认）" : ModeLabel(state?.Mode);
    private void Save() { try { Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!); File.WriteAllText(ConfigFile, JsonSerializer.Serialize(new Settings { Auto = auto, AcPerformance = acPerformance, PendingBootUtc = restartPending != null ? CurrentBootUtc() : null, LastPerformance = requestedPerformance, PerformanceOnAc = requestedPerformancePower, PerformanceBootUtc = requestedPerformance.HasValue ? CurrentBootUtc() : null })); } catch { message = "设置未能保存"; } }
    private static bool IsCurrentBoot(DateTimeOffset? boot) => boot is { } value && Math.Abs((CurrentBootUtc() - value).TotalMinutes) < 2;
    private static DateTimeOffset CurrentBootUtc() => DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64);
    private sealed class Settings { public bool Auto { get; set; } public UiPerformanceMode AcPerformance { get; set; } = UiPerformanceMode.Performance; public DateTimeOffset? PendingBootUtc { get; set; } public UiPerformanceMode? LastPerformance { get; set; } public bool? PerformanceOnAc { get; set; } public DateTimeOffset? PerformanceBootUtc { get; set; } }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus power);
    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte Ac, Flags, Percent, Reserved; public uint Life, FullLife; }
    private static bool? ReadPower() => GetSystemPowerStatus(out var p) ? p.Ac switch { 1 => true, 0 => false, _ => null } : null;
    private void PowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (auto && manualRefreshSupply is null)
            {
                refreshPending = true;
                refreshRetry = DateTimeOffset.Now.AddSeconds(5);
            }
            _ = RefreshAsync();
        });
    }
    private async Task ExitApplicationAsync()
    {
        if (closing) return;
        closing = true; timer.Stop(); theme?.Dispose();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerModeChanged;
        while (reading || switching || performanceSwitching) await Task.Delay(50);
        tray?.Dispose(); window?.Overlay.DisposeWindow(); window?.Close(); gpu?.Dispose(); performance?.Dispose(); sensors.Dispose(); Shutdown();
    }
}

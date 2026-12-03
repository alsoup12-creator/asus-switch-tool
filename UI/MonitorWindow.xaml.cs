using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;

namespace HardwareUi;

public partial class MonitorWindow : Window
{
    private readonly OverlayWindow overlay;
    private bool settingAuto;
    private bool settingAcPerformance;
    private bool settingStartup;
    private IReadOnlyList<int> refreshRates = Array.Empty<int>();
    public event Action<GraphicsMode>? ModeRequested;
    public event Action<bool>? AutoSwitchChanged;
    public event Action<PerformanceMode>? PerformanceModeRequested;
    public event Action<PerformanceMode>? AcPerformanceModeChanged;
    public event Action<bool>? StartupEnabledChanged;
    public event Action<int>? RefreshRateRequested;
    public OverlayWindow Overlay => overlay;

    public void SetStartupState(bool enabled, string? status = null, bool available = true)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetStartupState(enabled, status, available)); return; }
        settingStartup = true;
        try { StartupCheck.IsChecked = enabled; StartupCheck.IsEnabled = available; StartupStatus.Text = status ?? (enabled ? "已开启开机自启动。" : "开机自启动已关闭。"); }
        finally { settingStartup = false; }
    }

    public MonitorWindow(string? overlaySettingsPath = null)
    {
        overlay = new OverlayWindow(overlaySettingsPath);
        InitializeComponent();
        InitializeOverlaySettings();
    }

    public void SetPerformanceFeedback(string message) => PerformanceMessage.Text = message;

    public void SetRefreshState(int current, IReadOnlyList<int> rates, string message)
    {
        RefreshState.Text = current > 1 ? $"{current} Hz" : "内屏当前不可单独调整";
        RefreshFeedback.Text = message;
        if (!refreshRates.SequenceEqual(rates))
        {
            refreshRates = rates;
            RefreshOptions.Children.Clear();
            foreach (int rate in rates)
            {
                var button = new Button { Content = $"{rate} Hz", Tag = rate, Margin = new Thickness(0, 0, 8, 4) };
                button.Click += (_, _) => RefreshRateRequested?.Invoke(rate);
                RefreshOptions.Children.Add(button);
            }
        }
        foreach (Button button in RefreshOptions.Children)
            PaintModeButton(button, (int)button.Tag == current, true);
    }

    public void SetAutoSwitch(bool enabled)
    {
        settingAuto = true;
        AutoSwitch.IsChecked = enabled;
        settingAuto = false;
    }

    public void SetAcPerformanceMode(PerformanceMode mode)
    {
        settingAcPerformance = true;
        AcPerformance.SelectedIndex = mode switch { PerformanceMode.Silent => 0, PerformanceMode.Turbo => 2, _ => 1 };
        settingAcPerformance = false;
    }

    public void Update(MonitorSnapshot s)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Update(s)); return; }
        PowerState.Text = s.SupplyStatus; ModeState.Text = s.ModeStatus; StatusMessage.Text = s.Message;
        PerformanceState.Text = s.PerformanceStatus;
        PerformanceMessage.Text = s.PerformanceMessage;
        foreach (var (button, mode) in new[] { (SilentButton, PerformanceMode.Silent), (PerformanceButton, PerformanceMode.Performance), (TurboButton, PerformanceMode.Turbo) })
            PaintModeButton(button, s.RequestedPerformanceMode == mode, false);
        foreach (var (button, mode) in new[] { (HybridGpuButton, GraphicsMode.Hybrid), (IntegratedGpuButton, GraphicsMode.Integrated), (DiscreteGpuButton, GraphicsMode.Discrete) })
            PaintModeButton(button, s.ActiveGraphicsMode == mode, true);
        CpuLoad.Text = s.CpuLoad; CpuDetails.Text = $"功耗 {s.CpuPower}    温度 {s.CpuTemperature}";
        MemoryLoad.Text = s.MemoryLoad; MemoryAmount.Text = $"已用 {s.Memory}";
        IgpuLoad.Text = s.IntegratedGpuLoad; IgpuDetails.Text = $"功耗 {s.IntegratedGpuPower}    温度 {s.IntegratedGpuTemperature}";
        GpuState.Text = s.GpuStatus; DgpuLoad.Text = s.DiscreteGpuLoad;
        DgpuDetails.Text = $"功耗 {s.DiscreteGpuPower}    温度 {s.DiscreteGpuTemperature}";
        TotalLabel.Text = s.TotalPowerLabel; TotalPower.Text = s.TotalPower;
        BatteryChargePower.Text = s.BatteryChargePower;
        overlay.Update(s);
    }

    private void PaintModeButton(Button button, bool selected, bool confirmed)
    {
        button.BorderBrush = (System.Windows.Media.Brush)FindResource(selected ? "Accent" : "Line");
        button.BorderThickness = new Thickness(selected ? 2 : 1);
        if (selected && confirmed)
        {
            button.Background = (System.Windows.Media.Brush)FindResource("Accent");
            button.Foreground = System.Windows.Media.Brushes.Black;
        }
        else
        {
            button.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
            button.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
        }
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<GraphicsMode>(tag, out var mode)) ModeRequested?.Invoke(mode);
    }
    private void AutoSwitch_Changed(object sender, RoutedEventArgs e) { if (!settingAuto && IsInitialized) AutoSwitchChanged?.Invoke(AutoSwitch.IsChecked == true); }
    private void Startup_Changed(object sender, RoutedEventArgs e) { if (!settingStartup && IsInitialized) StartupEnabledChanged?.Invoke(StartupCheck.IsChecked == true); }
    private void Performance_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<PerformanceMode>(tag, out var mode)) PerformanceModeRequested?.Invoke(mode);
    }
    private void AcPerformance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!settingAcPerformance && IsInitialized && AcPerformance.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<PerformanceMode>(tag, out var mode)) AcPerformanceModeChanged?.Invoke(mode);
    }
    private void ShowOverlay_Click(object sender, RoutedEventArgs e) { if (!overlay.IsVisible) overlay.Show(); overlay.Activate(); }
}

using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;

namespace HardwareUi;

public sealed class OverlayMetricSetting
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public bool IsVisible { get; set; } = true;
}
public sealed class OverlaySettings
{
    public double BackgroundOpacity { get; set; } = .85;
    public double FontSize { get; set; } = 16;
    public bool Locked { get; set; }
    public bool Topmost { get; set; } = true;
    public bool ClickThrough { get; set; }
    public bool ShowBackground { get; set; } = true;
    public bool Horizontal { get; set; }
    public int? PixelX { get; set; }
    public int? PixelY { get; set; }
    public List<OverlayMetricSetting> Items { get; set; } = Defaults();
    public static List<OverlayMetricSetting> Defaults() => new[] {
        ("cpu_load", "CPU占用"), ("cpu_power", "CPU功耗"), ("cpu_temp", "CPU温度"),
        ("igpu_load", "核显占用"), ("igpu_power", "核显功耗"), ("igpu_temp", "核显温度"),
        ("dgpu_load", "独显占用"), ("dgpu_power", "独显功耗"), ("dgpu_temp", "独显温度"),
        ("vram", "显存"), ("memory", "内存"), ("total_power", "功耗参考"), ("battery_charge", "电池充电功率"), ("supply", "电源")
    }.Select(x => new OverlayMetricSetting { Id = x.Item1, Label = x.Item2, IsVisible = x.Item1 != "supply" }).ToList();
}

public partial class OverlayWindow : Window
{
    private const int GwlExstyle = -20, WsExTransparent = 0x20, WsExLayered = 0x80000;
    private const uint SwpNoSize = 1, SwpNoZorder = 4, SwpNoActivate = 16;
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    private readonly string settingsPath;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool allowClose, initialized, positioning;
    private double? legacyLeft, legacyTop;
    private MonitorSnapshot latest = new();
    private readonly Dictionary<string, TextBlock> valueBlocks = new();
    private static readonly System.Windows.Media.Effects.DropShadowEffect TextHalo = CreateTextHalo();

    private static System.Windows.Media.Effects.DropShadowEffect CreateTextHalo()
    {
        var effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black,
            ShadowDepth = 0,
            BlurRadius = 3,
            Opacity = 1
        };
        effect.Freeze();
        return effect;
    }

    private TextBlock? powerLabelBlock;
    public OverlaySettings Settings { get; private set; }
    public event Action? SettingsChanged;
    public OverlayWindow() : this(null) { }
    public OverlayWindow(string? settingsFile)
    {
        settingsPath = settingsFile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AsusMonitor", "overlay.json");
        Settings = LoadSettings();
        InitializeComponent();
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Persist(); };
        SourceInitialized += (_, _) => ApplyClickThrough();
        Loaded += (_, _) => { ApplySettingsCore(); Dispatcher.BeginInvoke(() => { RestoreLocation(); initialized = true; }, DispatcherPriority.Loaded); Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged; };
        LocationChanged += (_, _) => SaveLocation();
        SizeChanged += (_, _) => { if (initialized) Dispatcher.BeginInvoke(EnsureVisible, DispatcherPriority.Loaded); };
    }
    public void ApplySettings()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(ApplySettings); return; }
        Normalize(); ApplySettingsCore(); QueueSave(); SettingsChanged?.Invoke();
        if (initialized) Dispatcher.BeginInvoke(EnsureVisible, DispatcherPriority.Loaded);
    }
    public void RestoreDefaults()
    {
        Settings = new OverlaySettings();
        legacyLeft = legacyTop = null;
        ApplySettings();
        if (initialized) Dispatcher.BeginInvoke(RestoreLocation, DispatcherPriority.Loaded);
    }
    private void Normalize()
    {
        Settings.BackgroundOpacity = double.IsFinite(Settings.BackgroundOpacity) ? Math.Clamp(Settings.BackgroundOpacity, 0, 1) : .85;
        Settings.FontSize = double.IsFinite(Settings.FontSize) ? Math.Clamp(Settings.FontSize, 10, 28) : 16;
        var defaults = OverlaySettings.Defaults(); var valid = defaults.ToDictionary(x => x.Id); var seen = new HashSet<string>();
        Settings.Items ??= new();
        for (int i = 0; i < Settings.Items.Count;) {
            var item = Settings.Items[i];
            if (item == null || string.IsNullOrEmpty(item.Id) || !valid.ContainsKey(item.Id) || !seen.Add(item.Id)) { Settings.Items.RemoveAt(i); continue; }
            item.Label = valid[item.Id].Label; i++;
        }
        foreach (var item in defaults.Where(x => !seen.Contains(x.Id))) Settings.Items.Add(item);
    }
    private void ApplySettingsCore()
    {
        Normalize(); Topmost = Settings.Topmost;
        byte alpha = Settings.ShowBackground ? (byte)Math.Round(Settings.BackgroundOpacity * 255) : (byte)0;
        Surface.Background = new SolidColorBrush(Color.FromArgb(alpha, 20, 25, 33));
        Surface.Padding = Settings.Horizontal ? new Thickness(8, 4, 8, 4) : new Thickness(12, 8, 12, 8);
        MetricsViewport.Stretch = Settings.Horizontal ? Stretch.Uniform : Stretch.None;
        ItemsPanel.Orientation = Settings.Horizontal ? Orientation.Horizontal : Orientation.Vertical;
        UpdateViewportBounds();
        Grid.SetIsSharedSizeScope(ItemsPanel, true);
        ItemsPanel.Children.Clear(); valueBlocks.Clear(); powerLabelBlock = null;
        // Place related sensor fields in one row. Group order follows the first
        // visible member; fields inside each group keep their configured order.
        var groups = Settings.Items.Where(i => i.IsVisible).GroupBy(i => MetricGroup(i.Id));
        foreach (var group in groups)
        {
            var row = new Grid { Margin = Settings.Horizontal ? new Thickness(0, 0, 8, 0) : new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = Settings.Horizontal ? null : "Labels" });
            var label = new TextBlock { Text = GroupLabel(group.Key), FontSize = Settings.FontSize, FontFamily = new FontFamily("Microsoft YaHei UI"), Foreground = Brushes.WhiteSmoke, FontWeight = FontWeights.SemiBold, Effect = TextHalo, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Settings.Horizontal ? 2 : 10, 0) };
            if (group.Key == "total_power") powerLabelBlock = label;
            row.Children.Add(label);
            int column = 1;
            bool wideSingle = !Settings.Horizontal && group.Key is not ("cpu" or "igpu" or "dgpu");
            if (wideSingle)
                for (int n = 1; n <= 3; n++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = $"Value{n}" });
            foreach (var item in group)
            {
                if (!wideSingle) row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = Settings.Horizontal ? null : $"Value{column}" });
                var value = new TextBlock { FontSize = Settings.FontSize, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Microsoft YaHei UI"), Foreground = Brushes.White, Effect = TextHalo, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, Margin = new Thickness(Settings.Horizontal ? 4 : 8, 0, 0, 0), ToolTip = item.Label };
                Grid.SetColumn(value, column++); if (wideSingle) Grid.SetColumnSpan(value, 3); row.Children.Add(value); valueBlocks[item.Id] = value;
            }
            ItemsPanel.Children.Add(row);
        }
        if (ItemsPanel.Children.Count == 0) ItemsPanel.Children.Add(new TextBlock { Text = "请在设置中选择监控项目", Foreground = Brushes.White, FontSize = Settings.FontSize });
        if (Settings.Horizontal && ItemsPanel.Children.Count > 0 && ItemsPanel.Children[ItemsPanel.Children.Count - 1] is Grid lastRow)
            lastRow.Margin = new Thickness(0);
        Update(latest); ApplyClickThrough();
    }
    private static string MetricGroup(string id) => id.StartsWith("cpu_", StringComparison.Ordinal) ? "cpu" : id.StartsWith("igpu_", StringComparison.Ordinal) ? "igpu" : id.StartsWith("dgpu_", StringComparison.Ordinal) ? "dgpu" : id;
    private static string GroupLabel(string group) => group switch { "cpu" => "CPU", "igpu" => "核显", "dgpu" => "独显", "vram" => "显存", "memory" => "内存", "total_power" => "功耗参考", "battery_charge" => "电池充电", "supply" => "电源", _ => group };
    public void Update(MonitorSnapshot s)
    {
        latest = s;
        if (powerLabelBlock != null) powerLabelBlock.Text = s.TotalPowerLabel;
        var values = new Dictionary<string, string> {
            ["cpu_load"] = s.CpuLoad, ["cpu_power"] = s.CpuPower, ["cpu_temp"] = s.CpuTemperature,
            ["igpu_load"] = s.IntegratedGpuLoad, ["igpu_power"] = s.IntegratedGpuPower, ["igpu_temp"] = s.IntegratedGpuTemperature,
            ["dgpu_load"] = s.DiscreteGpuLoad, ["dgpu_power"] = s.DiscreteGpuPower, ["dgpu_temp"] = s.DiscreteGpuTemperature,
            ["vram"] = $"{s.VramLoad}  {s.VramAmount}", ["memory"] = $"{s.MemoryLoad}  {s.Memory}", ["total_power"] = s.TotalPower, ["battery_charge"] = s.BatteryChargePower, ["supply"] = s.SupplyStatus
        };
        foreach (var item in valueBlocks) item.Value.Text = values.GetValueOrDefault(item.Key, "—");
    }
    private void ApplyClickThrough()
    {
        nint hwnd = new WindowInteropHelper(this).Handle; if (hwnd == 0) return;
        int style = GetWindowLong(hwnd, GwlExstyle);
        SetWindowLong(hwnd, GwlExstyle, Settings.ClickThrough ? style | WsExTransparent | WsExLayered : style & ~WsExTransparent);
    }
    private void Drag_MouseDown(object sender, MouseButtonEventArgs e)
    { if (!Settings.Locked && !Settings.ClickThrough && e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); UpdateViewportBounds(); EnsureVisible(); } catch (InvalidOperationException) { } } }
    protected override void OnClosing(CancelEventArgs e) { if (!allowClose) { e.Cancel = true; Hide(); } base.OnClosing(e); }
    public void DisposeWindow() { allowClose = true; saveTimer.Stop(); SaveLocation(); Persist(); Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged; Close(); }
    private void UpdateViewportBounds()
    {
        MetricsViewport.MaxWidth = Settings.Horizontal ? MaxHorizontalWidth() : double.PositiveInfinity;
        ItemsPanel.MaxHeight = Settings.Horizontal ? double.PositiveInfinity : MaxVerticalHeight();
    }

    private double MaxHorizontalWidth()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        var screen = hwnd != 0 ? Forms.Screen.FromHandle(hwnd) : Forms.Screen.PrimaryScreen;
        double pixelWidth = screen?.WorkingArea.Width ?? 900;
        var source = PresentationSource.FromVisual(this);
        double scale = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1;
        return Math.Max(1, pixelWidth * scale - Surface.Padding.Left - Surface.Padding.Right);
    }
    private double MaxVerticalHeight()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        var screen = hwnd != 0 ? Forms.Screen.FromHandle(hwnd) : Forms.Screen.PrimaryScreen;
        double pixelHeight = screen?.WorkingArea.Height ?? 700;
        var source = PresentationSource.FromVisual(this);
        double scale = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1;
        return Math.Max(120, pixelHeight * scale - 40);
    }
    private void DisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => { UpdateViewportBounds(); EnsureVisible(); }, DispatcherPriority.Loaded);
    private void SaveLocation()
    {
        if (!initialized || positioning) return;
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0 && GetWindowRect(hwnd, out var rect)) { Settings.PixelX = rect.Left; Settings.PixelY = rect.Top; QueueSave(); }
    }
    private void RestoreLocation()
    {
        nint hwnd = new WindowInteropHelper(this).Handle; if (hwnd == 0 || !GetWindowRect(hwnd, out var r)) return;
        if (Settings.PixelX is int x && Settings.PixelY is int y) MovePixels(x, y);
        else if (legacyLeft is double l && legacyTop is double t) { Left = l; Top = t; }
        else { var a = Forms.Screen.PrimaryScreen?.WorkingArea ?? Forms.Screen.AllScreens[0].WorkingArea; MovePixels(a.Right - (r.Right - r.Left) - 18, a.Top + 18); }
        EnsureVisible();
    }
    private void EnsureVisible()
    {
        nint hwnd = new WindowInteropHelper(this).Handle; if (hwnd == 0 || !GetWindowRect(hwnd, out var r)) return;
        var screens = Forms.Screen.AllScreens; if (screens.Length == 0) return;
        var rect = new System.Drawing.Rectangle(r.Left, r.Top, Math.Max(1, r.Right - r.Left), Math.Max(1, r.Bottom - r.Top));
        var screen = screens.OrderByDescending(s => { var i = System.Drawing.Rectangle.Intersect(s.WorkingArea, rect); return (long)i.Width * i.Height; }).First();
        var area = screen.WorkingArea;
        int x = Math.Clamp(r.Left, area.Left, Math.Max(area.Left, area.Right - rect.Width));
        int y = Math.Clamp(r.Top, area.Top, Math.Max(area.Top, area.Bottom - rect.Height));
        if (x != r.Left || y != r.Top) MovePixels(x, y);
        SaveLocation();
    }
    private void MovePixels(int x, int y) { positioning = true; try { SetWindowPos(new WindowInteropHelper(this).Handle, 0, x, y, 0, 0, SwpNoSize | SwpNoZorder | SwpNoActivate); } finally { positioning = false; } }
    private void QueueSave() { if (!initialized) return; saveTimer.Stop(); saveTimer.Start(); }
    private void Persist() { try { Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!); File.WriteAllText(settingsPath, JsonSerializer.Serialize(Settings)); } catch { } }
    private OverlaySettings LoadSettings()
    {
        try {
            string json = File.ReadAllText(settingsPath); var result = JsonSerializer.Deserialize<OverlaySettings>(json) ?? new();
            using var old = JsonDocument.Parse(json);
            if (!old.RootElement.TryGetProperty("BackgroundOpacity", out _) && old.RootElement.TryGetProperty("Alpha", out var alpha) && alpha.TryGetByte(out var a)) result.BackgroundOpacity = a / 255.0;
            if (old.RootElement.TryGetProperty("Left", out var left) && left.TryGetDouble(out var l) && old.RootElement.TryGetProperty("Top", out var top) && top.TryGetDouble(out var t) && double.IsFinite(l) && double.IsFinite(t)) { legacyLeft = l; legacyTop = t; }
            return result;
        } catch { return new(); }
    }
}

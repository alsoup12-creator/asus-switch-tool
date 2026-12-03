using System.Windows;
using System.Windows.Controls;

namespace HardwareUi;

public partial class MonitorWindow
{
    private bool updatingOverlaySettings;

    private void InitializeOverlaySettings()
    {
        overlay.SettingsChanged += RefreshOverlaySettings;
        RefreshOverlaySettings();
    }

    private void RefreshOverlaySettings()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(RefreshOverlaySettings); return; }
        updatingOverlaySettings = true;
        try
        {
            var s = overlay.Settings;
            OpacitySlider.Value = s.BackgroundOpacity * 100;
            FontSlider.Value = s.FontSize;
            OpacityValue.Text = $"{s.BackgroundOpacity * 100:F0}%";
            FontValue.Text = $"{s.FontSize:F0} px";
            HeaderClickThrough.IsChecked = s.ClickThrough;
            BackgroundCheck.IsChecked = s.ShowBackground;
            HorizontalCheck.IsChecked = s.Horizontal;
            LockCheck.IsChecked = s.Locked;
            TopCheck.IsChecked = s.Topmost;
            if (!ReferenceEquals(MetricList.ItemsSource, s.Items)) MetricList.ItemsSource = s.Items;
        }
        finally { updatingOverlaySettings = false; }
    }

    private void OverlaySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingOverlaySettings || !IsInitialized) return;
        overlay.Settings.BackgroundOpacity = OpacitySlider.Value / 100;
        overlay.Settings.FontSize = FontSlider.Value;
        overlay.ApplySettings();
    }

    private void OverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (updatingOverlaySettings || !IsInitialized) return;
        overlay.Settings.ShowBackground = BackgroundCheck.IsChecked == true;
        overlay.Settings.Horizontal = HorizontalCheck.IsChecked == true;
        overlay.Settings.Locked = LockCheck.IsChecked == true;
        overlay.Settings.Topmost = TopCheck.IsChecked == true;
        overlay.ApplySettings();
    }

    private void HeaderClickThrough_Changed(object sender, RoutedEventArgs e)
    {
        if (updatingOverlaySettings || !IsInitialized) return;
        overlay.Settings.ClickThrough = HeaderClickThrough.IsChecked == true;
        overlay.ApplySettings();
    }

    private void Metric_Changed(object sender, RoutedEventArgs e)
    {
        if (updatingOverlaySettings || !IsInitialized) return;
        if (sender is System.Windows.Controls.CheckBox box && box.DataContext is OverlayMetricSetting item)
        {
            item.IsVisible = box.IsChecked == true;
            overlay.ApplySettings();
        }
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(1);
    private void MoveSelected(int direction)
    {
        if (MetricList.SelectedItem is not OverlayMetricSetting item) return;
        var list = overlay.Settings.Items;
        int from = list.IndexOf(item), to = from + direction;
        if (from < 0 || to < 0 || to >= list.Count) return;
        list.RemoveAt(from);
        list.Insert(to, item);
        overlay.ApplySettings();
        MetricList.Items.Refresh();
        var current = overlay.Settings.Items.FirstOrDefault(x => x.Id == item.Id);
        MetricList.SelectedItem = current;
        if (current != null) MetricList.ScrollIntoView(current);
    }

    private void RestoreOverlay_Click(object sender, RoutedEventArgs e) => overlay.RestoreDefaults();

    public ThemePanel ThemePanel => ThemeSettings;
}

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Brush = System.Windows.Media.Brush;

namespace HardwareUi;

public partial class ThemePanel : System.Windows.Controls.UserControl
{
    public event Action<bool>? ThemeRequested;
    public event Action<bool, int, int>? SaveRequested;

    public ThemePanel() => InitializeComponent();

    public void LoadSchedule(bool enabled, int start, int end)
    {
        Automatic.IsChecked = enabled;
        DarkStart.Text = Format(start);
        DarkEnd.Text = Format(end);
    }

    public void SetStatus(string current, string next)
    {
        CurrentTheme.Text = current;
        NextChange.Text = next;
    }

    public void SetFeedback(string message) => Feedback.Text = message;

    private void Light_Click(object sender, RoutedEventArgs e) => ThemeRequested?.Invoke(true);
    private void Dark_Click(object sender, RoutedEventArgs e) => ThemeRequested?.Invoke(false);

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TryReadTimes(out int start, out int end))
            SaveRequested?.Invoke(Automatic.IsChecked == true, start, end);
        else
            SetFeedback("请输入两个不同的时间，格式为 HH:mm，例如 23:00。");
    }

    private bool TryReadTimes(out int start, out int end)
    {
        bool validStart = TryReadTime(DarkStart.Text, out start);
        bool validEnd = TryReadTime(DarkEnd.Text, out end);
        return validStart && validEnd && start != end;
    }

    private static bool TryReadTime(string text, out int minute)
    {
        bool valid = TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time);
        minute = time.Hour * 60 + time.Minute;
        return valid;
    }

    private static string Format(int minute) => TimeSpan.FromMinutes(minute).ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    private void Time_Changed(object sender, TextChangedEventArgs e)
    {
        if (Timeline is null) return;
        Feedback.Text = "";
        Timeline.Children.Clear();
        Timeline.ColumnDefinitions.Clear();
        if (!TryReadTimes(out int start, out int end))
        {
            Period.Text = "深色开始和结束需为不同的 HH:mm 时间。";
            return;
        }

        Period.Text = $"每天 {Format(start)} 至{(end < start ? "次日 " : " ")}{Format(end)} 使用深色。";
        bool crossesMidnight = end < start;
        int first = Math.Min(start, end);
        int second = Math.Max(start, end);
        AddSegment(first, crossesMidnight);
        AddSegment(second - first, !crossesMidnight);
        AddSegment(1440 - second, crossesMidnight);
    }

    private void AddSegment(int minutes, bool dark)
    {
        if (minutes == 0) return;
        int column = Timeline.ColumnDefinitions.Count;
        Timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(minutes, GridUnitType.Star) });
        var segment = new Border
        {
            Background = (Brush)FindResource(dark ? "Line" : "Accent"),
            ToolTip = dark ? "深色时段" : "浅色时段"
        };
        Grid.SetColumn(segment, column);
        Timeline.Children.Add(segment);
    }
}

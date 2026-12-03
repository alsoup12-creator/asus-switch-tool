using System.Threading;
using System.Windows.Threading;
using HardwareUi;

namespace AsusMonitor;

internal sealed class ThemeController : IDisposable
{
    private readonly WindowsSettings settings = new();
    private readonly ThemePanel panel;
    private readonly TrayController tray;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Schedule schedule;
    private DateTime? appliedThrough;

    public ThemeController(ThemePanel panel, TrayController tray)
    {
        this.panel = panel;
        this.tray = tray;
        try { schedule = settings.Load(); }
        catch (Exception ex)
        {
            schedule = new Schedule(false, 420, 1380);
            panel.SetFeedback("读取昼夜设置失败。" + ex.Message);
        }
        panel.LoadSchedule(schedule.Enabled, schedule.DarkMinute, schedule.LightMinute);
        panel.SaveRequested += Save;
        panel.ThemeRequested += SetManualTheme;
        tray.ThemeRequested += SetManualTheme;
        timer.Tick += (_, _) => Refresh();
        Refresh();
        timer.Start();
    }

    private void Save(bool enabled, int start, int end)
    {
        try
        {
            var updated = new Schedule(enabled, end, start);
            settings.Save(updated);
            schedule = updated;
            appliedThrough = null;
            panel.SetFeedback("已保存设置。");
            Refresh();
        }
        catch (Exception ex) { panel.SetFeedback("保存失败。" + ex.Message); }
    }

    private void SetManualTheme(bool light)
    {
        try
        {
            if (settings.ReadTheme() != light) settings.ApplyTheme(light);
            appliedThrough = schedule.NextChange(DateTime.Now);
            panel.SetFeedback(light ? "已切换为浅色。" : "已切换为深色。");
            Refresh();
        }
        catch (Exception ex)
        {
            string message = "切换失败。" + ex.Message;
            panel.SetFeedback(message);
            if (!panel.IsVisible) tray.ShowThemeError(message);
        }
    }

    private void Refresh()
    {
        try
        {
            DateTime now = DateTime.Now;
            DateTime next = schedule.NextChange(now);
            bool plannedLight = schedule.IsLight(now.Hour * 60 + now.Minute);
            bool? current = settings.ReadTheme();
            string plan = "自动切换已关闭";
            if (schedule.Enabled)
            {
                if (Mutex.TryOpenExisting(@"Local\DayNightTheme.Instance", out var legacy))
                {
                    legacy.Dispose();
                    panel.SetStatus(ThemeLabel(current), "独立版「昼夜主题」正在运行。退出独立版后，合并版将接管自动切换。");
                    return;
                }

                if (appliedThrough != next)
                {
                    if (current != plannedLight) settings.ApplyTheme(plannedLight);
                    current = plannedLight;
                    appliedThrough = next;
                }

                string day = next.Date == now.Date ? "今天" : "明天";
                plan = $"{day} {next:HH:mm} 切至{(plannedLight ? "深色" : "浅色")}";
            }
            timer.Interval = TimeSpan.FromSeconds(1);
            panel.SetStatus(ThemeLabel(current), plan);
        }
        catch (Exception ex)
        {
            timer.Interval = TimeSpan.FromSeconds(10);
            panel.SetStatus("主题状态未知", "读取或切换 Windows 主题失败。" + ex.Message);
        }
    }

    private static string ThemeLabel(bool? light) => light switch
    {
        true => "当前浅色",
        false => "当前深色",
        null => "当前为自定义"
    };

    public void Dispose()
    {
        timer.Stop();
        panel.SaveRequested -= Save;
        panel.ThemeRequested -= SetManualTheme;
        tray.ThemeRequested -= SetManualTheme;
    }
}

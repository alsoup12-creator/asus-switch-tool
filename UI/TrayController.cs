using System.Drawing;
using Forms = System.Windows.Forms;

namespace HardwareUi;

/// <summary>Host owns the tray lifetime and implements hide/exit behavior.</summary>
public sealed class TrayController : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly Icon? ownedIcon;
    public event Action? ShowRequested;
    public event Action? ExitRequested;
    public event Action<bool>? ThemeRequested;
    public TrayController()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开华硕切换小工具", null, (_, _) => ShowRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("切至浅色", null, (_, _) => ThemeRequested?.Invoke(true));
        menu.Items.Add("切至深色", null, (_, _) => ThemeRequested?.Invoke(false));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());
        try { if (!string.IsNullOrEmpty(Environment.ProcessPath)) ownedIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        icon = new Forms.NotifyIcon { Text = "华硕切换小工具", Icon = ownedIcon ?? SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }
    public void ShowThemeError(string message) => icon.ShowBalloonTip(3500, "昼夜主题", message, Forms.ToolTipIcon.Error);
    public void Dispose() { icon.Visible = false; icon.ContextMenuStrip?.Dispose(); icon.Dispose(); ownedIcon?.Dispose(); }
}

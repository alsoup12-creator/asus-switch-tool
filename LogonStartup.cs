using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AsusMonitor;

internal sealed record LogonStartupStatus(bool Enabled, bool ConfiguredCorrectly, string Message);

/// <summary>Owns only this user's uniquely named logon task. The caller handles errors and user feedback.</summary>
internal sealed class LogonStartup
{
    private const int MissingFile = unchecked((int)0x80070002);
    private const int InteractiveToken = 3, CreateOrUpdate = 6, LogonTrigger = 9, ExecAction = 0, Highest = 1;
    private const string Description = "AsusMonitor: launch this user's hardware monitor after sign-in.";
    private readonly string sid;
    private readonly string taskName;

    public LogonStartup()
    {
        using var identity = WindowsIdentity.GetCurrent();
        sid = identity.User?.Value ?? throw new InvalidOperationException("无法获取当前 Windows 用户身份。");
        taskName = "AsusHardwareMonitor-" + sid;
    }

    public LogonStartupStatus GetStatus(string executablePath)
    {
        dynamic service = Connect();
        dynamic folder = service.GetFolder(@"\");
        dynamic? registered = FindTask(folder);
        if (registered == null) return new(false, false, "开机自启动未开启。");
        dynamic definition = registered.Definition;
        if (!Owned(definition)) return new(false, false, "同名计划任务不属于本工具，未修改；请检查任务计划程序。");
        if (!(bool)registered.Enabled) return new(false, false, "开机自启动已关闭。");
        if ((int)definition.Principal.RunLevel != Highest) return new(false, false, "自启动任务未设置最高权限，请重新开启。");
        if ((int)definition.Principal.LogonType != InteractiveToken) return new(false, false, "自启动任务的登录方式不正确，请重新开启。");
        bool validAction = false;
        dynamic actions = definition.Actions;
        if ((int)actions.Count == 1)
        {
            dynamic action = actions.Item(1);
            if ((int)action.Type == ExecAction)
            {
                string actual = (string)action.Path;
                string arguments = (string)(action.Arguments ?? "");
                validAction = Path.IsPathFullyQualified(actual) && string.Equals(Path.GetFullPath(actual), Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase) && arguments.Trim() == "--startup";
            }
        }
        if (!validAction) return new(false, false, "自启动任务的程序位置或启动参数已变化，请重新开启。");
        dynamic triggers = definition.Triggers;
        bool validTrigger = false;
        for (int i = 1; i <= (int)triggers.Count; i++)
        {
            dynamic trigger = triggers.Item(i);
            if ((int)trigger.Type == LogonTrigger && (bool)trigger.Enabled && IsCurrentUser((string)trigger.UserId)) validTrigger = true;
        }
        if (!validTrigger) return new(false, false, "自启动任务没有当前用户的登录触发器，请重新开启。");
        if ((bool)definition.Settings.DisallowStartIfOnBatteries || (bool)definition.Settings.StopIfGoingOnBatteries)
            return new(false, false, "自启动任务的电池设置不正确，请重新开启。");
        return new(true, true, "已设置登录后自动启动监控。");
    }

    public void SetEnabled(bool enabled, string executablePath)
    {
        if (!Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath)) throw new FileNotFoundException("找不到监控程序，无法设置自启动。", executablePath);
        dynamic service = Connect();
        dynamic folder = service.GetFolder(@"\");
        dynamic? existing = FindTask(folder);
        if (existing is not null && !Owned(existing.Definition)) throw new InvalidOperationException("同名计划任务不属于本工具，未修改。");
        if (!enabled)
        {
            if (existing != null) folder.DeleteTask(taskName, 0);
            return;
        }

        dynamic task = service.NewTask(0);
        task.RegistrationInfo.Description = Description;
        task.Principal.UserId = sid;
        task.Principal.LogonType = InteractiveToken;
        task.Principal.RunLevel = Highest;
        task.Settings.Enabled = true;
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.ExecutionTimeLimit = "PT0S";
        task.Settings.MultipleInstances = 2;
        dynamic trigger = task.Triggers.Create(LogonTrigger);
        trigger.UserId = sid;
        trigger.Enabled = true;
        trigger.Delay = "PT10S";
        dynamic action = task.Actions.Create(ExecAction);
        action.Path = Path.GetFullPath(executablePath);
        action.Arguments = "--startup";
        action.WorkingDirectory = Path.GetDirectoryName(executablePath);
        folder.RegisterTaskDefinition(taskName, task, CreateOrUpdate, sid, null, InteractiveToken, null);
    }

    private bool Owned(dynamic definition) =>
        string.Equals((string)definition.RegistrationInfo.Description, Description, StringComparison.Ordinal) &&
        IsCurrentUser((string)definition.Principal.UserId);

    private bool IsCurrentUser(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (string.Equals(name, sid, StringComparison.OrdinalIgnoreCase)) return true;
        try { return string.Equals(((SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier))).Value, sid, StringComparison.OrdinalIgnoreCase); }
        catch (IdentityNotMappedException) { return false; }
        catch (SystemException) { return false; }
    }

    private dynamic? FindTask(dynamic folder)
    {
        try { return folder.GetTask(taskName); }
        catch (FileNotFoundException) { return null; }
        catch (COMException ex) when (ex.ErrorCode == MissingFile) { return null; }
    }

    private static dynamic Connect()
    {
        Type type = Type.GetTypeFromProgID("Schedule.Service", true) ?? throw new InvalidOperationException("任务计划程序不可用。");
        dynamic service = Activator.CreateInstance(type) ?? throw new InvalidOperationException("无法连接任务计划程序。");
        service.Connect();
        return service;
    }
}

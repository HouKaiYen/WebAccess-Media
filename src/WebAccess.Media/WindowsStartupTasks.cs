using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace WebAccess.Media;

public enum StartupMode
{
    Off,
    AtLogon,
    BeforeLogon
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsStartupTasks(string executable, string storage, string urls, Uri localAddress, string userSid)
{
    public const int SetupSucceeded = 0;
    public const int SetupFailed = 1;
    public const int SetupCancelled = 2;
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonPassword = 1;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskTriggerBoot = 8;
    private const int TaskTriggerLogon = 9;
    private const int TaskActionExec = 0;
    private const int FileNotFound = unchecked((int)0x80070002);
    private const string BootTaskPrefix = "WebAccess Media - 開機監控 (";
    private const string TrayTaskPrefix = "WebAccess Media - 登入通知區 (";

    public string InstanceId { get; } = HashId(
        $"{executable.ToUpperInvariant()}|{userSid}|{localAddress.Port.ToString(CultureInfo.InvariantCulture)}");
    public string ShutdownEvent => $@"Global\WebAccess.Media.Startup.{InstanceId}";
    public string TrayExecutable => Path.Combine(Path.GetDirectoryName(executable)!, "tray", "WebAccess.Media.Tray.exe");
    private string ScheduleId { get; } = HashId($"{executable.ToUpperInvariant()}|{userSid}");
    private string BootTask => $"{BootTaskPrefix}{ScheduleId})";
    private string TrayTask => $"{TrayTaskPrefix}{ScheduleId})";
    private string ServiceArguments => $"--urls {Quote(urls)} --Storage:Directory {Quote(storage)}";
    private string BootArguments => $"{ServiceArguments} --Startup:Background true";
    private string LogonArguments => $"{ServiceArguments} --Tray:Enabled true";
    private string TrayArguments => $"--watch-startup \"{localAddress.AbsoluteUri}\" {InstanceId}";

    public ProcessStartInfo CreateSetupProcess(StartupMode mode)
    {
        ProcessStartInfo start = new(TrayExecutable) { UseShellExecute = true, Verb = "runas" };
        start.ArgumentList.Add("--configure-startup");
        start.ArgumentList.Add(storage);
        start.ArgumentList.Add(urls);
        start.ArgumentList.Add(localAddress.AbsoluteUri);
        start.ArgumentList.Add(userSid);
        if (mode == StartupMode.AtLogon) start.ArgumentList.Add("--logon-only");
        return start;
    }

    public (StartupMode Mode, bool NeedsUpdate) ReadState()
    {
        dynamic folder = Connect();
        dynamic? background = FindTask(folder, BootTask);
        dynamic? tray = FindTask(folder, TrayTask);
        bool bootEnabled = background is not null && (bool)background.Enabled;
        bool trayEnabled = tray is not null && (bool)tray.Enabled;
        bool legacyEnabled = FindLegacyTasks((object)folder).Any(IsTaskEnabled);
        if (trayEnabled && MatchesAction(tray!, executable))
        {
            return (StartupMode.AtLogon, legacyEnabled || bootEnabled || !MatchesAction(tray!, executable, LogonArguments));
        }
        if (bootEnabled || trayEnabled || legacyEnabled)
        {
            return (StartupMode.BeforeLogon, legacyEnabled || !bootEnabled || !trayEnabled || !MatchesCurrentActions(background!, tray!));
        }
        return (StartupMode.Off, false);
    }

    public bool TrySetWithoutCredentials(bool enableAtLogon)
    {
        dynamic folder = Connect();
        dynamic? background = FindTask(folder, BootTask);
        dynamic? tray = FindTask(folder, TrayTask);
        if (enableAtLogon && (tray is null || !MatchesAction(tray, executable, LogonArguments)))
        {
            return false;
        }
        List<(object Task, bool Enabled)> changes = GetLegacyDisableChanges((object)folder);
        if (tray is not null) changes.Add((tray, enableAtLogon));
        if (background is not null) changes.Add((background, false));
        Stack<(object Task, bool Enabled)> applied = new();
        try
        {
            ApplyEnabledState(changes, applied);
        }
        catch
        {
            RestoreEnabledState(applied);
            throw;
        }
        return true;
    }

    public void Register(string account, string password) => Register((object)ConnectService(), account, password);

    public void RegisterLogonOnly() => RegisterLogonOnly((object)ConnectService());

    internal void RegisterLogonOnly(object scheduler) => Register(scheduler, null, null);

    internal void Register(object scheduler, string? account, string? password)
    {
        dynamic service = scheduler;
        dynamic folder = service.GetFolder(@"\");
        bool logonOnly = account is null;
        dynamic logon = CreateDefinition(service, TaskTriggerLogon, logonOnly ? executable : TrayExecutable,
            logonOnly ? LogonArguments : TrayArguments);
        logon.Triggers.Item(1).UserId = userSid;

        string acl = $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{userSid})";
        dynamic? previousTray = FindTask(folder, TrayTask);
        dynamic? previousDefinition = previousTray?.Definition;
        string? previousAcl = previousTray is null ? null : (string)previousTray.GetSecurityDescriptor(4);
        if (previousDefinition is not null) previousDefinition.Settings.Enabled = previousTray!.Enabled;
        List<(object Task, bool Enabled)> changes = GetLegacyDisableChanges((object)folder);
        if (logonOnly && FindTask(folder, BootTask) is object previousBoot) changes.Add((previousBoot, false));
        dynamic? boot = null;
        if (!logonOnly)
        {
            boot = CreateDefinition(service, TaskTriggerBoot, executable, BootArguments);
            boot.Triggers.Item(1).Delay = "PT20S";
        }
        Stack<(object Task, bool Enabled)> applied = new();
        bool trayRegistered = false;
        try
        {
            folder.RegisterTaskDefinition(TrayTask, logon, TaskCreateOrUpdate, userSid, null,
                TaskLogonInteractiveToken, acl);
            trayRegistered = true;
            ApplyEnabledState(changes, applied);
            // 開機任務最後才更新，避免前面的任務註冊失敗時中斷原本的監控。
            if (boot is not null)
            {
                folder.RegisterTaskDefinition(BootTask, boot, TaskCreateOrUpdate, account, password,
                    TaskLogonPassword, acl);
            }
        }
        catch
        {
            try
            {
                if (trayRegistered && previousDefinition is not null)
                {
                    folder.RegisterTaskDefinition(TrayTask, previousDefinition, TaskCreateOrUpdate, userSid, null,
                        TaskLogonInteractiveToken, previousAcl);
                }
                else if (trayRegistered)
                {
                    folder.DeleteTask(TrayTask, 0);
                }
            }
            finally
            {
                RestoreEnabledState(applied);
            }
            throw;
        }
    }

    private List<(object Task, bool Enabled)> GetLegacyDisableChanges(object folder) =>
        FindLegacyTasks(folder).Select(task => (Task: task, Enabled: false)).ToList();

    private static void ApplyEnabledState(List<(object Task, bool Enabled)> changes, Stack<(object Task, bool Enabled)> applied)
    {
        foreach ((object task, bool desired) in changes)
        {
            bool previous = IsTaskEnabled(task);
            if (previous == desired) continue;
            ((dynamic)task).Enabled = desired;
            applied.Push((task, previous));
        }
    }

    private static void RestoreEnabledState(Stack<(object Task, bool Enabled)> applied)
    {
        while (applied.TryPop(out (object Task, bool Enabled) change))
        {
            ((dynamic)change.Task).Enabled = change.Enabled;
        }
    }

    private IEnumerable<object> FindLegacyTasks(dynamic folder)
    {
        foreach (dynamic task in folder.GetTasks(1))
        {
            string name = task.Name;
            string? path = name.StartsWith(BootTaskPrefix, StringComparison.Ordinal) && name != BootTask ? executable
                : name.StartsWith(TrayTaskPrefix, StringComparison.Ordinal) && name != TrayTask ? TrayExecutable : null;
            if (path is null || !name.EndsWith(')') || name.Length - name.LastIndexOf('(') != 18 ||
                !name.Substring(name.Length - 17, 16).All(Uri.IsHexDigit))
            {
                continue;
            }

            dynamic definition = task.Definition;
            if ((int)definition.Actions.Count != 1)
            {
                continue;
            }
            dynamic action = definition.Actions.Item(1);
            if ((int)action.Type == TaskActionExec &&
                (string.Equals((string)action.Path, path, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(TrayTaskPrefix, StringComparison.Ordinal) &&
                    string.Equals((string)action.Path, executable, StringComparison.OrdinalIgnoreCase)) &&
                IsCurrentAccount((string)definition.Principal.UserId))
            {
                yield return task;
            }
        }
    }

    private bool IsCurrentAccount(string account)
    {
        if (string.Equals(account, userSid, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value == userSid;
        }
        catch (Exception error) when (error is IdentityNotMappedException or ArgumentException)
        {
            return false;
        }
    }

    private bool MatchesCurrentActions(dynamic background, dynamic tray) =>
        MatchesAction(background, executable, BootArguments) && MatchesAction(tray, TrayExecutable, TrayArguments);

    private static bool IsTaskEnabled(object task) => (bool)((dynamic)task).Enabled;
    private static string HashId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    private static dynamic CreateDefinition(dynamic service, int trigger, string path, string arguments)
    {
        dynamic definition = service.NewTask(0);
        definition.RegistrationInfo.Description = "WebAccess Media 可攜版自動啟動";
        definition.Settings.ExecutionTimeLimit = "PT0S";
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.StartWhenAvailable = true;
        definition.Settings.MultipleInstances = 2;
        definition.Settings.Enabled = true;
        definition.Principal.RunLevel = 0;
        definition.Triggers.Create(trigger);
        dynamic action = definition.Actions.Create(TaskActionExec);
        action.Path = path;
        action.Arguments = arguments;
        action.WorkingDirectory = Path.GetDirectoryName(path);
        return definition;
    }

    private static bool MatchesAction(dynamic task, string path, string? arguments = null)
    {
        dynamic actions = task.Definition.Actions;
        if ((int)actions.Count != 1) return false;
        dynamic action = actions.Item(1);
        return (int)action.Type == TaskActionExec &&
            string.Equals((string)action.Path, path, StringComparison.OrdinalIgnoreCase) &&
            (arguments is null || string.Equals((string)action.Arguments, arguments, StringComparison.Ordinal));
    }

    private static string Quote(string value)
    {
        int trailingSlashes = value.Length - value.TrimEnd('\\').Length;
        return $"\"{value}{new string('\\', trailingSlashes)}\"";
    }

    private static dynamic Connect() => ConnectService().GetFolder(@"\");

    private static dynamic ConnectService()
    {
        Type type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    private static dynamic? FindTask(dynamic folder, string name)
    {
        try
        {
            return folder.GetTask(name);
        }
        catch (Exception error) when ((error is COMException or FileNotFoundException) && error.HResult == FileNotFound)
        {
            return null;
        }
    }
}

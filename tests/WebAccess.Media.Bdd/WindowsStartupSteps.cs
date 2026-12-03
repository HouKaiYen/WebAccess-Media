using System.Dynamic;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Reqnroll;
using WebAccess.Media;

[Binding]
public sealed class WindowsStartupSteps
{
    [Test]
    public void SavingBeforeLogonAlwaysRequiresCredentialSetup()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.That(WebAccess.Media.Pages.StartupModel.TryConfigureWithoutPrompt(null!, StartupMode.BeforeLogon), Is.False);
    }

    private object _originalBoot = null!;
    private object _originalTray = null!;
    private object _boot = null!;
    private object _tray = null!;

    [Given("Windows 已有可用的開機與登入排程")]
    public void GivenExistingTasks()
    {
        _boot = _originalBoot = CreateDefinition();
        _tray = _originalTray = CreateDefinition();
    }

    [When("更新排程時「(.*)」註冊失敗")]
    public void WhenTaskRegistrationFails(string failingTask)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("這個情境驗證 Windows 排程更新。");
            return;
        }
        WindowsStartupTasks tasks = new(@"C:\Test\WebAccess.Media.exe", @"C:\Test\data", "http://localhost:3008",
            new Uri("http://localhost:3008"), "S-1-5-21-1-2-3-1000");
        dynamic scheduler = new ExpandoObject();
        dynamic folder = new ExpandoObject();
        dynamic registeredTray = new ExpandoObject();
        registeredTray.Definition = _originalTray;
        registeredTray.Enabled = true;
        registeredTray.GetSecurityDescriptor = (Func<int, string>)(_ => "D:P");
        scheduler.GetFolder = (Func<string, object>)(_ => (object)folder);
        scheduler.NewTask = (Func<int, object>)(_ => CreateDefinition());
        folder.GetTask = (Func<string, object>)(_ => (object)registeredTray);
        folder.GetTasks = (Func<int, object[]>)(_ => Array.Empty<object>());
        Action<string, object, int, string, string?, int, string?> register = (name, definition, _, _, _, _, _) =>
        {
            if (name.Contains(failingTask, StringComparison.Ordinal))
                throw new COMException("測試排程註冊失敗。");
            if (name.Contains("開機監控", StringComparison.Ordinal)) _boot = definition;
            else _tray = definition;
        };
        folder.RegisterTaskDefinition = register;

        Assert.Throws<COMException>(() =>
        {
            if (OperatingSystem.IsWindows()) tasks.Register((object)scheduler, "test", "");
        });
    }

    [Then("原有的開機與登入排程保持啟用")]
    public void ThenOriginalTasksAreEnabled()
    {
        Assert.That(_boot, Is.SameAs(_originalBoot));
        Assert.That(_tray, Is.SameAs(_originalTray));
        Assert.That((bool)((dynamic)_boot).Settings.Enabled, Is.True);
        Assert.That((bool)((dynamic)_tray).Settings.Enabled, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LogonStartupDoesNotUsePasswordAndKeepsBootTaskOnRegistrationFailure(bool fails)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("需要 Windows 排程模式。");
            return;
        }
        WindowsStartupTasks tasks = new(@"C:\Test\WebAccess.Media.exe", @"C:\Test\data", "http://localhost:3008",
            new Uri("http://localhost:3008"), "S-1-5-21-1-2-3-1000");
        dynamic scheduler = new ExpandoObject();
        dynamic folder = new ExpandoObject();
        dynamic previousBoot = new ExpandoObject();
        dynamic previousTray = new ExpandoObject();
        previousBoot.Enabled = true;
        previousTray.Definition = CreateDefinition();
        previousTray.Enabled = true;
        previousTray.GetSecurityDescriptor = (Func<int, string>)(_ => "D:P");
        scheduler.GetFolder = (Func<string, object>)(_ => (object)folder);
        scheduler.NewTask = (Func<int, object>)(_ => CreateDefinition());
        folder.GetTask = (Func<string, object>)(name => name.Contains("開機監控") ? (object)previousBoot : previousTray);
        folder.GetTasks = (Func<int, object[]>)(_ => []);

        int registrations = 0;
        Action<string, object, int, string, string?, int, string?> register = (name, definition, _, sid, password, logonType, _) =>
        {
            registrations++;
            Assert.That(name, Does.Contain("登入通知區"));
            Assert.That((bool)previousBoot.Enabled, Is.True);
            Assert.That(logonType, Is.EqualTo(3));
            Assert.That(password, Is.Null);
            Assert.That(sid, Is.EqualTo("S-1-5-21-1-2-3-1000"));
            dynamic task = definition;
            object action = task.Actions.Item(1);
            Assert.That((string)((dynamic)action).Path, Is.EqualTo(@"C:\Test\WebAccess.Media.exe"));
            Assert.That((string)((dynamic)action).Arguments, Is.EqualTo(
                "--urls \"http://localhost:3008\" --Storage:Directory \"C:\\Test\\data\" --Tray:Enabled true"));
            if (fails) throw new COMException("測試排程註冊失敗。");
        };
        folder.RegisterTaskDefinition = register;

        if (fails)
        {
            Assert.Throws<COMException>(() =>
            {
                if (OperatingSystem.IsWindows()) tasks.RegisterLogonOnly((object)scheduler);
            });
        }
        else
        {
            tasks.RegisterLogonOnly((object)scheduler);
        }

        Assert.That(registrations, Is.EqualTo(1));
        Assert.That((bool)previousBoot.Enabled, Is.EqualTo(fails));
    }

    private static object CreateDefinition()
    {
        dynamic definition = new ExpandoObject();
        dynamic trigger = new ExpandoObject();
        dynamic action = new ExpandoObject();
        definition.RegistrationInfo = new ExpandoObject();
        definition.Settings = new ExpandoObject();
        definition.Settings.Enabled = true;
        definition.Principal = new ExpandoObject();
        definition.Triggers = new ExpandoObject();
        definition.Triggers.Create = (Func<int, object>)(_ => (object)trigger);
        definition.Triggers.Item = (Func<int, object>)(_ => (object)trigger);
        definition.Actions = new ExpandoObject();
        definition.Actions.Create = (Func<int, object>)(_ => (object)action);
        definition.Actions.Item = (Func<int, object>)(_ => (object)action);
        return definition;
    }
}

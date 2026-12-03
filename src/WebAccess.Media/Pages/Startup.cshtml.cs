using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace WebAccess.Media.Pages;

public sealed class StartupModel(IServer server, IConfiguration configuration, ILogger<StartupModel> logger) : PageModel
{
    public bool IsAvailable { get; private set; }
    public StartupMode Mode { get; private set; }
    public bool NeedsUpdate { get; private set; }
    [TempData] public string? Feedback { get; set; }

    public void OnGet()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            WindowsStartupTasks? tasks = WindowsTrayLauncher.GetStartupTasks(
                server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [], configuration["Storage:Directory"]!);
            if (tasks is not null && System.IO.File.Exists(tasks.TrayExecutable))
            {
                (Mode, NeedsUpdate) = tasks.ReadState();
                IsAvailable = true;
            }
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "無法讀取 Windows 工作排程。");
            Feedback ??= "無法讀取 Windows 工作排程。";
        }
    }

    public async Task<IActionResult> OnPostSaveAsync(StartupMode? mode, bool refreshCredentials)
    {
        if (!OperatingSystem.IsWindows())
        {
            return RedirectToPage();
        }
        if (!ModelState.IsValid || mode is null || !Enum.IsDefined(mode.Value))
        {
            Feedback = "請選擇啟動方式。";
            return RedirectToPage();
        }
        StartupMode requested = refreshCredentials ? StartupMode.BeforeLogon : mode.Value;
        try
        {
            WindowsStartupTasks? tasks = WindowsTrayLauncher.GetStartupTasks(
                server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [], configuration["Storage:Directory"]!);
            if (tasks is null || !System.IO.File.Exists(tasks.TrayExecutable))
            {
                Feedback = "請在完整的 Windows 可攜套件中操作。";
            }
            else if (!refreshCredentials && TryConfigureWithoutPrompt(tasks, requested))
            {
                Feedback = SavedMessage(requested);
            }
            else if (!Environment.UserInteractive || configuration.GetValue<bool>("Startup:Background"))
            {
                Feedback = "目前服務在背景執行，無法顯示 Windows 驗證視窗。請從通知區結束 WebAccess Media，再在桌面開啟 WebAccess.Media.exe 後儲存。";
            }
            else
            {
                using Process? setup = Process.Start(tasks.CreateSetupProcess(requested));
                if (setup is not null)
                {
                    await setup.WaitForExitAsync(HttpContext.RequestAborted);
                }
                Feedback = setup?.ExitCode switch
                {
                    WindowsStartupTasks.SetupSucceeded => refreshCredentials ? "已更新開機排程的 Windows 登入憑證。" : SavedMessage(requested),
                    WindowsStartupTasks.SetupCancelled => "已取消 Windows 帳號驗證。",
                    _ => requested == StartupMode.AtLogon
                        ? "無法建立登入後啟動排程。請確認目前帳號有權管理工作排程。"
                        : "無法建立開機排程。請確認 Windows 登入密碼與帳號的批次登入權限後再試。"
                };
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            Feedback = "已取消 Windows 管理員授權。";
        }
        catch (Exception error) when (error is COMException or Win32Exception or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "無法變更開機自動啟動。");
            Feedback = "無法變更 Windows 排程。請確認這個帳號有權管理 WebAccess Media 的工作排程。";
        }
        return RedirectToPage();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static bool TryConfigureWithoutPrompt(WindowsStartupTasks tasks, StartupMode mode)
    {
        if (mode == StartupMode.BeforeLogon) return false;
        if (mode == StartupMode.Off) return tasks.TrySetWithoutCredentials(enableAtLogon: false);
        try
        {
            if (!tasks.TrySetWithoutCredentials(enableAtLogon: true)) tasks.RegisterLogonOnly();
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or COMException { HResult: unchecked((int)0x80070005) })
        {
            return false;
        }
    }

    private static string SavedMessage(StartupMode mode) => mode switch
    {
        StartupMode.AtLogon => "已設定登入 Windows 後自動啟動服務和通知區圖示。下次登入時生效。",
        StartupMode.BeforeLogon => "已設定開機後、登入前自動啟動監控。",
        _ => "已關閉自動啟動。"
    };
}

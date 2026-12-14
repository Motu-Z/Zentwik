using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Zentwik.Core.Services;
using Zentwik.UI.Services;
using Zentwik.UI.ViewModels;

namespace Zentwik.UI;

/// <summary>应用入口。</summary>
public partial class App : Application
{
    // WinExe 没有自带控制台。
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private const int ATTACH_PARENT_PROCESS = -1;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 换过数据位置后的自我重启：旧实例还在释放单实例闸门，抢早了新进程会立刻退出。
        string? delayArg = e.Args.FirstOrDefault(a => a.StartsWith("--restart-delay=", StringComparison.Ordinal));
        if (delayArg is not null &&
            int.TryParse(delayArg["--restart-delay=".Length..], out int restartDelayMs) &&
            restartDelayMs is > 0 and <= 5000)
        {
            System.Threading.Thread.Sleep(restartDelayMs);
        }

        // 桌面右键与快捷方式都可能被连点：第二个进程只负责把已有窗口叫到前面。
        bool diagnosticMode = IsDiagnosticMode(e.Args);

        if (!diagnosticMode && !Services.SingleInstanceGate.TryTakeOwnership())
        {
            Shutdown(0);
            return;
        }

        // 全局禁用原生虚线焦点框。
        FocusVisualKiller.Initialize();

        // 让 Win32 原生控件（消息框、滚动条）跟随应用深浅色。
        Zentwik.Core.Helpers.NativeMenuTheme.Apply(
            dark: !Zentwik.Core.Helpers.SystemAppearance.IsAppLight());

        // 配置与日志放哪里，必须在任何读写之前定下来。
        // 放在这里而不是 MainWindow 里：那边一构造就会读主题、界面状态，
        // 等用户选完再改就来不及了。
        if (!diagnosticMode)
        {
            // 询问窗关掉时程序里还没有任何窗口，
            // 默认的 OnLastWindowClose 会顺手把进程结束掉。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Services.DataLocationGate.EnsureDecided();
        }

        // 外壳状态（诊断用）
        // --worker=offline: 把左下角的 Worker 状态灯切成断开态，用来核对两种外观。
        string? workerArg = e.Args.FirstOrDefault(a => a.StartsWith("--worker="));
        if (workerArg is not null &&
            workerArg["--worker=".Length..].Equals("offline", StringComparison.OrdinalIgnoreCase))
        {
            ViewModels.WorkerStatus.Instance.IsConnected = false;
            ViewModels.WorkerStatus.Instance.IsElevated = false;
            Services.WorkerBridge.ForcedOffline = true;
        }

        // 诊断模式不拉起后台服务。
        if (e.Args.Any(a => a is "--screenshot" or "--trayicons"))
        {
            Services.WorkerBridge.AllowAutoStart = false;
        }

        // 侧栏展开态（诊断用）
        // --sidebar=expanded: 以展开态启动，用来核对 220 宽的外观。
        string? sidebarArg = e.Args.FirstOrDefault(a => a.StartsWith("--sidebar=", StringComparison.Ordinal));
        if (sidebarArg is not null &&
            sidebarArg["--sidebar=".Length..].Equals("expanded", StringComparison.OrdinalIgnoreCase))
        {
            ViewModels.ShellState.Instance.IsExpanded = true;
        }

        // 正常启动读回界面设置；诊断模式不写用户配置。
        if (Services.WorkerBridge.AllowAutoStart)
        {
            ViewModels.AppSettings.Instance.Load();

            // 外观偏好（主题模式 / 强调色）也跟着一起落盘；
            // 诊断模式的取色与切主题不该覆盖用户的选择。
            AppThemeService.Instance.PersistenceEnabled = true;

            // 入口开关：换过目录后注册表里的命令会失效，正常启动对齐一次。
            DesktopContextMenuService.Sync(UiEntrySettings.DesktopMenu);
        }

        // 依赖组的关闭态（诊断用）。
        string? offArg = e.Args.FirstOrDefault(a => a.StartsWith("--off=", StringComparison.Ordinal));
        if (offArg is not null)
        {
            foreach (string flag in offArg["--off=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                switch (flag.Trim().ToLowerInvariant())
                {
                    case "startup":
                        ViewModels.AppSettings.Instance.Startup = ViewModels.StartupBehavior.None;
                        break;
                    case "scenes":
                        ViewModels.ScenariosViewModel.StartWithAutoSwitchOff = true;
                        break;
                }
            }
        }

        // 进程列表压测（诊断用）
        // --procs=N: 在默认占位进程之外再铺 N 条，用来验证列表虚拟化。
        string? procsArg = e.Args.FirstOrDefault(a => a.StartsWith("--procs="));
        if (procsArg is not null &&
            int.TryParse(procsArg["--procs=".Length..], out int bulkCount) &&
            bulkCount > 0)
        {
            ViewModels.ProcessViewModel.BulkSeedCount = bulkCount;
        }

        // 核心数量（诊断用）
        // --cores=N: 改调校页的核心格子数量，用来验证换行规则。
        string? coresArg = e.Args.FirstOrDefault(a => a.StartsWith("--cores="));
        if (coresArg is not null &&
            int.TryParse(coresArg["--cores=".Length..], out int coreCount) &&
            coreCount > 0)
        {
            ViewModels.TuningViewModel.SeedCoreCount = coreCount;
        }

        // SMU 不可用态（诊断用）
        // --smu=off: 强制调校页进入「整页不可用」，用来验遮罩与禁用。
        if (e.Args.Contains("--smu=off"))
        {
            ViewModels.TuningViewModel.ForceSmuOffline = true;
        }

        // 离屏截图与自检：业务页不发起 IPC。
        if (e.Args.Contains("--screenshot"))
        {
            ViewModels.PlanHub.SuppressWorkerInit = true;
            ViewModels.PowerViewModel.SuppressWorkerInit = true;
            ViewModels.ProcessViewModel.SuppressWorkerInit = true;
            ViewModels.ScenariosViewModel.SuppressWorkerInit = true;
            ViewModels.LogsViewModel.SuppressWorkerInit = true;
        }

        // 场景页编辑器的展开态截图没有鼠标点不出来，用开关直接摊开。
        if (e.Args.Contains("--editor"))
        {
            ViewModels.ScenariosViewModel.StartWithEditorOpen = true;
        }

        // 附带「进程退出」触发，用来核对调度块置灰的样子。
        if (e.Args.Contains("--trigger-exit"))
        {
            ViewModels.ScenariosViewModel.StartWithExitTrigger = true;
        }

        // 调校页只在截图时抑制：它的自检断言（切方案后换值）要走到刷新路径上。
        if (e.Args.Contains("--screenshot"))
        {
            ViewModels.TuningViewModel.SuppressWorkerInit = true;
        }

#if DEBUG
        // 托盘位图生成（诊断用）：后台服务没有 WPF 渲染路径，图标在这里预渲染好再内嵌。
        if (e.Args.Contains("--trayicons"))
        {
            AttachConsole(ATTACH_PARENT_PROCESS);

            AppThemeService.Instance.Initialize();

            int iconIndex = Array.FindIndex(e.Args, a => a == "--trayicons");
            string? iconDir = iconIndex + 1 < e.Args.Length && !e.Args[iconIndex + 1].StartsWith("--")
                ? e.Args[iconIndex + 1]
                : System.IO.Path.GetTempPath();

            (string dark, string light) = TrayIconAssets.Write(iconDir);

            Console.WriteLine($"trayicons: dark  = {dark} ({new System.IO.FileInfo(dark).Length} 字节)");
            Console.WriteLine($"trayicons: light = {light} ({new System.IO.FileInfo(light).Length} 字节)");
            Console.Out.Flush();

            Shutdown(0);
            return;
        }
#endif

#if DEBUG
        // 数据搬移自检（诊断用）：搬移会动真文件，没有窗口可点，只能开个开关跑一遍。
        int moveIndex = Array.FindIndex(e.Args, a => a == "--move-data");
        if (moveIndex >= 0)
        {
            AttachConsole(ATTACH_PARENT_PROCESS);

            string? moveTarget = moveIndex + 1 < e.Args.Length && !e.Args[moveIndex + 1].StartsWith("--")
                ? e.Args[moveIndex + 1]
                : null;

            bool moved = Services.DataLocationMover.TryApply(
                Zentwik.Core.Helpers.DataLocationKind.Custom, moveTarget, out bool changed, out string moveError);

            Console.WriteLine(
                $"move: ok={moved} changed={changed} root={Services.DataLocationMover.CurrentRoot} error={moveError}");
            Console.Out.Flush();

            Shutdown(0);
            return;
        }
#endif

#if DEBUG
        // 首次启动询问窗的离屏截图（诊断用）：它正常只在「没问过」时出现，
        // 跑一次就落了记录，之后再也拍不到。
        int locationShotIndex = Array.FindIndex(e.Args, a => a == "--shot-location");
        if (locationShotIndex >= 0)
        {
            string nextArg = locationShotIndex + 1 < e.Args.Length ? e.Args[locationShotIndex + 1] : string.Empty;
            string shotPath = !string.IsNullOrEmpty(nextArg) && !nextArg.StartsWith("--")
                ? nextArg
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "zentwik-location.png");

            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            AppThemeService.Instance.Initialize();

            string? shotTheme = e.Args.FirstOrDefault(a => a.StartsWith("--theme="));
            if (shotTheme is not null)
            {
                AppThemeService.Instance.SetThemeMode(
                    shotTheme["--theme=".Length..].Equals("light", StringComparison.OrdinalIgnoreCase)
                        ? AppTheme.Light : AppTheme.Dark);
            }

            var locationShot = new Views.DataLocationWindow(
                Zentwik.Core.Helpers.AppDataRoot.SuggestedKind,
                changeMode: e.Args.Contains("--change"));

            // SizeToContent 下 Width/Height 是 NaN，得先真布局一次才量得到实际尺寸。
            locationShot.Show();
            locationShot.UpdateLayout();

            ScreenshotHelper.Capture(locationShot, shotPath);
            locationShot.Close();

            Shutdown(0);
            return;
        }
#endif

        // 关闭时退出进程（避免后台线程残留）
        ShutdownMode = ShutdownMode.OnMainWindowClose;

        var window = new MainWindow();
        MainWindow = window;

        // 界面总是带窗口启动：托盘归后台服务，开机自启的托盘形态不再拉起界面。
        window.Show();

        // 第二个实例发来的「显示窗口」与后台服务的「退出」都由主实例接住。
        if (!diagnosticMode)
        {
            Services.SingleInstanceGate.Listen(
                () => BringToFront(window),
                () => window.CloseForWorkerExit());
        }

#if DEBUG
        // 离屏截图模式。
        int shotIndex = Array.FindIndex(e.Args, a => a == "--screenshot");
        if (shotIndex >= 0)
        {
            // 紧跟其后的若还是开关（--page=… / --theme=…），说明没给输出路径，
            // 不能把开关本身当文件名写进当前工作目录。
            string next = shotIndex + 1 < e.Args.Length ? e.Args[shotIndex + 1] : string.Empty;
            string outPath = !string.IsNullOrEmpty(next) && !next.StartsWith("--")
                ? next
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "zentwik-shot.png");

            // 主题可通过 --theme=light|dark 指定
            string? themeArg = e.Args.FirstOrDefault(a => a.StartsWith("--theme="));
            if (themeArg is not null)
            {
                var mode = themeArg["--theme=".Length..].Equals("light", StringComparison.OrdinalIgnoreCase)
                    ? AppTheme.Light : AppTheme.Dark;
                AppThemeService.Instance.SetThemeMode(mode);
            }

            // 可选：--page=Misc|Tuning|Process|Scenarios|Behavior|Logs 指定要渲染的页面
            string? pageArg = e.Args.FirstOrDefault(a => a.StartsWith("--page="));
            if (pageArg is not null)
            {
                window.NavigateTo(pageArg["--page=".Length..]);
            }

            // 可选：--size=1180x1400 指定离屏渲染尺寸。
            string? sizeArg = e.Args.FirstOrDefault(a => a.StartsWith("--size="));
            if (sizeArg is not null)
            {
                string[] parts = sizeArg["--size=".Length..].Split('x', 'X');

                if (parts.Length == 2 &&
                    double.TryParse(parts[0], out double shotWidth) &&
                    double.TryParse(parts[1], out double shotHeight))
                {
                    window.Width = shotWidth;
                    window.Height = shotHeight;
                }
            }

            // 可选：--accent=system|custom 指定色彩模式
            string? accentArg = e.Args.FirstOrDefault(a => a.StartsWith("--accent="));
            if (accentArg is not null)
            {
                AppThemeService.Instance.SetAccentMode(
                    accentArg["--accent=".Length..].Equals("system", StringComparison.OrdinalIgnoreCase)
                        ? AccentSource.System
                        : AccentSource.Custom);
            }

            // 可选：--scroll=bottom 把页面滚到底后再拍（拍折叠线以下的内容）
            bool scrollToBottom = e.Args.Contains("--scroll=bottom");

            window.Dispatcher.InvokeAsync(() =>
            {
                if (scrollToBottom)
                {
                    // 必须先跑一次布局：ScrollViewer 的 Extent（内容总高）
                    // 要等布局算完才有值，否则 ScrollToEnd 是个空操作。
                    window.UpdateLayout();
                    window.ScrollPageToEnd();
                    window.UpdateLayout();
                }

                // --sidebar=expanded 时把过渡动画跳过，直接拍展开完成的样子
                if (e.Args.Any(a => a.StartsWith("--sidebar=", StringComparison.Ordinal)))
                {
                    window.SnapSidebar();
                }

                if (e.Args.Contains("--profile"))
                {
                    window.NavigateTo("Scenarios");
                    window.UpdateLayout();
                }

                // --dirty : 把页面推进「有未保存改动」状态后再拍。
                // 调校页底部操作条只在 IsDirty 时出现，不触发就永远拍不到。
                if (e.Args.Contains("--dirty")
                    && window.ContentHost.Content is System.Windows.FrameworkElement dirtyPage)
                {
                    switch (dirtyPage.DataContext)
                    {
                        case ViewModels.TuningViewModel tuningVm:
                            // 页面还没 Loaded 时脏标记是冻结的，改一格不会留下痕迹 ——
                            // 先解冻，否则这个参数拍不到「未保存」的样子。
                            tuningVm.FreezeDirty = false;
                            tuningVm.CoreMargins[0].IncrementCommand.Execute(null);
                            break;

                        case ViewModels.PowerViewModel powerVm:
                            powerVm.Epp = Math.Min(100, powerVm.Epp + 5);
                            break;
                    }

                    window.UpdateLayout();
                }

                // --mask : 打开右栏「自定义掩码」页签并进编辑器后再拍。
                if (e.Args.Contains("--masklist"))
                {
                    window.OpenMaskManager();
                    window.UpdateLayout();
                }
                else if (e.Args.Contains("--mask"))
                {
                    window.OpenMaskManager();
                    window.OpenMaskEditor();
                    window.UpdateLayout();
                }

                // --toast : 触发一次全局 Toast 后再拍（诊断用）。
                if (e.Args.Contains("--toast"))
                {
                    ViewModels.ToastService.Instance.Show(
                        "规则已保存，并对 2 个正在运行的进程立即生效（steam.exe 绑定到 CCD1）");
                    window.UpdateLayout();
                }

                // --confirm : 打开危险操作确认叠层后再拍（诊断用）。
                if (e.Args.Contains("--confirm"))
                {
                    new ViewModels.AdvancedViewModel().ClearAllCommand.Execute(null);
                    window.UpdateLayout();
                }

                // --tooltip : 额外叠加一个 ToolTip 预览（Popup 拍不到，只能这样验）
                if (e.Args.Contains("--popover"))
                {
                    ScreenshotHelper.CaptureWithPopover(window, outPath);
                }
                else if (e.Args.Contains("--tooltip"))
                {
                    ScreenshotHelper.CaptureWithTooltip(window, outPath);
                }
                else
                {
                    ScreenshotHelper.Capture(window, outPath);
                }

                // --traymenu : 额外输出托盘菜单与托盘图标的离屏渲染
                if (e.Args.Contains("--traymenu"))
                {
                    ScreenshotHelper.CaptureTrayIcon(outPath);
                }

                Shutdown(0);
            });
        }
#endif
    }

    private static void BringToFront(MainWindow window)
    {
        window.Show();

        if (window.WindowState == WindowState.Minimized)
        {
            System.Windows.SystemCommands.RestoreWindow(window);
        }

        window.Activate();
    }

    /// <summary>诊断参数下不参与单实例：自检与截图要能同时跑多个进程。</summary>
    private static bool IsDiagnosticMode(string[] args) =>
        args.Any(a => a is "--screenshot" or "--trayicons" or "--shot-location" or "--move-data");

}

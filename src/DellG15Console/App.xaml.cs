using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace DellG15Console;

public partial class App : Application
{
    private static readonly string LogDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DellG15Console");

    private static Mutex? _instanceMutex;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);

    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 录制管线隔离子进程（路线丙）：同一 exe 以 --rec-child 拉起，在独立干净进程内
        // 完成 libobs 初始化 + 原生 WASAPI 采集 + 出片；不拉起主窗口/提权/传感器。
        if (e.Args.Any(a => string.Equals(a, "--rec-child", StringComparison.OrdinalIgnoreCase)))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int code = Services.RecChildHost.Run(e.Args);
            Services.LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] Run 返回 code={code} runMs={sw.ElapsedMilliseconds}\n");
            // 一次性子进程：成片已在 obs.Stop 排空写盘、录制图也已 Dispose，
            // 不必再走 WPF Application.Shutdown/Dispatcher 的优雅退出流程（实测该段会多滞留约 5s，
            // 多为遗留原生线程/消息循环收尾）。直接强制退出，由 OS 回收剩余原生资源。
            Environment.Exit(code);
            return;
        }

        // 清单是 asInvoker（图标才没有盾牌），真正需要权限时在这里自己提一次。
        // 必须在单实例锁之前：提权后的新进程才是唯一的"正主"。
        if (!IsElevated())
        {
            if (RelaunchElevated(e.Args))
            {
                Shutdown(0);
                return;
            }
            // 用户在 UAC 上点了"否"：以只读模式继续跑
        }

        // 只允许一个实例：两个实例同时抢 EC 会让档位互相打架
        _instanceMutex = new Mutex(true, @"Local\DellG15Console.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            ActivateExistingInstance();
            Shutdown(0);
            return;
        }

        // 自更新重启时带 --manifest <清单地址>：新版启动后把清单地址记进设置，下次检查直接用它
        AdoptManifestUrl(e.Args);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            RecordError("AppDomain", args.ExceptionObject as Exception);
            // 后台线程致命崩溃：进程马上要没了，先撤托盘图标 + 散热回默认，别留幽灵图标和激进档位
            try { (MainWindow as MainWindow)?.EmergencyCleanup(); } catch { }
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            RecordError("Task", args.Exception);
            args.SetObserved();
        };

        // 不用 StartupUri：提权壳进程、重复实例都要在上面的检查里 Shutdown，绝不能让框架
        // 抢先按 StartupUri 实例化主窗口，白跑一整套 VM/WMI/传感器/诊断初始化。只有通过全部
        // 检查的正主进程在这里显式建窗口并显示。
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private static bool RelaunchElevated(string[] args)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            var info = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);

            Process.Start(info);
            return true;
        }
        catch (Win32Exception)
        {
            // 1223 = 用户在 UAC 对话框上点了取消
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void ActivateExistingInstance()
    {
        // 正主可能藏在托盘里：MainWindowHandle 对隐藏窗口是 0，先广播一条消息让它自己把窗口放出来
        try
        {
            var message = RegisterWindowMessage("DellG15Console.ShowWindow");
            if (message != 0) PostMessage(HwndBroadcast, message, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // 广播失败再走下面的句柄激活
        }

        try
        {
            var current = Process.GetCurrentProcess();
            foreach (var process in Process.GetProcessesByName(current.ProcessName))
            {
                if (process.Id == current.Id) continue;
                var handle = process.MainWindowHandle;
                if (handle == IntPtr.Zero) continue;

                ShowWindow(handle, 9); // SW_RESTORE
                SetForegroundWindow(handle);
                break;
            }
        }
        catch
        {
            // 激活失败不影响退出，用户手动点任务栏即可
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        RecordError("UI", e.Exception);

        // 主窗口还没建起来就崩了（例如 XAML 解析失败）：继续挂着只会变成"进程在但没界面"，
        // 直接退出让日志说话。
        if (MainWindow is null || !MainWindow.IsLoaded)
        {
            try { (MainWindow as MainWindow)?.EmergencyCleanup(); } catch { }
            Shutdown(1);
            return;
        }

        // 收托盘藏在后台时不弹模态框：框挂在隐藏窗口上用户看不到，还会阻塞 UI 消息循环，
        // 导致键盘钩子与后台定时器一起假死。只记日志，单次异常不杀窗口。
        if (!MainWindow.IsVisible)
        {
            e.Handled = true;
            return;
        }

        MessageBox.Show(
            "出现未处理的异常，已记录日志：\n" + LogDirectory + "\n\n" + e.Exception.Message,
            "G 控制台",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        // 已加载后的单次 UI 异常不应该直接杀掉窗口
        e.Handled = true;
    }

    private static void AdoptManifestUrl(string[] args)
    {
        try
        {
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], "--manifest", StringComparison.OrdinalIgnoreCase)) continue;

                var url = args[i + 1].Trim();
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    DellG15Console.Services.AppSettings.Current.UpdateManifestUrl = url;
                    DellG15Console.Services.AppSettings.Current.Save();
                }
                break;
            }
        }
        catch
        {
            // 记不进去不影响本次启动
        }
    }

    /// <summary>后台线程 / 兜底路径记录一条错误到 error.log；异常为空时不落盘。</summary>
    public static void RecordError(string source, Exception? exception)
    {
        if (exception is null) return;

        Services.LogWriter.Append("error.log",
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {exception}{Environment.NewLine}{Environment.NewLine}");
    }
}
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DellG15Console.Services;
using DellG15Console.ViewModels;

namespace DellG15Console;

public partial class MainWindow : Window
{
    private const int SwRestore = 9;
    private const int WmActivateApp = 0x001C;

    /// <summary>
    /// 第二次启动时，用这条广播消息把已经藏在托盘里的窗口叫出来（隐藏窗口同样能收到 HWND_BROADCAST）。
    /// </summary>
    private static readonly int ShowWindowMessage = RegisterWindowMessage("DellG15Console.ShowWindow");

    private readonly MainViewModel _viewModel;
    private readonly bool _silentStart;

    private TrayIcon? _tray;
    private HwndSource? _source;
    private bool _exitRequested;
    private bool _trayTipShown;
    private ContextMenu? _trayMenu;
    private System.Windows.Threading.DispatcherTimer? _trayMenuPoll;

    public MainWindow()
    {
        InitializeComponent();

        FitToWorkArea();
        RestoreWindowGeometry();

        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _viewModel.TopmostChanged += (_, _) => Topmost = _viewModel.Settings.IsTopmost;
        Topmost = _viewModel.Settings.IsTopmost;
        _viewModel.TraySummaryChanged += (_, _) => _tray?.SetTip(_viewModel.TraySummaryText);
        _viewModel.Settings.RefreshCommand = _viewModel.RefreshCommand;
        _viewModel.Settings.CopyCommand = _viewModel.CopyDiagnosticsCommand;
        _viewModel.Settings.ExportCommand = _viewModel.ExportDiagnosticsCommand;
        _viewModel.Settings.CloseBehaviorChanged += OnCloseBehaviorChanged;

        // 更新脚本已在后台等着替换 exe：这里必须真退出，不能被「收进托盘」拦下
        _viewModel.Settings.UpdateRestartRequested += (_, _) =>
        {
            _exitRequested = true;
            _tray?.Dispose();
            _tray = null;
            Close();
        };

        // 卸载清理：先撤图标 + 散热回默认，再真退出
        _viewModel.Settings.CleanupRequested += (_, _) =>
        {
            EmergencyCleanup();
            _exitRequested = true;
            Close();
        };

        // 自启调用时带 --silent：开着托盘就静默收进去，没开托盘就照常显示窗口（否则会变成没有入口的进程）
        _silentStart = HasArgument("--silent");

        SourceInitialized += (_, _) =>
        {
            ApplyDarkTitleBar();
            HookWindowMessages();
        };

        Loaded += (_, _) =>
        {
            if (_silentStart && _viewModel.Settings.MinimizeOnClose) HideToTray(false);
            UpdateBackgroundState();
        };

        Closing += OnClosing;

        LocationChanged += (_, _) => ScheduleGeometrySave();
        SizeChanged += (_, _) => ScheduleGeometrySave();
        StateChanged += OnWindowStateChanged;
        IsVisibleChanged += OnIsVisibleChanged;

        Closed += (_, _) =>
        {
            _source?.RemoveHook(WindowMessageHook);
            _source = null;
            _tray?.Dispose();
            _tray = null;
            _viewModel.Dispose();
        };

        // 支持 DellG15Console.exe --page system 直接打开某一页（截图/排查时省事）
        var args = Environment.GetCommandLineArgs();
        var index = Array.FindIndex(args, a => string.Equals(a, "--page", StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index + 1 < args.Length) _viewModel.NavigateTo(args[index + 1]);
    }

    /// <summary>
    /// 设计尺寸是 1230x840 DIP，在 125%/150% 缩放的小屏上会超出显示器，
    /// 右侧内容被切掉。这里按当前工作区（已扣掉任务栏）收一次尺寸，
    /// 保证窗口完整可见；页面本身可滚动，收小不会丢内容。
    /// </summary>
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;

        var maxWidth = Math.Max(880, area.Width - 16);
        var maxHeight = Math.Max(560, area.Height - 16);

        MinWidth = Math.Min(MinWidth, maxWidth);
        MinHeight = Math.Min(MinHeight, maxHeight);

        Width = Math.Min(Width, maxWidth);
        Height = Math.Min(Height, maxHeight);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    // ---------------- 窗口几何记忆 ----------------

    private DispatcherTimer? _geometrySaveTimer;

    /// <summary>读回上次保存的尺寸 / 位置 / 最大化状态；坐标落在当前工作区外则放弃位置。</summary>
    private void RestoreWindowGeometry()
    {
        var s = AppSettings.Current;
        if (s.WindowWidth <= 0 || s.WindowHeight <= 0) return;

        var area = SystemParameters.WorkArea;
        var width = Math.Clamp(s.WindowWidth, MinWidth, Math.Max(MinWidth, area.Width));
        var height = Math.Clamp(s.WindowHeight, MinHeight, Math.Max(MinHeight, area.Height));
        Width = width;
        Height = height;

        if (s.WindowLeft >= area.Left && s.WindowTop >= area.Top &&
            s.WindowLeft + width <= area.Right && s.WindowTop + height <= area.Bottom)
        {
            Left = s.WindowLeft;
            Top = s.WindowTop;
        }

        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void SaveWindowGeometry()
    {
        if (_exitRequested) return;

        var s = AppSettings.Current;
        // 最大化 / 最小化时取正常矩形，避免把屏幕外的最大化坐标存进去
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        s.WindowMaximized = WindowState == WindowState.Maximized;
        s.WindowLeft = bounds.Left;
        s.WindowTop = bounds.Top;
        s.WindowWidth = bounds.Width;
        s.WindowHeight = bounds.Height;
        s.Save();
    }

    private void ScheduleGeometrySave()
    {
        if (WindowState == WindowState.Minimized) return;

        _geometrySaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _geometrySaveTimer.Stop();
        _geometrySaveTimer.Tick -= OnGeometrySaveTick;
        _geometrySaveTimer.Tick += OnGeometrySaveTick;
        _geometrySaveTimer.Start();
    }

    private void OnGeometrySaveTick(object? sender, EventArgs e)
    {
        _geometrySaveTimer?.Stop();
        SaveWindowGeometry();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateBackgroundState();
        if (WindowState == WindowState.Minimized) return;
        ScheduleGeometrySave();
    }

    private void OnIsVisibleChanged(object? sender, DependencyPropertyChangedEventArgs e) => UpdateBackgroundState();

    /// <summary>窗口最小化 / 收托盘 / 隐藏视为后台，回前台恢复；联动 ViewModel 降频与录屏资源回收。</summary>
    private void UpdateBackgroundState()
    {
        _viewModel.SetBackground(WindowState == WindowState.Minimized || !IsVisible);
    }

    // ---------------- 关闭 / 托盘 ----------------

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exitRequested) return;
        SaveWindowGeometry();

        if (!_viewModel.Settings.MinimizeOnClose) return;

        // 托盘没挂上就照常关闭，不能把窗口藏起来又找不到入口
        if (!HideToTray(true)) return;

        e.Cancel = true;
    }

    private bool HideToTray(bool tip)
    {
        EnsureTray();

        if (_tray is null || !_tray.IsShown) return false;

        Hide();

        if (tip && !_trayTipShown)
        {
            _trayTipShown = true;
            _tray.Balloon("仍在后台运行", "双击图标可以打开窗口；右键 →「退出」才会真正关闭。");
        }

        return true;
    }

    private void EnsureTray()
    {
        if (_tray is not null) return;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        _tray = new TrayIcon(handle);
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(new Action(ShowFromTray));
        _tray.MenuRequested += () => Dispatcher.BeginInvoke(new Action(ShowTrayMenu));
        _tray.Show(_viewModel.TraySummaryText);
    }

    private void ShowFromTray()
    {
        CloseTrayMenu();

        // 先解除最小化，再把隐藏窗口放出来；顺序反了 Show() 仍会停在最小化状态
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();

        EnsureVisibleInWorkArea();

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            ShowWindow(handle, SwRestore);
            SetForegroundWindow(handle);
        }
        Activate();
        Topmost = _viewModel.Settings.IsTopmost;
    }

    /// <summary>
    /// 收托盘前窗口可能被拖到多屏之外、或第二块屏拔掉后落在工作区外。
    /// 恢复时把窗口校正回当前工作区内，避免「进程在、窗口却看不见」。
    /// </summary>
    private void EnsureVisibleInWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (Width <= 0 || Height <= 0) return;

        var outside = Left + Width < area.Left || Left > area.Right
                   || Top + Height < area.Top || Top > area.Bottom;

        if (outside)
        {
            // 整体在工作区外：放回工作区居中
            Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        }
        else
        {
            // 部分越界：贴回工作区边缘内
            if (Left < area.Left) Left = area.Left;
            if (Top < area.Top) Top = area.Top;
            if (Left + Width > area.Right) Left = Math.Max(area.Left, area.Right - Width);
            if (Top + Height > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
        }
    }

    private void ShowTrayMenu()
    {
        // 菜单开着时再右键 = 收起，跟系统托盘菜单的习惯一致
        if (_trayMenu is { IsOpen: true })
        {
            _trayMenu.IsOpen = false;
            return;
        }

        var menu = BuildTrayMenu();
        _trayMenu = menu;
        menu.Closed += (_, _) =>
        {
            StopTrayMenuPoll();
            if (ReferenceEquals(_trayMenu, menu)) _trayMenu = null;
        };

        // 窗口藏在托盘里时不是前台窗口：不先抢前台，菜单就收不到「点别处」的消息，
        // 左键点桌面也不会收起（托盘菜单的经典问题，KB135788 同一个根因）。
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) SetForegroundWindow(handle);

        // 交给 WPF 按鼠标位置摆放，它自己会按弹出层 DPI 换算坐标；
        // 之前拿物理坐标除以主窗口缩放，窗口隐藏或跨屏时就会摆错位置。
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        StartTrayMenuPoll();
    }

    private void CloseTrayMenu()
    {
        StopTrayMenuPoll();
        if (_trayMenu is { IsOpen: true }) _trayMenu.IsOpen = false;
        _trayMenu = null;
    }

    /// <summary>
    /// 兜底：菜单开着时轮询鼠标键，一旦在菜单矩形之外按下就收起。
    /// 不依赖前台窗口/鼠标捕获——即使 SetForegroundWindow 被系统拒绝、
    /// WM_ACTIVATEAPP 也不触发（点的是不抢激活的表面），仍保证「点别处就收」。
    /// </summary>
    private void StartTrayMenuPoll()
    {
        _trayMenuPoll ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _trayMenuPoll.Tick -= OnTrayMenuPoll;
        _trayMenuPoll.Tick += OnTrayMenuPoll;
        _trayMenuPoll.Start();
    }

    private void StopTrayMenuPoll() => _trayMenuPoll?.Stop();

    private void OnTrayMenuPoll(object? sender, EventArgs e)
    {
        if (_trayMenu is not { IsOpen: true })
        {
            StopTrayMenuPoll();
            return;
        }

        var leftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        var rightDown = (GetAsyncKeyState(0x02) & 0x8000) != 0;
        if (!leftDown && !rightDown) return;

        if (PresentationSource.FromVisual(_trayMenu) is not HwndSource source) return;
        if (!GetWindowRect(source.Handle, out var rect)) return;

        GetCursorPos(out var cursor);
        var inside = cursor.X >= rect.Left && cursor.X <= rect.Right
                  && cursor.Y >= rect.Top && cursor.Y <= rect.Bottom;
        if (!inside) CloseTrayMenu();
    }

    private ContextMenu BuildTrayMenu()
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("TrayMenu"),
            HasDropShadow = true
        };

        var itemStyle = (Style)FindResource("TrayMenuItem");
        var separatorStyle = (Style)FindResource("TraySeparator");

        // 顶部只读摘要：当前模式 + CPU/GPU 温度，右键不开窗也能看到
        var summary = new MenuItem { Header = _viewModel.TraySummaryText, Style = itemStyle, IsEnabled = false };

        var open = new MenuItem { Header = "打开控制台", Style = itemStyle };
        open.Click += (_, _) => ShowFromTray();

        var topmost = new MenuItem
        {
            Header = $"窗口置顶（{(_viewModel.Settings.IsTopmost ? "开" : "关")}）",
            Style = itemStyle,
            IsChecked = _viewModel.Settings.IsTopmost
        };
        topmost.Click += (_, _) => _viewModel.Settings.IsTopmost = !_viewModel.Settings.IsTopmost;

        var minimize = new MenuItem
        {
            Header = $"关闭即收托盘（{(_viewModel.Settings.MinimizeOnClose ? "开" : "关")}）",
            Style = itemStyle,
            IsChecked = _viewModel.Settings.MinimizeOnClose
        };
        minimize.Click += (_, _) => _viewModel.Settings.MinimizeOnClose = !_viewModel.Settings.MinimizeOnClose;

        var exit = new MenuItem { Header = "退出", Style = itemStyle };
        exit.Click += (_, _) => ExitFromTray();

        menu.Items.Add(summary);
        menu.Items.Add(new Separator { Style = separatorStyle });
        menu.Items.Add(open);
        menu.Items.Add(topmost);
        menu.Items.Add(minimize);
        menu.Items.Add(new Separator { Style = separatorStyle });
        menu.Items.Add(exit);

        return menu;
    }

    private void ExitFromTray()
    {
        _exitRequested = true;

        _tray?.Dispose();
        _tray = null;

        Close();
    }

    /// <summary>
    /// 致命崩溃 / 卸载清理时的兜底：撤掉托盘图标 + 散热回出厂默认。
    /// 可能在非 UI 线程被调用，每一步都吞异常，绝不把二次异常抛出去。
    /// </summary>
    public void EmergencyCleanup()
    {
        try { _tray?.Dispose(); _tray = null; } catch { }
        try { _viewModel.RestoreThermalDefault(); } catch { }
    }

    /// <summary>设置里关掉「关闭即最小化」：如果此刻正藏在托盘里，先把窗口放出来再撤图标。</summary>
    private void OnCloseBehaviorChanged(object? sender, EventArgs e)
    {
        if (_viewModel.Settings.MinimizeOnClose) return;

        if (!IsVisible) ShowFromTray();

        _tray?.Dispose();
        _tray = null;
    }

    // ---------------- 窗口消息 ----------------

    private void HookWindowMessages()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WindowMessageHook);
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == ShowWindowMessage && ShowWindowMessage != 0)
        {
            ShowFromTray();
            handled = true;
            return IntPtr.Zero;
        }

        if (_tray is not null && _tray.HandleMessage(message, lParam)) handled = true;

        // 别的程序抢走激活（比如左键点桌面）时兜底收起托盘菜单
        if (message == WmActivateApp && wParam == IntPtr.Zero) CloseTrayMenu();

        return IntPtr.Zero;
    }

    private static bool HasArgument(string name) =>
        Environment.GetCommandLineArgs().Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private void ApplyDarkTitleBar()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero) return;

            var enabled = 1;

            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE（Win10 2004+），19 为旧版本号
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            }
        }
        catch
        {
            // 标题栏跟随系统主题即可，失败不影响功能
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
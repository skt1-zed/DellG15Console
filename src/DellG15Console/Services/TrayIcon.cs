using System.Runtime.InteropServices;

namespace DellG15Console.Services;

/// <summary>
/// 托盘图标。直接走 Shell_NotifyIcon，挂到主窗口的句柄上：
/// 窗口 Hide() 之后句柄依然有效，消息还能收到，所以既不用额外开消息窗口，也不用为了一个图标引入 WinForms。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    /// <summary>托盘回调消息：WM_APP + 0x105。</summary>
    public const int CallbackMessage = 0x8000 + 0x105;

    private const int NimAdd = 0;
    private const int NimModify = 1;
    private const int NimDelete = 2;

    private const int NifMessage = 0x1;
    private const int NifIcon = 0x2;
    private const int NifTip = 0x4;
    private const int NifInfo = 0x10;

    private const int NiifInfo = 0x1;

    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const int IdiApplication = 32512;

    private readonly IntPtr _window;
    private readonly int _id = 1;

    private IntPtr _icon;
    private bool _added;
    private bool _disposed;

    public TrayIcon(IntPtr window)
    {
        _window = window;
        _icon = LoadIconHandle();
    }

    /// <summary>左键单击 / 双击图标。</summary>
    public event Action? OpenRequested;

    /// <summary>右键，弹出菜单由窗口那边负责（用 WPF 的 ContextMenu，才能跟着主题走）。</summary>
    public event Action? MenuRequested;

    /// <summary>图标是否真的挂到托盘上了；没挂上就不要藏窗口，免得程序变成没有入口的进程。</summary>
    public bool IsShown => _added;

    public void Show(string tip)
    {
        if (_disposed) return;

        var data = BuildData(NifMessage | NifIcon | NifTip, tip);
        _added = Shell_NotifyIcon(_added ? NimModify : NimAdd, ref data);
    }

    public void Balloon(string title, string text)
    {
        if (_disposed || !_added) return;

        var data = BuildData(NifMessage | NifIcon | NifTip | NifInfo, "Dell G 系列控制台");
        data.szInfoTitle = title;
        data.szInfo = text;
        data.dwInfoFlags = NiifInfo;
        Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>只更新悬浮提示文本（模式 / 温度摘要），不动图标与回调。</summary>
    public void SetTip(string tip)
    {
        if (_disposed || !_added) return;

        var data = BuildData(NifMessage | NifTip, tip);
        Shell_NotifyIcon(NimModify, ref data);
    }

    public void Hide()
    {
        if (!_added) return;

        var data = BuildData(0, "");
        Shell_NotifyIcon(NimDelete, ref data);
        _added = false;
    }

    /// <summary>窗口消息钩子转发进来的消息；返回 true 表示这条已经处理掉。</summary>
    public bool HandleMessage(int message, IntPtr lParam)
    {
        if (message != CallbackMessage) return false;

        var mouse = (int)(lParam.ToInt64() & 0xFFFF);
        switch (mouse)
        {
            case WmRButtonUp:
                MenuRequested?.Invoke();
                break;
            case WmLButtonUp:
            case WmLButtonDblClk:
                OpenRequested?.Invoke();
                break;
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Hide();

        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    private NOTIFYICONDATA BuildData(int flags, string tip) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _window,
        uID = _id,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = tip,
        szInfo = "",
        szInfoTitle = ""
    };

    private static IntPtr LoadIconHandle()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && ExtractIconEx(exe, 0, out var large, out var small, 1) > 0)
            {
                if (small != IntPtr.Zero)
                {
                    if (large != IntPtr.Zero) DestroyIcon(large);
                    return small;
                }

                if (large != IntPtr.Zero) return large;
            }
        }
        catch
        {
            // 取程序图标失败就用系统默认图标
        }

        return LoadIcon(IntPtr.Zero, IdiApplication);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public int dwState;
        public int dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public int uVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
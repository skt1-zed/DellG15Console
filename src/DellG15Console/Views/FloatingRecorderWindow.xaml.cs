using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace DellG15Console.Views;

/// <summary>
/// 录制中的悬浮小窗：显示时长并提供「停止保存」。可拖动，主窗口最小化到托盘后仍置顶可见。
/// 右上角 × 只隐藏小窗（录制继续）；录制结束由主模型调用 <see cref="CloseFloating"/> 关闭。
/// </summary>
public partial class FloatingRecorderWindow : Window
{
    private const int DWMWA_EXCLUDED_FROM_CAPTURE = 22;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public FloatingRecorderWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    /// <summary>初始停靠到主屏工作区顶部水平居中（类似手机顶部通知条位置），可再手动拖动；
    /// 并把窗口标记为「排除出屏幕捕获」，录屏/截图不会录到本小窗，屏幕上仍正常显示。</summary>
    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top + 16;

        var hwnd = new WindowInteropHelper(this).Handle;
        int exclude = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_EXCLUDED_FROM_CAPTURE, ref exclude, sizeof(int));
    }

    private void OnDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OnHideClick(object sender, RoutedEventArgs e) => Hide();

    /// <summary>录制结束后由主模型关闭悬浮窗并释放。</summary>
    public void CloseFloating()
    {
        if (IsLoaded) Close();
    }
}

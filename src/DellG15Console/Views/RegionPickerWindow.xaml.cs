using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DellG15Console.Views;

/// <summary>
/// 全屏半透明遮罩：鼠标拖拽框选录制区域，松开后回调屏幕物理像素矩形。
/// 右键 / Esc 取消。
/// </summary>
public partial class RegionPickerWindow : Window
{
    private readonly Action<int, int, int, int>? _onPicked;
    private Point _start;
    private bool _dragging;
    private readonly double _scale;

    public RegionPickerWindow()
    {
        InitializeComponent();
        var dpi = VisualTreeHelper.GetDpi(this);
        _scale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;

        var screenW = GetSystemMetrics(0);
        var screenH = GetSystemMetrics(1);
        Left = 0;
        Top = 0;
        Width = screenW / _scale;
        Height = screenH / _scale;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    public RegionPickerWindow(Action<int, int, int, int> onPicked) : this()
    {
        _onPicked = onPicked;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right)
        {
            Close();
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;
        _start = e.GetPosition(Root);
        _dragging = true;
        CaptureMouse();
        UpdateSelection(_start, _start);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        UpdateSelection(_start, e.GetPosition(Root));
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging || e.ChangedButton != MouseButton.Left) return;
        _dragging = false;
        ReleaseMouseCapture();

        var rect = ToPhysical(_start, e.GetPosition(Root));
        if (rect.Width < 16 || rect.Height < 16)
        {
            // 框得太小，按取消处理，避免抓到无效区域
            Close();
            return;
        }

        _onPicked?.Invoke(rect.X, rect.Y, rect.Width, rect.Height);
        Close();
    }

    private void UpdateSelection(Point a, Point b)
    {
        var left = System.Math.Min(a.X, b.X);
        var top = System.Math.Min(a.Y, b.Y);
        var w = System.Math.Abs(a.X - b.X);
        var h = System.Math.Abs(a.Y - b.Y);

        Canvas.SetLeft(Selection, left);
        Canvas.SetTop(Selection, top);
        Selection.Width = w;
        Selection.Height = h;
        Selection.Visibility = Visibility.Visible;

        var px = (int)(w * _scale);
        var py = (int)(h * _scale);
        SizeText.Text = $"{px} × {py}";
        SizeBadge.Visibility = Visibility.Visible;
    }

    private (int X, int Y, int Width, int Height) ToPhysical(Point a, Point b)
    {
        var left = (int)(System.Math.Min(a.X, b.X) * _scale);
        var top = (int)(System.Math.Min(a.Y, b.Y) * _scale);
        var w = (int)(System.Math.Abs(a.X - b.X) * _scale);
        var h = (int)(System.Math.Abs(a.Y - b.Y) * _scale);

        left = System.Math.Max(0, left);
        top = System.Math.Max(0, top);
        return (left, top, w, h);
    }
}

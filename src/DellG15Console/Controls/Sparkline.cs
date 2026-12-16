using System.Windows;
using System.Windows.Media;

namespace DellG15Console.Controls;

/// <summary>
/// 轻量折线图：直接走 DrawingContext，不用图表库、不做动画、不分配控件树，
/// 每秒重绘一次的成本在微秒级，对性能几乎没有影响。
/// </summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(Sparkline),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush? GridBrush
    {
        get => (Brush?)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 2 || height <= 2) return;

        DrawGrid(dc, width, height);

        var values = Values;
        if (values is null || values.Count < 2) return;

        var pad = StrokeThickness + 2.0;
        var plotHeight = height - pad * 2;
        if (plotHeight <= 1) return;

        double min = double.MaxValue;
        double max = double.MinValue;
        var validCount = 0;

        foreach (var value in values)
        {
            if (double.IsNaN(value)) continue;

            min = Math.Min(min, value);
            max = Math.Max(max, value);
            validCount++;
        }

        if (validCount < 2) return;

        // 固定最小纵向跨度，避免温度只在 1~2℃ 内浮动时曲线被放大成噪声；
        // 上下各留 18% 余量，贴边的最低温段也能画出来。
        var span = Math.Max(max - min, 16.0);
        var center = (max + min) / 2.0;
        var low = center - span * 0.68;
        var range = span * 1.36;

        // 钳进可绘制区域：越界点压到边线内侧，绝不画到元素外面被裁掉
        double MapY(double value)
        {
            var y = pad + (1.0 - (value - low) / range) * plotHeight;
            if (double.IsNaN(y)) return pad + plotHeight;
            return Math.Clamp(y, pad, pad + plotHeight);
        }

        var stepX = width / (values.Count - 1);

        // 描边单独一条折线：填充多边形不参与描边，否则底部封边会被看成一条"跌到 0"的假线。
        // NaN 表示该拍无读数（断线）：抬笔断开，不沿上一点水平连线。
        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            var started = false;

            for (var i = 0; i < values.Count; i++)
            {
                if (double.IsNaN(values[i]))
                {
                    started = false;
                    continue;
                }

                var y = MapY(values[i]);
                var point = new Point(i * stepX, y);
                if (!started)
                {
                    ctx.BeginFigure(point, false, false);
                    started = true;
                }
                else
                {
                    ctx.LineTo(point, true, false);
                }
            }
        }

        line.Freeze();

        var fill = Fill;
        if (fill is not null)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                var bottom = pad + plotHeight;
                ctx.BeginFigure(new Point(0, bottom), true, false);

                for (var i = 0; i < values.Count; i++)
                {
                    // 断线段面积收到底部，不在旧值高度残留一块填充。
                    var y = double.IsNaN(values[i]) ? bottom : MapY(values[i]);
                    ctx.LineTo(new Point(i * stepX, y), false, false);
                }

                ctx.LineTo(new Point(width, bottom), false, false);
                ctx.LineTo(new Point(0, bottom), false, false);
            }

            area.Freeze();
            dc.DrawGeometry(fill, null, area);
        }

        var pen = new Pen(Stroke, StrokeThickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        dc.DrawGeometry(null, pen, line);

        // 末端光点：一眼能看出当前值在哪
        var lastValue = values[^1];
        if (!double.IsNaN(lastValue))
        {
            dc.DrawEllipse(Stroke, null, new Point(width - StrokeThickness, MapY(lastValue)),
                StrokeThickness + 1, StrokeThickness + 1);
        }
    }

    private void DrawGrid(DrawingContext dc, double width, double height)
    {
        var brush = GridBrush;
        if (brush is null) return;

        var pen = new Pen(brush, 1.0);
        pen.Freeze();

        for (var i = 1; i <= 3; i++)
        {
            var y = Math.Round(height * i / 4.0) + 0.5;
            dc.DrawLine(pen, new Point(0, y), new Point(width, y));
        }
    }
}
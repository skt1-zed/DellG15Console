using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DellG15Console.Controls
{
    /// <summary>
    /// 让 ScrollViewer 里的页面在内容比视口矮时也撑满整屏。
    /// ScrollViewer 量内容时给的是无限高度，星号行会塌成 0；这里在加载后和每次尺寸变化时
    /// 把内容根的最小高度设成视口高度，星号行才有余量可吃。
    /// </summary>
    public static class FillView
    {
        public static readonly DependencyProperty FillProperty =
            DependencyProperty.RegisterAttached("Fill", typeof(bool), typeof(FillView),
                new PropertyMetadata(false, OnFillChanged));

        public static void SetFill(DependencyObject element, bool value) => element.SetValue(FillProperty, value);

        public static bool GetFill(DependencyObject element) => (bool)element.GetValue(FillProperty);

        private static void OnFillChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement element || e.NewValue is not true) return;

            element.Loaded += (_, _) =>
            {
                Apply(element);
                // 视口尺寸在 Loaded 之后才结算，再补一次并留一个短延时兜底
                element.Dispatcher.BeginInvoke(new Action(() => Apply(element)), DispatcherPriority.Loaded);

                var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                retry.Tick += (_, _) => { Apply(element); retry.Stop(); };
                retry.Start();

                var sv = FindScrollViewer(element);
                if (sv != null) sv.SizeChanged += (_, _) => Apply(element);
            };
            element.SizeChanged += (_, _) => Apply(element);
        }

        private static void Apply(FrameworkElement element)
        {
            var sv = FindScrollViewer(element);
            if (sv == null) return;

            double viewport = sv.ViewportHeight;
            if (viewport <= 0) viewport = sv.ActualHeight;
            if (viewport <= 0) return;

            if (Math.Abs(element.MinHeight - viewport) > 0.5)
                element.MinHeight = viewport;
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject start)
        {
            var current = VisualTreeHelper.GetParent(start);
            while (current != null)
            {
                if (current is ScrollViewer sv) return sv;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }
    }
}
using System.Windows.Controls;

namespace DellG15Console.Views;

public partial class SystemView : UserControl
{
    public SystemView()
    {
        InitializeComponent();

        // 每次进入这一页都回到顶部：上一页/上一次的滚动位置不要带进来
        Loaded += (_, __) => ResetScroll();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) ResetScroll();
        };
    }

    private void ResetScroll()
    {
        if (Page is null) return;

        Page.ScrollToVerticalOffset(0);
        Page.UpdateLayout();
    }
}
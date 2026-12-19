using System.Windows;
using System.Windows.Controls;
using EasyModels.ViewModels;

namespace EasyModels.Views;

public partial class RunningView : UserControl
{
    RunningViewModel? _vm;

    public RunningView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.LogAppended -= ScrollToEnd;
            _vm = DataContext as RunningViewModel;
            if (_vm is not null) _vm.LogAppended += ScrollToEnd;
        };
        Unloaded += (_, _) => { if (_vm is not null) _vm.LogAppended -= ScrollToEnd; };
        Loaded += (_, _) => { if (_vm is not null) { _vm.LogAppended -= ScrollToEnd; _vm.LogAppended += ScrollToEnd; ScrollToEnd(); } };
    }

    /// <summary>Follows new lines only while the log is already at the bottom, so reading older lines is not interrupted.</summary>
    void ScrollToEnd()
    {
        if (LogList.Items.Count == 0 || !LogList.IsVisible) return;
        var sv = FindScroll(LogList);
        if (sv is null || sv.VerticalOffset >= sv.ScrollableHeight - 2)
            LogList.ScrollIntoView(LogList.Items[^1]);
    }

    static ScrollViewer? FindScroll(DependencyObject d)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(d, i);
            if (c is ScrollViewer s) return s;
            if (FindScroll(c) is { } f) return f;
        }
        return null;
    }
}

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Pogo.WindowsClient;

// A view in the same non-activating HWND as the mark. No separate popup,
// active links, selectable controls or durable transcript.
internal sealed partial class DiveOverlayHistory : UserControl
{
    private readonly Action collapse;
    private ScrollViewer? scroll;
    private int displayed;

    internal DiveOverlayHistory(Action collapse)
    {
        this.collapse = collapse;
        InitializeComponent();
        RefreshLanguage();
        Loaded += (_,_) =>
        {
            scroll = FindScroller(Messages);
            scroll?.ScrollToEnd();
        };
    }

    internal void RefreshLanguage()
    {
        Resources["HistoryAccessible"] = NativeText.T("本次 Dive 对话历史");
        Resources["HistoryTitle"] = NativeText.T("对话历史");
        Resources["HideHistory"] = NativeText.T("收起");
        Resources["HideHistoryAccessible"] = NativeText.T("收起对话历史");
        Resources["HistoryPrivacy"] = NativeText.T("仅本次 Dive 可见，退出或锁屏后清空。");
        Resources["HistoryIncomplete"] = NativeText.T("部分消息未能完整显示，请在主界面查看。");
        Resources["HistoryMessages"] = NativeText.T("本次对话");
        Resources["HistoryYou"] = NativeText.T("你");
        CountLabel.Text = FormatCount(displayed);
    }

    private static string FormatCount(int count) => NativeText.English
        ? count == 1 ? "1 message" : $"{count} messages"
        : $"{count} 条";

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        for (int i=0; i<VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer v) return v;
            if (FindScroller(child) is { } found) return found;
        }
        return null;
    }

    private void Collapse(object sender, RoutedEventArgs e) => collapse();

    internal void ShowLines(DiveHistory history)
    {
        int count = history.Lines.Count;
        Warning.Visibility = history.Incomplete ? Visibility.Visible : Visibility.Collapsed;
        if (count == displayed && Messages.ItemsSource != null) return;
        CountLabel.Text = FormatCount(count);
        bool follow = scroll == null || scroll.ScrollableHeight-scroll.VerticalOffset <= 12;
        if (Messages.ItemsSource == null) Messages.ItemsSource = history.Lines;
        displayed = count;
        if (follow) scroll?.ScrollToEnd();
    }

    internal void Clear()
    {
        Messages.ItemsSource = null;
        displayed = 0;
    }
}

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace Pogo.WindowsClient;

// The operator controls the run on the originating page. The destination
// displays the current scope and an explicit way to stop the task.
internal sealed class GrantBanner : Window
{
    private readonly TextBlock state = new() { FontWeight = FontWeights.SemiBold, FontSize = 14 };
    private readonly TextBlock hint = new() { FontSize = 13 };
    private readonly Border dot = new() { CornerRadius = new CornerRadius(5), Width = 9, Height = 9,
        Margin = new Thickness(0, 0, 7, 0) };
    private readonly bool writable, applications, realtime, fusion, overview;
    private readonly TextBlock stop;
    private readonly bool dark, hotkey;
    private bool paused;

    private static Brush Paint(string hex) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    internal GrantBanner(Permit permit, bool hotkey, bool dark, bool fusion = false, bool overview = false) : this(ApprovalScope.Writes(permit.Capabilities), hotkey, dark, permit.Target.Handle, realtime: permit.Realtime, fusion: fusion, overview: overview) { }

    internal GrantBanner(bool control, bool hotkey, bool dark, nint target = 0, bool applications = false, bool realtime = false, bool fusion = false, bool overview = false)
    {
        this.dark = dark;
        this.hotkey = hotkey;
        this.applications = applications;
        this.realtime = realtime;
        this.fusion = fusion;
        this.overview = overview;
        writable = control;
        Title = "AwesomeDive";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        IsHitTestVisible = false;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        UseLayoutRounding = true;

        var line = Paint(dark ? "#40516C" : "#CDD9EB");
        var ink = Paint(dark ? "#EDF3FF" : "#162338");
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(dot);
        row.Children.Add(state);
        row.Children.Add(new Border { Background = line, Width = 1, Height = 16, Margin = new Thickness(11, 0, 11, 0) });
        hint.Foreground = ink;
        row.Children.Add(hint);
        row.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6), Margin = new Thickness(12, 0, 0, 0),
            Padding = new Thickness(8, 4, 8, 4),
            Background = Paint(dark ? "#42232F" : "#FFF0F2"),
            Child = stop = new TextBlock
            {
                FontSize = 12, FontWeight = FontWeights.SemiBold,
                Foreground = Paint(dark ? "#FFB1BB" : "#A02334")
            }
        });
        foreach (FrameworkElement child in row.Children) child.VerticalAlignment = VerticalAlignment.Center;
        Content = new Border
        {
            CornerRadius = new CornerRadius(14), BorderBrush = line, BorderThickness = new Thickness(1),
            Background = Paint(dark ? "#18212F" : "#FFFFFF"),
            Padding = new Thickness(15, 6, 10, 6),
            Child = new Viewbox { StretchDirection = StretchDirection.DownOnly, Child = row }
        };
        SetPaused(false);
        var monitor = Forms.Screen.FromHandle(target).WorkingArea;
        var area = target != 0 ? Area.Read(target) :
            new Area(monitor.Left, monitor.Top, monitor.Width, monitor.Height, 96);
        // Keep the bar outside the app whenever possible. WPF sizes are
        // logical units while the selected window and monitor are in pixels.
        const int width = 420, height = 44;
        Width = width;
        Height = height;
        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            var flags = Native.GetWindowLong(hwnd, -20);
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
            Native.SetWindowLong(hwnd, -20, flags | 0x08000000 | 0x80 | 0x20);
            double scale = area.Dpi / 96d;
            int w = Math.Min(monitor.Width, (int)Math.Round(width * scale));
            int h = Math.Min(monitor.Height, (int)Math.Round(height * scale));
            int gap = (int)Math.Round(10 * scale);
            int x = Math.Clamp(area.X + (area.Width - w) / 2, monitor.Left, monitor.Right - w);
            int y = area.Y - gap - h;
            if (y < monitor.Top)
                y = area.Y + area.Height + gap + h <= monitor.Bottom ? area.Y + area.Height + gap : area.Y + gap;
            y = Math.Clamp(y, monitor.Top, monitor.Bottom - h);
            Native.SetWindowPos(hwnd, -1, x, y, w, h, 0x10);
        };
    }

    internal void RefreshLanguage() => SetPaused(paused);

    internal void SetPaused(bool paused)
    {
        this.paused = paused;
        stop.Text = NativeText.T(hotkey ? "Ctrl + Alt + F10  急停" : "托盘可断开");
        state.Text = NativeText.T(paused ? "已暂停" : fusion ? (writable ? "全桌面感知 · 可控" : "全桌面感知 · 只读") : realtime ? (writable ? "实时共享并控制" : "实时只读共享") : applications ? "应用操作中" : writable ? "正在控制" : "正在只读共享");
        state.Foreground = dot.Background = paused
            ? Paint(dark ? "#FFD08C" : "#825008") : Paint(dark ? "#86E5C5" : "#127357");
        hint.Text = NativeText.T(paused ? "在任务页面改口或继续" : overview ? "共享所有显示器概览" : fusion ? "只共享目标窗口" : "本机键鼠不中断任务");
    }
}

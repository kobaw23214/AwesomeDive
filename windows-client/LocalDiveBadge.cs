using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Shape = System.Windows.Shapes.Path;

namespace Pogo.WindowsClient;

// No transcript, credentials or app names on this HWND. The local grant
// stays visible when the main window is hidden, including when muted.
internal sealed class LocalDiveBadge : Window
{
    private readonly LocalBadgeInput input = new();
    private readonly LocalGuides guides = new();
    private readonly Grid surface = new() { Background = Ink(1, 0) };
    private readonly ScaleTransform pulse = new();
    private readonly ToolTip tip = new() { Placement = PlacementMode.Bottom, Padding = new Thickness(10, 6, 10, 6) };
    private readonly Popup menu = new() { AllowsTransparency = true, StaysOpen = false, Placement = PlacementMode.MousePoint };
    private readonly Shape flower = new()
    {
        // DiveOverlay.Logo and connect/frontend/src/brand.svg share the 52-unit grid.
        Data = Geometry.Parse("M11.4 11.3C13.8 2.2 24.5 -1 31.7 5.8 41 3.3 48.8 11.1 46.7 20.4 53.5 27.3 49.3 38.8 40.7 41.1 38 50.1 27.4 53.2 20 46.6 10.7 48.8 3 41.1 5.4 31.7 -1.3 24.9 2.2 13.6 11.4 11.3Z"),
        StrokeThickness = 1.4
    };
    private readonly Shape arrow = new()
    {
        Data = Geometry.Parse("M18.5 21C17.9 19 19.5 17.5 21.4 18.1L34.8 22.7C36.7 23.4 36.8 26 34.9 26.8L30.1 28.8Q29.1 29.2 28.7 30.3L26.9 35C26.1 37 23.5 36.8 22.9 34.9Z")
    };
    private readonly Shape mic = new()
    {
        StrokeThickness = 1.65, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round
    };
    private readonly Border stamp = new()
    {
        Width = 19, Height = 19, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Right
    };
    private readonly Action stop;
    // Use the paired mode's protected conversation view. This 48-DIP HWND
    // never contains any text from a chat and can remain during a capture.
    private DiveOverlay? dialogue;
    internal int HistoryCount => dialogue?.HistoryCount ?? 0;
    internal int PreviewTurns => dialogue?.PreviewTurns ?? 0;
    internal bool PreviewVisible => dialogue?.PreviewVisible ?? false;
    internal bool ReplyVisible => dialogue?.ReplyVisible ?? false;
    internal bool PendingVisible => dialogue?.PendingVisible ?? false;
    private readonly DispatcherTimer dragClock;
    private Drawing.Point? pin;
    private (string Task, Drawing.Point Pin)? displaced;
    private DiveDrag? drag;
    private nint hwnd;
    private bool rightPressed, breathing;
    private (LocalBadgeStatus status, bool interactive)? drawn;

    private static readonly Brush Orange = new SolidColorBrush(Color.FromRgb(255, 136, 56));
    private static Brush Ink(byte alpha, byte level)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, level, level, level));
        brush.Freeze();
        return brush;
    }

    internal LocalDiveBadge(Action stop)
    {
        this.stop = stop;
        Title = NativeText.T("AwesomeDive · 本机");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Width = Height = 48;
        AllowsTransparency = UseLayoutRounding = Topmost = true;
        ShowActivated = ShowInTaskbar = Focusable = IsHitTestVisible = false;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        surface.Children.Add(new Viewbox
        {
            Child = new Canvas { Width = 52, Height = 52, Children = { flower, arrow } },
            Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = pulse, RenderTransformOrigin = new Point(.5, .5)
        });
        stamp.Child = new Viewbox { Child = new Canvas { Width = 18, Height = 18, Children = { mic } }, Margin = new Thickness(1) };
        surface.Children.Add(stamp);
        surface.ToolTip = tip;
        ToolTipService.SetInitialShowDelay(surface, 350);
        menu.PlacementTarget = surface;
        Content = surface;

        dragClock = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        dragClock.Tick += (_, _) =>
        {
            if (Mouse.LeftButton == MouseButtonState.Released) CancelPress();
            else Place();
        };
        surface.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!input.Interactive || drag != null || !Native.GetWindowRect(hwnd, out var bounds)) return;
            tip.IsOpen = false;
            if (!surface.CaptureMouse()) return;
            drag = new DiveDrag(Forms.Cursor.Position, new Drawing.Point((bounds.Left + bounds.Right) / 2, bounds.Top),
                Scale, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);
            dragClock.Start();
            e.Handled = true;
        };
        surface.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (drag == null) return;
            Place();
            bool click = drag is { Moved: false };
            CancelPress();
            if (click) input.Click("toggle");
            e.Handled = true;
        };
        surface.LostMouseCapture += (_, _) => { if (!surface.IsMouseCaptured) CancelPress(); };
        surface.PreviewMouseRightButtonDown += (_, e) =>
        {
            rightPressed = input.Interactive && drag == null;
            e.Handled = true;
        };
        surface.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (rightPressed && input.Interactive)
            {
                tip.IsOpen = false;
                ShowMenu();
            }
            rightPressed = false;
            e.Handled = true;
        };
        surface.MouseLeave += (_, _) => rightPressed = false;
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
            Native.SetWindowLong(hwnd, -20, Native.GetWindowLong(hwnd, -20) | 0x08000000 | 0x80 | 0x20);
            HwndSource.FromHwnd(hwnd)!.AddHook(NoActivate);
            RenderStatus();
            Place();
        };
        ContentRendered += (_, _) => Place();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Place, DispatcherPriority.Loaded);
        Closed += (_, _) =>
        {
            guides.Dispose();
            CancelPress();
            tip.IsOpen = menu.IsOpen = false;
            Animate(false);
            dialogue?.Close();
            dialogue = null;
            hwnd = 0;
        };
    }

    private static nint NoActivate(nint handle, int message, nint w, nint l, ref bool handled)
    {
        if (message != 0x0021) return 0; // WM_MOUSEACTIVATE
        handled = true;
        return 3; // MA_NOACTIVATE
    }

    private double Scale => Math.Max(96, Native.GetDpiForWindow(hwnd)) / 96d;
    private void Place()
    {
        if (hwnd == 0) return;
        var cursor = Forms.Cursor.Position;
        double scale = Scale;
        var moved = drag?.Move(cursor, scale);
        if (moved.HasValue) displaced=null; // a user drag always wins
        var monitor = moved.HasValue ? Forms.Screen.FromPoint(cursor) :
            pin is { } saved ? Forms.Screen.FromPoint(saved) : Forms.Screen.FromHandle(Native.GetForegroundWindow());
        var work = monitor.WorkingArea;
        if (work.Width < 1 || work.Height < 1) return;
        var size = new Drawing.Size((int)Math.Ceiling(Width * scale), (int)Math.Ceiling(Height * scale));
        var box = DiveOverlayState.Place(work, Drawing.Rectangle.Empty, size, cursor,
            (int)Math.Round(12 * scale), size.Width, moved ?? pin);
        pin = new Drawing.Point(box.Left + box.Width / 2, box.Top);
        if (!Native.GetWindowRect(hwnd, out var r) || Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) != box)
        {
            Native.SetWindowPos(hwnd, -1, box.Left, box.Top, box.Width, box.Height, 0x10);
            dialogue?.FollowBadge();
        }
    }

    // Move once per task, before its frame is sent. No hide/show, no
    // activation and no oscillation while waiting for a step approval.
    internal bool Avoid(string task, ScreenRegion[] controls)
    {
        if (hwnd==0 || input.Interactive || drag!=null || displaced!=null || pin is not { } home ||
            !Native.GetWindowRect(hwnd,out var r)) return false;
        var current=Drawing.Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom);
        var work=Forms.Screen.FromHandle(hwnd).WorkingArea;
        if (LocalForeground.Avoid(work,current,Forms.Cursor.Position,controls) is not { } target) return false;
        displaced=(task,home);
        pin=new(target.Left+target.Width/2,target.Top);
        Place();
        return true;
    }

    internal void Restore(string? task=null)
    {
        if (displaced is not { } prior || task!=null && prior.Task!=task) return;
        displaced=null;
        if (drag!=null) return;
        pin=prior.Pin;
        Place();
    }

    private void CancelPress()
    {
        dragClock.Stop();
        drag = null;
        rightPressed = false;
        if (surface.IsMouseCaptured) surface.ReleaseMouseCapture();
    }

    internal string Poll(LocalBadgeStatus next, DiveDisplay? display = null)
    {
        string gesture = input.Poll(next);
        RenderStatus();
        if (hwnd != 0 && display != null &&
            (display.Entry != null || display.UserText.Length + display.AgentText.Length + next.Pending.Length > 0))
            dialogue ??= new DiveOverlay(true, next.Dark, localBadge: hwnd);
        UpdateDialogue(display);
        return gesture;
    }

    private void UpdateDialogue(DiveDisplay? display = null) =>
        dialogue?.ShowBesideBadge(input.Interactive && !input.Status.Expanded, input.Status.Dark, display,
            input.Status.Quiet, input.Status.Pending, guides.Reserved);

    internal bool ShowGuides(LocalGuideFrame frame, LocalMark[] marks)
    {
        if (!Native.GetWindowRect(hwnd,out var box)) return false;
        var shown = guides.Show(frame, marks, Drawing.Rectangle.FromLTRB(box.Left,box.Top,box.Right,box.Bottom));
        UpdateDialogue();
        return shown;
    }

    internal void ClearGuides(string? id)
    {
        if (!guides.Any) return;
        guides.Clear(id);
        UpdateDialogue();
    }

    internal bool EraseGuide(LocalRequest request)
    {
        var changed = guides.Erase(request);
        UpdateDialogue();
        return changed;
    }

    internal void CheckGuides()
    {
        if (guides.Expire()) UpdateDialogue();
    }

    internal nint ReadWindow => dialogue?.ReadWindow ?? 0;

    // Only the one-shot read path may ask to keep an existing caption still.
    // The worker independently verifies and masks its HWND. Any uncertainty
    // falls back to a synchronous hide before capture.
    internal bool BeginRead()
    {
        if (input.Interactive && !input.Status.Expanded && drag == null && !menu.IsOpen &&
            !rightPressed && dialogue?.BeginRead() == true)
        {
            input.Control(true);
            RenderStatus();
            if ((Native.GetWindowLong(hwnd, -20) & 0x20) != 0) return true;
        }
        Control(true);
        return false;
    }

    internal void Control(bool active)
    {
        input.Control(active);
        dialogue?.EndRead();
        // Writes and fallback reads must hide the protected HWND immediately.
        UpdateDialogue();
        RenderStatus();
    }

    private void Animate(bool enabled)
    {
        enabled &= SystemParameters.ClientAreaAnimation;
        if (enabled == breathing) return;
        breathing = enabled;
        var animation = enabled
            ? new DoubleAnimation(1, .93, TimeSpan.FromMilliseconds(800)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
            : null;
        pulse.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        pulse.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    private void RenderStatus()
    {
        var s = input.Status;
        bool interactive = input.Interactive;
        if (hwnd == 0 || drawn == (s, interactive)) return;
        if (!interactive)
        {
            CancelPress();
            tip.IsOpen = false;
        }
        if (!interactive || drawn?.status.Mic != s.Mic || drawn?.status.Expanded != s.Expanded || drawn?.status.Dark != s.Dark)
            menu.IsOpen = false;
        var prior = drawn;
        drawn = (s, interactive);
        if (prior?.interactive != interactive)
        {
            IsHitTestVisible = interactive;
            int flags = Native.GetWindowLong(hwnd, -20);
            Native.SetWindowLong(hwnd, -20, interactive ? flags & ~0x20 : flags | 0x20);
        }
        if (prior?.status == s) return;
        if (prior?.status.Dark != s.Dark || prior?.status.Mic != s.Mic) Paint(s);
        string phase = s.Review ? "等待你确认" : s.State switch
        {
            "listening" when s.Mic => "正在听", "thinking" => "思考中", "talking" => "播报中",
            "working" => "操作中", "paused" => "已暂停", _ => "待命"
        };
        tip.Content = NativeText.English
            ? $"Local Dive · {NativeText.T(phase)} · Mic {(s.Mic ? "on" : "off")}\nFull desktop access · Ctrl+Alt+F10 to stop"
            : $"本机 Dive · {phase} · 麦克风{(s.Mic ? "开" : "关")}\n全桌面可见、可操作 · Ctrl+Alt+F10 急停";
        System.Windows.Automation.AutomationProperties.SetName(surface, (string)tip.Content);
        Animate(s.State is "talking" or "thinking" || s.Mic && s.State == "listening");
    }

    private void Paint(LocalBadgeStatus s)
    {
        var face = s.Dark ? Ink(255, 25) : Ink(255, 249);
        var ink = s.Dark ? Brushes.White : Ink(255, 20);
        var edge = s.Dark ? Ink(255, 172) : Ink(255, 91);
        tip.Background = face;
        tip.BorderBrush = edge;
        tip.Foreground = ink;
        flower.Fill = s.Dark ? Orange : face;
        flower.Stroke = s.Dark ? new SolidColorBrush(Color.FromRgb(255, 174, 109)) : edge;
        arrow.Fill = s.Dark ? Brushes.Black : ink;
        // The mic indicator is always explicit, including while muted.
        stamp.Background = s.Mic ? (s.Dark ? Orange : ink) : face;
        stamp.BorderBrush = s.Mic ? face : (s.Dark ? Orange : edge);
        mic.Stroke = s.Mic ? face : ink;
        mic.Data = Geometry.Parse(s.Mic
            ? "M6.5 4A2.5 2.5 0 0 1 11.5 4V8.5A2.5 2.5 0 0 1 6.5 8.5Z M3.8 8A5.2 5.2 0 0 0 14.2 8 M9 13.3V16 M6.5 16H11.5"
            : "M6.6 4A2.5 2.5 0 0 1 11.5 4V7.2 M3.8 8A5.2 5.2 0 0 0 12 12.2 M14 9.4L14.2 8 M9 13.3V16 M6.5 16H11.5 M2.5 2.5L15.5 15.5");
    }

    private void ShowMenu()
    {
        var s = input.Status;
        var ink = tip.Foreground;
        var hover = s.Dark ? new SolidColorBrush(Color.FromRgb(75, 45, 24)) : Ink(255, 228);
        var rows = new StackPanel();
        void Item(string label, Action action, string hint = "")
        {
            var row = new DockPanel { LastChildFill = true };
            var shortcut = new TextBlock { Text = hint, Foreground = ink, Opacity = .68, Margin = new Thickness(14, 0, 0, 0) };
            DockPanel.SetDock(shortcut, Dock.Right);
            row.Children.Add(shortcut);
            row.Children.Add(new TextBlock { Text = label, Foreground = ink });
            var hit = new Border
            {
                Background = Brushes.Transparent, CornerRadius = new CornerRadius(6), Cursor = Cursors.Hand,
                Padding = new Thickness(10, 7, 10, 7), Child = row
            };
            hit.MouseEnter += (_, _) => hit.Background = hover;
            hit.MouseLeave += (_, _) => hit.Background = Brushes.Transparent;
            hit.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                menu.IsOpen = false;
                if (input.Interactive) action();
            };
            rows.Children.Add(hit);
        }
        Item(NativeText.T(s.Expanded ? "收起主窗口" : "展开主窗口"), () => input.Click("toggle"));
        Item(NativeText.T(s.Mic ? "关闭麦克风" : "开启麦克风"), () => input.Click("mic"));
        if (guides.Any) Item(NativeText.T("清除屏幕标记"), () => ClearGuides(null));
        rows.Children.Add(new Border { Background = ink, Opacity = .2, Margin = new Thickness(8, 4, 8, 4), Height = 1 });
        Item(NativeText.T("退出本机 Dive"), stop, "Ctrl+Alt+F10");
        menu.Child = new Border
        {
            Child = rows, CornerRadius = new CornerRadius(10), Background = tip.Background, BorderBrush = tip.BorderBrush,
            BorderThickness = new Thickness(1), Padding = new Thickness(4)
        };
        menu.IsOpen = true;
    }
}

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Shape = System.Windows.Shapes.Path;

namespace Pogo.WindowsClient;

// Shared, non-activating dialogue view. In local mode the icon is the
// independent input/stop surface, so this window only draws the chat.
internal sealed class DiveOverlay : Window
{
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);

    // DXGI can flag the entire monitor as protected whenever Windows excludes
    // one overlay. During capture use a separate, content-free indicator.
    // The private conversation HWND never changes its display affinity.
    private readonly bool activityOnly;
    private readonly nint localBadge;
    private bool dark, concealed, protectedWindow, frozen, quiet;
    private readonly DiveOverlayState view = new();
    internal int HistoryCount => view.History.Lines.Count;
    internal int PreviewTurns => (latest.Visible ? 1 : 0) + (previous.Visible ? 1 : 0);
    internal bool PreviewVisible => PreviewTurns != 0;
    internal bool ReplyVisible => latest.ReplyVisible;
    internal bool PendingVisible => pending.IsVisible && prompt.Text.Length > 0;
    private readonly DispatcherTimer clock;
    private readonly StackPanel row = new() { Orientation = Orientation.Horizontal };
    private readonly ScaleTransform pulse = new();
    private readonly Border badge;
    private readonly StackPanel anchor = new() { VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock review = Label(12, "#A8D3FF");
    private readonly TextBlock recent = Label(13, "#EDF4FF");
    private readonly TextBlock prompt = Label(14, "#FFF0DB");
    private readonly Border pending;
    private Drawing.Rectangle[] guides = [];
    private readonly Border summary;
    private DiveOverlayHistory? history;
    private bool interactive, reviewable, pressedReview;
    private Drawing.Point? pin;
    private DiveDrag? drag;
    private readonly DispatcherTimer dragClock;
    private int generation;
    private readonly FrameworkElement mark;
    private readonly bool hotkey;
    private readonly TextBlock status = Label(13, "#FFFFFF");
    private readonly TextBlock stop;
    private readonly TurnBubbles latest = new(false), previous = new(true);
    private readonly TranslateTransform slide = new();
    private readonly ScaleTransform fit = new();
    private Size measured;
    private double anchorWidth;
    private bool dockLeft;
    private readonly Border conversation;
    private nint hwnd;
    private bool inTask, paused, canWrite, breathing, sharing;
    private (string? Phase, DiveOverlayState.Preview Latest, DiveOverlayState.Preview Previous,
        bool Task, bool Paused, bool Writable, int Count, bool Incomplete, bool Reviewable, bool Quiet,
        string Pending)? rendered;

    private static Brush Ink(string color) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    private static TextBlock Label(double size, string color) => new()
    {
        FontSize = size, Foreground = Ink(color), TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, LineHeight = size + 7,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight
    };

    // The previous exchange is slightly more compact. The full, unabridged
    // transcript stays in the scrollable history even when these rows expire.
    private sealed class TurnBubbles
    {
        private readonly TextBlock user, agent;
        private readonly Border question, reply;
        internal StackPanel Panel { get; } = new();
        internal bool Visible => Panel.IsVisible && (question.IsVisible || ReplyVisible);
        internal bool ReplyVisible => reply.IsVisible && agent.Inlines.Count > 0;

        internal TurnBubbles(bool older)
        {
            int size = older ? 14 : 15;
            user = Label(size, "#172335");
            agent = Label(size, "#FFFFFF");
            question = Bubble(user, older ? 2 : 4);
            reply = Bubble(agent, older ? 3 : 7);
            Panel.Children.Add(question);
            Panel.Children.Add(reply);
            if (older) Panel.Opacity = .91;
        }

        private static Border Bubble(TextBlock text, int lines)
        {
            text.MaxWidth = 320;
            text.MaxHeight = lines * text.LineHeight;
            return new Border
            {
                Child = text, HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(6,17,17,17),
                BorderBrush = Ink("#28FFFFFF"), BorderThickness = new Thickness(1),
                Padding = new Thickness(14,9,14,9)
            };
        }

        internal void Theme(bool dark, Brush mine, Brush ink)
        {
            user.Foreground = ink;
            question.Background = mine;
            question.BorderBrush = Ink(dark ? "#98624026" : "#384873A5");
            reply.Background = Ink(dark ? "#F91B1A19" : "#F2171C26");
        }

        internal void Align(HorizontalAlignment alignment) =>
            question.HorizontalAlignment = reply.HorizontalAlignment = alignment;

        private string lastReply = "";
        internal void Display(DiveOverlayState.Preview value)
        {
            if (user.Text != value.User) user.Text = value.User;
            string text = DiveMarkdown.Preview(value.Agent, value.Source);
            if (text != lastReply)
            {
                DiveMarkdownView.SetAssistant(agent, text);
                lastReply = text;
            }
            question.Visibility = value.User.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            reply.Visibility = value.Agent.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            reply.Margin = new Thickness(0, value.User.Length > 0 ? 7 : 0, 0, 0);
            Panel.Visibility = value.Visible ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void Clear()
        {
            lastReply = user.Text = "";
            agent.Inlines.Clear();
        }
    }

    private FrameworkElement Logo()
    {
        // The two paths use the same 52-unit grid as connect/frontend/src/brand.svg.
        var flower = new Shape
        {
            Data = Geometry.Parse("M11.4 11.3C13.8 2.2 24.5 -1 31.7 5.8 41 3.3 48.8 11.1 46.7 20.4 53.5 27.3 49.3 38.8 40.7 41.1 38 50.1 27.4 53.2 20 46.6 10.7 48.8 3 41.1 5.4 31.7 -1.3 24.9 2.2 13.6 11.4 11.3Z"),
            Fill = dark ? Ink("#FF8838") : new RadialGradientBrush
            {
                Center = new Point(0.38,0.28), GradientOrigin = new Point(0.38,0.28),
                RadiusX = 0.78, RadiusY = 0.78,
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(161,233,255),0),
                    new GradientStop(Color.FromRgb(74,175,255),0.48),
                    new GradientStop(Color.FromRgb(45,109,244),1)
                }
            },
            Stroke = Ink(dark ? "#FFAE6D" : "#BBD9F4FF"), StrokeThickness = 1.25
        };
        var arrow = new Shape { Fill = Ink("#08111F"),
            Data = Geometry.Parse("M18.5 21C17.9 19 19.5 17.5 21.4 18.1L34.8 22.7C36.7 23.4 36.8 26 34.9 26.8L30.1 28.8Q29.1 29.2 28.7 30.3L26.9 35C26.1 37 23.5 36.8 22.9 34.9Z") };
        var canvas = new Canvas { Width = 52, Height = 52, Children = { flower, arrow } };
        return new Viewbox
        {
            Child = canvas, RenderTransform = pulse, RenderTransformOrigin = new Point(.5,.5),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(3)
        };
    }

    internal DiveOverlay(bool hotkey, bool dark, bool activityOnly=false, nint localBadge=0)
    {
        this.dark = dark;
        this.localBadge = localBadge;
        this.activityOnly = activityOnly;
        Title = "AwesomeDive";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = ShowActivated = Focusable = IsHitTestVisible = false;
        Topmost = true;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        Width = Height = 48;
        mark = Logo();
        stop = Label(11, "#D8E6FC");
        this.hotkey = hotkey;
        UpdateLabels();
        status.FontWeight = FontWeights.SemiBold;
        status.TextWrapping = TextWrapping.NoWrap;
        stop.TextAlignment = status.TextAlignment = TextAlignment.Center;
        badge = new Border
        {
            Background = Ink(dark ? "#F91B1A19" : "#EA182339"), BorderBrush = Ink("#42FFFFFF"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(15),
            Padding = new Thickness(12,4,12,4), Child = new StackPanel { Children = { status, stop } }
        };
        review.TextAlignment = TextAlignment.Center;
        anchor.Children.Add(mark);
        anchor.Children.Add(badge);
        // A zero-alpha pixel of a layered HWND is click-through even when
        // WPF hit testing is enabled. Include the spaces around the petals.
        anchor.Background = Ink("#01000000");
        recent.TextWrapping = TextWrapping.NoWrap;
        recent.MaxWidth = 206;
        summary = new Border
        {
            Margin = new Thickness(8,22,0,0), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12,6,12,6),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        conversation = new Border
        {
            Margin = new Thickness(10,14,0,0), ClipToBounds = true,
            Child = new StackPanel { RenderTransform = slide, Children = { latest.Panel, previous.Panel } }
        };
        prompt.MaxWidth = 320;
        prompt.MaxHeight = 3 * prompt.LineHeight;
        pending = new Border
        {
            Visibility = Visibility.Collapsed, Child = prompt, HorizontalAlignment = HorizontalAlignment.Left,
            Background = Ink("#FA2E2117"), BorderBrush = Ink("#EEFF8838"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11), Padding = new Thickness(12,8,12,8), Margin = new Thickness(0,0,0,7)
        };
        if (localBadge == 0)
        {
            ((StackPanel)badge.Child).Children.Add(review);
            summary.Child = recent;
            row.Children.Add(anchor);
            row.Children.Add(summary);
            row.Children.Add(conversation);
        }
        else
        {
            row.Orientation = Orientation.Vertical;
            conversation.Margin = new Thickness(0);
            summary.Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { recent, review } };
            row.Children.Add(pending);
            row.Children.Add(conversation);
            row.Children.Add(summary);
        }
        Theme(dark);
        // Non-activating windows can miss MouseMove outside their bounds.
        // Follow the pointer only during a local press, without DragMove()
        // or a global mouse hook. Never capture the history's scrollbar.
        dragClock = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        dragClock.Tick += (_,_) =>
        {
            if (Mouse.LeftButton == MouseButtonState.Released) CancelPress();
            else Refresh();
        };
        row.PreviewMouseLeftButtonDown += BeginPress;
        row.PreviewMouseLeftButtonUp += EndPress;
        row.LostMouseCapture += (_,_) => { if (!row.IsMouseCaptured) CancelPress(); };
        IsVisibleChanged += (_,_) => { if (!IsVisible) CancelPress(); };
        // A Viewbox would scale the new text into the old HWND for one frame,
        // shrinking the question, icon and history button while streaming.
        // Top-left layout can clip a new row until resize but never zooms.
        Content = new Border
        {
            ClipToBounds = true,
            Child = new Border
            {
                Child = row, LayoutTransform = fit,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
            }
        };
        clock = new DispatcherTimer(TimeSpan.FromMilliseconds(DiveOverlayState.RefreshMs), DispatcherPriority.Background,
            (_,_) => Refresh(), Dispatcher);
        SourceInitialized += (_,_) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
            Native.SetWindowLong(hwnd, -20, Native.GetWindowLong(hwnd, -20) | 0x08000000 | 0x80 | 0x20);
            // In addition to the existing own-process desktop redaction.
            if (!activityOnly) protectedWindow = SetWindowDisplayAffinity(hwnd, DiveOverlayState.ExcludeFromCapture);
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowMessage);
            if (localBadge == 0) Refresh();
        };
        Closed += (_,_) =>
        {
            CancelPress();
            clock.Stop();
            pulse.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            pulse.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            DropHistory();
            view.Clear();
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            recent.Text = "";
            prompt.Text = "";
            latest.Clear();
            previous.Clear();
            rendered = null;
            hwnd = 0;
        };
    }

    private void Theme(bool useDark)
    {
        dark = useDark;
        Resources["DiveMuted"] = stop.Foreground = Ink(dark ? "#D5D0CA" : "#D8E6FC");
        Resources["DiveAccent"] = review.Foreground = Ink(dark ? "#FFA463" : "#A8D3FF");
        recent.Foreground = Ink(dark ? "#F6F4F1" : "#EDF4FF");
        var ink = Ink(dark ? "#FFF4E9" : "#172335");
        var mine = Ink(dark ? "#FC3E291C" : "#FAF8FBFF");
        Resources["DiveMineInk"] = ink;
        Resources["DiveMine"] = mine;
        latest.Theme(dark, mine, ink);
        previous.Theme(dark, mine, ink);
        Resources["DivePanel"] = summary.Background = Ink(dark ? "#F91B1A19" : "#FA182339");
        Resources["DiveRow"] = Ink(dark ? "#2A2928" : "#303D54");
        Resources["DiveHover"] = Ink(dark ? "#603B23" : "#475E82");
        Resources["DiveCode"] = Ink(dark ? "#111110" : "#101928");
    }

    private nint WindowMessage(nint handle, int message, nint w, nint l, ref bool handled)
    {
        if (message != 0x0021) return 0; // WM_MOUSEACTIVATE
        handled = true;
        return 3; // MA_NOACTIVATE, allow the local mouse event without switching foreground.
    }

    private double ScreenScale => Math.Max(96, Native.GetDpiForWindow(hwnd)) / 96d;

    private void BeginPress(object sender, MouseButtonEventArgs e)
    {
        if (!interactive || drag != null || !anchor.IsMouseOver && (history != null || !reviewable)) return;
        var grip = localBadge == 0 ? anchor : row;
        var origin = grip.PointToScreen(new Point(grip.ActualWidth/2, 0));
        if (!Mouse.Capture(row, CaptureMode.SubTree)) return;
        pressedReview = reviewable;
        drag = new DiveDrag(Forms.Cursor.Position, new Drawing.Point((int)Math.Round(origin.X), (int)Math.Round(origin.Y)),
            ScreenScale, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);
        dragClock.Start();
        e.Handled = true;
    }

    private void CancelPress()
    {
        dragClock.Stop();
        drag = null;
        pressedReview = false;
        if (row.IsMouseCaptured) row.ReleaseMouseCapture();
    }

    private void EndPress(object sender, MouseButtonEventArgs e)
    {
        if (drag == null) return;
        e.Handled = true;
        Refresh(); // Include the last movement even on a very quick drag.
        bool open = drag is { Moved: false } && pressedReview && reviewable;
        CancelPress();
        if (!open) return;
        if (history != null) { CollapseHistory(); return; }
        history = new DiveOverlayHistory(CollapseHistory) { Margin = new Thickness(localBadge == 0 ? 10 : 0,0,0,0) };
        row.Children.Add(history);
        rendered = null;
        Refresh();
    }

    private void CollapseHistory()
    {
        DropHistory();
        Refresh();
    }

    private void DropHistory()
    {
        if (history == null) return;
        if (history.IsMouseCaptureWithin) Mouse.Capture(null);
        history.Clear();
        row.Children.Remove(history);
        history = null;
        rendered = null;
    }

    private void UpdateInteraction()
    {
        bool canDrag = !frozen && !concealed && DiveOverlayState.CanDrag(activityOnly, inTask, paused);
        bool canReview = canDrag && view.CanReview(inTask, paused);
        if (generation != view.Generation)
        {
            CancelPress();
            generation = view.Generation;
            rendered = null;
            DropHistory();
        }
        if (!canReview) DropHistory();
        if (interactive == canDrag && reviewable == canReview) return;
        if (!canDrag) CancelPress();
        interactive = canDrag;
        reviewable = canReview;
        IsHitTestVisible = canDrag;
        Cursor = canReview ? Cursors.Hand : canDrag && localBadge == 0 ? Cursors.SizeAll : Cursors.Arrow;
        int flags = Native.GetWindowLong(hwnd,-20);
        Native.SetWindowLong(hwnd,-20,canDrag ? flags & ~0x20 : flags | 0x20);
    }

    internal void SetTask(bool working, bool writable = false, bool held = false)
    {
        inTask = working;
        canWrite = writable;
        paused = held;
        Refresh();
    }

    internal void SetSharing(bool value)
    {
        if (!activityOnly || sharing==value) return;
        sharing=value;
        rendered=null;
        Refresh();
    }

    internal void Display(DiveDisplay frame, long received)
    {
        if (activityOnly) return; // No transcript, partial or history on this HWND.
        view.Update(frame, received);
        Refresh();
    }

    internal nint ReadWindow => frozen && IsVisible ? hwnd : 0;

    // Called synchronously on the UI thread. A protected read freezes the
    // existing surface, never shows a hidden one or changes its geometry.
    internal bool BeginRead()
    {
        if (localBadge == 0 || hwnd == 0 || concealed || frozen ||
            !OperatingSystem.IsWindowsVersionAtLeast(10,0,19041) ||
            !GetWindowDisplayAffinity(hwnd, out var affinity) ||
            !DiveOverlayState.MayFreeze(IsVisible, interactive, history != null,
                drag != null || Math.Abs(slide.Y) > .01, protectedWindow, affinity))
            return false;
        frozen = true;
        UpdateInteraction();
        return (Native.GetWindowLong(hwnd,-20) & 0x20) != 0;
    }

    internal void EndRead() => frozen = false;

    internal void ShowBesideBadge(bool visible, bool useDark, DiveDisplay? frame, bool quietResult,
        string question, Drawing.Rectangle[] reserved)
    {
        if (frozen)
        {
            // The pipe is serial, so ordinary badge polls cannot interleave.
            // If a control transition ever does arrive, fail closed.
            frozen = false;
            visible = false;
        }
        quiet = quietResult;
        guides = reserved;
        if (question != prompt.Text) prompt.Text = question;
        concealed = !visible;
        if (concealed && IsVisible)
        {
            Hide();
            slide.BeginAnimation(TranslateTransform.YProperty, null);
        }
        long now = Environment.TickCount64;
        view.Reading(!concealed && history == null, now);
        if (frame != null) view.Update(frame, now);
        if (useDark != dark) Theme(useDark);
        // Do not create the protected HWND at all during a first capture.
        if (hwnd == 0 && !concealed) new WindowInteropHelper(this).EnsureHandle();
        Refresh();
    }

    private void UpdateLabels()
    {
        stop.Text = NativeText.T(hotkey ? "急停 Ctrl+Alt+F10" : "托盘可断开");
        // Reserve space for voice labels so changing phase keeps the icon stable.
        status.MinWidth = NativeText.English ? 88 : 56;
    }

    internal void RefreshLanguage()
    {
        UpdateLabels();
        history?.RefreshLanguage();
        rendered = null;
        Refresh();
    }

    private void Refresh()
    {
        if (hwnd == 0 || frozen) return;
        long now = Environment.TickCount64;
        view.Expire(now);
        var interval = TimeSpan.FromMilliseconds(view.NextRefreshMs(now));
        if (clock.Interval != interval) clock.Interval = interval;
        UpdateInteraction();
        var lines = view.History.Lines;
        var next = (view.Phase, view.Latest, view.Previous, inTask, paused, canWrite, lines.Count,
            view.History.Incomplete, reviewable, quiet, prompt.Text);
        if (rendered != next)
        {
            var before = rendered;
            rendered = next;
            bool idle = !inTask && !sharing && view.Phase == null;
            mark.Width = mark.Height = idle ? 42 : 54;
            badge.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
            stop.Visibility = inTask || sharing ? Visibility.Visible : Visibility.Collapsed;
            string phase = NativeText.T(view.Status(inTask, paused, canWrite));
            status.Text = sharing ? NativeText.T("屏幕共享中") + (inTask ? " · " + phase : "") : phase;
            review.Visibility = reviewable ? Visibility.Visible : Visibility.Collapsed;
            review.Text = history != null ? NativeText.T("收起历史") : NativeText.T("查看历史") + $" · {lines.Count}";
            history?.ShowLines(view.History);
            if (before?.Latest != next.Latest) latest.Display(next.Latest);
            if (before?.Previous != next.Previous) previous.Display(next.Previous);
            bool previews = next.Latest.Visible || next.Previous.Visible;
            previous.Panel.Margin = new Thickness(0, next.Latest.Visible ? 13 : 0, 0, 0);
            conversation.Visibility = previews && history == null ? Visibility.Visible : Visibility.Collapsed;
            bool hint = !quiet && reviewable && !previews && history == null && lines.Count != 0;
            summary.Visibility = hint || (localBadge != 0 && reviewable && history == null)
                ? Visibility.Visible : Visibility.Collapsed;
            if (localBadge != 0)
            {
                // A pending decision stays separate from a later chat reply.
                // It has no command binding; only the host can retire it.
                pending.Visibility = view.ShowPending(prompt.Text, history != null)
                    ? Visibility.Visible : Visibility.Collapsed;
                recent.Visibility = hint ? Visibility.Visible : Visibility.Collapsed;
                review.Margin = new Thickness(hint ? 10 : 0,0,0,0);
                summary.Margin = new Thickness(0,previews ? 6 : 0,0,0);
            }
            if (!hint) recent.Text = "";
            else if (recent.Text.Length == 0 || before?.Count != lines.Count)
                recent.Text = DiveMarkdown.Summary(lines[^1], NativeText.T("你"));
            bool animate = localBadge == 0 && !idle && !paused && view.Phase != "muted" && SystemParameters.ClientAreaAnimation;
            if (animate != breathing)
            {
                breathing = animate;
                var wave = animate ? new DoubleAnimation(.95,1.035,TimeSpan.FromMilliseconds(920))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                      EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } } : null;
                pulse.BeginAnimation(ScaleTransform.ScaleXProperty, wave);
                pulse.BeginAnimation(ScaleTransform.ScaleYProperty, wave);
            }
            // Cache the natural size while unconstrained. A later layout pass
            // at the preceding window size must not feed back into SetWindowPos.
            row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            measured = row.DesiredSize;
            anchorWidth = anchor.DesiredSize.Width;
            // Only a new submission moves the stack. Clip the translating
            // contents to stable final bounds, keeping the icon and history
            // target stationary while additional stream chunks arrive.
            if (!conversation.IsVisible || !interactive || !SystemParameters.ClientAreaAnimation)
                slide.BeginAnimation(TranslateTransform.YProperty, null);
            else if (before is { } prior &&
                DiveOverlayState.Advances(prior.Latest, next.Latest, next.Previous))
            {
                double shift = latest.Panel.DesiredSize.Height + previous.Panel.Margin.Top;
                slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(
                    -shift, 0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
            }
        }

        if (localBadge != 0)
        {
            drag?.Move(Forms.Cursor.Position, ScreenScale);
            FollowBadge();
            return;
        }
        if (!interactive && !activityOnly) return; // Protected conversation is hidden during capture.
        nint foreground = activityOnly || !pin.HasValue ? Native.GetForegroundWindow() : 0;
        var pointer = Forms.Cursor.Position;
        double scale = ScreenScale;
        var moved = drag?.Move(pointer, scale);
        var screen = moved.HasValue ? Forms.Screen.FromPoint(pointer) :
            pin is { } saved ? Forms.Screen.FromPoint(saved) :
            foreground != 0 ? Forms.Screen.FromHandle(foreground) : Forms.Screen.FromPoint(pointer);
        var work = screen.WorkingArea;
        if (work.Width <= 0 || work.Height <= 0) return;
        var target = Drawing.Rectangle.Empty;
        if (activityOnly && foreground != 0 && Native.GetWindowRect(foreground, out var r))
            target = Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        scale = FitMonitor(work, scale);
        var size = PixelSize(scale);
        int fixedAnchor = interactive ? Math.Max(1,(int)Math.Ceiling(anchorWidth*scale)) : 0;
        var box = DiveOverlayState.Place(work,target,size,pointer,(int)Math.Round(12 * scale),fixedAnchor,moved ?? pin);
        if (interactive && (moved.HasValue || pin == null || !work.Contains(pin.Value)))
            pin = new Drawing.Point(box.Left + Math.Min(fixedAnchor,box.Width)/2, box.Top);
        // Show() and WM_DPICHANGED may adjust our initial bounds. Compare the
        // actual rectangle so a monitor switch cannot leave a clipped bubble.
        SetBounds(box);
    }

    internal void FollowBadge()
    {
        if (hwnd == 0 || frozen) return;
        if (concealed || (pending.Visibility != Visibility.Visible && conversation.Visibility != Visibility.Visible &&
                summary.Visibility != Visibility.Visible && history == null) ||
            !Native.GetWindowRect(localBadge, out var icon))
        {
            view.Reading(false, Environment.TickCount64);
            if (IsVisible) Hide();
            return;
        }
        var work = Forms.Screen.FromHandle(localBadge).WorkingArea;
        if (work.Width < 1 || work.Height < 1) return;
        double scale = Math.Max(96, Native.GetDpiForWindow(localBadge)) / 96d;
        scale = FitMonitor(work, scale);
        var bounds = Drawing.Rectangle.FromLTRB(icon.Left,icon.Top,icon.Right,icon.Bottom);
        var initial = DiveOverlayState.Beside(work, bounds, PixelSize(scale), scale, out bool left);
        if (DiveOverlayState.AvoidGuides(work,bounds,initial,guides) is not { } box)
        {
            view.Reading(false, Environment.TickCount64);
            if (IsVisible) Hide();
            return;
        }
        view.Reading(history == null, Environment.TickCount64);
        if (left != dockLeft)
        {
            dockLeft = left;
            var alignment = left ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            latest.Align(alignment);
            previous.Align(alignment);
            summary.HorizontalAlignment = alignment;
            pending.HorizontalAlignment = alignment;
        }
        SetBounds(box);
        if (!IsVisible)
        {
            Show();
            SetBounds(box);
        }
    }

    private double FitMonitor(Drawing.Rectangle work, double dpi)
    {
        double factor = DiveOverlayState.Fit(work.Size, dpi, localBadge != 0);
        if (fit.ScaleX != factor) fit.ScaleX = fit.ScaleY = factor;
        return dpi * factor;
    }

    private Drawing.Size PixelSize(double scale) => new(
        (int)Math.Ceiling(measured.Width * scale), (int)Math.Ceiling(measured.Height * scale));

    private void SetBounds(Drawing.Rectangle box)
    {
        if (!Native.GetWindowRect(hwnd, out var actual) ||
            Drawing.Rectangle.FromLTRB(actual.Left, actual.Top, actual.Right, actual.Bottom) != box)
            Native.SetWindowPos(hwnd, -1, box.Left, box.Top, box.Width, box.Height, 0x10);
    }
}

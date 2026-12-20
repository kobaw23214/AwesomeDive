using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Pogo.WindowsClient;

// The worker owns these windows. They never focus, click or type. Use one
// small, hollow ring per target rather than a layered full-desktop surface.
internal sealed class LocalGuides : IDisposable
{
    private sealed record Item(string Id, Surface? Ring, Surface? Label)
    {
        internal GuideLayers Visible => (Ring == null ? GuideLayers.None : GuideLayers.Ring) |
            (Label == null ? GuideLayers.None : GuideLayers.Label);
        internal void Close() { Label?.Close(); Ring?.Close(); }
    }

    private readonly List<Item> open = [];
    private LocalGuideFrame? frame;
    private GuideScrollWatch? scroll;
    internal Drawing.Rectangle[] Reserved { get; private set; } = [];
    internal bool Any => open.Count > 0;

    internal void Clear(string? id = null)
    {
        foreach (var item in open.Where(i => id == null || id == i.Id).ToArray())
        {
            open.Remove(item);
            item.Close();
        }
        Reserve();
        if (!Any) Detach();
    }

    internal bool Erase(LocalRequest request)
    {
        if (Expire()) return false;
        bool changed = false;
        for (int n = open.Count - 1; n >= 0; n--)
        {
            var item = open[n];
            var remove = GuideErase.Select(request, frame?.Id, item.Id, item.Visible);
            if (remove == GuideLayers.None) continue;
            if ((remove & GuideLayers.Ring) != 0)
            {
                item.Ring!.Close();
                item = item with { Ring = null };
            }
            if ((remove & GuideLayers.Label) != 0)
            {
                item.Label!.Close();
                item = item with { Label = null };
            }
            if (item.Visible == GuideLayers.None) open.RemoveAt(n);
            else open[n] = item;
            changed = true;
        }
        if (changed) Reserve();
        if (!Any) Detach();
        return changed;
    }

    public void Dispose() => Clear();

    private void Detach()
    {
        scroll?.Dispose();
        scroll = null;
        frame = null;
    }

    private void Reserve()
    {
        Reserved = open.SelectMany(v => new[] { v.Ring,v.Label })
            .OfType<Surface>().Select(s => s.Box).ToArray();
    }

    // Run both on the UI timer and before a selective erase. Revalidate the
    // view even when the user's last-input time did not change.
    internal bool Expire()
    {
        if (frame == null) return false;
        if (scroll is { Scrolled: false } &&
            frame.Current(Environment.TickCount64, LocalWorker.Activity()) &&
            open.All(i => (i.Ring == null || i.Ring.Protected) && (i.Label == null || i.Label.Protected))) return false;
        Clear();
        return true;
    }

    internal bool Show(LocalGuideFrame binding, LocalMark[] marks, Drawing.Rectangle icon)
    {
        Clear();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10,0,19041) ||
            !binding.Current(Environment.TickCount64,LocalWorker.Activity())) return false;
        bool complete = false;
        try
        {
            scroll = new GuideScrollWatch(binding.Owner);
            List<(LocalMark Mark, Drawing.Rectangle Ring, Drawing.Rectangle Work)> targets = [];
            foreach (var m in marks)
            {
                if (binding.Project(m) is not { } r) return false;
                var target = new Drawing.Rectangle(r.X, r.Y, r.W, r.H);
                var monitor = Forms.Screen.FromRectangle(target);
                var bounds = monitor.Bounds;
                // Do not bridge monitors with different pixel scales or point
                // at a gap in the virtual desktop. The icon remains reachable.
                if (!bounds.Contains(target) || target.IntersectsWith(icon)) return false;
                int extra = Math.Max(5, (30 - Math.Min(target.Width,target.Height) + 1)/2);
                target.Inflate(extra, extra);
                target.Intersect(bounds);
                if (target.Width < 8 || target.Height < 8 || target.IntersectsWith(icon)) return false;
                targets.Add((m,target,bounds));
            }
            var occupied = targets.Select(t => t.Ring).Append(icon).ToList();
            foreach (var (m,ring,work) in targets)
            {
                var outline = new Surface(Ring(ring));
                Surface? label = null;
                open.Add(new(m.Id,outline,null));
                if (!outline.Place(ring)) return false;
                if (!string.IsNullOrWhiteSpace(m.Text))
                {
                    var content = Caption(m.Text);
                    content.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                    var dpi = outline.Scale;
                    var size = new Drawing.Size((int)Math.Ceiling(content.DesiredSize.Width*dpi),
                        (int)Math.Ceiling(content.DesiredSize.Height*dpi));
                    var box = DiveOverlayState.GuideCaption(work,ring,size,occupied);
                    // Success must account for both requested layers. Never
                    // acknowledge text that could not actually be displayed.
                    if (!box.HasValue) return false;
                    label = new Surface(content);
                    open[^1] = new(m.Id,outline,label);
                    if (!label.Place(box.Value)) return false;
                    occupied.Add(box.Value);
                }
            }
            if (scroll.Scrolled || !binding.Current(Environment.TickCount64,LocalWorker.Activity())) return false;
            // The one-use projection has already been consumed. This copy
            // controls only the lifetime of the displayed guide.
            frame = binding with { Expires = Environment.TickCount64 + 20000 };
            Reserve();
            complete = true;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or COMException or ArgumentException) { return false; }
        finally { if (!complete) Clear(); }
    }

    private static readonly Brush Orange = new SolidColorBrush(Color.FromRgb(255,137,55));
    private static FrameworkElement Ring(Drawing.Rectangle r)
    {
        var g = new Grid();
        double round = Math.Min(r.Width, r.Height) * .28;
        // Opaque strokes absorb pointer presses. Only the actual transparent
        // hole over the app remains available for the user's own input.
        g.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Stroke = Brushes.Black, RadiusX=round, RadiusY=round, StrokeThickness=5, Opacity=.90
        });
        g.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Margin=new Thickness(1), Stroke=Orange, RadiusX=round, RadiusY=round, StrokeThickness=3
        });
        return g;
    }
    private static Border Caption(string text) => new()
    {
        Child = new TextBlock
        {
            Text = text, FontFamily=new FontFamily("Segoe UI, Microsoft YaHei UI"), FontSize=15,
            FontWeight=FontWeights.Medium, Foreground=new SolidColorBrush(Color.FromRgb(255,173,109)),
            MaxWidth=264, TextWrapping=TextWrapping.Wrap
        },
        Background=new SolidColorBrush(Color.FromRgb(23,20,18)), CornerRadius=new CornerRadius(9),
        Padding=new Thickness(11,6,11,7), BorderBrush=Orange, BorderThickness=new Thickness(1)
    };

    private sealed class Surface : Window
    {
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd,uint affinity);
        private nint hwnd;
        internal Drawing.Rectangle Box { get; private set; }
        internal double Scale => Math.Max(96,Native.GetDpiForWindow(hwnd))/96d;
        internal bool Protected => Native.GetWindowDisplayAffinity(hwnd,out uint a) &&
            a == DiveOverlayState.ExcludeFromCapture;
        internal Surface(FrameworkElement item)
        {
            Title = "AwesomeDive";
            ShowInTaskbar = Focusable = ShowActivated = false;
            WindowStyle = WindowStyle.None;
            Topmost = AllowsTransparency = UseLayoutRounding = true;
            ResizeMode = ResizeMode.NoResize;
            Background = Brushes.Transparent;
            Content = item;
            Width = Height = 1;
            // The label and painted ring must not forward a user's click to
            // an unrelated control below the guide. No mouse or key replay.
            PreviewMouseDown += (_,e) => e.Handled = true;
            PreviewMouseUp += (_,e) => e.Handled = true;
        }
        private static nint Message(nint h, int msg, nint w, nint l, ref bool handled)
        {
            if (msg != 0x0021) return 0;
            handled = true;
            return 4; // MA_NOACTIVATEANDEAT
        }
        internal bool Place(Drawing.Rectangle box)
        {
            hwnd = new WindowInteropHelper(this).EnsureHandle();
            Native.SetWindowLong(hwnd,-20,Native.GetWindowLong(hwnd,-20) | 0x08000080);
            HwndSource.FromHwnd(hwnd)?.AddHook(Message);
            Box = box;
            DpiChanged += (_,_) => Dispatcher.InvokeAsync(() =>
            {
                if (hwnd != 0 && !Move()) Hide();
            });
            if (!SetWindowDisplayAffinity(hwnd,DiveOverlayState.ExcludeFromCapture) || !Protected) return false;
            if (!Move()) return false;
            Show();
            return Move() && Protected;
        }
        private bool Move() => hwnd != 0 && Native.SetWindowPos(hwnd,-1,Box.X,Box.Y,Box.Width,Box.Height,0x10);
        protected override void OnClosed(EventArgs e) { hwnd=0; base.OnClosed(e); }
    }
}

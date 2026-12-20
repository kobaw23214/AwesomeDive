using System;
using System.Collections.Generic;
using System.Linq;

namespace Pogo.WindowsClient;

// Short-lived local evidence only. No screen copies, UIA provider calls,
// control values or text. A programmatic scroll need not advance the user's
// last-input stamp or change the foreground window's identity or rectangle.
internal sealed class LocalGuideLayout
{
    private const int MaxChildren = 256;
    private const int HScroll = 0x00100000, VScroll = 0x00200000;
    private readonly record struct View(nint Handle, ScreenRegion Region, int Bars,
        int? Horizontal, int? Vertical);

    private readonly List<View> views = [];
    private readonly uint dpi;
    private LocalGuideLayout(uint dpi) => this.dpi = dpi;

    internal static LocalGuideLayout? Read(nint root)
    {
        if (root == 0 || root != Native.GetForegroundWindow()) return null;
        uint dpi = Native.GetDpiForWindow(root);
        if (dpi == 0) return null;
        var result = new LocalGuideLayout(dpi);
        if (!result.Add(root)) return null;
        int children = 0;
        bool complete = true;
        // EnumChildWindows includes descendants. Never call it with a null
        // handle, which would enumerate unrelated top-level windows.
        Native.EnumChildWindows(root, (hwnd, _) =>
        {
            complete = ++children <= MaxChildren &&
                (!Native.IsWindowVisible(hwnd) || result.Add(hwnd));
            return complete;
        }, 0);
        return complete && root == Native.GetForegroundWindow() ? result : null;
    }

    private bool Add(nint hwnd)
    {
        if (!Native.GetWindowRect(hwnd,out var r)) return false;
        if (r.Right <= r.Left || r.Bottom <= r.Top) return true;
        int bars = Native.GetWindowLong(hwnd, -16) & (HScroll | VScroll);
        views.Add(new(hwnd,new(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top),bars,
            (bars & HScroll) != 0 ? Native.ScrollPosition(hwnd,0) : null,
            (bars & VScroll) != 0 ? Native.ScrollPosition(hwnd,1) : null));
        return true;
    }

    internal bool Matches(nint root)
    {
        var next = Read(root);
        return next != null && dpi == next.dpi && views.SequenceEqual(next.views);
    }
}

// Custom controls can report content scrolling even when no Win32 scrollbar
// exists. The OS delivers only this accessibility event, out of process, to
// the registering badge thread. It never observes keyboard or mouse events.
internal sealed class GuideScrollWatch : IDisposable
{
    private const uint ContentScrolled = 0x8015, SkipOwnProcess = 2;
    private static readonly Native.WinEvent Callback = Changed;
    [ThreadStatic] private static GuideScrollWatch? active;

    private readonly nint root;
    private nint registration;
    internal bool Scrolled { get; private set; }

    internal GuideScrollWatch(ScreenWindow owner)
    {
        active?.Dispose();
        if (owner.Handle == 0 || owner.Pid <= 0 || owner.Pid == Environment.ProcessId) return;
        root = owner.Handle;
        registration = Native.SetWinEventHook(ContentScrolled, ContentScrolled, 0, Callback,
            (uint)owner.Pid, 0, SkipOwnProcess);
        // If registration is unavailable, native geometry and input checks
        // remain in force. Never widen the subscription to all processes.
        if (registration != 0) active = this;
    }

    private static void Changed(nint token, uint kind, nint hwnd, int obj, int child, uint thread, uint time)
    {
        if (kind == ContentScrolled && active is { } watch && watch.registration == token &&
            hwnd != 0 && (watch.root == hwnd || Native.GetAncestor(hwnd,2) == watch.root))
            watch.Scrolled = true;
    }

    public void Dispose()
    {
        if (active == this) active = null;
        if (registration != 0) Native.UnhookWinEvent(registration);
        registration = 0;
    }
}

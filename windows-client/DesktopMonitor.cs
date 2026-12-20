using System;
using System.Runtime.InteropServices;

namespace Pogo.WindowsClient;

// One physical monitor, independent of the scaled desktop or detail image.
// The label describes the foreground window, not a player's internal mode.
internal static class DesktopMonitor
{
    private const uint Maximized = 0x01000000, Caption = 0x00c00000, ThickFrame = 0x00040000;
    private const int ExtendedFrameBounds = 9; // DWMWA_EXTENDED_FRAME_BOUNDS

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        internal bool Valid => Right > Left && Bottom > Top;
        internal bool Covers(Bounds r) => Left <= r.Left && Top <= r.Top && Right >= r.Right && Bottom >= r.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Bounds Monitor, Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowInfo
    {
        public int Size;
        public Bounds Window, Client;
        public uint Style, ExStyle, Status, BorderWidth, BorderHeight;
        public ushort Atom, Creator;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern bool GetWindowInfo(nint hwnd, ref WindowInfo info);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Bounds rect, int size);

    internal static string? Classify(Bounds monitor, Bounds work, Bounds visible, Bounds client, uint style)
    {
        if (!monitor.Valid || !work.Valid || !monitor.Covers(work) || !visible.Valid || !client.Valid) return null;
        // Even with a hidden taskbar an ordinary maximized window can have
        // full-size outer bounds. Require the content to fill the screen too.
        if ((style & Maximized) != 0 &&
            ((style & (Caption | ThickFrame)) != 0 || visible == work || client == work)) return "Windowed";
        if (!visible.Covers(monitor) || !client.Covers(monitor)) return "Windowed";
        // Spanning a monitor is ambiguous. Only an exact match is evidence.
        return visible == monitor && client == monitor ? "Monitor filled" : null;
    }

    internal static ScreenRegion? Area(nint hwnd)
    {
        var monitor=MonitorFromWindow(hwnd,0);
        var display=new MonitorInfo { Size=Marshal.SizeOf<MonitorInfo>() };
        if (monitor==0 || !GetMonitorInfoW(monitor,ref display) || !display.Monitor.Valid) return null;
        var r=display.Monitor;
        return new(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top);
    }

    internal static string? Read(nint hwnd)
    {
        var monitor = MonitorFromWindow(hwnd,0); // MONITOR_DEFAULTTONULL
        var display = new MonitorInfo { Size=Marshal.SizeOf<MonitorInfo>() };
        var window = new WindowInfo { Size=Marshal.SizeOf<WindowInfo>() };
        if (monitor==0 || !GetMonitorInfoW(monitor,ref display) || !GetWindowInfo(hwnd,ref window) ||
            DwmGetWindowAttribute(hwnd,ExtendedFrameBounds,out var visible,Marshal.SizeOf<Bounds>())!=0)
            return null;
        return Classify(display.Monitor,display.Work,visible,window.Client,window.Style);
    }
}

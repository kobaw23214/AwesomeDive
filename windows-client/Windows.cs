using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pogo.WindowsClient;

internal static class Native
{
    internal delegate bool EnumProc(nint hwnd, nint param);
    [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumProc callback, nint param);
    [DllImport("user32.dll")] internal static extern bool EnumChildWindows(nint root, EnumProc callback, nint param);
    internal delegate void WinEvent(nint registration, uint kind, nint hwnd,
        int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] internal static extern nint SetWinEventHook(uint first, uint last,
        nint module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(nint registration);
    [StructLayout(LayoutKind.Sequential)]
    private struct ScrollInfo
    {
        public uint Size, Mask;
        public int Minimum, Maximum;
        public uint Page;
        public int Position, TrackPosition;
    }
    [DllImport("user32.dll")] private static extern bool GetScrollInfo(nint hwnd, int bar, ref ScrollInfo info);
    internal static int? ScrollPosition(nint hwnd, int bar)
    {
        // SIF_POS on the window's own scrollbars. Do not send SBM_GETSCROLLINFO
        // or any other message into a possibly unresponsive target application.
        var info = new ScrollInfo { Size = (uint)Marshal.SizeOf<ScrollInfo>(), Mask = 4 };
        return GetScrollInfo(hwnd, bar, ref info) ? info.Position : null;
    }
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] internal static extern nint GetWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] internal static extern nint GetAncestor(nint hwnd, int flags);
    [DllImport("user32.dll")] internal static extern nint GetLastActivePopup(nint hwnd);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] internal static extern int SetWindowLong(nint hwnd, int index, int flags);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] internal static extern nint WindowFromPoint(Pt point);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(nint hwnd, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(nint hwnd, StringBuilder text, int size);
    [DllImport("user32.dll")] internal static extern bool GetClientRect(nint hwnd, out RectI rect);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint hwnd, out RectI rect);
    [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out uint value, int size);
    [DllImport("user32.dll")] internal static extern bool ClientToScreen(nint hwnd, ref Pt point);
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool GetWindowDisplayAffinity(nint hwnd, out uint value);
    [DllImport("user32.dll")] internal static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint hwnd, int id, uint mods, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] internal static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] internal static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool GetUserObjectInformation(nint obj, int index, StringBuilder text, int size, out int needed);
    [DllImport("kernel32.dll")] internal static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("advapi32.dll")] internal static extern bool OpenProcessToken(nint process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] internal static extern bool GetTokenInformation(SafeAccessTokenHandle token, int info, out int value, int size, out int needed);
    [StructLayout(LayoutKind.Sequential)] internal struct Pt { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] internal struct RectI { internal int Left, Top, Right, Bottom; }

    internal static bool Interactive()
    {
        if (!Environment.UserInteractive || WTSGetActiveConsoleSessionId() != SessionId) return false;
        nint desk = OpenInputDesktop(0, false, 1);
        if (desk == 0) return false;
        try
        {
            var name = new StringBuilder(128);
            return GetUserObjectInformation(desk, 2, name, name.Capacity * 2, out _)
                && name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desk); }
    }

    internal static readonly int SessionId = Process.GetCurrentProcess().SessionId;

    internal static string Caption(nint hwnd)
    {
        var title = new StringBuilder(512);
        GetWindowText(hwnd, title, title.Capacity);
        return title.ToString();
    }

    internal static string Class(nint hwnd)
    {
        var name = new StringBuilder(256);
        GetClassName(hwnd, name, name.Capacity);
        return name.ToString();
    }
}

internal readonly record struct Area(int X, int Y, int Width, int Height, uint Dpi)
{
    internal static Area Read(nint handle)
    {
        Native.Pt p = new();
        if (!Native.GetClientRect(handle, out var r) || !Native.ClientToScreen(handle, ref p)
            || r.Right < 1 || r.Bottom < 1) throw new InvalidOperationException();
        return new(p.X, p.Y, r.Right, r.Bottom, Native.GetDpiForWindow(handle));
    }
}

// No method accepts a window handle or process ID from the gateway. The user
// chooses one local instance. The self-test always uses a newly spawned child.
internal sealed class Target
{
    internal nint Handle { get; }
    internal int Pid { get; }
    private readonly uint thread;
    private readonly long started;
    private readonly string windowClass;
    private readonly string caption;
    private readonly string app;
    internal string AppName => app;
    internal bool IsNotepad => app.Equals("Notepad", StringComparison.OrdinalIgnoreCase);
    internal bool IsExcel => app.Equals("EXCEL", StringComparison.OrdinalIgnoreCase);
    // Supplied in the local approval dialog only, never by the model.
    internal string? NotepadPath { get; set; }
    internal TestWindow? Fixture { get; }

    // Both the auxiliary viewer and the full desktop bind the exact same
    // process, owner, window and integrity proof. No all-access process
    // handle is needed for a normal, possibly sandboxed application.
    private readonly ScreenWindow? binding;

    private Target(nint handle, TestWindow? fixture = null)
    {
        fixture?.Mark("child-process");
        Handle = handle;
        thread = Native.GetWindowThreadProcessId(handle, out int pid);
        if (thread == 0 || pid <= 0) throw new InvalidOperationException();
        Pid = pid;
        windowClass = Native.Class(handle);
        Fixture = fixture;
        if (fixture != null)
        {
            var process = fixture.Child;
            if (pid != process.Id || process.HasExited) throw new InvalidOperationException();
            started = process.StartTime.ToFileTimeUtc();
            caption = Native.Caption(handle);
            app = process.ProcessName;
        }
        else
        {
            binding = ScreenWindow.Read(handle);
            if (binding == null || binding.Pid != pid || ScreenWindow.DesktopChrome(windowClass) ||
                string.IsNullOrWhiteSpace(binding.Caption)) throw new InvalidOperationException();
            started = binding.Started;
            caption = binding.Caption;
            app = binding.ProcessName;
        }
        Check(false);
    }

    internal bool ForegroundAccess { get; private init; }

    // An ineligible foreground window is a refusal, never a reason to
    // search behind it. No address, process or caption comes from the peer.
    internal static Target CurrentApplication()
    {
        nint hwnd = Native.GetForegroundWindow();
        if (!Native.Interactive() || hwnd == 0 || Native.GetWindow(hwnd, 4) != 0)
            throw new InvalidOperationException();
        var target = new Target(hwnd) { ForegroundAccess = true };
        target.Check();
        return target;
    }

    internal static Target ForTest(TestWindow fixture) => new(fixture.Handle, fixture);

    public override string ToString() => app + "  ·  " + caption;

    internal static Target? Shareable(nint handle)
    {
        try
        {
            if (!NativeDesktop.Eligible(handle)) return null;
            var target = new Target(handle);
            if (!DesktopApp.ValidName(target.app) || UiProbe.Secret.IsMatch(target.app)) return null;
            return target;
        }
        catch { return null; } // Ineligible or vanished.
    }

    internal bool CanFocus()
    {
        try
        {
            Check(false);
            return NativeDesktop.Eligible(Handle) && Native.Caption(Handle) == caption;
        }
        catch { return false; }
    }

    internal static List<Target> Choices()
    {
        List<Target> items = new();
        if (!Native.Interactive()) return items;
        Native.EnumWindows((h, _) =>
        {
            try
            {
                if (Native.GetWindow(h, 4) != 0 || !Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                items.Add(new Target(h));
            }
            catch { /* Unknown, protected and disappearing windows are ineligible. */ }
            return true;
        }, 0);
        return items;
    }

    internal void Check(bool foreground = true)
    {
        Fixture?.Mark("window-binding");
        if (Native.GetWindowThreadProcessId(Handle, out int pid) != thread || pid != Pid ||
            Native.GetAncestor(Handle, 2) != Handle || Native.Class(Handle) != windowClass)
            throw new InvalidOperationException();
        if (Fixture != null)
        {
            Fixture.Mark("child-session");
            using var process = Process.GetProcessById(pid);
            if (process.StartTime.ToFileTimeUtc() != started || process.SessionId != Native.SessionId)
                throw new InvalidOperationException();
            Fixture.Mark("child-instance");
            if (Fixture.Child.HasExited || Fixture.Child.Id != pid || Native.Caption(Handle) != caption) throw new InvalidOperationException();
            Fixture.Mark("child-bound");
            return;
        }
        var current = ScreenWindow.Read(Handle);
        if (binding == null || current == null || !binding.Same(current) ||
            ForegroundAccess && !IsNotepad && !IsExcel && current.Caption != caption ||
            !Native.IsWindowEnabled(Handle) || !Native.Interactive() ||
            foreground && Native.GetForegroundWindow() != Handle ||
            Native.GetLastActivePopup(Handle) != Handle)
            throw new InvalidOperationException();
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pogo.WindowsClient;

// Resolve only the packaged x64 DLL. Do not load from PATH or the current
// directory. The Rust ABI never sees the user, lease or network request.
internal static class NativeDesktop
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EnumerateWindows(nint handles, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int VisibleWindow(nint handle);

    private static readonly nint Module = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "pogo_desktop.dll"),
        typeof(NativeDesktop).Assembly, DllImportSearchPath.System32);
    private static readonly EnumerateWindows Enumerate = Marshal.GetDelegateForFunctionPointer<EnumerateWindows>(
        NativeLibrary.GetExport(Module, "pogo_windows_v1"));
    private static readonly VisibleWindow Visible = Marshal.GetDelegateForFunctionPointer<VisibleWindow>(
        NativeLibrary.GetExport(Module, "pogo_visible_v1"));

    internal static bool Eligible(nint handle) => Visible(handle) == 1;

    internal static List<(string Name, Target Window)> Read(CancellationToken ct, out bool truncated)
    {
        ct.ThrowIfCancellationRequested();
        if (!Native.Interactive()) throw new InvalidOperationException();
        var handles = new nint[128];
        var pinned = GCHandle.Alloc(handles, GCHandleType.Pinned);
        int count;
        try { count = Enumerate(pinned.AddrOfPinnedObject(), (nuint)handles.Length); }
        finally { pinned.Free(); }
        if (count < 0 || count > handles.Length + 1) throw new InvalidOperationException();
        truncated = count > handles.Length;
        List<(string Name, Target Window)> result = [];
        foreach (var hwnd in handles.AsSpan(0, Math.Min(count, handles.Length)))
        {
            ct.ThrowIfCancellationRequested();
            if (Target.Shareable(hwnd) is not { } target) continue;
            if (result.Count >= 64) { truncated = true; break; }
            result.Add((target.AppName, target));
        }
        return result;
    }

    internal static DesktopList Snapshot(CancellationToken ct)
    {
        var list = Read(ct, out bool truncated);
        var current = Native.GetForegroundWindow();
        return new(list.Select(item => new DesktopApp(item.Name, item.Window.Handle == current)).ToArray(), truncated);
    }
}

internal sealed class ApplicationGrant
{
    private readonly ApplicationMenu<Target> menu = new();
    private readonly nint original;
    private readonly uint thread;
    private readonly int pid;
    private volatile bool issued;
    private volatile Target? switching;

    internal ApplicationGrant()
    {
        original = Native.GetForegroundWindow();
        thread = Native.GetWindowThreadProcessId(original, out pid);
        if (original == 0 || thread == 0 || pid <= 0) throw new InvalidOperationException();
    }

    // The one allowable effect of this operation is a foreground change.
    // Once issued, the menu is consumed permanently. Expiry,
    // lock and stop remain active until the gateway confirms release.
    internal bool Stable
    {
        get
        {
            // A launch may be handed off to a new process. A focus operation
            // can only move between the original and the pinned destination.
            if (issued && switching == null) return true;
            var target = switching;
            nint current = Native.GetForegroundWindow();
            if (current == original)
                return Native.GetWindowThreadProcessId(original, out int id) == thread && id == pid;
            return target != null && current == target.Handle && target.CanFocus();
        }
    }
    private static string NotepadPath => Path.Combine(Environment.SystemDirectory, "notepad.exe");

    internal void Invalidate() => menu.Invalidate();

    internal DesktopObservation Observe(CancellationToken ct)
    {
        var windows = NativeDesktop.Read(ct, out bool truncated);
        return menu.Observe(windows, truncated, File.Exists(NotepadPath));
    }

    internal ActionOutcome Invoke(DesktopAction action, Action check, CancellationToken ct)
    {
        var denied = new ActionOutcome("not_executed");
        var verified = new ActionOutcome("verified", "ui_state");
        var pending = new ActionOutcome("dispatched");
        if (issued || !menu.Take(action, out var target)) return denied;
        if (target != null)
        {
            // Re-check ambiguity, the actual window instance, and its local
            // permission before dispatch. No matching by process name alone.
            var list = NativeDesktop.Read(ct, out bool truncated);
            var matches = list.Where(x => x.Name.Equals(target.AppName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (truncated || matches.Count != 1 || matches[0].Window.Handle != target.Handle ||
                !target.CanFocus()) return denied;
            return WindowActivation.Focus(target, original, () =>
            {
                check();
                switching = target;
                issued = true;
            }, () => Stable, ct);
        }

        // Launch verifies a new eligible application window. Windows can
        // keep the previous application active. Focus is a separate command.
        var before = NativeDesktop.Read(ct, out bool incomplete);
        if (incomplete) return denied;
        var handles = before.Select(w => w.Window.Handle).ToHashSet();

        // No arguments, shell, URI, path or executable from the server.
        var start = new ProcessStartInfo(NotepadPath)
        {
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false
        };
        if (!Path.IsPathFullyQualified(start.FileName) || !File.Exists(start.FileName)) return denied;
        check();
        ct.ThrowIfCancellationRequested();
        issued = true;
        Process? process;
        try { process = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception) { return denied; }
        if (process == null) return denied;
        using (process)
        {
            // Windows 11 may hand off to the packaged app in another process.
            // A PID or an old Notepad window alone is insufficient evidence.
            long began = Stopwatch.GetTimestamp();
            while (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(began).TotalMilliseconds < 1250)
            {
                var windows = NativeDesktop.Read(ct, out bool partial);
                if (partial) return pending;
                foreach (var (_, app) in windows)
                {
                    if (!app.IsNotepad || handles.Contains(app.Handle)) continue;
                    try
                    {
                        NotepadDocument.CheckApp(app);
                        app.Check(false);
                        if (NativeDesktop.Eligible(app.Handle) && !ct.IsCancellationRequested) return verified;
                    }
                    catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { }
                }
                if (ct.WaitHandle.WaitOne(45)) break;
            }
        }
        return pending;
    }
}

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Pogo.WindowsClient;

// Separate from the paired management worker. The native desktop is exposed
// only to the exact local application in this build via its inherited pipes.
// No listening socket, reusable grant, launcher arguments, or saved identity.
internal static class LocalWorker
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint ExitStatus, Peb, Affinity, BasePriority, ProcessId, ParentId;
    }
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int infoClass,
        out ProcessInfo info, int bytes, out int length);
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(nint handle);
    private const int Key = 0x5411;
    private const int MaxLine = 16384;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Stamp; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);

    // A session-local change detector. Never inspect keys, typed contents
    // or click destinations. Its value is not serialized, logged, or used
    // to infer that an operation succeeded.
    internal static uint? Activity()
    {
        LastInput value = new() { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref value) ? value.Stamp : null;
    }

    private static Process Parent()
    {
        int size = Marshal.SizeOf<ProcessInfo>();
        if (NtQueryInformationProcess(-1, 0, out var info, size, out var count) != 0 || count != size ||
            info.ProcessId != Environment.ProcessId || info.ParentId <= 0) throw Wire.Invalid();
        string hash = typeof(LocalWorker).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "AwesomeDiveHost").Value ?? throw Wire.Invalid();
        string expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "PogoDive.exe"));
        var parent = Process.GetProcessById(checked((int)info.ParentId));
        using var self = Process.GetCurrentProcess();
        if (parent.SessionId != self.SessionId || parent.StartTime > self.StartTime ||
            !string.Equals(parent.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(expected).HasFlag(FileAttributes.ReparsePoint)) throw Wire.Invalid();
        using var stream = File.OpenRead(expected);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), hash, StringComparison.OrdinalIgnoreCase) ||
            parent.HasExited) throw Wire.Invalid();
        return parent;
    }

    internal static int Run()
    {
        var read = GetStdHandle(-10);
        var write = GetStdHandle(-11);
        if (GetFileType(read) != 3 || GetFileType(write) != 3 || read == write || !Native.Interactive()) return 2;
        using var parent = Parent();
        using var input = new FileStream(new SafeFileHandle(read, false), FileAccess.Read);
        using var output = new FileStream(new SafeFileHandle(write, false), FileAccess.Write);
        using var lifetime = new CancellationTokenSource();
        var ct = lifetime.Token;
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        int stopped = 0;
        void Stop()
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0) return;
            try { lifetime.Cancel(); }
            finally { app.Dispatcher.InvokeAsync(app.Shutdown, DispatcherPriority.Send); }
        }
        var badge = new LocalDiveBadge(Stop);
        app.MainWindow = badge;
        var hwnd = new WindowInteropHelper(badge).EnsureHandle();
        bool hotkey = Native.RegisterHotKey(hwnd, Key, 0x4003, 0x79);
        HwndSource.FromHwnd(hwnd)!.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            if (msg == 0x0312 && w == Key) { handled = true; Stop(); }
            if (msg == 0x007e) Stop(); // screen layout changed
            return 0;
        });
        void Session(object sender, SessionSwitchEventArgs e) => Stop();
        void Power(object sender, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Suspend) Stop(); }
        SystemEvents.SessionSwitch += Session;
        SystemEvents.PowerModeChanged += Power;
        badge.Closed += (_, _) => Stop();
        parent.Exited += (_, _) => Stop();
        parent.EnableRaisingEvents = true;
        var guard = new DispatcherTimer(TimeSpan.FromMilliseconds(175), DispatcherPriority.Input,
            (_, _) => { if (parent.HasExited || !Native.Interactive()) Stop(); else badge.CheckGuides(); }, app.Dispatcher);
        var requests = new BlockingCollection<LocalRequest>(1);
        // The pipe reader remains available while a UIA call or image write
        // blocks. EOF revokes the native gate before the next preflight.
        badge.ContentRendered += Start;
        void Start(object? sender, EventArgs e)
        {
            badge.ContentRendered -= Start;
            if (ct.IsCancellationRequested) return;
            Task.Run(() =>
            {
                try { Receive(input, requests, ct); }
                catch { /* A malformed or broken pipe terminates this grant. */ }
                finally { Stop(); }
            });
            Task.Run(() =>
            {
                try
                {
                    using var desktop = new LocalDesktop(ct, Stop, activity: Activity, localBadge: hwnd,
                        avoidBadge:(task,controls)=>app.Dispatcher.Invoke(()=>badge.Avoid(task,controls)));
                    var idle = new LocalSamplerIdle();
                    bool useHiddenReads = false;
                    void Conceal()
                    {
                        useHiddenReads = true;
                        app.Dispatcher.Invoke(() => badge.Control(true));
                    }
                    while (!ct.IsCancellationRequested)
                    {
                        requests.TryTake(out var request, idle.Wait(Environment.TickCount64), ct);
                        if (idle.Expired(Environment.TickCount64))
                        {
                            desktop.Expire();
                            app.Dispatcher.Invoke(() => { badge.Restore(); badge.Control(false); });
                        }
                        if (request == null) continue;
                        if (!hotkey)
                        {
                            Reply(output, new { id = request.Id, ok = false, error = "hotkey" });
                            break;
                        }
                        if (request.Cmd == "check_overlay")
                        {
                            // Synthetic --check-ui only. Query our own HWND
                            // and its exclusion. No desktop sampler or input.
                            if (idle.Active) throw Wire.Invalid();
                            var result = app.Dispatcher.Invoke(() =>
                            {
                                bool held = false;
                                try
                                {
                                    if (badge.BeginRead() && badge.ReadWindow != 0)
                                    {
                                        var proof = new FullDesktopPrivacy();
                                        proof.VerifyOverlay(badge.ReadWindow);
                                        held = badge.PreviewVisible;
                                    }
                                }
                                catch (DesktopReadException) { /* hiding fallback */ }
                                finally { badge.Control(true); }
                                bool hidden = !badge.PreviewVisible;
                                badge.Control(false);
                                return new { id = request.Id, ok = true, held, hidden, restored = badge.PreviewVisible };
                            });
                            Reply(output, result);
                            continue;
                        }
                        if (request.Badge is { } status)
                        {
                            if (idle.SuspendFor(status))
                            {
                                desktop.Expire();
                                app.Dispatcher.Invoke(() => badge.Control(false));
                            }
                            var ack = app.Dispatcher.Invoke(() => new
                            {
                                id = request.Id, ok = true, gesture = badge.Poll(status, request.Display),
                                history_count = badge.HistoryCount, preview = badge.PreviewVisible,
                                reply_visible = badge.ReplyVisible, pending_visible = badge.PendingVisible,
                                preview_turns = badge.PreviewTurns
                            });
                            Reply(output, ack);
                            continue;
                        }
                        if (request.Cmd == "clear_marks")
                        {
                            bool erased = app.Dispatcher.Invoke(() => badge.EraseGuide(request));
                            if (erased || (request.Observation == null && request.Mark == null))
                                Reply(output, new { id = request.Id, ok = true, erased });
                            else Reply(output, new { id = request.Id, ok = false, error = "stale" });
                            continue;
                        }
                        if (request.Cmd == "annotate")
                        {
                            var frame = desktop.TakeGuide(request);
                            bool shown = frame != null && app.Dispatcher.Invoke(() =>
                                badge.ShowGuides(frame, request.Marks!));
                            if (shown) Reply(output, new { id = request.Id, ok = true });
                            else Reply(output, new { id = request.Id, ok = false, error = "stale" });
                            continue;
                        }
                        if (request.Cmd is "observe" or "act" or "suspend")
                            app.Dispatcher.Invoke(() => badge.ClearGuides(null));
                        // Drain local UI gestures and close any popup before
                        // allowing injected input, irrespective of host state.
                        bool hide = idle.HideBefore(request);
                        nint readWindow = 0;
                        if (hide)
                        {
                            readWindow = app.Dispatcher.Invoke(() =>
                            {
                                if (!useHiddenReads && request.Cmd == "observe" && !request.Control &&
                                    badge.BeginRead() && badge.ReadWindow != 0)
                                    return badge.ReadWindow;
                                badge.Control(true);
                                return (nint)0;
                            });
                        }
                        bool wasBlocked = hide || idle.Active;
                        desktop.Serve(request, output, readWindow, Conceal);
                        if (request.Cmd == "stop") break;
                        idle.Served(request, Environment.TickCount64);
                        if (request.Cmd=="release") app.Dispatcher.Invoke(()=>badge.Restore(request.Task));
                        if (wasBlocked && !idle.Active) app.Dispatcher.Invoke(() => badge.Control(false));
                    }
                }
                catch { /* The parent must treat a lost reply as unconfirmed. */ }
                finally { Stop(); }
            });
        }
        try { return app.Run(badge); }
        finally
        {
            guard.Stop();
            Interlocked.Exchange(ref stopped, 1);
            lifetime.Cancel();
            SystemEvents.SessionSwitch -= Session;
            SystemEvents.PowerModeChanged -= Power;
            if (hotkey) Native.UnregisterHotKey(hwnd, Key);
        }
    }

    private static void Receive(Stream input, BlockingCollection<LocalRequest> requests, CancellationToken ct)
    {
        byte[] data = new byte[MaxLine];
        long previous = 0;
        int used = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read = input.Read(data, used, data.Length - used);
                if (read <= 0) return;
                used += read;
                int at = Array.IndexOf(data, (byte)'\n', 0, used);
                if (at < 0) continue;
                // At most one request outstanding, so a second pipelined
                // command or a truncated request invalidates the channel.
                if (at + 1 != used || at == 0) return;
                var req = LocalRequest.Parse(data.AsMemory(0, at), previous);
                if (!requests.TryAdd(req)) return;
                previous = req.Id;
                used = 0;
            }
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static void Reply(Stream stream, object response)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(response, Wire.Json);
        try
        {
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
            stream.Flush();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

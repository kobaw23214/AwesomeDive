using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pogo.WindowsClient;

// Poll only exchanges aggregate metadata. One pixel copy per poll is
// permitted on separately opened desktop or overview handles.
[StructLayout(LayoutKind.Sequential)]
internal struct DesktopReport
{
    public int X, Y;
    public uint Width, Height, Columns, Rows, Reason, Changed, Repeating, Motion, Attention, Events, Regions, Largest, Prior;
}

internal sealed class DesktopSampler : IDisposable
{
    internal sealed class ProtectedContentException : InvalidOperationException { }
    private static class Api
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate nint OpenFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int TargetFn(nint ctx, int x, int y, uint width, uint height);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int PollFn(nint ctx, [In] DesktopHint[] hints, uint count, out DesktopReport report,
            [Out] byte[] map, uint capacity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void CloseFn(nint ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int CopyFn(nint ctx, [Out] int[] pixels, uint width, uint height, uint length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int DesktopFn(nint ctx, [Out] int[] pixels, uint width, uint height, uint length,
            uint x, uint y, uint sourceWidth, uint sourceHeight);

        private static readonly nint Module = NativeLibrary.Load(
            Path.Combine(AppContext.BaseDirectory, "pogo_desktop.dll"),
            typeof(DesktopSampler).Assembly, DllImportSearchPath.System32);
        private static T Load<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(Module, name));
        internal static readonly OpenFn OpenDesktop = Load<OpenFn>("pogo_agent_desktop_open_v1");
        internal static readonly DesktopFn Desktop = Load<DesktopFn>("pogo_agent_desktop_copy_v1");
        internal static readonly OpenFn OpenOverview = Load<OpenFn>("pogo_agent_overview_open_v1");
        internal static readonly CopyFn Copy = Load<CopyFn>("pogo_agent_overview_copy_v1");
        internal static readonly OpenFn Open = Load<OpenFn>("pogo_lab_open_v1");
        internal static readonly TargetFn Target = Load<TargetFn>("pogo_lab_target_v1");
        internal static readonly PollFn Poll = Load<PollFn>("pogo_lab_poll_v1");
        internal static readonly CloseFn Close = Load<CloseFn>("pogo_lab_close_v1");
        static Api() { }
    }

    private readonly int owner = Environment.CurrentManagedThreadId;
    private readonly byte[] map = new byte[256 * 256];
    private nint context;
    internal DesktopSampler(bool overview = false, bool full = false)
    {
        if (Marshal.SizeOf<DesktopHint>() != 20 || Marshal.SizeOf<DesktopReport>() != 60)
            throw new InvalidOperationException();
        if (overview && full) throw new InvalidOperationException();
        context = full ? Api.OpenDesktop() : overview ? Api.OpenOverview() : Api.Open();
        if (context == 0) throw new InvalidOperationException();
    }

    private void CheckThread()
    {
        if (owner != Environment.CurrentManagedThreadId) throw new InvalidOperationException();
    }

    internal void BindTarget(int x, int y, int width, int height)
    {
        CheckThread();
        if (width <= 0 || height <= 0 || Api.Target(context,x,y,(uint)width,(uint)height) != 1)
            throw new InvalidOperationException();
    }

    internal DesktopReport Poll(DesktopHint[] hints, int count)
    {
        CheckThread();
        if (context == 0 || (uint)count > Math.Min(hints.Length, 64)) throw new InvalidOperationException();
        int status = Api.Poll(context, hints, (uint)count, out var report, map, (uint)map.Length);
        if (status == -5) throw new ProtectedContentException();
        if (status is not (1 or 2) || (status == 2) != (report.Reason != 0) ||
            report.Width is 0 or > 16384 || report.Height is 0 or > 16384 ||
            report.Columns != (report.Width + 63) / 64 || report.Rows != (report.Height + 63) / 64 ||
            report.Events > count || report.Changed > report.Columns * report.Rows)
            throw new InvalidOperationException();
        return report;
    }

    internal void CopyOverview(int[] buffer, int width, int height)
    {
        CheckThread();
        if (context == 0 || width is < 1 or > 800 || height is < 1 or > 600 ||
            buffer.Length != width * height || Api.Copy(context, buffer, (uint)width, (uint)height, (uint)buffer.Length) != 1)
            throw new InvalidOperationException();
    }
    internal void CopyDesktop(int[] buffer, int width, int height, int x, int y, int sourceWidth, int sourceHeight)
    {
        CheckThread();
        if (context == 0 || width is < 1 or > 1920 || height is < 1 or > 1920 ||
            x < 0 || y < 0 || sourceWidth < width || sourceHeight < height || buffer.Length != width * height ||
            Api.Desktop(context, buffer, (uint)width, (uint)height, (uint)buffer.Length,
                (uint)x, (uint)y, (uint)sourceWidth, (uint)sourceHeight) != 1)
            throw new InvalidOperationException();
    }

    // The action path retains its own 1920 limit and coordinate map.
    internal void CopyPreview(int[] buffer,int width,int height,int sourceWidth,int sourceHeight)
    {
        CheckThread();
        if (context==0 || width is <1 or >2160 || height is <1 or >2160 ||
            sourceWidth<width || sourceHeight<height || buffer.Length!=width*height ||
            Api.Desktop(context,buffer,(uint)width,(uint)height,(uint)buffer.Length,
                0,0,(uint)sourceWidth,(uint)sourceHeight)!=1) throw new InvalidOperationException();
    }

    internal ReadOnlySpan<byte> Classification => map;

    internal byte[] Map(in DesktopReport report) =>
        map.AsSpan(0, checked((int)(report.Columns * report.Rows))).ToArray();

    public void Dispose()
    {
        CheckThread();
        if (context != 0) Api.Close(context);
        context = 0;
        Array.Clear(map);
    }
}

internal sealed record LabSnapshot(DesktopReport Frame, byte[] Map, bool Uia, long Samples, long Selected,
    long Events, long VisualChanges, long UiaOnly, long Prior, uint LastReason, double Rate, double AverageMs);

// One foreground experiment at a time. UI rendering polls the latest summary
// rather than queueing an update for every frame on the UI thread.
internal sealed class LabSession
{
    private readonly CancellationTokenSource cancel = new();
    private readonly int targetHz;
    private readonly Func<bool> interactive;
    private LabSnapshot? latest;
    private volatile bool finished;
    internal bool Finished => finished;
    internal string Result { get; private set; } = "";
    internal LabSnapshot? Read() => Interlocked.Exchange(ref latest, null);
    internal void Stop() { lock (cancel) { if (!finished) cancel.Cancel(); } }

    internal LabSession(int targetHz, Func<bool> interactive)
    {
        if (targetHz is not (6 or 12 or 24)) throw new ArgumentOutOfRangeException(nameof(targetHz));
        this.targetHz = targetHz;
        this.interactive = interactive;
        var thread = new Thread(Run) { Name = "Pogo Dive local sampler", IsBackground = true };
#if WINDOWS
        thread.SetApartmentState(ApartmentState.MTA);
#endif
        thread.Start();
    }

    private void Run()
    {
        bool opened = false;
        try
        {
            if (!interactive() || cancel.IsCancellationRequested) return;
            using var capture = new DesktopSampler();
            opened = true;
            using var events = new DesktopEvents();
            var hints = new DesktopHint[64];
            var clock = Stopwatch.StartNew();
            long samples = 0, kept = 0, eventCount = 0, changed = 0, uiaOnly = 0, prior = 0;
            uint lastReason = 0;
            double work = 0, next = 0;
            while (!cancel.IsCancellationRequested)
            {
                if (!interactive()) break;
                double before = clock.Elapsed.TotalMilliseconds;
                var count = events.Drain(hints);
                var report = capture.Poll(hints, count);
                Array.Clear(hints, 0, count);
                if (cancel.IsCancellationRequested || !interactive()) break;
                double now = clock.Elapsed.TotalMilliseconds;
                work += now - before;
                samples++;
                if (report.Changed > 0) changed++;
                eventCount += report.Events;
                prior += report.Prior;
                if (report.Reason != 0)
                {
                    kept++;
                    lastReason = report.Reason;
                    if (report.Changed == 0 && (report.Reason & 8) != 0 && (report.Reason & 32) == 0) uiaOnly++;
                }
                double hz = samples < 2 ? 0 : (samples - 1) * 1000.0 / Math.Max(1, now);
                Interlocked.Exchange(ref latest, new LabSnapshot(report, capture.Map(report), events.Available,
                    samples, kept, eventCount, changed, uiaOnly, prior, lastReason, hz, work / samples));
                // Skip missed ticks instead of trying to catch up after a slow acquisition.
                double period = 1000.0 / targetHz;
                next += period;
                if (next <= now) next = now + period;
                if (cancel.Token.WaitHandle.WaitOne((int)Math.Ceiling(next - now))) break;
            }
            if (!cancel.IsCancellationRequested) Result = "桌面已锁定或离开本机会话，采样已停止。";
        }
        catch (Exception)
        {
            Result = opened ? "画面不可用或显示环境变化，已停止采样。请检查屏幕保护、显卡和显示器布局。"
                : "无法启动桌面采集。请检查 DXGI 支持、显示器布局及本地组件。";
        }
        finally
        {
            lock (cancel)
            {
                if (cancel.IsCancellationRequested || Result == "") Result = "采样已停止，画面已释放。";
                Interlocked.Exchange(ref latest, null);
                finished = true;
                cancel.Dispose();
            }
        }
    }
}

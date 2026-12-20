using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// A single DXGI owner per desktop lease. Polls keep the native canvas and
// region selector warm, but no background PNG or queue of pictures exists.
internal sealed class FullDesktopCapture : IDisposable
{
    internal sealed record Picture(ScreenLayout Layout, int[] Pixels, long Revision,
        nint Foreground = 0, long ForegroundEpoch = 0) : IDisposable
    {
        public void Dispose() => Array.Clear(Pixels);

        internal Screenshot? Encode()
        {
            var pin = GCHandle.Alloc(Pixels, GCHandleType.Pinned);
            var output = new byte[2 * 1024 * 1024];
            try
            {
                using var bitmap = new Bitmap(Layout.Width, Layout.Height, Layout.Width * 4, PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
                using var stream = new MemoryStream(output, true);
                stream.SetLength(0);
                bitmap.Save(stream, ImageFormat.Png);
                if (stream.Length == 0 || stream.Length > output.Length) return null;
                return new(stream.ToArray(), Layout.Width, Layout.Height, UiProbe.Id());
            }
            catch (Exception e) when (e is ExternalException or NotSupportedException or IOException)
            {
                return null; // The caller can request a smaller fresh image.
            }
            finally
            {
                pin.Free();
                CryptographicOperations.ZeroMemory(output);
            }
        }
    }

    private sealed record Read(ScreenRegion? Crop, int Longest, bool Observe)
    {
        internal readonly TaskCompletionSource<Picture> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly GrantTrace trace;
    private readonly Action accessLost;
    private readonly Func<bool> authorized;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object gate = new();
    private Read? requested;
    private bool paused, closed, idle, pixelBinding, watchForeground;
    private long revision, foregroundEpoch;

    internal long ForegroundEpoch => Interlocked.Read(ref foregroundEpoch);
    // The copy can precede UIA and privacy checks by hundreds of milliseconds.
    // Only a completed view with an actual foreground has foreground evidence
    // to invalidate. Recovery-only Open/Focus entries remain independent.
    internal void BindView(Picture frame, bool hasForeground)
    {
        lock (gate)
        {
            if (closed || paused || !pixelBinding || frame.Revision != revision ||
                hasForeground && (frame.Foreground == 0 || frame.ForegroundEpoch != foregroundEpoch))
                throw new DesktopReadException();
            watchForeground = hasForeground;
        }
    }

    // A dispatched action may itself change the foreground. Retire its
    // one-shot view before dispatch, without weakening the separate input
    // epoch and DXGI validity checks or cancelling the action's receipt.
    internal void ConsumeView(Picture frame)
    {
        lock (gate)
            if (frame.Revision == revision) watchForeground = false;
    }

    // Under gate, publish a real observation or invalidate its pixel binding.
    private long AdvanceLocked(bool hasPixels)
    {
        pixelBinding = hasPixels;
        watchForeground = false;
        long next = Interlocked.Increment(ref revision);
        trace.Changed(next);
        return next;
    }

    internal long Revision => Interlocked.Read(ref revision);
    internal Task Ready(CancellationToken ct) => ready.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

    internal FullDesktopCapture(GrantTrace trace, Func<bool> authorized, Action accessLost)
    {
        this.trace = trace;
        this.accessLost = accessLost;
        this.authorized = authorized;
    }

    internal void Start()
    {
        var thread = new Thread(Sample) { IsBackground = true, Name = "Pogo Dive desktop" };
#if WINDOWS
        thread.SetApartmentState(ApartmentState.MTA);
#endif
        thread.Start();
    }

    internal Picture Get(ScreenRegion? crop, int longest, bool observe, CancellationToken ct)
    {
        var read = new Read(crop, longest, observe);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (closed || paused) throw new InvalidOperationException();
            if (requested != null) throw new DesktopReadException();
            requested = read;
            Monitor.PulseAll(gate);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(1400);
        using var stop = timeout.Token.Register(() => read.Reply.TrySetCanceled(timeout.Token));
        try { return read.Reply.Task.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            trace.ReadFailure(GrantTrace.ReadIssue.Timeout);
            throw new DesktopReadException();
        }
    }

    private void Sample()
    {
        DesktopSampler? sensor = null;
        DesktopEvents? events = null;
        var hints = new DesktopHint[64];
        (nint Handle, int Pid, uint Thread) previous = default;
        int delay = 0;
        try
        {
            while (true)
            {
                Read? read;
                lock (gate)
                {
                    if (!paused && !closed && requested == null && delay > 0) Monitor.Wait(gate, delay);
                    if (closed) return;
                    if (paused)
                    {
                        events?.Dispose(); events = null;
                        sensor?.Dispose(); sensor = null;
                        idle = true;
                        Monitor.PulseAll(gate);
                        while (paused && !closed) Monitor.Wait(gate);
                        if (closed) return;
                        idle = false;
                    }
                    read = requested;
                }
                if (!authorized()) { accessLost(); return; }
                var stage = GrantTrace.ReadIssue.Open;
                Picture? image = null;
                bool protectedContent = false;
                try
                {
                    sensor ??= new DesktopSampler(full: true);
                    events ??= new DesktopEvents();
                    stage = GrantTrace.ReadIssue.Poll;
                    int n = events.Drain(hints);
                    var f = sensor.Poll(hints,n);
                    trace.Fusion(f, events.Available, f.Reason != 0, read != null, read != null);
                    nint foreground = Native.GetForegroundWindow();
                    int pid = 0;
                    uint thread = foreground == 0 ? 0 : Native.GetWindowThreadProcessId(foreground, out pid);
                    if (previous != (foreground, pid, thread))
                    {
                        previous = (foreground, pid, thread);
                        lock (gate)
                        {
                            Interlocked.Increment(ref foregroundEpoch);
                            if (watchForeground) AdvanceLocked(false);
                        }
                    }
                    delay = 100;
                    ready.TrySetResult();
                    if (read == null || read.Reply.Task.IsCompleted) continue;
                    stage = GrantTrace.ReadIssue.Copy;
                    var layout = ScreenLayout.Fit(new(f.X, f.Y, (int)f.Width, (int)f.Height), read.Crop, read.Longest);
                    image = new Picture(layout, new int[layout.Width * layout.Height], Revision,
                        foreground, ForegroundEpoch);
                    sensor.CopyDesktop(image.Pixels, layout.Width, layout.Height, layout.Region.X - f.X, layout.Region.Y - f.Y,
                        layout.Region.W, layout.Region.H);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // Display changes can invalidate DXGI duplication. Drop the
                    // handle and any old action binding, then reopen on this
                    // same thread. The caller decides whether to re-observe.
                    protectedContent = e is DesktopSampler.ProtectedContentException;
                    trace.ReadFailure(protectedContent ? GrantTrace.ReadIssue.ProtectedContent : stage);
                    lock (gate)
                    {
                        if (pixelBinding) AdvanceLocked(false);
                    }
                    image?.Dispose();
                    image = null;
                    sensor?.Dispose();
                    sensor = null;
                    delay = 500;
                    // Report an unavailable sensor via the first observe reply,
                    // including on startup, without revoking a valid grant.
                    ready.TrySetResult();
                }
                finally
                {
                    Array.Clear(hints);
                    if (read != null)
                    {
                        lock (gate)
                        {
                            requested = null;
                            if (image == null) read.Reply.TrySetException(new DesktopReadException(protectedContent));
                            else if (closed || paused || read.Reply.Task.IsCompleted) image.Dispose();
                            else
                            {
                                // Never publish a timed-out copy.
                                if (read.Observe) image = image with { Revision = AdvanceLocked(true) };
                                if (!read.Reply.TrySetResult(image)) image.Dispose();
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            Dispose();
            events?.Dispose();
            sensor?.Dispose();
        }
    }

    internal void SetPaused(bool pause, CancellationToken ct)
    {
        lock (gate)
        {
            if (closed || requested != null) throw new InvalidOperationException();
            paused = pause;
            if (!pause) idle = false;
            Monitor.PulseAll(gate);
            var t = Stopwatch.GetTimestamp();
            while (pause && !idle && !closed)
            {
                ct.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(t).TotalSeconds >= 1) throw new TimeoutException();
                Monitor.Wait(gate,20);
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            requested?.Reply.TrySetCanceled();
            requested = null;
            ready.TrySetCanceled();
            Monitor.PulseAll(gate);
        }
    }
}

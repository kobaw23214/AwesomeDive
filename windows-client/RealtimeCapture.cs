using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
#if WINDOWS
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
#endif

namespace Pogo.WindowsClient;

// A single grant owns one sampling lane. The lane alone may enter GDI or
// access the Rust buffer. The UI, WebSocket reader and stop path never wait
// for a target application to paint. Only explicit consumers encode a PNG.
internal sealed class RealtimeCapture : IDisposable
{
    // Full UIA walks bracket an explicit PNG. Only Describe produces
    // detached controls. BeforeEncode revalidates the grant without
    // starting a third walk. Background/freshness reads use Audit.
    internal enum Stage { Audit, Describe, BeforeEncode }
    internal readonly record struct Validation(bool Allowed, ObservedControls? Controls = null);
    internal delegate Validation Validate(CancellationToken token, Stage stage);
    internal readonly record struct Timing(TimeSpan Queue, TimeSpan Describe, TimeSpan Capture, TimeSpan Encode, TimeSpan Audit);
    internal sealed record Frame(Screenshot Shot, long Revision, ObservedControls Controls, Timing Times);

    internal interface ISurface : IDisposable
    {
        long Sample();
        // Background polling can coalesce changes. Explicit requests must
        // always re-read pixels even when DXGI hasn't seen a new present.
        bool ShouldSample(bool requested, out bool semantic)
        {
            semantic = false;
            return true;
        }
        Screenshot Encode();
    }

#if WINDOWS
    internal RealtimeCapture(Target target, Area area, Validate check,
        Action<long> changed, Action fault, CancellationToken lifetime, long seed = 0, GrantTrace? fusion = null, bool overview = false)
        : this(previous => new NativeSurface(target, area, Math.Max(previous, seed), fusion, overview), check, changed, fault, lifetime, fusion != null)
    {
        if (target.Fixture != null || !target.ForegroundAccess ||
            area.Width is < 1 or > 4096 || area.Height is < 1 or > 4096 ||
            (long)area.Width * area.Height > 4_000_000)
            throw new InvalidOperationException();
    }

    private static class NativeCapture
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate nint OpenFn(nint hwnd, int pid, int x, int y, int width, int height, uint dpi, long previous);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate long SampleFn(nint session, out nint pixels);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void CloseFn(nint session);

        private static readonly nint Module = NativeLibrary.Load(
            Path.Combine(AppContext.BaseDirectory, "pogo_desktop.dll"),
            typeof(RealtimeCapture).Assembly, DllImportSearchPath.System32);
        private static T Get<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(Module, name));
        internal static readonly OpenFn Open = Get<OpenFn>("pogo_capture_open_v1");
        internal static readonly SampleFn Sample = Get<SampleFn>("pogo_capture_sample_v1");
        internal static readonly CloseFn Close = Get<CloseFn>("pogo_capture_close_v1");
    }

    private sealed class NativeSurface : ISurface
    {
        private readonly Target target;
        private readonly Area area;
        private nint session, pixels;
        private readonly DesktopFusion? fusion;
        public bool ShouldSample(bool requested, out bool semantic)
        {
            semantic = false;
            if (fusion == null) return true;
            Check();
            bool sample = fusion.ShouldSample(requested, out semantic);
            Check();
            return sample;
        }

        internal NativeSurface(Target target, Area area, long previous, GrantTrace? trace, bool overview)
        {
            this.target = target;
            this.area = area;
            Check();
            session = NativeCapture.Open(target.Handle, target.Pid, area.X, area.Y, area.Width, area.Height, area.Dpi, previous);
            if (session == 0) throw new InvalidOperationException();
            if (trace != null)
            {
                try { fusion = new DesktopFusion(area, target.Pid, trace, overview); }
                catch { NativeCapture.Close(session); session = 0; throw; }
            }
        }

        private void Check()
        {
            target.Check();
            if (area != Area.Read(target.Handle)) throw new InvalidOperationException();
        }

        public long Sample()
        {
            Check();
            long version = NativeCapture.Sample(session, out pixels);
            if (version <= 0 || pixels == 0) throw new InvalidOperationException();
            Check();
            return version;
        }

        public Screenshot Encode()
        {
            if (session == 0 || pixels == 0) throw new InvalidOperationException();
            Check();
            if (fusion is { Overview:true })
            {
                var (w,h) = fusion.OverviewSize();
                int width = area.Width + OverviewLayout.Gap + w;
                int height = Math.Max(area.Height,h);
                var image = new int[checked(width*height)];
                var thumb = new int[checked(w*h)];
                GCHandle handle = default;
                try
                {
                    fusion.Copy(thumb,w,h);
                    for(int y=0;y<area.Height;y++)
                        Marshal.Copy(pixels + y*area.Width*4, image, y*width, area.Width);
                    OverviewLayout.Append(image, width, thumb, w, h);
                    handle = GCHandle.Alloc(image,GCHandleType.Pinned);
                    return EncodeBitmap(handle.AddrOfPinnedObject(), width, height, true);
                }
                finally
                {
                    if (handle.IsAllocated) handle.Free();
                    Array.Clear(image);
                    Array.Clear(thumb);
                }
            }
            return EncodeBitmap(pixels,area.Width,area.Height,false);
        }

        private Screenshot EncodeBitmap(nint data, int width, int height, bool withOverview)
        {
            // The Bitmap borrows Rust-owned BGRX pixels synchronously, before
            // the next sample. Use a non-growing stream so oversized PNGs
            // fail closed without creating abandoned intermediate buffers.
            using var bitmap = new Bitmap(width, height, width * 4, PixelFormat.Format32bppRgb, data);
            byte[] scratch = new byte[2 * 1024 * 1024];
            try
            {
                using var stream = new MemoryStream(scratch, true);
                stream.SetLength(0);
                bitmap.Save(stream, ImageFormat.Png);
                Check();
                if (stream.Length <= 0) throw new InvalidOperationException();
                return new Screenshot(stream.ToArray(), width, height, UiProbe.Id(),
                    withOverview ? area.Width : null, withOverview ? area.Height : null);
            }
            finally { CryptographicOperations.ZeroMemory(scratch); }
        }

        public void Dispose()
        {
            fusion?.Dispose();
            pixels = 0;
            if (session != 0) NativeCapture.Close(session);
            session = 0;
        }
    }
#endif

    private sealed class Pending(bool encode, CancellationToken token)
    {
        internal readonly bool Encode = encode;
        internal readonly CancellationToken Token = token;
        internal readonly long Requested = Stopwatch.GetTimestamp();
        internal long Revision;
        internal Frame? Result;
    }

    private readonly System.Threading.Tasks.TaskCompletionSource drained = new(
        System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

    // Only the handoff worker waits, never the local stop or UI thread.
    // Reject a switch if an old provider is still capturing the first app.
    internal bool Retire(long expected, CancellationToken ct)
    {
        lock (gate)
        {
            if (disposed || paused || revision != expected || expected <= 0) return false;
            Dispose();
        }
        return drained.Task.Wait(650, ct);
    }

    private readonly int periodMs;
    private readonly System.Threading.Tasks.TaskCompletionSource firstSample = new(
        System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

    internal System.Threading.Tasks.Task Ready(CancellationToken token) =>
        firstSample.Task.WaitAsync(TimeSpan.FromMilliseconds(2300), token);
    private readonly object gate = new();
    // Separate from gate so cancellation/disposal never waits on a provider.
    private readonly object sampling = new();

    // Drain any active sample, reject a changed revision, and never collect
    // pixels while a bound write or its UIA receipt is in flight.
    internal bool DuringBoundWrite(long expected, CancellationToken token, Action assign)
    {
        if (!Monitor.TryEnter(sampling, 400)) return false;
        try
        {
            lock (gate)
            {
                if (disposed || paused || pending != null || expected <= 0 || revision != expected) return false;
            }
            token.ThrowIfCancellationRequested();
            lifetime.ThrowIfCancellationRequested();
            assign();
            return true;
        }
        finally { Monitor.Exit(sampling); }
    }

    private readonly Func<long, ISurface> open;
    private readonly Validate check;
    private readonly Action<long> changed;
    private readonly Action fault;
    private readonly CancellationToken lifetime;
    private CancellationTokenRegistration registration;
    private bool started, paused, disposed;
    private long epoch, revision, lastProgress;
    private Pending? pending;
    private Timer? watchdog;
    // A synchronous provider can hang indefinitely. Never pile up native
    // capture threads if an old session hasn't drained yet.
    private static readonly SemaphoreSlim Lane = new(1, 1);

    internal RealtimeCapture(Func<long, ISurface> open, Validate check,
        Action<long> changed, Action fault, CancellationToken lifetime, bool fusion = false)
    {
        periodMs = fusion ? 83 : 166;
        this.open = open;
        this.check = check;
        this.changed = changed;
        this.fault = fault;
        this.lifetime = lifetime;
    }

    internal long Revision { get { lock (gate) return revision; } }

    internal void Start()
    {
        lock (gate)
        {
            if (started || disposed) throw new InvalidOperationException();
            lifetime.ThrowIfCancellationRequested();
            started = true;
            registration = lifetime.UnsafeRegister(static state => ((RealtimeCapture)state!).Dispose(), this);
            if (disposed) { registration.Unregister(); throw new OperationCanceledException(); }
            lastProgress = Environment.TickCount64;
            watchdog = new Timer(Watch, null, 400, 400);
            try
            {
                new Thread(Worker) { IsBackground = true, Name = "Pogo window sampling" }.Start();
            }
            catch { Dispose(); throw; }
        }
    }

    private void Watch(object? _) => Fail(timeout: true);

    private void InvalidateLocked()
    {
        ++epoch;
        revision = 0;
        if (pending?.Result is { } frame) CryptographicOperations.ZeroMemory(frame.Shot.Png);
        pending = null;
        Monitor.PulseAll(gate);
    }

    internal void Pause()
    {
        lock (gate)
        {
            if (disposed || !started || paused) throw new InvalidOperationException();
            paused = true;
            InvalidateLocked();
        }
    }

    internal void Resume()
    {
        lock (gate)
        {
            if (disposed || !started || !paused) throw new InvalidOperationException();
            lastProgress = Environment.TickCount64;
            paused = false;
            InvalidateLocked();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            firstSample.TrySetCanceled();
            InvalidateLocked();
            watchdog?.Dispose();
            registration.Unregister();
        }
    }

    private void Fail(bool timeout = false)
    {
        lock (gate)
        {
            if (disposed || (timeout && (paused || Environment.TickCount64 - lastProgress < 2500))) return;
            Dispose();
        }
        // Host callbacks may revoke the grant or dispose this instance.
        if (!lifetime.IsCancellationRequested) fault();
    }

    internal Frame Snapshot(CancellationToken token) => Fresh(true, token).Result!;

    internal bool Matches(long expected, CancellationToken token) =>
        expected > 0 && expected == Revision && Fresh(false, token).Revision == expected && Revision == expected;

    // Request an observation that began AFTER the request. Never act on
    // background samples alone or hand a pre-pause frame to a resumed grant.
    private Pending Fresh(bool encode, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (!started || disposed || paused || pending != null) throw new InvalidOperationException();
            var p = pending = new Pending(encode, token);
            Monitor.PulseAll(gate);
            long until = Environment.TickCount64 + (encode ? 2300 : 1200);
            bool consumed = false;
            try
            {
                while (pending == p && p.Revision == 0 && Environment.TickCount64 < until)
                {
                    token.ThrowIfCancellationRequested();
                    Monitor.Wait(gate, 30);
                }
                token.ThrowIfCancellationRequested();
                lifetime.ThrowIfCancellationRequested();
                if (pending != p || p.Revision == 0 || p.Revision != revision || encode && p.Result == null ||
                    Environment.TickCount64 >= until)
                    throw new InvalidOperationException();
                consumed = true;
                return p;
            }
            finally
            {
                if (pending == p) pending = null;
                if (!consumed && p.Result != null) CryptographicOperations.ZeroMemory(p.Result.Shot.Png);
            }
        }
    }

    private void Worker()
    {
        bool acquired = false;
        try
        {
            // A previous grant may still be releasing its last native sample.
            acquired = Lane.Wait(500, lifetime);
            if (!acquired) throw new InvalidOperationException();
            long high = 0;
            while (true)
            {
                long generation;
                lock (gate)
                {
                    while (!disposed && paused) Monitor.Wait(gate);
                    if (disposed) return;
                    generation = epoch;
                }
                try { SampleWindow(generation, ref high); }
                catch (Exception) when (Obsolete(generation))
                {
                    // A check in flight may observe the new pause or stop
                    // state. It may not publish data or fail a later epoch.
                }
            }
        }
        catch (Exception) { Fail(); }
        finally { if (acquired) Lane.Release(); drained.TrySetResult(); }
    }

    private bool Obsolete(long generation)
    {
        lock (gate) return epoch != generation;
    }

    private void SampleWindow(long generation, ref long high)
    {
        using ISurface surface = open(high);
        long due = Environment.TickCount64, raw = 0;
        while (true)
        {
            Pending? want;
            lock (gate)
            {
                while (epoch == generation && pending is not { Revision: 0 } && due > Environment.TickCount64)
                    Monitor.Wait(gate, (int)Math.Clamp(due - Environment.TickCount64, 1, periodMs));
                if (epoch != generation) break;
                want = pending is { Revision: 0 } ? pending : null;
            }
            lock (sampling)
            {
                if (Obsolete(generation)) return;
                lifetime.ThrowIfCancellationRequested();
                bool picture = want is { Encode: true };
                long began = picture ? Stopwatch.GetTimestamp() : 0;
                var before = check(lifetime, picture ? Stage.Describe : Stage.Audit);
                if (Obsolete(generation)) return;
                if (!before.Allowed || picture && before.Controls == null) throw new InvalidOperationException();
                long described = picture ? Stopwatch.GetTimestamp() : 0;
                due = Environment.TickCount64 + periodMs;
                bool read = surface.ShouldSample(want != null, out bool semantic);
                if (Obsolete(generation)) return;
                if (!read && want == null && raw != 0)
                {
                    lock (gate) if (epoch == generation) lastProgress = Environment.TickCount64;
                    continue;
                }
                lifetime.ThrowIfCancellationRequested();
                long sample = surface.Sample();
                if (sample <= 0 || sample < raw) throw new InvalidOperationException();
                // Preserve exact pixel freshness and add semantic-only revisions.
                // Sequence is strictly monotonic across pauses and app switches.
                if (sample != raw || semantic) high = Math.Max(sample, checked(high + 1));
                raw = sample;
                long value = high;
                lock (gate) if (epoch != generation) break;
                Screenshot? encoded = null;
                bool notify;
                try
                {
                    Timing times = default;
                    if (want != null)
                    {
                        long captured = 0, rendered = 0;
                        if (picture && !want.Token.IsCancellationRequested)
                        {
                            var permission = check(lifetime, Stage.BeforeEncode);
                            if (Obsolete(generation)) return;
                            if (!permission.Allowed) throw new InvalidOperationException();
                            captured = Stopwatch.GetTimestamp();
                            encoded = surface.Encode();
                            rendered = Stopwatch.GetTimestamp();
                            if (Obsolete(generation)) return;
                        }
                        // Never expose even an already encoded frame until
                        // the second full safety walk has passed.
                        var after = check(lifetime, Stage.Audit);
                        if (Obsolete(generation)) return;
                        if (!after.Allowed) throw new InvalidOperationException();
                        if (encoded != null)
                            times = new(Stopwatch.GetElapsedTime(want.Requested, began),
                                Stopwatch.GetElapsedTime(began, described), Stopwatch.GetElapsedTime(described, captured),
                                Stopwatch.GetElapsedTime(captured, rendered), Stopwatch.GetElapsedTime(rendered));
                    }
                    lock (gate)
                    {
                        if (epoch != generation) break;
                        lastProgress = Environment.TickCount64;
                        notify = revision != value;
                        revision = value;
                        firstSample.TrySetResult();
                        if (want != null && pending == want && !want.Token.IsCancellationRequested)
                        {
                            if (encoded != null) want.Result = new Frame(encoded, value, before.Controls!, times);
                            encoded = null;
                            want.Revision = value;
                            Monitor.PulseAll(gate);
                        }
                    }
                }
                finally { if (encoded != null) CryptographicOperations.ZeroMemory(encoded.Png); }
                if (notify) changed(value);
            }
        }
    }
}

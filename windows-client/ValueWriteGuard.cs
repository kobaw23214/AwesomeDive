using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// One bound UIA write (value or button) and its readback. Windows can
// briefly report no foreground during provider focus changes. No other
// HWND is acceptable, and the guard never activates or retries anything.
internal sealed class ValueWriteGuard(nint target, Func<nint> foreground, Action<nint> expired, Action? onGap = null)
{
    private const int MaxGapMs = 24;
    private enum Focus { Target, Gap, Lost }
    private long? gap;
    private bool issued, recovered, closed;
    private nint? lost;

    // Caller holds the lock. Once lost, even a subsequent return to the
    // original HWND cannot authorize a readback. A late timer cannot
    // extend the deadline, and a second distinct gap always fails.
    private Focus Read(out nint current)
    {
        current = lost ?? foreground();
        if (closed || lost.HasValue) return Focus.Lost;
        if (gap is long start && !recovered && Stopwatch.GetElapsedTime(start).TotalMilliseconds > MaxGapMs)
            current = 0;
        else if (target != 0 && current == target)
        {
            recovered = gap.HasValue;
            return Focus.Target;
        }
        else if (target != 0 && current == 0 && !recovered)
        {
            if (!gap.HasValue)
            {
                gap = Stopwatch.GetTimestamp();
                onGap?.Invoke();
            }
            return Focus.Gap;
        }
        lost = current;
        return Focus.Lost;
    }

    // Never block the dispatcher, even if the UIA call stalls.
    internal bool DeferNull(out nint observed)
    {
        lock (this)
        {
            bool first = !gap.HasValue;
            if (Read(out observed) != Focus.Gap) return false;
            if (!first) return true;
        }
        _ = Recheck();
        return true;
    }

    private async Task Recheck()
    {
        nint current;
        while (true)
        {
            await Task.Delay(4).ConfigureAwait(false);
            lock (this)
            {
                if (closed || lost.HasValue || recovered) return;
                var state = Read(out current);
                if (state == Focus.Target) return;
                if (state == Focus.Lost) break;
            }
        }
        expired(current);
    }

    // Only the action worker can wait, with sampling drained. A provider
    // may return before its foreground transition has completed. Never
    // consult a control or dispatch input during that gap.
    internal bool OnTarget(CancellationToken token, out nint current)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Focus state;
            lock (this) state = Read(out current);
            if (state != Focus.Gap) return state == Focus.Target;
            if (token.WaitHandle.WaitOne(2)) token.ThrowIfCancellationRequested();
        }
    }

    // Only read-only postconditions can be polled. A successful provider
    // return or the restoration of focus is not a receipt.
    internal bool DispatchOnce(Action send, Func<bool> readback, int settleMs, CancellationToken token)
    {
        lock (this)
        {
            if (closed || issued || lost.HasValue || gap.HasValue || target == 0)
                throw new InvalidOperationException();
            issued = true;
        }
        token.ThrowIfCancellationRequested();
        try { send(); }
        catch (System.Runtime.InteropServices.COMException)
        {
            // UIA transport errors can occur after the change. The same
            // target and exact state transition must still be observed.
        }
        long start = Stopwatch.GetTimestamp();
        do
        {
            if (!OnTarget(token, out _)) return false;
            if (readback()) return OnTarget(token, out _);
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= settleMs) return false;
        } while (!token.WaitHandle.WaitOne(12));
        token.ThrowIfCancellationRequested();
        return false;
    }

    internal bool Finish(out nint current)
    {
        lock (this)
        {
            var state = Read(out current);
            closed = true;
            return state == Focus.Target;
        }
    }
}

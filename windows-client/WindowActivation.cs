using System;
using System.Diagnostics;
using System.Threading;

namespace Pogo.WindowsClient;

// Top-level focus must not synthesize keyboard input. Respect a Windows
// refusal and recheck the target before committing the switch.
internal static class WindowActivation
{
    private static readonly ActionOutcome Denied = new("not_executed");
    private static readonly ActionOutcome Pending = new("dispatched");
    private static readonly ActionOutcome Verified = new("verified", "ui_state");

    internal enum Front { Invalid, Source, Minimized, Target, Transition }

    // At most one outstanding, read-only UIA probe across leases. A late
    // provider can never invoke SetFocus; only the owning worker can do so.
    private static int probing;
    private static Action? Probe(Func<Action?> prepare, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref probing, 1, 0) != 0) return null;
        var task = System.Threading.Tasks.Task.Run(() =>
        {
            try { return ct.IsCancellationRequested ? null : prepare(); }
            catch { return null; }
            finally { Interlocked.Exchange(ref probing, 0); }
        });
        return task.Wait(220, ct) ? task.Result : null;
    }

    // Full desktop only. Retry an explicit refusal once, while both original
    // identities still match. Never retry an accepted or ambiguous dispatch.
    internal static ActionOutcome Desktop(Func<Front> read, bool recovery, Func<bool> restore,
        Func<bool> activate, Func<Action?> prepareFocus, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        double Elapsed() => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        bool issued = false, restored = false, readOnly = false, seenTarget = false;
        int requests = 0;
        double next = 0;
        ActionOutcome Unconfirmed() => issued ? Pending : Denied;
        try
        {
            while (!ct.IsCancellationRequested && Elapsed() < 1400)
            {
                var front = read();
                if (ct.IsCancellationRequested || Elapsed() >= 1400) break;
                if (front == Front.Target)
                {
                    // Reject a momentary foreground followed by a popup.
                    if (seenTarget) return Verified;
                    seenTarget = true;
                }
                else if (front == Front.Invalid || seenTarget) return Unconfirmed();
                else if (readOnly)
                {
                    if (Elapsed() >= next) return Pending;
                }
                else if (front == Front.Transition)
                {
                    if (!issued) return Denied;
                    readOnly = true;
                    next = Elapsed() + 450;
                }
                else if (front == Front.Minimized)
                {
                    if (!restored)
                    {
                        if (issued || !recovery) return Unconfirmed();
                        issued = true;
                        if (!restore()) return Denied;
                        restored = true;
                    }
                    else if (requests != 0 || Elapsed() > 500) return Pending;
                }
                else if (Elapsed() >= next)
                {
                    if (requests == 0 || recovery && requests == 1)
                    {
                        issued = true;
                        readOnly = activate();
                        requests++;
                        next = Elapsed() + (readOnly || !recovery ? 450 : 120);
                    }
                    else if (recovery && requests == 2)
                    {
                        // Provider discovery can block. Recheck the grant,
                        // HWND and both processes after it, before SetFocus.
                        var focus = Probe(prepareFocus, ct);
                        requests++;
                        if (ct.IsCancellationRequested || Elapsed() >= 900) break;
                        if (focus != null)
                        {
                            var after = read();
                            if (after == Front.Target) seenTarget = true;
                            else if (after != Front.Source || ct.IsCancellationRequested || Elapsed() >= 900)
                                return Pending;
                            else
                            {
                                readOnly = true;
                                focus();
                            }
                        }
                        next = Elapsed() + (readOnly ? 450 : 200);
                    }
                    else return restored ? Pending : Denied;
                }
                if (ct.WaitHandle.WaitOne(20)) break;
            }
        }
        catch (Exception) { /* Never replay a call that may have reached the provider. */ }
        return Unconfirmed();
    }

#if WINDOWS
    internal static ActionOutcome Focus(Target target, nint source, Action arm,
        Func<bool> allowed, CancellationToken ct) =>
        Attempt(source, target.Handle, Native.GetForegroundWindow, arm,
            () => target.CanFocus() && allowed(), () => Native.SetForegroundWindow(target.Handle), ct);
#endif

    // Foreground transfer across UI threads may finish asynchronously.
    // An accepted call alone never proves activation. Do not issue a second
    // request, change the system timeout or force activation via input.
    internal static ActionOutcome Attempt(nint source, nint target, Func<nint> foreground,
        Action arm, Func<bool> allowed, Func<bool> activate, CancellationToken ct)
    {
        bool issued = false;
        try
        {
            if (source == 0 || target == 0 || ct.IsCancellationRequested || foreground() != source)
                return Denied;
            arm();
            if (!allowed() || foreground() != source || ct.IsCancellationRequested) return Denied;
            if (source == target) return Verified;

            issued = true;
            bool accepted = activate();
            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                if (ct.IsCancellationRequested || !allowed()) return Pending;
                nint current = foreground();
                if (ct.IsCancellationRequested) return Pending;
                if (current == target) return Verified;
                if (current != source) return Pending;
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 450)
                    return accepted ? Pending : Denied;
                if (ct.WaitHandle.WaitOne(20)) return Pending;
            }
        }
        catch (Exception) { return issued ? Pending : Denied; }
    }
}

// One instance per ActAsync invocation. Only the foreground postcondition
// can complete it, never a later inspection, cancellation or reconnection.
// If target discovery subsequently stalls, the lease is still revoked,
// but the network layer can finish this action's existing durable receipt.
internal sealed class FocusEvidence
{
    private int state;
    internal bool Verified => Volatile.Read(ref state) == 1;
    internal void Record(CancellationToken token)
    {
        if (!token.IsCancellationRequested) Interlocked.CompareExchange(ref state, 1, 0);
    }
    internal void Close() => Interlocked.CompareExchange(ref state, -1, 0);
}

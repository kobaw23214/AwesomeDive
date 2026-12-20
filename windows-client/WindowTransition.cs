using System;
using System.Threading;

namespace Pogo.WindowsClient;

// A dispatched window command is never repeated to resolve uncertainty.
// Only Win32 state of the exact original window can establish its effect.
internal static class WindowTransition
{
    internal enum State { Pending, Confirmed, Blocked }

    internal static LocalReceipt Execute(string kind, Func<State> inspect, Func<bool> send,
        Action preflight, Action verify, CancellationToken token)
    {
        var effect = kind switch
        {
            "window_close" => "closed",
            "window_minimize" => "minimized",
            "window_maximize" => "maximized",
            _ => throw new ArgumentException(nameof(kind))
        };
        bool attempted = false;
        try
        {
            preflight();
            var initial = inspect();
            if (initial == State.Blocked) return LocalReceipt.Denied;
            if (initial != State.Confirmed)
            {
                preflight();
                token.ThrowIfCancellationRequested();
                attempted = true;
                if (!send()) return LocalReceipt.Denied;
            }
            long end = Environment.TickCount64 + 1600;
            do
            {
                token.ThrowIfCancellationRequested();
                verify();
                var state = inspect();
                if (state == State.Blocked) break;
                if (state == State.Confirmed)
                {
                    if (token.WaitHandle.WaitOne(75)) break;
                    verify();
                    if (inspect() == State.Confirmed && !token.IsCancellationRequested)
                        return new("verified", effect);
                    break;
                }
            }
            while (Environment.TickCount64 < end && !token.WaitHandle.WaitOne(35));
        }
        catch { /* A failure after dispatch never permits an automatic retry. */ }
        return attempted ? LocalReceipt.Unknown : LocalReceipt.Denied;
    }
}

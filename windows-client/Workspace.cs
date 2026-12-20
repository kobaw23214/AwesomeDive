using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Threading;

namespace Pogo.WindowsClient;

internal sealed partial class ControlledDesktop
{
    // Names can select only a unique eligible window at grant time. Keep
    // the local object with its process birth time, caption and handle.
    // Do not inspect a background app's UI tree or pixels.
    private static Dictionary<string, Target> BindWorkspace(string[] apps, Target first, CancellationToken ct)
    {
        var windows = NativeDesktop.Read(ct, out bool partial);
        if (partial || apps.Length is < 2 or > 4) throw new InvalidOperationException();
        var targets = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
        foreach (string app in apps)
        {
            var choice = windows.Single(w => w.Name.Equals(app, StringComparison.OrdinalIgnoreCase));
            if (!choice.Window.CanFocus()) throw new InvalidOperationException();
            targets.Add(app, choice.Window);
        }
        if (targets[apps[0]].Handle != first.Handle || !first.CanFocus()) throw new InvalidOperationException();
        return targets;
    }

    private bool HandoffValid(Grant g, Target next)
    {
        nint front = Native.GetForegroundWindow();
        return (front == g.Permit!.Target.Handle || front == next.Handle) && next.CanFocus() &&
            Volatile.Read(ref active) == g && Volatile.Read(ref g.Closed) == 0 &&
            !g.Paused && Control && Visual &&
            ui?.CanAccessConsole() == true && Foreground?.Principal == g.Request.Principal &&
            Stopwatch.GetElapsedTime(g.Start).TotalMilliseconds < g.Request.TtlMs;
    }

    private ActionOutcome SwitchApplication(Grant g, Permit old, Sample view, string name, FocusEvidence evidence, CancellationToken ct)
    {
        var denied = new ActionOutcome("not_executed");
        if (!old.Realtime || g.Workspace == null || !g.Workspace.TryGetValue(name, out var target) ||
            old.Target.Handle == target.Handle || !target.CanFocus() || !Control || ui == null ||
            view.Revision is not long seq || g.Capture is not { } lane || !lane.Matches(seq, ct)) return denied;
        var windows = NativeDesktop.Read(ct, out bool partial);
        if (partial || windows.Where(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Window.Handle).ToArray() is not [var hwnd] || hwnd != target.Handle) return denied;

        Check(g, ct);
        if (!lane.Retire(seq, ct)) return denied;
        // All image work for the old surface has drained. Revoke its
        // references before admitting one exact foreground transition.
        ActionOutcome receipt = denied;
        try
        {
            receipt = WindowActivation.Focus(target, old.Target.Handle, () =>
            {
                ui.Dispatcher.Invoke(() =>
                {
                    Check(g, ct);
                    if (!HandoffValid(g, target)) throw new InvalidOperationException();
                    g.Switching = target;
                }, DispatcherPriority.Background, ct, TimeSpan.FromMilliseconds(400));
            }, () => HandoffValid(g, target), ct);
            g.Trace.Activation(receipt.Status);
            if (receipt.Status != "verified") return receipt;

            receipt = RealtimeActions.Pending;
            var current = Target.CurrentApplication();
            if (current.Handle != target.Handle || current.Pid != target.Pid || !HandoffValid(g, target))
                return RealtimeActions.Pending;
            if (ct.IsCancellationRequested || Native.GetForegroundWindow() != target.Handle)
                return RealtimeActions.Pending;
            evidence.Record(ct);
            if (!evidence.Verified) return RealtimeActions.Pending;
            receipt = RealtimeActions.Verified;
            Area area = Area.Read(current.Handle);
            var tree = UiProbe.Read(current, ct, genericOnly: true);
            if (!tree.ImageSafe || tree.Truncated || !target.CanFocus()) throw new InvalidOperationException();
            var allowed = tree.Elements.Where(x => x.Op != null && old.Capabilities.Contains(x.Op))
                .ToDictionary(x => x.Key, Permission);
            var permit = new Permit(current, tree.WindowKey, allowed, old.Capabilities, true);
            ui.Dispatcher.Invoke(() =>
            {
                if (!HandoffValid(g, target) || !target.CanFocus() || Native.GetForegroundWindow() != current.Handle ||
                    area != Area.Read(current.Handle)) throw new InvalidOperationException();
                ui.PrepareForeground(g.Request, current);
                lock (g)
                {
                    ct.ThrowIfCancellationRequested();
                    if (g.Closed != 0) throw new OperationCanceledException(ct);
                    g.GrantedArea = area;
                    Volatile.Write(ref g.Permit, permit);
                    g.Switching = null;
                    var capture = new RealtimeCapture(current, area, (token, stage) => MayCapture(g, permit, token, stage),
                        g.Trace.Changed, () => End(g, "TARGET_CHANGED", GrantTrace.EndCode.Unavailable),
                        g.Cancel.Token, seq, g.Request.DesktopFusion ? g.Trace : null, g.Request.DesktopOverview);
                    g.Capture = capture;
                    capture.Start();
                }
                ui.ActivatedGrant(permit);
            }, DispatcherPriority.Background, ct, TimeSpan.FromMilliseconds(750));
            g.Trace.At(GrantTrace.Step.Verified);
            return RealtimeActions.Verified;
        }
        catch
        {
            // After verified activation an ineligible new tree can never
            // restore the old permission. A new observe must fail closed.
            return receipt;
        }
        finally
        {
            if (ReferenceEquals(g.Capture, lane))
            {
                // Retired lane: no new screenshot or operation is possible.
                g.Switching = null;
                g.Workspace = null;
            }
        }
    }
}

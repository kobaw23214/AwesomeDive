using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace Pogo.WindowsClient;

// Detached from the sampler. Only geometry and a one-use binding survive a
// read-only question; the guide cannot retain pixels or supply action refs.
internal sealed record LocalGuideFrame(string Id, ScreenWindow Owner, ScreenRegion Bounds,
    ScreenLayout Layout, long Expires, uint? Input, LocalGuideLayout Viewport)
{
    public override string ToString() => "Local guide frame";

    internal bool Current(long now, uint? input)
    {
        if (now >= Expires || input == null || Input != input || Owner.Region != Bounds)
            return false;
        var current = ScreenWindow.Current(out _);
        return Owner.Same(current) && current?.Caption == Owner.Caption && Viewport.Matches(Owner.Handle);
    }

    internal ScreenRegion? Project(LocalMark mark)
    {
        if (mark.X < 0 || mark.Y < 0 || mark.W <= 0 || mark.H <= 0 ||
            mark.X > Layout.Width - mark.W || mark.Y > Layout.Height - mark.H) return null;
        var (x, y) = Layout.Physical(mark.X, mark.Y);
        var (right, bottom) = Layout.Physical(mark.X + mark.W - 1, mark.Y + mark.H - 1);
        return new(x, y, right-x+1, bottom-y+1);
    }
}

// Only the serial pipe consumer accesses this object. A read-only question
// gets a separate one-shot observer. It cannot borrow a control grant, evict
// a pending input, or hold a frame after replying.
internal sealed class LocalDesktop(CancellationToken lifetime, Action revoke, Func<uint?> activity,
    DesktopLocation? locations = null, nint localBadge = 0, Func<string,ScreenRegion[],bool>? avoidBadge = null) : IDisposable
{
    private readonly LocalAdmission admission = new();
    private FullDesktopSession? desktop;
    private string? activeTask;
    private bool suspended;
    private string? lastToken;
    private ScreenWindow? lastWindow;
    private string? focusId;
    private string focusToken = "";
    private Pending? pending;
    private sealed record Pending(string Id, string Frame, DesktopNode[] Nodes, int Width, int Height, long Deadline,
        uint? Input, ScreenWindow? Owner, ScreenRegion? Bounds);
    private LocalGuideFrame? guide;
    private uint? lastDispatch;

    internal LocalGuideFrame? TakeGuide(LocalRequest request)
    {
        Check();
        var frame = guide;
        guide = null;
        if (frame == null || request.Observation != frame.Id || request.Marks is not { Length: > 0 } marks ||
            !frame.Current(Environment.TickCount64, activity()) || marks.Any(m => frame.Project(m) == null)) return null;
        return frame;
    }

    public void Dispose()
    {
        lastDispatch = null;
        guide = null;
        pending = null;
        focusId = null;
        focusToken = "";
        desktop?.Dispose();
        desktop = null;
        suspended = false;
    }

    internal void Expire()
    {
        lastDispatch = null;
        guide = null;
        // Drop the frame and DXGI sampler without clearing closure guards.
        // Paused tasks resume only by explicitly requesting another frame.
        if (desktop == null || suspended) return;
        pending = null;
        try
        {
            desktop.SetPaused(true, lifetime);
            suspended = true;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { End(); }
    }

    private void End()
    {
        admission.End();
        Dispose();
    }

    private void Check()
    {
        lifetime.ThrowIfCancellationRequested();
        if (!Native.Interactive())
        {
            revoke();
            throw new OperationCanceledException();
        }
    }

    private FullDesktopSession Open(bool control, string? inventory = null)
    {
        Check();
        var grant = new LeaseRequest("local", "AwesomeDive", "1", Wire.Id(), Wire.Id(), "local",
            "realtime", null, ApprovalScope.Offer(control, true), 10000,
            DesktopFusion:true, FullDesktop:true, ViewInventory:inventory);
        return new FullDesktopSession(grant, new GrantTrace(),
            () => !lifetime.IsCancellationRequested && Native.Interactive(), revoke, lifetime, locations, localBadge:localBadge);
    }

    internal void Serve(LocalRequest request, Stream output, nint readWindow = 0, Action? conceal = null)
    {
        long id = request.Id;
        Check();
        if (request.Cmd is "start" or "stop")
        {
            if (request.Cmd == "stop") End();
            LocalWorker.Reply(output, new { id, ok = true });
            return;
        }
        if (request.Cmd == "suspend")
        {
            // Discard the previous frame on every review boundary, including
            // when a quick approval arrives before the next badge refresh.
            Expire();
            LocalWorker.Reply(output, new { id, ok = true });
            return;
        }
        if (request.Cmd == "release")
        {
            if (request.Task == activeTask) End();
            LocalWorker.Reply(output, new { id, ok = true });
            return;
        }
        if (request.Cmd == "act")
        {
            guide = null;
            var receipt = Act(request);
            // A local SendInput also advances the OS activity stamp. Always
            // start again *after* a delivery; never mistake it for a new user
            // edit or use it as a delivery receipt.
            lastDispatch = receipt is { Status: "verified", Effect: "input" } ? activity() : null;
            Check();
            LocalWorker.Reply(output, new { id, ok = true, receipt });
            return;
        }
        if (request.Cmd != "observe") throw Wire.Invalid();
        guide = null;
        if (request.Control)
        {
            if (!admission.Select(request.Task!))
            {
                LocalWorker.Reply(output, new { id, ok = false, error = "stopped" });
                return;
            }
            if (activeTask != request.Task)
            {
                Dispose();
                activeTask = request.Task;
            }
            pending = null;
        }
        try
        {
            if (!request.Control)
            {
                if (readWindow != 0 && conceal != null)
                {
                    try
                    {
                        using var protectedRead = Open(false,request.Inventory);
                        Observe(request, protectedRead, output, readWindow);
                        return;
                    }
                    catch (DesktopReadException e) when (e.Code == "DESKTOP_PROTECTED")
                    {
                        // Some drivers deny duplication for a whole monitor
                        // containing an excluded HWND. Only retry this read.
                        Check();
                        conceal();
                    }
                }
                using var read = Open(false,request.Inventory);
                Observe(request, read, output);
                return;
            }
            var session = desktop ??= Open(true);
            if (suspended)
            {
                session.SetPaused(false, lifetime);
                suspended = false;
            }
            Observe(request, session, output);
        }
        catch (DesktopReadException ex)
        {
            LocalWorker.Reply(output, new { id, ok = false, error = ex.Code == "DESKTOP_PROTECTED" ? "protected" : "desktop" });
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            LocalWorker.Reply(output, new { id, ok = false, error = "desktop" });
        }
    }

    private void Observe(LocalRequest request, FullDesktopSession session, Stream output, nint overlay = 0)
    {
        long expires = Environment.TickCount64 + 10000;
        uint? input = activity();
        uint? expected = lastDispatch ?? input;
        bool Interrupted() => request.Control && (expected==null || expected!=activity());
        session.Ready(lifetime).GetAwaiter().GetResult();
        // One fresh rebind and one optional badge relocation at most. Neither
        // resets the activity watermark, the lease nor the previous recipient.
        bool recovered=false, moved=false;
        for (;;)
        {
            Check();
            var prior=ScreenWindow.Current(out _);
            var viewport=prior==null ? null : LocalGuideLayout.Read(prior.Handle);
            var view=session.Observe(Check,lifetime,overlay);
            var image=view.Frame ?? throw Wire.Invalid();
            try
            {
                Check();
                if (view.Nodes.Length>128 || image.Png.Length>2*1024*1024)
                    throw new DesktopReadException();
                var owner=session.ObservedForeground;
                var evidence=session.LocalEvidence;
                bool lost=view.Revision!=session.Revision || owner!=null && !owner.IsCurrent;
                string reason=session.InputTargetGone ? "target_closed" :
                    Interrupted() ? "user_input" : lost ? "changed" :
                    owner==null ? LocalForeground.Reason(evidence.Status,evidence.Changed) : "";
                if (!recovered && LocalForeground.Transient(reason) && Environment.TickCount64<expires-5500)
                {
                    recovered=true;
                    if (LocalForeground.Settled(reason,Check,Interrupted,lifetime)) continue;
                    if (Interrupted()) reason="user_input";
                }
                if (lost || view.Revision!=session.Revision) throw new DesktopReadException();
                if (!moved && request.Control && reason=="" && evidence.Controls.Length>0 &&
                    Environment.TickCount64<expires-5500 && avoidBadge?.Invoke(request.Task!,evidence.Controls)==true)
                {
                    moved=true;
                    // The old mask, geometry and all action references expire
                    // together. Never use coordinates from behind the icon.
                    if (lifetime.WaitHandle.WaitOne(48)) lifetime.ThrowIfCancellationRequested();
                    continue;
                }
                if (session.InputTargetGone) reason="target_closed";
                else if (Interrupted()) reason="user_input";
                Publish(request,session,output,expires,input,expected,prior,viewport,view,image,reason);
                return;
            }
            finally { CryptographicOperations.ZeroMemory(image.Png); }
        }
    }

    private void Publish(LocalRequest request, FullDesktopSession session, Stream output, long expires,
        uint? input, uint? expected, ScreenWindow? prior, LocalGuideLayout? viewport,
        DesktopObservation view, Screenshot image, string reason)
    {
        // Bind to the view before sampling, not to the potentially newer
        // layout that exists when the visual model finally returns.
        var owner = reason=="" ? session.ObservedForeground : null;
        if (owner != null && !owner.IsCurrent) throw new DesktopReadException();
        bool control=request.Control && reason is "" or "hidden" or "no_foreground" or "unavailable";
        string foreground = "";
        if (owner != null)
        {
            if (!owner.Same(lastWindow)) lastToken = Wire.Id();
            foreground = lastToken!;
            lastWindow = owner;
        }
        string id = Wire.Id();
        if (owner?.Region is { } area && session.ObservedLayout is { } layout && !session.InputTargetGone &&
            viewport != null && owner.Same(prior) && prior?.Caption == owner.Caption)
            guide = new(id,owner,area,layout,expires,input,viewport);
        if ((control || reason=="user_input") && !session.InputTargetGone)
        {
            pending = new(id,image.FrameId, view.Nodes, image.Width, image.Height, expires,
                control ? expected : null, owner, owner?.Region);
            admission.Offer(id, expires);
        }
        var state = view.Nodes.FirstOrDefault(n => n.Ref=="window_state")?.Name;
        // A keyboard label alone cannot distinguish two visually identical
        // fields. Rotate the local opaque token without exporting UIA IDs
        // or reading field contents. A side question cannot replace it.
        var observedFocus=control ? session.ObservedFocus : null;
        if (request.Control && focusId != observedFocus)
        {
            focusId = observedFocus;
            focusToken = string.IsNullOrEmpty(focusId) ? "" : Wire.Id();
        }
        var observation = new
        {
            focus_token = control ? focusToken : "",
            id, image = image.Png, width = image.Width, height = image.Height,
            foreground, foreground_reason=reason, title = owner?.Caption ?? "",
            bounds = owner==null ? null : session.ObservedBounds,
            state = owner == null ? "restricted" : state == "Maximized" ? "maximized" : "normal",
            nodes = view.Nodes.Where(n=>reason!="user_input" || n.Ref=="surface").Select(n => new
            {
                n.Ref, n.Role, name=reason!="" && n.Ref=="surface" ? "Desktop · Overview" :
                    n.Ref=="desktop_restricted" && !control ? "Observation only" : n.Name,
                n.State, n.Bounds,
                actions = control ? n.Actions : Array.Empty<string>()
            })
        };
        Check();
        LocalWorker.Reply(output, new { id = request.Id, ok = true, observation });
    }

    private LocalReceipt Act(LocalRequest request)
    {
        var snapshot = pending;
        pending = null;
        if (desktop?.InputTargetGone == true)
        {
            End();
            return LocalReceipt.Gone;
        }
        long now = Environment.TickCount64;
        if (!admission.Consume(request.Observation!, now) || snapshot == null || desktop == null)
            return snapshot != null && snapshot.Id == request.Observation && now >= snapshot.Deadline
                ? LocalReceipt.Expired : LocalReceipt.Stale;
        LocalReceipt? Blocked()
        {
            if (snapshot.Input == null || activity() != snapshot.Input) return LocalReceipt.UserInput;
            if (Environment.TickCount64 >= snapshot.Deadline) return LocalReceipt.Expired;
            if (snapshot.Owner is { } window)
            {
                var current = ScreenWindow.Current(out _);
                if (!window.Same(current) || current?.Caption != window.Caption || window.Region != snapshot.Bounds)
                    return LocalReceipt.Stale;
            }
            return null;
        }
        if (Blocked() is { } immediate) return immediate;
        DesktopAction action;
        try { action = LocalRequest.Action(request.Op, snapshot.Frame); }
        catch { return LocalReceipt.Denied; }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        deadline.CancelAfter((int)Math.Clamp(snapshot.Deadline - Environment.TickCount64, 0, 3500));
        LocalReceipt? blocked = null;
        void Preflight()
        {
            Check();
            if ((blocked = Blocked()) != null) throw new OperationCanceledException();
            deadline.Token.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= snapshot.Deadline) throw new OperationCanceledException();
        }
        if (action.Kind is "window_close" or "window_maximize" or "window_minimize")
        {
            // A completed close/minimize naturally changes the foreground.
            // The preflight must not invalidate its own verification.
            var result = desktop.LocalWindow(action.Kind, Preflight, deadline.Token, Check);
            // The window operation is terminal, including an ambiguous
            // dispatch. No later target within this task may receive input.
            End();
            return result.Status == "not_executed" ? blocked ?? result : result;
        }
        if (!action.AllowedIn("realtime", ApprovalScope.Offer(true, true), snapshot.Nodes,
                snapshot.Frame, snapshot.Width, snapshot.Height, fullDesktop:true)) return LocalReceipt.Denied;
        try
        {
            using var receipt = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            receipt.CancelAfter(7500);
            var result = desktop.Act(action, Preflight, deadline.Token, Check, receipt.Token);
            if (desktop.InputTargetGone)
            {
                End();
                return new(result.Status == "verified" ? "verified" : "unknown", "target_gone");
            }
            if (result.Status == "verified") return new("verified","input");
            if (result.Status == "not_executed") return blocked ?? Blocked() ?? LocalReceipt.Denied;
        }
        catch { /* Unknown dispatches are terminal, including local cancellation. */ }
        End();
        return LocalReceipt.Unknown;
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using EndCode = Pogo.WindowsClient.GrantTrace.EndCode;
using Step = Pogo.WindowsClient.GrantTrace.Step;

namespace Pogo.WindowsClient;

internal sealed record Permit(Target Target, string Root, Dictionary<string, string> Allowed, string[] Capabilities, bool Realtime = false);
internal sealed record ForegroundConnection(string Principal, bool DesktopFusion, bool DesktopOverview);

// A one-request projection. Never carry an AutomationElement, provider,
// document callback or cached Tree between threads or observations.
internal sealed record ControlBinding(string Key, string Role, string Label, string Op, Rect Bounds, string? State = null);
internal sealed record ObservedControls(DesktopNode[] Nodes, IReadOnlyDictionary<string, ControlBinding> Refs, bool Truncated);

internal sealed partial class ControlledDesktop(MainWindow? ui, TestWindow? test = null) : IControlledDesktop, IApplicationSource, IRealtimeSource
{
    public bool SelfTest => test != null;
    public bool ConnectedAccess => Foreground is { DesktopFusion: true, DesktopOverview: true } && Control && Visual;
    public bool Control { get; private set; } = true;
    public bool Visual { get; private set; } = true;
    internal void SetLimits(bool control, bool visual)
    {
        if (!IsIdle || SelfTest) throw new InvalidOperationException();
        Control = control;
        Visual = visual;
    }

    internal volatile ForegroundConnection? Foreground;
    public string[] Capabilities => SelfTest
        ? ["tree", "invoke", "set_value", "scroll", "image"]
        : ApprovalScope.Offer(Control, Visual);
    public event Action<string>? StopRequested;
    public string[] GrantedCapabilities
    {
        get
        {
            var g = Volatile.Read(ref active);
            if (g == null || Volatile.Read(ref g.Closed) != 0) return [];
            if (g.Screen != null) return g.Request.Capabilities.ToArray();
            return g.Applications == null ? g.Permit?.Capabilities.ToArray() ?? [] : ["tree", "invoke"];
        }
    }

    public DesktopList? ReadApplications(string principal, CancellationToken token)
    {
        if (SelfTest || ui == null || !ui.CanAccessConsole() ||
            Foreground is not { } consent || principal != consent.Principal) return null;
        var snapshot = NativeDesktop.Snapshot(token);
        return !token.IsCancellationRequested && ui.CanAccessConsole() && ReferenceEquals(Foreground, consent)
            ? snapshot : null;
    }

    public long ViewRevision
    {
        get
        {
            var g = Volatile.Read(ref active);
            if (g == null || g.Paused || Volatile.Read(ref g.Closed) != 0) return 0;
            return g.Screen?.Revision ?? Volatile.Read(ref g.Capture)?.Revision ?? 0;
        }
    }

    private sealed class Grant(LeaseRequest request)
    {
        internal readonly LeaseRequest Request = request;
        internal readonly CancellationTokenSource Cancel = new();
        internal Permit? Permit;
        internal Dictionary<string, Target>? Workspace;
        internal volatile Target? Switching;
        internal volatile ApplicationGrant? Applications;
        internal volatile FullDesktopSession? Screen;
        internal ValueWriteGuard? InBoundWrite;
        internal Area? GrantedArea;
        internal long Start;
        internal Sample? Last;
        internal volatile bool Paused;
        internal RealtimeCapture? Capture;
        internal int Closed;
        internal readonly GrantTrace Trace = new();
        internal readonly DocumentScope Document = new();
    }

    private sealed record Sample(long At, IReadOnlyDictionary<string, ControlBinding> Refs, Area Area, string? Frame, byte[]? Digest, long? Revision);
    private Grant? active;
    private int working;
    internal bool IsIdle => Volatile.Read(ref active) == null && Volatile.Read(ref working) == 0;

    private static bool Allowed(Grant g, Element item) => item.Op != null &&
        g.Permit!.Allowed.TryGetValue(item.Key, out var key) && key == Permission(item);

    internal static string Permission(Element item) => item.Op + "\n" + item.Label +
        (item.Document is { } doc ? "\n" + doc.Identity : "");

    public async Task<bool> RequestAsync(LeaseRequest request, CancellationToken token)
    {
        if (request.WindowBatch && (!request.ValidBatchScope || SelfTest)) return false;
        if (request.ViewInventory!=null && (!request.ValidInventoryScope || SelfTest)) return false;
        if (request.FullDesktop && (!ConnectedAccess || !request.DesktopFusion || request.DesktopOverview ||
            request.Workspace != null || request.Mode != "realtime")) return false;
        bool applications = request.Mode == "applications";
        bool realtime = request.Mode == "realtime";
        if (request.DesktopOverview && (!request.DesktopFusion || Foreground?.DesktopOverview != true)) return false;
        if (request.DesktopFusion && (!realtime || Foreground?.DesktopFusion != true)) return false;
        if (realtime && (ui == null || SelfTest || !Visual || Foreground == null ||
            !request.Capabilities.Contains("image"))) return false;
        if (applications && (ui == null || SelfTest || !Control || Foreground == null ||
            request.Capabilities is not ["tree", "invoke"])) return false;
        if ((!realtime && !applications && request.Mode != "local_confirm") || request.Slot != null ||
            !request.Capabilities.Contains("tree") || request.Capabilities.Except(Capabilities).Any() ||
            Volatile.Read(ref working) != 0) return false;
        Grant g = new(request);
        if (Interlocked.CompareExchange(ref active, g, null) != null) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, g.Cancel.Token);
        bool ready = false;
        try
        {
            Permit? permit;
            if (test != null)
            {
                var target = Target.ForTest(test);
                string root = await Task.Run(() => UiProbe.Read(target, linked.Token).WindowKey, linked.Token);
                permit = new Permit(target, root, new(), request.Capabilities.ToArray());
            }
            else if (Foreground is { } connection)
            {
                if (ui == null || request.Principal != connection.Principal || !Native.Interactive()) return false;
                if (request.FullDesktop)
                {
                    await ui.Dispatcher.InvokeAsync(() =>
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(Foreground, connection) || !ui.CanAccessConsole() || !ConnectedAccess)
                            throw new InvalidOperationException();
                        lock (g)
                        {
                            if (g.Closed != 0) throw new OperationCanceledException(linked.Token);
                            ui.ActivateDesktop(request);
                            g.Start = Stopwatch.GetTimestamp();
                            g.Trace.At(Step.Active);
                            g.Screen = new FullDesktopSession(request, g.Trace,
                                () => g.Closed == 0 && ui.CanAccessConsole() && ReferenceEquals(Foreground, connection),
                                () => End(g,"LOCKED"), g.Cancel.Token);
                        }
                    });
                    await g.Screen!.Ready(linked.Token);
                    ready = CheckSurface(g,null) && Volatile.Read(ref active) == g;
                    return ready;
                }
                if (applications)
                {
                    await ui.Dispatcher.InvokeAsync(() =>
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(Foreground, connection) || !ui.CanAccessConsole() || !Control)
                            throw new InvalidOperationException();
                        if (Volatile.Read(ref g.Closed) != 0) throw new OperationCanceledException(linked.Token);
                        var grant = new ApplicationGrant();
                        ui.ActivateApplications(request);
                        g.Start = Stopwatch.GetTimestamp();
                        g.Trace.At(Step.Active);
                        g.Applications = grant;
                    });
                    linked.Token.ThrowIfCancellationRequested();
                    ready = CheckSurface(g, null) && Volatile.Read(ref active) == g;
                    return ready;
                }
                if (request.DesktopOverview && !connection.DesktopOverview) return false;
                if (request.DesktopFusion && !connection.DesktopFusion) return false;
                var target = await ui.Dispatcher.InvokeAsync(() =>
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(Foreground, connection)) throw new InvalidOperationException();
                    var app = Target.CurrentApplication();
                    lock (g)
                    {
                        if (g.Closed != 0) throw new OperationCanceledException(linked.Token);
                        g.GrantedArea = Area.Read(app.Handle);
                    }
                    ui.PrepareForeground(request, app);
                    return app;
                });
                if (request.Workspace is { } apps)
                {
                    if (!realtime || !Control || !request.Capabilities.Contains("invoke")) return false;
                    g.Workspace = BindWorkspace(apps, target, linked.Token);
                }
                // Keep the initial UIA tree on its reader thread as well.
                permit = await Task.Run(() =>
                {
                    var tree = UiProbe.Read(target, linked.Token, true, realtime);
                    if (realtime && (!tree.ImageSafe || tree.Truncated || !target.CanFocus())) return null;
                    linked.Token.ThrowIfCancellationRequested();
                    var allowed = tree.Elements.Where(item => item.Op != null &&
                        request.Capabilities.Contains(item.Op)).ToDictionary(item => item.Key, Permission);
                    var narrowed = ApprovalScope.Select(request.Capabilities, tree.Elements
                        .Where(item => allowed.ContainsKey(item.Key)).Select(item => item.Op!), tree.ImageSafe, realtime);
                    // Bindings are narrowed independently on each foreground surface.
                    if (g.Workspace != null) narrowed = request.Capabilities.ToArray();
                    if (!ApprovalScope.Valid(request.Capabilities, narrowed)) return null;
                    return new Permit(target, tree.WindowKey, allowed, narrowed, realtime);
                }, linked.Token);
                if (permit == null) return false;
                await ui.Dispatcher.InvokeAsync(() =>
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(Foreground, connection) || !CheckSurface(g, permit))
                        throw new InvalidOperationException();
                    ui.ActivatedGrant(permit);
                });
            }
            else
            {
                if (realtime || applications || ui == null || !Native.Interactive()) return false;
                permit = await ui.Dispatcher.InvokeAsync(() => ui.Confirm(request, linked.Token, g.Trace));
                if (permit == null) { g.Trace.At(Step.Declined); return false; }
                // Focus and the outline are asynchronous on Windows. No permit is
                // published during handover. Check the same surface on every tick,
                // without treating ordinary local input as a revocation.
                g.Trace.At(Step.Settling);
                g.GrantedArea = Area.Read(permit.Target.Handle);
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(80, linked.Token);
                    if (!CheckSurface(g, permit)) return false;
                }
                linked.Token.ThrowIfCancellationRequested();
                await ui.Dispatcher.InvokeAsync(() =>
                {
                    if (!linked.IsCancellationRequested && CheckSurface(g, permit)) ui.ActivatedGrant(permit);
                });
            }
            permit.Target.Check();
            linked.Token.ThrowIfCancellationRequested();
            g.Start = Stopwatch.GetTimestamp();
            g.Trace.At(Step.Active);
            Volatile.Write(ref g.Permit, permit);
            if (realtime)
            {
                if (g.GrantedArea is not { } area) return false;
                var capture = new RealtimeCapture(permit.Target, area,
                    (ct, stage) => MayCapture(g, permit, ct, stage),
                    g.Trace.Changed,
                    () => End(g, "TARGET_CHANGED", EndCode.Unavailable), g.Cancel.Token, fusion: request.DesktopFusion ? g.Trace : null, overview: request.DesktopOverview);
                lock (g)
                {
                    if (g.Closed != 0) { capture.Dispose(); return false; }
                    g.Capture = capture;
                    capture.Start();
                }
                if (request.DesktopFusion)
                {
                    // Confirm a real first sample before echoing the v8 flag.
                    await capture.Ready(linked.Token);
                }
            }
            ready = Volatile.Read(ref active) == g && Volatile.Read(ref g.Closed) == 0;
            return ready;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { return false; }
        catch (Exception) when (test == null)
        {
            End(g, "TARGET_CHANGED", EndCode.Unavailable);
            return false;
        }
        finally { if (!ready) End(g, null, EndCode.Cancelled); }
    }

    private RealtimeCapture.Validation MayCapture(Grant g, Permit permit, CancellationToken ct, RealtimeCapture.Stage stage)
    {
        if (g.Request.DesktopOverview && Foreground?.DesktopOverview != true) return default;
        if (g.Request.DesktopFusion && Foreground?.DesktopFusion != true) return default;
        if (ct.IsCancellationRequested || g.Paused || !Visual || Foreground?.Principal != g.Request.Principal ||
            ui?.CanAccessConsole() != true || !ReferenceEquals(Volatile.Read(ref active), g) ||
            !ReferenceEquals(Volatile.Read(ref g.Permit), permit) || g.GrantedArea is not { } area) return default;
        Check(g, ct);
        if (stage == RealtimeCapture.Stage.BeforeEncode) return new(true);
        bool describe = stage == RealtimeCapture.Stage.Describe;
        var tree = UiProbe.Read(permit.Target, ct, genericOnly: true, readChoices: describe);
        if (tree.Truncated || !tree.ImageSafe || tree.WindowKey != permit.Root) return default;
        var controls = describe ? Describe(g, permit, tree, area, visual: true) : null;
        Check(g, ct);
        return new(!g.Paused && !ct.IsCancellationRequested, controls);
    }

    public void Release()
    {
        if (Volatile.Read(ref active) is { } g) End(g, null);
    }

    public void Stop(string reason)
    {
        if (Volatile.Read(ref active) is { } g) End(g, reason);
    }

    private void End(Grant g, string? reason, EndCode? code = null)
    {
        if (Interlocked.Exchange(ref g.Closed, 1) != 0) return;
        lock (g)
        {
            g.Capture?.Dispose();
            g.Screen?.Dispose();
        }
        Interlocked.CompareExchange(ref active, null, g);
        Interlocked.Exchange(ref g.Last, null);
        g.Cancel.Cancel();
        if (reason != null) StopRequested?.Invoke(reason);
        // This grant owns the foreground guard and the old observations,
        // never the operator's management connection or a later task.
        if (!SelfTest) g.Trace.Finish(code ?? (reason switch {
            "USER_STOP" => EndCode.LocalStop,
            "TIMEOUT" => EndCode.Timeout,
            "LOCKED" => EndCode.Locked,
            null => EndCode.Ended,
            _ => EndCode.TargetChanged
        }));
        ui?.Dispatcher.InvokeAsync(() => { if (active == null) ui.Released(); });
    }

    internal void CheckLocal()
    {
        if (Volatile.Read(ref active) is not { } g || test != null) return;
        if (!Native.Interactive()) { End(g, "LOCKED"); return; }
        if (g.Switching is { } next)
        {
            if (!HandoffValid(g, next)) End(g, "TARGET_CHANGED", EndCode.FocusChanged);
            return;
        }
        var permit = Volatile.Read(ref g.Permit);
        if (permit == null && g.Applications == null && g.Screen == null) return;
        if (Stopwatch.GetElapsedTime(g.Start).TotalMilliseconds >= g.Request.TtlMs) End(g, "TIMEOUT");
        else CheckSurface(g, permit, monitor: true);
    }

    private static void RecordWriteFocusLoss(Grant g, Target target, nint current)
    {
        int pid = 0;
        if (current != 0) Native.GetWindowThreadProcessId(current, out pid);
        g.Trace.ValueFocusLost(current == 0 ? "empty" : pid == target.Pid ? "other_window" :
            pid == Environment.ProcessId ? "worker" : "foreign");
    }

    private bool CheckSurface(Grant g, Permit? permit, bool monitor = false)
    {
        if (Volatile.Read(ref g.Closed) != 0) return false;
        try
        {
            if (!Native.Interactive()) End(g, "LOCKED");
            else if (g.Screen != null)
            {
                if (!ConnectedAccess || Foreground?.Principal != g.Request.Principal || ui?.CanAccessConsole() != true)
                    End(g,"LOCKED");
                else return true;
            }
            else if (g.Applications is { } applications)
            {
                if (Foreground?.Principal != g.Request.Principal || !Control || ui?.CanAccessConsole() != true)
                    End(g, "LOCKED");
                else if (!applications.Stable) End(g, "TARGET_CHANGED", EndCode.FocusChanged);
                else return true;
            }
            else if (permit?.Realtime == true && (!Visual || Foreground?.Principal != g.Request.Principal ||
                ui?.CanAccessConsole() != true || !permit.Target.CanFocus())) End(g, "TARGET_CHANGED");
            else if (permit == null) End(g, "TARGET_CHANGED", EndCode.FocusChanged);
            else if (Area.Read(permit.Target.Handle) != g.GrantedArea) End(g, "TARGET_CHANGED", EndCode.AreaChanged);
            else
            {
                var write = Volatile.Read(ref g.InBoundWrite);
                nint front;
                if (write == null) front = Native.GetForegroundWindow();
                else if (monitor)
                {
                    if (write.DeferNull(out front)) return false;
                }
                else if (!write.OnTarget(g.Cancel.Token, out front))
                {
                    RecordWriteFocusLoss(g, permit.Target, front);
                    End(g, "TARGET_CHANGED", EndCode.FocusChanged);
                    return false;
                }
                if (front != permit.Target.Handle)
                {
                    if (write != null) RecordWriteFocusLoss(g, permit.Target, front);
                    End(g, "TARGET_CHANGED", EndCode.FocusChanged);
                }
                else
                {
                    // CanFocus already checked the full target identity.
                    // Use the guard for the final read during a bound write.
                    if (write == null) permit.Target.Check();
                    return true;
                }
            }
        }
        catch { End(g, "TARGET_CHANGED"); }
        return false;
    }

    private Grant Current()
    {
        var g = Volatile.Read(ref active);
        if (g == null || (Volatile.Read(ref g.Permit) == null && g.Applications == null && g.Screen == null) ||
            Volatile.Read(ref g.Closed) != 0)
            throw new InvalidOperationException();
        return g;
    }

    private void Check(Grant g, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Current() != g || Stopwatch.GetElapsedTime(g.Start).TotalMilliseconds >= g.Request.TtlMs)
            throw new InvalidOperationException();
        if (!SelfTest && !CheckSurface(g, g.Permit!)) throw new OperationCanceledException(g.Cancel.Token);
        if (SelfTest) g.Permit!.Target.Check();
        token.ThrowIfCancellationRequested();
    }

    // Keep automation off the STA and retain exclusive ownership while a
    // slow provider is draining. No later grant can run through a stuck call.
    private async Task<T> Work<T>(Func<Grant, CancellationToken, T> operation, CancellationToken token,
        bool expectPaused = false, bool reading = false, bool launch = false)
    {
        var g = Current();
        if (Interlocked.CompareExchange(ref working, 1, 0) != 0)
        {
            if (reading && g.Screen != null) throw new DesktopReadException();
            throw new InvalidOperationException();
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, g.Cancel.Token);
        var ct = linked.Token;
        var work = Task.Run(() =>
        {
            try
            {
                Check(g, ct);
                if (g.Paused != expectPaused) throw new InvalidOperationException();
                return operation(g, ct);
            }
            finally { Interlocked.Exchange(ref working, 0); }
        });
        try { return await work.WaitAsync(TimeSpan.FromSeconds(launch ? 8 : 5), ct); }
        catch (DesktopReadException) when (reading && g.Screen != null) { throw; }
        catch (TimeoutException) when (reading && g.Screen != null)
        {
            // Let the read drain under exclusive ownership. The transport
            // has already cleared the previous observation and all its refs.
            linked.Cancel();
            g.Trace.ReadFailure(GrantTrace.ReadIssue.Timeout);
            throw new DesktopReadException();
        }
        catch
        {
            End(g, "TARGET_CHANGED");
            throw;
        }
    }

    public Task SetPausedAsync(bool paused, CancellationToken token) =>
        Work((g, ct) =>
        {
            // No old references may survive either transition. Do not reset
            // document write limits or the original grant time.
            Interlocked.Exchange(ref g.Last, null);
            g.Applications?.Invalidate();
            if (paused)
            {
                g.Screen?.SetPaused(true,ct);
                g.Capture?.Pause();
                g.Paused = true;
            }
            if (!SelfTest)
            {
                ui!.Dispatcher.Invoke(() =>
                {
                    Check(g, ct);
                    ui.GrantPaused(paused);
                }, System.Windows.Threading.DispatcherPriority.Background, ct, TimeSpan.FromSeconds(1));
            }
            Check(g, ct);
            if (!paused)
            {
                g.Paused = false;
                g.Capture?.Resume();
                g.Screen?.SetPaused(false,ct);
            }
            g.Trace.At(paused ? Step.Paused : Step.Resumed);
            return true;
        }, token, expectPaused: !paused);

    private ObservedControls Describe(Grant g, Permit permit, Tree tree, Area area, bool visual)
    {
        var target = permit.Target;
        var caps = permit.Capabilities;
        bool writable = ApprovalScope.Writes(caps);
        List<DesktopNode> nodes = [];
        Dictionary<string, ControlBinding> refs = new();
        foreach (var item in tree.Elements)
        {
            // Keep unchecked cells, other tabs, paths and contents out
            // of the model context. State labels contain no user data.
            if (item.Document != null && !DocumentScope.ShowLabel(
                Allowed(g, item), target.ForegroundAccess, writable, item.Op)) continue;
            string id = SelfTest ? item.AutomationId : UiProbe.Id();
            bool allowed = item.Op != null && (SelfTest || Allowed(g, item)) &&
                (item.Document == null || g.Document.Allows(item.Document.Identity, item.Key, item.Op)) &&
                (caps.Contains(item.Op) || (item.Op == "invoke" && caps.Contains("point")));
            if (allowed) refs.Add(id, new(item.Key, item.Role, item.Label, item.Op!, item.Bounds, item.State));
            string[] actions = allowed && caps.Contains(item.Op!) ? [item.Op!] : [];
            var role = permit.Realtime ? item.Role :
                DocumentScope.ExportRole(target.IsExcel, item.Document != null, item.Role, item.Op);
            var bounds = visual && permit.Realtime && allowed ? RealtimeActions.Bounds(item.Bounds, area) : null;
            // Only exact state-setting operations are exposed on a
            // selection control. An unguarded invoke could reverse it.
            if (item.State != null)
                actions = bounds == null || !caps.Contains("invoke") ? [] :
                    item.Role == "CheckBox" ? ["check", "uncheck"] : ["select"];
            else if (bounds != null && item.Focusable && caps.Contains("set_value"))
                actions = ["set_value", "focus"];
            nodes.Add(new(id, role, item.Label, actions, Bounds: bounds,
                State: visual && permit.Realtime ? item.State : null));
        }
        if (g.Workspace != null)
        {
            if (!visual || nodes.Count + g.Workspace.Count > 128) throw new InvalidOperationException();
            foreach (var (name, window) in g.Workspace)
            {
                if (window.Handle == target.Handle)
                {
                    nodes.Add(new(UiProbe.Id(), "ActiveApplication", name, []));
                    continue;
                }
                string id = UiProbe.Id();
                nodes.Add(new(id, "SwitchTarget", name, ["invoke"]));
                refs.Add(id, new("", "SwitchTarget", name, "invoke", Rect.Empty));
            }
        }
        return new(nodes.ToArray(), refs, tree.Truncated);
    }

    public Task<DesktopObservation> ObserveAsync(bool visual, CancellationToken token)
        => Work<DesktopObservation>((g, ct) =>
        {
            g.Trace.At(Step.Reading);
            if (g.Screen is { } screen)
            {
                if (!visual) throw new InvalidOperationException();
                var reading = screen.Observe(() => Check(g,ct),ct);
                g.Trace.At(Step.Observed);
                return reading;
            }
            if (g.Applications is { } menu)
            {
                if (visual) throw new InvalidOperationException();
                var view = menu.Observe(ct);
                Check(g, ct);
                g.Trace.At(Step.Observed);
                return view;
            }
            Interlocked.Exchange(ref g.Last, null);
            var permit = g.Permit!;
            var target = permit.Target;
            var started = Stopwatch.GetTimestamp();
            var area = Area.Read(target.Handle);
            Screenshot? shot = null;
            long? revision = null;
            RealtimeCapture.Timing timing = default;
            try
            {
                ObservedControls controls;
                if (visual && !permit.Capabilities.Contains("image")) throw new InvalidOperationException();
                if (visual && permit.Realtime)
                {
                    // A new request, never data from a background sample.
                    // The sampler binds both UIA walks to this one image.
                    if (g.Capture is not { } capture || area != g.GrantedArea) throw new InvalidOperationException();
                    var frame = capture.Snapshot(ct);
                    shot = frame.Shot;
                    controls = frame.Controls;
                    revision = frame.Revision;
                    timing = frame.Times;
                    if (!ReferenceEquals(g.Capture, capture) || !ReferenceEquals(g.Permit, permit) ||
                        g.Paused || capture.Revision != revision) throw new InvalidOperationException();
                }
                else
                {
                    var tree = UiProbe.Read(target, ct, genericOnly: permit.Realtime);
                    if (tree.WindowKey != permit.Root || permit.Realtime && (!tree.ImageSafe || tree.Truncated))
                        throw new InvalidOperationException();
                    controls = Describe(g, permit, tree, area, visual);
                    if (visual)
                    {
                        if (!tree.ImageSafe) throw new InvalidOperationException();
                        shot = UiProbe.Capture(target, area, ct);
                        var recheck = UiProbe.Read(target, ct, readChoices: false);
                        if (!recheck.ImageSafe || recheck.WindowKey != permit.Root) throw new InvalidOperationException();
                    }
                }
                Check(g, ct);
                if (Area.Read(target.Handle) != area) throw new InvalidOperationException();
                g.Last = new Sample(started, controls.Refs, area, shot?.FrameId,
                    shot == null || permit.Realtime ? null : SHA256.HashData(shot.Png), revision);
                if (revision != null) g.Trace.Visual(timing);
                g.Trace.At(Step.Observed);
                return new(controls.Nodes, controls.Truncated, shot, revision);
            }
            catch
            {
                if (shot != null) CryptographicOperations.ZeroMemory(shot.Png);
                throw;
            }
        }, token, reading:true);

    public async Task<ActionOutcome> ActAsync(DesktopAction action, CancellationToken token)
    {
        var evidence = new FocusEvidence();
        using var cancelled = token.Register(evidence.Close);
        try { return await ActOnSurface(action, evidence, token); }
        catch (Exception e) when ((e is OperationCanceledException or TimeoutException) && evidence.Verified)
        {
            return RealtimeActions.Verified;
        }
        finally { evidence.Close(); }
    }

    public Task<ActionOutcome> LaunchAsync(DesktopAction action, CancellationToken dispatch, CancellationToken receipt)
        => Work((g, ct) =>
        {
            if (g.Screen == null || action.Kind != "invoke") return new ActionOutcome("not_executed");
            using var send = CancellationTokenSource.CreateLinkedTokenSource(dispatch,ct);
            g.Trace.At(Step.Acting);
            return ActOnDesktop(g, g.Screen, action, send.Token, ct);
        }, receipt, launch:true);

    private ActionOutcome ActOnDesktop(Grant g, FullDesktopSession screen, DesktopAction action,
        CancellationToken dispatch, CancellationToken receipt)
    {
        var result = screen.Act(action, () =>
        {
            ui!.Dispatcher.Invoke(CheckLocal, System.Windows.Threading.DispatcherPriority.Background,
                dispatch, TimeSpan.FromMilliseconds(300));
            Check(g,dispatch);
        },dispatch,() =>
        {
            g.Trace.Screen(GrantTrace.ScreenStage.Receipt);
            Check(g,receipt);
        },receipt);
        g.Trace.At(result.Status switch {
            "verified" => Step.Verified, "not_executed" => Step.NotExecuted, _ => Step.Unconfirmed
        });
        return result;
    }

    private Task<ActionOutcome> ActOnSurface(DesktopAction action, FocusEvidence evidence, CancellationToken token)
        => Work<ActionOutcome>((g, ct) =>
        {
            g.Trace.At(Step.Acting);
            if (g.Screen is { } screen)
                return ActOnDesktop(g,screen,action,ct,ct);
            void NotifyUnconfirmed() => ui?.Notify(ConnectedAccess
                ? "当前任务已停止，未能核实操作结果。不会重复执行，可发起新任务。"
                : "未能核实操作结果，请在本机核对，切勿重复提交。");
            if (g.Applications is { } menu)
            {
                var result = menu.Invoke(action, () =>
                {
                    ui!.Dispatcher.Invoke(CheckLocal, System.Windows.Threading.DispatcherPriority.Background,
                        ct, TimeSpan.FromMilliseconds(300));
                    Check(g, ct);
                }, ct);
                g.Trace.At(result.Status switch {
                    "verified" => Step.Verified, "not_executed" => Step.NotExecuted, _ => Step.Unconfirmed
                });
                if (result.Status == "dispatched") NotifyUnconfirmed();
                return result;
            }
            var last = Interlocked.Exchange(ref g.Last, null);
            var permit = g.Permit!;
            var target = permit.Target;
            var denied = new ActionOutcome("not_executed");
            if (last == null || !permit.Capabilities.Contains(action.Required) ||
                !permit.Realtime && (action.Control || action.Edit || action.Spatial && action.Kind != "point") ||
                Stopwatch.GetElapsedTime(last.At).TotalSeconds >= 10 || Area.Read(target.Handle) != last.Area)
                return denied;
            var tree = UiProbe.Read(target, ct, genericOnly: permit.Realtime);
            if (tree.WindowKey != permit.Root || permit.Realtime && (!tree.ImageSafe || tree.Truncated)) throw new InvalidOperationException();
            if (action.Kind == "wheel" && !permit.Capabilities.Contains("scroll")) return denied;
            if (permit.Realtime && (action.Control || action.Spatial || action.Edit) &&
                (last.Revision is not long seq || g.Capture == null || !g.Capture.Matches(seq, ct))) return denied;
            ControlBinding? binding;
            Native.Pt point = default, end = default;
            if (action.Spatial)
            {
                var area = last.Area;
                if (SelfTest || !tree.ImageSafe || action.FrameId == null || action.FrameId != last.Frame ||
                    action.X < 0 || action.X >= area.Width || action.Y < 0 || action.Y >= area.Height) return denied;
                point = new Native.Pt { X = area.X + action.X, Y = area.Y + action.Y };
                var hits = last.Refs.Values.Where(v => RealtimeActions.CanHit(action, v.Role, v.Op) &&
                    v.Bounds.Contains(point.X, point.Y)).ToList();
                if (hits.Count != 1) return denied;
                binding = hits[0];
                if (action.Kind == "drag")
                {
                    if (action.ToX is not int tx || action.ToY is not int ty ||
                        tx < 0 || ty < 0 || tx >= area.Width || ty >= area.Height) return denied;
                    end = new Native.Pt { X = area.X + tx, Y = area.Y + ty };
                    if (!binding.Bounds.Contains(end.X, end.Y)) return denied;
                }
                if (!permit.Realtime)
                {
                    if (last.Digest == null) return denied;
                    var current = UiProbe.Capture(target, area, ct);
                    try { if (!SHA256.HashData(current.Png).AsSpan().SequenceEqual(last.Digest)) return denied; }
                    finally { CryptographicOperations.ZeroMemory(current.Png); }
                }
            }
            else if (!last.Refs.TryGetValue(action.Ref ?? "", out binding) || action.Required != binding.Op ||
                action.Edit && binding.Role != "Edit" ||
                action.Control && !action.MatchesControl(binding.Role, binding.State) ||
                !action.Control && binding.State != null) return denied;

            if (binding.Role == "SwitchTarget" && !action.Spatial && action.Kind == "invoke")
                return SwitchApplication(g, permit, last, binding.Label, evidence, ct);
            var item = tree.Elements.SingleOrDefault(e => e.Key == binding.Key);
            if (item == null || item.Op != binding.Op || item.Role != binding.Role || item.Label != binding.Label ||
                item.Bounds != binding.Bounds || item.State != binding.State || (!SelfTest && !Allowed(g, item))) return denied;
            if (!SelfTest)
            {
                if (!action.Spatial) point = new Native.Pt
                {
                    X = (int)(item.Bounds.X + item.Bounds.Width / 2),
                    Y = (int)(item.Bounds.Y + item.Bounds.Height / 2)
                };
                if (item.Document != null)
                {
                    if (action.Spatial || !g.Document.Allows(item.Document.Identity, item.Key, item.Op))
                        return denied;
                }
                else if (!UiProbe.Hit(target, item, point) ||
                    action.Kind == "drag" && !UiProbe.Hit(target, item, end)) return denied;
            }

            var el = item.Current;
            void FinalCheck() => CheckBound(true);
            void CheckBound(bool requireRevision)
            {
                // Let already queued user input, window notifications and
                // emergency stops run before the final target check on MTA.
                if (!SelfTest)
                {
                    ui!.Dispatcher.Invoke(() => CheckLocal(), System.Windows.Threading.DispatcherPriority.Background,
                        ct, TimeSpan.FromMilliseconds(300));
                }
                Check(g, ct);
                if (Area.Read(target.Handle) != last.Area || el.Current.IsPassword || !el.Current.IsEnabled ||
                    (!SelfTest && el.Current.IsOffscreen) || el.Current.BoundingRectangle != binding.Bounds ||
                    Stopwatch.GetElapsedTime(last.At).TotalSeconds >= 10 ||
                    (requireRevision && permit.Realtime && (action.Control || action.Spatial || action.Edit) &&
                        (g.Capture == null || last.Revision != g.Capture.Revision)) ||
                    (action.Kind == "drag" && !UiProbe.Hit(target, item, end)) ||
                    (!SelfTest && item.Document == null && (!UiProbe.StillMatches(item) || !UiProbe.Hit(target, item, point))))
                    throw new InvalidOperationException();
                // A document action has no coordinate input. Its adapter
                // checks the selected tab / workbook and cell again, here
                // we also recheck the enclosing visible process and grant.
                if (item.Document is { } doc && (el.Current.ProcessId != target.Pid ||
                    !Allowed(g, item) || !g.Document.Allows(doc.Identity, item.Key, item.Op) ||
                    Native.GetAncestor(Native.WindowFromPoint(point), 2) != target.Handle))
                    throw new InvalidOperationException();
                Check(g, ct);
                ct.ThrowIfCancellationRequested();
                if (Volatile.Read(ref g.Closed) != 0) throw new InvalidOperationException();
            }

            // Drain the sampler before the last authorization check. Neither
            // a background sample nor another write can race UIA focus changes.
            ActionOutcome BoundWrite(Func<bool> ready, Action dispatch, Func<bool> readback, int settleMs)
            {
                if (!permit.Realtime || item.Document != null || !Control || !Visual || !Allowed(g, item) ||
                    !ReferenceEquals(g.Permit, permit) || last.Revision is not long revision ||
                    g.Capture is not { } capture) return denied;
                var result = denied;
                bool entered = capture.DuringBoundWrite(revision, ct, () =>
                {
                    if (el.Current.ProcessId != target.Pid || !ready()) return;
                    void Lost(nint front)
                    {
                        RecordWriteFocusLoss(g, target, front);
                        End(g, "TARGET_CHANGED", EndCode.FocusChanged);
                    }
                    var write = new ValueWriteGuard(target.Handle, Native.GetForegroundWindow, Lost, g.Trace.ValueGap);
                    if (ct.IsCancellationRequested || g.Paused || Volatile.Read(ref g.Closed) != 0 ||
                        !ReferenceEquals(g.Permit, permit)) return;
                    nint before = Native.GetForegroundWindow();
                    if (before != target.Handle) { Lost(before); return; }
                    Volatile.Write(ref g.InBoundWrite, write);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref g.Closed) != 0) return;
                        result = RealtimeActions.Pending;
                        if (write.DispatchOnce(dispatch, readback, settleMs, ct))
                        {
                            Check(g, ct);
                            result = RealtimeActions.Verified;
                        }
                    }
                    finally
                    {
                        bool focused = write.Finish(out var front);
                        Volatile.Write(ref g.InBoundWrite, null);
                        if (!focused)
                        {
                            result = RealtimeActions.Pending;
                            Lost(front);
                        }
                    }
                });
                return entered ? result : denied;
            }

            // Re-resolve the exact element and its ancestry. Do not use hit
            // testing for a button receipt: Invoke can disable that button.
            Element? ReadAfterWrite()
            {
                Check(g, ct);
                var after = UiProbe.Read(target, ct, genericOnly: true, readChoices: false);
                if (after.Truncated || !after.ImageSafe || after.WindowKey != permit.Root ||
                    after.Elements.SingleOrDefault(e => e.Key == binding.Key) is not { } fresh ||
                    fresh.Role != binding.Role || fresh.Bounds != binding.Bounds ||
                    fresh.AutomationId != item.AutomationId || !Automation.Compare(fresh.Current, el) ||
                    fresh.Current.Current.ProcessId != target.Pid || fresh.Current.Current.IsPassword ||
                    fresh.Current.Current.IsOffscreen) return null;
                return fresh;
            }

            ActionOutcome Assign(ValuePattern edit, string text, Func<bool> ready)
            {
                if (item.Role != "Edit" || item.Op != "set_value" ||
                    !permit.Capabilities.Contains("set_value")) return denied;
                return BoundWrite(() => el.Current.ControlType == ControlType.Edit && !edit.Current.IsReadOnly &&
                    ready(), () => edit.SetValue(text), () =>
                {
                    CheckBound(false);
                    if (ReadAfterWrite() is not { } fresh || fresh.Label != binding.Label ||
                        !fresh.Current.Current.IsEnabled ||
                        !fresh.Current.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern) ||
                        valuePattern is not ValuePattern value || value.Current.IsReadOnly || value.Current.Value != text)
                        return false;
                    CheckBound(false);
                    return true;
                }, 0);
            }

            var verified = new ActionOutcome("verified", "ui_state");
            ActionOutcome Unconfirmed()
            {
                NotifyUnconfirmed();
                return new("dispatched");
            }
            if (action.Control)
            {
                if (!permit.Realtime || item.Document != null || !Control || !Visual) return denied;
                var outcome = ControlActions.Execute(target, item, action, FinalCheck, () => CheckBound(false), ct);
                g.Trace.At(outcome.Status switch
                {
                    "verified" => Step.Verified,
                    "not_executed" => Step.NotExecuted,
                    _ => Step.Unconfirmed
                });
                return outcome.Status == "dispatched" ? Unconfirmed() : outcome;
            }
            if (item.Document is { } document)
            {
                var outcome = document.Execute(action.Text, FinalCheck, ct);
                g.Document.Record(document.Identity, item.Key, binding.Op, outcome.Status);
                g.Trace.At(outcome.Status switch
                {
                    "verified" => Step.Verified,
                    "not_executed" => Step.NotExecuted,
                    _ => Step.Unconfirmed
                });
                return outcome.Status == "dispatched" ? Unconfirmed() : outcome;
            }
            if (permit.Realtime && (action.Kind is "press" or "hotkey" or "insert" or "double_click" or "drag" or "move" or "right_click" ||
                action.Kind == "click" && binding.Role == "Edit"))
            {
                // Focus or a verified local text change can redraw this
                // control. Only restoring its selection may follow the
                // redraw, with the same element and value rechecked.
                var outcome = action.Kind is "move" or "right_click"
                    ? RealtimeActions.LocalPointer(target, item, action, point, FinalCheck)
                    : RealtimeActions.Edit(target, item, action, point, end, FinalCheck, () => CheckBound(false), Assign);
                g.Trace.At(outcome.Status switch
                {
                    "verified" => Step.Verified,
                    "not_executed" => Step.NotExecuted,
                    _ => Step.Unconfirmed
                });
                return outcome.Status == "dispatched" ? Unconfirmed() : outcome;
            }
            switch (binding.Op)
            {
                case "set_value":
                    if (string.IsNullOrEmpty(action.Text) || action.Text.Any(char.IsControl)) return denied;
                    var edit = (ValuePattern)el.GetCurrentPattern(ValuePattern.Pattern);
                    if (edit.Current.IsReadOnly) return denied;
                    if (permit.Realtime)
                    {
                        var valueResult = Assign(edit, action.Text, () => { FinalCheck(); return true; });
                        g.Trace.At(valueResult.Status switch
                        {
                            "verified" => Step.Verified,
                            "not_executed" => Step.NotExecuted,
                            _ => Step.Unconfirmed
                        });
                        return valueResult.Status == "dispatched" ? Unconfirmed() : valueResult;
                    }
                    FinalCheck();
                    edit.SetValue(action.Text);
                    var readback = el.Current.IsPassword ? null : edit.Current.Value;
                    if (readback == action.Text)
                    {
                        test?.VerifiedTitle?.Invoke(readback);
                        g.Trace.At(Step.Verified);
                        return verified;
                    }
                    g.Trace.At(Step.Unconfirmed);
                    return Unconfirmed();
                case "invoke":
                    var button = (InvokePattern)el.GetCurrentPattern(InvokePattern.Pattern);
                    if (permit.Realtime)
                    {
                        if (item.Role != "Button") return denied;
                        var invoked = BoundWrite(() =>
                        {
                            if (el.Current.ControlType != ControlType.Button) return false;
                            FinalCheck();
                            return true;
                        }, button.Invoke, () =>
                        {
                            if (ReadAfterWrite() is not { } fresh) return false;
                            var state = fresh.Current.Current;
                            return state.ControlType == ControlType.Button && (!state.IsEnabled ||
                                !string.IsNullOrEmpty(fresh.Label) && fresh.Label != binding.Label);
                        }, 550);
                        g.Trace.At(invoked.Status switch
                        {
                            "verified" => Step.Verified,
                            "not_executed" => Step.NotExecuted,
                            _ => Step.Unconfirmed
                        });
                        return invoked.Status == "dispatched" ? Unconfirmed() : invoked;
                    }
                    FinalCheck();
                    button.Invoke();
                    if (SelfTest && SpinWait.SpinUntil(() => el.Current.Name != binding.Label, 800)) return verified;
                    return Unconfirmed();
                case "scroll":
                    if (action.Direction is not ("up" or "down") || action.Steps is < 1 or > 5) return denied;
                    var scroll = (ScrollPattern)el.GetCurrentPattern(ScrollPattern.Pattern);
                    double old = scroll.Current.VerticalScrollPercent;
                    if (!scroll.Current.VerticallyScrollable || !double.IsFinite(old) || old is < 0 or > 100) return denied;
                    double amount = Math.Clamp(old + (action.Direction == "up" ? -1 : 1) * action.Steps * 10, 0, 100);
                    if (old == amount) return denied;
                    FinalCheck();
                    scroll.SetScrollPercent(ScrollPattern.NoScroll, amount);
                    bool moved = SpinWait.SpinUntil(() =>
                    {
                        if (ct.IsCancellationRequested || Volatile.Read(ref g.Closed) != 0) return false;
                        double next = scroll.Current.VerticalScrollPercent;
                        return next is >= 0 and <= 100 && (amount > old ? next > old : next < old);
                    }, 500);
                    if (!moved) return Unconfirmed();
                    Check(g, ct);
                    g.Trace.At(Step.Verified);
                    return verified;
                default:
                    return denied;
            }
        }, token);
}

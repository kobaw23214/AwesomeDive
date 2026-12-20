using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// The desktop is the default surface. A detailed foreground crop is a
// single auxiliary view in this same lease, with its own coordinate map.
internal sealed class FullDesktopSession : IDisposable
{
    private readonly FullDesktopCapture capture;
    private readonly GrantTrace trace;
    private readonly string[] capabilities;
    private readonly ScreenProgramCatalog programs;
    private readonly DesktopLocation? locations;
    private readonly VisibleWindowBatch? batch;
    private readonly string? inventoryScope;
    private readonly nint localBadge;
    private readonly object gate=new();
    private bool closed;
    private sealed record DetailRequest(ScreenWindow Owner, DesktopZoom? Zoom);
    private DetailRequest? inspect;
    // This lease-local sequence, not a handle, process ID or title, binds
    // temporal comparisons even for two identically named windows.
    private long layoutEpoch;
    private ScreenLayout? lastLayout;
    private ScreenRegion? lastWindow;
    private ScreenWindow? lastOwner;
    private ScreenWindow.ElevatedIdentity? lastReadOnly;
    private long lastFocusEpoch;
    private void MarkLayout(List<DesktopNode> nodes,ScreenWindow? owner,
        ScreenWindow.ElevatedIdentity? readOnly,FullDesktopCapture.Picture frame)
    {
        var rect=owner?.Region ?? readOnly?.Region;
        bool same=owner!=null ? owner.Same(lastOwner) : readOnly!=null && readOnly==lastReadOnly;
        if (!same || rect!=lastWindow || frame.Layout!=lastLayout ||
            frame.ForegroundEpoch!=lastFocusEpoch) layoutEpoch++;
        lastLayout=frame.Layout;
        lastOwner=owner;
        lastReadOnly=readOnly;
        lastWindow=rect;
        lastFocusEpoch=frame.ForegroundEpoch;
        if (owner!=null || readOnly!=null)
            nodes.Add(new("desktop_epoch","Text",layoutEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),[]));
    }

    private Observation? last;
    // A direct click can close its recipient. Never hand the next action
    // in this same task to a newly exposed window, even if the host model
    // interprets the missing target as a reason to try another shortcut.
    private ScreenWindow? clickRecipient;
    private bool targetGone;
    internal bool InputTargetGone
    {
        get
        {
            if (!targetGone && clickRecipient is { } window &&
                WindowBatchSource.Destroyed(window)) targetGone = true;
            return targetGone;
        }
    }
    internal ScreenWindow? ObservedForeground
    {
        get { lock (gate) return last?.Foreground; }
    }
    // Native evidence for the local handoff only. Keep the network contract
    // and server-side restricted-surface marker unchanged.
    internal (WindowStatus Status, bool Changed, ScreenRegion[] Controls) LocalEvidence
    {
        get { lock (gate) return last == null ? (WindowStatus.Unknown,false,[]) :
            (last.Status,last.Changed,last.Controls); }
    }
    // Only the local worker reads this. Never expose a raw UIA runtime ID.
    internal string? ObservedFocus
    {
        get { lock (gate) return last?.Focus; }
    }
    internal ScreenLayout? ObservedLayout
    {
        get { lock (gate) return last?.Picture.Layout; }
    }

    internal int[]? ObservedBounds
    {
        get { lock (gate) return last?.Foreground != null && lastWindow is { } box ? last.Picture.Layout.Bounds(box) : null; }
    }
    private DesktopTyping? pendingType;
    private sealed record Selection(ScreenWindow? Window=null, ScreenProgram? Program=null, ScreenHint? Hint=null,
        bool? Inspect=null, DesktopZoom? Zoom=null, DesktopLocation.Root? Location=null, FocusInfo? LocationFocus=null,
        bool BatchAction=false);
    private sealed record Observation(FullDesktopCapture.Picture Picture, string Id, ScreenWindow? Foreground,
        FullDesktopPrivacy Privacy,
        string? Focus, Dictionary<string,Selection> Actions, bool Editable, DesktopTyping? Confirmed,
        WindowStatus Status, bool Changed, ScreenRegion[] Controls);

    internal FullDesktopSession(LeaseRequest request, GrantTrace trace, Func<bool> authorized,
        Action fault, CancellationToken lifetime, DesktopLocation? locationProvider=null, WindowBatchSource? windowSource=null,
        nint localBadge=0)
    {
        this.trace=trace;
        this.localBadge=localBadge;
        capabilities=request.Capabilities;
        inventoryScope=request.ViewInventory;
        if (inventoryScope!=null && !request.ValidInventoryScope) throw new InvalidOperationException();
        capture=new(trace,authorized,fault);
        if (request.WindowBatch)
        {
            if (!request.ValidBatchScope) throw new InvalidOperationException();
            batch=new(windowSource??new WindowBatchSource(),request,locationProvider??new DesktopLocation());
        }
        programs=new(batch==null && capabilities.Contains("invoke"),lifetime);
        if (request.FullDesktop && batch==null) locations=locationProvider??new();
        capture.Start();
    }

    internal long Revision => capture.Revision;
    internal Task Ready(CancellationToken ct)=>capture.Ready(ct);

    private Observation? Take()
    {
        lock (gate)
        {
            var item=last;
            last=null;
            if (item!=null) capture.ConsumeView(item.Picture);
            return item;
        }
    }

    internal void SetPaused(bool pause, CancellationToken ct)
    {
        lock (gate) { pendingType=null; lastOwner=null; lastReadOnly=null; }
        Take()?.Picture.Dispose();
        inspect=null;
        capture.SetPaused(pause,ct);
    }

    private static readonly ActionOutcome Denied=new("not_executed");
    private static readonly ActionOutcome Verified=new("verified","ui_state");

    private static List<DesktopNode> Restricted() =>
        [new("surface","Text","Desktop · No stable foreground",[]),
         new("desktop_restricted","Text","Use Open or Focus only",[])];

    // The common budget is shared across types. A long list of entries
    // cannot displace the navigation tree, edit fields and toolbar buttons.
    private static IEnumerable<ScreenHint> Prioritize(IEnumerable<ScreenHint> hints)=>
        hints.GroupBy(h=>h.Role).SelectMany(group=>group
            .OrderByDescending(h=>h.State?.StartsWith("selected",StringComparison.Ordinal)==true)
            .ThenBy(h=>h.Region.Y).ThenBy(h=>h.Region.X)
            .Select((hint,rank)=>(hint,rank)))
        .OrderBy(pair=>pair.rank)
        .ThenBy(pair=>pair.hint.Role switch {
            "TreeItem"=>0,"Edit"=>1,"Button"=>2,"ListItem" or "DataItem"=>3,"Hyperlink"=>4,_=>5
        }).Select(pair=>pair.hint);

    private List<DesktopNode>? Describe(ScreenWindow? foreground, ScreenLayout layout, bool detail, DesktopZoom? zoom, string? keyboard, string? mode,
        Task<List<ScreenHint>?>? hints, FullDesktopPrivacy privacy, Dictionary<string,Selection> refs, CancellationToken ct)
    {
        // Both visibility surveys and the final crop are fixed before the
        // optional count probe starts. Share the existing UIA wait budget.
        using var probe=CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(240);
        var status=foreground==null ? null : ScreenHint.ReadStatus(foreground,layout,privacy,probe.Token);
        List<DesktopNode> nodes=foreground==null ? Restricted() :
            [new("surface","Text",ScreenWindow.Short((detail?"Foreground detail · ":"Desktop · ")+
                (zoom!=null?"Zoom · "+zoom.Label+" · ":"")+programs.Label(foreground)+" · "+foreground.Caption,140),[])];
        if (keyboard!=null) nodes.Add(new("keyboard","Edit",keyboard,["set_value"]));
        bool invoke=batch==null && capabilities.Contains("invoke");
        void Button(string name,Selection action,int[]? bounds=null)
        {
            if (!invoke) return;
            string id=UiProbe.Id();
            refs.Add(id,action);
            // The local client compares genuine UIA state, never a
            // bracketed string embedded in the accessible name.
            nodes.Add(new(id,"Button",name,["invoke"],Bounds:bounds,
                State:localBadge!=0 ? action.Hint?.State : null));
        }
        if (foreground!=null)
            Button(detail?"Show desktop view":"Inspect foreground",new(Inspect:!detail));
        if (invoke && !detail)
        {
            var available=programs.Snapshot(ct,out bool scanning);
            foreach (var app in available)
                Button("Open · "+app.Name,new(Program:app));
            if (scanning) nodes.Add(new("app_scan","Text","App list loading · observe again for more entries",[]));
            foreach (var window in ScreenWindow.Others(foreground?.Handle??0))
            {
                if (privacy.Excluded(window.Handle)) continue;
                string name=foreground==null ? programs.Label(window) : programs.Label(window)+" · "+window.Caption;
                Button("Focus · "+ScreenWindow.Short(name),new(Window:window));
            }
        }
        // Zoom requires a bound foreground and cannot recurse.
        if (foreground!=null && invoke && zoom==null)
            foreach (var region in DesktopZoom.Regions(layout,foreground.Region))
                Button("Zoom · "+region.Label,new(Inspect:true,Zoom:region));
        if (foreground!=null && hints!=null && status!=null)
        {
            var start=Stopwatch.GetTimestamp();
            // Local control can collect a second, geometry-only UIA query
            // for duplicate controls. Allow a bounded slow provider to finish
            // on the same frame. A timeout must not be taken as permission.
            bool ready=hints.Wait(localBadge!=0 && invoke && !detail ? 680 : 240,ct);
            int budget=Math.Clamp(240-(int)Stopwatch.GetElapsedTime(start).TotalMilliseconds,0,60);
            HashSet<(int,int)> seen=[];
            if (status.Wait(budget,ct) && status.Result is { } total &&
                DesktopStatusCount.Visible(foreground,layout,privacy,total.Region) && layout.Bounds(total.Region) is { } b)
            {
                // No action, target binding, provider label or raw text.
                string count=total.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                nodes.Add(new("status_count","Text","Status bar · "+count+" items",[],Bounds:b));
                seen.Add(layout.Physical(b[0]+b[2]/2,b[1]+b[3]/2));
            }
            probe.Cancel();
            if (ready && hints.Result==null) return null;
            IEnumerable<ScreenHint> available=ready ? hints.Result! : [];
            foreach (var hint in Prioritize(available))
            {
                if (seen.Count>=34) break;
                if (hint.Role is "TreeItem" or "ListItem" or "DataItem" or "RowLabel" &&
                    !DesktopStatusCount.Visible(foreground,layout,privacy,hint.Region)) continue;
                var bounds=layout.Bounds(hint.Region);
                if (bounds==null || privacy.Intersects(bounds[0],bounds[1],bounds[2],bounds[3])) continue;
                var center=layout.Physical(bounds[0]+bounds[2]/2,bounds[1]+bounds[3]/2);
                if (Native.GetAncestor(Native.WindowFromPoint(new(){X=center.X,Y=center.Y}),2)!=foreground.Handle ||
                    !seen.Add(center)) continue;
                string label=hint.Role+" · "+hint.Name+(localBadge!=0 || hint.State==null ? "" : " ["+hint.State+"]");
                if (hint.Role!="RowLabel" && invoke && capabilities.Contains("point")) Button(label,new(Hint:hint),bounds);
                else nodes.Add(new(UiProbe.Id(),"Text",label,[],Bounds:bounds,State:localBadge!=0 ? hint.State : null));
            }
        }
        if (foreground!=null && mode!=null && DesktopMonitor.Read(foreground.Handle)==mode)
            nodes.Add(new("screen_mode","Text",mode,[]));
        return nodes;
    }

    private sealed record FocusInfo(GrantTrace.FocusState State, string? Id=null, string? Label=null, bool Failed=false)
    {
        internal bool NavigationCandidate=>!Failed && State is GrantTrace.FocusState.Stable or GrantTrace.FocusState.Missing;
    }
    private static int probing;
    // UIA can hang independently of DXGI. Keep at most one outstanding probe
    // and never consume a late result, even across a pause or a new grant.
    private static FocusInfo Probe(ScreenWindow? owner, DesktopTyping? typed, CancellationToken ct)
    {
        FocusInfo timeout=new(GrantTrace.FocusState.Timeout);
        if (Interlocked.CompareExchange(ref probing,1,0)!=0) return timeout;
        var task=Task.Run(() =>
        {
            try
            {
                if (!ct.IsCancellationRequested && ScreenHint.QueryFocus() is { Length:>0 } id)
                {
                    string? label=owner!=null && !ct.IsCancellationRequested && owner.IsCurrent
                        ? ScreenHint.KeyboardLabel(owner,id,typed) : null;
                    return new FocusInfo(GrantTrace.FocusState.Stable,id,label);
                }
                return new FocusInfo(GrantTrace.FocusState.Missing);
            }
            catch (ScreenHint.SensitiveFocusException) { return new FocusInfo(GrantTrace.FocusState.Sensitive); }
            catch { return new FocusInfo(GrantTrace.FocusState.Missing,Failed:true); }
            finally { Interlocked.Exchange(ref probing,0); }
        });
        return task.Wait(240,ct) ? task.Result : timeout;
    }

    internal DesktopObservation Observe(Action check, CancellationToken ct, nint overlay = 0)
    {
        DesktopTyping? typed;
        lock (gate) { typed=pendingType; pendingType=null; }
        Take()?.Picture.Dispose();
        var detail=inspect;
        inspect=null;
        try { return Snapshot(detail,typed,check,ct,overlay); }
        catch (DesktopReadException e) when (e.Code=="DESKTOP_UNAVAILABLE")
        {
            // A lost duplication handle or a vanished detail crop gets one
            // fresh, full-screen read. Never re-enter the action path.
            if (ct.WaitHandle.WaitOne(90)) ct.ThrowIfCancellationRequested();
            return Snapshot(null,null,check,ct,overlay);
        }
    }

    private DesktopObservation Snapshot(DetailRequest? inspectTarget, DesktopTyping? typed, Action check, CancellationToken ct, nint overlay)
    {
        var start=Stopwatch.GetTimestamp();
        check();
        trace.Screen(GrantTrace.ScreenStage.Window);
        var privacy=new FullDesktopPrivacy(collectLayers:batch==null);
        privacy.VerifyLocalBadge(localBadge);
        privacy.VerifyOverlay(overlay);
        var foreground=privacy.Survey(out var status);
        var initialStatus=status;
        var elevated=privacy.ElevatedForeground;
        var original=Native.GetForegroundWindow();
        var windows=batch?.Read(ct);
        trace.Screen(GrantTrace.ScreenStage.Focus);
        var focus=foreground==null ? new FocusInfo(GrantTrace.FocusState.Missing) :
            Probe(capabilities.Contains("set_value") ? foreground : null,typed,ct);
        bool sensitive=focus.State==GrantTrace.FocusState.Sensitive || status==WindowStatus.Sensitive;
        if (sensitive) foreground=null;
        var currentRegion=foreground!=null && foreground.Same(inspectTarget?.Owner) ? foreground.Region : null;
        var zoom=currentRegion!=null && inspectTarget?.Zoom is { } chosen && chosen.Window==currentRegion ? chosen : null;
        // Losing the binding always returns to a new overview.
        var crop=inspectTarget?.Zoom!=null ? zoom?.Region : currentRegion;
        bool detail=crop!=null;
        using var inventory=inventoryScope!=null && !detail && !sensitive &&
            (foreground!=null || status is WindowStatus.NoForeground or WindowStatus.Hidden)
            ? new DesktopInventory(inventoryScope,locations!,ct) : null;
        var state=foreground==null ? null : locations?.WindowState(foreground.Handle);
        var shell=foreground!=null && !detail && focus.NavigationCandidate &&
            locations?.Enabled(foreground.Handle)==true ? locations : null;
        var roots=capabilities.Contains("invoke") ? shell?.Scan(ct) : null;
        var page=shell?.Current(foreground!,ct);
        // A stable empty desktop can still expose read-only dock labels.
        // They never authorize coordinates or substitute for a foreground.
        bool bareDesktop=localBadge!=0 && !sensitive && foreground==null &&
            initialStatus is WindowStatus.NoForeground or WindowStatus.Hidden;
        using var anchors=(foreground==null && !bareDesktop) || detail || batch!=null ? null : DesktopAnchors.Start(privacy.Layers,ct);
        var hints=foreground==null || batch!=null ? null : ScreenHint.Scan(foreground,ct,
            localBadge!=0 && !detail && capabilities.Contains("point") && capabilities.Contains("invoke"));
        var mode=foreground==null || batch!=null ? null : DesktopMonitor.Read(foreground.Handle);
        foreach (int size in detail?new[]{1920,1400,1024,800}:new[]{1440,1152,960,800})
        {
            check();
            var grab=Stopwatch.GetTimestamp();
            trace.Screen(GrantTrace.ScreenStage.Frame);
            // Publish only a fresh DXGI frame. A capture error is a typed
            // failure, never a successful observation with invented pixels.
            var frame=capture.Get(crop,size,true,ct);
            bool retained=false;
            Screenshot? shot=null;
            try
            {
                check();
                privacy.VerifyLocalBadge(localBadge);
                privacy.VerifyOverlay(overlay);
                var after=privacy.Survey(out var afterStatus);
                var second=foreground==null || !foreground.Same(after)
                    ? new FocusInfo(GrantTrace.FocusState.Missing) : Probe(null,null,ct);
                sensitive|=second.State==GrantTrace.FocusState.Sensitive || afterStatus==WindowStatus.Sensitive;
                if (sensitive)
                {
                    focus=new(GrantTrace.FocusState.Sensitive);
                    foreground=null;
                }
                else if (second.Id!=focus.Id || second.State!=focus.State)
                    focus=new(GrantTrace.FocusState.Changed);
                bool changed=foreground!=null && (!foreground.Same(after) || foreground.Handle!=frame.Foreground ||
                    capture.ForegroundEpoch!=frame.ForegroundEpoch || privacy.Excluded(foreground.Handle));
                if (changed) foreground=null;
                if (detail && (foreground==null || foreground.Region!=currentRegion))
                    throw new DesktopReadException();
                if (foreground==null) status=afterStatus;
                privacy.Redact(frame);
                if (zoom!=null)
                {
                    var target=DesktopZoom.Enlarge(frame.Layout,size);
                    if (target!=frame.Layout)
                    {
                        var enlarged=DesktopZoom.Resample(frame,target);
                        frame.Dispose();
                        frame=enlarged;
                        privacy.Redact(frame);
                    }
                }
                var encoding=Stopwatch.GetTimestamp();
                shot=frame.Encode();
                if (shot==null) continue;
                var describing=Stopwatch.GetTimestamp();
                Dictionary<string,Selection> refs=[];
                trace.Screen(GrantTrace.ScreenStage.Describe);
                string? keyboard=foreground!=null ? focus.Label : null;
                List<DesktopNode>? nodes=sensitive ? null : batch!=null ? [] :
                    Describe(foreground,frame.Layout,detail,detail?zoom:null,keyboard,mode,hints,privacy,refs,ct);
                if (nodes!=null && foreground!=null && foreground.IsCurrent)
                {
                    if (state!=null && locations?.WindowState(foreground.Handle)==state)
                        nodes.Add(new("window_state","Text",state,[]));
                    // Shell navigation never types. Two normal missing focus
                    // samples are acceptable only with a fresh, independently
                    // scanned and non-sensitive foreground UIA sample.
                    if (shell!=null && focus.NavigationCandidate && second.NavigationCandidate &&
                        (focus.Id!=null || hints is { IsCompletedSuccessfully:true, Result.Count:>0 }) &&
                        shell.Enabled(foreground.Handle))
                    {
                        if (page!=null && shell.Current(foreground,ct)==page)
                            nodes.Add(new("location_current","Text",page.Location.Label,[]));
                        if (roots!=null && roots.Wait(25,ct))
                            foreach (var root in roots.Result)
                            {
                                string id=UiProbe.Id();
                                refs.Add(id,new(Location:root,LocationFocus:focus));
                                nodes.Add(new(id,"Button",root.Label,["invoke"]));
                            }
                    }
                    if (anchors!=null)
                    {
                        int available=127-nodes.Count+refs.Values.Count(x=>x.Program!=null);
                        nodes.AddRange(anchors.Project(frame.Layout,privacy,ct).Take(Math.Max(0,available)));
                    }
                    // Reserve one wire slot for desktop_epoch. Prefer current
                    // on-screen controls to the tail of the app catalogue.
                    for (int i=nodes.Count-1;nodes.Count>=128 && i>=0;i--)
                        if (refs.TryGetValue(nodes[i].Ref,out var candidate) && candidate.Program!=null)
                        {
                            refs.Remove(nodes[i].Ref);
                            nodes.RemoveAt(i);
                        }
                }
                if (bareDesktop && nodes!=null && anchors!=null && !changed && !sensitive &&
                    status==initialStatus && original==frame.Foreground && original==Native.GetForegroundWindow() &&
                    frame.ForegroundEpoch==capture.ForegroundEpoch)
                {
                    var labels=anchors.Project(frame.Layout,privacy,ct);
                    if (original==Native.GetForegroundWindow() && frame.ForegroundEpoch==capture.ForegroundEpoch)
                        nodes.AddRange(labels.Where(n=>n.Role=="Text" && n.Actions.Length==0).Take(Math.Max(0,127-nodes.Count)));
                }
                if (nodes!=null && inventory!=null && !changed && !sensitive &&
                    (foreground!=null || status is WindowStatus.NoForeground or WindowStatus.Hidden))
                {
                    // Never displace input controls, status, keyboard or
                    // geometry bindings with read-only inventory metadata.
                    bool Optional(DesktopNode node)=>refs.TryGetValue(node.Ref,out var item) && item.Program!=null ||
                        node.Role=="Text" && (node.Name.StartsWith("Dock · ",StringComparison.Ordinal) ||
                            node.Name.StartsWith("Popup · ",StringComparison.Ordinal));
                    int capacity=127-nodes.Count+nodes.Count(Optional);
                    var labels=inventory.Finish(capacity,ct);
                    if (original==frame.Foreground && original==Native.GetForegroundWindow() &&
                        frame.ForegroundEpoch==capture.ForegroundEpoch)
                    {
                        for (int i=nodes.Count-1;i>=0 && nodes.Count+labels.Count>127;i--)
                            if (refs.TryGetValue(nodes[i].Ref,out var item) && item.Program!=null)
                            {
                                refs.Remove(nodes[i].Ref);
                                nodes.RemoveAt(i);
                            }
                        for (int i=nodes.Count-1;i>=0 && nodes.Count+labels.Count>127;i--)
                            if (Optional(nodes[i])) nodes.RemoveAt(i);
                        nodes.AddRange(labels);
                    }
                }
                privacy.ReleaseLayers();
                var audit=Stopwatch.GetTimestamp();
                check();
                trace.Screen(GrantTrace.ScreenStage.Audit);
                if (nodes==null)
                {
                    // A credential field may have been detected after capture.
                    // Never offer an input, focus or launch reference from that
                    // form. Discard a pending detail and recapture the overview.
                    if (detail) throw new DesktopReadException();
                    privacy.ExcludeInput(frame.Foreground);
                    foreground=null;
                    keyboard=null;
                    refs.Clear();
                    nodes=Restricted();
                    status=WindowStatus.Sensitive;
                    focus=new(GrantTrace.FocusState.Sensitive);
                }
                else if (foreground!=null && (!foreground.IsCurrent || capture.ForegroundEpoch!=frame.ForegroundEpoch || detail && foreground.Region!=currentRegion))
                {
                    if (detail) throw new DesktopReadException();
                    changed=true;
                    foreground=null;
                    keyboard=null;
                    refs.Clear();
                    nodes=Describe(null,frame.Layout,false,null,null,null,null,privacy,refs,ct)!;
                    check();
                }
                // A protected input surface is not an action target. Only
                // compare across frames with proof of the same owner AND
                // geometry. Pixel access never authorizes UI Automation.
                bool watchReadOnly=foreground==null && !changed && original!=0 &&
                    original==frame.Foreground && original==Native.GetForegroundWindow() &&
                    frame.ForegroundEpoch==capture.ForegroundEpoch &&
                    status is not (WindowStatus.NoForeground or WindowStatus.Hidden);
                ScreenWindow.ElevatedIdentity? stable=null;
                if (watchReadOnly && status==WindowStatus.Elevated && elevated!=null &&
                    focus.State is GrantTrace.FocusState.Stable or GrantTrace.FocusState.Missing &&
                    frame.Foreground==elevated.Handle && privacy.ElevatedForeground is { } observed &&
                    ScreenWindow.ElevatedForeground() is { } final &&
                    elevated==observed with {Region=elevated.Region} && elevated==final with {Region=elevated.Region})
                {
                    var bounds=elevated==observed && elevated==final ? frame.Layout.Bounds(elevated.Region) : null;
                    if (bounds!=null) stable=elevated;
                    nodes.Add(new("elevated_foreground","Text",elevated.Name,[],Bounds:bounds));
                }
                if (batch!=null)
                {
                    bool stableBatch=!changed && !sensitive && !focus.Failed && !second.Failed &&
                        focus.NavigationCandidate && original==frame.Foreground && original==Native.GetForegroundWindow() &&
                        frame.ForegroundEpoch==capture.ForegroundEpoch;
                    var offer=batch.Observe(windows!,foreground,stableBatch,ct);
                    check();
                    refs.Clear();
                    nodes=[new("surface","Text","Desktop · Window batch",[]),
                        new("window_batch","Text",offer.Status,[])];
                    if (offer.Offer)
                    {
                        string id=UiProbe.Id();
                        refs.Add(id,new(BatchAction:true));
                        nodes.Add(new(id,"Button",batch.Button,["invoke"]));
                    }
                }
                if (InputTargetGone)
                {
                    foreground=null;
                    keyboard=null;
                    refs.Clear();
                    nodes=Restricted();
                    nodes.Add(new("previous_target_closed","Text","The previous input target window closed",[]));
                }
                trace.Surface(status,changed,focus.State,privacy.MaskedCount,privacy.InputExcludedCount);
                trace.Offers(refs.Values.Count(x=>x.Program!=null),refs.Values.Count(x=>x.Window!=null),
                    refs.Values.Count(x=>x.Hint!=null),keyboard!=null);
                // An empty initial sample followed by Allowed is a transition,
                // not an authorization for the foreground in the newer survey.
                bool handoff=changed || (foreground==null && (initialStatus!=status ||
                    original!=frame.Foreground || original!=Native.GetForegroundWindow() ||
                    frame.ForegroundEpoch!=capture.ForegroundEpoch));
                ScreenRegion[] controls=localBadge!=0 && foreground!=null && !detail &&
                    capabilities.Contains("point") && hints is { IsCompletedSuccessfully:true, Result:{} found }
                    ? found.Where(h=>h.Role!="RowLabel").Select(h=>h.Region).ToArray() : [];
                lock (gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (closed) throw new InvalidOperationException();
                    capture.BindView(frame,foreground!=null || watchReadOnly);
                    MarkLayout(nodes,foreground,stable,frame);
                    last=new(frame,shot.FrameId,foreground,privacy,keyboard==null?null:focus.Id,refs,
                        keyboard is DesktopTyping.Field or DesktopTyping.Confirmed,
                        keyboard==DesktopTyping.Confirmed ? typed : null, status, handoff, controls);
                    retained=true;
                }
                if (zoom!=null) trace.Zoomed();
                trace.Visual(new(Stopwatch.GetElapsedTime(start,grab),Stopwatch.GetElapsedTime(describing,audit),
                    Stopwatch.GetElapsedTime(grab,encoding),Stopwatch.GetElapsedTime(encoding,describing),Stopwatch.GetElapsedTime(audit)));
                trace.Screen(GrantTrace.ScreenStage.Ready);
                return new(nodes.ToArray(),false,shot,frame.Revision);
            }
            finally
            {
                if (!retained)
                {
                    frame.Dispose();
                    if (shot!=null) CryptographicOperations.ZeroMemory(shot.Png);
                }
            }
        }
        trace.ReadFailure(GrantTrace.ReadIssue.Encode);
        throw new DesktopReadException();
    }

    // Local-only. No PID, handle, application name or coordinate is taken
    // from the caller. Use the one foreground bound to this exact image.
    internal LocalReceipt LocalWindow(string kind, Action check, CancellationToken ct, Action? verify = null)
    {
        var sample=Take();
        if (sample==null) return LocalReceipt.Denied;
        using var frame=sample.Picture;
        if (InputTargetGone) return LocalReceipt.Gone;
        if (batch!=null || !capabilities.Contains("invoke") || sample.Foreground is not { } window ||
            sample.Privacy.Excluded(window.Handle) || frame.Foreground!=window.Handle) return LocalReceipt.Denied;
        var source=new WindowBatchSource();
        void Preflight()
        {
            check();
            if (InputTargetGone || frame.Revision!=Revision || frame.ForegroundEpoch!=capture.ForegroundEpoch ||
                !window.IsCurrent || !source.Matches(window)) throw new InvalidOperationException();
        }
        try
        {
            Preflight();
            if (!source.Safe(window,ct)) return LocalReceipt.Denied;
            return WindowTransition.Execute(kind, () => source.Inspect(window,kind),
                () => source.Request(window,kind), Preflight, verify ?? check, ct);
        }
        catch { return LocalReceipt.Denied; }
    }

    internal ActionOutcome Act(DesktopAction action, Action check, CancellationToken ct, Action verify, CancellationToken receipt)
    {
        trace.Screen(GrantTrace.ScreenStage.Target);
        lock (gate) pendingType=null;
        var sample=Take();
        if (sample==null) return Denied;
        using var frame=sample.Picture;
        var layout=frame.Layout;
        var fg=sample.Foreground;
        bool issued=false;
        try
        {
            void CheckView()
            {
                check();
                if (InputTargetGone || frame.Revision!=Revision) throw new InvalidOperationException();
            }
            void Preflight()
            {
                CheckView();
                if (fg==null || frame.ForegroundEpoch!=capture.ForegroundEpoch || !fg.IsCurrent)
                    throw new InvalidOperationException();
            }
            CheckView();
            if (!capabilities.Contains(action.Required) ||
                (action.Kind=="wheel" && !capabilities.Contains("scroll"))) return Denied;
            if (batch!=null)
            {
                if (action.Kind!="invoke" || action.Ref==null || !sample.Actions.TryGetValue(action.Ref,out var selected) ||
                    !selected.BatchAction || fg==null) return Denied;
                return batch.Execute(Preflight,ct,verify,receipt);
            }
            ScreenHint? hint=null;
            if (action.Kind=="invoke")
            {
                if (action.Ref==null || !sample.Actions.TryGetValue(action.Ref,out var item)) return Denied;
                if (item.Inspect is bool detail)
                {
                    Preflight();
                    trace.Screen(GrantTrace.ScreenStage.Inspect);
                    if (item.Zoom!=null && item.Zoom.Window!=fg?.Region) return Denied;
                    inspect=detail ? new(fg!,item.Zoom) : null;
                    return Verified;
                }
                if (item.Program is { } app)
                {
                    issued=true;
                    trace.Screen(GrantTrace.ScreenStage.Launch);
                    return app.Start(check,ct,verify,receipt);
                }
                if (item.Location is { } root)
                {
                    if (locations==null || fg==null || item.LocationFocus==null || !FullDesktopInput.WaitForRelease(ct))
                        return Denied;
                    Preflight();
                    trace.Screen(GrantTrace.ScreenStage.Launch);
                    return locations.Open(root,fg,()=>
                    {
                        var current=Probe(null,null,ct);
                        if (!current.NavigationCandidate || current.Id!=item.LocationFocus.Id) throw new InvalidOperationException();
                        if (current.Id==null)
                        {
                            var scan=ScreenHint.Scan(fg,ct);
                            if (!scan.Wait(240,ct) || scan.Result is not {Count:>0}) throw new InvalidOperationException();
                        }
                        Preflight();
                    },ct);
                }
                if (item.Window is { } window)
                {
                    issued=true;
                    trace.Screen(GrantTrace.ScreenStage.Activate);
                    return window.Focus(check,ct);
                }
                hint=item.Hint;
                if (hint==null || !capabilities.Contains("point") || layout.Bounds(hint.Region) is not { } b) return Denied;
                action=new("click",FrameId:sample.Id,X:b[0]+b[2]/2,Y:b[1]+b[3]/2);
            }
            if (fg==null) return Denied;
            // A held modifier must never turn a proposed key into another
            // shortcut. Yield before the final checks, without ending control.
            if (!FullDesktopInput.WaitForRelease(ct)) return Denied;
            Preflight();
            ScreenWindow? hit=null;
            if (action.Spatial)
            {
                trace.Screen(GrantTrace.ScreenStage.Hit);
                if (action.FrameId!=sample.Id || sample.Privacy.Intersects(action.X,action.Y)) return Denied;
                var point=layout.Physical(action.X,action.Y);
                hit=ScreenWindow.At(point.X,point.Y);
                if (hit==null || hint!=null && !hit.Same(fg) || !ScreenHint.Hit(point.X,point.Y)) return Denied;
                if (action.Kind=="drag")
                {
                    if (action.ToX==null || action.ToY==null) return Denied;
                    if (sample.Privacy.Intersects(Math.Min(action.X,action.ToX.Value),Math.Min(action.Y,action.ToY.Value),
                        Math.Abs(action.X-action.ToX.Value)+1,Math.Abs(action.Y-action.ToY.Value)+1)) return Denied;
                    var end=layout.Physical(action.ToX.Value,action.ToY.Value);
                    if (!hit.Same(ScreenWindow.At(end.X,end.Y)) || !ScreenHint.Hit(end.X,end.Y)) return Denied;
                }
                trace.Screen(GrantTrace.ScreenStage.Patch);
                using var raw=capture.Get(layout.Region,Math.Max(layout.Width,layout.Height),false,ct);
                using var enlarged=layout.Width>layout.Region.W || layout.Height>layout.Region.H
                    ? DesktopZoom.Resample(raw,layout) : null;
                var now=enlarged??raw;
                if (now.Layout!=layout || !layout.Matches(frame.Pixels,now.Pixels,action.X,action.Y) ||
                    action.Kind=="drag" && !layout.Matches(frame.Pixels,now.Pixels,action.ToX!.Value,action.ToY!.Value))
                    return Denied;
            }
            else if (action.Ref!="keyboard" || sample.Focus==null) return Denied;
            trace.Screen(GrantTrace.ScreenStage.Intent);
            var events=FullDesktopInput.Build(action,layout,fg.Shell);
            bool track=action.Kind is "click" or "double_click" &&
                hit!=null && hit.Same(fg) && WindowBatchSource.Trackable(hit);
            var outcome=FullDesktopInput.Inject(events,()=>{
                Preflight();
                if (action.Spatial)
                {
                    var point=layout.Physical(action.X,action.Y);
                    if (hit==null || !hit.Same(ScreenWindow.At(point.X,point.Y)) || !ScreenHint.Hit(point.X,point.Y))
                        throw new InvalidOperationException();
                    if (action.Kind=="drag")
                    {
                        var end=layout.Physical(action.ToX!.Value,action.ToY!.Value);
                        if (!hit.Same(ScreenWindow.At(end.X,end.Y)) || !ScreenHint.Hit(end.X,end.Y))
                            throw new InvalidOperationException();
                    }
                }
                else
                {
                    trace.Screen(GrantTrace.ScreenStage.Keyboard);
                    if (action.Kind=="type" && sample.Editable &&
                        ScreenHint.KeyboardLabel(fg,sample.Focus!,null)!=DesktopTyping.Field)
                        throw new InvalidOperationException();
                    if (action is {Kind:"press", Key:"enter" or "tab"} && sample.Confirmed!=null &&
                        ScreenHint.KeyboardLabel(fg,sample.Focus!,sample.Confirmed)!=DesktopTyping.Confirmed)
                        throw new InvalidOperationException();
                    if (ScreenHint.Focus()!=sample.Focus) throw new InvalidOperationException();
                }
                Preflight();
                trace.Screen(GrantTrace.ScreenStage.Dispatch);
                issued=true;
            },ct);
            if (track && outcome.Status=="verified") clickRecipient=hit;
            if (DesktopTyping.After(fg,sample.Focus,sample.Editable,action,outcome) is { } verified)
            {
                lock (gate)
                    if (!closed && !ct.IsCancellationRequested) pendingType=verified;
            }
            return outcome;
        }
        catch { return issued ? new("unknown") : Denied; }
    }

    public void Dispose()
    {
        lock (gate) { closed=true; pendingType=null; }
        capture.Dispose();
        Take()?.Picture.Dispose();
    }
}

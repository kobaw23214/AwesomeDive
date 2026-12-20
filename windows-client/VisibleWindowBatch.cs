using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Pogo.WindowsClient;

// All identities remain local to this lease. Re-observing can remove a
// confirmed closed or minimized window, never add a new target.
internal sealed class VisibleWindowBatch(WindowBatchSource source,LeaseRequest lease,DesktopLocation shell)
{
    internal const int Limit=16;
    internal string Button=>lease.BatchButton;
    internal sealed record Survey(ScreenWindow[] Candidates,HashSet<nint> Visible,bool Blocked,
        Dictionary<nint,nint>? Tabs=null);
    private readonly List<ScreenWindow> remaining=[];
    private HashSet<nint>? initial;
    private Dictionary<nint,nint>? initialTabs;
    private bool blocked;
    private ScreenWindow? offered;
    private static bool Same(ScreenWindow a,ScreenWindow b)=>a.Same(b) && a.Caption==b.Caption;

    internal Survey Read(CancellationToken ct)
    {
        var survey=source.Read(ct);
        if (!lease.FolderWindows) return survey;
        if (shell.FolderViews(survey.Candidates,ct) is not { } tabs)
            return survey with {Candidates=[],Blocked=true};
        return survey with {Candidates=survey.Candidates.Where(w=>tabs.ContainsKey(w.Handle)).ToArray(),Tabs=tabs};
    }

    private bool SamePage(ScreenWindow window,Survey now)=>!lease.FolderWindows ||
        initialTabs!=null && initialTabs.TryGetValue(window.Handle,out var initialTab) &&
        now.Tabs!=null && now.Tabs.TryGetValue(window.Handle,out var currentTab) && currentTab==initialTab;

    private bool Unchanged(Survey now)=>!now.Blocked && initial!=null && now.Visible.IsSubsetOf(initial) &&
        now.Candidates.Length==remaining.Count && remaining.All(w=>SamePage(w,now) && now.Candidates.Any(x=>Same(w,x)));

    internal (string Status,bool Offer) Observe(Survey before,ScreenWindow? foreground,bool stable,CancellationToken ct)
    {
        offered=null;
        var after=Read(ct);
        if (initial==null)
        {
            initial=before.Visible;
            initialTabs=before.Tabs;
            remaining.AddRange(before.Candidates.Take(Limit));
            blocked=before.Candidates.Length>Limit;
        }
        if (!stable || !Unchanged(before) || !Unchanged(after)) blocked=true;
        if (!blocked && remaining.Count!=0)
        {
            var next=remaining.FirstOrDefault(w=>w.Same(foreground)) ?? remaining[0];
            if (foreground!=null && (!lease.MinimizeWindows || source.CanMinimize(next)) && source.Safe(next,ct)) offered=next;
            else blocked=true;
        }
        if (blocked)
        {
            int count=remaining.Count(w=>SamePage(w,after) && after.Candidates.Any(x=>Same(w,x)));
            return ($"blocked:{count}",false);
        }
        return offered==null ? ("done:0",false) : ($"ready:{remaining.Count}",true);
    }

    private bool Confirmed(ScreenWindow target)=>lease.MinimizeWindows ? source.Minimized(target) : !source.Exists(target);

    internal ActionOutcome Execute(Action preflight,CancellationToken ct,Action verify,CancellationToken receipt)
    {
        var target=offered;
        offered=null;
        if (blocked || target==null) return new("not_executed");
        // Only a positive receipt for this exact operation permits another.
        blocked=true;
        bool attempted=false;
        try
        {
            preflight();
            if (!source.Safe(target,ct) || !Unchanged(Read(ct))) return new("not_executed");
            preflight();
            if (ct.IsCancellationRequested || receipt.IsCancellationRequested || !source.Matches(target) ||
                lease.FolderWindows && (initialTabs==null || !initialTabs.TryGetValue(target.Handle,out var tab) ||
                    !shell.SameTab(target.Handle,tab)))
                return new("not_executed");
            attempted=true;
            if (!(lease.MinimizeWindows ? source.RequestMinimize(target) : source.RequestClose(target)))
                return new("not_executed");
            long end=Environment.TickCount64+1300;
            while (!receipt.IsCancellationRequested && Environment.TickCount64<end)
            {
                verify();
                // A destroyed window cannot confirm a minimize request and
                // an iconic window cannot confirm a close request.
                if (Confirmed(target))
                {
                    if (receipt.WaitHandle.WaitOne(80)) break;
                    verify();
                    if (!Confirmed(target)) break;
                    remaining.Remove(target);
                    blocked=!Unchanged(Read(receipt));
                    verify();
                    if (!receipt.IsCancellationRequested) return new("verified","ui_state");
                    break;
                }
                // During normal shutdown an application can briefly hide or
                // disable its HWND before destroying it. Never treat that
                // transition as success, nor post a second message.
                var now=Read(receipt);
                if (now.Blocked || initial==null || !now.Visible.IsSubsetOf(initial) ||
                    now.Candidates.Any(w=>!SamePage(w,now) || !remaining.Any(original=>Same(original,w))) ||
                    receipt.WaitHandle.WaitOne(60)) break;
            }
            return new("dispatched");
        }
        catch { return new(attempted ? "unknown" : "not_executed"); }
    }
}

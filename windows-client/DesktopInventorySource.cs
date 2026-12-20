using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Window=Pogo.WindowsClient.DesktopInventory.Window;
using Tab=Pogo.WindowsClient.DesktopInventory.Tab;
using Group=Pogo.WindowsClient.DesktopInventory.Group;
using Sample=Pogo.WindowsClient.DesktopInventory.Sample;

namespace Pogo.WindowsClient;

internal partial class DesktopLocation
{
    // Only registered views whose top-level owner passed the desktop
    // survey. The Shell item's display name is not its URL or filesystem
    // path. Never enumerate child items, resolve a path or change a tab.
    internal Dictionary<nint,List<string>> OpenViews(IReadOnlyDictionary<nint,Window> windows,
        CancellationToken ct,ref bool complete)
    {
        Dictionary<nint,List<string>> views=[];
        object? shell=null,collection=null;
        try
        {
            shell=Shell();
            collection=((dynamic)shell).Windows();
            int count=((dynamic)collection).Count;
            if (count<0 || count>128) throw new InvalidOperationException();
            for (int i=0;i<count;i++)
            {
                ct.ThrowIfCancellationRequested();
                object? item=null,doc=null;
                try
                {
                    item=((dynamic)collection).Item(i);
                    nint hwnd=checked((nint)(long)((dynamic)item).HWND);
                    if (hwnd==0) { complete=false; continue; }
                    if (!windows.ContainsKey(hwnd)) continue;
                    doc=((dynamic)item).Document;
                    if (doc==null) { complete=false; continue; }
                    if (!FolderDocument(doc)) continue;
                    if (!views.TryGetValue(hwnd,out var pages)) views[hwnd]=pages=[];
                    string? name=null;
                    try { name=(string?)((dynamic)item).LocationName; }
                    catch { /* A virtual view can expose only a folder title. */ }
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        object? folder=null;
                        try
                        {
                            folder=((dynamic)doc).Folder;
                            name=(string?)((dynamic)folder).Title;
                        }
                        finally { Release(folder); }
                    }
                    pages.Add(name??"");
                }
                catch { complete=false; }
                finally { Release(doc); Release(item); }
            }
            if ((int)((dynamic)collection).Count!=count) throw new InvalidOperationException();
            return views;
        }
        finally { Release(collection); Release(shell); }
    }
}

// No per-application rules. The OS identifies window ownership and virtual
// desktop membership. Only the scoped Shell/Tab APIs classify their views.
internal static class DesktopInventorySource
{
    private static Dictionary<nint,Window> Candidates(WindowBatchSource.IVirtualDesktopManager manager,
        CancellationToken ct,ref bool complete)
    {
        Dictionary<nint,Window> found=[];
        const int child=0x40000000, caption=0xc00000, systemMenu=0x80000;
        const int tool=0x80, noActivate=0x08000000, appWindow=0x40000;
        bool partial=false;
        int seen=0;
        bool ok=Native.EnumWindows((hwnd,unused)=>
        {
            try
            {
                if (ct.IsCancellationRequested || ++seen>2048 || found.Count>=128) return false;
                if (!Native.IsWindowVisible(hwnd) || Native.GetAncestor(hwnd,2)!=hwnd ||
                    Native.GetWindow(hwnd,4)!=0) return true;
                int ex=Native.GetWindowLong(hwnd,-20),style=Native.GetWindowLong(hwnd,-16);
                if ((ex&(tool|noActivate))!=0 || (style&child)!=0 ||
                    (style&(caption|systemMenu))==0 && (ex&appWindow)==0) return true;
                if (Native.DwmGetWindowAttribute(hwnd,14,out uint hidden,sizeof(uint))!=0 ||
                    manager.IsWindowOnCurrentVirtualDesktop(hwnd,out bool current)!=0)
                {partial=true;return true;}
                if (hidden!=0 || !current) return true;
                var window=ScreenWindow.Read(hwnd,out var status,allowMinimized:true);
                if (window==null)
                {
                    // Never infer that an inaccessible window is a user
                    // folder. Omit it and avoid claiming an exhaustive count.
                    if (status is not (WindowStatus.OwnProcess or WindowStatus.Hidden)) partial=true;
                    return true;
                }
                found[hwnd]=new(window,Native.IsIconic(hwnd));
                return true;
            }
            catch { partial=true; return true; }
        },0);
        if (!ok) throw new InvalidOperationException();
        complete &= !partial;
        return found;
    }

    // A minimized window is expected to have off-screen TabItems. Query
    // only tab metadata, never document text, paths, values or item rows.
    private static Tab[]? TabStrip(Window window,bool wantTabs)
    {
        var root=AutomationElement.FromHandle(window.Owner.Handle);
        if (root.Current.ProcessId!=window.Owner.Pid ||
            root.FindFirst(TreeScope.Descendants,new PropertyCondition(AutomationElement.IsPasswordProperty,true))!=null)
            return null;
        if (!wantTabs) return [];
        var strips=root.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Tab));
        if (strips.Count>1) throw new InvalidOperationException();
        var host=strips.Count==1 ? strips[0] : root;
        var cache=new CacheRequest {TreeScope=TreeScope.Element, AutomationElementMode=AutomationElementMode.None};
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.IsPasswordProperty);
        cache.Add(SelectionItemPattern.IsSelectedProperty);
        AutomationElementCollection pages;
        using (cache.Activate())
            pages=host.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.TabItem));
        if (pages.Count>48 || pages.Count==0 && strips.Count==1) throw new InvalidOperationException();
        List<Tab> result=[];
        foreach (AutomationElement page in pages)
        {
            var v=page.Cached;
            if (v.IsPassword || !DesktopInventory.Safe(v.Name)) return null;
            bool selected=page.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty,true) is true;
            result.Add(new(v.Name,selected));
        }
        return result.ToArray();
    }


    // Run UIA on independent MTA workers. A stalled provider can take up
    // one slot but cannot serialize all other windows or spawn unbounded
    // replacement tasks on subsequent observations.
    private static readonly SemaphoreSlim slots=new(4,4);
    private sealed record Probe(Tab[]? Tabs);
    private static Probe?[] Inspect(Window[] targets,bool wantTabs,CancellationToken ct)
    {
        Probe?[] result=new Probe?[targets.Length];
        List<Task> jobs=[];
        int next=-1;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(320);
        var token=deadline.Token;
        for(int i=0;i<Math.Min(targets.Length,4) && slots.Wait(0);i++)
            jobs.Add(Task.Run(()=>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        int index=Interlocked.Increment(ref next);
                        if (index>=targets.Length) break;
                        try
                        {
                            var value=new Probe(TabStrip(targets[index],wantTabs));
                            if (!token.IsCancellationRequested) Volatile.Write(ref result[index],value);
                        }
                        catch { /* No UIA claim for this particular view. */ }
                    }
                }
                finally { slots.Release(); }
            }));
        if (jobs.Count>0) Task.WaitAll(jobs.ToArray(),325,ct);
        deadline.Cancel();
        return result;
    }

    // Only a corroborated single registered view can survive a missing
    // UIA sample. It identifies the current page, not a complete tab list.
    private static bool SameDisplay(string title,string name) =>
        title==name || title.StartsWith(name+" - ",StringComparison.Ordinal) ||
        title.StartsWith(name+" — ",StringComparison.Ordinal);

    internal static Sample Read(string scope,DesktopLocation source,CancellationToken ct)
    {
        var manager=WindowBatchSource.OpenManager();
        try
        {
            if (!Native.Interactive()) throw new InvalidOperationException();
            bool complete=true;
            var windows=Candidates(manager,ct,ref complete);
            DesktopLocation? shell=scope=="folders" ? source : null;
            var folders=shell?.OpenViews(windows,ct,ref complete);
            var targets=windows.Values.Where(w=>folders==null || folders.ContainsKey(w.Owner.Handle)).ToArray();
            var probes=Inspect(targets,scope!="windows",ct);

            // Window handles can be recycled and virtual desktops can
            // switch during a provider call. Recheck each returned group.
            var latest=Candidates(manager,ct,ref complete);
            if (!Native.Interactive()) return new([],false);
            var current=shell?.OpenViews(latest,ct,ref complete);
            if (current?.Count!=folders?.Count || folders==null && windows.Count!=latest.Count) complete=false;
            List<Group> groups=[];
            for (int i=0;i<targets.Length;i++)
            {
                ct.ThrowIfCancellationRequested();
                var w=targets[i];
                nint key=w.Owner.Handle;
                if (!latest.TryGetValue(key,out var now) || !w.Owner.Same(now.Owner) ||
                    now.Owner.Caption!=w.Owner.Caption || now.Minimized!=w.Minimized ||
                    folders!=null && (!current!.TryGetValue(key,out var names) || !names.SequenceEqual(folders[key])))
                {complete=false;continue;}
                var probe=Volatile.Read(ref probes[i]);
                var tabs=probe?.Tabs;
                // A positive credential or unsafe metadata result is
                // different from an unavailable optional provider.
                if (probe!=null && tabs==null) {complete=false;continue;}
                if (folders!=null)
                {
                    var pages=folders[key];
                    tabs=DesktopInventory.Reconcile(pages,tabs);
                    if (tabs==null)
                    {
                        complete=false;
                        if (pages.Count==1 && DesktopInventory.Safe(pages[0]) && SameDisplay(w.Owner.Caption,pages[0]))
                            groups.Add(new(w,[new(pages[0],true)]));
                        continue;
                    }
                }
                if (tabs==null) {complete=false;continue;}
                if (tabs.Length==0)
                    groups.Add(new(w,[new(w.Owner.Caption,scope=="windows")],scope=="tabs"));
                else groups.Add(new(w,tabs));
            }
            return new(groups,complete);
        }
        finally { if (OperatingSystem.IsWindows() && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager); }
    }
}

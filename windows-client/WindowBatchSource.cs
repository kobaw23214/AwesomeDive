using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Pogo.WindowsClient;

// Only post WM_CLOSE or an ordinary window state request to an eligible,
// previously bound window. Never send a key or invoke a confirmation.
internal sealed class WindowBatchSource
{
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd,uint flags);
    [DllImport("user32.dll",EntryPoint="PostMessageW")] private static extern bool PostMessage(nint hwnd,uint message,nint w,nint l);
    [ComImport,Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(nint hwnd,[MarshalAs(UnmanagedType.Bool)] out bool current);
    }
    private static readonly Guid ManagerId=new("AA509086-5CA9-4C25-8F95-589D3C07B48A");

    internal static IVirtualDesktopManager OpenManager() =>
        (IVirtualDesktopManager)Activator.CreateInstance(Type.GetTypeFromCLSID(ManagerId,true)!)!;

    private static bool Visible(nint hwnd)
    {
        const int tool=0x80,noActivate=0x08000000,child=0x40000000;
        return Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) && Native.GetAncestor(hwnd,2)==hwnd &&
            (Native.GetWindowLong(hwnd,-20)&(tool|noActivate))==0 &&
            (Native.GetWindowLong(hwnd,-16)&child)==0 && MonitorFromWindow(hwnd,0)!=0 &&
            Native.DwmGetWindowAttribute(hwnd,14,out uint cloaked,sizeof(uint))==0 && cloaked==0;
    }

    private static bool Ordinary(nint hwnd)
    {
        const int caption=0xc00000,systemMenu=0x80000;
        return (Native.GetWindowLong(hwnd,-16)&(caption|systemMenu))==(caption|systemMenu) &&
            Native.IsWindowEnabled(hwnd) && Native.GetWindow(hwnd,4)==0 && Native.GetLastActivePopup(hwnd)==hwnd &&
            !IsHungAppWindow(hwnd) && Native.Class(hwnd)!="#32770" && ScreenWindow.Focusable(hwnd);
    }

    internal VisibleWindowBatch.Survey Read(CancellationToken ct)
    {
        List<ScreenWindow> targets=[];
        HashSet<nint> visible=[];
        bool blocked=false;
        IVirtualDesktopManager? manager=null;
        try
        {
            manager=OpenManager();
            bool complete=Native.EnumWindows((hwnd,unused)=>
            {
                try
                {
                    if (ct.IsCancellationRequested || visible.Count>512) return false;
                    if (!Visible(hwnd)) return true;
                    string kind=Native.Class(hwnd);
                    if (ScreenWindow.DesktopChrome(kind)) return true;
                    if (manager.IsWindowOnCurrentVirtualDesktop(hwnd,out bool current)!=0) return false;
                    if (!current) return true;
                    // Retain the mere presence of excluded surfaces, too. A
                    // newly visible dialog must stop this lease, not become
                    // a candidate under another owner's previous grant.
                    visible.Add(hwnd);
                    if (kind=="#32770" || !Native.IsWindowEnabled(hwnd) ||
                        Native.GetLastActivePopup(hwnd)!=hwnd)
                    {
                        blocked=true;
                        return true;
                    }
                    if (Ordinary(hwnd) && ScreenWindow.Read(hwnd,out _) is { } window &&
                        !string.IsNullOrWhiteSpace(window.Caption))
                        targets.Add(window);
                    return true;
                }
                catch { return false; }
            },0);
            blocked|=!complete;
        }
        catch { blocked=true; }
        finally { if (manager!=null) Marshal.ReleaseComObject(manager); }
        return new(targets.ToArray(),visible,blocked);
    }

    internal bool Matches(ScreenWindow target)=>Visible(target.Handle) && Ordinary(target.Handle) &&
        ScreenWindow.Read(target.Handle,out _) is { } current && current.Same(target) && current.Caption==target.Caption;

    // A provider timeout never grants access. At most one read can remain
    // in the OS; dispatch runs on the live lease thread only.
    private static int scanning;
    internal bool Safe(ScreenWindow target,CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref scanning,1,0)!=0) return false;
        var scan=Task.Run(()=>
        {
            try
            {
                if (ct.IsCancellationRequested || !Matches(target)) return false;
                var root=AutomationElement.FromHandle(target.Handle);
                if (root.Current.ProcessId!=target.Pid || root.Current.IsOffscreen || !root.Current.IsEnabled ||
                    ScreenHint.Sensitive(root) ||
                    root.TryGetCurrentPattern(WindowPattern.Pattern,out var pattern) &&
                    pattern is WindowPattern window && window.Current.IsModal) return false;
                return root.FindFirst(TreeScope.Descendants,new AndCondition(
                    new PropertyCondition(AutomationElement.IsOffscreenProperty,false),
                    new PropertyCondition(AutomationElement.IsPasswordProperty,true)))==null;
            }
            catch { return false; }
            finally { Interlocked.Exchange(ref scanning,0); }
        });
        return scan.Wait(300,ct) && scan.Result;
    }
    // Only remember ordinary root windows. A transient menu or popover
    // disappearing after an item is selected must not stop navigation.
    internal static bool Trackable(ScreenWindow target) =>
        !ScreenWindow.DesktopChrome(Native.Class(target.Handle)) && Visible(target.Handle) && Ordinary(target.Handle);

    internal static bool Destroyed(ScreenWindow target)
    {
        // Failure to inspect, a minimized window, or a changed foreground
        // alone do not mean that an application window was destroyed.
        if (!IsWindow(target.Handle)) return true;
        if (Native.GetWindowThreadProcessId(target.Handle,out int pid)!=0 && pid!=target.Pid) return true;
        return ScreenWindow.Read(target.Handle,out _,true) is { } current && !target.Same(current);
    }

    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    internal WindowTransition.State Inspect(ScreenWindow window,string kind)
    {
        if (!Exists(window)) return kind=="window_close" ? WindowTransition.State.Confirmed : WindowTransition.State.Blocked;
        // The target may hide itself while processing WM_CLOSE. Wait for
        // actual destruction without ever dispatching again or touching a
        // Save dialog (which keeps the owner alive).
        if (kind=="window_close") return WindowTransition.State.Pending;
        if (window.IsMinimized) return kind=="window_minimize" ? WindowTransition.State.Confirmed : WindowTransition.State.Blocked;
        // A disabled parent or new modal dialog (including Save) is not
        // success and must not receive any input from this operation.
        if (!Matches(window)) return WindowTransition.State.Blocked;
        if (kind=="window_maximize" && IsZoomed(window.Handle)) return WindowTransition.State.Confirmed;
        return WindowTransition.State.Pending;
    }

    internal bool Request(ScreenWindow window,string kind) => kind switch
    {
        "window_close" => RequestClose(window),
        "window_minimize" => RequestMinimize(window),
        "window_maximize" => (Native.GetWindowLong(window.Handle,-16)&0x10000)!=0 &&
            PostMessage(window.Handle,0x0112,0xF030,0), // WM_SYSCOMMAND / SC_MAXIMIZE
        _ => false
    };

    internal bool Exists(ScreenWindow target)=>IsWindow(target.Handle);
    internal bool RequestClose(ScreenWindow target)=>PostMessage(target.Handle,0x0010,0,0);
    internal bool CanMinimize(ScreenWindow target)=>(Native.GetWindowLong(target.Handle,-16)&0x20000)!=0;
    internal bool RequestMinimize(ScreenWindow target)=>CanMinimize(target) &&
        PostMessage(target.Handle,0x0112,0xF020,0); // WM_SYSCOMMAND / SC_MINIMIZE
    internal bool Minimized(ScreenWindow target)=>target.IsMinimized;
}

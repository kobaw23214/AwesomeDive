using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// The only wire handle is the session's one-frame, anonymous invoke ref.
// Letter, mount identity and Shell tab binding never come from a model.
internal partial class DesktopLocation
{
    internal sealed record Root(char Letter,string Device,Guid Volume,uint Serial)
    {
        internal string Label=>"Location · "+Letter+":";
    }
    internal sealed record Page(nint Tab,Root Location);

    [DllImport("kernel32.dll")] private static extern uint GetLogicalDrives();
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern uint QueryDosDevice(string name,StringBuilder path,int count);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root,StringBuilder name,int count);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern uint GetDriveType(string root);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern bool GetVolumeInformation(string root,nint label,int size,out uint serial,
        out uint component,out uint flags,nint system,int capacity);
    [DllImport("kernel32.dll")] private static extern bool SetThreadErrorMode(uint mode,out uint prior);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent,nint after,string kind,string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [StructLayout(LayoutKind.Sequential,Size=44)]
    private struct Placement { internal int Length,Flags,Show; }
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd,ref Placement placement);

    internal virtual string? WindowState(nint hwnd)
    {
        Placement placement=new(){Length=Marshal.SizeOf<Placement>()};
        if (!GetWindowPlacement(hwnd,ref placement) || Native.IsIconic(hwnd)) return null;
        return (placement.Show,IsZoomed(hwnd)) switch {
            (3,true)=>"Maximized", (1,false)=>"Normal", _=>null
        };
    }

    protected virtual uint DriveMask()=>GetLogicalDrives();
    protected virtual string? DeviceName(string name)
    {
        var path=new StringBuilder(1024);
        return QueryDosDevice(name,path,path.Capacity)==0 ? null : path.ToString();
    }

    // Query the DOS namespace before doing any filesystem-related work.
    // Reject SUBST, redirectors, removable devices and unknown mappings.
    internal static bool LocalDevice(string path)
    {
        const string prefix=@"\Device\HarddiskVolume";
        if (!path.StartsWith(prefix,StringComparison.Ordinal) || path.Length<=prefix.Length ||
            path.Length>prefix.Length+10) return false;
        foreach (char c in path.AsSpan(prefix.Length)) if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    protected virtual Root? Resolve(char drive,string device)
    {
        const uint fixedDisk=3, failCriticalErrors=1;
        if (!SetThreadErrorMode(failCriticalErrors,out uint prior)) return null;
        try
        {
            var buffer=new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPoint(drive+@":\",buffer,buffer.Capacity)) return null;
            string volume=buffer.ToString();
            if (volume.Length!=49 || !volume.StartsWith(@"\\?\Volume{",StringComparison.Ordinal) ||
                !volume.EndsWith(@"}\",StringComparison.Ordinal) ||
                !Guid.TryParseExact(volume.AsSpan(11,36),"D",out var id) || id==Guid.Empty ||
                DeviceName(volume[4..^1])!=device || GetDriveType(volume)!=fixedDisk ||
                !GetVolumeInformation(volume,0,0,out uint serial,out _,out _,0,0)) return null;
            return new(drive,device,id,serial);
        }
        finally { SetThreadErrorMode(prior,out _); }
    }

    private Root? Lookup(char drive)
    {
        if (!char.IsAsciiLetterUpper(drive) || DeviceName(drive+":") is not { } device ||
            !LocalDevice(device)) return null;
        var root=Resolve(drive,device);
        return root!=null && DeviceName(drive+":")==device ? root : null;
    }

    private static int scanning,reading;
    internal Task<Root[]> Scan(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref scanning,1,0)!=0) return Task.FromResult(Array.Empty<Root>());
        return Task.Run(() =>
        {
            List<Root> roots=[];
            try
            {
                uint mask=DriveMask();
                for (char c='A';c<='Z' && !ct.IsCancellationRequested;c++)
                    if ((mask & (1u<<(c-'A')))!=0 && Lookup(c) is { } root) roots.Add(root);
            }
            catch { /* Missing optional entries do not block pixel capture. */ }
            finally { Interlocked.Exchange(ref scanning,0); }
            return roots.ToArray();
        });
    }

    // Observe one visible Shell page only. Neither a background tab nor an
    // item in the navigation tree proves the foreground's current folder.
    protected virtual nint Tab(nint hwnd)
    {
        const string kind="ShellTabWindowClass";
        nint child=FindWindowEx(hwnd,0,kind,null);
        return child!=0 && Native.IsWindowVisible(child) && Native.GetAncestor(child,2)==hwnd &&
            FindWindowEx(hwnd,child,kind,null)==0 ? child : 0;
    }

    [ComImport,Guid("E7A1AF80-4D96-11CF-960C-0080C7F4EE85"),InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellFolderViewDual { }
    protected virtual bool FolderDocument(object document)=>document is IShellFolderViewDual;
    protected virtual bool HasTab(nint hwnd)=>FindWindowEx(hwnd,0,"ShellTabWindowClass",null)!=0;

    // Shell registration plus the document's interface, never application
    // names, titles, paths or a folder's contents. A second tab, an unknown
    // Shell host or a changing page invalidates the complete batch.
    private Dictionary<nint,nint>? ReadFolders(ScreenWindow[] candidates,CancellationToken ct)
    {
        var allowed=new HashSet<nint>();
        foreach (var window in candidates) allowed.Add(window.Handle);
        Dictionary<nint,nint> found=[];
        object? shell=null,windows=null;
        try
        {
            shell=Shell();
            windows=((dynamic)shell).Windows();
            int count=((dynamic)windows).Count;
            if (count is <0 or >128) return null;
            for (int i=0;i<count;i++)
            {
                if (ct.IsCancellationRequested) return null;
                object item=((dynamic)windows).Item(i);
                object? document=null;
                try
                {
                    nint hwnd=checked((nint)(long)((dynamic)item).HWND);
                    if (!allowed.Contains(hwnd)) continue;
                    if (found.ContainsKey(hwnd)) return null;
                    document=((dynamic)item).Document;
                    if (document==null) return null;
                    if (!FolderDocument(document)) continue;
                    nint child=Tab(hwnd);
                    if (child==0) return null;
                    found.Add(hwnd,child);
                }
                finally { Release(document); Release(item); }
            }
            foreach (nint hwnd in allowed)
                if (found.TryGetValue(hwnd,out var tab) ? Tab(hwnd)!=tab : HasTab(hwnd)) return null;
            return !ct.IsCancellationRequested && (int)((dynamic)windows).Count==count ? found : null;
        }
        finally { Release(windows); Release(shell); }
    }

    internal Dictionary<nint,nint>? FolderViews(ScreenWindow[] candidates,CancellationToken ct)
    {
        if (candidates.Length==0) return [];
        if (Interlocked.CompareExchange(ref reading,1,0)!=0) return null;
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=budget.Token;
        Dictionary<nint,nint>? result=null;
        try
        {
            var thread=Sta(()=>
            {
                try { result=ReadFolders(candidates,token); }
                catch { /* Shell access can be unavailable across integrity levels. */ }
                finally { Interlocked.Exchange(ref reading,0); }
            });
            thread.Start();
            return thread.Join(350) && !ct.IsCancellationRequested ? result : null;
        }
        finally { budget.Cancel(); }
    }

    internal bool SameTab(nint hwnd,nint tab)=>tab!=0 && Tab(hwnd)==tab;

    protected virtual object Shell()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("13709620-C279-11CE-A49E-444553540000"),true)!)!;
    }

    private static void Release(object? value)
    {
        if (!OperatingSystem.IsWindows() || value==null || !Marshal.IsComObject(value)) return;
        try { Marshal.ReleaseComObject(value); }
        catch (InvalidComObjectException) { }
    }

    internal static char? RootLetter(string? url)
    {
        // Strict, literal local-root URL. Never resolve or normalize browser
        // strings, consult a server share or inspect any folder contents.
        if (url is not {Length:11} || !url.StartsWith("file:///",StringComparison.OrdinalIgnoreCase) ||
            !char.IsAsciiLetter(url[8]) || url[9]!=':' || url[10]!='/') return null;
        return char.ToUpperInvariant(url[8]);
    }

    private Page? ReadPage(ScreenWindow owner,nint tab,CancellationToken ct)
    {
        object? shell=null, windows=null;
        try
        {
            if (ct.IsCancellationRequested || !owner.IsCurrent) return null;
            shell=Shell();
            windows=((dynamic)shell).Windows();
            int count=((dynamic)windows).Count;
            if (count is <1 or >64) return null;
            Root? location=null;
            for (int i=0;i<count;i++)
            {
                if (ct.IsCancellationRequested) return null;
                object item=((dynamic)windows).Item(i);
                try
                {
                    if ((long)((dynamic)item).HWND!=owner.Handle.ToInt64()) continue;
                    if (location!=null || !owner.IsCurrent || Tab(owner.Handle)!=tab ||
                        RootLetter((string?)((dynamic)item).LocationURL) is not char drive ||
                        Lookup(drive) is not { } root) return null;
                    location=root;
                }
                finally { Release(item); }
            }
            return location!=null && (int)((dynamic)windows).Count==count && owner.IsCurrent &&
                Tab(owner.Handle)==tab && !ct.IsCancellationRequested ? new Page(tab,location) : null;
        }
        finally { Release(windows); Release(shell); }
    }

    private static Thread Sta(ThreadStart body)
    {
        var thread=new Thread(body){IsBackground=true,Name="Pogo Dive Shell"};
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        return thread;
    }

    internal Page? Current(ScreenWindow owner,CancellationToken ct)
    {
        nint tab=Tab(owner.Handle);
        if (tab==0 || Interlocked.CompareExchange(ref reading,1,0)!=0) return null;
        Page? page=null;
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=budget.Token;
        try
        {
            var thread=Sta(() =>
            {
                try { page=ReadPage(owner,tab,token); }
                catch { /* A denied Shell interface is not proof of location. */ }
                finally { Interlocked.Exchange(ref reading,0); }
            });
            thread.Start();
            return thread.Join(95) && !ct.IsCancellationRequested ? page : null;
        }
        finally { budget.Cancel(); }
    }

    internal virtual bool Enabled(nint hwnd)=>IsWindowEnabled(hwnd);
    internal ActionOutcome Open(Root target,ScreenWindow owner,Action preflight,CancellationToken ct)
    {
        // No pending Shell call may start after a timed-out preflight. Once
        // dispatch wins, an exception or a late return is always unconfirmed.
        int state=0;
        ActionOutcome result=new("not_executed");
        var thread=Sta(() =>
        {
            object? shell=null;
            try
            {
                if (ct.IsCancellationRequested || !owner.IsCurrent) return;
                shell=Shell();
                if (Lookup(target.Letter)!=target || !Enabled(owner.Handle)) return;
                preflight();
                if (ct.IsCancellationRequested || DeviceName(target.Letter+":")!=target.Device ||
                    !owner.IsCurrent || !Enabled(owner.Handle) || ct.IsCancellationRequested ||
                    Interlocked.CompareExchange(ref state,1,0)!=0) return;
                ((dynamic)shell).Explore(target.Letter+@":\");
                // IShellDispatch accepted a folder navigation. Actual arrival
                // requires a fresh observation, never this API return alone.
                result=new("verified","application_receipt");
            }
            catch { if (Volatile.Read(ref state)==1) result=new("unknown"); }
            finally { Release(shell); }
        });
        thread.Start();
        if (thread.Join(1600)) return result;
        return Interlocked.CompareExchange(ref state,2,0)==0 ? new("not_executed") : new("unknown");
    }
}

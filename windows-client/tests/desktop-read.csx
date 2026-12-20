using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// This stand-in for the platform PNG encoder records the exact pixels it
// was given, including any redactions. No fixture images are written.
namespace System.Drawing.Imaging
{
    internal enum PixelFormat { Format32bppRgb }
    internal enum ImageFormat { Png }
}
namespace System.Drawing
{
    internal sealed class Bitmap(int w,int h,int stride,Imaging.PixelFormat format,nint pixels) : IDisposable
    {
        public static bool Fail;
        public void Save(Stream stream,Imaging.ImageFormat output)
        {
            if (Fail || stride!=w*4 || format!=Imaging.PixelFormat.Format32bppRgb) throw new IOException();
            var bytes=new byte[stride*h];
            Marshal.Copy(pixels,bytes,0,bytes.Length);
            stream.Write(bytes);
        }
        public void Dispose() { }
    }
}

namespace Pogo.WindowsClient
{
internal static class UiProbe { internal static string Id()=>Guid.NewGuid().ToString("N"); }
internal sealed class RealtimeCapture
{
    internal record Timing(TimeSpan Queue, TimeSpan Describe, TimeSpan Capture, TimeSpan Encode, TimeSpan Audit);
}
internal record DesktopReport(int X,int Y,uint Width,uint Height,uint Reason=0,uint Events=0,uint Prior=0);
internal struct DesktopHint { }
internal sealed class DesktopEvents : IDisposable
{
    internal bool Available=>false;
    internal int Drain(DesktopHint[] hints)=>0;
    public void Dispose() { }
}
internal sealed class DesktopSampler : IDisposable
{
    internal sealed class ProtectedContentException : InvalidOperationException { }
    internal static int Opens, Copies, Failures;
    internal static volatile bool Masked, Lost;
    internal static int BadPolls;
    internal static Action? OnCopy;
    internal DesktopSampler(bool full)
    {
        if (!full) throw new Exception("wrong scope");
        Interlocked.Increment(ref Opens);
    }
    internal static bool Large;
    internal DesktopReport Poll(DesktopHint[] hints,int n)
    {
        if (Masked || Lost)
        {
            Interlocked.Increment(ref BadPolls);
            if (Masked) throw new ProtectedContentException();
            throw new InvalidOperationException();
        }
        return Large ? new(-32,-16,640,384) : new(-32,-16,128,64);
    }
    internal void CopyDesktop(int[] pixels, int width,int height,int x,int y,int w,int h)
    {
        Interlocked.Increment(ref Copies);
        Array.Fill(pixels,0x45321);
        if (Failures>0) { Failures--; throw new InvalidOperationException(); }
        OnCopy?.Invoke();
    }
    public void Dispose() { }
}
internal static class Native
{
    internal static nint Foreground;
    internal static int Owner=7, Polls;
    internal static bool Complete=true;
    internal static nint[] Visible=[1,2];
    internal static nint GetForegroundWindow()
    {
        Interlocked.Increment(ref Polls);
        return Volatile.Read(ref Foreground);
    }
    internal static uint GetWindowThreadProcessId(nint hwnd,out int pid)
    {
        pid=Volatile.Read(ref Owner);
        return 8;
    }
    internal static bool EnumWindows(Func<nint,nint,bool> callback,nint param)=>
        Complete && Visible.All(h=>callback(h,param));
    internal static nint[] Children=[];
    internal static uint Dpi=96;
    internal static int? TopIndex=0;
    internal static int XOffset;
    internal static int ChildShift;
    internal delegate void WinEvent(nint registration,uint kind,nint hwnd,
        int objectId,int childId,uint thread,uint time);
    internal static WinEvent? ScrollEvent;
    internal static nint SetWinEventHook(uint first,uint last,nint module,WinEvent callback,
        uint process,uint thread,uint flags)
    {
        if(first!=0x8015 || first!=last || process!=7 || module!=0 || thread!=0 || flags!=2)
            throw new Exception("expected a process-only, out-of-context content scroll subscription");
        ScrollEvent=callback;
        return 70;
    }
    internal static bool UnhookWinEvent(nint registration)
    {
        ScrollEvent=null;
        return registration==70;
    }
    internal static uint GetDpiForWindow(nint h)=>Dpi;
    internal static bool EnumChildWindows(nint root,Func<nint,nint,bool> callback,nint param)=>
        root != 0 && Children.All(h=>callback(h,param));
    internal static int? ScrollPosition(nint h,int axis)=>h==8008 && axis==1 ? TopIndex : XOffset;
    internal static uint Affinity = 0x11;
    internal static bool GetWindowDisplayAffinity(nint h,out uint value) { value=Affinity; return h==4; }
    internal static bool IsWindowVisible(nint h)=>true;
    internal static bool Opaque;
    internal static RectI Bounds=new(-30,-14,-15,0);
    internal static bool NoBounds;
    internal static int GetWindowLong(nint h,int index)=>h==8008 && index==-16 ? 0x00300000 : Opaque ? 0 : 0x80000;
    internal static bool GetClientRect(nint h,out RectI r) {r=new(0,0,160,120);return true;}
    internal static bool ClientToScreen(nint h,ref Pt p) {p=new(){X=-60,Y=-45};return true;}
    internal static nint Minimized;
    internal static bool IsIconic(nint h)=>Minimized==h;
    internal static nint GetWindow(nint h,int mode)=>0;
    internal static bool Interactive()=>true;
    internal static int DwmGetWindowAttribute(nint hwnd,int attr,out uint hidden,int size)
    {
        hidden=hwnd==5?1u:0u;
        return 0;
    }
    internal record struct RectI(int Left,int Top,int Right,int Bottom);
    internal static bool GetWindowRect(nint h,out RectI r)
    {
        r=h==4 ? new(10,5,20,20) : h==8008 ? new(1,ChildShift,28,19+ChildShift) : Bounds;
        return h!=3 || !NoBounds;
    }
    internal struct Pt {internal int X,Y;}
    internal static nint WindowFromPoint(Pt p)=>Foreground;
    internal static nint GetAncestor(nint h,int flags)=>h==8008 && flags==2 ? 1 : h;
}
internal enum WindowStatus { Unknown, Allowed, NoForeground, Hidden, OwnProcess, Protected,
    Sensitive, Blocked, ViewOnly, OtherSession, OtherUser, Elevated, Unavailable }
internal record ScreenWindow(nint Handle,string ProcessName,string Caption)
{
    internal sealed record ElevatedIdentity(nint Handle,int Pid,uint Thread,long Started,
        string WindowClass,ScreenRegion Region,string Name);
    internal static ElevatedIdentity? Elevated;
    internal static ElevatedIdentity? ElevatedForeground()=>Native.Foreground==Elevated?.Handle ? Elevated : null;
    internal static bool Candidates=true;
    internal static int Activations;
    internal static WindowStatus Background=WindowStatus.Elevated;
    internal int Pid=>7;
    internal static bool SensitiveLabel(string text)=>text.Contains("secret");
    internal static ScreenWindow? Read(nint h,out WindowStatus status,bool allowMinimized)=>Read(h,out status);
    internal static ScreenWindow? Read(nint h,out WindowStatus status)
    {
        status=h switch {0=>WindowStatus.NoForeground, 3 or 5=>Background, 4=>WindowStatus.OwnProcess, _=>WindowStatus.Allowed};
        return status==WindowStatus.Allowed ? new(h,"app","TITLE") : null;
    }
    internal static ScreenWindow? Current(out WindowStatus status)=>Read(Native.Foreground,out status);
    internal bool IsCurrent=>Native.Foreground==Handle;
    internal bool Same(ScreenWindow? other)=>other?.Handle==Handle;
    internal bool Shell=>false;
    internal static string Short(string s,int limit=84)=>s;
    internal static ScreenRegion Rect=new(0,0,40,35);
    internal ScreenRegion? Region=>Rect;
    internal static ScreenWindow? At(int x,int y)=>Current(out _);
    internal static List<ScreenWindow> Others(nint h)=>Candidates && h!=2 ? [new(2,"other","OTHER_TITLE")] : [];
    internal ActionOutcome Focus(Action check,CancellationToken ct)
    {
        check(); Activations++; Native.Foreground=Handle;
        return new("verified","ui_state");
    }
}
internal readonly record struct ScreenLayer(ScreenWindow? Owner,ScreenRegion Box);
internal sealed class DesktopAnchors : IDisposable
{
    internal static int Count;
    internal static DesktopAnchors? Start(ScreenLayer[] layers,CancellationToken ct)=>Count>0 && layers.Length>0?new():null;
    internal IEnumerable<DesktopNode> Project(ScreenLayout layout,FullDesktopPrivacy privacy,CancellationToken ct) =>
        Enumerable.Range(0,Count).Select(i=>new DesktopNode(UiProbe.Id(),"Text","Dock · Button: "+i,[],Bounds:[1,2,4,4]));
    public void Dispose(){}
}
internal static class DesktopMonitor {internal static string? Read(nint h)=>"Windowed";}
internal record ScreenHint(string Role,string Name,ScreenRegion Region,string? State=null)
{
    internal sealed class SensitiveFocusException : InvalidOperationException { }
    internal static Func<string?> Probe=()=>"id";
    internal static List<ScreenHint> Hints=[new("Button","hint",new(-30,-14,10,10))];
    internal static DesktopStatusCount? Count;
    internal static TaskCompletionSource<DesktopStatusCount?>? Delayed;
    internal static Task<DesktopStatusCount?> ReadStatus(ScreenWindow fg,ScreenLayout layout,FullDesktopPrivacy privacy,CancellationToken ct)=>
        Delayed?.Task ?? Task.FromResult(Count);
    internal static string? Focus()=>Probe();
    internal static string? QueryFocus()=>Probe();
    internal static string KeyboardLabel(ScreenWindow owner,string id,DesktopTyping? typed)=>DesktopTyping.Field;
    internal static bool Hit(int x,int y)=>true;
    internal static bool PasswordForm;
    internal static Task<List<ScreenHint>?> Scan(ScreenWindow fg,CancellationToken ct,bool localRows=false)=>
        Task.FromResult<List<ScreenHint>?>(PasswordForm ? null : Hints);
}
internal record ScreenProgram(string Name)
{
    internal static int Launches;
    internal static bool Throw;
    internal static Action? OnStart;
    internal ActionOutcome Start(Action check,CancellationToken ct,Action verify,CancellationToken receipt)
    {
        check(); ct.ThrowIfCancellationRequested(); Launches++;
        if (Throw) throw new Exception("lost receipt");
        OnStart?.Invoke();
        verify();
        return new("verified","ui_state");
    }
}
internal sealed class ScreenProgramCatalog
{
    internal static bool Scanning;
    internal static int Offers=1;
    internal string Label(ScreenWindow window)=>window.ProcessName;
    internal ScreenProgramCatalog(bool enabled,CancellationToken lifetime) { }
    internal ScreenProgram[] Snapshot(CancellationToken ct,out bool scanning)
    {
        scanning=Scanning;
        return ScreenWindow.Candidates ? Enumerable.Range(0,Offers).Select(i=>new ScreenProgram(i==0?"Example":"Example"+i)).ToArray() : [];
    }
}
internal static class FullDesktopInput
{
    internal static int Inputs;
    internal static Action? AfterDispatch;
    internal static bool WaitForRelease(CancellationToken ct)=>true;
    internal static ScreenLayout LastLayout;
    internal static int Build(DesktopAction a,ScreenLayout l,bool shell) { LastLayout=l;return 1; }
    internal static ActionOutcome Inject(int events, Action check,CancellationToken ct)
    {
        check(); Inputs++;
        AfterDispatch?.Invoke();
        return new("verified","ui_state");
    }
}

internal sealed class LocationFixture : DesktopLocation
{
    internal uint Mask;
    internal readonly Dictionary<char,string> Mounts=[];
    internal readonly List<char> Probed=[];
    internal uint Serial=1;
    internal bool Unavailable,Denied,Lost;
    internal int Calls;
    internal string? Last,State;
    internal nint Child;
    internal string? Url;
    internal int Pages=1;
    internal Action? BeforeLookup;
    internal override string? WindowState(nint hwnd)=>State;
    internal override bool Enabled(nint hwnd)=>!Denied;
    protected override uint DriveMask()=>Mask;
    protected override string? DeviceName(string name)=>Mounts.GetValueOrDefault(name[0]);
    protected override Root? Resolve(char c,string device)
    {
        Probed.Add(c);
        BeforeLookup?.Invoke();
        return Unavailable ? null : new(c,device,Guid.Parse("e022f693-43f8-4beb-959e-a335a2fa5b98"),Serial);
    }
    protected override nint Tab(nint hwnd)=>Child;
    protected override object Shell()=>this;
    public object Windows()=>this;
    public int Count=>Pages;
    public object Item(int i)=>this;
    public long HWND=>1;
    public string? LocationURL=>Url;
    public void Explore(string path)
    {
        Calls++;
        Last=path;
        if (Lost) throw new InvalidOperationException();
    }
}

internal sealed class FolderFixture : DesktopLocation
{
    internal nint TabHandle=101;
    internal int Registrations=1;
    internal bool MissingInterface;
    protected override object Shell()=>this;
    protected override bool FolderDocument(object document)=>!MissingInterface && ReferenceEquals(document,this);
    protected override nint Tab(nint hwnd)=>hwnd==2 ? TabHandle : 0;
    protected override bool HasTab(nint hwnd)=>hwnd==2;
    public object Windows()=>this;
    public int Count=>Registrations;
    public object Item(int i)=>this;
    public long HWND=>2;
    public object Document=>this;
}

internal static class LocalWorker
{
    internal static void Reply(Stream output,object value) =>
        System.Text.Json.JsonSerializer.Serialize(output,value,Wire.Json);
}
internal sealed class WindowBatchSource
{
    internal static nint Removed {get;set;}
    internal static bool Trackable(ScreenWindow target)=>true;
    internal static bool Destroyed(ScreenWindow target)=>target.Handle==Removed;
    internal static bool LocalTest {get;set;}
    internal static int Dispatches {get;set;}
    internal WindowTransition.State Inspect(ScreenWindow target,string kind)=>
        Destroyed(target) ? WindowTransition.State.Confirmed : WindowTransition.State.Pending;
    internal bool Request(ScreenWindow target,string kind)
    {
        if (!LocalTest || kind!="window_close") return false;
        Dispatches++;
        Removed=target.Handle;
        Native.Foreground=2;
        return true;
    }
    internal sealed class IVirtualDesktopManager
    {
        internal int IsWindowOnCurrentVirtualDesktop(nint h,out bool current){current=h!=6; return 0;}
    }
    internal static IVirtualDesktopManager OpenManager()=>new();
    internal List<ScreenWindow> Windows=[];
    internal List<nint> Posted=[];
    internal List<nint> MinimizeRequests=[];
    internal HashSet<ScreenWindow> Iconic=[];
    internal bool CannotMinimize;
    internal bool Modal,Unsafe,Lost,Accept=true;
    internal Action? OnClose;
    internal static ScreenWindow Window(int id)=>new(id,"app","private document "+id);
    internal VisibleWindowBatch.Survey Read(CancellationToken ct)=>new(Windows.ToArray(),Windows.Select(w=>w.Handle).ToHashSet(),Modal);
    internal bool Matches(ScreenWindow target)=>LocalTest ? target.IsCurrent && !Destroyed(target) : Windows.Contains(target);
    internal bool Safe(ScreenWindow target,CancellationToken ct)=>!Unsafe && Matches(target);
    internal bool Exists(ScreenWindow target)=>Windows.Any(w=>w.Handle==target.Handle) || Iconic.Contains(target);
    internal bool Minimized(ScreenWindow target)=>Iconic.Contains(target);
    internal bool CanMinimize(ScreenWindow target)=>!CannotMinimize;
    internal bool RequestMinimize(ScreenWindow target)
    {
        MinimizeRequests.Add(target.Handle);
        if (OnClose!=null) OnClose();
        else
        {
            Windows.Remove(target);
            Iconic.Add(target);
            Native.Foreground=Windows.FirstOrDefault()?.Handle??0;
        }
        return true;
    }
    internal bool RequestClose(ScreenWindow target)
    {
        if (!Accept) return false;
        Posted.Add(target.Handle);
        if (Lost) throw new InvalidOperationException();
        if (OnClose!=null) OnClose();
        else
        {
            Windows.Remove(target);
            Native.Foreground=Windows.FirstOrDefault()?.Handle??0;
        }
        return true;
    }
}

internal static class Tests
{
    static void Assert(bool ok,string detail) { if (!ok) throw new Exception(detail); }
    static bool Black(DesktopObservation v)=>v.Frame!.Png.All(x=>x==0);
    static bool Has(DesktopObservation v,string id)=>v.Nodes.Any(n=>n.Ref==id);
    static DesktopAction Invoke(DesktopObservation v,string prefix)=>
        new("invoke",Ref:v.Nodes.Single(n=>n.Name.StartsWith(prefix,StringComparison.Ordinal)).Ref);
    static DesktopAction Click(DesktopObservation v,int x,int y)=>new("click",FrameId:v.Frame!.FrameId,X:x,Y:y);
    static async Task FolderTests(LeaseRequest baseLease,CancellationToken ct)
    {
        foreach (string scenario in new[]{"close_folders","minimize_folders","minimize_visible","multitab","no-interface",
            "new-tab","replaced-tab","new-window","no-minimize","closed-instead","minimized-instead","no-folders"})
        {
            Native.Foreground=1;
            string action=scenario switch {
                "minimize_visible"=>"minimize_visible",
                "close_folders" or "minimized-instead"=>"close_folders",_=>"minimize_folders"
            };
            var lease=baseLease with { WindowAction=action,Capabilities=["tree","image","invoke"] };
            // Same process label and misleading captions. Only the Shell
            // document interface and stable tab belong to window 2.
            var source=new WindowBatchSource{ Windows=[new(1,"app","Folder"),new(2,"app","Other")] };
            var shell=new FolderFixture();
            if (scenario=="no-folders") source.Windows.RemoveAt(1);
            if (scenario=="no-interface") shell.MissingInterface=true;
            if (scenario=="multitab") shell.Registrations=2;
            if (scenario=="no-minimize") source.CannotMinimize=true;
            using var session=new FullDesktopSession(lease,new GrantTrace(),()=>true,()=>{},ct,shell,source);
            await session.Ready(ct);
            DesktopObservation Read()=>session.Observe(ct.ThrowIfCancellationRequested,ct);
            var initial=Read();
            string status=initial.Nodes.Single(n=>n.Ref=="window_batch").Name;
            if (scenario is "multitab" or "no-interface" or "no-minimize" or "no-folders")
            {
                Assert((scenario=="no-folders" ? status=="done:0" : status.StartsWith("blocked:")) &&
                    !initial.Nodes.Any(n=>n.Actions.Length>0),"ambiguous folder scope "+scenario);
                continue;
            }
            Assert(status==(lease.FolderWindows?"ready:1":"ready:2"),"folder scope "+scenario);
            var op=Invoke(initial,lease.BatchButton);
            if (scenario=="new-tab") shell.Registrations=2;
            if (scenario=="replaced-tab") shell.TabHandle++;
            if (scenario=="new-window") source.Windows.Add(WindowBatchSource.Window(3));
            if (scenario is "closed-instead" or "minimized-instead") source.OnClose=()=>
            {
                if (scenario=="minimized-instead") source.Iconic.Add(source.Windows[1]);
                source.Windows.RemoveAt(1);
                source.Modal=true;
            };
            string Send()=>session.Act(op,()=>{},ct,()=>{},ct).Status;
            if (scenario is "new-tab" or "replaced-tab" or "new-window")
            {
                Assert(Send()=="not_executed" && source.Posted.Count+source.MinimizeRequests.Count==0,"stale folder selection");
                continue;
            }
            if (scenario is "closed-instead" or "minimized-instead")
            {
                Assert(Send()=="dispatched" && Send()=="not_executed","wrong outcome was verified or retried");
                continue;
            }
            Assert(Send()=="verified" && Send()=="not_executed","one action, one receipt");
            Assert(lease.MinimizeWindows ? source.Posted.Count==0 &&
                source.MinimizeRequests.SequenceEqual(new nint[]{lease.FolderWindows?2:1}) :
                source.Posted.SequenceEqual(new nint[]{2}) && source.MinimizeRequests.Count==0,"wrong batch action "+scenario);
            if (lease.FolderWindows)
                Assert(Read().Nodes.Single(n=>n.Ref=="window_batch").Name=="done:0" &&
                    source.Windows.Single().Handle==1,"foreground app affected by folder request");
        }
        Native.Foreground=0;
        Console.WriteLine("PASS: Shell-only folder identity, unrelated foreground, tabs, new windows, minimize versus close evidence");
    }
    static async Task BatchTests(LeaseRequest baseLease,CancellationToken ct)
    {
        var lease=baseLease with {CloseVisible=true,Capabilities=["tree","image","invoke"]};
        foreach (var mode in new[]{"close","pause","new","modal","prompt","lost","refused","same-hwnd","unsafe","over","empty","stopped"})
        {
            Native.Foreground=1;
            var source=new WindowBatchSource{Windows=[WindowBatchSource.Window(2),WindowBatchSource.Window(1)]};
            if (mode=="over") source.Windows=Enumerable.Range(1,17).Select(WindowBatchSource.Window).ToList();
            if (mode=="empty") source.Windows.Clear();
            using var batch=new FullDesktopSession(lease,new GrantTrace(),()=>true,()=>{},ct,null,source);
            await batch.Ready(ct);
            DesktopObservation ReadStep(string expected)
            {
                var sample=batch.Observe(ct.ThrowIfCancellationRequested,ct);
                Assert(sample.Nodes.Single(n=>n.Ref=="window_batch") is {Role:"Text",Actions:[],Bounds:null} status &&
                    status.Name==expected && sample.Nodes.All(n=>!n.Name.Contains("private")),"bad batch state "+mode+" "+expected);
                Assert(sample.Nodes.Count(n=>n.Actions.Length>0)==(expected.StartsWith("ready:")?1:0) &&
                    sample.Nodes.All(n=>n.Actions.Length==0 || n is {Name:"Close visible window",Role:"Button",
                        Actions:["invoke"],Bounds:null,Parent:null,State:null}),"ambient controls in batch");
                return sample;
            }
            ActionOutcome Send(DesktopAction action)=>batch.Act(action,ct.ThrowIfCancellationRequested,ct,
                ct.ThrowIfCancellationRequested,ct);
            if (mode is "over" or "empty")
            {
                ReadStep(mode=="over"?"blocked:16":"done:0");
                continue;
            }
            var first=ReadStep("ready:2");
            var close=Invoke(first,"Close");
            if (mode=="pause")
            {
                batch.SetPaused(true,ct); batch.SetPaused(false,ct);
                Assert(Send(close).Status=="not_executed","resumed stale ref");
                source.Windows.Add(WindowBatchSource.Window(3));
                ReadStep("blocked:2");
                continue;
            }
            if (mode=="close")
            {
                Assert(Send(new("invoke",Ref:"window_batch")).Status=="not_executed","metadata dispatched");
                var next=Invoke(ReadStep("ready:2"),"Close");
                Assert(next.Ref!=close.Ref && Send(close).Status=="not_executed","ref survived new frame");
                close=Invoke(ReadStep("ready:2"),"Close");
                Assert(Send(close) is {Status:"verified",Evidence:"ui_state"} &&
                    source.Posted.SequenceEqual(new nint[]{1}) && Send(close).Status=="not_executed","foreground priority and one-shot");
                Assert(Send(Invoke(ReadStep("ready:1"),"Close")).Status=="verified" &&
                    source.Posted.SequenceEqual(new nint[]{1,2}),"one closure per frame");
                ReadStep("done:0");
                continue;
            }
            if (mode=="new") source.Windows.Add(WindowBatchSource.Window(3));
            if (mode=="same-hwnd") source.Windows[1]=source.Windows[1] with {Caption="changed"};
            if (mode=="modal") source.Modal=true;
            if (mode=="prompt") source.OnClose=()=>source.Modal=true;
            if (mode=="lost") source.Lost=true;
            if (mode=="unsafe") source.Unsafe=true;
            if (mode=="refused") source.Accept=false;
            if (mode=="stopped")
            {
                Assert(batch.Act(close,()=>throw new OperationCanceledException(),ct,()=>{},ct).Status=="not_executed" &&
                    source.Posted.Count==0,"revoked batch");
                continue;
            }
            string expected=mode switch {"prompt"=>"dispatched","lost"=>"unknown",_=>"not_executed"};
            Assert(Send(close).Status==expected && Send(close).Status=="not_executed" &&
                source.Posted.Count==(mode is "prompt" or "lost"?1:0),"receipt/replay "+mode);
            source.Modal=false;
            ReadStep(mode=="same-hwnd"?"blocked:1":"blocked:2");
        }
        Native.Foreground=0;
        Console.WriteLine("PASS: frozen close scope, foreground priority, pause, stale refs, dialogs, new windows, overflow and receipts");
    }
    static void Restricted(DesktopObservation v,bool black)
    {
        Assert(Has(v,"desktop_restricted") && !Has(v,"keyboard") && !Has(v,"screen_mode") && Black(v)==black &&
            v.Nodes.All(n=>!n.Name.Contains("TITLE") && !n.Name.Contains("hint") && !n.Name.Contains("Inspect") &&
                (n.Bounds==null || n is {Ref:"elevated_foreground",Role:"Text",Actions:[]})),
            "restricted view leaked content or bindings");
    }
    static async Task LocalTests(LeaseRequest lease,CancellationToken ct)
    {
        WindowBatchSource.LocalTest=true;
        Native.Foreground=1;
        uint stamp=1;
        bool failInputQuery=false;
        using var worker=new LocalDesktop(ct,()=>throw new Exception("unexpected revocation"),
            () => failInputQuery ? null : stamp, new LocationFixture());
        System.Text.Json.JsonElement Run(LocalRequest request)
        {
            using var stream=new MemoryStream();
            worker.Serve(request,stream);
            using var doc=System.Text.Json.JsonDocument.Parse(stream.ToArray());
            return doc.RootElement.Clone();
        }
        System.Text.Json.JsonElement Observe(string task,bool control=true) =>
            Run(new(1,"observe",task,control)).GetProperty("observation");
        string Close(string id)=>Run(new(1,"act",Observation:id,Op:Wire.Parse(
            """{"kind":"window_close","x":0,"y":0}"""u8.ToArray()))).GetProperty("receipt").GetProperty("status").GetString()!;
        // The protected window is deliberately absent from EnumWindows.
        // Its whole rectangle must still be masked, including over a cover.
        int fallback=0;
        void Sample(bool masked)
        {
            using var buffer=new MemoryStream();
            worker.Serve(new(1,"observe","caption",false),buffer,4,()=>fallback++);
            using var doc=System.Text.Json.JsonDocument.Parse(buffer.ToArray());
            var image=doc.RootElement.GetProperty("observation").GetProperty("image").GetBytesFromBase64();
            Assert((BitConverter.ToInt32(image,4*(24*128+44))==0)==masked &&
                BitConverter.ToInt32(image,4*(20*128+20))==0x45321,
                "visible private overlay mask without unrelated pixel loss");
        }
        Sample(true);
        Assert(fallback==0, "no hide on a supported protected read");
        DesktopSampler.OnCopy=()=>{Native.Affinity=0;DesktopSampler.OnCopy=null;};
        Sample(false);
        Assert(fallback==1, "affinity lost mid-copy discards frame, retries hidden once");
        Native.Affinity=0x11;
        var own = new FullDesktopPrivacy();
        int savedPid = Native.Owner;
        Native.Owner=Environment.ProcessId;
        own.VerifyLocalBadge(7);
        own.VerifyOverlay(4);
        using (var picture = new FullDesktopCapture.Picture(ScreenLayout.Fit(new(-32,-16,128,64),null,1440),
            new int[128*64],1))
        {
            Array.Fill(picture.Pixels,0x45321);
            own.Redact(picture);
            Assert(own.MaskedCount==2 && picture.Pixels[24*128+44]==0 && picture.Pixels[3*128+3]==0 &&
                picture.Pixels[20*128+20]!=0 && own.Intersects(3,3), "local badge and transcript are both private");
        }
        Native.Owner=savedPid;
        bool rejected=false;
        try { own.VerifyLocalBadge(7); } catch(DesktopReadException) { rejected=true; }
        Assert(rejected, "foreign window cannot be registered as the local badge");
        Console.WriteLine("PASS: verified overlay, protected mask and single hidden retry on protection loss");
        string Shot(bool write=false)=>Observe("guide",write).GetProperty("id").GetString()!;
        string ClickEffect(string token)=>Run(new(1,"act",Observation:token,Op:Wire.Parse(
            """{"kind":"click","x":40,"y":40}"""u8.ToArray()))).GetProperty("receipt").GetProperty("effect").GetString()!;
        static string Why(System.Text.Json.JsonElement o)=>o.GetProperty("foreground_reason").GetString()!;
        static bool ReadOnly(System.Text.Json.JsonElement o)=>o.GetProperty("nodes").EnumerateArray()
            .All(n=>n.GetProperty("actions").GetArrayLength()==0);
        int count=DesktopSampler.Copies;
        var ordinary=Observe("handoff");
        Assert(Why(ordinary)=="" && DesktopSampler.Copies==count+1 && !ReadOnly(ordinary),
            "single copy for an ordinary bound desktop");
        foreach (nint h in new nint[]{0,4,1})
        {
            Native.Foreground=h;
            count=DesktopSampler.Copies;
            DesktopSampler.OnCopy=()=>{Native.Foreground=2; DesktopSampler.OnCopy=null;};
            var stable=Observe("handoff");
            Assert(Why(stable)=="" && stable.GetProperty("state").GetString()=="normal" &&
                stable.GetProperty("foreground").GetString()!=ordinary.GetProperty("foreground").GetString() &&
                DesktopSampler.Copies==count+2,"transient, own window and foreground changes rebind once");
        }
        Native.Foreground=1;
        count=DesktopSampler.Copies;
        DesktopSampler.OnCopy=()=>Native.Foreground=Native.Foreground==1 ? 2 : 1;
        var switching=Observe("handoff");
        DesktopSampler.OnCopy=null;
        Assert(Why(switching)=="changed" && DesktopSampler.Copies==count+2 && ReadOnly(switching) &&
            !switching.ToString().Contains("No stable foreground"),"bounded recovery, no stale actions");
        Native.Foreground=4;
        var ownView=Observe("handoff");
        Assert(Why(ownView)=="own_process" && ReadOnly(ownView),"own surface cannot supply a target");
        Native.Foreground=3;
        foreach (var (status,reason) in new[] {
            (WindowStatus.Sensitive,"sensitive"),(WindowStatus.Elevated,"elevated"),
            (WindowStatus.OtherUser,"other_user"),(WindowStatus.OtherSession,"other_session"),
            (WindowStatus.Protected,"protected"),(WindowStatus.ViewOnly,"view_only"),
            (WindowStatus.Unknown,"unknown") })
        {
            count=DesktopSampler.Copies;
            ScreenWindow.Background=status;
            var restricted=Observe("handoff");
            Assert(Why(restricted)==reason && ReadOnly(restricted) && DesktopSampler.Copies==count+1,
                "no retry or references from restricted "+reason);
        }
        ScreenWindow.Background=WindowStatus.Elevated;
        Native.Foreground=1;
        ScreenHint.PasswordForm=true;
        Assert(Why(Observe("handoff"))=="sensitive","password form reason");
        ScreenHint.PasswordForm=false;
        count=DesktopSampler.Copies;
        DesktopSampler.OnCopy=()=>{Native.Foreground=2;stamp++;DesktopSampler.OnCopy=null;};
        var human=Observe("handoff");
        Assert(Why(human)=="user_input" && ReadOnly(human) && DesktopSampler.Copies==count+1 &&
            ClickEffect(human.GetProperty("id").GetString()!)=="user_input" &&
            FullDesktopInput.Inputs==0 && ScreenWindow.Activations==0,"takeover cancels recovery, no focus or click");
        Run(new(1,"release","handoff"));
        Console.WriteLine("PASS: foreground reasons, bounded rebind, no stale references or retry after takeover");

        var work=new System.Drawing.Rectangle(-960,0,960,720);
        var badge=new System.Drawing.Rectangle(-530,12,48,48);
        ScreenRegion blocked=new(-528,11,30,40);
        var pointer=new System.Drawing.Point(-456,29);
        Assert(LocalForeground.Avoid(work,badge,pointer,[new(-940,20,20,40)])==null &&
            LocalForeground.Avoid(work,badge,pointer,[new(-960,0,960,720)])==null &&
            LocalForeground.Avoid(work,badge,pointer,[blocked]) is { } free &&
            work.Contains(free) && !free.IntersectsWith(badge) && !free.Contains(pointer),
            "only a covered control triggers a local same-display detour away from the pointer");
        Native.Owner=Environment.ProcessId;
        int shifts=0;
        using(var icon=new LocalDesktop(ct,()=>throw new Exception(),()=>stamp,new LocationFixture(),localBadge:7,
            avoidBadge:(task,controls)=>task=="pinned" && controls.Length>0 && ++shifts==1))
        {
            System.Text.Json.JsonElement Pinned()
            {
                using var stream=new MemoryStream();
                icon.Serve(new(1,"observe","pinned",true),stream);
                using var doc=System.Text.Json.JsonDocument.Parse(stream.ToArray());
                return doc.RootElement.GetProperty("observation").Clone();
            }
            Native.Foreground=1;
            count=DesktopSampler.Copies;
            Assert(Why(Pinned())=="" && DesktopSampler.Copies==count+2 && shifts==1 && Native.Foreground==1,
                "after badge move all geometry and pixels come from a new frame");
            Native.Foreground=0;
            DesktopAnchors.Count=3;
            var empty=Pinned();
            Assert(Why(empty)=="no_foreground" && empty.GetProperty("nodes").EnumerateArray()
                .Count(n=>n.GetProperty("name").GetString()!.StartsWith("Dock ·") &&
                    n.GetProperty("actions").GetArrayLength()==0)==3 && shifts==1,
                "stable bare desktop has read-only anchors, no assumed owner");
            DesktopAnchors.Count=0;
            Native.Foreground=1;
            var originalHints=ScreenHint.Hints;
            ScreenHint.Hints=[new("Button","item",new(4,18,12,8),"expanded"),
                new("Button","decoy [expanded]",new(32,18,12,8))];
            var buttons=Pinned().GetProperty("nodes").EnumerateArray().ToArray();
            Assert(buttons.Any(n=>n.GetProperty("name").GetString()=="Button · item" &&
                    n.GetProperty("state").GetString()=="expanded") &&
                buttons.Any(n=>n.GetProperty("name").GetString()=="Button · decoy [expanded]" &&
                    (!n.TryGetProperty("state",out var hintState) || hintState.ValueKind==System.Text.Json.JsonValueKind.Null)),
                "local states must come from the UIA field, not from bracketed names");
            ScreenHint.Hints=originalHints;
            Console.WriteLine("PASS: native semantic states survive without trusting lookalike captions");

        }
        Native.Owner=savedPid;
        Native.Foreground=1;
        Assert(ClickEffect(Observe("closing").GetProperty("id").GetString()!)=="input","initial click");
        WindowBatchSource.Removed=1;
        Native.Foreground=2;
        var gone=Observe("closing");
        Assert(Why(gone)=="target_closed" && ReadOnly(gone) && FullDesktopInput.Inputs==1,
            "closed recipient cannot hand actions to exposed window");
        Run(new(1,"release","closing"));
        FullDesktopInput.Inputs=0;
        WindowBatchSource.Removed=0;
        Native.Foreground=1;
        Console.WriteLine("PASS: pinned badge detour, no-foreground dock anchors and closed-target isolation");
        LocalMark ring=new("item1",1,2,15,12,"指引");
        LocalGuideFrame? Mark(string token)=>worker.TakeGuide(new(1,"annotate",Observation:token,Marks:[ring]));
        string initialShot=Shot();
        var guide=Mark(initialShot);
        Assert(guide!=null && guide.Project(ring)==new ScreenRegion(-31,-14,15,12) &&
            guide.Project(ring with {X=127})==null,"read-only mark uses virtual origin and exact observed extent");
        Assert(Mark(initialShot)==null && ClickEffect(initialShot)=="stale","mark is single use and cannot authorize input");
        Assert(!guide!.Current(guide.Expires,stamp) && !guide.Current(guide.Expires-1,null),"expired or no input proof");
        var moved=ScreenWindow.Rect;
        ScreenWindow.Rect=moved with { X=100 };
        Assert(!guide.Current(guide.Expires-1,stamp),"moving the foreground invalidates marks");
        ScreenWindow.Rect=moved;
        var beforeScroll=Shot();
        stamp++;
        Assert(Mark(beforeScroll)==null,"scroll after observation invalidates annotation");
        Native.Children=[8008];
        var valid = Mark(Shot());
        int copiesBefore = DesktopSampler.Copies;
        Assert(valid!=null && valid.Current(valid.Expires-1,stamp) && valid.Current(valid.Expires-1,stamp),
            "stable child geometry keeps annotation valid");
        using(var watch=new GuideScrollWatch(valid!.Owner))
        {
            var callback=Native.ScrollEvent!;
            callback(70,0x8015,2,0,0,0,0);
            callback(72,0x8015,1,0,0,0,0);
            callback(70,0x800b,8008,0,0,0,0);
            Assert(!watch.Scrolled,"ignore unrelated windows, stale events and non-scroll notifications");
            callback(70,0x8015,8008,0,0,0,0);
            Assert(watch.Scrolled,"custom viewport content scrolled without a new input stamp");
        }
        Assert(Native.ScrollEvent==null,"no subscription after guide dismissal");
        Native.TopIndex=4;
        Assert(!valid!.Current(valid.Expires-1,stamp) && DesktopSampler.Copies==copiesBefore,
            "programmatic child scroll invalidates displayed marks without new input or pixels");
        var horizontal=Shot();
        Native.XOffset=9;
        Assert(Mark(horizontal)==null,"horizontal scroll during inference");
        var reflow=Shot();
        Native.ChildShift=3;
        Assert(Mark(reflow)==null,"layout moved while outer window did not");
        var zoom=Shot();
        Native.Dpi=144;
        Assert(Mark(zoom)==null,"DPI change invalidates prior projection");
        var failed=Shot();
        Native.TopIndex=null;
        Assert(Mark(failed)==null,"loss of a previously readable scroll position");
        Native.TopIndex=0;
        var childGone=Shot();
        Native.Children=[];
        Assert(Mark(childGone)==null,"old annotation never targets a removed child");
        Native.Children=Enumerable.Range(1,257).Select(i=>(nint)i).ToArray();
        Assert(Mark(Shot())==null,"excessive tree does not issue an incomplete annotation binding");
        Native.Children=[8008];Native.Dpi=96;Native.XOffset=0;Native.ChildShift=0;
        DesktopSampler.OnCopy=()=>{Native.TopIndex=5;DesktopSampler.OnCopy=null;};
        Assert(Mark(Shot())==null,"scroll while taking the source observation");
        Native.Children=[];Native.TopIndex=0;
        Console.WriteLine("PASS: stable guides, native scroll, view reflow, DPI and bounded layout observations");
        var oldShot=Shot();
        Shot();
        Assert(Mark(oldShot)==null,"stale mark never binds to newer frame");
        var original=Shot(true);
        stamp++;
        Assert(ClickEffect(original)=="user_input" && FullDesktopInput.Inputs==0,"user intervention after reading");
        original=Shot(true);
        failInputQuery=true;
        Assert(ClickEffect(original)=="user_input" && FullDesktopInput.Inputs==0,"failed activity query");
        failInputQuery=false;
        original=Shot(true);
        DesktopSampler.OnCopy=()=>{stamp++;DesktopSampler.OnCopy=null;};
        Assert(ClickEffect(original)=="user_input" && FullDesktopInput.Inputs==0,"activity during preflight");
        FullDesktopInput.AfterDispatch=()=>stamp++;
        Assert(ClickEffect(Shot(true))=="input" && ClickEffect(Shot(true))=="input" && FullDesktopInput.Inputs==2,
            "own dispatch must not permanently count as user takeover");
        FullDesktopInput.AfterDispatch=null;
        stamp++;
        Assert(ClickEffect(Shot(true))=="user_input" && FullDesktopInput.Inputs==2,"inter-frame takeover");
        worker.Expire();
        stamp++;
        Assert(ClickEffect(Shot(true))=="input" && FullDesktopInput.Inputs==3,"new observation after handoff");
        original=Shot(true);
        Run(new(1,"suspend"));
        Run(new(1,"suspend"));
        stamp++;
        Assert(ClickEffect(original)=="stale","suspension invalidates previous authorization");
        Assert(ClickEffect(Shot(true))=="input" && FullDesktopInput.Inputs==4,"authorization uses fresh input stamp");
        Run(new(1,"suspend"));
        stamp++;
        Assert(ClickEffect(Shot(true))=="input" && FullDesktopInput.Inputs==5,"quick approval before next badge");
        initialShot=Shot();
        Run(new(1,"suspend"));
        Assert(Mark(initialShot)==null,"suspend invalidates read-only annotations");
        Run(new(1,"release","guide"));
        FullDesktopInput.Inputs=0;
        Console.WriteLine("PASS: one-use guides, focus/scroll, takeover during and between frames, and resumed controls");
        System.Text.Json.JsonElement Inventory(string scope)=>Run(new(1,"observe","list",false,
            Inventory:scope)).GetProperty("observation").GetProperty("nodes");
        var unscoped=Observe("list",false).GetProperty("nodes");
        Assert(!unscoped.EnumerateArray().Any(n=>n.GetProperty("ref").GetString()!.StartsWith("inventory")),
            "no hidden inventory without scope");
        Native.Minimized=2;
        var list=Inventory("windows").EnumerateArray().ToArray();
        Assert(list.All(n=>n.GetProperty("actions").GetArrayLength()==0) &&
            list.Single(n=>n.GetProperty("ref").GetString()=="inventory").GetProperty("name").GetString()=="windows:complete:2:2" &&
            list.Any(n=>n.GetProperty("name").GetString()=="2:1:1:1:TITLE"),"scoped read-only minimized inventory");
        Native.Minimized=0;
        Assert(!Observe("list",false).GetProperty("nodes").EnumerateArray().Any(n=>n.GetProperty("ref").GetString()=="inventory") &&
            FullDesktopInput.Inputs==0 && Native.Foreground==1,"inventory does not carry over to another shot");
        Console.WriteLine("PASS: explicit local inventory lease, no input, implicit release and no carryover");
        var originalProbe=ScreenHint.Probe;
        ScreenHint.Probe=()=>"private-field-id";
        var before=Observe("job1");
        string token=before.GetProperty("focus_token").GetString()!;
        worker.Expire();
        Assert(token.Length > 0 && !before.ToString().Contains("private-field-id") &&
            Observe("job1").GetProperty("focus_token").GetString()==token,
            "approval preserves only an opaque focus binding across suspension");
        ScreenHint.Probe=originalProbe;
        var a=Observe("job1");
        Assert(a.GetProperty("focus_token").GetString()!=token,
            "same label on a different field must revoke a prior approval");
        Assert(a.GetProperty("title").GetString()=="TITLE" && a.GetProperty("bounds").GetArrayLength()==4,
            "foreground label and bounds");
        var side=Observe("question",false);
        Assert(side.GetProperty("foreground").GetString()==a.GetProperty("foreground").GetString() &&
            side.GetProperty("nodes").EnumerateArray().All(n=>n.GetProperty("actions").GetArrayLength()==0),"side read");
        Assert(Close(side.GetProperty("id").GetString()!)=="not_executed","read-only action");
        Assert(Close(a.GetProperty("id").GetString()!)=="not_executed","one-shot wrong id");
        var paused=Observe("job1");
        worker.Expire();
        Observe("",false);
        Assert(Close(paused.GetProperty("id").GetString()!)=="not_executed","stale input after idle suspend");
        var b=Observe("job1");
        Native.Foreground=2;
        Assert(Close(b.GetProperty("id").GetString()!)=="not_executed" && WindowBatchSource.Dispatches==0,
            "redirected to new foreground");
        Native.Foreground=1;
        var c=Observe("job2");
        Run(new(1,"release","job2"));
        Assert(Close(c.GetProperty("id").GetString()!)=="not_executed","retired task");
        var d=Observe("job3");
        Run(new(1,"release","job2"));
        Observe("",false);
        string target=d.GetProperty("id").GetString()!;
        Assert(Close(target)=="verified" && Close(target)=="not_executed" &&
            WindowBatchSource.Dispatches==1,"one close after interruption");
        Assert(!Run(new(1,"observe","job3",true)).GetProperty("ok").GetBoolean(),"closed task replay");
        WindowBatchSource.Removed=0;
        Native.Foreground=1;
        using var remote=new FullDesktopSession(lease,new GrantTrace(),()=>true,()=>{},ct,new LocationFixture());
        await remote.Ready(ct);
        DesktopObservation Read()=>remote.Observe(ct.ThrowIfCancellationRequested,ct);
        string ClickStep(DesktopObservation v)=>remote.Act(Click(v,40,40),()=>{},ct,()=>{},ct).Status;
        Assert(ClickStep(Read())=="verified","initial foreground click");
        Native.Foreground=2;
        Assert(!remote.InputTargetGone,"focus switch is not a close");
        WindowBatchSource.Removed=1;
        var next=Read();
        Assert(Has(next,"previous_target_closed") && next.Nodes.All(n=>n.Actions.Length==0) &&
            ClickStep(next)=="not_executed" && FullDesktopInput.Inputs==1,"click-through after close");
        Native.Foreground=0;
        FullDesktopInput.Inputs=0;
        WindowBatchSource.LocalTest=false;
        WindowBatchSource.Removed=0;
        Console.WriteLine("PASS: local session, interleaved side read, release, one-shot close, remote recipient guard");
    }

    public static async Task Main()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct=deadline.Token;
        int stopped=0;
        var lease=new LeaseRequest("p","a","v","s","r","m","realtime",null,ApprovalScope.Offer(true,true),60000,
            DesktopFusion:true,FullDesktop:true);
        await LocalTests(lease,ct);
        await BatchTests(lease,ct);
        await FolderTests(lease,ct);
        await InventoryTest.Run(lease,ct);
        var disks=new LocationFixture();
        using var session=new FullDesktopSession(lease,new GrantTrace(),()=>true,()=>stopped++,ct,disks);
        await session.Ready(ct);
        DesktopObservation Read()=>session.Observe(ct.ThrowIfCancellationRequested,ct);
        string Act(DesktopAction action)=>session.Act(action,ct.ThrowIfCancellationRequested,ct,
            ct.ThrowIfCancellationRequested,ct).Status;
        void Failure(string code)
        {
            try { Read(); throw new Exception("expected "+code); }
            catch (DesktopReadException e) { Assert(e.Code==code && stopped==0,"typed, recoverable read error"); }
        }

        var v=Read();
        Assert(!Has(v,"window_batch") && !v.Nodes.Any(n=>n.Name=="Close visible window"),"normal session received batch access");
        Restricted(v,false);
        Assert(Act(Click(v,10,12))=="not_executed","unbound click");
        var open=Invoke(Read(),"Open");
        Native.Foreground=1;
        Assert(Act(open)=="verified" && Act(open)=="not_executed" && ScreenProgram.Launches==1,"one-shot launch");
        Native.Foreground=0;
        Assert(Act(Invoke(Read(),"Focus"))=="verified" && ScreenWindow.Activations==1,"focus from no foreground");
        Console.WriteLine("PASS: unbound desktop, real pixels, independent launch and focus");

        Native.Foreground=1;
        foreach (string label in new[]{"48 个项目","48 项","共有 48 个对象","合计48项"," 48 ITEMS ","48\u00a0items"})
            Assert(DesktopStatusCount.Parse(label)==48,"missed count "+label);
        Assert(DesktopStatusCount.Parse("1 item")==1 && DesktopStatusCount.Parse("0 项")==0 &&
            DesktopStatusCount.Parse("1,048 items")==1048,"singular, empty, thousands");
        foreach (string? label in new[]{null,"","48","48 items selected","已选择 48 项","40/48 items",
            "40 items 48 items","48 items\n","48 项目.txt","4,8 items","1.5 items","048 项","1000000000 项","48 MB"})
            Assert(DesktopStatusCount.Parse(label)==null,"unsafe status "+label);
        var savedHints=ScreenHint.Hints;
        ScreenHint.Hints=Enumerable.Range(0,40).Select(i=>new ScreenHint("Edit","entry",new(i,1,6,6))).ToList();
        ScreenHint.Count=new(48,new(10,5,20,10));
        v=Read();
        var statusCount=v.Nodes.Single(n=>n.Ref=="status_count");
        Assert(statusCount is {Role:"Text",Name:"Status bar · 48 items",Actions:[],Bounds:[42,21,20,10]} &&
            v.Nodes.Count(n=>n.Bounds!=null)==34,"status priority, bounds and hint budget");
        Assert(Act(new("invoke",Ref:"status_count"))=="not_executed","status became actionable");
        Native.Visible=[1,2,4];
        Assert(!Has(Read(),"status_count"),"count leaked through mask");
        Native.Visible=[1,2];
        DesktopSampler.OnCopy=()=>Native.Foreground=2;
        Assert(!Has(Read(),"status_count"),"old foreground's count");
        DesktopSampler.OnCopy=null;
        Native.Foreground=1;
        var savedRect=ScreenWindow.Rect;
        ScreenWindow.Rect=new(-40,-20,80,60);
        ScreenHint.Count=new(48,new(-20,-3,20,8));
        Native.Visible=[2,1];
        Assert(!Has(Read(),"status_count"),"partially occluded count");
        Native.Visible=[1,2];
        Assert(Has(Read(),"status_count"),"background incorrectly obscured status");
        ScreenHint.Count=new(48,new(-35,-3,20,8));
        Assert(!Has(Read(),"status_count"),"clipped count");
        ScreenWindow.Rect=savedRect;
        ScreenHint.Count=new(48,new(-10,-3,20,8));
        Assert(!Has(Read(),"status_count"),"outside foreground");
        ScreenHint.Hints=savedHints;
        ScreenHint.Count=null;
        ScreenHint.Delayed=new();
        v=Read();
        Assert(!Has(v,"status_count") && v.Nodes.Any(n=>n.Name.Contains("hint")),"slow status lost ordinary controls");
        ScreenHint.Delayed.SetResult(new(48,new(10,5,20,10)));
        ScreenHint.Delayed=null;
        Assert(!Has(Read(),"status_count"),"stale count with missing UIA");
        Console.WriteLine("PASS: standalone status totals, priority, read-only scope, occlusion and stale removal");

        foreach (string path in new[]{@"\??\C:\folder",@"\Device\Mup\server\dir",@"\Device\LanmanRedirector\pc",
            @"\Device\CdRom0",@"\Device\HarddiskVolume",@"\Device\HarddiskVolume2\dir",@"\Device\HarddiskVolume1x"})
            Assert(!DesktopLocation.LocalDevice(path),"unsafe device accepted");
        foreach (string path in new[]{"file:///A:/files","file:///A:/..","file://other/A:/","A:","file:///4:/","file:///D:/?x"})
            Assert(DesktopLocation.RootLetter(path)==null,"non-root treated as current");
        disks.Mask=0x03ffffff;
        disks.Mounts['A']=@"\??\D:\redirect";
        disks.Mounts['B']=@"\Device\Mup\remote";
        disks.Mounts['Q']=@"\Device\HarddiskVolume44";
        disks.State="Normal";
        DesktopAction Location(DesktopObservation view)=>new("invoke",Ref:view.Nodes.Single(n=>n.Role=="Button" && n.Name=="Location · Q:").Ref);
        v=Read();
        Assert(disks.Probed.SequenceEqual(new[]{'Q'}) && v.Nodes.Count(n=>n.Name.StartsWith("Location · "))==1 &&
            v.Nodes.Single(n=>n.Ref=="window_state") is {Role:"Text",Name:"Normal",Actions:[]},"wrong disk or window scope");
        Assert(Act(new("invoke",Ref:"Location · Q:"))=="not_executed","label granted navigation");
        var route=Location(Read());
        disks.Serial++;
        Assert(Act(route)=="not_executed","replacement volume accepted");
        route=Location(Read());
        disks.BeforeLookup=()=>Native.Foreground=2;
        Assert(Act(route)=="not_executed","lost foreground during navigation preflight");
        disks.BeforeLookup=null;
        Native.Foreground=1;
        route=Location(Read());
        ScreenHint.Probe=()=>throw new ScreenHint.SensitiveFocusException();
        Assert(Act(route)=="not_executed","sensitive focus allowed navigation");
        ScreenHint.Probe=()=>"id";
        route=Location(Read());
        Assert(session.Act(route,()=>throw new InvalidOperationException(),ct,()=>{},ct).Status=="not_executed" &&
            disks.Calls==0,"revoked authorization allowed navigation");
        route=Location(Read());
        Assert(session.Act(route,()=>{},ct,()=>{},ct) is {Status:"verified",Evidence:"application_receipt"} &&
            disks.Last==@"Q:\" && disks.Calls==1 && Act(route)=="not_executed","one-shot dispatch and OS receipt");
        disks.Lost=true;
        route=Location(Read());
        Assert(Act(route)=="unknown" && Act(route)=="not_executed" && disks.Calls==2,"lost receipt replayed");
        disks.Lost=false;
        disks.Child=8;
        disks.Url="file:///Q:/";
        disks.State="Maximized";
        v=Read();
        Assert(v.Nodes.Single(n=>n.Ref=="location_current") is {Name:"Location · Q:",Role:"Text",Actions:[]} &&
            v.Nodes.Single(n=>n.Ref=="window_state").Name=="Maximized" &&
            Act(new("invoke",Ref:"location_current"))=="not_executed","missing or actionable position");
        disks.Pages=2;
        Assert(!Has(Read(),"location_current"),"ambiguous tabs");
        disks.Pages=1;
        DesktopSampler.OnCopy=()=>{disks.State="Normal";disks.Url="file:///Q:/private";};
        v=Read();
        DesktopSampler.OnCopy=null;
        Assert(!Has(v,"location_current") && !Has(v,"window_state") &&
            !v.Nodes.Any(n=>n.Name.Contains("private")),"page or size drift");
        disks.Url="file:///Q:/";
        DesktopSampler.OnCopy=()=>disks.Child++;
        Assert(!Has(Read(),"location_current"),"replaced tab");
        DesktopSampler.OnCopy=null;
        disks.Child=0;
        disks.State=null;
        disks.Unavailable=true;
        Assert(!Read().Nodes.Any(n=>n.Name.StartsWith("Location · ")),"unavailable volume");
        disks.Unavailable=false;
        disks.Denied=true;
        Assert(!Read().Nodes.Any(n=>n.Name.StartsWith("Location · ")),"disabled foreground");
        disks.Denied=false;
        Assert(Act(Invoke(Read(),"Inspect"))=="verified" &&
            !Read().Nodes.Any(n=>n.Name.StartsWith("Location · ")),"foreground crop exposed disk buttons");
        ScreenHint.Probe=()=>throw new InvalidOperationException();
        Assert(!Read().Nodes.Any(n=>n.Name.StartsWith("Location · ")),"failed focus probe");
        ScreenHint.Probe=()=>null;
        ScreenHint.Hints=[];
        Assert(!Read().Nodes.Any(n=>n.Name.StartsWith("Location · ")),"absent UIA and no focus");
        ScreenHint.Hints=savedHints;
        route=Location(Read());
        ScreenHint.PasswordForm=true;
        Assert(Act(route)=="not_executed","new password form after missing focus");
        ScreenHint.PasswordForm=false;
        Assert(Act(Location(Read()))=="verified","stable missing focus with independent safe UIA");
        ScreenHint.Probe=()=>"id";
        DesktopAnchors.Count=42;
        using (var reader=new FullDesktopSession(lease with {Capabilities=["tree","image"]},new GrantTrace(),()=>true,()=>stopped++,ct,disks))
        {
            await reader.Ready(ct);
            var readOnly=reader.Observe(()=>{},ct).Nodes;
            Assert(!readOnly.Any(n=>n.Actions.Length>0) && readOnly.Count(n=>n.Name.StartsWith("Dock · "))==42,
                "read-only grant exposed actions or lost anchors");
        }
        Console.WriteLine("PASS: fixed roots only, one-shot Shell receipt, volume replacement, grants, foreground, tabs and window state");

        for (char drive='A';drive<='Z';drive++) disks.Mounts[drive]=@"\Device\HarddiskVolume"+(int)drive;
        ScreenProgramCatalog.Offers=64;
        ScreenHint.Hints=Enumerable.Range(0,42).Select(i=>new ScreenHint("Edit","entry",new(i,1,4,4))).ToList();
        ScreenHint.Hints.AddRange([new("ListItem","record",new(2,10,4,4)),new("Button","back",new(9,10,4,4)),
            new("TreeItem","node",new(15,10,4,4),"selected,expanded"),new("TreeItem","hidden",new(55,10,4,4))]);
        v=Read();
        Assert(v.Nodes.Length<=128 && v.Nodes.Count(n=>n.Name.StartsWith("Location · "))==26 &&
            v.Nodes.Any(n=>n.Name=="TreeItem · node [selected,expanded]") &&
            v.Nodes.Any(n=>n.Name=="ListItem · record") && v.Nodes.Any(n=>n.Name=="Button · back") &&
            !v.Nodes.Any(n=>n.Name.Contains("hidden")),"unbalanced hints, occluded item or exceeded wire budget");
        Assert(v.Nodes.Count(n=>n.Name.StartsWith("Dock · "))==42,"app entries displaced anchors");
        DesktopAnchors.Count=0;
        ScreenHint.Hints=savedHints;
        ScreenProgramCatalog.Offers=1;
        disks.Mask=0;
        Console.WriteLine("PASS: balanced tree/list/edit/button hints, selected state and exact node budget");

        int calls=0;
        ScreenHint.Probe=()=>(++calls).ToString();
        v=Read();
        Assert(!Black(v) && !Has(v,"keyboard") && !Has(v,"desktop_restricted"),"drifting focus");
        ScreenHint.Probe=()=>null;
        v=Read();
        Assert(!Black(v) && !Has(v,"keyboard"),"absent UIA");
        ScreenHint.Probe=()=>"stable";
        v=Read();
        Assert(Has(v,"keyboard"),"stable binding");
        ScreenHint.Probe=()=>"changed";
        Assert(Act(new("type",Ref:"keyboard",Text:"x"))=="not_executed","focus moved after observation");
        DesktopSampler.OnCopy=()=>Native.Foreground=2;
        v=Read();
        Restricted(v,false);
        DesktopSampler.OnCopy=null;
        Assert(Act(Click(v,40,20))=="not_executed","changed foreground click");
        v=Read();
        Native.Foreground=1;
        Assert(Act(Click(v,40,20))=="not_executed","stale foreground");
        Console.WriteLine("PASS: focus drift, missing UIA, stale input and foreground transitions");

        Native.Visible=[1,2,3,4];
        v=Read();
        Assert(BitConverter.ToInt32(v.Frame!.Png,4*(3*128+3))==0x45321 &&
            BitConverter.ToInt32(v.Frame.Png,4*(24*128+44))==0x45321 && !v.Nodes.Any(n=>n.Name.Contains("hint")),
            "elevated and worker windows lose bindings, not pixels");
        Assert(Act(Click(v,3,3))=="not_executed" && FullDesktopInput.Inputs==0,"read-only point");
        Assert(Act(Click(Read(),44,24))=="not_executed" && FullDesktopInput.Inputs==0,"own window");
        v=Read();
        Assert(Act(new("drag",FrameId:v.Frame!.FrameId,X:20,Y:24,ToX:70,ToY:24))=="not_executed" &&
            FullDesktopInput.Inputs==0,"drag across readable exclusion");
        var survey=new FullDesktopPrivacy();
        using(var probe=new FullDesktopCapture.Picture(ScreenLayout.Fit(new(-32,-16,128,64),null,1440),
            new int[128*64],1))
        {
            Array.Fill(probe.Pixels,0x45321);
            survey.Survey(out _);
            survey.Redact(probe);
            Assert(survey.InputExcludedCount==2 && survey.MaskedCount==0 &&
                survey.Intersects(3,3) && survey.Intersects(44,24) && probe.Pixels.All(p=>p==0x45321),
                "read-only diagnostics and pixel identity");
            ScreenWindow.Background=WindowStatus.Protected;
            survey.Survey(out _);
            survey.Redact(probe);
            Assert(survey.InputExcludedCount==2 && survey.MaskedCount==1 && probe.Pixels[3*128+3]==0,
                "protected overlay still has pixel mask");
        }
        Native.Opaque=true;
        Assert(BitConverter.ToInt32(Read().Frame!.Png,4*(3*128+3))!=0,"covered background must not obscure foreground");
        Native.Visible=[3,1,2];
        Assert(BitConverter.ToInt32(Read().Frame!.Png,4*(3*128+3))==0,"topmost exclusion still masked");
        Native.Opaque=false;
        Native.Visible=[1,2,5];
        v=Read();
        Assert(BitConverter.ToInt32(v.Frame!.Png,4*(3*128+3))!=0,"cloaked window");
        DesktopSampler.OnCopy=()=>Native.Visible=[1,2,3];
        v=Read();
        Assert(BitConverter.ToInt32(v.Frame!.Png,4*(3*128+3))==0,"new exclusion after pixel copy");
        DesktopSampler.OnCopy=null;
        Native.NoBounds=true;
        ScreenWindow.Background=WindowStatus.Unknown;
        v=Read();
        Restricted(v,false);
        Assert(BitConverter.ToInt32(v.Frame!.Png,4*(3*128+3))==0x45321 &&
            Act(Click(v,40,20))=="not_executed","missing input rectangle affected pixels or allowed input");
        ScreenWindow.Background=WindowStatus.Protected;
        Failure("DESKTOP_UNAVAILABLE");
        Native.NoBounds=false;
        Native.Foreground=3;
        Native.Visible=[3,1,2];
        var proof=new ScreenWindow.ElevatedIdentity(3,21,8,33,"Application",new(-30,-14,15,14),"Viewer.App");
        ScreenWindow.Elevated=proof;
        int untrustedProbes=0;
        ScreenHint.Probe=()=>{untrustedProbes++;return "unexpected";};
        foreach(var status in new[]{WindowStatus.Elevated,WindowStatus.Protected,WindowStatus.Sensitive,
            WindowStatus.OtherSession,WindowStatus.OtherUser,WindowStatus.Blocked,WindowStatus.ViewOnly,
            WindowStatus.OwnProcess,WindowStatus.Unavailable,WindowStatus.Unknown})
        {
            ScreenWindow.Background=status;
            int before=DesktopSampler.Copies;
            v=Read();
            Restricted(v,false);
            var original=BitConverter.ToInt32(v.Frame!.Png,4*(3*128+3));
            Assert(DesktopSampler.Copies==before+1 && v.Frame.Width==128 && v.Frame.Height==64 &&
                original==(status is WindowStatus.Protected or WindowStatus.OtherSession or WindowStatus.OtherUser ? 0 : 0x45321) &&
                BitConverter.ToInt32(v.Frame.Png,4*(20*128+50))==0x45321 &&
                !v.Nodes.Any(n=>n.Name.Contains("Protected view")),"only actual desktop pixels outside exclusions");
            Assert(Has(v,"elevated_foreground")==(status==WindowStatus.Elevated) &&
                Has(v,"desktop_epoch")==(status==WindowStatus.Elevated),"unexpected identity or comparison");
            Assert(Act(Click(v,3,3))=="not_executed","unbound desktop cannot receive coordinates");
        }
        Assert(untrustedProbes==0,"queried UI Automation in an unbound window");
        ScreenHint.Probe=()=>"stable";
        ScreenWindow.Background=WindowStatus.Elevated;
        v=Read();
        Assert(v.Nodes.Single(n=>n.Ref=="elevated_foreground") is
            {Role:"Text",Name:"Viewer.App",Bounds:[2,2,15,14],Actions:[]} &&
            Act(new("invoke",Ref:"elevated_foreground"))=="not_executed","read-only identity became a reference");
        Assert(Epoch(v)==Epoch(Read()),"stable read-only view not comparable");
        Assert(Act(new("type",Ref:"keyboard",Text:"x"))=="not_executed","elevation allowed keyboard");
        DesktopSampler.OnCopy=()=>{
            Native.Bounds=new(-20,-14,-5,0);
            ScreenWindow.Elevated=proof with {Region=new(-20,-14,15,14)};
        };
        var moving=Read();
        Assert(!Has(moving,"desktop_epoch") &&
            moving.Nodes.Single(n=>n.Ref=="elevated_foreground").Bounds==null,"unstable geometry reused");
        Native.Bounds=new(-30,-14,-15,0);
        ScreenWindow.Elevated=proof;
        DesktopSampler.OnCopy=()=>ScreenWindow.Elevated=proof with {Started=34};
        var replacement=Read();
        Assert(!Has(replacement,"elevated_foreground") && !Has(replacement,"desktop_epoch"),"replaced process identity leaked");
        DesktopSampler.OnCopy=null;
        ScreenWindow.Elevated=proof;
        Native.Visible=[1,2];
        Assert(!Has(Read(),"elevated_foreground"),"non-enumerated identity leaked");
        Native.Visible=[3,1,2];
        v=Read();
        Native.Foreground=1;
        Assert(SpinWait.SpinUntil(()=>session.Revision!=v.Revision,2000),"read-only identity did not expire");
        Native.Foreground=3;
        Assert(Epoch(v)!=Epoch(Read()),"read-only epoch survived a foreground round trip");
        ScreenWindow.Elevated=null;
        var anonymous=Read();
        Assert(!Has(anonymous,"elevated_foreground") && !Has(anonymous,"desktop_epoch"),"unavailable identity leaked");
        Console.WriteLine("PASS: stable read-only identity and bounds, true pixels, no input, replacement and change expiry");
        ScreenWindow.Candidates=false;
        ScreenProgramCatalog.Scanning=true;
        Assert(Has(Read(),"app_scan"),"catalog progress");
        ScreenProgramCatalog.Scanning=false;
        v=Read();
        Restricted(v,false);
        Assert(!v.Nodes.Any(n=>n.Role=="Button"),"readable with no app entries");
        ScreenWindow.Candidates=true;
        Assert(Act(Invoke(Read(),"Focus"))=="verified","safe recovery");
        Native.Visible=[1,2];
        void SensitiveRead()
        {
            var view=Read();
            Restricted(view,false);
            Assert(view.Nodes.Length==2 && view.Nodes.All(n=>n.Actions.Length==0) &&
                BitConverter.ToInt32(view.Frame!.Png,4*(20*128+50))==0x45321 &&
                Act(Click(view,50,20))=="not_executed","sensitive focus exposed input or changed the frame");
        }
        ScreenHint.Probe=()=>throw new ScreenHint.SensitiveFocusException();
        SensitiveRead();
        calls=0;
        ScreenHint.Probe=()=>++calls==1?"safe":throw new ScreenHint.SensitiveFocusException();
        SensitiveRead();
        ScreenHint.Probe=()=>"stable";
        ScreenHint.PasswordForm=true;
        SensitiveRead();
        ScreenHint.PasswordForm=false;
        Native.Complete=false;
        Failure("DESKTOP_UNAVAILABLE");
        Native.Complete=true;
        Console.WriteLine("PASS: real desktop with unbound foreground, local exclusions, error reporting and app discovery");

        Native.Foreground=1;
        v=Read();
        DesktopSampler.Lost=true;
        Assert(SpinWait.SpinUntil(()=>session.Revision!=v.Revision,2000) &&
            Act(Click(v,40,40))=="not_executed","lost DXGI session must invalidate real pixels");
        Native.Foreground=3;
        ScreenWindow.Background=WindowStatus.ViewOnly;
        Failure("DESKTOP_UNAVAILABLE");
        DesktopSampler.Lost=false;
        DesktopSampler.Masked=true;
        int copies=DesktopSampler.Copies;
        Failure("DESKTOP_PROTECTED");
        Assert(DesktopSampler.Copies==copies,"OS-protected content must not be copied or substituted");
        DesktopSampler.Masked=false;
        Native.Foreground=1;
        var recovered=Read();
        Assert(recovered.Revision>v.Revision && Has(recovered,"keyboard") && !Black(recovered),
            "fresh capture did not recover after OS restriction");
        Console.WriteLine("PASS: explicit DXGI failures with no synthetic images, stale bindings expire, polling recovers");

        DesktopSampler.Failures=1;
        int opens=DesktopSampler.Opens;
        Assert(!Black(Read()) && DesktopSampler.Opens>opens,"reopen lost duplication");
        DesktopSampler.Failures=2;
        Failure("DESKTOP_UNAVAILABLE");
        System.Drawing.Bitmap.Fail=true;
        Failure("DESKTOP_UNAVAILABLE");
        System.Drawing.Bitmap.Fail=false;
        Assert(!Black(Read()) && stopped==0,"same lease survives");
        ScreenProgram.Throw=true;
        open=Invoke(Read(),"Open");
        Assert(Act(open)=="unknown" && Act(open)=="not_executed" && ScreenProgram.Launches==2,"no launch replay");
        v=Read();
        session.SetPaused(true,ct);
        session.SetPaused(false,ct);
        Assert(Act(Click(v,40,40))=="not_executed","pause invalidated view");
        v=Read();
        Assert(Act(Click(v,40,40))=="verified" && FullDesktopInput.Inputs==1,"fresh action after resume");
        Console.WriteLine("PASS: DXGI reopen, typed failure, encoding, pause and single delivery");

        // Simulate a foreground expanded over a desktop with negative origin.
        DesktopSampler.Large=true;
        Native.Foreground=1;
        Native.Visible=[1,2];
        ScreenWindow.Rect=new(-32,-16,600,340);
        var full=Read();
        static string Epoch(DesktopObservation item)=>item.Nodes.Single(n=>n.Ref=="desktop_epoch").Name;
        var shared=Epoch(full);
        full=Read();
        Assert(Epoch(full)==shared,"same desktop is comparable");
        Native.Foreground=2;
        full=Read();
        Assert(Epoch(full)!=shared,"different owner with identical title");
        Native.Foreground=1;
        full=Read();
        Assert(full.Nodes.Count(n=>n.Name.StartsWith("Zoom · "))==11,"missing bounded zoom menu");
        Assert(Act(Invoke(full,"Zoom · left pane"))=="verified","cannot select pane");
        var detail=Read();
        Assert(Epoch(detail)!=Epoch(full) && detail.Nodes[0].Name.Contains("Foreground detail · Zoom · left pane") &&
            !detail.Nodes.Any(n=>n.Name.StartsWith("Zoom · ")) &&
            detail.Frame!.Width==600 && detail.Frame.Height==680,"native zoom dimensions");
        Assert(Act(Click(detail,100,132))=="verified" && FullDesktopInput.LastLayout.Physical(100,132)==(18,50),
            "dispatch and comparison on scaled view");
        Assert(Read().Frame!.Width==640,"zoom lasted beyond one observation");
        Assert(Act(Invoke(Read(),"Zoom · left pane"))=="verified","select crop");
        ScreenWindow.Rect=new(-30,-16,600,340);
        Assert(Read().Frame!.Width==640,"moved crop reused");
        ScreenWindow.Rect=new(-32,-16,600,340);
        Assert(Act(Invoke(Read(),"Zoom · top left"))=="verified","select grid");
        Native.Visible=[1,2,3];
        ScreenWindow.Background=WindowStatus.Protected;
        var masked=Read();
        Assert(BitConverter.ToInt32(masked.Frame!.Png,4*(4*masked.Frame.Width+4))==0 &&
            Act(Click(masked,4,4))=="not_executed","zoom exposed mask");
        Native.Visible=[1,2];
        Assert(Act(Invoke(Read(),"Zoom · top right"))=="verified","select grid before pause");
        session.SetPaused(true,ct);session.SetPaused(false,ct);
        Assert(Read().Frame!.Width==640,"zoom not cleared on pause");
        var big=new ScreenRegion(-1920,0,4480,1440);
        var layout=ScreenLayout.Fit(big,null,1440);
        foreach(var region in DesktopZoom.Regions(layout,big))
        {
            Assert(region.Region.Clip(big)==region.Region,"out of bounds");
            var dest=DesktopZoom.Enlarge(ScreenLayout.Fit(big,region.Region,1920),1920);
            Assert(dest.Width*dest.Height<=2095000 && dest.Width<=1920 && dest.Height<=1920,"pixel cap");
        }
        using var pattern=new FullDesktopCapture.Picture(new(big,new(0,0,2,2),2,2),[0,0xff0000,0xff00,0xff],3);
        using var enlarged=DesktopZoom.Resample(pattern,DesktopZoom.Enlarge(pattern.Layout,1920));
        Assert(enlarged.Pixels[0]==0 && enlarged.Pixels[3]==0xff0000 &&
            enlarged.Pixels[12]==0xff00 && enlarged.Pixels[15]==0xff && enlarged.Pixels[5]==0x2f2f0f,
            "bilinear color and boundaries");
        Console.WriteLine("PASS: native region crop, privacy, one-shot zoom, scale, RGB, coordinate roundtrip and stale crop");

        // Two consecutive sensor polls ensure at least one full foreground
        // comparison happened after the synthetic window transition.
        void WaitForPoll()
        {
            int start=Volatile.Read(ref Native.Polls);
            Assert(SpinWait.SpinUntil(()=>Volatile.Read(ref Native.Polls)>=start+2,2000),"sensor stalled");
        }
        v=Read();
        int copied=DesktopSampler.Copies;
        Native.Foreground=2;
        Assert(SpinWait.SpinUntil(()=>session.Revision!=v.Revision,2000),"unreported foreground change");
        Native.Foreground=1;
        WaitForPoll();
        Assert(session.Revision==v.Revision+1 && copied==DesktopSampler.Copies &&
            Act(Click(v,40,40))=="not_executed","stale view survived focus bounce or generated extra captures");
        v=Read();
        Native.Owner++;
        Assert(SpinWait.SpinUntil(()=>session.Revision!=v.Revision,2000),"reused window handle");
        v=Read();
        Assert(Act(Invoke(v,"Focus · "))=="verified","focus after re-observation");
        WaitForPoll();
        Assert(session.Revision==v.Revision,"focus invalidated its own dispatch");
        ScreenProgram.Throw=false;
        ScreenProgram.OnStart=()=>{ Native.Foreground=1; WaitForPoll(); };
        v=Read();
        Assert(Act(Invoke(v,"Open"))=="verified" && session.Revision==v.Revision,
            "foreground changed during cold launch receipt");
        ScreenProgram.OnStart=null;
        Native.Foreground=0;
        v=Read();
        Restricted(v,false);
        Native.Foreground=1;
        WaitForPoll();
        Assert(session.Revision==v.Revision && Act(Invoke(v,"Open"))=="verified",
            "recovery offer revoked while the foreground settled");
        Assert(stopped==0,"foreground transitions ended the lease");
        Console.WriteLine("PASS: published foreground invalidation, handle reuse, independent recovery and receipt stability");
    }
}
}

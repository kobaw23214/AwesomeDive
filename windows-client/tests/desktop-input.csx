using System;
using System.Runtime.InteropServices;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Threading;
namespace Pogo.WindowsClient;
internal sealed record ScreenWindow(int Id, bool Shell=false)
{
    internal static bool Allowed(string text)=>false;
    internal bool Same(ScreenWindow other)=>Id==other.Id;
}
internal static class Tests
{
    static void Assert(bool ok,string label){if(!ok)throw new Exception(label);}
    static void SharedInput()
    {
        int waits=0, dispatched=0;
        bool Free() => waits>=3;
        Assert(FullDesktopInput.WaitForRelease(default,Free,()=>{waits++;return false;}) && waits==3,
            "brief modifier held, release before rechecking");
        Assert(!FullDesktopInput.WaitForRelease(default,()=>false,()=>false),"held button bounds");
        using var stop=new CancellationTokenSource();
        Assert(!FullDesktopInput.WaitForRelease(stop.Token,()=>false,()=>{stop.Cancel();return false;}),
            "stop interrupts wait");

        ActionOutcome Deliver(uint count, Action preflight, Func<bool> free, CancellationToken ct=default)
        {
            var batch=new FullDesktopInput.Input[]{new(){Key=17},new(){Key=17,KeyboardFlags=2}};
            var result=FullDesktopInput.Dispatch(batch,preflight,ct,free,_=>{dispatched++;return count;});
            Assert(batch.All(e=>e.Key==0),"cleared input batch");
            return result;
        }
        bool held=false;
        Assert(Deliver(2,()=>held=true,()=>!held).Status=="not_executed" && dispatched==0,
            "button pressed during preflight");
        Assert(Deliver(2,()=>{},Free,stop.Token).Status=="not_executed" && dispatched==0,
            "explicit stop still blocks dispatch");
        Assert(Deliver(2,()=>{},Free).Status=="verified" && dispatched==1,
            "next action can proceed after release");
        Assert(Deliver(0,()=>{},Free).Status=="not_executed","no events accepted");
        Assert(Deliver(1,()=>{},Free).Status=="unknown" && dispatched==3,"no retry after partial delivery");
        try { Deliver(2,()=>throw new InvalidOperationException(),Free); throw new Exception("accepted stale target"); }
        catch(InvalidOperationException) { Assert(dispatched==3,"target change before send"); }
        Console.WriteLine("PASS: shared input, chord collision, explicit stop, fresh target, partial and complete delivery");
    }
    static void ConfirmedTyping()
    {
        var owner = new ScreenWindow(1);
        var command = new DesktopAction("type",Ref:"keyboard",Text:"测试🎤");
        var result = new ActionOutcome("verified","ui_state");
        var proof = DesktopTyping.After(owner,"input",true,command,result) ?? throw new Exception("missing proof");
        Assert(proof.Matches(owner,"input",()=>command.Text),"exact match");
        Assert(!proof.Matches(owner,"input",()=>"测试🎤 "),"trailing whitespace");
        Assert(!proof.Matches(owner,"input",()=>null),"provider unavailable");
        string NoRead() => throw new Exception("read unrelated edit");
        Assert(!proof.Matches(new(2),"input",NoRead) && !proof.Matches(owner,"other",NoRead) &&
            !proof.Matches(owner with {Shell=true},"input",NoRead),"changed focus or target");
        Assert(DesktopTyping.After(owner,"input",true,command with {Kind="insert"},result)==null &&
            DesktopTyping.After(owner,"input",true,command with {Ref="node"},result)==null &&
            DesktopTyping.After(owner,"input",false,command,result)==null &&
            DesktopTyping.After(owner with {Shell=true},"input",true,command,result)==null &&
            DesktopTyping.After(owner,null,true,command,result)==null,"invalid proof source");
        foreach(var status in new[]{"not_executed","dispatched","unknown"})
            Assert(DesktopTyping.After(owner,"input",true,command,new(status))==null,"unverified input");
        Console.WriteLine("PASS: same-field typing confirmation, exact local match, focus drift and receipt scope");
    }
    static void MonitorMode()
    {
        Assert(Marshal.SizeOf<DesktopMonitor.Bounds>()==16,"physical RECT");
        var m=new DesktopMonitor.Bounds(-2560,-240,0,1200);
        var work=m with { Bottom=1152 };
        const uint maximized=0x01000000, caption=0x00c00000;
        Assert(DesktopMonitor.Classify(m,work,m,m,0)=="Monitor filled","secondary fullscreen");
        Assert(DesktopMonitor.Classify(m,work,work,work,maximized|caption)=="Windowed","taskbar work area");
        Assert(DesktopMonitor.Classify(m,m,m,m,maximized|caption)=="Windowed","ordinary maximized, hidden taskbar");
        Assert(DesktopMonitor.Classify(m,m,m,m,maximized)=="Windowed","maximized to work area");
        Assert(DesktopMonitor.Classify(m,work,m,m with {Top=-200},caption)=="Windowed","nonclient title bar");
        Assert(DesktopMonitor.Classify(m,work,m with {Right=-1},m,0)=="Windowed","one physical pixel short");
        Assert(DesktopMonitor.Classify(m,work,m with {Right=1920},m,0)==null,"spanning window");
        Assert(DesktopMonitor.Classify(m,work,default,m,0)==null &&
            DesktopMonitor.Classify(m,default,m,m,0)==null &&
            DesktopMonitor.Classify(m,work,m,default,0)==null,"absent geometry");
        Console.WriteLine("PASS: physical monitor coverage, hidden taskbar, maximization, title bar and uncertain bounds");
    }
    static void Main(){
        SharedInput();
        MonitorMode();
        ConfirmedTyping();
        var layout=ScreenLayout.Fit(new ScreenRegion(-1920,-120,3840,1080),null,1440);
        void Reject(DesktopAction cmd,bool shell=false){
            try{FullDesktopInput.Build(cmd,layout,shell);}
            catch(InvalidOperationException){return;}
            throw new Exception("unsafe operation accepted");
        }
        Assert(Marshal.SizeOf<FullDesktopInput.Input>()==40,"INPUT layout");
        var hot=FullDesktopInput.Build(new("hotkey",Ref:"keyboard",Key:"ctrl+l"),layout,false);
        Assert(hot.Length==4&&hot[0].Key==17&&hot[1].Key==76&&hot[2].KeyboardFlags==2&&hot[3].KeyboardFlags==2,"shortcut");
        var full=FullDesktopInput.Build(new("press",Ref:"keyboard",Key:"f11"),layout,false);
        Assert(full.Length==2&&full[0].Key==0x7a&&full[1].Key==0x7a&&full[0].KeyboardFlags==0&&full[1].KeyboardFlags==2,"F11");
        var back=FullDesktopInput.Build(new("hotkey",Ref:"keyboard",Key:"ctrl+shift+tab"),layout,false);
        Assert(back.Select(x=>x.Key).SequenceEqual(new ushort[]{17,16,9,9,16,17})&&
            back.Select(x=>x.KeyboardFlags).SequenceEqual(new uint[]{0,0,0,2,2,2}),"modifier release order");
        var page=FullDesktopInput.Build(new("press",Ref:"keyboard",Key:"pagedown"),layout,false);
        Assert(page.Length==2&&page[0].Key==0x22&&page[0].KeyboardFlags==1&&page[1].KeyboardFlags==3,"extended key flags");
        void VerifyKey(string key,params ushort[] down)
        {
            var seq=FullDesktopInput.Build(new(down.Length==1 ? "press" : "hotkey",Ref:"keyboard",Key:key),layout,false);
            Assert(seq.Select(e=>e.Key).SequenceEqual(down.Concat(down.Reverse())),key+" reverse key-up order");
            for(int i=0;i<down.Length;i++)
            {
                uint flags=down[i] is 0x5b or >=0x25 and <=0x28 ? 1u : 0u;
                Assert(seq[i].KeyboardFlags==flags && seq[^(i+1)].KeyboardFlags==flags+2,key+" flags");
            }
        }
        foreach (int n in new[]{2,4,7,8,9,10,12}) VerifyKey("f"+n,(ushort)(0x6f+n));
        VerifyKey("ctrl+shift+escape",0x11,0x10,27);
        VerifyKey("win+e",0x5b,0x45);
        VerifyKey("win+d",0x5b,0x44);
        VerifyKey("win+up",0x5b,0x26);
        VerifyKey("win+down",0x5b,0x28);
        VerifyKey("win+left",0x5b,0x25);
        VerifyKey("win+right",0x5b,0x27);
        VerifyKey("win+tab",0x5b,9);
        VerifyKey("win+s",0x5b,0x53);
        VerifyKey("win+i",0x5b,0x49);
        VerifyKey("alt+up",0x12,0x26);
        VerifyKey("alt+shift+tab",0x12,0x10,9);
        VerifyKey("alt+space",0x12,32);
        VerifyKey("ctrl+escape",0x11,27);
        VerifyKey("shift+f10",0x10,0x79);
        VerifyKey("ctrl+shift+left",0x11,0x10,0x25);
        VerifyKey("ctrl+shift+right",0x11,0x10,0x27);
        VerifyKey("ctrl+0",0x11,0x30);
        VerifyKey("ctrl+plus",0x11,0xbb);
        VerifyKey("ctrl+minus",0x11,0xbd);
        Console.WriteLine("PASS: 27 v15 desktop keys, modifier order and flags");
        using var schema=JsonDocument.Parse(File.ReadAllBytes("../computeruse/protocol/computer-use-v1.schema.json"));
        foreach(var op in schema.RootElement.GetProperty("$defs").GetProperty("op").GetProperty("oneOf").EnumerateArray()){
            var fields=op.GetProperty("properties");
            if(!fields.TryGetProperty("key",out var field)) continue;
            var kind=fields.GetProperty("kind").GetProperty("const").GetString()!;
            foreach(var v in field.GetProperty("enum").EnumerateArray()){
                var key=v.GetString()!;
                var seq=FullDesktopInput.Build(new(kind,Ref:"keyboard",Key:key),layout,false);
                Assert(seq.Length==key.Split('+').Length*2&&seq.All(e=>e.Type==1&&e.KeyTag==FullDesktopInput.Marker),key);
                for(int i=0;i<seq.Length/2;i++) {
                    var up=seq[seq.Length-i-1];
                    Assert(seq[i].Key==up.Key&&seq[i].KeyboardFlags+2==up.KeyboardFlags,key);
                }
            }
        }
        var typing=FullDesktopInput.Build(new("type",Ref:"keyboard",Text:"中文🎤"),layout,false);
        Assert(typing.Length==12&&typing[4].Scan=='中'&&typing[6].Scan=='文'&&typing[4].KeyboardFlags==4&&typing[5].KeyboardFlags==6,"unicode");
        var click=FullDesktopInput.Build(new("click",X:0,Y:0),layout,false);
        Assert(click.Length==3&&click[0].Flags==0xc001&&click[0].MouseTag!=0&&click[1].Flags==2&&click[2].Flags==4,"one click");
        Assert(FullDesktopInput.Build(new("drag",X:25,Y:100,ToX:120,ToY:240),layout,false).Length==15,"drag");
        Assert(FullDesktopInput.Build(new("wheel",X:5,Y:100,Steps:2,Direction:"down"),layout,false)[1].Data==-240,"wheel");
        Reject(new("press",Ref:"keyboard",Key:"ctrl+l"));
        Reject(new("hotkey",Ref:"keyboard",Key:"f11"));
        Reject(new("press",Ref:"keyboard",Key:"f6"),true);
        Reject(new("press",Ref:"keyboard",Key:"f4"),true);
        Reject(new("press",Ref:"keyboard",Key:"f13"));
        Reject(new("hotkey",Ref:"keyboard",Key:"alt+f4"));
        Reject(new("hotkey",Ref:"keyboard",Key:"ctrl+alt+f10"));
        Reject(new("hotkey",Ref:"keyboard",Key:"win+l"));
        Reject(new("hotkey",Ref:"keyboard",Key:"ctrl+shift+s"));
        Reject(new("hotkey",Ref:"keyboard",Key:"ctrl+shift+i"));
        Reject(new("hotkey",Ref:"keyboard",Key:"win+r"));
        Reject(new("type",Ref:"keyboard",Text:"unsafe:value"));
        Reject(new("type",Ref:"bad",Text:"text"));
        Reject(new("press",Ref:"keyboard",Key:"delete"),true);
        Reject(new("type",Ref:"keyboard",Text:"launch.exe"),true);
        Reject(new("click",X:1440,Y:23));
        Console.WriteLine("PASS: virtual screen mapping, click, drag, wheel, Unicode and key whitelist");
    }
}

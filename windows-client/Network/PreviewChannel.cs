using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// A preview never opens a lease, uses the desktop actor, or accepts input.
// The frame returned by Capture remains valid until the next capture.
internal interface IPreviewSource
{
    IPreviewFrames OpenPreview(string principal,CancellationToken token);
}
internal interface IPreviewFrames : IDisposable
{
    bool Authorized { get; }
    ReadOnlyMemory<byte> Capture(PreviewOptions options);
}

internal readonly record struct PreviewOptions(int Fps,int Edge,int Quality)
{
    internal const int MaxBytes=2*1024*1024;
    internal static PreviewOptions Read(JsonElement packet,string conn,HashSet<string> seen)
    {
        packet.Fields("type id conn fps quality");
        int fps=(int)packet.Number("fps",1,15);
        int quality=(int)packet.Number("quality",1,3);
        if (packet.Text("type")!="preview.open" || packet.Key("conn")!=conn ||
            fps is not (1 or 3 or 5 or 10 or 15) || seen.Count>=65536 || !seen.Add(packet.Key("id")))
            throw Wire.Invalid();
        return Preset(fps,quality);
    }
    internal static PreviewOptions Preset(int fps,int quality)=>quality switch {
        1=>new(fps,960,45),2=>new(fps,1440,68),3=>new(fps,2160,85),_=>throw Wire.Invalid()
    };

    internal (int Width,int Height) Size(int width,int height)
    {
        if (width is <1 or >16384 || height is <1 or >16384) throw Wire.Invalid();
        double scale=Math.Min(1,(double)Edge/Math.Max(width,height));
        return (Math.Max(1,(int)Math.Round(width*scale)),Math.Max(1,(int)Math.Round(height*scale)));
    }
}

// Monotonic start-to-start pacing. Encoding, pipe transfer and the
// websocket write all consume the same interval. Never queue missed frames.
internal sealed class PreviewCadence(int fps)
{
    private readonly double period=1000d/fps;
    private double next;

    internal int WaitMilliseconds(double now) => (int)Math.Ceiling(Math.Max(0,next-now));

    internal void Started(double now)
    {
        // Correct timer rounding on the next tick. Rebase after a stall
        // instead of trying to send a burst of obsolete frames.
        next=(now-next >= period/2 ? now : next)+period;
    }
}

internal sealed class PreviewChannel(NodeIdentity identity,IControlledDesktop desktop,Func<bool> interactive,
    Uri origin,CancellationToken life) : IDisposable
{
    // Only the management reader replaces or stops a stream. Join its
    // predecessor off the reader so a slow DXGI close never blocks a heartbeat.
    private CancellationTokenSource? active;
    private Task previous=Task.CompletedTask;
    internal void Stop()
    {
        if (active==null) return;
        var old=active;
        active=null;
        old.Cancel();
        _=previous.ContinueWith(_=>old.Dispose(),TaskScheduler.Default);
    }
    public void Dispose()=>Stop();

    internal void Replace(JsonElement packet,string conn,HashSet<string> seen,string version,bool ready)
    {
        Stop();
        try
        {
            var options=PreviewOptions.Read(packet,conn,seen);
            if (version is not ("pogo-win/17" or "pogo-win/18" or "pogo-win/19" or "pogo-win/20") || !ready || !Allowed() || desktop is not IPreviewSource source) return;
            string id=packet.Key("id");
            active=CancellationTokenSource.CreateLinkedTokenSource(life);
            var ct=active.Token;
            var prior=previous;
            previous=Task.Run(async ()=>
            {
                try
                {
                    await prior;
                    if (!ct.IsCancellationRequested && Allowed())
                        await Stream(source,options,id,conn,ct);
                }
                catch { /* A preview failure never terminates management or control. */ }
            });
        }
        catch { /* Invalid, duplicate or stale challenges cannot open a stream. */ }
    }

    private bool Allowed()=>!life.IsCancellationRequested && !desktop.SelfTest && !identity.SelfTest &&
        desktop.ConnectedAccess && interactive();

    private async Task Stream(IPreviewSource source,PreviewOptions options,string id,string conn,CancellationToken ct)
    {
        using var socket=new ClientWebSocket();
        using var handler=new HttpMessageInvoker(Transport.Handler(origin,identity.Pin,identity.Certificate));
        var endpoint=new UriBuilder(origin){Scheme="wss",Port=origin.Port,Path="/node/v1/preview"}.Uri;
        using var opening=CancellationTokenSource.CreateLinkedTokenSource(ct);
        opening.CancelAfter(7000);
        await DeviceChannel.Connect(socket,endpoint,handler,identity.Subprotocol,opening.Token);
        if (!Allowed()) return;
        var hello=JsonSerializer.SerializeToUtf8Bytes(new {type="preview.hello",id,conn},Wire.Json);
        await socket.SendAsync(hello.AsMemory(),WebSocketMessageType.Text,true,opening.Token);
        var ready=await DeviceChannel.Receive(socket,opening.Token);
        ready.Fields("type id conn");
        if (ready.Text("type")!="preview.ready" || ready.Key("id")!=id || ready.Key("conn")!=conn || !Allowed()) return;
        await Pump(socket,source,identity.Principal,options,Allowed,ct);
    }

    internal static async Task Pump(WebSocket socket,IPreviewSource source,string principal,PreviewOptions options,
        Func<bool> allowed,CancellationToken ct)
    {
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=lifetime.Token;
        using var abort=token.Register(socket.Abort);
        // There are no application ACKs. EOF, close, or any data from the
        // viewer immediately cancels capture, including an ongoing send.
        async Task Watch()
        {
            try { await socket.ReceiveAsync(new byte[1].AsMemory(),token); }
            catch { }
            finally { lifetime.Cancel(); }
        }
        Task watch=Watch();
        try
        {
            await Task.Factory.StartNew(()=>
            {
                if (token.IsCancellationRequested || !allowed()) return;
                using var frames=source.OpenPreview(principal,token);
                bool Live()=>!token.IsCancellationRequested && allowed() && frames.Authorized;
                var cadence=new PreviewCadence(options.Fps);
                var clock=Stopwatch.StartNew();
                while (Live())
                {
                    int wait=cadence.WaitMilliseconds(clock.Elapsed.TotalMilliseconds);
                    if ((wait>0 && token.WaitHandle.WaitOne(wait)) || !Live()) return;
                    cadence.Started(clock.Elapsed.TotalMilliseconds);
                    var jpeg=frames.Capture(options);
                    if (jpeg.Length is <4 or >PreviewOptions.MaxBytes ||
                        jpeg.Span[0]!=255 || jpeg.Span[1]!=216 || jpeg.Span[^2]!=255 || jpeg.Span[^1]!=217 || !Live()) return;
                    using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(2000);
                    socket.SendAsync(jpeg,WebSocketMessageType.Binary,true,limit.Token).AsTask().GetAwaiter().GetResult();
                }
            },token,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        finally { lifetime.Cancel(); await watch; }
    }
}

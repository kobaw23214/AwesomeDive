using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// One instance, one connection. No command, control token or window survives
// the read pump. Only the identity, fence and minimal receipts outlive it.
internal sealed partial class NodeClient(NodeIdentity identity, IControlledDesktop desktop, Action<string> report,
    Action<string, string, string>? record = null)
{
    private sealed class Lease(string id, long fence, LeaseRequest request)
    {
        public readonly string Id = id;
        public readonly long Fence = fence;
        public readonly LeaseRequest Request = request;
        public readonly string Window = Wire.Id();
        // Abort releases the current grant under gate. No callback on the
        // long-lived connection should retain already closed grants.
        public readonly CancellationTokenSource Cancel = new();
        // The gateway closes its approval prompt after 120 s. Let the
        // gateway initiate that stop first and retain a bounded local guard.
        public long HardEnd = Now + 130_000;
        public long LiveEnd = long.MaxValue;
        public volatile bool Granted;
        public bool Paused;
        public volatile bool PublishViews;
        public string[] Capabilities = [];
        public long Sequence;
        public Snapshot? Snapshot;
        public FrameDelta? Previous;
        public bool Current => !Cancel.IsCancellationRequested && Now < Interlocked.Read(ref HardEnd) && Now < Interlocked.Read(ref LiveEnd);
    }

    private static long Now => Environment.TickCount64;
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource life = new();
    private readonly HashSet<string> seen = new();
    private readonly object gate = new();
    private string conn = "";
    private int watchdog;
    private GatewayClock clock = null!;
    private HttpClient http = null!;
    private volatile Lease? active;
    private Task work = Task.CompletedTask;
    private Task views = Task.CompletedTask;
    private sealed record StopWait(string Id, string Lease, long Fence, long Deadline, bool Disconnect);
    private volatile StopWait? stopping;
    private (string Id, long Fence)? retired;
    private int started;
    private bool singleUse;
    private string clientVersion = "";
    private bool opened;

    public async Task RunAsync(CancellationToken token)
    {
        identity.BeginConnection();
        try { await Task.Run(() => Run(token, null)).ConfigureAwait(false); }
        finally { identity.EndConnection(); }
    }

    // ManagementClient owns the identity for the entire operator session.
    // This socket is a single reply to an authenticated, fresh control.open.
    internal Task RunControlAsync(string open, CancellationToken token) => Run(token, open);

    private async Task Run(CancellationToken token, string? open)
    {
        if (Interlocked.Exchange(ref started, 1) != 0 || identity.SelfTest != desktop.SelfTest) throw Wire.Invalid();
        singleUse = open != null;
        var origin = Transport.Origin(identity.Server);
        var endpoint = new UriBuilder(origin) { Scheme = "wss", Port = origin.Port, Path = "/node/v1/connect" }.Uri;
        using var handler = new HttpMessageInvoker(Transport.Handler(origin, identity.Pin, identity.Certificate));
        using var frames = Transport.Http(origin, identity.Pin, identity.Certificate);
        http = frames;
        using var lifetime = token.Register(Abort);
        using var expiry = new CancellationTokenSource(identity.Certificate.NotAfter.ToUniversalTime() - DateTime.UtcNow);
        using var expiring = expiry.Token.Register(Abort);
        desktop.StopRequested += StopLocal;
        Task timer = Task.CompletedTask;
        try
        {
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            opening.CancelAfter(10000);
            await DeviceChannel.Connect(socket, endpoint, handler, identity.Subprotocol, opening.Token);
            opening.CancelAfter(5000);
            var hello = Wire.Id();
            var sent = Now;
            clientVersion = singleUse ? DeviceChannel.Version(desktop)
                : desktop.SelfTest ? "pogo-win-test/2" : "pogo-win/2";
            await Send(new
            {
                type = "hello",
                id = hello,
                device = identity.Device,
                login = open ?? Wire.Id(),
                client_version = clientVersion,
                capabilities = desktop.Capabilities,
                state = "ready"
            });
            var m = await Receive(opening.Token);
            m.Fields("type id conn reply_to ping_ms renew_ms watchdog_ms server_time_ms");
            if (m.Text("type") != "welcome" || m.Key("reply_to") != hello) throw Wire.Invalid();
            conn = m.Key("conn");
            m.Number("ping_ms", 1000, 60000);
            watchdog = (int)Math.Min(10000, m.Number("watchdog_ms", 3000, 30000));
            if (m.Number("renew_ms", 1000, 10000) >= watchdog) throw Wire.Invalid();
            clock = new GatewayClock(sent, Now, m.Number("server_time_ms"));
            report("已连接");
            timer = Watch();
            while (!life.IsCancellationRequested) await Handle(await Receive(life.Token));
        }
        catch (EndOfStreamException) when (socket.CloseStatus is WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable)
        {
            if (active is { } l) Release(l);
            using var grace = new CancellationTokenSource(1000);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, grace.Token);
        }
        finally
        {
            desktop.StopRequested -= StopLocal;
            Abort();
            socket.Dispose();
            await timer;
            // No second executor may start while the previous one can still act.
            await work;
            await views;
        }
    }

    private async Task<JsonElement> Receive(CancellationToken token)
    {
        var packet = await DeviceChannel.Receive(socket, token);
        if (seen.Count >= 65536 || !seen.Add(packet.Key("id"))) throw Wire.Invalid();
        return packet;
    }

    private async Task Send(object packet, Lease? owner = null, long? changed = null)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(packet, Wire.Json);
        if (data.Length > Wire.MaxBytes) throw Wire.Invalid();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        timeout.CancelAfter(2000);
        await writer.WaitAsync(timeout.Token);
        try
        {
            if (owner != null)
            {
                lock (gate)
                {
                    if (owner != active) throw new OperationCanceledException();
                    // Check a queued notification at the writer gate. Never
                    // carry a pre-pause revision across a new resume ACK.
                    if (changed != null && (!owner.PublishViews ||
                        desktop is not IRealtimeSource source || source.ViewRevision != changed)) return;
                    if (!owner.Current)
                    {
                        StopLocal("TIMEOUT", owner);
                        throw new OperationCanceledException();
                    }
                }
            }
            await socket.SendAsync(data.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        }
        finally { writer.Release(); }
    }

    // The producer coalesces in memory. No queue of old frames, uploads,
    // unbounded pending sends or dependency on the model request lifecycle.
    private async Task PublishViews(Lease lease, IRealtimeSource source)
    {
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        long sent = 0;
        try
        {
            while (await tick.WaitForNextTickAsync(lease.Cancel.Token))
            {
                if (!lease.PublishViews || !lease.Current || active != lease) continue;
                long seq = source.ViewRevision;
                if (seq <= sent) continue;
                await Send(new
                {
                    type = "view.changed", id = Wire.Id(), conn, lease = lease.Id,
                    fence = lease.Fence, window = lease.Window, seq
                }, lease, seq);
                sent = seq;
            }
        }
        catch (OperationCanceledException) when (lease.Cancel.IsCancellationRequested) { }
        catch { Abort(); }
    }

    private async Task Watch()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        try
        {
            while (await timer.WaitForNextTickAsync(life.Token))
            {
                if (active is { Current: false } expired) StopLocal("TIMEOUT", expired);
                if (stopping is { } pending && Now >= pending.Deadline)
                {
                    lock (gate)
                    {
                        if (stopping == pending) Abort();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (life.IsCancellationRequested) { }
        catch { Abort(); }
    }

    // Detach synchronously, before waiting for any network, journal or UI work.
    private bool Release(Lease lease)
    {
        lock (gate)
        {
            if (active != lease) return false;
            retired = (lease.Id, lease.Fence);
            active = null;
            lease.Previous = null;
            lease.Cancel.Cancel();
            desktop.Release();
            return true;
        }
    }

    private void Abort()
    {
        lock (gate)
        {
            if (life.IsCancellationRequested) return;
            if (active is { } lease) Release(lease);
            life.Cancel();
        }
        socket.Abort();
    }

    private void StopLocal(string reason) => StopLocal(reason, null);

    private void StopLocal(string reason, Lease? expected)
    {
        Lease? lease;
        string id;
        lock (gate)
        {
            lease = active;
            if (lease == null || (expected != null && expected != lease)) return;
            id = Wire.Id();
            bool disconnect = reason is not ("USER_TAKEOVER" or "TARGET_CHANGED" or "TIMEOUT");
            stopping = new(id, lease.Id, lease.Fence, Now + 3000, disconnect);
            Release(lease);
        }
        // No new grant until the gateway confirms this exact stop. Do not
        // set a timer on life: a late timer could tear down the next lease.
        _ = Task.Run(async () =>
        {
            try
            {
                await Send(new { type = "stop", id, conn, lease = lease.Id, fence = lease.Fence, reason });
            }
            catch { Abort(); }
        });
    }

    private Task Reject(JsonElement m, string code, string? status = null) =>
        Send(new { type = "error", id = Wire.Id(), conn, reply_to = m.Key("id"), code, status });

    private async Task Handle(JsonElement m)
    {
        if (m.Key("conn") != conn) throw Wire.Invalid();
        var type = m.Text("type");
        var reply = m.Key("id");
        // Receipt reconciliation and leasing are mutually exclusive on a
        // managed control channel. An old channel can never grant again.
        if (singleUse && type is "receipt.get" or "lease.request")
        {
            if (opened) throw Wire.Invalid();
            opened = true;
        }
        if (type == "stopped")
        {
            m.Fields("type id conn reply_to lease fence", "unresolved_action_id");
            lock (gate)
            {
                if (stopping is not { } pending || m.Key("reply_to") != pending.Id) return;
                if (m.Key("lease") != pending.Lease || m.Number("fence") != pending.Fence)
                    throw Wire.Invalid();
                if (pending.Disconnect || Now >= pending.Deadline) Abort();
                else stopping = null;
            }
            return;
        }
        if (type == "receipt.get")
        {
            m.Fields("type id conn action_id");
            var action = m.Key("action_id");
            var r = identity.Receipt(action) ?? new("unknown");
            await Send(new { type = "receipt", id = Wire.Id(), conn, reply_to = reply, action_id = action, status = r.Status, evidence = r.Evidence });
            return;
        }
        var leaseId = m.Key("lease");
        var fence = m.Number("fence");
        if (type == "stop")
        {
            m.Fields("type id conn lease fence reason");
            if (m.Key("reason") is not ("USER_STOP" or "USER_TAKEOVER" or "LOCKED" or "RUN_END" or "TIMEOUT" or "REVOKED" or "TARGET_CHANGED" or "CAPABILITY_CHANGED" or "LOCAL_FAILURE")) throw Wire.Invalid();
            // A gateway stop can cross our local stop or the operator's
            // rejection. Acknowledge both directions independently; a late
            // stop for the retired lease must never close its successor.
            bool acknowledged;
            lock (gate)
            {
                if (active is { } target && target.Id == leaseId && target.Fence == fence)
                    Release(target);
                acknowledged = retired == (leaseId, fence);
            }
            if (acknowledged)
                await Send(new { type = "stopped", id = Wire.Id(), conn, reply_to = reply, lease = leaseId, fence });
            else await Reject(m, "STALE_LEASE");
            return;
        }
        if (type == "lease.request")
        {
            LeaseRequest request = Wire.Lease(m,clientVersion);
            if (request.Principal != identity.Principal || request.FullDesktop && !desktop.ConnectedAccess ||
                (request.Mode != "local_confirm" &&
                !(request.Mode == "realtime" && singleUse && !desktop.SelfTest && desktop is IRealtimeSource) &&
                !(request.Mode == "applications" && singleUse && !desktop.SelfTest && desktop is IApplicationSource)) ||
                request.Capabilities.Any(x => !desktop.Capabilities.Contains(x)))
            {
                await Reject(m, "DENIED");
                return;
            }
            Lease? created = null;
            lock (gate)
            {
                if (active == null && stopping == null && work.IsCompleted && !life.IsCancellationRequested)
                    active = created = new Lease(leaseId, fence, request);
            }
            if (created == null) await Reject(m, "BUSY");
            else Start(created, () => Grant(created, m));
            return;
        }
        Lease? l;
        lock (gate)
        {
            // An already queued renew/act from the retired grant cannot
            // revive it, nor should it disrupt a stop already on the wire.
            if (retired == (leaseId, fence)) return;
            l = active;
        }
        if (l == null || l.Id != leaseId || l.Fence != fence)
        {
            await Reject(m, "STALE_LEASE", type == "act" ? "unknown" : null);
            return;
        }
        if (!l.Current) { StopLocal("TIMEOUT", l); return; }
        if (!l.Granted) throw Wire.Invalid();
        if (type == "lease.renew")
        {
            m.Fields("type id conn lease fence server_time_ms");
            clock.Update(m.Number("server_time_ms"));
            Interlocked.Exchange(ref l.LiveEnd, Now + watchdog);
            try { await Send(new { type = "lease.renewed", id = Wire.Id(), conn, reply_to = reply, lease = leaseId, fence }, l); }
            catch (OperationCanceledException) when (l.Cancel.IsCancellationRequested && !life.IsCancellationRequested) { }
            return;
        }
        if (m.Key("window") != l.Window) throw Wire.Invalid();
        if (type is not ("observe" or "act" or "lease.control")) throw Wire.Invalid();
        // One command at a time. A reply may have reached the peer a few
        // microseconds before its local send continuation finishes.
        if (!work.IsCompleted) await work.WaitAsync(TimeSpan.FromMilliseconds(50), life.Token);
        if (type == "lease.control")
        {
            m.Fields("type id conn lease fence window mode");
            string mode = m.Key("mode");
            if (mode is not ("pause" or "resume")) throw Wire.Invalid();
            if (l.Paused == (mode == "pause")) { await Reject(m, "DENIED"); return; }
            Start(l, () => Control(l, reply, mode));
            return;
        }
        if (l.Paused)
        {
            await Reject(m, "DENIED", type == "act" ? "not_executed" : null);
            return;
        }
        Start(l, () => type == "observe" ? Observe(l, m) : Act(l, m));
    }

    private async Task Control(Lease l, string reply, string mode)
    {
        // The gateway drains the old command first. The same watchdog,
        // expiry, lease, sequence and local emergency stop stay in effect.
        l.Snapshot = null;
        l.Previous = null;
        bool pause = mode == "pause";
        l.PublishViews = false;
        await desktop.SetPausedAsync(pause, l.Cancel.Token);
        l.Cancel.Token.ThrowIfCancellationRequested();
        l.Paused = pause;
        await Send(new
        {
            type = "lease.controlled", id = Wire.Id(), conn, reply_to = reply,
            lease = l.Id, fence = l.Fence, window = l.Window, mode
        }, l);
        if (!pause && l.Request.Mode == "realtime") l.PublishViews = true;
    }

    private void Start(Lease l, Func<Task> action)
    {
        work = Task.Run(async () =>
        {
            try
            {
                if (l.Current) await action();
            }
            catch (OperationCanceledException) when (l.Cancel.IsCancellationRequested) { }
            catch { Abort(); }
        });
    }

    private async Task Grant(Lease l, JsonElement m)
    {
        var r = l.Request;
        bool writes = ApprovalScope.Writes(r.Capabilities);
        if (!identity.Reserve(l.Fence, writes, singleUse && desktop.ConnectedAccess ? r.Run : null))
        {
            if (Release(l)) await Reject(m, "DENIED");
            return;
        }
        l.Cancel.Token.ThrowIfCancellationRequested();
        bool approved;
        try { approved = await desktop.RequestAsync(r, l.Cancel.Token); }
        catch (InvalidOperationException) { approved = false; }
        if (!approved)
        {
            if (Release(l)) await Reject(m, "DENIED");
            return;
        }
        lock (gate)
        {
            if (active != l) return;
            if (!l.Current) { StopLocal("TIMEOUT", l); return; }
            l.Capabilities = desktop.GrantedCapabilities;
            // The UI can revoke its permit just before calling StopLocal.
            // Never serialize an invalid or empty approval in this gap.
            if (!ApprovalScope.Valid(r.Capabilities, l.Capabilities) || r.WindowBatch && !l.Capabilities.Contains("invoke") ||
                r.Mode == "realtime" && !l.Capabilities.Contains("image")) { StopLocal("TARGET_CHANGED", l); return; }
            Interlocked.Exchange(ref l.HardEnd, Now + r.TtlMs);
            Interlocked.Exchange(ref l.LiveEnd, Now + watchdog);
            l.Granted = true;
        }
        await Send(new
        {
            type = "lease.granted",
            id = Wire.Id(),
            conn,
            reply_to = m.Key("id"),
            lease = l.Id,
            fence = l.Fence,
            window = l.Window,
            capabilities = l.Capabilities,
            full_desktop = r.FullDesktop ? true : (bool?)null,
            close_visible = r.CloseVisible ? true : (bool?)null,
            window_action = r.WindowAction,
            view_inventory = r.ViewInventory,
            desktop_overview = r.DesktopOverview ? true : (bool?)null,
            desktop_fusion = r.DesktopFusion ? true : (bool?)null,
            ttl_ms = r.TtlMs
        }, l);
        if (r.Mode == "realtime" && desktop is IRealtimeSource source)
        {
            l.PublishViews = true;
            views = PublishViews(l, source);
        }
    }
}

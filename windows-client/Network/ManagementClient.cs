using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// The operator's connection lasts only for this process and until the local
// cancellation token fires. Recovery establishes presence, never an old grant.
internal sealed class ManagementClient(NodeIdentity identity, IControlledDesktop desktop,
    Action<string> state, Action<string, string, string> record, Func<bool> interactive,
    Action<DiveDisplay>? display = null)
{
    private int started, retrySeconds;
    internal int RetrySeconds => Volatile.Read(ref retrySeconds);
    private static long Now => Environment.TickCount64;

    internal static int Backoff(int attempt) => attempt switch
    {
        <= 0 => 1, 1 => 2, 2 => 4, 3 => 8, 4 => 15, _ => 30
    };

    internal static bool Transient(Exception error)
    {
        // TLS authentication failures are often wrapped in an HTTP or
        // WebSocket exception. Inspect the cause before retrying any I/O.
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            if (e is AuthenticationException or CryptographicException or InvalidDataException or JsonException)
                return false;
            if (e is HttpRequestException { StatusCode: { } code } &&
                (int)code is >= 300 and < 500 and not 408 and not 429) return false;
        }
        return error is WebSocketException or HttpRequestException or IOException or SocketException
            or OperationCanceledException or TimeoutException;
    }

    public async Task RunAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref started, 1) != 0 || identity.SelfTest != desktop.SelfTest)
            throw Wire.Invalid();
        identity.BeginConnection();
        try
        {
            var remaining = identity.Certificate.NotAfter.ToUniversalTime() - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new CryptographicException();
            using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
            expiry.CancelAfter(remaining);
            try { await Task.Run(() => Run(expiry.Token), expiry.Token).ConfigureAwait(false); }
            catch (Exception) when (expiry.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                throw new CryptographicException("设备证书已过期。");
            }
        }
        finally
        {
            Volatile.Write(ref retrySeconds, 0);
            identity.EndConnection();
        }
    }

    private async Task Run(CancellationToken token)
    {
        var origin = Transport.Origin(identity.Server);
        int failure = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long connected = 0;
            try { await Session(origin, () => connected = Now, token); }
            catch (Exception ex) when (!token.IsCancellationRequested && Transient(ex)) { }
            token.ThrowIfCancellationRequested();
            // A peer which drops us immediately after each welcome must
            // still back off. Reset after a stable management connection.
            if (connected != 0 && Now - connected >= 30000) failure = 0;
            int seconds = Backoff(failure++);
            Volatile.Write(ref retrySeconds, seconds);
            state("reconnecting");
            record("connection", "管理连接中断", $"{seconds} 秒后重试，不会继续此前任务。");
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
        }
    }

    internal static (string Type, string Id, DiveDisplay? Caption) ReadRequest(
        JsonElement packet, string conn, HashSet<string> seen, string version = "")
    {
        var id = packet.Key("id");
        string type = packet.Text("type");
        DiveDisplay? caption = null;
        if (type == "dive.display") caption = DiveDisplay.Parse(packet, version);
        else
        {
            packet.Fields("type id conn");
            if (type is not ("control.open" or "desktop.query")) throw Wire.Invalid();
        }
        if (packet.Key("conn") != conn || seen.Count >= 65536 || !seen.Add(id)) throw Wire.Invalid();
        return (type, id, caption);
    }

    private DesktopList? Query(CancellationToken ct)
    {
        try
        {
            if (!ct.IsCancellationRequested && !desktop.SelfTest && desktop is IApplicationSource source &&
                interactive() && source.ReadApplications(identity.Principal, ct) is { Valid: true } list &&
                !ct.IsCancellationRequested && interactive()) return list;
        }
        catch (Exception) { /* An unavailable native component denies only this read. */ }
        return null;
    }

    private async Task Session(Uri origin, Action welcome, CancellationToken token)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        using var handler = new HttpMessageInvoker(Transport.Handler(origin, identity.Pin, identity.Certificate));
        var endpoint = new UriBuilder(origin) { Scheme = "wss", Port = origin.Port, Path = "/node/v1/management" }.Uri;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var life = lifetime.Token;
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(life);
        opening.CancelAfter(10000);
        await DeviceChannel.Connect(socket, endpoint, handler, identity.Subprotocol, opening.Token);

        async Task Send(object packet)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet, Wire.Json);
            if (bytes.Length > Wire.MaxBytes) throw Wire.Invalid();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(life);
            limit.CancelAfter(2000);
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, limit.Token);
        }

        bool ready = interactive();
        var captions = new DiveDisplayOrder();
        var version = DeviceChannel.Version(desktop);
        string hello = Wire.Id();
        opening.CancelAfter(5000);
        await Send(new
        {
            type = "hello", id = hello, device = identity.Device, login = Wire.Id(),
            client_version = version,
            capabilities = desktop.Capabilities, state = ready ? "ready" : "locked"
        });
        var m = await DeviceChannel.Receive(socket, opening.Token);
        m.Fields("type id conn reply_to ping_ms renew_ms watchdog_ms server_time_ms");
        if (m.Text("type") != "welcome" || m.Key("reply_to") != hello) throw Wire.Invalid();
        string conn = m.Key("conn");
        m.Number("ping_ms", 1000, 60000);
        if (m.Number("renew_ms", 1000, 10000) >= m.Number("watchdog_ms", 3000, 30000)) throw Wire.Invalid();
        m.Number("server_time_ms");
        var seen = new HashSet<string>(StringComparer.Ordinal) { m.Key("id") };
        using var preview = new PreviewChannel(identity,desktop,interactive,origin,life);
        life.ThrowIfCancellationRequested();
        welcome();
        Volatile.Write(ref retrySeconds, 0);
        state(ready ? "online" : "locked");

        using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        Task<bool> tick = clock.WaitForNextTickAsync(life).AsTask();
        Task<JsonElement> receive = DeviceChannel.Receive(socket, life);
        CancellationTokenSource? operation = null;
        Task? control = null;
        string? pending = null;
        long requested = 0;
        long heartbeat = Now + 5000;
        CancellationTokenSource? reading = null;
        Task<DesktopList?>? query = null;
        string? replyTo = null;
        Task Denied(string reply) => Send(new { type = "desktop.denied", id = Wire.Id(), conn, reply_to = reply });
        try
        {
            while (true)
            {
                // One reader, one writer. Never block the heartbeat while the
                // preceding control socket is closing or its worker drains.
                if (query != null && control != null) await Task.WhenAny(receive, tick, control, query);
                else if (query != null) await Task.WhenAny(receive, tick, query);
                else if (control != null) await Task.WhenAny(receive, tick, control);
                else await Task.WhenAny(receive, tick);
                life.ThrowIfCancellationRequested();
                if (control?.IsCompleted == true)
                {
                    await control;
                    control = null;
                    operation!.Dispose();
                    operation = null;
                }
                if (receive.IsCompleted)
                {
                    var packet = await receive;
                    if (packet.Text("type") == "preview.open")
                        preview.Replace(packet,conn,seen,version,ready);
                    else
                    {
                        var (type, id, caption) = ReadRequest(packet, conn, seen, version);
                        if (caption != null)
                        {
                            if (ready && interactive() && desktop.ConnectedAccess && captions.Accept(caption))
                                display?.Invoke(caption);
                        }
                        else if (type == "desktop.query")
                        {
                            // No inventory cache or background polling. At most one
                            // worker may be in native code, even when it times out.
                            if (query != null || !ready || !interactive()) await Denied(id);
                            else
                            {
                                reading = CancellationTokenSource.CreateLinkedTokenSource(life);
                                reading.CancelAfter(2500);
                                replyTo = id;
                                var ct = reading.Token;
                                query = Task.Run(() => Query(ct));
                            }
                        }
                        else
                        {
                            if (pending != null) throw Wire.Invalid();
                            if (ready && interactive()) { pending = id; requested = Now; }
                        }
                    }
                    receive = DeviceChannel.Receive(socket, life);
                }
                if (tick.IsCompleted)
                {
                    if (!await tick) return;
                    tick = clock.WaitForNextTickAsync(life).AsTask();
                    bool current = interactive();
                    if (!current || !desktop.ConnectedAccess) preview.Stop();
                    if (current != ready || Now >= heartbeat)
                    {
                        if (!current) { captions.Retire(); pending = null; operation?.Cancel(); reading?.Cancel(); }
                        if (current != ready) state(current ? "online" : "locked");
                        ready = current;
                        await Send(new { type = "presence", id = Wire.Id(), conn, state = ready ? "ready" : "locked" });
                        heartbeat = Now + 5000;
                    }
                }
                if (query != null)
                {
                    if (replyTo != null && (reading!.IsCancellationRequested || !interactive()))
                    {
                        await Denied(replyTo);
                        replyTo = null;
                    }
                    if (query.IsCompleted)
                    {
                        var result = await query;
                        if (replyTo != null)
                        {
                            if (result == null || !ready || !interactive() || reading!.IsCancellationRequested)
                                await Denied(replyTo);
                            else
                            {
                                await Send(new { type = "desktop.snapshot", id = Wire.Id(), conn,
                                    reply_to = replyTo, result.Apps, result.Truncated });
                                record("action", "已分享可用应用名称", "不含窗口标题、路径和图像");
                            }
                        }
                        query = null;
                        replyTo = null;
                        reading!.Dispose();
                        reading = null;
                    }
                }
                if (pending != null && control == null)
                {
                    // A new open can race the previous socket's close frame.
                    // Never reissue it after a lock, reconnect or a long drain.
                    if (ready && interactive() && Now - requested < 8000)
                    {
                        operation = CancellationTokenSource.CreateLinkedTokenSource(life);
                        control = Control(pending, operation.Token);
                    }
                    pending = null;
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            reading?.Dispose();
            socket.Abort();
            try
            {
                if (control != null) await control;
            }
            finally
            {
                operation?.Dispose();
                try { await receive; } catch { /* cancellation after the primary failure */ }
            }
        }
    }

    private async Task Control(string id, CancellationToken token)
    {
        bool opened = false;
        var node = new NodeClient(identity, desktop, _ =>
        {
            opened = true;
            record("connection", "已建立任务控制通道", "");
        }, record);
        try { await node.RunControlAsync(id, token); }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception e) when (Transient(e))
        {
            record("connection", "本次控制通道已中断", "请发起新任务，旧操作不会重试。");
        }
        finally
        {
            if (opened) record("connection", "任务控制通道已结束", "");
        }
    }
}

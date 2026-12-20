using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

internal sealed partial class NodeClient
{
    private sealed record Image(string FrameId, int Width, int Height, string Sha256, long? Revision = null, int? TargetWidth = null, int? TargetHeight = null);
    private sealed record Snapshot(string Id, long Until, DesktopNode[] Nodes, Image? Image, string? LocalFrameId);

    private async Task<Image> Upload(Lease lease, string requestId, string ticket, Screenshot frame, CancellationToken token)
    {
        if (frame.Width is < 1 or > 4096 || frame.Height is < 1 or > 4096 ||
            frame.Width * frame.Height > 4_000_000 || frame.Png.Length is < 1 or > 2 * 1024 * 1024) throw Wire.Invalid();
        var hash = Convert.ToHexStringLower(SHA256.HashData(frame.Png));
        bool offered = lease.Request.DesktopFusion && FrameDelta.Offered(ticket) && frame.Png.Length >= 1024;
        var previous = Interlocked.Exchange(ref lease.Previous, null);
        byte[]? delta = offered ? previous?.Encode(ticket, frame, hash) : null;
        try
        {
            using var content = new ByteArrayContent(delta ?? frame.Png);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            if (offered) content.Headers.Add("Pogo-Frame-Codec", FrameDelta.Codec);
            if (delta != null) content.Headers.ContentEncoding.Add(FrameDelta.Codec);
            var result = await Transport.Post(http, "/node/v1/frames/" + requestId, content, ticket, token);
            if (result.Number("width") != frame.Width || result.Number("height") != frame.Height ||
                result.Text("sha256") != hash) throw Wire.Invalid();
            string id = result.Key("frame_id");
            if (offered)
            {
                var index = new FrameDelta(id, frame, hash);
                lock (gate)
                    if (active == lease && lease.Current && !lease.Paused) lease.Previous = index;
            }
            return new(id, frame.Width, frame.Height, hash, TargetWidth:frame.TargetWidth, TargetHeight:frame.TargetHeight);
        }
        finally
        {
            if (delta != null) CryptographicOperations.ZeroMemory(delta);
        }
    }

    private async Task Observe(Lease l, JsonElement m)
    {
        m.Fields("type id conn lease fence window mode", "upload_ticket expand");
        l.Snapshot = null;
        string mode = m.Key("mode");
        bool visual = mode == "visual";
        if (mode is not ("semantic" or "visual") || visual != m.TryGetProperty("upload_ticket", out _)) throw Wire.Invalid();
        if (!visual && l.Request.FullDesktop || visual && !l.Capabilities.Contains("image") || m.TryGetProperty("expand", out _))
        {
            await Reject(m, "DENIED");
            return;
        }
        long startedAt = Now;
        DesktopObservation view;
        try { view = await desktop.ObserveAsync(visual, l.Cancel.Token); }
        catch (Exception) when (l.Cancel.IsCancellationRequested) { return; }
        catch (DesktopReadException e) when (l.Request.FullDesktop)
        {
            l.Previous = null;
            if (active == l && l.Current) await Reject(m, e.Code);
            return;
        }
        catch (InvalidOperationException)
        {
            if (Release(l)) await Reject(m, "TARGET_CHANGED");
            return;
        }
        try
        {
            if (view.Nodes.Length > 128 || visual != (view.Frame != null) ||
                view.Nodes.Select(n => n.Ref).Distinct().Count() != view.Nodes.Length) throw Wire.Invalid();
            // Only actions explicitly advertised in this one observation and
            // separately approved on this lease may be selected by the host.
            var nodes = view.Nodes.Select(n => n with
            {
                Actions = n.Actions.Where(a => l.Capabilities.Contains(DesktopAction.Capability(a))).Distinct().ToArray()
            }).ToArray();
            string reply = m.Key("id");
            if (active != l || !l.Current) return;
            if (view.Frame is { } pic)
            {
                if (l.Request.DesktopOverview)
                {
                    if (!l.Request.DesktopFusion || pic.TargetWidth is not int w || pic.TargetHeight is not int h ||
                        w <= 0 || h <= 0 || w >= pic.Width || h > pic.Height) throw Wire.Invalid();
                }
                else if (pic.TargetWidth != null || pic.TargetHeight != null) throw Wire.Invalid();
            }
            Image? frame = view.Frame == null ? null : await Upload(l, reply, m.Text("upload_ticket", 256), view.Frame, l.Cancel.Token);
            if (l.Request.Mode == "realtime" && visual)
            {
                if (frame == null || view.Revision is not (> 0 and <= 9007199254740991)) throw Wire.Invalid();
                frame = frame with { Revision = view.Revision };
            }
            long end = Math.Min(startedAt + 10000, l.HardEnd);
            long valid = end - Now;
            if (valid <= 0)
            {
                await Reject(m, "STALE_OBSERVATION");
                return;
            }
            string observation = Wire.Id();
            l.Snapshot = new(observation, end, nodes, frame, view.Frame?.FrameId);
            await Send(new
            {
                type = "observed",
                id = Wire.Id(),
                conn,
                reply_to = reply,
                lease = l.Id,
                fence = l.Fence,
                window = l.Window,
                observation,
                valid_ms = valid,
                nodes,
                truncated = view.Truncated,
                frame
            }, l);
            record?.Invoke("action", l.Request.FullDesktop ? "已发送桌面画面和控件信息" : visual ? "已发送窗口图像和控件信息" : "已发送控件信息", $"Agent {l.Request.Agent}");
        }
        finally
        {
            // All coordinate transforms live in the local desktop implementation.
            // Never keep the PNG in the lease, transcript, receipt or event log.
            if (view.Frame != null) CryptographicOperations.ZeroMemory(view.Frame.Png);
        }
    }

    private Task Result(Lease l, string reply, string action, ActionOutcome result) =>
        Send(new
        {
            type = "result",
            id = Wire.Id(),
            conn,
            reply_to = reply,
            lease = l.Id,
            fence = l.Fence,
            action_id = action,
            status = result.Status,
            evidence = result.Evidence
        }, l);

    private async Task Act(Lease l, JsonElement m)
    {
        m.Fields("type id conn lease fence window observation action_id seq deadline_ms op");
        string reply = m.Key("id"), action = m.Key("action_id"), observation = m.Key("observation");
        long sequence = m.Number("seq"), deadline = m.Number("deadline_ms");
        var op = Wire.Operation(m.GetProperty("op"),
            l.Request.FullDesktop && clientVersion is "pogo-win/15" or "pogo-win-test/15" or "pogo-win/16" or "pogo-win-test/16"
                or "pogo-win/17" or "pogo-win-test/17" or "pogo-win/18" or "pogo-win-test/18"
                or "pogo-win/19" or "pogo-win-test/19"
                or "pogo-win/20" or "pogo-win-test/20");
        var intent = new { conn, l.Id, l.Fence, l.Window, action, sequence, observation, deadline, op };
        if (identity.Receipt(action, intent) is { } prior)
        {
            await Result(l, reply, action, prior);
            return;
        }
        if (sequence != l.Sequence + 1) throw Wire.Invalid();
        var snap = l.Snapshot;
        if (snap == null || observation != snap.Id || Now >= snap.Until)
        {
            await Reject(m, "STALE_OBSERVATION", "not_executed");
            return;
        }
        if (l.Request.WindowBatch && (op.Kind!="invoke" || !snap.Nodes.Any(n=>n.Ref==op.Ref &&
                n.Name==l.Request.BatchButton && n is {Role:"Button",Actions:["invoke"],Bounds:null,Parent:null,State:null})) ||
            !op.AllowedIn(l.Request.Mode, l.Capabilities, snap.Nodes,
            snap.Image?.FrameId, snap.Image?.TargetWidth ?? snap.Image?.Width ?? 0, snap.Image?.TargetHeight ?? snap.Image?.Height ?? 0, l.Request.FullDesktop))
        {
            await Reject(m, "DENIED", "not_executed");
            return;
        }
        if (op.Spatial) op = op with { FrameId = snap.LocalFrameId };
        int remaining = clock.Remaining(deadline);
        if (remaining <= 0)
        {
            await Reject(m, remaining < 0 ? "CLOCK_SKEW" : "EXPIRED", "not_executed");
            return;
        }

        l.Cancel.Token.ThrowIfCancellationRequested();
        identity.Begin(action, intent);
        l.Sequence = sequence;
        l.Snapshot = null;
        await Send(new { type = "accepted", id = Wire.Id(), conn, reply_to = reply, lease = l.Id, fence = l.Fence, action_id = action }, l);

        // The durable admission already says unknown. Only positive proof of
        // non-dispatch or observed application state may clear that write barrier.
        ActionOutcome outcome = new("not_executed");
        // A renewal can keep the lease alive, but must not extend this
        // already admitted action while its UI provider is busy.
        long until = Math.Min(snap.Until, Math.Min(l.HardEnd, Interlocked.Read(ref l.LiveEnd)));
        long budget = Math.Min(clock.Remaining(deadline), until - Now);
        if (budget > 0 && active == l && l.Current)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(l.Cancel.Token);
            timeout.CancelAfter((int)budget);
            try
            {
                if (l.Request.FullDesktop && op.Kind == "invoke" &&
                    snap.Nodes.Any(n => n.Ref == op.Ref && n.Bounds == null && n.Name.StartsWith("Open · ", StringComparison.Ordinal)))
                {
                    // Cold starts may take longer than the dispatch deadline.
                    // Lease cancellation still interrupts both phases.
                    using var receipt = CancellationTokenSource.CreateLinkedTokenSource(l.Cancel.Token);
                    receipt.CancelAfter((int)Math.Clamp(l.HardEnd - Now, 0, 7500));
                    outcome = await desktop.LaunchAsync(op, timeout.Token, receipt.Token);
                }
                else outcome = await desktop.ActAsync(op, timeout.Token);
            }
            catch { outcome = new("unknown"); }
        }
        if (outcome.Status is not ("verified" or "dispatched" or "not_executed" or "unknown") ||
            (outcome.Status == "verified" ? outcome.Evidence is not ("ui_state" or "application_receipt" or "fresh_observation")
                : outcome.Evidence != null)) outcome = new("unknown");
        identity.Finish(action, outcome);
        record?.Invoke("action", Dialogs.Verb(op.Kind), outcome.Status switch
        {
            "verified" => "已核实执行结果",
            "dispatched" => "已派发，结果未核实，不会重复执行",
            "not_executed" => "未执行",
            _ => "结果未核实，本次任务已停止"
        });
        if (l.Current && active == l) await Result(l, reply, action, outcome);
    }
}

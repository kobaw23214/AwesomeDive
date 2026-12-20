using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Pogo.WindowsClient;

// Both v1 transports use the same bounded gateway-to-node payloads.
// Connection, lease, observation and action bindings are checked by NodeClient.
internal static class Wire
{
    public const string Version = "pogo.cu.v1";
    public const string AwesomeDiveV1 = "awesomedive.v1";
    public static string CheckedSubprotocol(string value) =>
        value is Version or AwesomeDiveV1 ? value : throw Invalid();
    public const int MaxBytes = 256 * 1024;
    public static string Id() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    public static InvalidDataException Invalid() => new("无效的设备协议消息。");
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 6,
        AllowDuplicateProperties = false
    };

    public static JsonElement Parse(ReadOnlyMemory<byte> buffer)
    {
        if (buffer.Length == 0 || buffer.Length > MaxBytes) throw Invalid();
        using var doc = JsonDocument.Parse(buffer, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
        return doc.RootElement.Clone();
    }

    public static void Fields(this JsonElement m, string required, string optional = "")
    {
        if (m.ValueKind != JsonValueKind.Object) throw Invalid();
        var keys = required.Split(' ');
        foreach (var field in keys)
            if (!m.TryGetProperty(field, out _)) throw Invalid();
        var extra = optional.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in m.EnumerateObject())
            if (!keys.Contains(p.Name) && !extra.Contains(p.Name)) throw Invalid();
    }

    public static string Text(this JsonElement m, string field, int max = 96)
    {
        if (!m.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.String) throw Invalid();
        var s = v.GetString()!;
        if (s.Length == 0 || s.EnumerateRunes().Count() > max || s.Any(char.IsControl)) throw Invalid();
        return s;
    }

    public static string Key(this JsonElement m, string field)
    {
        string s = m.Text(field);
        if (!s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) throw Invalid();
        return s;
    }

    public static long Number(this JsonElement m, string field, long min = 1, long max = 9007199254740991)
    {
        if (!m.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.Number ||
            !v.TryGetInt64(out var n) || n < min || n > max) throw Invalid();
        return n;
    }

    public static LeaseRequest Lease(JsonElement m,string version="")
    {
        m.Fields("type id conn lease fence principal agent revision session run model_route capabilities mode ttl_ms", "slot workspace desktop_fusion desktop_overview full_desktop close_visible window_action view_inventory");
        var caps = m.GetProperty("capabilities");
        if (caps.ValueKind != JsonValueKind.Array || caps.GetArrayLength() is < 1 or > 6) throw Invalid();
        var list = caps.EnumerateArray().Select(v => v.GetString() ?? throw Invalid()).ToArray();
        if (!list.Contains("tree") || list.Distinct().Count() != list.Length ||
            list.Any(v => v is not ("tree" or "invoke" or "set_value" or "scroll" or "image" or "point")) ||
            list.Contains("point") && !list.Contains("image")) throw Invalid();
        var mode = m.Key("mode");
        string? slot = m.TryGetProperty("slot", out _) ? m.Key("slot") : null;
        if (mode is not ("preapproved" or "local_confirm" or "applications" or "realtime") ||
            (mode == "preapproved") != (slot != null) ||
            mode == "realtime" && !list.Contains("image") ||
            mode == "applications" && list is not ["tree", "invoke"]) throw Invalid();
        bool fusion = m.TryGetProperty("desktop_fusion", out var field);
        if (fusion && (field.ValueKind != JsonValueKind.True || mode != "realtime")) throw Invalid();
        bool overview = m.TryGetProperty("desktop_overview", out var overviewField);
        if (overview && (!fusion || overviewField.ValueKind != JsonValueKind.True)) throw Invalid();
        bool full = m.TryGetProperty("full_desktop", out var fullField);
        if (full && (fullField.ValueKind != JsonValueKind.True || !fusion || overview || m.TryGetProperty("workspace", out _))) throw Invalid();
        string[]? apps = null;
        if (m.TryGetProperty("workspace", out var scope))
        {
            if (mode != "realtime" || !list.Contains("invoke") || scope.ValueKind != JsonValueKind.Array ||
                scope.GetArrayLength() is < 2 or > 4) throw Invalid();
            apps = scope.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString()! : throw Invalid()).ToArray();
            if (apps.Distinct(StringComparer.OrdinalIgnoreCase).Count() != apps.Length ||
                apps.Any(a => a.Length is < 1 or > 64 || a.TrimEnd() != a ||
                    !(char.IsAsciiLetterOrDigit(a[0]) || a[0] == '_') ||
                    a.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or ' ' or '-')))) throw Invalid();
        }
        bool closeVisible=m.TryGetProperty("close_visible",out var close);
        bool v20=version is "pogo-win/20" or "pogo-win-test/20";
        string? inventory=m.TryGetProperty("view_inventory",out _) ? m.Text("view_inventory") : null;
        bool v19=v20 || version is "pogo-win/19" or "pogo-win-test/19";
        string? action=m.TryGetProperty("window_action",out _) ? m.Text("window_action") : null;
        if (action!=null && !v19 || closeVisible && (close.ValueKind!=JsonValueKind.True ||
            !v19 && version is not ("pogo-win/18" or "pogo-win-test/18"))) throw Invalid();
        var lease=new LeaseRequest(m.Key("principal"), m.Key("agent"), m.Key("revision"), m.Key("session"), m.Key("run"),
            m.Key("model_route"), mode, slot, list, (int)m.Number("ttl_ms", 1000, 600000), apps, fusion, overview, full,closeVisible,action,inventory);
        if (inventory!=null && (!v20 || !lease.ValidInventoryScope)) throw Invalid();
        if (lease.WindowBatch && !lease.ValidBatchScope) throw Invalid();
        return lease;
    }

    public static DesktopAction Operation(JsonElement op, bool desktopV15 = false)
    {
        var kind = op.Key("kind");
        switch (kind)
        {
            case "invoke":
            case "check":
            case "uncheck":
            case "select":
            case "focus":
                op.Fields("kind ref");
                return new(kind, op.Key("ref"));
            case "type":
            case "insert":
            case "set_value":
                op.Fields("kind ref text");
                return new(kind, op.Key("ref"), op.Text("text", 1024));
            case "scroll":
            case "wheel":
                op.Fields(kind == "wheel" ? "kind frame_id x y direction steps" : "kind ref direction steps");
                var direction = op.Key("direction");
                if (direction is not ("up" or "down")) throw Invalid();
                var steps = (int)op.Number("steps", 1, 5);
                if (kind == "wheel")
                    return new(kind, Direction: direction, Steps: steps, FrameId: op.Key("frame_id"),
                        X: (int)op.Number("x", 0, 4095), Y: (int)op.Number("y", 0, 4095));
                return new(kind, op.Key("ref"), Direction: direction, Steps: steps);
            case "press":
            case "hotkey":
                op.Fields("kind ref key");
                var key = op.Text("key", 17); // ctrl+shift+escape
                var reference = op.Key("ref");
                if (!DesktopAction.KeyAllowed(kind, key, reference == "keyboard", desktopV15)) throw Invalid();
                return new(kind, reference, Key: key);
            case "drag":
                op.Fields("kind frame_id x y to_x to_y");
                return new(kind, FrameId: op.Key("frame_id"), X: (int)op.Number("x", 0, 4095), Y: (int)op.Number("y", 0, 4095),
                    ToX: (int)op.Number("to_x", 0, 4095), ToY: (int)op.Number("to_y", 0, 4095));
            case "move":
            case "click":
            case "double_click":
            case "right_click":
            case "point":
                op.Fields("kind frame_id x y");
                return new(kind, FrameId: op.Key("frame_id"), X: (int)op.Number("x", 0, 4095), Y: (int)op.Number("y", 0, 4095));
            default: throw Invalid();
        }
    }
}

// Project a bounded server-time interval using monotonic elapsed time.
// A local wall-clock correction must not revive a stale write.
internal sealed class GatewayClock(long sent, long received, long serverMs)
{
    private long drift;
    private long Latest => serverMs + Environment.TickCount64 - sent + 1;
    public void Update(long value)
    {
        long earliest = serverMs + Environment.TickCount64 - received;
        Interlocked.Exchange(ref drift, Math.Max(0, Math.Max(earliest - value, value - Latest)));
    }

    public int Remaining(long deadline)
    {
        long uncertainty = Interlocked.Read(ref drift);
        if (received - sent + 2 * uncertainty > 2000) return -1;
        long delta = deadline - Latest;
        return delta > 3000 || delta <= uncertainty ? 0 : (int)(delta - uncertainty);
    }
}

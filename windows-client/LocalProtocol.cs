using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Pogo.WindowsClient;

// This is a private, parent/child API. It is not the network wire protocol.
// No paths, window handles, executable names, or model credentials are accepted.
internal sealed record LocalRequest(long Id, string Cmd, string? Task = null, bool Control = false,
    string? Observation = null, JsonElement Op = default, LocalBadgeStatus? Badge = null, DiveDisplay? Display = null,
    LocalMark[]? Marks = null, string? Mark = null, string? Inventory = null, GuideLayers Layers = GuideLayers.Both)
{
    internal static LocalRequest Parse(ReadOnlyMemory<byte> bytes, long previous)
    {
        var m = Wire.Parse(bytes);
        long id = m.Number("id");
        var cmd = m.Key("cmd");
        if (id <= previous || (previous == 0) != (cmd == "start")) throw Wire.Invalid();
        switch (cmd)
        {
            case "start":
                m.Fields("id cmd model");
                m.Text("model", 256);
                return new(id, cmd);
            case "badge":
                m.Fields("id cmd dark mic expanded state", "display");
                string state = m.Key("state");
                if (state is not ("idle" or "listening" or "thinking" or "talking" or "working" or "paused"))
                    throw Wire.Invalid();
                var status = new LocalBadgeStatus(m.GetProperty("dark").GetBoolean(),
                    m.GetProperty("mic").GetBoolean(), m.GetProperty("expanded").GetBoolean(), state);
                DiveDisplay? display = null;
                if (m.TryGetProperty("display", out var caption))
                {
                    caption.Fields("user_text agent_text", "history_entry quiet pending review");
                    if (caption.TryGetProperty("quiet", out var quiet))
                        status = status with { Quiet = quiet.GetBoolean() };
                    if (caption.TryGetProperty("pending", out var pending))
                        status = status with { Pending = LocalMark.Label(pending, 240) };
                    if (caption.TryGetProperty("review",out var review))
                    {
                        if (review.ValueKind != JsonValueKind.True || status.Pending.Length == 0) throw Wire.Invalid();
                        status = status with { Review=true };
                    }
                    // One worker per session. Display data cannot change the
                    // microphone, gesture, session ID or desktop permissions.
                    string phase = state switch
                    {
                        "working" => "working", "paused" => "paused", "talking" => "talking",
                        _ => status.Mic ? "listening" : "muted"
                    };
                    display = DiveDisplay.ReadBody(caption, "local", id, phase);
                }
                return new(id, cmd, Badge: status, Display: display);
            case "observe":
                m.Fields("id cmd control", "task inventory");
                bool control = m.GetProperty("control").GetBoolean();
                string? task = m.TryGetProperty("task", out var t) && t.GetString() != "" ? m.Text("task", 128) : null;
                if (control && string.IsNullOrWhiteSpace(task)) throw Wire.Invalid();
                string? inventory = m.TryGetProperty("inventory",out _) ? m.Key("inventory") : null;
                if (inventory != null && (control || inventory is not ("windows" or "tabs" or "folders")))
                    throw Wire.Invalid();
                return new(id, cmd, task, control, Inventory:inventory);
            case "act":
                m.Fields("id cmd observation op");
                return new(id, cmd, Observation:m.Key("observation"), Op:m.GetProperty("op"));
            case "annotate":
                m.Fields("id cmd observation marks");
                return new(id, cmd, Observation:m.Key("observation"), Marks: LocalMark.Parse(m.GetProperty("marks")));
            case "clear_marks":
                if (!m.TryGetProperty("part", out _))
                {
                    // Direct local dismissal, also used by older workers.
                    m.Fields("id cmd", "mark");
                    return new(id, cmd, Mark: m.TryGetProperty("mark",out _) ? LocalMark.Key(m, "mark") : null);
                }
                m.Fields("id cmd observation mark part");
                var mark = LocalMark.Key(m,"mark");
                var layers = m.Key("part") switch
                {
                    "ring" => GuideLayers.Ring,
                    "label" => GuideLayers.Label,
                    "both" => GuideLayers.Both,
                    _ => throw Wire.Invalid()
                };
                return new(id, cmd, Observation:m.Key("observation"),
                    Mark:mark == "all" ? null : mark, Layers:layers);
            case "release":
                m.Fields("id cmd task");
                return new(id, cmd, m.Text("task", 128));
            case "suspend":
            case "check_overlay":
            case "stop":
                m.Fields("id cmd");
                return new(id, cmd);
            default:
                throw Wire.Invalid();
        }
    }

    internal static DesktopAction Action(JsonElement op, string frame)
    {
        var kind = op.Key("kind");
        int Coordinate(string key) => (int)op.Number(key, 0, 4095);
        // The parent always encodes x and y. Non-spatial operations do
        // not accept a target supplied as a coordinate.
        void NonSpatial(string fields, string optional = "")
        {
            op.Fields(fields, ("x y " + optional).TrimEnd());
            foreach (var name in new[]{"x","y"})
                if (op.TryGetProperty(name, out _) && Coordinate(name) != 0) throw Wire.Invalid();
        }
        switch (kind)
        {
            case "window_close":
            case "window_minimize":
            case "window_maximize":
                NonSpatial("kind");
                return new(kind);
            case "invoke":
                NonSpatial("kind ref");
                return new(kind, op.Key("ref"));
            case "click":
            case "double_click":
            case "right_click":
            case "move":
                op.Fields("kind x y");
                return new(kind, FrameId:frame, X:Coordinate("x"), Y:Coordinate("y"));
            case "drag":
                op.Fields("kind x y", "to_x to_y");
                return new(kind, FrameId:frame, X:Coordinate("x"), Y:Coordinate("y"),
                    ToX:op.TryGetProperty("to_x",out _) ? Coordinate("to_x") : 0,
                    ToY:op.TryGetProperty("to_y",out _) ? Coordinate("to_y") : 0);
            case "wheel":
                op.Fields("kind x y direction steps");
                string direction = op.Key("direction");
                if (direction is not ("up" or "down")) throw Wire.Invalid();
                return new(kind, Direction:direction, Steps:(int)op.Number("steps", 1, 5),
                    FrameId:frame, X:Coordinate("x"), Y:Coordinate("y"));
            case "type":
            case "insert":
            case "press":
            case "hotkey":
                bool text = kind is "type" or "insert";
                NonSpatial(text ? "kind text" : "kind key", "ref");
                if (op.TryGetProperty("ref",out _) && op.Key("ref") != "keyboard") throw Wire.Invalid();
                if (text) return new(kind, "keyboard", op.Text("text", 512));
                string key = op.Text("key", 17);
                if (!DesktopAction.KeyAllowed(kind,key,true)) throw Wire.Invalid();
                return new(kind, "keyboard", Key:key);
            default:
                throw Wire.Invalid();
        }
    }
}

[Flags]
internal enum GuideLayers { None = 0, Ring = 1, Label = 2, Both = Ring | Label }

internal static class GuideErase
{
    // The model's mark names can be reused across frames. Only the original
    // worker-generated frame ID can authorize a partial dismissal.
    internal static GuideLayers Select(LocalRequest request, string? frame, string id, GuideLayers visible)
    {
        if (request.Cmd != "clear_marks" || frame == null ||
            (request.Observation != null && request.Observation != frame) ||
            (request.Mark != null && request.Mark != id))
            return GuideLayers.None;
        return visible & request.Layers;
    }
}

// Instructions for drawing a bounded guide on the local desktop. Kept out
// of DesktopAction and the paired device's wire format on purpose.
internal sealed record LocalMark(string Id, int X, int Y, int W, int H, string Text)
{
    public override string ToString() => "Local guide";
    internal static string Key(JsonElement item, string key)
    {
        string value = item.Key(key);
        return value.Length <= 32 ? value : throw Wire.Invalid();
    }

    internal static string Label(JsonElement element, int max)
    {
        if (element.ValueKind != JsonValueKind.String) throw Wire.Invalid();
        string value = element.GetString()!;
        if (value.Length > max || value.Any(c => char.IsControl(c) ||
            c is '\u2028' or '\u2029' || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            throw Wire.Invalid();
        return value;
    }

    internal static LocalMark[] Parse(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 6)
            throw Wire.Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<LocalMark> marks = [];
        foreach (var item in array.EnumerateArray())
        {
            item.Fields("id x y w h", "text");
            string id = Key(item, "id");
            if (id == "all" || !seen.Add(id)) throw Wire.Invalid();
            marks.Add(new(id, (int)item.Number("x",0,4095), (int)item.Number("y",0,4095),
                (int)item.Number("w",1,4096), (int)item.Number("h",1,4096),
                item.TryGetProperty("text",out var label) ? Label(label,80) : ""));
        }
        return marks.ToArray();
    }
}

// The host can report presentation state only. A gesture must originate
// on the local UI thread, and is delivered at most once to the next poll.
internal sealed record LocalBadgeStatus(bool Dark, bool Mic, bool Expanded, string State, bool Quiet = false, string Pending = "",
    bool Review = false)
{
    internal bool Waiting => State == "paused" || Review;
    public override string ToString() => $"Local badge ({State})";
}

internal sealed class LocalBadgeInput
{
    internal LocalBadgeStatus Status { get; private set; } = new(true, false, false, "idle");
    private bool ready, controlling;
    private string pending = "";
    internal bool Interactive => ready && !controlling && (Status.State != "working" || Status.Waiting);

    internal void Control(bool value)
    {
        controlling = value;
        if (value) pending = "";
    }

    internal void Click(string gesture)
    {
        if (Interactive && pending == "" && gesture is "toggle" or "mic") pending = gesture;
    }

    internal string Poll(LocalBadgeStatus next)
    {
        var previous = Status;
        Status = next;
        ready = true;
        string gesture = pending;
        pending = "";
        // If the user already changed the setting in the main window,
        // a late toggle would undo their choice.
        if (!Interactive || gesture == "mic" && previous.Mic != next.Mic ||
            gesture == "toggle" && previous.Expanded != next.Expanded) return "";
        return gesture;
    }
}

// Measure native sampler inactivity independently of UI polling. A timer
// on the UI thread must never dispose a frame during the serial Act call.
internal sealed class LocalSamplerIdle
{
    private long? deadline;
    private string? owner;
    internal bool Active => owner != null;
    internal bool SuspendFor(LocalBadgeStatus status)
    {
        if (!Active || !status.Waiting) return false;
        Clear();
        return true;
    }
    // Read-only questions create a separate short-lived DXGI reader.
    internal bool HideBefore(LocalRequest next) => !Active && next.Cmd is "observe" or "act";
    internal int Wait(long now) => deadline is long due ? (int)Math.Clamp(due - now, 0, 12000) : -1;
    internal void Served(LocalRequest request, long now)
    {
        if (request.Cmd == "suspend") { Clear(); return; }
        if (request.Control) owner = request.Task;
        if (request.Cmd == "release" && request.Task == owner) Clear();
        if (Active && (request.Control || request.Cmd == "act")) deadline = now + 12000;
    }
    internal bool Expired(long now)
    {
        if (Wait(now) != 0) return false;
        Clear();
        return true;
    }
    private void Clear() { owner = null; deadline = null; }
}

internal sealed record LocalReceipt(string Status, string Effect)
{
    internal static readonly LocalReceipt Denied = new("not_executed","rejected");
    internal static readonly LocalReceipt Unknown = new("unknown","unconfirmed");
    internal static readonly LocalReceipt Gone = new("not_executed","target_gone");
    internal static readonly LocalReceipt Expired = new("not_executed","expired");
    internal static readonly LocalReceipt Stale = new("not_executed","stale");
    internal static readonly LocalReceipt UserInput = new("not_executed","user_input");
}

// Admission belongs to the local controller, not a model. Side questions
// have no input capability and cannot retire or reopen a desktop task.
internal sealed class LocalAdmission
{
    private readonly HashSet<string> used = new(StringComparer.Ordinal);
    private string? current;
    private string? observation;
    private long expires;
    private bool terminal;

    internal bool Select(string task)
    {
        if (current == task) return !terminal;
        if (used.Count >= 4096 || !used.Add(task)) return false;
        current = task;
        observation = null;
        terminal = false;
        return true;
    }

    internal void Offer(string id, long deadline)
    {
        if (terminal || current == null) throw Wire.Invalid();
        observation = id;
        expires = deadline;
    }
    internal bool Consume(string id, long now)
    {
        var result = !terminal && observation == id && now < expires;
        observation = null;
        return result;
    }
    internal void End() { terminal = true; observation = null; }
}

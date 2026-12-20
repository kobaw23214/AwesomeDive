using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Pogo.WindowsClient;

// One plain-text fragment, never a command, clipboard payload or URL to open.
internal sealed record DiveFragment(long Index, string Role, string Text, long Part, bool Last)
{
    public override string ToString() => $"Dive history ({Index}/{Part})";

    internal static DiveFragment Parse(JsonElement obj)
    {
        obj.Fields("index role text part last");
        string role = obj.Text("role");
        var data = obj.GetProperty("text");
        var last = obj.GetProperty("last");
        if (role is not ("user" or "assistant") || data.ValueKind != JsonValueKind.String ||
            last.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Wire.Invalid();
        string text = data.GetString()!;
        if (text.Length == 0 || Encoding.UTF8.GetByteCount(text) > 8192) throw Wire.Invalid();
        foreach (char ch in text)
            if (char.IsControl(ch) && ch != '\n' || ch is '\u2028' or '\u2029') throw Wire.Invalid();
        return new(obj.Number("index"), role, text, obj.Number("part"), last.GetBoolean());
    }
}

// A complete, ephemeral view of an operator's dialogue. No URLs, rich text,
// coordinates, controls or grant state are accepted on this path.
internal sealed record DiveDisplay(string Dialogue, long Sequence, string Phase, string UserText, string AgentText,
    DiveFragment? Entry = null)
{
    public override string ToString() => "Dive display (" + Phase + ")";

    internal static DiveDisplay Parse(JsonElement packet, string version)
    {
        int level = version switch
        {
            "pogo-win/12" or "pogo-win-test/12" => 12,
            "pogo-win/13" or "pogo-win-test/13" => 13,
            "pogo-win/14" or "pogo-win-test/14" => 14,
            "pogo-win/15" or "pogo-win-test/15" => 15,
            "pogo-win/16" or "pogo-win-test/16" => 16,
            "pogo-win/17" or "pogo-win-test/17" => 17,
            "pogo-win/18" or "pogo-win-test/18" => 18,
            "pogo-win/19" or "pogo-win-test/19" => 19,
            "pogo-win/20" or "pogo-win-test/20" => 20,
            _ => throw Wire.Invalid()
        };
        packet.Fields("type id conn dialogue sequence phase user_text agent_text", level >= 13 ? "history_entry" : "");
        var dialogue = packet.Key("dialogue");
        var phase = packet.Text("phase");
        bool validPhase = phase is "listening" or "speaking" or "muted" or "working" or "paused" or "off" ||
            level >= 14 && phase == "talking";
        if (dialogue.Length != 22 || !validPhase)
            throw Wire.Invalid();
        return ReadBody(packet, dialogue, packet.Number("sequence"), phase);
    }

    // Both transports validate captions and history identically. Only the
    // authenticated manager supplies a dialogue ID, sequence and phase.
    internal static DiveDisplay ReadBody(JsonElement packet, string dialogue, long sequence, string phase)
    {
        string Field(string key)
        {
            var value = packet.GetProperty(key);
            if (value.ValueKind != JsonValueKind.String) throw Wire.Invalid();
            var text = value.GetString()!;
            if (Encoding.UTF8.GetByteCount(text) > 400 || (phase == "off" && text.Length != 0)) throw Wire.Invalid();
            foreach (char ch in text)
                if (char.IsControl(ch) || ch is '\u2028' or '\u2029') throw Wire.Invalid();
            return text;
        }
        DiveFragment? entry = null;
        if (packet.TryGetProperty("history_entry", out var fragment))
        {
            if (phase == "off") throw Wire.Invalid();
            entry = DiveFragment.Parse(fragment);
        }
        return new(dialogue, sequence, phase, Field("user_text"), Field("agent_text"), entry);
    }
}

// Scoped to one authenticated management connection. No caption text is kept
// here. A delayed frame must never reopen an exited or replaced dialogue.
internal sealed class DiveDisplayOrder
{
    private readonly HashSet<string> retired = new(StringComparer.Ordinal);
    private string? current;
    private long sequence;

    internal void Retire()
    {
        if (current != null) retired.Add(current);
        current = null;
    }

    internal bool Accept(DiveDisplay next)
    {
        if (current != next.Dialogue)
        {
            if (retired.Contains(next.Dialogue)) return false;
            if (next.Phase == "off")
            {
                retired.Add(next.Dialogue);
                return false;
            }
            if (current != null) retired.Add(current);
            current = next.Dialogue;
            sequence = 0;
        }
        if (next.Sequence <= sequence) return false;
        sequence = next.Sequence;
        if (next.Phase == "off") Retire();
        return true;
    }
}

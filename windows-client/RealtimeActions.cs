using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace Pogo.WindowsClient;

// All positions are pixels in one granted client surface. Never set the
// global cursor, post key sequences, or direct an event to an unbound HWND.
internal static class RealtimeActions
{
    internal static int[]? Bounds(Rect r, Area area)
    {
        if (r.IsEmpty || !new Rect(area.X, area.Y, area.Width, area.Height).Contains(r)) return null;
        int x = (int)Math.Ceiling(r.Left) - area.X, y = (int)Math.Ceiling(r.Top) - area.Y;
        int w = (int)Math.Floor(r.Right) - area.X - x, h = (int)Math.Floor(r.Bottom) - area.Y - y;
        return w > 0 && h > 0 ? [x, y, w, h] : null;
    }

    // Scope each gesture to the local operation the operator authorized.
    // In particular, coordinate access alone does not permit text editing.
    internal static bool CanHit(DesktopAction action, string role, string op) => (role, op) switch
    {
        ("Button", "invoke") => action.Kind is "point" or "click" or "move" or "right_click",
        ("Edit", "set_value") => action.Kind is "click" or "double_click" or "move" or "drag" or "right_click",
        (_, "scroll") => action.Kind == "wheel",
        _ => false
    };

    internal static readonly ActionOutcome Denied = new("not_executed");
    internal static readonly ActionOutcome Verified = new("verified", "ui_state");
    internal static readonly ActionOutcome Pending = new("dispatched");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RealGetWindowClass(nint hwnd, StringBuilder name, uint size);

    // A standard edit (including a superclass of EDIT) may have a working
    // ValuePattern but no TextPattern. Use *only* local selection messages
    // on that exact, visible child. Never send a key or edit a parent HWND.
    private static bool StandardEdit(Target target, AutomationElement el, nint hwnd)
    {
        if (hwnd == 0 || hwnd == target.Handle || el.Current.NativeWindowHandle != hwnd ||
            Native.GetAncestor(hwnd, 2) != target.Handle || !Native.IsWindowVisible(hwnd) ||
            !Native.IsWindowEnabled(hwnd) || Native.GetWindowThreadProcessId(hwnd, out int pid) == 0 ||
            pid != target.Pid || (Native.GetWindowLong(hwnd, -16) & 0x820) != 0) return false; // read-only or password
        var name = new StringBuilder(256);
        if (RealGetWindowClass(hwnd, name, (uint)name.Capacity) == 0) return false;
        return string.Equals(name.ToString(), "Edit", StringComparison.OrdinalIgnoreCase) ||
            Native.Class(hwnd).Contains(".EDIT.", StringComparison.OrdinalIgnoreCase);
    }

    private const TextPatternRangeEndpoint First = TextPatternRangeEndpoint.Start;
    private const TextPatternRangeEndpoint Last = TextPatternRangeEndpoint.End;

    private static Selection? Offsets(TextPattern text, TextPatternRange range, string value)
    {
        var prefix = text.DocumentRange;
        prefix.MoveEndpointByRange(Last, range, First);
        string left = prefix.GetText(2049);
        string selected = range.GetText(2049);
        if (!value.StartsWith(left + selected, StringComparison.Ordinal)) return null;
        return new(left.Length, left.Length + selected.Length);
    }

    private static Selection? ReadSelection(nint hwnd, TextPattern? text, string value)
    {
        if (text != null)
            return text.GetSelection() is [var range] ? Offsets(text, range, value) : null;
        const int getSelection = 0x00B0;
        if (SendMessageTimeout(hwnd, getSelection, 0, 0, 0x22, 120, out var packed) == 0) return null;
        return new((int)(packed & 0xffff), (int)((packed >> 16) & 0xffff));
    }

    private static int? Position(nint hwnd, TextPattern? text, string value, Native.Pt point)
    {
        if (text != null)
            return Offsets(text, text.RangeFromPoint(new Point(point.X, point.Y)), value)?.Start;
        const int characterAt = 0x00D7;
        if (!ScreenToClient(hwnd, ref point) || point.X is < 0 or > short.MaxValue ||
            point.Y is < 0 or > short.MaxValue) return null;
        if (SendMessageTimeout(hwnd, characterAt, 0, (point.Y << 16) | point.X, 0x22, 120, out var index) == 0) return null;
        return (int)(index & 0xffff);
    }

    private static bool SetSelection(nint hwnd, TextPattern? text, FieldEdit next, Func<bool> ready)
    {
        var sel = next.Selection;
        const int setSelection = 0x00B1;
        if (text == null)
            return ready() && SendMessageTimeout(hwnd, setSelection, sel.Start, sel.End, 0x22, 120, out _) != 0;
        var range = text.DocumentRange;
        range.MoveEndpointByRange(Last, range, First);
        // UIA character units may differ from UTF-16 offsets. Require
        // proof of exact endpoints before selecting a provider range.
        if (sel.End != 0) range.MoveEndpointByUnit(Last, TextUnit.Character, sel.End);
        if (sel.Start != 0) range.MoveEndpointByUnit(First, TextUnit.Character, sel.Start);
        if (Offsets(text, range, next.Value) != sel || !ready()) return false;
        range.Select();
        return true;
    }

    internal static ActionOutcome Edit(Target target, Element item, DesktopAction action, Native.Pt point,
        Native.Pt end, Action check, Action recheck,
        Func<ValuePattern, string, Func<bool>, ActionOutcome> assign)
    {
        var el = item.Current;
        if (item.Role != "Edit" || item.Op != "set_value" || el.Current.IsPassword ||
            !el.TryGetCurrentPattern(ValuePattern.Pattern, out var provider) || ((ValuePattern)provider).Current.IsReadOnly)
            return Denied;
        var edit = (ValuePattern)provider;
        nint child = el.Current.NativeWindowHandle;
        TextPattern? text = null;
        if (!StandardEdit(target, el, child))
        {
            if (!el.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) ||
                ((TextPattern)pattern).SupportedTextSelection == SupportedTextSelection.None) return Denied;
            text = (TextPattern)pattern;
        }

        string value = edit.Current.Value;
        if (value.Length > 2048 || ReadSelection(child, text, value) is not { } current) return Denied;
        int? from = action.Spatial ? Position(child, text, value, point) : null;
        int? to = action.Kind == "drag" ? Position(child, text, value, end) : null;
        if (FieldEdit.Plan(value, current, action, from, to) is not { } next) return Denied;
        bool Bound(string expected) => !el.Current.IsPassword && el.Current.ProcessId == target.Pid &&
            (text != null || StandardEdit(target, el, child)) && !edit.Current.IsReadOnly && edit.Current.Value == expected;
        bool dispatched = false;
        bool Ready()
        {
            if (!Bound(dispatched ? next.Value : value) ||
                !dispatched && ReadSelection(child, text, value) != current) return false;
            // Drain pending stop notifications after
            // potentially blocking provider reads, immediately before use.
            if (dispatched) recheck();
            else check();
            if (text == null && (Native.GetAncestor(child, 2) != target.Handle ||
                Native.GetWindowThreadProcessId(child, out int currentPid) == 0 || currentPid != target.Pid)) return false;
            dispatched = true;
            return true;
        }
        if (next.Value != value)
        {
            var outcome = assign(edit, next.Value, Ready);
            if (outcome.Status != "verified") return outcome;
            if (!Bound(next.Value)) return Pending;
        }
        else if (action.Spatial && !el.Current.HasKeyboardFocus)
        {
            if (!el.Current.IsKeyboardFocusable || !Ready()) return Denied;
            el.SetFocus();
            if (!el.Current.HasKeyboardFocus || !Bound(value)) return Pending;
        }
        if (!SetSelection(child, text, next, Ready)) return dispatched ? Pending : Denied;
        return Bound(next.Value) && ReadSelection(child, text, next.Value) == next.Selection &&
            (!action.Spatial || el.Current.HasKeyboardFocus) ? Verified : Pending;
    }

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(nint hwnd, ref Native.Pt point);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint hwnd, uint msg, nint wparam, nint lparam,
        uint flags, uint timeout, out nuint result);

    internal static ActionOutcome LocalPointer(Target target, Element item, DesktopAction action,
        Native.Pt point, Action check)
    {
        const uint move = 0x0200, contextMenu = 0x007b;
        if (action.Kind is not ("move" or "right_click")) return Denied;
        var child = (nint)item.Current.Current.NativeWindowHandle;
        if (child == 0 || child == target.Handle || Native.GetAncestor(child, 2) != target.Handle ||
            Native.GetWindowThreadProcessId(child, out int pid) == 0 || pid != target.Pid ||
            Native.WindowFromPoint(point) != child) return Denied;
        var pos = point;
        bool hover = action.Kind == "move";
        if (hover && !ScreenToClient(child, ref pos)) return Denied;
        if (pos.X is < short.MinValue or > short.MaxValue || pos.Y is < short.MinValue or > short.MaxValue) return Denied;
        var packed = (nint)((pos.Y << 16) | (pos.X & 0xffff));
        check();
        if (child != item.Current.Current.NativeWindowHandle || Native.WindowFromPoint(point) != child ||
            Native.GetAncestor(child, 2) != target.Handle ||
            Native.GetWindowThreadProcessId(child, out int current) == 0 || current != pid) return Denied;
        // Use only the two local, fixed events. Acknowledgment of dispatch
        // is not evidence of a visible hover/menu. Do not touch popups.
        _ = SendMessageTimeout(child, hover ? move : contextMenu, hover ? 0 : child, packed, 0x22, 120, out _);
        return Pending;
    }
}

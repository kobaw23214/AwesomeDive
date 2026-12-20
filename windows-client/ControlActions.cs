using System;
using System.Threading;
using System.Windows.Automation;

namespace Pogo.WindowsClient;

// Idempotent, window-local UIA interactions. A selection event is not a
// receipt. Only readback from the same visible, permitted element counts.
internal static class ControlActions
{
    private static string? ToggleStateOf(TogglePattern pattern) => pattern.Current.ToggleState switch
    {
        ToggleState.On => "checked",
        ToggleState.Off => "unchecked",
        _ => null
    };

    private static string? SelectionStateOf(SelectionItemPattern pattern, string role, int pid)
    {
        // Selecting a list item with Select() can clear unrelated entries in
        // a multi-select list. Require positive proof of a single-choice list.
        if (role == "ListItem")
        {
            var parent = pattern.Current.SelectionContainer;
            if (parent == null || parent.Current.ProcessId != pid || parent.Current.ControlType != ControlType.List ||
                !parent.Current.IsEnabled || parent.Current.IsPassword || parent.Current.IsOffscreen ||
                !parent.TryGetCurrentPattern(SelectionPattern.Pattern, out var group) ||
                ((SelectionPattern)group).Current.CanSelectMultiple) return null;
        }
        return pattern.Current.IsSelected ? "selected" : "unselected";
    }

    internal static string? Read(AutomationElement el, string role, int pid)
    {
        if (role == "CheckBox" && el.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
            return ToggleStateOf((TogglePattern)toggle);
        if (role is "RadioButton" or "ListItem" &&
            el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
            return SelectionStateOf((SelectionItemPattern)selection, role, pid);
        return null;
    }

    internal static ActionOutcome Execute(Target target, Element item, DesktopAction op,
        Action before, Action recheck, CancellationToken ct)
    {
        var el = item.Current;
        if (!op.MatchesControl(item.Role, item.State) || el.Current.ProcessId != target.Pid)
            return RealtimeActions.Denied;

        Action change;
        Func<string?> read;
        string desired;
        switch (op.Kind)
        {
            case "check":
            case "uncheck":
                if (!el.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) return RealtimeActions.Denied;
                var box = (TogglePattern)toggle;
                desired = op.Kind == "check" ? "checked" : "unchecked";
                read = () => ToggleStateOf(box);
                change = box.Toggle;
                break;
            case "select":
                if (!el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection)) return RealtimeActions.Denied;
                var choice = (SelectionItemPattern)selection;
                desired = "selected";
                read = () => SelectionStateOf(choice, item.Role, target.Pid);
                change = choice.Select;
                break;
            case "focus":
                if (!item.Focusable || !el.Current.IsKeyboardFocusable) return RealtimeActions.Denied;
                desired = "focused";
                read = () => el.Current.HasKeyboardFocus ? "focused" : "blurred";
                change = el.SetFocus;
                break;
            default: return RealtimeActions.Denied;
        }

        before();
        string? current = read();
        if (current == null || item.State != null && current != item.State) return RealtimeActions.Denied;
        if (current == desired) return RealtimeActions.Verified;
        ct.ThrowIfCancellationRequested();
        change(); // exactly one request, even if the UIA provider is slow
        bool matches = SpinWait.SpinUntil(() => ct.IsCancellationRequested || read() == desired, 400);
        if (!matches || ct.IsCancellationRequested) return RealtimeActions.Pending;
        recheck();
        return el.Current.ProcessId == target.Pid && read() == desired
            ? RealtimeActions.Verified : RealtimeActions.Pending;
    }
}

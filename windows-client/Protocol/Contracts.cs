using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// All methods may be called off the UI thread. StopRequested and Release
// must close the local actuation gate synchronously, before any UI cleanup.
internal interface IControlledDesktop
{
    string[] Capabilities { get; }
    string[] GrantedCapabilities { get; }
    // This may only be true for a dedicated fixture with no real desktop access.
    bool SelfTest { get; }
    // Exposed by the interactive one-click connection only, never pairing.
    bool ConnectedAccess => false;
    event Action<string>? StopRequested;
    Task<bool> RequestAsync(LeaseRequest request, CancellationToken token);
    Task SetPausedAsync(bool paused, CancellationToken token);
    Task<DesktopObservation> ObserveAsync(bool visual, CancellationToken token);
    Task<ActionOutcome> ActAsync(DesktopAction action, CancellationToken token);
    // Only the post-launch foreground check may outlive the dispatch deadline.
    Task<ActionOutcome> LaunchAsync(DesktopAction action, CancellationToken dispatch, CancellationToken receipt)
        => ActAsync(action, dispatch);
    void Release();
}

// This only exposes the newest change notification, never an image. The
// transport still needs a fresh visual request and one-use upload ticket.
internal interface IRealtimeSource
{
    long ViewRevision { get; }
}

// Optional, local-only source. Unlike a control lease this interface
// cannot request a target, inspect one, or deliver an action to it.
internal interface IApplicationSource
{
    DesktopList? ReadApplications(string principal, CancellationToken token);
}

internal sealed record DesktopApp(string Name, bool Active)
{
    public static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) &&
        name == name.Trim() && name.EnumerateRunes().Count() <= 64 &&
        !name.Any(char.IsControl) && name.IndexOfAny(['/', '\\', ':', '\u2028', '\u2029']) < 0;
}

internal sealed record DesktopList(DesktopApp[] Apps, bool Truncated)
{
    public bool Valid => Apps.Length <= 64 && Apps.Count(a => a.Active) <= 1 &&
        Apps.All(a => DesktopApp.ValidName(a.Name));
}

// The wire grant is the intersection of the requested operations and
// explicitly selected UI controls. Point requires both an allowed control
// and its approved window image, even for a wheel gesture.
internal static class ApprovalScope
{
    public static string[] Offer(bool control, bool visual) => (control, visual) switch
    {
        (true, true) => ["tree", "invoke", "set_value", "scroll", "image", "point"],
        (true, false) => ["tree", "invoke", "set_value", "scroll"],
        (false, true) => ["tree", "image"],
        _ => ["tree"]
    };

    public static string[] Select(string[] requested, IEnumerable<string> checkedOps, bool imageApproved, bool realtime = false)
    {
        var ops = checkedOps.ToHashSet(StringComparer.Ordinal);
        var visual = imageApproved && requested.Contains("image");
        return requested.Where(c => c switch
        {
            "tree" => true,
            "image" => visual,
            "point" => visual && (ops.Contains("invoke") || realtime && (ops.Contains("set_value") || ops.Contains("scroll"))),
            "invoke" or "scroll" or "set_value" => ops.Contains(c),
            _ => false
        }).ToArray();
    }

    public static bool Writes(string[] scope) => scope.Any(c => c is not ("tree" or "image"));

    public static bool Valid(string[] requested, string[] granted) =>
        granted.Contains("tree") && !granted.Except(requested).Any() &&
        (!granted.Contains("point") || granted.Contains("image")) &&
        (!Writes(requested) || Writes(granted));
}

internal sealed record LeaseRequest(string Principal, string Agent, string Revision, string Session,
    string Run, string ModelRoute, string Mode, string? Slot, string[] Capabilities, int TtlMs, string[]? Workspace = null,
    bool DesktopFusion = false, bool DesktopOverview = false, bool FullDesktop = false, bool CloseVisible = false,
    string? WindowAction = null, string? ViewInventory = null)
{
    internal bool WindowBatch=>CloseVisible || WindowAction!=null;
    internal bool FolderWindows=>WindowAction is "close_folders" or "minimize_folders";
    internal bool MinimizeWindows=>WindowAction is "minimize_folders" or "minimize_visible";
    internal string BatchButton=>(CloseVisible,WindowAction) switch
    {
        (true,null)=>"Close visible window",
        (false,"close_folders")=>"Close folder window",
        (false,"minimize_folders")=>"Minimize folder window",
        (false,"minimize_visible")=>"Minimize visible window",
        _=>""
    };
    internal bool ValidInventoryScope=>ViewInventory is ("folders" or "windows" or "tabs") &&
        !WindowBatch && FullDesktop && DesktopFusion && !DesktopOverview && Workspace==null && Slot==null &&
        Mode=="realtime" && Capabilities.Contains("tree") && Capabilities.Contains("image");
    internal bool ValidBatchScope=>ViewInventory==null && BatchButton.Length!=0 && FullDesktop && DesktopFusion && !DesktopOverview && Workspace==null && Slot==null &&
        Mode=="realtime" && Capabilities.Length==3 && Capabilities.Contains("tree") &&
        Capabilities.Contains("image") && Capabilities.Contains("invoke");
}

internal sealed record DesktopNode(string Ref, string Role, string Name, string[] Actions, string? Parent = null, int[]? Bounds = null, string? State = null);
internal sealed record Screenshot(byte[] Png, int Width, int Height, string FrameId, int? TargetWidth = null, int? TargetHeight = null);
internal sealed record DesktopObservation(DesktopNode[] Nodes, bool Truncated = false, Screenshot? Frame = null, long? Revision = null);

// Observation-only failures. Neither case authorizes retrying an input or
// silently releasing the lease before the peer receives the reason.
internal sealed class DesktopReadException(bool protectedView = false) : Exception
{
    internal string Code => protectedView ? "DESKTOP_PROTECTED" : "DESKTOP_UNAVAILABLE";
}

internal sealed record DesktopAction(string Kind, string? Ref = null, string? Text = null,
    string? Direction = null, int Steps = 0, string? FrameId = null, int X = 0, int Y = 0,
    int? ToX = null, int? ToY = null, string? Key = null)
{
    internal bool Spatial => Kind is "point" or "move" or "click" or "double_click" or "right_click" or "drag" or "wheel";
    internal bool Edit => Kind is "type" or "insert" or "press" or "hotkey";
    internal bool Control => Kind is "check" or "uncheck" or "select" or "focus";
    internal static string Capability(string action) => action switch
    {
        "check" or "uncheck" or "select" => "invoke",
        "focus" => "set_value",
        _ => action
    };

    internal string Required => Spatial ? "point" : Edit ? "set_value" : Capability(Kind);

    internal bool MatchesControl(string role, string? state) => Kind switch
    {
        "check" or "uncheck" => role == "CheckBox" && state is "checked" or "unchecked",
        "select" => role is "RadioButton" or "ListItem" && state is "selected" or "unselected",
        "focus" => role == "Edit" && state == null,
        _ => false
    };

    // Both the parser and the executor check the scope. A UIA field
    // named "keyboard" cannot gain desktop-only commands in a window lease.
    internal static bool KeyAllowed(string kind, string? key, bool desktop, bool desktopV15 = true) => kind switch
    {
        "press" => key is "home" or "end" or "left" or "right" or "backspace" or "delete" ||
            desktop && key is "enter" or "escape" or "tab" or "up" or "down" or "space" or "win"
                or "pageup" or "pagedown" or "f1" or "f3" or "f5" or "f6" or "f11" ||
            desktop && desktopV15 && key is "f2" or "f4" or "f7" or "f8" or "f9" or "f10" or "f12",
        "hotkey" => key is "ctrl+a" or "ctrl+left" or "ctrl+right" or "shift+left" or "shift+right" or "shift+home" or "shift+end" ||
            desktop && key is "ctrl+l" or "ctrl+t" or "ctrl+f" or "alt+left" or "alt+tab"
                or "shift+tab" or "ctrl+tab" or "ctrl+shift+tab" or "ctrl+home" or "ctrl+end"
                or "alt+right" or "ctrl+r" or "ctrl+pageup" or "ctrl+pagedown"
                or "shift+up" or "shift+down" or "ctrl+up" or "ctrl+down" ||
            desktop && desktopV15 && key is "ctrl+shift+escape" or "win+e" or "win+d" or "win+up" or "win+down"
                or "win+left" or "win+right" or "win+tab" or "win+s" or "win+i" or "alt+up" or "alt+shift+tab"
                or "alt+space" or "ctrl+escape" or "shift+f10" or "ctrl+shift+left" or "ctrl+shift+right"
                or "ctrl+0" or "ctrl+plus" or "ctrl+minus",
        _ => false
    };

    public bool AllowedIn(string mode, string[] capabilities, DesktopNode[] nodes,
        string? frameId, int width, int height, bool fullDesktop = false)
    {
        if (!capabilities.Contains(Required)) return false;
        if (fullDesktop)
        {
            if (mode != "realtime" || frameId == null || !capabilities.Contains("image")) return false;
            if (Kind == "invoke")
                return Ref != "keyboard" && nodes.Any(n => n.Ref == Ref && n.Role == "Button" && n.Actions.Contains("invoke"));
            if (nodes.Any(n => n.Ref == "desktop_restricted")) return false;
            if (Edit ? Ref != "keyboard" : !Spatial || Kind == "point") return false;
        }
        if (Kind is "press" or "hotkey" && !KeyAllowed(Kind, Key, fullDesktop)) return false;
        if (mode != "realtime" && (Control || Edit || Spatial && Kind != "point")) return false;
        if (Kind == "wheel" && (!capabilities.Contains("scroll") || !fullDesktop &&
            nodes.Count(n => n.Bounds is [var left, var top, var w, var h] && n.Actions.Contains("scroll") &&
                X >= left && X < left + w && Y >= top && Y < top + h) != 1)) return false;
        if (Control)
            return frameId != null && capabilities.Contains("image") &&
                nodes.Any(n => n.Ref == Ref && n.Bounds is { Length: 4 } && n.Actions.Contains(Kind) &&
                    (Kind != "focus" || n.Actions.Contains("set_value")) && MatchesControl(n.Role, n.State));
        if (Edit && frameId == null) return false;
        if (Spatial)
            return frameId != null && FrameId == frameId && X >= 0 && X < width && Y >= 0 && Y < height &&
                (Kind != "drag" || (ToX >= 0 && ToX < width && ToY >= 0 && ToY < height));
        return nodes.Any(n => n.Ref == Ref && n.Actions.Contains(Required) && (!Edit || n.Role == "Edit"));
    }
}
internal sealed record ActionOutcome(string Status, string? Evidence = null);

internal sealed record PairingCode(string Code, string Fingerprint);
internal sealed record PairingApproval(string Principal, string Account, string Alias, string Fingerprint, string Origin, string ServerPin,
    string ServerName, string Subprotocol);

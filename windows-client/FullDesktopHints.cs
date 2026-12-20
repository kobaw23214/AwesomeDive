using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Automation;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// UIA is an optional grounding aid. Pixels remain actionable even when the
// foreground app exposes no tree. Scanning never reads values or the clipboard.
internal sealed record ScreenHint(string Name, ScreenRegion Region, string Role, string? State=null)
{
    private static int scanning;
    internal sealed class SensitiveFocusException : InvalidOperationException { }

    internal static bool Sensitive(AutomationElement e)
    {
        var c=e.Current;
        return c.IsPassword || ScreenWindow.SensitiveLabel(c.Name) || ScreenWindow.SensitiveLabel(c.AutomationId);
    }

    internal static string? Focus()
    {
        try { return QueryFocus(); }
        catch (ElementNotAvailableException) { return null; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    // Navigation may tolerate a genuinely unfocused foreground. A failed
    // provider call cannot serve as evidence of that state.
    internal static string? QueryFocus()
    {
        var e=AutomationElement.FocusedElement;
        if (e==null) return null;
        if (Sensitive(e)) throw new SensitiveFocusException();
        return string.Join(".",e.GetRuntimeId());
    }

    internal static string KeyboardLabel(ScreenWindow owner, string id, DesktopTyping? typed)
    {
        if (owner.Shell || id.Length == 0) return DesktopTyping.Keyboard;
        try
        {
            var e = AutomationElement.FocusedElement;
            if (e == null || e.Current.ControlType != ControlType.Edit || !e.Current.IsEnabled ||
                e.Current.IsOffscreen || !e.Current.HasKeyboardFocus || string.Join(".",e.GetRuntimeId()) != id ||
                e.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty,true) is not false || Sensitive(e) ||
                !e.TryGetCurrentPattern(ValuePattern.Pattern,out var p) || p is not ValuePattern value ||
                value.Current.IsReadOnly) return DesktopTyping.Keyboard;
            if (typed == null) return DesktopTyping.Field;
            // Only read back this lease's own immediately preceding replacement.
            // Re-check the live target immediately before asking for its value.
            return typed.Matches(owner,id,() =>
                owner.IsCurrent && e.Current.HasKeyboardFocus && !Sensitive(e) ? value.Current.Value : null)
                ? DesktopTyping.Confirmed : DesktopTyping.Field;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or
            NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            // No continuation proof. Focus() still independently enforces
            // sensitive-field and target checks at capture and dispatch.
            return DesktopTyping.Keyboard;
        }
    }

    internal static bool Hit(int x,int y)
    {
        var e=AutomationElement.FromPoint(new System.Windows.Point(x,y));
        return e!=null && !Sensitive(e);
    }

    // The optional status probe has a separate provider slot. A slow or
    // broken status bar must not discard usable interaction hints.
    private static int readingStatus;
    internal static Task<DesktopStatusCount?> ReadStatus(ScreenWindow foreground, ScreenLayout layout,
        FullDesktopPrivacy privacy, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref readingStatus,1,0)!=0)
            return Task.FromResult<DesktopStatusCount?>(null);
        return Task.Run<DesktopStatusCount?>(() =>
        {
            try
            {
                if (ct.IsCancellationRequested || !foreground.IsCurrent) return null;
                var root=AutomationElement.FromHandle(foreground.Handle);
                // Cache geometry only. Check visible bounds and ownership
                // before asking a provider for an individual label.
                var req=new CacheRequest { TreeScope=TreeScope.Element, AutomationElementMode=AutomationElementMode.Full };
                req.Add(AutomationElement.BoundingRectangleProperty);
                static Condition Visible(ControlType type)=>new AndCondition(
                    new PropertyCondition(AutomationElement.IsOffscreenProperty,false),
                    new PropertyCondition(AutomationElement.IsPasswordProperty,false),
                    new PropertyCondition(AutomationElement.IsEnabledProperty,true),
                    new PropertyCondition(AutomationElement.ControlTypeProperty,type));
                AutomationElement bar;
                AutomationElementCollection parts;
                using (req.Activate())
                {
                    var bars=root.FindAll(TreeScope.Descendants,Visible(ControlType.StatusBar));
                    if (bars.Count!=1 || ct.IsCancellationRequested) return null;
                    bar=bars[0];
                    parts=bar.FindAll(TreeScope.Children,Visible(ControlType.Text));
                }
                if (parts.Count>16) return null;
                int? count=null;
                ScreenRegion region=default;
                foreach (AutomationElement part in parts.Cast<AutomationElement>().Append(bar))
                {
                    var r=part.Cached.BoundingRectangle;
                    if (r.IsEmpty || !(r.Width>=6 && r.Width<=8192 && r.Height>=6 && r.Height<=256) ||
                        !bar.Cached.BoundingRectangle.Contains(r)) continue;
                    int x=checked((int)Math.Floor(r.X)), y=checked((int)Math.Floor(r.Y));
                    ScreenRegion area=new(x,y,checked((int)Math.Ceiling(r.Right)-x),checked((int)Math.Ceiling(r.Bottom)-y));
                    if (!DesktopStatusCount.Visible(foreground,layout,privacy,area)) continue;
                    if (ct.IsCancellationRequested || Native.GetForegroundWindow()!=foreground.Handle) return null;
                    if (DesktopStatusCount.Parse(part.Current.Name) is not int n) continue;
                    if (count!=null && n!=count) return null;
                    if (count!=null) continue; // Prefer precise text bounds to the whole bar.
                    count=n;
                    region=area;
                }
                return count is int value && !ct.IsCancellationRequested
                    ? new DesktopStatusCount(value,region)
                    : null;
            }
            catch { return null; }
            finally { Interlocked.Exchange(ref readingStatus,0); }
        });
    }

    // These are labels for pointer targets, never Selection/Invoke requests.
    // Some providers expose static paragraphs as list items. Require a real
    // interaction affordance before even caching their accessible names.
    private static Condition Targets()
    {
        static Condition Roles(params ControlType[] roles) => new OrCondition(
            roles.Select(r=>(Condition)new PropertyCondition(AutomationElement.ControlTypeProperty,r)).ToArray());
        var navigation=new AndCondition(
            Roles(ControlType.TreeItem,ControlType.ListItem,ControlType.DataItem),
            new OrCondition(
                new PropertyCondition(AutomationElement.IsSelectionItemPatternAvailableProperty,true),
                new PropertyCondition(AutomationElement.IsExpandCollapsePatternAvailableProperty,true),
                new PropertyCondition(AutomationElement.IsInvokePatternAvailableProperty,true),
                new PropertyCondition(AutomationElement.IsKeyboardFocusableProperty,true)));
        return new AndCondition(
            new PropertyCondition(AutomationElement.IsOffscreenProperty,false),
            new PropertyCondition(AutomationElement.IsPasswordProperty,false),
            new PropertyCondition(AutomationElement.IsEnabledProperty,true),
            new OrCondition(navigation,Roles(ControlType.Hyperlink,ControlType.Button,ControlType.Edit,
                ControlType.ComboBox,ControlType.MenuItem,ControlType.TabItem)));
    }

    private static string? CachedState(AutomationElement item)
    {
        // UIA's default for an unsupported property can look like a collapsed
        // branch. Only report positive evidence from this same cache request.
        try
        {
            bool selected=item.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty,true) is true;
            var branch=item.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty,true) switch {
                ExpandCollapseState.Expanded => "expanded",
                ExpandCollapseState.Collapsed => "collapsed",
                _ => null
            };
            return !selected ? branch : branch==null ? "selected" : "selected,"+branch;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or
            System.Runtime.InteropServices.COMException) { return null; }
    }

    // Null means a positively identified credential form. An empty list is
    // just an unavailable provider, which cannot label a screen as sensitive.
    internal static Task<List<ScreenHint>?> Scan(ScreenWindow foreground, CancellationToken ct, bool localRows=false)
    {
        // Bound outstanding provider work even across cancellation and re-grants.
        if (Interlocked.CompareExchange(ref scanning,1,0)!=0)
            return Task.FromResult<List<ScreenHint>?>([]);
        return Task.Run<List<ScreenHint>?>(() =>
        {
            List<ScreenHint> result=[];
            try
            {
                if (ct.IsCancellationRequested || !foreground.IsCurrent) return result;
                var root=AutomationElement.FromHandle(foreground.Handle);
                // Check for an unfocused visible password field without
                // retrieving its name, contents or value pattern.
                if (root.FindFirst(TreeScope.Descendants,new AndCondition(
                        new PropertyCondition(AutomationElement.IsOffscreenProperty,false),
                        new PropertyCondition(AutomationElement.IsPasswordProperty,true))) != null) return null;
                if (ct.IsCancellationRequested) return result;
                var req=new CacheRequest {
                    TreeScope=TreeScope.Element, AutomationElementMode=AutomationElementMode.None
                };
                req.Add(AutomationElement.ControlTypeProperty);
                req.Add(AutomationElement.NameProperty);
                req.Add(AutomationElement.BoundingRectangleProperty);
                req.Add(AutomationElement.IsPasswordProperty);
                req.Add(AutomationElement.IsEnabledProperty);
                req.Add(AutomationElement.IsOffscreenProperty);
                req.Add(SelectionItemPattern.IsSelectedProperty);
                req.Add(ExpandCollapsePattern.ExpandCollapseStateProperty);
                AutomationElementCollection items;
                using (req.Activate()) items=root.FindAll(TreeScope.Descendants,Targets());
                // Keep a large table from consuming the entire 192-candidate
                // budget before a navigation tree or current selection.
                int inspected=0, controls=0, selected=0, branches=0, rows=0;
                foreach (AutomationElement item in items)
                {
                    if (ct.IsCancellationRequested || ++inspected>512 || result.Count>=192) break;
                    var v=item.Cached;
                    var rect=v.BoundingRectangle;
                    bool navigation=v.ControlType==ControlType.TreeItem || v.ControlType==ControlType.ListItem ||
                        v.ControlType==ControlType.DataItem;
                    if (!v.IsEnabled || v.IsPassword || v.IsOffscreen || rect.IsEmpty ||
                        !(rect.Width>=6 && rect.Height>=6 && rect.Width<=8192 && rect.Height<=(navigation?256:8192) &&
                          rect.X>=int.MinValue && rect.Y>=int.MinValue && rect.Right<=int.MaxValue && rect.Bottom<=int.MaxValue)) continue;
                    if (navigation && v.Name is not { Length: >0 and <=100 }) continue;
                    if (ScreenWindow.SensitiveLabel(v.Name))
                    {
                        if (v.ControlType==ControlType.Edit) return null;
                        continue;
                    }
                    var name=ScreenWindow.Short(v.Name??"",50);
                    var role=v.ControlType.ProgrammaticName.Split('.').Last();
                    if (name.Length==0 && role!="Edit") continue;
                    // Do not turn a path, composite row, or truncated prefix
                    // into a named target, or accept a provider-supplied state.
                    int suffix=name.LastIndexOf('[');
                    if (suffix>=0 && name[suffix..] is "[selected]" or "[expanded]" or "[collapsed]" or
                        "[selected,expanded]" or "[selected,collapsed]") continue;
                    if (navigation && (name!=v.Name?.Trim() || name.Contains('/') || name.Contains('\\'))) continue;
                    string? state=CachedState(item);
                    if (state?.StartsWith("selected",StringComparison.Ordinal)==true)
                    {
                        if (++selected>16) continue;
                    }
                    else if (v.ControlType==ControlType.TreeItem)
                    {
                        if (++branches>48) continue;
                    }
                    else if (navigation ? ++rows>48 : ++controls>80) continue;
                    int x=(int)Math.Floor(rect.X), y=(int)Math.Floor(rect.Y);
                    var region=new ScreenRegion(x,y,(int)Math.Ceiling(rect.Right)-x,(int)Math.Ceiling(rect.Bottom)-y);
                    result.Add(new(name,region,role,state));
                }
                if (localRows && !foreground.Shell && !ct.IsCancellationRequested && foreground.IsCurrent)
                    AddRowLabels(root,result,ct);
            }
            catch { /* The image itself remains available. */ }
            finally { Interlocked.Exchange(ref scanning,0); }
            return result;
        });
    }

    // Only a local control lease with duplicate buttons needs a row anchor.
    // Query geometry first. Never request a document subtree's text, edit
    // values or password names. The labels cannot become action references.
    private static void AddRowLabels(AutomationElement root,List<ScreenHint> hints,CancellationToken ct)
    {
        var buttons=hints.Where(h=>h.Role=="Button")
            .GroupBy(h=>h.Name,StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Count()>1).SelectMany(g=>g.Select(h=>h.Region)).ToArray();
        if (buttons.Length is 0 or >16 || hints.Count>176) return;
        var req=new CacheRequest { TreeScope=TreeScope.Element, AutomationElementMode=AutomationElementMode.Full };
        req.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection items;
        using (req.Activate()) items=root.FindAll(TreeScope.Descendants,new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Text),
            new PropertyCondition(AutomationElement.IsOffscreenProperty,false),
            new PropertyCondition(AutomationElement.IsEnabledProperty,true),
            new PropertyCondition(AutomationElement.IsPasswordProperty,false)));
        // If the view is too dense, defer the whole decision to the visual
        // planner. Partial sets would introduce false uniqueness.
        if (items.Count>96) return;
        List<ScreenHint> rows=[];
        int candidates=0;
        foreach (AutomationElement item in items)
        {
            if (ct.IsCancellationRequested) return;
            var r=item.Cached.BoundingRectangle;
            if (r.IsEmpty || !(r.Height>=6 && r.Height<=200 && r.Width>=6 && r.Width<=1024 &&
                r.X>=int.MinValue && r.Y>=int.MinValue && r.Right<=int.MaxValue && r.Bottom<=int.MaxValue)) continue;
            if (!buttons.Any(b=>Math.Abs(r.Y+r.Height/2-b.Y-b.H/2.0)<=Math.Min(r.Height,b.H)/3 &&
                r.Right<=b.X && b.X-r.Right<=10*Math.Max(r.Height,b.H))) continue;
            if (++candidates>16) return;
            var current=item.Current;
            if (current.IsPassword || current.IsOffscreen || !current.IsEnabled || current.ControlType!=ControlType.Text) continue;
            var name=current.Name?.Trim();
            if (name is not { Length: >0 and <=24 } || !name.Any(char.IsLetter) ||
                name.Any(c=>!char.IsLetterOrDigit(c) && c is not (' ' or '_' or '-')) ||
                ScreenWindow.SensitiveLabel(name)) continue;
            int x=(int)Math.Floor(r.X), y=(int)Math.Floor(r.Y);
            rows.Add(new(name,new(x,y,(int)Math.Ceiling(r.Right)-x,(int)Math.Ceiling(r.Bottom)-y),"RowLabel"));
        }
        hints.AddRange(rows);
    }
}

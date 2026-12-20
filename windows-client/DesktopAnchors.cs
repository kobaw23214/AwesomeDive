using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Pogo.WindowsClient;

// A null owner is still an occluder. No HWND, process name, UIA id,
// provider reference or guessed action is exported with an anchor.
internal readonly record struct ScreenLayer(ScreenWindow? Owner, ScreenRegion Box);

internal sealed class DesktopAnchors : IDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly Task<List<Anchor>> scan;
    private static int busy;
    private sealed record Anchor(ScreenLayer Layer,ScreenRegion Box,string Kind,string Label);

    // Bound provider work globally. A provider may outlive cancellation,
    // but its response can never be used to label another observation.
    private DesktopAnchors(ScreenLayer[] layers,CancellationToken ct)
    {
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(300);
        var token=lifetime.Token;
        scan=Task.Run(()=>
        {
            List<Anchor> result=[];
            try
            {
                foreach (var (layer,kind) in Surfaces(layers))
                {
                    if (token.IsCancellationRequested) break;
                    try { Read(layers,layer,kind,result,token); }
                    catch { /* This UIA provider is optional. */ }
                }
            }
            catch { result.Clear(); } // Optional monitor metadata can disappear.
            finally { Interlocked.Exchange(ref busy,0); }
            return result;
        });
    }

    internal static DesktopAnchors? Start(ScreenLayer[] layers,CancellationToken ct)
    {
        if (layers.Length==0 || ct.IsCancellationRequested || Interlocked.CompareExchange(ref busy,1,0)!=0) return null;
        return new(layers,ct);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    // Geometry is relative to a single physical monitor, not a desktop
    // percentage, an application identity or a localized class name.
    internal static bool Edge(ScreenRegion r,ScreenRegion m)
    {
        int x=r.X-m.X, y=r.Y-m.Y;
        bool across=r.W>=m.W/2 && r.H>=16 && r.H<=Math.Min(240,m.H/5);
        bool down=r.H>=m.H/2 && r.W>=16 && r.W<=Math.Min(240,m.W/5);
        return across && (Math.Abs(y)<=12 || Math.Abs(y+r.H-m.H)<=12) ||
            down && (Math.Abs(x)<=12 || Math.Abs(x+r.W-m.W)<=12);
    }

    private static bool Near(ScreenRegion a,ScreenRegion b) =>
        (long)a.X+a.W+48>=b.X && (long)b.X+b.W+48>=a.X &&
        (long)a.Y+a.H+48>=b.Y && (long)b.Y+b.H+48>=a.Y;

    private static IEnumerable<(ScreenLayer,string)> Surfaces(ScreenLayer[] layers)
    {
        const int caption=0x00c00000, tool=0x80, noActivate=0x08000000, topmost=8;
        const uint popup=0x80000000;
        List<ScreenLayer> docks=[],flyouts=[];
        foreach (var layer in layers)
        {
            if (layer.Owner is not { } w || layer.Box.W<16 || layer.Box.H<16) continue;
            int style=Native.GetWindowLong(w.Handle,-16);
            if ((style&caption)==caption || DesktopMonitor.Area(w.Handle) is not { } monitor) continue;
            if (Edge(layer.Box,monitor)) { docks.Add(layer); continue; }
            int ex=Native.GetWindowLong(w.Handle,-20);
            // A preview can be a transient ownerless surface or a
            // non-activating child of a separate top-level launcher.
            if (((unchecked((uint)style)&popup)!=0 || (ex&(tool|noActivate|topmost))!=0 || Native.GetWindow(w.Handle,4)!=0) &&
                layer.Box.W<=monitor.W && layer.Box.H<=monitor.H/2) flyouts.Add(layer);
        }
        foreach (var dock in docks.Take(4)) yield return (dock,"Dock");
        foreach (var f in flyouts.Where(f=>docks.Any(d=>Near(f.Box,d.Box))).Take(3)) yield return (f,"Popup");
    }

    private static bool Fits(ScreenRegion r,ScreenRegion outer) =>
        r.X>=outer.X && r.Y>=outer.Y && (long)r.X+r.W<=(long)outer.X+outer.W && (long)r.Y+r.H<=(long)outer.Y+outer.H;

    internal static bool Exposed(ScreenLayer[] stack,ScreenLayer expected,ScreenRegion area)
    {
        if (!Fits(area,expected.Box)) return false;
        foreach (var layer in stack)
        {
            if (layer.Owner!=null && layer.Owner.Same(expected.Owner))
                return layer.Box==expected.Box && layer.Owner.Caption==expected.Owner!.Caption;
            var r=layer.Box;
            if (area.X<(long)r.X+r.W && area.Y<(long)r.Y+r.H &&
                (long)area.X+area.W>r.X && (long)area.Y+area.H>r.Y) return false;
        }
        return false;
    }

    private static readonly Regex Private = new(
        @"[\p{Cc}\p{Cf}\\/@]|[a-z0-9_-]{28}|[0-9]{8}|secret|token|api.?key|passcode|credential|登录|令牌|密钥|验证码",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

    private static void Read(ScreenLayer[] layers,ScreenLayer layer,string kind,List<Anchor> output,CancellationToken ct)
    {
        var owner=layer.Owner!;
        if (!owner.Same(ScreenWindow.Read(owner.Handle))) return;
        var root=AutomationElement.FromHandle(owner.Handle);
        if (root.FindFirst(TreeScope.Descendants,new AndCondition(
            new PropertyCondition(AutomationElement.IsOffscreenProperty,false),
            new PropertyCondition(AutomationElement.IsPasswordProperty,true)))!=null || ct.IsCancellationRequested) return;
        // Collect interactive controls only. No text nodes, documents,
        // keyboard values, help strings, paths or file list enumeration.
        ControlType[] roles=[ControlType.Button,ControlType.Edit,ControlType.MenuItem,
            ControlType.TabItem,ControlType.ListItem,ControlType.SplitButton,ControlType.Group,ControlType.Custom];
        var role=new OrCondition(roles.Select(t=>(Condition)new PropertyCondition(AutomationElement.ControlTypeProperty,t)).ToArray());
        var targets=new AndCondition(role,new PropertyCondition(AutomationElement.IsOffscreenProperty,false),
            new PropertyCondition(AutomationElement.IsPasswordProperty,false),
            new PropertyCondition(AutomationElement.IsEnabledProperty,true));
        var cache=new CacheRequest { TreeScope=TreeScope.Element, AutomationElementMode=AutomationElementMode.None };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.IsInvokePatternAvailableProperty);
        cache.Add(AutomationElement.IsSelectionItemPatternAvailableProperty);
        cache.Add(AutomationElement.IsKeyboardFocusableProperty);
        AutomationElementCollection items;
        using (cache.Activate()) items=root.FindAll(TreeScope.Descendants,targets);
        int count=0;
        foreach (AutomationElement item in items)
        {
            if (ct.IsCancellationRequested || ++count>128) break;
            var v=item.Cached;
            var r=v.BoundingRectangle;
            if (r.IsEmpty || !(r.Width>=8 && r.Height>=8 && r.Width<=1024 && r.Height<=480 &&
                r.X>=int.MinValue && r.Y>=int.MinValue && r.Right<=int.MaxValue && r.Bottom<=int.MaxValue)) continue;
            bool generic=v.ControlType==ControlType.Group || v.ControlType==ControlType.Custom;
            if ((generic || v.ControlType==ControlType.ListItem) &&
                item.GetCachedPropertyValue(AutomationElement.IsInvokePatternAvailableProperty,true) is not true &&
                item.GetCachedPropertyValue(AutomationElement.IsSelectionItemPatternAvailableProperty,true) is not true &&
                (generic || item.GetCachedPropertyValue(AutomationElement.IsKeyboardFocusableProperty,true) is not true)) continue;
            int x=(int)Math.Floor(r.X),y=(int)Math.Floor(r.Y);
            ScreenRegion box=new(x,y,(int)Math.Ceiling(r.Right)-x,(int)Math.Ceiling(r.Bottom)-y);
            if (!Exposed(layers,layer,box)) continue;
            string name=v.Name;
            if (name is not {Length:>0 and <=48} || Private.IsMatch(name) || ScreenWindow.SensitiveLabel(name) ||
                name.Trim().Length==0 || name.Contains(" · ")) continue;
            string type=v.ControlType.ProgrammaticName.Split('.').Last();
            output.Add(new(layer,box,kind,type+": "+name.Trim()));
        }
    }

    internal List<DesktopNode> Project(ScreenLayout layout,FullDesktopPrivacy privacy,CancellationToken ct)
    {
        // The scan usually finishes while the image is encoded. Never
        // consume the foreground UIA budget on a slow background provider.
        List<DesktopNode> nodes=[];
        if (!scan.Wait(30,ct)) return nodes;
        int docks=0,popups=0;
        HashSet<(int,int)> seen=[];
        // Interleave monitors rather than starving a secondary monitor.
        var sorted=scan.Result.GroupBy(a=>a.Layer).SelectMany(group=>group
            .OrderBy(a=>a.Kind=="Dock" && a.Layer.Box.W>a.Layer.Box.H ? a.Box.X : a.Box.Y)
            .ThenBy(a=>a.Box.X)
            .Select((anchor,rank)=>(anchor,rank))).OrderBy(p=>p.rank);
        foreach (var (a,_) in sorted)
        {
            if (a.Kind=="Dock" ? docks>=30 : popups>=12) continue;
            var w=a.Layer.Owner!;
            if (privacy.Excluded(w.Handle) || !Exposed(privacy.Layers,a.Layer,a.Box) || !Fits(a.Box,layout.Region) ||
                layout.Bounds(a.Box) is not { } bounds || bounds[2]<2 || bounds[3]<2 ||
                privacy.Intersects(bounds[0],bounds[1],bounds[2],bounds[3])) continue;
            var p=layout.Physical(bounds[0]+bounds[2]/2,bounds[1]+bounds[3]/2);
            if (Native.GetAncestor(Native.WindowFromPoint(new(){X=p.X,Y=p.Y}),2)!=w.Handle || !seen.Add(p)) continue;
            nodes.Add(new(UiProbe.Id(),"Text",a.Kind+" · "+a.Label,[],Bounds:bounds));
            if (a.Kind=="Dock") docks++; else popups++;
        }
        return nodes;
    }
}

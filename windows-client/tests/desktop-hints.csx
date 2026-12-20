using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using Element = System.Windows.Automation.AutomationElement;

// No display, Windows API, controls or files are accessed by this provider.
namespace System.Windows { internal record Point(int X,int Y); }
namespace System.Windows.Automation
{
    internal enum TreeScope { Element, Children, Descendants }
    internal enum AutomationElementMode { None, Full }
    internal enum ExpandCollapseState { Collapsed, Expanded, PartiallyExpanded, LeafNode }
    internal record ControlType(string ProgrammaticName)
    {
        internal static readonly ControlType Text=new("Text"), Button=new("Button"), Hyperlink=new("Hyperlink"),
            StatusBar=new("StatusBar"), Edit=new("Edit"), ComboBox=new("ComboBox"), MenuItem=new("MenuItem"),
            TabItem=new("TabItem"), TreeItem=new("ControlType.TreeItem"), ListItem=new("ControlType.ListItem"),
            DataItem=new("ControlType.DataItem"), SplitButton=new("ControlType.SplitButton"),
            Group=new("ControlType.Group"), Custom=new("ControlType.Custom");
    }
    internal sealed class ElementNotAvailableException : Exception { }
    internal sealed class ValuePattern
    {
        internal static object Pattern=>throw new Exception();
        internal ValuePattern Current=>throw new Exception();
        internal bool IsReadOnly=>throw new Exception();
        internal string Value=>throw new Exception();
    }
    internal static class SelectionItemPattern { internal const string IsSelectedProperty="selection"; }
    internal static class ExpandCollapsePattern { internal const string ExpandCollapseStateProperty="branch"; }
    internal abstract class Condition { internal abstract bool Matches(Element e); }
    internal sealed class AndCondition(params Condition[] items) : Condition
    { internal override bool Matches(Element e)=>items.All(x=>x.Matches(e)); }
    internal sealed class OrCondition(params Condition[] items) : Condition
    { internal override bool Matches(Element e)=>items.Any(x=>x.Matches(e)); }
    internal sealed class PropertyCondition(string key,object expected) : Condition
    { internal override bool Matches(Element e)=>Equals(e.GetType().GetProperty(key)!.GetValue(e),expected); }
    internal sealed class CacheRequest : IDisposable
    {
        public TreeScope TreeScope { get; init; }
        public AutomationElementMode AutomationElementMode { get; init; }
        internal static readonly HashSet<string> Requested=[];
        internal void Add(string key)=>Requested.Add(key);
        internal IDisposable Activate()=>this;
        public void Dispose() { }
    }
    internal sealed class AutomationElementCollection : List<Element> { }
    internal record Box(double X=-40.4,double Y=10.5,double Width=90.1,double Height=24.5)
    {
        internal bool IsEmpty=>false;
        internal double Right=>X+Width;
        internal double Bottom=>Y+Height;
        internal bool Contains(Box other)=>throw new Exception();
    }
    internal sealed record AutomationElement(ControlType ControlType,string Name,bool? Selection=null,
        ExpandCollapseState? Branch=null,bool IsInvoke=false,bool Focusable=false,bool IsPassword=false,
        bool IsEnabled=true,bool IsOffscreen=false,bool MissingState=false)
    {
        internal const string ControlTypeProperty="ControlType", IsPasswordProperty="IsPassword",
            IsOffscreenProperty="IsOffscreen", IsEnabledProperty="IsEnabled", NameProperty="Name",
            BoundingRectangleProperty="BoundingRectangle", IsKeyboardFocusableProperty="Focusable",
            IsInvokePatternAvailableProperty="IsInvoke", IsSelectionItemPatternAvailableProperty="Selectable",
            IsExpandCollapsePatternAvailableProperty="Expandable";
        public bool Selectable=>Selection.HasValue;
        public bool Expandable=>Branch.HasValue;
        internal static Element[] Items=[];
        internal static int Queries,Reads;
        internal static ManualResetEventSlim? Delay;
        internal static Element FromHandle(nint handle)=>new(ControlType.Text,"root");
        internal static Element? FocusedElement=>null;
        internal static Element FromPoint(Point p)=>throw new Exception();
        internal Element Cached { get { Reads++; return this; } }
        internal Element Current=>ControlType==ControlType.Text ? this : throw new Exception("Unexpected live UIA access");
        internal bool HasKeyboardFocus=>throw new Exception();
        internal string AutomationId=>throw new Exception();
        internal int[] GetRuntimeId()=>throw new Exception();
        internal Box BoundingRectangle { get; init; } =new();
        internal object GetCurrentPropertyValue(string key,bool skip)=>throw new Exception();
        internal bool TryGetCurrentPattern(object key,out object? value)=>throw new Exception();
        internal object GetCachedPropertyValue(string key,bool skip)
        {
            if (!skip || !CacheRequest.Requested.Contains(key)) throw new Exception("Bad cache request");
            if (MissingState) throw new InvalidOperationException();
            if (key==IsInvokePatternAvailableProperty) return IsInvoke;
            if (key==IsKeyboardFocusableProperty) return Focusable;
            if (key==IsSelectionItemPatternAvailableProperty) return Selectable;
            return key==SelectionItemPattern.IsSelectedProperty ? (object?)Selection??new() : (object?)Branch??new();
        }
        internal Element? FindFirst(TreeScope scope,Condition condition)=>Items.FirstOrDefault(condition.Matches);
        internal AutomationElementCollection FindAll(TreeScope scope,Condition condition)
        { Delay?.Wait(2000); Queries++; return [.. Items.Where(condition.Matches)]; }
    }
}

namespace Pogo.WindowsClient
{
    internal class ScreenWindow
    {
        internal nint Handle {get;init;}=1;
        internal string Caption {get;init;}="";
        internal bool Same(ScreenWindow? other)=>other?.Handle==Handle;
        internal static ScreenWindow Read(nint h)=>new() {Handle=h};
        internal bool Shell=>false;
        internal bool IsCurrent=>true;
        internal static bool SensitiveLabel(string? name)=>name?.Contains("secret")==true;
        internal static string Short(string name,int n)=>new string(name.Where(c=>!char.IsControl(c)).Take(n).ToArray()).Trim();
    }
    internal class FullDesktopPrivacy
    {
        internal ScreenLayer[] Layers=[];
        internal bool Mask, Restricted;
        internal bool Excluded(nint h)=>Restricted;
        internal bool Intersects(int x,int y,int w,int h)=>Mask;
    }
    internal static class Native
    {
        internal struct Pt {internal int X,Y;}
        internal static nint GetForegroundWindow()=>1;
        internal static int GetWindowLong(nint h,int index)=>index==-16?int.MinValue:8;
        internal static nint GetAncestor(nint h,int mode)=>h;
        internal static nint GetWindow(nint h,int key)=>0;
        internal static nint WindowFromPoint(Pt p)=>Covered?8:p.Y<1040?3:p.X<0?2:1;
        internal static bool Covered;
    }
    internal static class UiProbe { internal static string Id()=>Guid.NewGuid().ToString("N"); }
    internal sealed record DesktopNode(string Ref,string Role,string Name,string[] Actions,int[] Bounds);
    internal static class DesktopMonitor
    {
        internal static ScreenRegion? Area(nint h)=>new(h==2?-1920:0,0,1920,1080);
    }
    internal record DesktopStatusCount(int Count,ScreenRegion Region)
    {
        internal static int? Parse(string label)=>throw new Exception();
        internal static bool Visible(ScreenWindow f,ScreenLayout l,FullDesktopPrivacy p,ScreenRegion r)=>throw new Exception();
    }
    internal class DesktopTyping
    {
        internal const string Keyboard="", Field="", Confirmed="";
        internal bool Matches(ScreenWindow owner,string id,Func<string?> read)=>throw new Exception();
    }
    internal static class Test
    {
        private static void Check(bool ok,string name) { if (!ok) throw new Exception(name); }
        private static List<ScreenHint>? Scan(params Element[] items)
        {
            Element.Items=items;
            Element.Queries=Element.Reads=0;
            CacheRequest.Requested.Clear();
            return ScreenHint.Scan(new(),CancellationToken.None).GetAwaiter().GetResult();
        }
        private static void Anchors()
        {
            var layout=ScreenLayout.Fit(new(-1920,0,3840,1080),null,1440);
            ScreenLayer left=new(new(){Handle=2},new(-1920,1040,1920,40));
            ScreenLayer right=new(new(){Handle=1},new(0,1040,1920,40));
            ScreenLayer popup=new(new(){Handle=3},new(150,850,560,190));
            ScreenLayer cover=new(null,new(210,1040,6,10));
            ScreenLayer[] layers=[popup,left,right];
            var privacy=new FullDesktopPrivacy{Layers=layers};
            Element search=new(ControlType.Edit,"搜索"){BoundingRectangle=new(14,1040,180,40)};
            Element icon=new(ControlType.Button,"Group · 1"){BoundingRectangle=new(200,1040,40,40)};
            Element preview=new(ControlType.ListItem,"Preview",IsInvoke:true){BoundingRectangle=new(162,864,220,140)};
            Element other=icon with {Name="Other monitor",BoundingRectangle=new(-1350,1040,44,40)};
            icon=icon with {Name="Example, 3 windows"};
            Element[] visible=[icon,search,other,preview];
            List<DesktopNode> Read(ScreenLayer[] stack,params Element[] items)
            {
                Element.Items=items;
                using var job=DesktopAnchors.Start(stack,CancellationToken.None)!;
                return job.Project(layout,privacy,CancellationToken.None);
            }
            Check(DesktopAnchors.Edge(new(-1920,0,40,1080),new(-1920,0,1920,1080)) &&
                !DesktopAnchors.Edge(new(0,200,1920,40),new(0,0,1920,1080)),"vertical bar and floating strip");
            var result=Read(layers,visible);
            Check(result.Count==4 && result.All(n=>n.Role=="Text" && n.Actions.Length==0 && n.Bounds.Length==4) &&
                result.Single(n=>n.Name=="Dock · Button: Example, 3 windows").Bounds.SequenceEqual(layout.Bounds(new(200,1040,40,40))!) &&
                result.Single(n=>n.Name=="Dock · Button: Other monitor").Bounds[0]<720 &&
                result.Any(n=>n.Name=="Dock · Edit: 搜索") &&
                result.Any(n=>n.Name=="Popup · ListItem: Preview"),"UIA anchors across monitors");
            Check(Read(layers,icon with {ControlType=ControlType.Custom,IsInvoke=true},
                other with {ControlType=ControlType.Group,Focusable=true},preview with {ControlType=ControlType.Group}).Count==2,
                "only actionable custom and grouped controls");
            Check(Read([cover,..layers],icon).Count==0,"covered before");
            privacy.Layers=[cover,..layers];
            Check(Read(layers,icon).Count==0,"covered after");
            privacy.Layers=[right with{Box=new(0,1040,1910,40)}];
            Check(Read(layers,icon).Count==0,"surface moved");
            privacy.Layers=layers;
            Native.Covered=true; Check(Read(layers,icon).Count==0,"center obscured"); Native.Covered=false;
            privacy.Mask=true; Check(Read(layers,icon).Count==0,"masked"); privacy.Mask=false;
            privacy.Restricted=true; Check(Read(layers,icon).Count==0,"excluded"); privacy.Restricted=false;
            Check(Read(layers,icon,search with {IsPassword=true}).Count==0,"password provider");
            Check(Read(layers,icon with{IsOffscreen=true},search with {IsEnabled=false},preview with{IsInvoke=false},
                icon with {Name="private/data"}, icon with {Name="abc@host"}, icon with {Name="one\ntwo"},
                icon with {Name="secret"}, icon with{Name=new string('A',70)}).Count==0,"filter labels and roles");
            Check(Read(layers,Enumerable.Range(1,84).Select(i=>icon with{BoundingRectangle=new(i*20,1040,16,40)}).ToArray()).Count==30,"anchor budget");
            using var stop=new CancellationTokenSource();
            stop.Cancel();
            Check(DesktopAnchors.Start(layers,stop.Token)==null,"cancelled");
            Element.Delay=new ManualResetEventSlim(false);
            Check(Read(layers,icon).Count==0 && DesktopAnchors.Start(layers,CancellationToken.None)==null,"one stuck provider");
            Element.Delay.Set();
        }
        public static void Main()
        {
            var node=new Element(ControlType.TreeItem,"主页",true,ExpandCollapseState.Expanded);
            var hints=Scan(node,new(ControlType.TreeItem,"折叠",null,ExpandCollapseState.Collapsed),
                new(ControlType.ListItem,"列表",false,ExpandCollapseState.LeafNode),
                new(ControlType.DataItem,"数据",true),new(ControlType.ListItem,"操作",IsInvoke:true),
                new(ControlType.ListItem,"焦点",Focusable:true),node with {Name="未确定",Selection=false,Branch=ExpandCollapseState.PartiallyExpanded},
                new(ControlType.TabItem,"页签",true),new(ControlType.Button,"关联 [1]",MissingState:true),
                new(ControlType.Edit,""))!;
            Check(Element.Queries==1 && hints.Count==10,"one cached scan, interactive controls");
            Check(hints[0]==new ScreenHint("主页",new(-41,10,91,25),"TreeItem","selected,expanded"),"physical bounds and state");
            Check(hints[1].State=="collapsed" && hints[2].State==null && hints[3].State=="selected","optional states");
            Check(hints.Skip(4).Take(3).All(h=>h.State==null) && hints[7].State=="selected","no invented default states");
            Check(hints[8].State==null && hints[9].Role=="Edit","optional state must not drop remaining controls");
            Check(Scan(new(ControlType.Text,"静态",true),new(ControlType.ListItem,"普通段落"),new(ControlType.DataItem,"静态"),
                node with {IsOffscreen=true},node with {IsEnabled=false},node with {Name="secret"},
                node with {Name="  "},node with {Name="伪造 [selected]"},node with {Name=new string('a',51)},
                node with {Name=@"X:\private\entry"},node with {Name="/tmp/name"},node with {Name="两\n行"},
                node with {BoundingRectangle=new(Width:5)},node with {BoundingRectangle=new(Height:800)},
                node with {BoundingRectangle=new(Y:double.NaN)},node with {BoundingRectangle=new(X:int.MaxValue)})!.Count==0,
                "reject invisible, inert, sensitive, ambiguous or unbounded targets");
            Check(Scan(node with {IsPassword=true})==null && Element.Queries==0,"do not retrieve password labels");
            Check(Scan(node,new(ControlType.Edit,"secret"))==null,"protected form");
            var surface=Scan(new(ControlType.ListItem,"secret.txt",IsInvoke:true),node);
            Check(surface is { Count:1 } && surface[0].Name=="主页",
                "an unrelated private icon is suppressed without disabling the remaining surface");
            var many=Enumerable.Range(0,460).Select(i=>new Element(ControlType.ListItem,i.ToString(),false));
            hints=Scan([..many,node,new(ControlType.Button,"菜单"),..many])!;
            Check(hints.Count<=192 && Element.Reads<=512 && hints.Any(h=>h.Name=="主页") && hints.Any(h=>h.Name=="菜单"),
                "bound dense rows without starving selection or controls");
            Element.Items=[
                new(ControlType.Button,"打印") { BoundingRectangle=new(430,90,105,39) },
                new(ControlType.Button,"打印") { BoundingRectangle=new(430,161,105,39) },
                new(ControlType.Text,"项目 1") { BoundingRectangle=new(50,90,205,39) },
                new(ControlType.Text,"项目 2") { BoundingRectangle=new(50,161,205,39) },
                new(ControlType.Text,"secret") { BoundingRectangle=new(266,161,135,39) },
                new(ControlType.Text,"其他行") { BoundingRectangle=new(30,256,205,39) },
                new(ControlType.Text,"路径/user") { BoundingRectangle=new(266,90,135,39) }
            ];
            Check(ScreenHint.Scan(new(),CancellationToken.None).Result!.Count==2,"no additional labels on ordinary scans");
            var rows=ScreenHint.Scan(new(),CancellationToken.None,true).Result!;
            Check(rows.Count==4 && rows[2].Role=="RowLabel" && rows[2].Name=="项目 1" && rows[3].Name=="项目 2",
                "duplicate-button row labels only, no paths or private text");
            Element.Items=[..Element.Items.Skip(1)];
            Check(ScreenHint.Scan(new(),CancellationToken.None,true).Result!.Count==1,"no static labels for a unique control");
            Anchors();
            Console.WriteLine("desktop hints and dock anchors OK");
        }
    }
}

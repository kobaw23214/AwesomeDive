using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Tab=Pogo.WindowsClient.DesktopInventory.Tab;

namespace System.Windows.Automation
{
    internal enum TreeScope { Element, Descendants }
    internal enum AutomationElementMode { None }
    internal enum ControlType { Tab, TabItem }
    internal sealed record PropertyCondition(string Property,object Value);
    internal sealed class CacheRequest:IDisposable
    {
        public TreeScope TreeScope {get;init;}
        public AutomationElementMode AutomationElementMode {get;init;}
        public void Add(string key){}
        internal IDisposable Activate()=>this;
        public void Dispose(){}
    }
    internal static class SelectionItemPattern { internal const string IsSelectedProperty="selection"; }
    internal sealed class AutomationElementCollection:List<AutomationElement>{}
    internal sealed record AutomationElement(nint Handle,string Name="",bool Selected=false)
    {
        internal const string IsPasswordProperty="password",NameProperty="name",ControlTypeProperty="type";
        internal static Dictionary<nint,Tab[]> Items=[];
        internal static nint Password,Ambiguous,Slow;
        internal static readonly ManualResetEventSlim Release=new(false);
        internal static AutomationElement FromHandle(nint h)
        {
            if (h==Slow) Release.Wait(3000);
            return new(h);
        }
        internal AutomationElement? FindFirst(TreeScope s,PropertyCondition c)=>Handle==Password ? this : null;
        internal AutomationElementCollection FindAll(TreeScope s,PropertyCondition c)
        {
            if (c.Value is ControlType.Tab) return Handle==Ambiguous?[this,this]:Items.ContainsKey(Handle)?[this]:[];
            return Items.TryGetValue(Handle,out var tabs)?[..tabs.Select(t=>new AutomationElement(Handle,t.Name,t.Selected))]:[];
        }
        internal int ProcessId=>7;
        internal bool IsPassword=>false;
        internal AutomationElement Cached=>this;
        internal AutomationElement Current=>this;
        internal object GetCachedPropertyValue(string key,bool skip)=>Selected;
    }
}
namespace Pogo.WindowsClient
{
    internal class InventoryTest : DesktopLocation
    {
        internal sealed record View(long HWND,string LocationName,bool Valid=true)
        {
            public object Document=>this;
            public string LocationURL=>throw new Exception("path query");
            public object Items()=>throw new Exception("directory enumeration");
        }
        internal List<View> Views=[];
        internal int Calls;
        protected override object Shell(){Calls++;return this;}
        protected override bool FolderDocument(object document)=>document is View {Valid:true};
        protected override nint Tab(nint hwnd)=>0;
        internal override bool Enabled(nint hwnd)=>false;
        internal override string? WindowState(nint hwnd)=>null;
        public object Windows()=>this;
        public int Count=>Views.Count;
        public object Item(int i)=>Views[i];

        private static void Check(bool b,string purpose){if(!b)throw new Exception(purpose);}
        internal static async Task Run(LeaseRequest original,CancellationToken ct)
        {
            var test=new InventoryTest();
            var saved=Native.Visible;
            var previous=Native.Foreground;
            Native.Foreground=0;
            Native.Visible=[1,2,5,6,7,8];
            Native.Minimized=2;
            test.Views=[new(1,"主文件夹"),new(2,"主文件夹"),new(5,"cloaked"),new(6,"other desktop"),
                new(7,"not a folder",false),new(8,"A")];
            AutomationElement.Items[8]=[new("A",true),new("B",false),new("A",false)];
            var lease=original with {Capabilities=["tree","image"],ViewInventory="folders"};
            using(var session=new FullDesktopSession(lease,new GrantTrace(),()=>true,()=>{},ct,test))
            {
                await session.Ready(ct);
                var v=session.Observe(()=>{},ct);
                var result=v.Nodes.Where(n=>n.Ref.StartsWith("inventory")).ToArray();
                Check(result.Select(n=>n.Name).SequenceEqual(new[]{"folders:complete:3:5",
                    "1:1:0:1:主文件夹","2:1:1:1:主文件夹","3:1:0:1:A","3:2:0:0:B","3:3:0:0:A"}) &&
                    result.All(n=>n.Role=="Text" && n.Bounds==null && n.Actions.Length==0 && n.Parent==null && n.State==null),
                    "duplicate windows, grouped pages, minimized, scoped and read only");
                Check(result[1].Ref=="inventory_1" && result[^1].Ref=="inventory_5","contiguous row ids");
                Native.Foreground=1;
                AutomationElement.Password=1; AutomationElement.Ambiguous=8;
                result=session.Observe(()=>{},ct).Nodes.Where(n=>n.Ref.StartsWith("inventory")).ToArray();
                Check(result.Length==2 && result[0].Name=="folders:partial:1:1","credential and ambiguous strips");
                AutomationElement.Password=AutomationElement.Ambiguous=0;
            }
            List<DesktopNode> Read(string scope,int budget=49)
            {
                var result=DesktopInventorySource.Read(scope,test,ct);
                return DesktopInventory.Project(scope,result,budget);
            }
            AutomationElement.Slow=1;
            test.Views[0]=new(1,"TITLE");
            var partial=Read("folders");
            AutomationElement.Release.Set();
            AutomationElement.Slow=0;
            Check(partial[0].Name=="folders:partial:3:5" && partial[1].Name=="1:1:0:1:TITLE" &&
                partial[2].Name=="2:1:1:1:主文件夹","stalled provider kept independently verified views and active label");
            int calls=test.Calls;
            Check(Read("windows")[0].Name=="windows:complete:4:4" && Read("tabs")[0].Name=="tabs:complete:4:6" &&
                Read("tabs")[1].Name=="1:0:0:0:TITLE" && test.Calls==calls,"window scope, tabless windows, no Shell side calls");
            Check(Read("folders",4)[0].Name=="folders:partial:2:2","no partial window group on overflow");
            test.Views=[new(1,"secret"),new(2,@"X:\private"),new(8,"wrong tab")];
            Check(Read("folders")[0].Name=="folders:partial:0:0","unsafe and mismatched groups omitted");
            test.Views=[];
            Check(Read("folders")[0].Name=="folders:complete:0:0","empty inventory");
            Check(DesktopInventory.Reconcile(["B","A","A"],AutomationElement.Items[8])?.Length==3 &&
                DesktopInventory.Reconcile(["B","B","A"],AutomationElement.Items[8])==null,"duplicate names are not sets");
            foreach(string name in new[]{"test@example","x…","a...","line\nb",new string('n',49),Environment.UserName})
                Check(!DesktopInventory.Safe(name),"unsafe name");
            Native.Visible=saved;Native.Foreground=previous;Native.Minimized=0;
            Console.WriteLine("PASS: negotiated inventory, independent virtual desktops, minimized folders and multi-tabs");
        }
    }
}

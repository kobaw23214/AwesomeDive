using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Pogo.WindowsClient;
using State = Pogo.WindowsClient.WindowTransition.State;

static void Check(bool condition,string test)
{
    if (!condition) throw new Exception(test);
}
static void Reject(Action test)
{
    try { test(); }
    catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException) { return; }
    throw new Exception("invalid request accepted");
}
static LocalRequest Read(string json,long prior=1) =>
    LocalRequest.Parse(Encoding.UTF8.GetBytes(json),prior);
static DesktopAction Operation(string json) =>
    LocalRequest.Action(Wire.Parse(Encoding.UTF8.GetBytes(json)),"frame");

static void Language(string json) => NativeText.SetLanguage(Wire.Parse(Encoding.UTF8.GetBytes(json)));
bool initialEnglish = Environment.GetEnvironmentVariable("AWESOMEDIVE_UI_LANG") == "en";
Check(NativeText.English == initialEnglish, "initial host UI language, with Chinese fallback");
Language("""{"id":"s1","cmd":"language","language":"en"}""");
const string title = "正在核验服务器证书…";
const string who = "Agent 正在听、操作中 · 新模型";
Check(NativeText.T(title) == "Checking the server certificate…" &&
    NativeText.Detail(who) == who, "localize status without changing agent identity");
Check(NativeText.Detail("读取可见控件、获取窗口图像") == "Read visible controls, Capture the window",
    "permission names in activity history");
Check(NativeText.Detail("不含窗口标题、路径和图像") == "Excludes window titles, paths and images" &&
    NativeText.Detail("未登记、正在听") == "未登记、正在听", "do not split prose as permissions");
Check(NativeText.Status("未连接 · https://example.invalid\n设备 测试") ==
    "Disconnected · https://example.invalid\nDevice 测试", "preserve device name and URL");
Check(NativeText.Status("管理连接中断，12 秒后重试。原任务不会恢复。").Contains("12 s") &&
    NativeText.Detail("4 秒后重试，不会继续此前任务。").StartsWith("Retrying in 4 s") &&
    NativeText.Status("已按本机要求停止控制。  当前未连接。").EndsWith("Disconnected."),
    "connection and stop messages");
Check(NativeText.DocumentLabel("单元格 A4") == "Cell A4", "document control label");
Check(DiveMarkdown.Summary(new(true, "已暂停"), NativeText.T("你")) == "You · 已暂停" &&
    DiveMarkdown.Summary(new(false, "正在听")) == "Agent · 正在听", "do not translate transcript content");
Reject(() => Language("""{"id":"s2","cmd":"language","language":"fr"}"""));
Reject(() => Language("""{"id":"s2","cmd":"language","language":"zh-CN","control":true}"""));
Reject(() => Language("""{"id":"s2","cmd":"language"}"""));
Reject(() => Language("""{"id":"s2","cmd":"language","language":0}"""));
Check(NativeText.English, "invalid language requests cannot mutate settings");
Language("""{"id":"s3","cmd":"language","language":"zh-CN"}""");
Check(!NativeText.English && NativeText.T(title) == title && NativeText.Detail(who) == who,
    "restoring Chinese from the same status values");
Console.WriteLine("PASS: native language selection, activity messages and transcript isolation");

Check(Read("""{"id":1,"cmd":"start","model":"demo"}""",0).Cmd=="start","session admission");
Reject(()=>Read("""{"id":1,"cmd":"observe","control":false}""",0));
Reject(()=>Read("""{"id":2,"cmd":"start","model":"demo"}"""));
Reject(()=>Read("""{"id":1,"cmd":"stop"}"""));
Reject(()=>Read("""{"id":2,"cmd":"observe","control":true}"""));
Reject(()=>Read("""{"id":2,"cmd":"observe","control":true,"task":""}"""));
Reject(()=>Read("""{"id":2,"cmd":"observe","control":false,"control":true,"task":"a"}"""));
Reject(()=>Read("""{"id":2,"cmd":"observe","control":true,"task":"a","path":"x"}"""));
Check(!Read("""{"id":2,"cmd":"observe","control":false,"task":""}""").Control,"read only");
Check(Read("""{"id":2,"cmd":"observe","control":true,"task":"a"}""").Task=="a","task");
Check(Read("""{"id":2,"cmd":"release","task":"a"}""").Task=="a","release");
var op=Read("""{"id":3,"cmd":"act","observation":"af","op":{"kind":"window_close","x":0,"y":0}}""");
Check(op.Observation=="af" && LocalRequest.Action(op.Op,"frame").Kind=="window_close","observation bound");
Reject(()=>Operation("""{"kind":"window_close","x":5,"y":0}"""));
Reject(()=>Operation("""{"kind":"window_close","hwnd":44}"""));
Reject(()=>Operation("""{"kind":"window_close","ref":"other_window"}"""));
Reject(()=>Operation("""{"kind":"click","x":4096,"y":1}"""));
Reject(()=>Operation("""{"kind":"shell","text":"test"}"""));
Reject(()=>Operation("""{"kind":"press","key":"alt+f4"}"""));
Reject(()=>Operation("""{"kind":"hotkey","key":"alt+f4"}"""));
Check(Operation("""{"kind":"click","x":13,"y":22}""") is { X:13,Y:22,FrameId:"frame" },"click");
Check(Operation("""{"kind":"type","x":0,"y":0,"text":"甲"}""") is { Ref:"keyboard",Text:"甲" },"keyboard");
Check(Operation("""{"kind":"hotkey","x":0,"y":0,"key":"ctrl+l"}""").Key=="ctrl+l","hotkey");
Console.WriteLine("PASS: local pipe admission, strict fields, frame coordinates and typed operation validation");

const string badge = """{"id":2,"cmd":"badge","dark":true,"mic":false,"expanded":false,"state":"idle"}""";
var poll = Read(badge);
Check(poll.Badge is { Dark:true, Mic:false, Expanded:false, State:"idle" }, "badge fields");
Reject(()=>Read(badge, 0));
Reject(()=>Read(badge, 2));
Reject(()=>Read(badge.Replace("false", "42")));
Reject(()=>Read(badge.Replace("idle", "command")));
Reject(()=>Read(badge.Replace("\"mic\":false,", "")));
Reject(()=>Read(badge.Replace("\"mic\":false", "\"mic\":true,\"gesture\":\"mic\"")));
foreach (var phase in new[]{"idle","listening","thinking","talking","working","paused"})
    Check(Read(badge.Replace("idle",phase)).Badge?.State==phase, "known local state");
var input = new LocalBadgeInput();
var idle = poll.Badge!;
input.Click("mic");
Check(!input.Interactive && input.Poll(idle)=="" && input.Interactive, "status before local interaction");
foreach (var kind in new[]{"toggle","mic"})
{
    input.Click(kind);
    Check(input.Poll(idle)==kind && input.Poll(idle)=="", "gesture delivered just once");
}
input.Click("mic");
Check(input.Poll(idle with {Mic=true})=="", "do not undo a new mic state");
input.Click("toggle");
Check(input.Poll(idle with {Expanded=true})=="", "do not undo main window change");
input.Click("toggle");
input.Control(true);
input.Click("mic");
Check(!input.Interactive && input.Poll(idle)=="", "input gate overrides stale UI state");
input.Control(false);
input.Poll(idle with {State="working"});
input.Click("toggle");
Check(!input.Interactive && input.Poll(idle)=="" && input.Interactive, "no click during action");
var timer = new LocalSamplerIdle();
Check(timer.Wait(100)==-1 && !timer.Active, "no sampler in idle mode");
timer.Served(Read("""{"id":3,"cmd":"observe","control":true,"task":"a"}""",2), 100);
for (int i=1;i<=48;i++)
{
    timer.Served(poll, 100+i*250);
    Check(timer.Wait(100+i*250)==12000-i*250, "badge polling must not keep a sampler alive");
}
Check(timer.Expired(12100) && !timer.Expired(12101) && !timer.Active, "expire exactly once");
timer.Served(Read("""{"id":5,"cmd":"observe","control":true,"task":"a"}"""), 20000);
timer.Served(op, 21000);
timer.Served(Read("""{"id":6,"cmd":"release","task":"b"}"""), 23000);
Check(timer.Active && timer.Wait(23000)==10000, "act restarts deadline, stale release ignored");
timer.Served(Read("""{"id":7,"cmd":"release","task":"a"}"""), 24000);
Check(timer.Wait(24000)==-1 && !timer.Active, "explicit release");
Console.WriteLine("PASS: local badge one-shot gestures, task isolation and polling-independent sampler expiry");

var a=new LocalAdmission();
Check(a.Select("a"),"select");
a.Offer("x",10);
Check(!a.Consume("x",10) && !a.Consume("x",9),"expiry");
a.Offer("y",10);
Check(a.Consume("y",9) && !a.Consume("y",9),"one-shot");
a.Offer("z",10);
Check(a.Select("b") && !a.Consume("z",9) && !a.Select("a"),"stale job");
a.End();
Check(!a.Select("b") && a.Select("c"),"terminal");
Console.WriteLine("PASS: one-shot input, expiry, stale and closed task rejection");

int attempts=0;
LocalReceipt Run(string kind,Func<State> inspect,Action? check=null) =>
    WindowTransition.Execute(kind,inspect,()=>{ attempts++; return true; },check??(()=>{}),()=>{},CancellationToken.None);
Check(Run("window_maximize",()=>State.Confirmed) is {Status:"verified",Effect:"maximized"} &&
    attempts==0,"maximized must not toggle");
Check(Run("window_close",()=>State.Blocked)==LocalReceipt.Denied && attempts==0,"dialog");
Check(Run("window_close",()=>State.Pending,()=>throw new OperationCanceledException())==LocalReceipt.Denied &&
    attempts==0,"cancel before send");
int calls=0;
Check(Run("window_close",()=>++calls<3 ? State.Pending : State.Confirmed) is {Status:"verified",Effect:"closed"} &&
    attempts==1 && calls>=4,"asynchronous close with verification");
Check(Run("window_close",()=>attempts==1 ? State.Pending : State.Blocked)==LocalReceipt.Unknown &&
    attempts==2,"save confirmation after send, no retry");
Check(Run("window_minimize",()=>attempts==2 ? State.Pending : State.Confirmed)
    is {Status:"verified",Effect:"minimized"} && attempts==3,"minimize receipt");
Console.WriteLine("PASS: asynchronous close, already maximized, modal, cancellation and no retry on uncertainty");

// Same display contract, independent local authority. Real user text can
// include strings that look like commands without ever becoming a gesture.
const string body = """{"user_text":"查看进度","agent_text":"**完成**","history_entry":{"index":1,"role":"user","text":"查看进度","part":1,"last":true}}""";
string LocalFrame(string text) => badge[..^1] + ",\"display\":" + text + "}";
var frame = Read(LocalFrame(body));
Check(frame.Display is { Phase:"muted", Sequence:2, UserText:"查看进度", AgentText:"**完成**", Entry.Role:"user" }, "local display");
Check(!frame.Control && frame.Badge is { Mic:false } && input.Poll(frame.Badge)=="" , "caption does not issue controls");
Reject(()=>Read(LocalFrame(body.Replace("查看进度",new string('中',134)))));
Reject(()=>Read(LocalFrame(body.Replace("**完成**","abc\\nxyz"))));
Reject(()=>Read(LocalFrame(body.Replace("\"user\"","\"system\""))));
Reject(()=>Read(LocalFrame(body.Replace("\"index\":1","\"index\":0"))));
Reject(()=>Read(LocalFrame(body[..^1]+",\"gesture\":\"mic\"}")));
Reject(()=>Read(LocalFrame(body[..^1]+",\"cmd\":\"act\"}")));
Reject(()=>Read(LocalFrame(body.Replace("\"text\":\"查看进度\"", "\"text\":\"" + new string('z',8193) + "\""))));
Check(!frame.ToString().Contains("查看进度") && !frame.ToString().Contains("完成"), "no display contents in request labels");
var displayState = new DiveOverlayState();
displayState.Update(frame.Display!,10);
displayState.Update(frame.Display!,200);
Check(displayState.History.Lines.Count == 1 && displayState.CanReview(false,false), "deduplicate refreshes");
var heartbeat = frame.Display! with { Entry = null };
displayState.Update(heartbeat,10000);
displayState.Expire(12300);
displayState.Update(heartbeat,12400);
Check(displayState.User=="" && displayState.Agent=="" && displayState.History.Lines.Count==1, "only preview expires");
displayState.Update(frame.Display with {Entry=frame.Display.Entry! with {Index=2}},12500);
Check(displayState.User=="查看进度" && displayState.Agent=="" && displayState.History.Lines.Count==2, "same words in new message");
displayState.Update(heartbeat with {Entry=new DiveFragment(3,"assistant","分片一\n",1,false)},12600);
displayState.Update(heartbeat with {Entry=new DiveFragment(3,"assistant","**分片二**",2,true)},12700);
Check(displayState.History.Lines is [_,_,{Mine:false,Text:"分片一\n**分片二**"}], "full markdown history");
displayState.Update(heartbeat with {Phase="off"},12800);
Check(displayState.History.Lines.Count==0 && displayState.User=="" && displayState.Agent=="", "end clears overlay");
var gate = new LocalSamplerIdle();
var readOnly = Read("""{"id":2,"cmd":"observe","control":false}""");
Check(gate.HideBefore(readOnly) && !gate.HideBefore(frame), "one-shot capture hides private text");
gate.Served(readOnly,0);
Check(!gate.Active, "one-shot read restores overlay");
gate.Served(Read("""{"id":2,"cmd":"observe","task":"t","control":true}"""),10);
gate.Served(readOnly,1000);
Check(gate.Active && gate.Wait(1000)==11010, "read does not expose conversation during active task");
Console.WriteLine("PASS: conversation preview, private history, expiry, repeats and read-only capture isolation");

// Local and connected sessions share this state. The independent history
// queue may still be draining a previous answer as the next prompt arrives.
var stack = new DiveOverlayState();
void Show(long ms, string prompt, string answer, DiveFragment? entry = null) =>
    stack.Update(heartbeat with { Sequence = ms, UserText = prompt, AgentText = answer, Entry = entry }, ms);
Show(10, "第一问", "", new(1,"user","第一问",1,true));
Show(50, "第一问", "**进度**");
Show(90, "第一问", "**进度** 完成", new(2,"assistant","**进度**\n完成",1,true));
Check(stack.Latest is { User:"第一问", Agent:"**进度** 完成", Source.Text:"**进度**\n完成" }
    && !stack.Previous.Visible, "stream is one question and reply");
var firstTurn = stack.Latest;
Show(200, "第二问", "", new(3,"user","第二问",1,true));
Check(stack.Latest is { User:"第二问", Agent:"" } && stack.Previous == firstTurn, "new question pushes previous down");
Show(210, "第二问", "答");
Show(220, "第二问", "答案");
Show(230, "第二问", "答案", new(4,"assistant","答",1,false));
Show(240, "第二问", "答案", new(4,"assistant","案",2,true));
Check(stack.Previous == firstTurn && stack.Latest is { User:"第二问", Agent:"答案", Source.Text:"答案" },
    "fragments and stream never evict the older pair");
var secondTurn = stack.Latest;
Check(DiveOverlayState.Advances(firstTurn, secondTurn, stack.Previous) &&
    !DiveOverlayState.Advances(secondTurn, secondTurn, stack.Previous) &&
    !DiveOverlayState.Advances(secondTurn, secondTurn with { Agent = "增量" }, stack.Previous) &&
    !DiveOverlayState.Advances(firstTurn, secondTurn, stack.Previous with { User = "", Agent = "" }),
    "only one push animation on a new question");
Show(300, "第三问", "");
Show(305, "第三问", "", new(5,"user","第三问",1,true));
Show(310, "第三问", "", new(5,"user","第三问",1,true));
Check(stack.Latest is {User:"第三问",Agent:""} && stack.Previous == secondTurn
    && stack.History.Lines.Count == 5 && stack.History.Lines[0].Text=="第一问", "snapshot before history pushes only once");
Show(315, "第三问", "", new(6,"assistant","旧任务的延迟结果",1,true));
Check(stack.Latest.Agent == "" && stack.Previous == secondTurn && stack.History.Lines[^1].Text=="旧任务的延迟结果",
    "unrelated late answer goes only into history");
Show(330, "第三问", "好", new(7,"assistant","好",1,true));
Show(350, "第三问", "好", new(8,"user","第三问",1,true));
Check(stack.Latest is {User:"第三问",Agent:""} && stack.Previous is {User:"第三问",Agent:"好"},
    "fresh repeated prompt cannot inherit previous answer");
Show(370, "第三问", "好", new(9,"assistant","好",1,true));
Check(stack.Latest.Agent=="好" && stack.Latest.Number > stack.Previous.Number && stack.History.Lines.Count == 9,
    "genuine repeated answer with fresh index");
Show(8000, "第三问", "好");
stack.Expire(12340);
Check(!stack.Previous.Visible && stack.Latest.Visible, "older pair expires independently");
stack.Expire(12400);
Check(!stack.Latest.Visible && !stack.Previous.Visible && stack.History.Lines.Count==9, "history survives both expirations");
Show(12500, "第四问", "", new(10,"user","第四问",1,true));
Show(12600, "第五问", "", new(11,"user","第五问",1,true));
stack.Update(heartbeat with {Dialogue="next",UserText="新的对话",AgentText=""},12700);
Check(stack.Latest.User=="新的对话" && !stack.Previous.Visible && stack.History.Lines.Count==0,
    "session change clears older question and history");
Show(13000, "问题 A", "答案 A");
Show(13100, "问题 B", "答案 B");
Show(13200, "问题 C", "答案 C");
Check(stack.Latest is {User:"问题 C",Agent:"答案 C"} && stack.Previous is {User:"问题 B",Agent:"答案 B"},
    "older protocol without history still presents the two latest pairs");
stack.Expire(28201);
Check(!stack.Latest.Visible && !stack.Previous.Visible && stack.Phase==null,"presence timeout clears both previews");
Console.WriteLine("PASS: newest-first two-turn overlay, late and repeated replies, stream coalescing and complete private history");

// A streaming reply must never rescale existing text or move the whole
// caption from one side of the icon to the other as the text grows.
foreach (double dpi in new[] {1d, 1.25, 1.5, 2d})
{
    int P(int width) => (int)Math.Ceiling(width * dpi);
    var monitor = new System.Drawing.Rectangle(-P(1440), -P(40), P(1440), P(900));
    foreach (bool left in new[]{false,true})
    {
        var icon = new System.Drawing.Rectangle(monitor.Left + P(left ? 1210 : 700), P(10), P(48), P(48));
        var origin = left ? icon.Left-(int)Math.Round(8*dpi) : icon.Right+(int)Math.Round(8*dpi);
        foreach (int width in new[]{90, 178, 260, 320, 352, 340, 380, 90})
        {
            double scale = DiveOverlayState.Fit(monitor.Size,dpi,true);
            var r = DiveOverlayState.Beside(monitor,icon,new(P(width),P(width+60)),scale*dpi,out var dock);
            Check(scale == 1 && left == dock && r.Top == icon.Top && monitor.Contains(r) &&
                (left ? r.Right : r.Left) == origin, "fixed scale and same edge while streaming");
        }
    }
}
var small = new System.Drawing.Rectangle(2000,0,340,420);
double smallFit = DiveOverlayState.Fit(small.Size,1.5,true);
var tiny = DiveOverlayState.Beside(small,new(2100,20,48,48),new(400,550),smallFit*1.5,out _);
Check(smallFit > 0 && smallFit < 1 && small.Contains(tiny) &&
    DiveOverlayState.Fit(small.Size,1.5,false) <= smallFit, "undersized monitors use a consistent bounded layout");
Console.WriteLine("PASS: fixed overlay typography, anchored short and long replies, negative coordinates, 100–200% DPI");
Check(DiveOverlayState.MayFreeze(true,true,false,false,true,0x11) &&
    !DiveOverlayState.MayFreeze(false,true,false,false,true,0x11) &&
    !DiveOverlayState.MayFreeze(true,false,false,false,true,0x11) &&
    !DiveOverlayState.MayFreeze(true,true,true,false,true,0x11) &&
    !DiveOverlayState.MayFreeze(true,true,false,true,true,0x11) &&
    !DiveOverlayState.MayFreeze(true,true,false,false,false,0x11) &&
    !DiveOverlayState.MayFreeze(true,true,false,false,true,0x01) &&
    !DiveOverlayState.MayFreeze(true,true,false,false,true,0),
    "hidden, active, reviewing, moving or unprotected overlays cannot freeze");
Console.WriteLine("PASS: single push animation and protected read-only overlay eligibility");

// Annotation commands use a separate protocol. They are never actions.
const string annotation = """{"id":2,"cmd":"annotate","observation":"shot_2","marks":[{"id":"m1","x":0,"y":20,"w":18,"h":14,"text":"下一步"},{"id":"m2","x":90,"y":20,"w":20,"h":12}]}""";
var guides = Read(annotation);
Check(!guides.Control && guides.Marks is [{Id:"m1",Text:"下一步"},{Id:"m2",Text:""}] &&
    guides.Observation=="shot_2" && !guides.ToString().Contains("下一步"), "typed, non-interactive annotations");
Reject(()=>Read(annotation.Replace("m2","m1")));
Reject(()=>Read(annotation.Replace("m2","../button")));
Reject(()=>Read(annotation.Replace("下一步",new string('A',81))));
Reject(()=>Read(annotation.Replace("下一步","title\\nmessage")));
Reject(()=>Read(annotation.Replace("\"w\":18","\"w\":0")));
Reject(()=>Read(annotation.Replace("\"x\":0","\"x\":-1")));
Reject(()=>Read(annotation.Replace("\"h\":14","\"op\":\"click\"")));
Reject(()=>Read(annotation.Replace("\"marks\":","\"control\":true,\"marks\":")));
Reject(()=>Read("""{"id":2,"cmd":"annotate","observation":"s","marks":[]}"""));
Reject(()=>Operation("""{"kind":"annotate","x":10,"y":10}"""));
Check(Read("""{"id":2,"cmd":"clear_marks","mark":"m1"}""").Mark=="m1" &&
    Read("""{"id":2,"cmd":"clear_marks"}""").Mark==null, "erase one vs all");
Reject(()=>Read("""{"id":2,"cmd":"clear_marks","x":30,"y":20}"""));
const string dropRing = """{"id":2,"cmd":"clear_marks","observation":"t1","mark":"m1","part":"ring"}""";
var onlyRing = Read(dropRing);
var onlyText = Read(dropRing.Replace("ring","label"));
Check(GuideErase.Select(onlyRing,"t1","m1",GuideLayers.Both)==GuideLayers.Ring &&
    GuideErase.Select(onlyRing,"t1","m2",GuideLayers.Both)==GuideLayers.None &&
    GuideErase.Select(onlyRing,"t1","m1",GuideLayers.Label)==GuideLayers.None &&
    GuideErase.Select(onlyText,"t1","m1",GuideLayers.Both)==GuideLayers.Label,"two independent overlay layers");
Check(GuideErase.Select(onlyRing,null,"m1",GuideLayers.Both)==GuideLayers.None &&
    GuideErase.Select(onlyRing,"t2","m1",GuideLayers.Both)==GuideLayers.None,"no reuse across frames");
var dropAllRings=Read(dropRing.Replace("m1","all"));
Check(GuideErase.Select(dropAllRings,"t1","m2",GuideLayers.Both)==GuideLayers.Ring &&
    GuideErase.Select(dropAllRings,"t1","m1",GuideLayers.Both)==GuideLayers.Ring,"all rings keep text");
Reject(()=>Read(dropRing.Replace("ring","new")));
Reject(()=>Read("""{"id":2,"cmd":"clear_marks","part":"ring","mark":"m1"}"""));
Reject(()=>Read("""{"id":2,"cmd":"clear_marks","part":"label","observation":"t1"}"""));
Reject(()=>Read(annotation.Replace("m2","all")));
Console.WriteLine("PASS: overlay erasure preserves sibling layers and rejects stale identities");
foreach (string scope in new[]{"tabs","windows","folders"})
{
    const string list = """{"id":2,"cmd":"observe","task":"t","control":false,"inventory":"scope"}""";
    Check(Read(list.Replace("scope",scope)).Inventory==scope, "explicit local inventory");
    Reject(()=>Read(list.Replace("scope",scope).Replace("false","true")));
    Reject(()=>Read(list.Replace("scope","documents")));
}
Console.WriteLine("PASS: annotation geometry, identifiers, unknown fields, and read-only scoped inventory");

var handoff = Read(LocalFrame(body[..^1]+",\"pending\":\"等你选择\",\"review\":true}")).Badge!;
Check(handoff.Waiting && handoff.Pending=="等你选择" && !handoff.ToString().Contains("等你选择"), "private prompt");
Reject(()=>Read(LocalFrame(body[..^1]+",\"review\":true}")));
Reject(()=>Read(LocalFrame(body[..^1]+",\"pending\":\""+new string('a',241)+"\"}")));
Reject(()=>Read(LocalFrame(body[..^1]+",\"pending\":\"pause\\nresume\"}")));
var uiStatus = new LocalBadgeInput();
uiStatus.Poll(handoff with { State="working" });
Check(uiStatus.Interactive, "open pause before work status changes");
uiStatus.Control(true);
Check(!uiStatus.Interactive,"a pending prompt never overrides a live input gate");
timer.Served(Read("""{"id":3,"cmd":"observe","control":true,"task":"a"}"""), 90000);
Check(!timer.SuspendFor(idle) && !timer.SuspendFor(handoff with {Review=false}) &&
    timer.SuspendFor(handoff) && !timer.Active &&
    !timer.SuspendFor(handoff), "handoff suspends exactly once");
timer.Served(Read("""{"id":3,"cmd":"observe","control":true,"task":"a"}"""), 95000);
Check(timer.SuspendFor(idle with { State="paused" }),"pause releases capture");
timer.Served(Read("""{"id":4,"cmd":"observe","control":true,"task":"a"}"""), 96000);
var stopInput = Read("""{"id":5,"cmd":"suspend"}""");
timer.Served(stopInput, 96001);
timer.Served(stopInput, 96002);
Check(!timer.Active && timer.Wait(96003)==-1,"suspend is idempotent and discards active sampler");
Reject(()=>Read("""{"id":6,"cmd":"suspend","control":true}"""));
Reject(()=>Read("""{"id":6,"cmd":"resume"}"""));
var reading = new DiveOverlayState();
reading.Update(heartbeat,100);
Check(reading.ShowPending("等待你选择",false) && !reading.ShowPending("等待你选择",true) &&
    !reading.ShowPending("",false) && !reading.ShowPending(heartbeat.AgentText,false),
    "pending notice is independent from replies, does not repeat in history or preview");
reading.Reading(false,2100);
reading.Update(heartbeat,12000);
reading.Expire(14500);
Check(reading.Latest.Visible,"concealed previews should retain remaining time");
reading.Reading(true,15100);
reading.Expire(25099);
Check(reading.Latest.Visible,"remaining visible duration");
reading.Expire(25100);
Check(!reading.Latest.Visible,"reading time never extends original visible duration");
reading.Reading(false,25200);
reading.Expire(28000);
Check(reading.Phase==null && !reading.ShowPending("等待你选择",false),"hiding never extends session lifetime");
var outer=new System.Drawing.Rectangle(-1000,0,1000,700);
var homeIcon=new System.Drawing.Rectangle(-880,5,48,48);
var preferred=new System.Drawing.Rectangle(-810,5,300,120);
var mark=new System.Drawing.Rectangle(-790,12,80,50);
Check(DiveOverlayState.AvoidGuides(outer,homeIcon,preferred,[])==preferred,"stable overlay until blocked");
var avoided=DiveOverlayState.AvoidGuides(outer,homeIcon,preferred,[mark]);
Check(avoided is { } safe && !safe.IntersectsWith(mark) && outer.Contains(safe),"guide avoids dialogue");
Check(DiveOverlayState.AvoidGuides(outer,homeIcon,preferred,[outer])==null,"hide when occupied");
Check(DiveOverlayState.GuideCaption(outer,mark,new(150,42),[mark,homeIcon]) is { } cap &&
    !cap.IntersectsWith(mark) && !cap.IntersectsWith(homeIcon) && outer.Contains(cap),"label geometry");
Check(DiveOverlayState.GuideCaption(outer,mark,new(150,42),[outer])==null,"never label over target");
Console.WriteLine("PASS: protected pending prompts, hidden-preview clocks, monitor clipping and label placement");

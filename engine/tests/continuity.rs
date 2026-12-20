//! Loopback OpenAI transport and in-memory native boundary. Never touches a
//! real desktop, microphone, production service, API key, or application.
use awesome_engine::{Action, Config, Desktop, Engine, Event, Node, Observation, Receipt};
use serde_json::{Value, json};
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::{
    Arc, Mutex,
    mpsc::{self, Receiver},
};
use std::thread;
use std::time::{Duration, Instant};

const TIMEOUT: Duration = Duration::from_secs(4);
const KEY: &str = "secret-test-key";

#[derive(Default)]
struct Native {
    views: Vec<(String, bool)>,
    empty_control_frames: Vec<usize>,
    restricted: Option<(usize, awesome_engine::ForegroundReason)>,
    handoff_error: Option<String>,
    redraw_on: Option<usize>,
    maximized: bool,
    count_steps: bool,
    cover_after_first: bool,
    guides: Vec<(String, usize)>,
    layers: Vec<(String, String, String)>,
    inventories: Vec<String>,
    actions: Vec<Action>,
    releases: Vec<String>,
    receipt: Option<Receipt>,
    started: Option<mpsc::Sender<()>>,
    gate: Option<mpsc::Receiver<()>>,
    switch: bool,
    controls: Vec<Node>,
    title: Option<String>,
}
struct Mock(Mutex<Native>);
impl Desktop for Mock {
    fn observe(&self, task: &str, control: bool) -> Result<Observation, String> {
        let mut d = self.0.lock().unwrap();
        assert!(!task.is_empty());
        d.views.push((task.into(), control));
        if let Some(e) = d.handoff_error.take() {
            return Err(e);
        }
        let mut nodes = vec![Node {
            name: "Button · next".into(),
            bounds: vec![28, 64, 100, 40],
            r#ref: format!("private-id-{}", d.views.len()),
            role: "Button".into(),
            actions: vec!["invoke".into()],
            ..Node::default()
        }];
        nodes.extend(d.controls.clone());
        if d.count_steps && !d.actions.is_empty() {
            // The native controls keep their logical names and acquire new
            // refs on every observation. The same row may temporarily be occluded.
            for (i, node) in nodes.iter_mut().enumerate() {
                if node.name == "RowLabel · 已记录 0 次" {
                    let y = node.bounds[1];
                    if d.cover_after_first && y == 172 {
                        node.name = "RowLabel · 遮挡".into();
                    } else if d
                        .actions
                        .iter()
                        .any(|a| a.r#ref.starts_with(&format!("row{y}-")))
                    {
                        node.name = "RowLabel · 已记录 1 次".into();
                    }
                }
                if node.name == "Button · 标记" {
                    node.r#ref = format!("row{}-{}-{i}", node.bounds[1], d.views.len());
                }
            }
        }
        if d.empty_control_frames.contains(&d.views.len()) {
            nodes.clear()
        }
        let mut view = Observation {
            id: d.views.len().to_string(),
            image: if d.redraw_on.is_some_and(|n| d.views.len() >= n) {
                "/9j/updated"
            } else {
                "/9j/placeholder"
            }
            .into(),
            focus_token: "private-edit-field".into(),
            foreground_reason: Default::default(),
            foreground: if d.switch {
                "private-new"
            } else {
                "private-subject"
            }
            .into(),
            title: d.title.clone().unwrap_or_else(|| "Test Editor".into()),
            width: 1280,
            height: 720,
            state: if d.maximized { "maximized" } else { "normal" }.into(),
            nodes,
        };
        if let Some((frame, reason)) = d.restricted
            && d.views.len() == frame
        {
            view.state = "restricted".into();
            view.foreground_reason = reason;
            view.foreground.clear();
            view.title.clear();
            view.nodes[0] = Node {
                r#ref: "surface".into(),
                name: "Desktop · No stable foreground".into(),
                ..Default::default()
            };
        }
        Ok(view)
    }
    fn act(&self, task: &str, id: &str, action: &Action) -> Result<Receipt, String> {
        let mut d = self.0.lock().unwrap();
        assert_eq!(d.views.last(), Some(&(task.into(), true)));
        assert_eq!(id, d.views.len().to_string());
        d.actions.push(action.clone());
        if let Some(tx) = d.started.take() {
            tx.send(()).unwrap();
        }
        if let Some(rx) = d.gate.take() {
            rx.recv_timeout(TIMEOUT).unwrap();
        }
        Ok(d.receipt.take().unwrap_or(Receipt {
            status: "verified".into(),
            effect: "input".into(),
        }))
    }
    fn annotate(&self, id: &str, marks: &[awesome_engine::Mark]) -> Result<(), String> {
        self.0.lock().unwrap().guides.push((id.into(), marks.len()));
        Ok(())
    }
    fn erase_marks(&self, observation: &str, id: Option<&str>, part: &str) -> Result<(), String> {
        self.0.lock().unwrap().layers.push((
            observation.into(),
            id.unwrap_or("all").into(),
            part.into(),
        ));
        self.clear_marks(id)
    }
    fn clear_marks(&self, id: Option<&str>) -> Result<(), String> {
        self.0
            .lock()
            .unwrap()
            .guides
            .push((id.unwrap_or("all").into(), 0));
        Ok(())
    }
    fn inventory(&self, task: &str, scope: &str) -> Result<Observation, String> {
        self.0.lock().unwrap().inventories.push(scope.into());
        let mut v = self.observe(task, false)?;
        v.nodes.push(Node {
            r#ref: "inventory".into(),
            name: format!("{scope}:partial:1:1"),
            ..Default::default()
        });
        v.nodes.push(Node {
            r#ref: "inventory_1".into(),
            name: "1:1:1:1:示例".into(),
            ..Default::default()
        });
        Ok(v)
    }
    fn release(&self, task: &str) {
        self.0.lock().unwrap().releases.push(task.into());
    }
}

struct Bench {
    e: Engine,
    listener: TcpListener,
    events: Receiver<Event>,
    recorded: Vec<Event>,
    d: Arc<Mock>,
    vision: String,
}
struct Request {
    socket: TcpStream,
    input: Value,
    stream: bool,
}
impl Request {
    fn raw(mut self, status: u16, media: &str, body: &str) {
        write!(self.socket,"HTTP/1.1 {status} Stub\r\nContent-Type: {media}\r\nLocation: http://127.0.0.1:1/never\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",body.len()).unwrap();
    }
    fn answer(self, text: &str) {
        if self.stream {
            let split = text
                .char_indices()
                .nth(text.chars().count() / 2)
                .map(|(n, _)| n)
                .unwrap_or(0);
            let (a, b) = text.split_at(split);
            let mut body = String::new();
            for (content, stop) in [(a, None), (b, Some("stop"))] {
                let packet =
                    json!({"choices":[{"finish_reason":stop,"delta":{"content":content}}]});
                body.push_str(&format!("data: {packet}\n\n"));
            }
            body.push_str("data: [DONE]\n\n");
            self.raw(200, "text/event-stream; charset=utf-8", &body);
        } else {
            let packet = json!({"choices":[{"finish_reason":"stop","message":{"content":text}}]});
            self.raw(200, "application/json", &packet.to_string());
        }
    }
}
impl Bench {
    fn new() -> Self {
        Self::with_vision("test")
    }
    fn with_vision(vision: &str) -> Self {
        Self::with_language(vision, false)
    }
    fn with_language(vision: &str, english: bool) -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let (tx, events) = mpsc::channel();
        let config = Config {
            base_url: format!("http://{}/v1/", listener.local_addr().unwrap()),
            api_key: KEY.into(),
            model: "test".into(),
            vision_model: vision.into(),
            ..Config::default()
        };
        let d = Arc::new(Mock(Mutex::new(Native::default())));
        let sink = Arc::new(move |e| {
            let _ = tx.send(e);
        });
        let e = if english {
            Engine::new_with_language(config, d.clone(), sink, true)
        } else {
            Engine::new(config, d.clone(), sink)
        };
        Self {
            e,
            listener,
            events,
            recorded: vec![],
            vision: vision.into(),
            d,
        }
    }
    fn call(&self, stage: &str) -> Request {
        let start = Instant::now();
        let socket = loop {
            if let Ok((socket, _)) = self.listener.accept() {
                break socket;
            }
            assert!(start.elapsed() < TIMEOUT, "missing request: {stage}");
            thread::sleep(Duration::from_millis(3));
        };
        socket.set_nonblocking(false).unwrap();
        socket.set_read_timeout(Some(TIMEOUT)).unwrap();
        let mut r = BufReader::new(socket);
        let mut first = String::new();
        r.read_line(&mut first).unwrap();
        assert!(first.starts_with("POST /v1/chat/completions HTTP/"));
        let mut n = 0;
        let mut auth = false;
        loop {
            let mut line = String::new();
            assert!(r.read_line(&mut line).unwrap() > 0);
            if line.trim().is_empty() {
                break;
            }
            if let Some((name, value)) = line.trim().split_once(':') {
                if name.eq_ignore_ascii_case("content-length") {
                    n = value.trim().parse().unwrap();
                }
                if name.eq_ignore_ascii_case("authorization") {
                    auth = value.trim() == format!("Bearer {KEY}");
                }
            }
        }
        assert!(auth && n > 0);
        let mut bytes = vec![0; n];
        r.read_exact(&mut bytes).unwrap();
        let body = String::from_utf8(bytes).unwrap();
        assert!(!body.contains(KEY) && !body.contains("private-"));
        let q: Value = serde_json::from_str(&body).unwrap();
        assert!(q.get("enable_thinking").is_none());
        assert_eq!(
            q["model"],
            if matches!(stage, "inspect" | "execute" | "mark" | "verify") {
                self.vision.as_str()
            } else {
                "test"
            }
        );
        let stream = matches!(stage, "chat" | "inspect");
        assert_eq!(q["stream"], stream);
        let raw = &q["messages"][1]["content"];
        let text = if matches!(stage, "inspect" | "execute" | "mark" | "verify") {
            assert!(
                raw[1]["image_url"]["url"]
                    .as_str()
                    .unwrap()
                    .starts_with("data:image/jpeg;base64,")
            );
            raw[0]["text"].as_str().unwrap()
        } else {
            raw.as_str().unwrap()
        };
        let input = serde_json::from_str(text).unwrap();
        Request {
            socket: r.into_inner(),
            input,
            stream,
        }
    }
    fn submit(&self, text: &str) -> Request {
        self.e.submit(text).unwrap();
        let q = self.call("intent");
        assert_eq!(q.input["current"], text);
        q
    }
    fn wait(&mut self, kind: &str, turn: i64) -> String {
        loop {
            let e = self
                .events
                .recv_timeout(TIMEOUT)
                .unwrap_or_else(|_| panic!("missing {kind} {turn}"));
            assert!(!e.text.contains(KEY));
            let target = e.kind == kind && e.turn == turn;
            if !target && e.kind == "error" {
                panic!("unexpected error: {}", e.text)
            }
            self.recorded.push(e);
            if target {
                return self.recorded.last().unwrap().text.clone();
            }
        }
    }
    fn receipt(&self, status: &str, effect: &str) {
        self.d.0.lock().unwrap().receipt = Some(Receipt {
            status: status.into(),
            effect: effect.into(),
        });
    }
}

#[test]
fn inspect_chat_reference_and_close_are_continuous_and_terminal() {
    for (status, effect, expected) in [
        ("verified", "closed", "answer"),
        ("not_executed", "target_gone", "error"),
        ("unknown", "", "error"),
        ("verified", "input", "error"),
    ] {
        let mut b = Bench::new();
        b.receipt(status, effect);
        b.submit("看一下最前面的窗口")
            .answer(r#"{"intent":"inspect"}"#);
        b.call("inspect").answer("Test Editor 前台");
        b.wait("delta", 1);
        b.wait("answer", 1);
        b.submit("能听到吗").answer(r#"{"intent":"chat"}"#);
        b.call("chat").answer("能听到");
        b.wait("answer", 2);
        let q = b.submit("能把那个软件关了吗？");
        assert_eq!(q.input["recent"][0]["answer"], "Test Editor 前台");
        assert_eq!(q.input["recent"][1]["answer"], "能听到");
        q.answer(r#"{"intent":"act","focus":"Test Editor","window":"close"}"#);
        let q = b.call("execute");
        assert_eq!(q.input["required_window_operation"], "close");
        assert_eq!(q.input["possible_target"], "Test Editor");
        assert_eq!(q.input["view"]["foreground_title"], "Test Editor");
        assert_eq!(q.input["recent"].as_array().unwrap().len(), 2);
        q.answer(r#"{"kind":"window_close"}"#);
        b.wait(expected, 3);
        b.wait("state", 0);
        assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 6);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.views.len(), 2);
        assert!(!d.views[0].1 && d.views[1].1);
        assert_ne!(d.views[0].0, d.views[1].0);
        assert_eq!(d.actions.len(), 1);
        assert_eq!(d.actions[0].kind, "window_close");
    }
}

#[test]
fn new_foreground_even_with_same_title_invalidates_pronoun() {
    let mut b = Bench::new();
    b.submit("看一下窗口").answer(r#"{"intent":"inspect"}"#);
    b.call("inspect").answer("Test Editor 前台");
    b.wait("answer", 1);
    b.d.0.lock().unwrap().switch = true;
    b.submit("关了它")
        .answer(r#"{"intent":"act","focus":"Test Editor","window":"close"}"#);
    b.wait("error", 2);
    b.wait("state", 0);
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

#[test]
fn interruption_is_duplex_while_append_and_replace_revision_the_existing_job() {
    let mut b = Bench::new();
    b.submit("点击下一步").answer(r#"{"intent":"act"}"#);
    b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
    let first = b.call("execute");
    assert_eq!(first.input["previous_inputs"][0]["target"], "Button · next");
    b.submit("三加五等于几").answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("八");
    assert_eq!(b.wait("answer", 2), "八");
    assert!(
        !b.recorded
            .iter()
            .any(|e| e.kind == "metric" && e.text == "cancelled")
    );
    b.submit("顺便再点统计").answer(r#"{"intent":"append"}"#);
    b.wait("answer", 3);
    let second = b.call("execute");
    assert_eq!(second.input["goals"], json!(["点击下一步", "顺便再点统计"]));
    b.receipt("verified", "maximized");
    b.submit("改成最大化")
        .answer(r#"{"intent":"replace","window":"maximize"}"#);
    b.wait("answer", 4);
    let next = b.call("execute");
    assert_eq!(next.input["required_window_operation"], "maximize");
    assert_eq!(next.input["goals"], json!(["改成最大化"]));
    assert_eq!(next.input["previous_inputs"].as_array().unwrap().len(), 1);
    next.answer(r#"{"kind":"window_maximize"}"#);
    assert_eq!(b.wait("answer", 1), "已将目标窗口最大化。");
    b.wait("state", 0);
    assert_eq!(
        b.recorded
            .iter()
            .filter(|e| e.kind == "metric" && e.text == "cancelled")
            .count(),
        2
    );
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.views.len(), 4);
    assert!(
        d.views
            .iter()
            .all(|(task, write)| task == &d.views[0].0 && *write)
    );
    assert_eq!(d.actions.len(), 2);
    assert_eq!(d.actions[0].r#ref, "private-id-1");
    assert_eq!(d.actions[1].kind, "window_maximize");
}

#[test]
fn duplicate_controls_with_regenerated_ids_are_not_sent_again() {
    let mut b = Bench::new();
    b.submit("下一步").answer(r#"{"intent":"act"}"#);
    for _ in 0..2 {
        b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
    }
    let review = b.call("execute");
    assert_eq!(review.input["withheld"]["result"], "already_delivered");
    assert_eq!(review.input["previous_inputs"].as_array().unwrap().len(), 1);
    assert_eq!(review.input["previous_inputs"][0]["observed_after"], true);
    review.answer(r#"{"kind":"invoke","ref":"r1"}"#);
    b.wait("error", 1);
    b.wait("state", 0);
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
    assert_eq!(b.d.0.lock().unwrap().views.len(), 3);
    let follow = b.submit("那你刚才试过什么？");
    assert_eq!(follow.input["desktop_context"]["outcome"], "blocked");
    assert_eq!(
        follow.input["desktop_context"]["last_input"]["target"],
        "Button · next"
    );
    follow.answer(r#"{"intent":"chat"}"#);
    let q = b.call("chat");
    assert_eq!(
        q.input["desktop_context"]["last_input"]["result"],
        "verified"
    );
    q.answer("尝试后已停止");
    b.wait("answer", 2);
    b.e.close();
    assert!(b.e.submit("任务").is_err());
}

#[test]
fn unknown_in_flight_action_cannot_be_retried_after_edit() {
    let mut b = Bench::new();
    let (started, observe) = mpsc::channel();
    let (release, gate) = mpsc::channel();
    {
        let mut d = b.d.0.lock().unwrap();
        d.started = Some(started);
        d.gate = Some(gate);
    }
    b.receipt("unknown", "unconfirmed");
    b.submit("点击下一步").answer(r#"{"intent":"act"}"#);
    b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
    observe.recv_timeout(TIMEOUT).unwrap();
    b.submit("改为关闭窗口")
        .answer(r#"{"intent":"replace","window":"close"}"#);
    b.wait("answer", 2);
    release.send(()).unwrap();
    b.wait("error", 1);
    b.wait("state", 0);
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.views.len(), 1);
    assert_eq!(d.actions.len(), 1);
}

#[test]
fn pause_invalidates_decision_and_resume_reads_again() {
    let mut b = Bench::new();
    b.submit("查找").answer(r#"{"intent":"act"}"#);
    let _held = b.call("execute");
    b.e.control("pause").unwrap();
    b.e.submit("请继续任务。").unwrap();
    b.call("execute")
        .answer(r#"{"kind":"finish","text":"就绪"}"#);
    assert_eq!(b.wait("answer", 1), "就绪");
    b.wait("state", 0);
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.views.len(), 2);
    assert!(d.actions.is_empty());
}

#[test]
fn indirect_standby_and_quiet_never_resume_or_close_a_task() {
    let mut b = Bench::new();
    b.submit("查找").answer(r#"{"intent":"act"}"#);
    let _held = b.call("execute");
    b.submit("你先别念了").answer(r#"{"intent":"quiet"}"#);
    b.wait("session", 2);
    b.wait("answer", 2);
    let q = b.submit("我得去开会了，先歇一会儿。");
    assert_eq!(q.input["task_state"], "running");
    q.answer(r#"{"intent":"standby"}"#);
    b.wait("session", 3);
    b.wait("answer", 3);
    assert!(b.e.submit("继续操作").is_err());
    assert!(b.e.control("resume").is_err());
    b.e.control("wake").unwrap();
    let q = b.submit("继续操作？");
    assert_eq!(q.input["task_state"], "paused");
    q.answer(r#"{"intent":"resume"}"#);
    b.wait("error", 4);
    b.e.control("stop").unwrap();
    b.wait("state", 0);
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.views.len(), 1);
    assert!(d.actions.is_empty());
}

#[test]
fn split_credentials_and_errors_do_not_reach_event_sink() {
    let mut b = Bench::new();
    assert!(b.e.submit(KEY).is_err());
    b.submit("你好").answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("prefix secret-test-key tail");
    assert_eq!(b.wait("answer", 1), "prefix [已隐藏] tail");
    let deltas: String = b
        .recorded
        .iter()
        .filter(|e| e.kind == "delta")
        .map(|e| e.text.as_str())
        .collect();
    assert_eq!(deltas, "prefix [已隐藏] tail");
    for (n, status) in [307, 401, 400, 429, 500].into_iter().enumerate() {
        b.submit("测试").raw(status, "text/plain", KEY);
        b.wait("error", n as i64 + 2);
    }
    assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 7);
}

#[test]
fn standby_cancels_unresolved_intent_even_while_idle_and_blocks_late_submits() {
    let mut b = Bench::new();
    let first = b.submit("点下一步");
    assert_eq!(first.input["task_state"], "idle");
    b.e.control("standby").unwrap();
    b.e.control("standby").unwrap();
    assert!(b.e.submit("晚到的语音").is_err());
    b.e.control("wake").unwrap();
    assert_eq!(b.wait("metric", 1), "cancelled");
    let q = b.submit("在吗");
    assert_eq!(q.input["task_state"], "idle");
    assert_eq!(q.input["recent"][0]["kind"], "cancelled");
    q.answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("在");
    assert_eq!(b.wait("answer", 2), "在");
    assert!(b.d.0.lock().unwrap().views.is_empty());
}

#[test]
fn waking_a_conversation_never_resumes_the_pending_desktop_job() {
    let mut b = Bench::new();
    b.submit("点下一步").answer(r#"{"intent":"act"}"#);
    let _held = b.call("execute");
    b.e.control("standby").unwrap();
    b.e.control("standby").unwrap();
    assert!(b.e.control("resume").is_err());
    b.e.control("wake").unwrap();
    let q = b.submit("在吗");
    assert_eq!(q.input["task_state"], "paused");
    q.answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("在");
    b.wait("answer", 2);
    b.e.control("resume").unwrap();
    b.call("execute")
        .answer(r#"{"kind":"finish","text":"好了"}"#);
    b.wait("answer", 1);
    b.wait("state", 0);
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.views.len(), 2);
    assert!(d.actions.is_empty());
}

#[test]
fn independent_questions_take_one_streamed_request_and_keep_history() {
    let mut b = Bench::new();
    let mut previous = None;
    for (index, text) in [
        "请问，十七乘以二是多少？",
        "44 - 12 = ?",
        "什么是平流层？",
        "What is a supernova?",
    ]
    .iter()
    .enumerate()
    {
        let turn = index as i64 + 1;
        b.e.submit(text).unwrap();
        let q = b.call("chat");
        assert_eq!(q.input["current"], *text);
        if let Some(last) = previous {
            assert_eq!(q.input["recent"][index - 1]["answer"], last);
        }
        // The client must use the provider output verbatim, even when it looks
        // like an action. A chat reply cannot grant itself a desktop tool.
        let reply = format!("opaque provider reply {index} {{\"kind\":\"window_close\"}}");
        q.answer(&reply);
        let first = b.wait("delta", turn);
        assert!(!first.is_empty() && first.len() < reply.len());
        assert_eq!(b.wait("answer", turn), reply);
        previous = Some(reply);
        let calls: Vec<_> = b
            .recorded
            .iter()
            .filter(|e| e.turn == turn && e.kind == "metric")
            .map(|e| e.stage.as_str())
            .collect();
        assert_eq!(calls, ["chat"]);
    }
    assert!(b.d.0.lock().unwrap().views.is_empty());
    assert!(b.d.0.lock().unwrap().actions.is_empty());
    b.submit("那上一个呢？").answer(r#"{"intent":"chat"}"#);
    let q = b.call("chat");
    assert_eq!(q.input["recent"][3]["answer"], previous.unwrap());
    q.answer("保留上下文");
    b.wait("answer", 5);
}

#[test]
fn direct_stream_is_superseded_and_pending_clarification_still_routes() {
    let mut b = Bench::new();
    b.e.submit("What is gravitation?").unwrap();
    let _held = b.call("chat");
    b.submit("打开一下").answer(r#"{"intent":"clarify"}"#);
    b.wait("answer", 2);
    assert!(
        b.recorded
            .iter()
            .any(|e| e.turn == 1 && e.kind == "metric" && e.text == "cancelled")
    );
    let q = b.submit("什么是行星？");
    assert_eq!(q.input["recent"][1]["kind"], "clarify");
    q.answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("解释内容");
    b.wait("answer", 3);
    assert!(b.d.0.lock().unwrap().views.is_empty());
}

// Compare the same user request while idle, then behind a clarification that
// deliberately requires the two-stage path. The stub sleeps the same amount
// per HTTP request. These timings are not cloud or speech latency estimates.
#[test]
#[ignore = "controlled loopback timing comparison, use --ignored --nocapture"]
fn time_to_first_text_one_vs_two_round_trips() {
    const STUB_DELAY: Duration = Duration::from_millis(120);
    let mut b = Bench::new();
    for routed in [false, true] {
        if routed {
            b.submit("帮我打开").answer(r#"{"intent":"clarify"}"#);
            b.wait("answer", 6);
        }
        let mut times = vec![];
        let mut calls = 0;
        for turn in if routed { 7..=11 } else { 1..=5 } {
            let start = Instant::now();
            b.e.submit("十二加七是多少？").unwrap();
            if routed {
                let q = b.call("intent");
                thread::sleep(STUB_DELAY);
                q.answer(r#"{"intent":"chat"}"#);
            }
            let q = b.call("chat");
            thread::sleep(STUB_DELAY);
            q.answer("synthetic model content");
            b.wait("delta", turn);
            times.push(start.elapsed().as_millis());
            b.wait("answer", turn);
            calls += b
                .recorded
                .iter()
                .filter(|e| e.turn == turn && e.kind == "metric")
                .count();
        }
        times.sort_unstable();
        println!(
            "routed={routed} calls={calls} first_text_ms={times:?} median={}",
            times[2]
        );
        assert_eq!(calls, if routed { 10 } else { 5 });
    }
    assert!(b.d.0.lock().unwrap().views.is_empty());
}

fn keyboard() -> Node {
    Node {
        r#ref: "keyboard".into(),
        role: "Edit".into(),
        actions: vec!["set_value".into()],
        ..Default::default()
    }
}

#[test]
fn follow_up_reuses_the_active_program_and_progresses_to_the_destination() {
    let mut b = Bench::new();
    {
        let mut n = b.d.0.lock().unwrap();
        n.title = Some("New page — Test Reader".into());
        n.controls = vec![
            Node {
                r#ref: "surface".into(),
                name: "Desktop · Test Reader · New page — Test Reader".into(),
                ..Default::default()
            },
            Node {
                r#ref: "private-launch".into(),
                name: "Open · Test Reader".into(),
                actions: vec!["invoke".into()],
                ..Default::default()
            },
            keyboard(),
        ];
    }
    b.submit("你再看一下，已经打开了。")
        .answer(r#"{"intent":"inspect"}"#);
    b.call("inspect").answer("Test Reader 当前是空白页");
    b.wait("answer", 1);
    b.submit("能听到吗？").answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("能听到");
    b.wait("answer", 2);
    let q = b.submit("然后打开资料站。");
    assert_eq!(
        q.input["desktop_context"]["last_foreground_title"],
        "New page — Test Reader"
    );
    q.answer(r#"{"intent":"act","focus":"Test Reader"}"#);
    let q = b.call("execute");
    assert_eq!(
        q.input["previous_task"]["last_foreground_title"],
        "New page — Test Reader"
    );
    assert_eq!(q.input["view"]["controls"][2]["already_foreground"], true);
    q.answer(r#"{"kind":"invoke","ref":"r3"}"#);
    let review = b.call("execute");
    assert_eq!(review.input["withheld"]["result"], "already_foreground");
    assert_eq!(review.input["withheld"]["target"], "Open · Test Reader");
    assert!(review.input.get("previous_inputs").is_none());
    assert!(b.d.0.lock().unwrap().actions.is_empty());
    review.answer(r#"{"kind":"hotkey","key":"ctrl+l"}"#);
    let q = b.call("execute");
    assert_eq!(q.input["previous_inputs"][0]["shortcut"], "ctrl+l");
    q.answer(r#"{"kind":"type","text":"https://example.org/"}"#);
    let q = b.call("execute");
    assert!(
        !q.input["previous_inputs"]
            .to_string()
            .contains("example.org")
    );
    b.d.0.lock().unwrap().title = Some("资料站 — Test Reader".into());
    q.answer(r#"{"kind":"press","key":"enter"}"#);
    let q = b.call("execute");
    assert_eq!(q.input["view"]["foreground_title"], "资料站 — Test Reader");
    q.answer(r#"{"kind":"finish","text":"资料站已打开。"}"#);
    b.wait("answer", 3);
    b.wait("state", 0);
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.views.len(), 6);
    assert_eq!(
        d.actions
            .iter()
            .map(|a| a.kind.as_str())
            .collect::<Vec<_>>(),
        ["hotkey", "type", "press"]
    );
}

#[test]
fn rejected_proposal_is_not_reported_as_delivered_and_can_change_path() {
    for recover in [false, true] {
        let mut b = Bench::new();
        b.receipt("not_executed", "rejected");
        b.d.0.lock().unwrap().controls.push(keyboard());
        b.submit("用快捷键打开搜索框").answer(r#"{"intent":"act"}"#);
        for _ in 0..2 {
            b.call("execute")
                .answer(r#"{"kind":"hotkey","key":"ctrl+f"}"#);
        }
        let q = b.call("execute");
        assert_eq!(q.input["withheld"]["result"], "already_rejected");
        assert_eq!(q.input["previous_inputs"][0]["result"], "not_executed");
        if recover {
            q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
            b.call("execute")
                .answer(r#"{"kind":"finish","text":"已打开"}"#);
            assert_eq!(b.wait("answer", 1), "已打开");
        } else {
            q.answer(r#"{"kind":"hotkey","key":"ctrl+f"}"#);
            assert!(b.wait("error", 1).contains("未执行"));
        }
        b.wait("state", 0);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), if recover { 2 } else { 1 });
        assert_eq!(d.actions.iter().filter(|a| a.kind == "hotkey").count(), 1);
    }
}

#[test]
fn modified_goal_and_receipt_survive_a_long_digression_without_cross_model_leakage() {
    let mut b = Bench::with_vision("vision");
    b.submit("点左边").answer(r#"{"intent":"act"}"#);
    let _held = b.call("execute");
    b.submit("不对，改为点右边")
        .answer(r#"{"intent":"replace"}"#);
    b.wait("answer", 2);
    b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
    b.call("execute")
        .answer(r#"{"kind":"finish","text":"画面中的专属内容"}"#);
    b.wait("answer", 1);
    b.wait("state", 0);
    for turn in 3..=14 {
        let q = b.submit("还在吗？");
        assert_eq!(
            q.input["desktop_context"]["goals"],
            json!(["不对，改为点右边"])
        );
        assert!(q.input["desktop_context"].get("last_input").is_none());
        assert!(!q.input.to_string().contains("Test Editor"));
        assert!(!q.input.to_string().contains("画面中的专属内容"));
        q.answer(r#"{"intent":"chat"}"#);
        b.call("chat").answer("在");
        b.wait("answer", turn);
    }
    b.submit("刚才点了右边吗？")
        .answer(r#"{"intent":"inspect"}"#);
    let visual = b.call("inspect");
    assert_eq!(
        visual.input["desktop_context"]["last_foreground_title"],
        "Test Editor"
    );
    assert_eq!(
        visual.input["desktop_context"]["last_input"]["target"],
        "Button · next"
    );
    assert_eq!(
        visual.input["desktop_context"]["last_input"]["observed_after"],
        true
    );
    visual.answer("当前显示右侧");
    b.wait("answer", 15);
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
}

#[test]
fn clarification_is_a_specific_question_and_never_an_input() {
    let mut b = Bench::new();
    b.submit("后打开译站")
        .answer(r#"{"intent":"clarify","question":"你说的译站是哪个网站？"}"#);
    assert_eq!(b.wait("answer", 1), "你说的译站是哪个网站？");
    let q = b.submit("是资料站");
    assert_eq!(q.input["recent"][0]["kind"], "clarify");
    q.answer(r#"{"intent":"act"}"#);
    let q = b.call("execute");
    assert_eq!(q.input["recent"][0]["answer"], "你说的译站是哪个网站？");
    q.answer(r#"{"kind":"finish","text":"已经显示"}"#);
    b.wait("answer", 2);
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

#[test]
fn a_popup_click_and_its_uia_alias_do_not_count_as_different_operations() {
    let mut b = Bench::new();
    b.submit("单击下一步").answer(r#"{"intent":"act"}"#);
    b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
    b.call("execute")
        .answer(r#"{"kind":"click","x":40,"y":76}"#);
    let q = b.call("execute");
    assert_eq!(q.input["withheld"]["result"], "already_delivered");
    q.answer(r#"{"kind":"finish","text":"已核对目标"}"#);
    b.wait("answer", 1);
    b.wait("state", 0);
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.actions.len(), 1);
    assert_eq!(d.views.len(), 3);
}

#[test]
fn silent_visible_operation_keeps_the_answer_constraints_and_receipt() {
    let mut b = Bench::new();
    b.submit("只切到下一页，不要修改任何内容").answer(
        r#"{"intent":"act","feedback":"action_only","constraints":["不要修改任何内容","invented constraint"]}"#);
    let q = b.call("execute");
    assert_eq!(q.input["feedback"], "action_only");
    assert_eq!(q.input["constraints"], json!(["不要修改任何内容"]));
    b.d.0.lock().unwrap().title = Some("Page Two".into());
    q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
    let q = b.call("execute");
    assert_eq!(q.input["view"]["foreground_title"], "Page Two");
    q.answer(r#"{"kind":"finish","outcome":"visible_success","text":"已切到下一页。"}"#);
    assert_eq!(b.wait("answer", 1), "已切到下一页。");
    assert!(b.recorded.last().unwrap().quiet);
    b.wait("state", 0);
    assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 3);
    let q = b.submit("我刚才是让你做什么？");
    assert_eq!(q.input["recent"][0]["answer"], "已切到下一页。");
    let ctx = &q.input["desktop_context"];
    assert_eq!(ctx["constraints"], json!(["不要修改任何内容"]));
    assert_eq!(ctx["next_step"], "none");
    assert_eq!(ctx["inputs_delivered"], 1);
    assert_eq!(ctx["outcome"], "visible_success");
    assert!(ctx["observation_age_ms"].is_u64());
    q.answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("只切到下一页。");
    b.wait("answer", 2);
    assert!(!b.recorded.last().unwrap().quiet);
}

#[test]
fn missing_evidence_or_explanation_never_goes_quiet() {
    for (command, feedback, outcome, receipt, changed, text) in [
        (
            "翻页",
            "action_only",
            "visible_success",
            "verified",
            false,
            "已翻页",
        ),
        (
            "翻页",
            "action_only",
            "visible_success",
            "not_executed",
            true,
            "没有执行",
        ),
        (
            "翻页",
            "action_only",
            "partial",
            "verified",
            true,
            "还差一步",
        ),
        (
            "翻页",
            "action_only",
            "blocked",
            "verified",
            true,
            "出现阻塞",
        ),
        (
            "翻页",
            "action_only",
            "needs_user",
            "verified",
            true,
            "请手动完成操作",
        ),
        (
            "翻页",
            "action_only",
            "uncertain",
            "verified",
            true,
            "尚待核实",
        ),
        (
            "翻页",
            "action_only",
            "answer",
            "verified",
            true,
            "总共十行",
        ),
        (
            "翻页",
            "action_only",
            "visible_success",
            "verified",
            true,
            "需要登录授权",
        ),
        (
            "翻页",
            "action_only",
            "visible_success",
            "verified",
            true,
            "你想切到哪一页？",
        ),
        (
            "翻页并告诉我页码",
            "action_only",
            "visible_success",
            "verified",
            true,
            "已翻到第二页",
        ),
        (
            "翻页",
            "report",
            "visible_success",
            "verified",
            true,
            "已翻到第二页",
        ),
        (
            "翻页",
            "action_only",
            "other",
            "verified",
            true,
            "已翻到第二页",
        ),
        (
            "翻页",
            "action_only",
            "visible_success",
            "none",
            true,
            "已翻到第二页",
        ),
    ] {
        let mut b = Bench::new();
        b.submit(command)
            .answer(&json!({"intent":"act","feedback":feedback}).to_string());
        let mut q = b.call("execute");
        if receipt != "none" {
            b.receipt(receipt, "input");
            if changed {
                b.d.0.lock().unwrap().title = Some("Page Two".into());
            }
            q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
            q = b.call("execute");
        }
        q.answer(&json!({"kind":"finish","outcome":outcome,"text":text}).to_string());
        assert_eq!(b.wait("answer", 1), text);
        assert!(
            !b.recorded.last().unwrap().quiet,
            "{command} {feedback} {outcome} {text}"
        );
        b.wait("state", 0);
    }
}

#[test]
fn explicit_narration_survives_plan_changes_and_distinguishes_receipts_from_completion() {
    let mut b = Bench::new();
    b.submit("点按钮，然后翻页，每一步告诉我")
        .answer(r#"{"intent":"act","feedback":"step_by_step"}"#);
    b.call("execute")
        .answer(r#"{"kind":"click","x":10,"y":10}"#);
    let _held = b.call("execute");
    assert!(b.wait("progress", 1).contains("正在核对"));
    assert!(!b.recorded.last().unwrap().quiet);
    b.submit("改成点下一步")
        .answer(r#"{"intent":"replace","feedback":"action_only"}"#);
    b.wait("answer", 2);
    assert!(!b.recorded.last().unwrap().quiet);
    let q = b.call("execute");
    assert_eq!(q.input["feedback"], "step_by_step");
    b.d.0.lock().unwrap().title = Some("Page Two".into());
    q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
    b.call("execute")
        .answer(r#"{"kind":"finish","outcome":"visible_success","text":"已翻到第二页"}"#);
    b.wait("progress", 1);
    b.wait("answer", 1);
    assert!(!b.recorded.last().unwrap().quiet);
    b.wait("state", 0);
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 2);
}

#[test]
fn concise_edit_is_recorded_but_old_action_cannot_silence_a_new_goal() {
    let mut b = Bench::new();
    b.submit("翻页")
        .answer(r#"{"intent":"act","feedback":"action_only"}"#);
    b.call("execute")
        .answer(r#"{"kind":"click","x":10,"y":10}"#);
    let _held = b.call("execute");
    b.submit("再选择项目")
        .answer(r#"{"intent":"append","feedback":"action_only"}"#);
    assert_eq!(b.wait("answer", 2), "已追加要求。");
    assert!(b.recorded.last().unwrap().quiet);
    b.call("execute")
        .answer(r#"{"kind":"finish","outcome":"visible_success","text":"已选择项目"}"#);
    b.wait("answer", 1);
    assert!(!b.recorded.last().unwrap().quiet);
}

mod foreground {
    use super::*;
    use awesome_engine::ForegroundReason::*;
    const ACT: &str = r#"{"intent":"act"}"#;
    const INVOKE: &str = r#"{"kind":"invoke","ref":"r1"}"#;
    fn shortcut(label: &str, id: &str) -> Node {
        Node {
            role: "Button".into(),
            name: label.into(),
            r#ref: id.into(),
            actions: vec!["invoke".into()],
            ..Default::default()
        }
    }
    #[test]
    fn inspect_keeps_the_image_and_scope_even_if_input_is_unavailable() {
        let mut b = Bench::new();
        b.d.0.lock().unwrap().restricted = Some((1, Elevated));
        b.submit("当前屏幕上有什么")
            .answer(r#"{"intent":"inspect"}"#);
        let q = b.call("inspect");
        let view = &q.input["view"];
        assert_eq!(view["foreground_reason"], "elevated");
        assert!(view["input_limit"].as_str().unwrap().contains("权限高于"));
        assert!(!view.to_string().contains("No stable foreground"));
        q.answer("看到了窗口。");
        assert_eq!(b.wait("answer", 1), "看到了窗口。");
        assert!(!b.d.0.lock().unwrap().views[0].1);
    }
    #[test]
    fn no_planning_retries_or_input_on_takeover_and_protected_surfaces() {
        for (reason, detail) in [
            (Changed, "切换"),
            (OwnProcess, "助手自己的窗口"),
            (Sensitive, "敏感"),
            (Protected, "保护"),
            (Elevated, "权限高于"),
            (OtherUser, "另一个用户"),
            (OtherSession, "另一个系统会话"),
            (UserInput, "键鼠"),
            (ViewOnly, "只允许查看"),
            (Unknown, "接收输入"),
        ] {
            let mut b = Bench::new();
            {
                let mut d = b.d.0.lock().unwrap();
                d.restricted = Some((1, reason));
                d.controls.push(shortcut("Open · 目标", "private-ref"));
            }
            b.submit("打开目标").answer(ACT);
            assert!(b.wait("answer", 1).contains(detail));
            assert!(b.listener.accept().is_err());
            let d = b.d.0.lock().unwrap();
            assert!(d.actions.is_empty());
            assert_eq!(d.views.len(), 1);
        }
    }
    #[test]
    fn an_unbound_start_can_only_use_a_fresh_unique_launch_or_focus() {
        for (reason, label) in [
            (NoForeground, "Open · 目标"),
            (Hidden, "Focus · 目标"),
            (Unavailable, "Focus · 目标"),
            (Unspecified, "Open · 目标"),
        ] {
            let mut b = Bench::new();
            {
                let mut d = b.d.0.lock().unwrap();
                d.restricted = Some((1, reason));
                d.controls.push(shortcut(label, "private-ref"));
            }
            b.submit("打开目标").answer(ACT);
            let q = b.call("execute");
            assert_eq!(q.input["view"]["controls"][0]["ref"], "r2");
            assert!(!q.input["view"].to_string().contains("No stable foreground"));
            q.answer(r#"{"kind":"invoke","ref":"r2"}"#);
            b.call("execute")
                .answer(r#"{"kind":"finish","text":"已核对"}"#);
            b.wait("answer", 1);
            let d = b.d.0.lock().unwrap();
            assert_eq!(d.actions.len(), 1);
            assert_eq!(d.actions[0].r#ref, "private-ref");
            assert_eq!(d.views.len(), 2);
        }
    }
    #[test]
    fn ambiguous_candidates_cannot_start_a_loop_or_send_a_gesture() {
        for reply in [
            r#"{"kind":"observe"}"#,
            r#"{"kind":"invoke","ref":"r2"}"#,
            r#"{"kind":"click","x":10,"y":20}"#,
            r#"{"kind":"finish","text":"看不到桌面"}"#,
        ] {
            let mut b = Bench::new();
            {
                let mut d = b.d.0.lock().unwrap();
                d.restricted = Some((1, Hidden));
                d.controls.extend([
                    shortcut("Focus · 目标", "private-a"),
                    shortcut("Focus · 目标", "private-b"),
                ]);
            }
            b.submit("打开目标").answer(ACT);
            b.call("execute").answer(reply);
            assert!(b.wait("answer", 1).contains("隐藏"));
            let d = b.d.0.lock().unwrap();
            assert!(d.actions.is_empty());
            assert_eq!(d.views.len(), 1);
        }
    }
    #[test]
    fn only_recognized_handoff_errors_can_reach_the_user() {
        for (code, detail) in [
            ("handoff_changed", "收起助手"),
            ("panel_visible", "助手主窗口"),
            ("private-detail", "无法获取当前桌面"),
        ] {
            let mut b = Bench::new();
            b.d.0.lock().unwrap().handoff_error = Some(code.into());
            b.submit("点击下一步").answer(ACT);
            let message = b.wait("error", 1);
            assert!(message.contains(detail) && !message.contains(code));
            assert!(b.d.0.lock().unwrap().actions.is_empty());
        }
    }
    #[test]
    fn own_window_after_review_explains_the_lost_target_and_consumes_approval() {
        let mut b = Bench::new();
        b.d.0.lock().unwrap().restricted = Some((2, OwnProcess));
        b.submit("每一步先问我，点击下一步").answer(ACT);
        b.call("execute").answer(INVOKE);
        b.wait("review", 1);
        let token = format!("approve:{}", b.recorded.last().unwrap().stage);
        b.e.control(&token).unwrap();
        assert!(b.wait("answer", 1).contains("助手自己的窗口"));
        assert!(b.e.control(&token).is_err());
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
    #[test]
    fn destroyed_input_target_never_becomes_a_replayable_task() {
        for receipt in [true, false] {
            let mut b = Bench::new();
            if receipt {
                b.receipt("not_executed", "target_gone");
            } else {
                b.d.0.lock().unwrap().restricted = Some((2, TargetClosed));
            }
            b.submit("点击下一步").answer(ACT);
            b.call("execute").answer(INVOKE);
            assert!(
                b.wait(if receipt { "error" } else { "answer" }, 1)
                    .contains("已关闭")
            );
            b.wait("state", 0);
            b.e.submit("继续").unwrap();
            b.wait("error", 2);
            assert!(b.listener.accept().is_err());
            assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
        }
    }
}

mod resume {
    use super::*;

    #[test]
    fn an_unfinished_operation_is_never_completed_from_old_context() {
        let mut b = Bench::new();
        b.submit("帮我打开").answer(r#"{"intent":"act"}"#);
        assert!(b.wait("answer", 1).contains("打开什么"));
        assert!(b.d.0.lock().unwrap().views.is_empty());
        for turn in 2..=12 {
            b.submit("还在吗").answer(r#"{"intent":"chat"}"#);
            b.call("chat").answer("在");
            b.wait("answer", turn);
        }
        let continuation = b.submit("是第二项");
        assert!(
            continuation.input["recent"]
                .as_array()
                .unwrap()
                .iter()
                .any(|e| e["kind"] == "clarify" && e["question"] == "帮我打开")
        );
        continuation
            .answer(r#"{"intent":"clarify","question":"要切到已有的第二项，还是再新建一项？"}"#);
        assert!(b.wait("answer", 13).contains("新建"));
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }

    #[test]
    fn a_remainder_edit_keeps_prior_work_and_limits_across_unrelated_questions() {
        let mut b = Bench::new();
        b.d.0.lock().unwrap().controls.push(keyboard());
        let original = "写两段文字，别提交";
        b.submit(original).answer(r#"{"intent":"act"}"#);
        b.call("execute")
            .answer(r#"{"kind":"type","text":"第一段"}"#);
        let _in_flight = b.call("execute");
        b.submit("三加五等于几").answer(r#"{"intent":"chat"}"#);
        b.call("chat").answer("八");
        assert_eq!(b.wait("answer", 2), "八");
        let edit = "剩下的改成一个标题";
        b.submit(edit).answer(r#"{"intent":"replace"}"#);
        b.wait("answer", 3);
        let q = b.call("execute");
        assert_eq!(q.input["goals"], json!([edit]));
        assert_eq!(q.input["continuity"], "remaining");
        assert_eq!(q.input["original_request"], original);
        assert_eq!(q.input["constraints"], json!(["别提交"]));
        assert_eq!(q.input["previous_task"]["inputs_delivered"], 1);
        assert_eq!(q.input["previous_inputs"][0]["observed_after"], true);
        assert!(!q.input.to_string().contains("第一段"));
        q.answer(r#"{"kind":"finish","outcome":"partial","text":"已核对正文，请指定标题位置。"}"#);
        b.wait("answer", 1);
        b.wait("state", 0);
        for turn in 4..=15 {
            b.submit("还有吗").answer(r#"{"intent":"chat"}"#);
            b.call("chat").answer("有");
            b.wait("answer", turn);
        }
        let q = b.submit("继续之前的文字，标题在开头");
        let ctx = &q.input["desktop_context"];
        assert_eq!(ctx["original_request"], original);
        assert_eq!(ctx["inputs_delivered"], 1);
        assert_eq!(ctx["last_report"], "已核对正文，请指定标题位置。");
        assert_eq!(ctx["task_window_title"], "Test Editor");
        q.answer(r#"{"intent":"act","continuity":"resume"}"#);
        let q = b.call("execute");
        assert_eq!(q.input["constraints"], json!(["别提交"]));
        assert_eq!(
            q.input["goals"],
            json!([edit, "继续之前的文字，标题在开头"])
        );
        q.answer(r#"{"kind":"finish","outcome":"answer","text":"核对后没有再写。"}"#);
        b.wait("answer", 16);
        b.wait("state", 0);
        b.submit("新任务，点剩余项目")
            .answer(r#"{"intent":"act","continuity":"new"}"#);
        let q = b.call("execute");
        assert!(q.input.get("constraints").is_none() && q.input.get("original_request").is_none());
        assert_eq!(q.input["goals"], json!(["新任务，点剩余项目"]));
        q.answer(r#"{"kind":"finish","text":"不需要操作"}"#);
        b.wait("answer", 17);
        b.wait("state", 0);
        assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
    }

    fn surface(program: &str, caption: &str) -> Node {
        Node {
            r#ref: "surface".into(),
            name: format!("Desktop · {program} · {caption}"),
            ..Default::default()
        }
    }
    fn paused_with_another_window(candidates: usize) -> Bench {
        let b = Bench::new();
        b.d.0.lock().unwrap().controls = vec![surface("Writer", "Test Editor")];
        b.submit("编辑当前草稿").answer(r#"{"intent":"act"}"#);
        let _waiting = b.call("execute");
        b.e.control("pause").unwrap();
        {
            let mut n = b.d.0.lock().unwrap();
            n.switch = true;
            n.title = Some("Another window".into());
            n.controls = vec![surface("Search", "Another window")];
            for i in 0..candidates {
                n.controls.push(Node {
                    r#ref: format!("private-candidate-{i}"),
                    name: "Focus · Writer · Test Editor".into(),
                    actions: vec!["invoke".into()],
                    ..Default::default()
                });
            }
        }
        b.e.control("resume").unwrap();
        b
    }

    #[test]
    fn switched_window_cannot_receive_stale_input() {
        for candidates in [0, 1, 2] {
            let mut b = paused_with_another_window(candidates);
            if candidates == 1 {
                let q = b.call("execute");
                assert_eq!(q.input["recheck_target"]["title"], "Test Editor");
                q.answer(r#"{"kind":"click","x":20,"y":25}"#);
            }
            assert!(b.wait("answer", 1).contains("Test Editor"));
            b.wait("state", 0);
            let d = b.d.0.lock().unwrap();
            assert_eq!(d.views.len(), 2);
            assert!(d.actions.is_empty());
        }
    }

    #[test]
    fn a_unique_focus_candidate_requires_another_matching_observation() {
        for switched in [false, true] {
            let mut b = paused_with_another_window(1);
            let q = b.call("execute");
            if switched {
                let mut n = b.d.0.lock().unwrap();
                n.controls = vec![surface("Writer", "Test Editor")];
                n.title = Some("Test Editor".into());
            }
            q.answer(r#"{"kind":"invoke","ref":"r3"}"#);
            if switched {
                let q = b.call("execute");
                assert_eq!(q.input["view"]["foreground_title"], "Test Editor");
                q.answer(r#"{"kind":"finish","text":"草稿已核对"}"#);
            }
            let answer = b.wait("answer", 1);
            assert_eq!(answer == "草稿已核对", switched);
            b.wait("state", 0);
            let d = b.d.0.lock().unwrap();
            assert_eq!(d.views.len(), 3);
            assert_eq!(d.actions.len(), 1);
            assert_eq!(d.actions[0].r#ref, "private-candidate-0");
        }
    }

    #[test]
    fn a_confirmed_return_rechecks_the_application_and_does_not_loop_on_a_new_token() {
        let mut b = paused_with_another_window(0);
        assert!(b.wait("answer", 1).contains("Test Editor"));
        b.wait("state", 0);
        {
            let mut n = b.d.0.lock().unwrap();
            n.title = Some("Test Editor".into());
            n.controls = vec![surface("Writer", "Test Editor")];
        }
        b.submit("我已切回，请继续")
            .answer(r#"{"intent":"act","continuity":"resume","confirmed_return":"我已切回"}"#);
        let q = b.call("execute");
        assert_eq!(q.input["view"]["foreground_title"], "Test Editor");
        q.answer(r#"{"kind":"finish","text":"已重新核对草稿"}"#);
        assert_eq!(b.wait("answer", 2), "已重新核对草稿");
        b.wait("state", 0);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }

    #[test]
    fn handoff_preserves_an_incomplete_goal_until_explicit_continuation() {
        let mut b = Bench::new();
        let action = "依次核对两处信息";
        b.submit(action).answer(r#"{"intent":"act"}"#);
        b.call("execute").answer(r#"{"kind":"finish","outcome":"needs_user","text":"已核对第一处，第二处需要登录。请先接手。"}"#);
        b.wait("answer", 1);
        assert!(!b.recorded.last().unwrap().quiet);
        b.wait("state", 0);
        let q = b.submit("继续");
        assert_eq!(q.input["desktop_context"]["outcome"], "needs_user");
        q.answer(r#"{"intent":"act"}"#);
        let q = b.call("execute");
        assert_eq!(q.input["goals"], json!([action]));
        assert_eq!(q.input["continuity"], "resume");
        assert_eq!(q.input["previous_task"]["next_step"], "await_user");
        q.answer(r#"{"kind":"finish","outcome":"answer","text":"已核对第二处。"}"#);
        b.wait("answer", 2);
        b.wait("state", 0);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
}

mod waiting {
    use super::*;
    fn loading() -> (Bench, Request) {
        let b = Bench::new();
        b.submit("切换到下一页")
            .answer(r#"{"intent":"act","feedback":"action_only"}"#);
        let q = b.call("execute");
        b.d.0.lock().unwrap().title = Some("Loading".into());
        q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
        let q = b.call("execute");
        (b, q)
    }

    #[test]
    fn unchanged_loading_skips_intermediate_inference_and_final_check_is_read_only() {
        for reply in [
            r#"{"kind":"invoke","ref":"r1"}"#,
            r#"{"kind":"finish","outcome":"visible_success","text":"已切换。"}"#,
        ] {
            let (mut b, q) = loading();
            q.answer(r#"{"kind":"observe"}"#);
            let q = b.call("execute");
            assert_eq!(
                q.input["waiting"],
                json!({"rounds":4,"unchanged":4,"final_check":true})
            );
            q.answer(reply);
            assert!(b.wait("answer", 1).contains("确认就绪"));
            assert!(!b.recorded.last().unwrap().quiet);
            b.wait("state", 0);
            assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 4);
            let d = b.d.0.lock().unwrap();
            assert_eq!(d.views.len(), 6);
            assert_eq!(d.actions.len(), 1);
        }
    }

    #[test]
    fn continue_after_uncertainty_verifies_before_any_new_action() {
        let (mut b, q) = loading();
        q.answer(r#"{"kind":"finish","outcome":"uncertain","text":"未能确认，稍后可以说继续。"}"#);
        b.wait("answer", 1);
        b.wait("state", 0);
        let r = b.submit("继续");
        assert_eq!(r.input["desktop_context"]["outcome"], "uncertain");
        r.answer(r#"{"intent":"act"}"#);
        let q = b.call("execute");
        assert_eq!(q.input["goals"], json!(["切换到下一页"]));
        assert_eq!(q.input["waiting"]["final_check"], true);
        q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
        assert!(b.wait("answer", 2).contains("无法确认"));
        b.wait("state", 0);
        assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
    }

    #[test]
    fn multiple_transition_views_allow_progress_but_never_replay_login() {
        let (mut b, mut q) = loading();
        for (index, title) in ["Rendering", "Login required"].iter().enumerate() {
            b.d.0.lock().unwrap().title = Some(title.to_string());
            q.answer(r#"{"kind":"observe"}"#);
            q = b.call("execute");
            assert_eq!(q.input["view"]["foreground_title"], *title);
            assert_eq!(q.input["waiting"]["rounds"], index + 1);
            assert_eq!(q.input["waiting"]["final_check"], false);
            assert_eq!(q.input["previous_inputs"].as_array().unwrap().len(), 1);
        }
        q.answer(r#"{"kind":"finish","outcome":"needs_user","text":"下一页需要登录，请先接手。"}"#);
        assert!(b.wait("answer", 1).contains("登录"));
        assert!(!b.recorded.last().unwrap().quiet);
        b.wait("state", 0);
        assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
    }

    #[test]
    fn stop_during_wait_cancels_remaining_probes() {
        let (b, q) = loading();
        q.answer(r#"{"kind":"observe"}"#);
        let start = Instant::now();
        while b.d.0.lock().unwrap().views.len() < 3 {
            assert!(start.elapsed() < TIMEOUT);
            thread::sleep(Duration::from_millis(5));
        }
        b.e.control("stop").unwrap();
        let count = b.d.0.lock().unwrap().views.len();
        thread::sleep(Duration::from_millis(470));
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), 1);
        assert_eq!(d.views.len(), count);
        assert!(b.listener.accept().is_err());
    }

    #[test]
    fn rejected_alternate_does_not_erase_delivery_to_the_same_control() {
        let b = Bench::new();
        b.d.0.lock().unwrap().controls.push(keyboard());
        b.submit("请切到下一页后打开搜索框")
            .answer(r#"{"intent":"act"}"#);
        b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
        let q = b.call("execute");
        b.receipt("not_executed", "rejected");
        q.answer(r#"{"kind":"hotkey","key":"ctrl+f"}"#);
        b.call("execute")
            .answer(r#"{"kind":"click","x":40,"y":76}"#);
        let q = b.call("execute");
        assert_eq!(q.input["withheld"]["result"], "already_delivered");
        assert_eq!(q.input["previous_inputs"][1]["result"], "not_executed");
        q.answer(r#"{"kind":"finish","outcome":"partial","text":"已翻页，无法打开搜索框。"}"#);
        let mut b = b;
        b.wait("answer", 1);
        b.wait("state", 0);
        assert_eq!(b.d.0.lock().unwrap().actions.len(), 2);
    }
}

mod checkpoints {
    use super::*;
    const ACT: &str = r#"{"intent":"act"}"#;
    const RESUME: &str = r#"{"intent":"act","continuity":"resume"}"#;
    const DONE: &str = r#"{"kind":"finish","outcome":"answer","text":"核对完成"}"#;

    fn complete(b: &mut Bench, n: i64) {
        b.wait("answer", n);
        b.wait("state", 0);
    }
    fn hold(b: &mut Bench, turn: i64, name: &str, limit: &str, question: &str) {
        b.d.0.lock().unwrap().title = Some(name.into());
        b.submit(&format!("整理{name}，{limit}"))
            .answer(&json!({"intent":"act","constraints":[limit]}).to_string());
        b.call("execute")
            .answer(&json!({"kind":"finish","outcome":"needs_user","text":question}).to_string());
        complete(b, turn);
        assert!(
            b.recorded
                .iter()
                .any(|e| e.kind == "pending" && e.turn == turn && e.text.contains(question))
        );
    }

    #[test]
    fn inventory_names_stay_out_of_later_requests_even_for_a_single_model() {
        let mut b = Bench::new();
        let request = "列出全部打开的文件夹，不要切换窗口";
        b.e.submit(request).unwrap();
        assert!(b.wait("answer", 1).contains("示例"));
        assert!(
            b.recorded
                .iter()
                .any(|e| e.kind == "intent" && e.stage == "inventory")
        );
        let r = b.submit("现在还在吗");
        assert_eq!(r.input["recent"][0]["question"], request);
        assert!(!r.input.to_string().contains("示例"));
        r.answer(r#"{"intent":"chat"}"#);
        let chat = b.call("chat");
        assert!(!chat.input.to_string().contains("示例"));
        chat.answer("在");
        b.wait("answer", 2);
        b.submit("现在看一下").answer(r#"{"intent":"inspect"}"#);
        let look = b.call("inspect");
        assert!(!look.input.to_string().contains("示例"));
        look.answer("已核对");
        b.wait("answer", 3);
    }

    #[test]
    fn reordered_choices_and_reselecting_a_named_active_item_do_not_click() {
        let item = |name: &str, selected: bool| Node {
            role: "Button".into(),
            name: name.into(),
            r#ref: name.into(),
            actions: vec!["invoke".into()],
            state: if selected {
                "Selected".into()
            } else {
                String::new()
            },
            ..Default::default()
        };
        for answer in ["第二个", "乙"] {
            let mut b = Bench::new();
            b.d.0.lock().unwrap().controls = vec![item("甲", false), item("乙", false)];
            hold(&mut b, 1, "选择", "请先问我选项", "甲还是乙？");
            b.d.0.lock().unwrap().controls = vec![item("乙", true), item("甲", false)];
            b.submit(answer).answer(RESUME);
            let reply = b.wait("answer", 2);
            assert!(reply.contains(if answer == "乙" { "已" } else { "顺序" }));
            b.wait("state", 0);
            assert!(b.d.0.lock().unwrap().actions.is_empty());
        }
    }

    #[test]
    fn a_new_explicit_tab_switch_is_not_blocked_by_the_resume_guard() {
        let mut b = Bench::new();
        let tab = |name: &str, sel: bool| Node {
            role: "Button".into(),
            name: format!("TabItem · {name}{}", if sel { " [selected]" } else { "" }),
            r#ref: name.into(),
            actions: vec!["invoke".into()],
            ..Default::default()
        };
        b.d.0.lock().unwrap().controls = vec![tab("甲", true), tab("乙", false)];
        b.submit("切到乙标签").answer(ACT);
        let r = b.call("execute");
        b.d.0.lock().unwrap().controls = vec![tab("乙", true), tab("甲", false)];
        r.answer(r#"{"kind":"invoke","ref":"r3"}"#);
        b.call("execute").answer(DONE);
        complete(&mut b, 1);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), 1);
        assert_eq!(d.actions[0].r#ref, "乙");
    }

    #[test]
    fn selecting_a_visual_question_does_not_publish_it_to_the_chat_model() {
        let mut b = Bench::with_vision("separate");
        hold(
            &mut b,
            1,
            "第一份",
            "保留金额",
            "私密窗口中的数字是 558811 吗？",
        );
        hold(&mut b, 2, "第二份", "保留日期", "请指定日期");
        b.submit("有金额那份").answer(
            r#"{"intent":"act","continuity":"resume","task_id":1,"task_reference":"金额"}"#,
        );
        assert!(b.wait("answer", 3).contains("558811"));
        let q = b.submit("你在吗");
        assert!(!q.input.to_string().contains("558811"));
        q.answer(r#"{"intent":"chat"}"#);
        let r = b.call("chat");
        assert!(!r.input.to_string().contains("558811"));
        r.answer("在");
        b.wait("answer", 4);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }

    #[test]
    fn a_different_completed_task_and_digression_do_not_replace_a_pending_subject() {
        let mut b = Bench::new();
        hold(&mut b, 1, "甲稿", "别发送", "请指定第二段位置");
        b.d.0.lock().unwrap().title = Some("乙稿".into());
        b.submit("给乙稿换标题，不要改正文").answer(ACT);
        b.call("execute").answer(DONE);
        complete(&mut b, 2);
        for n in 3..15 {
            b.submit("还在吗").answer(r#"{"intent":"chat"}"#);
            b.call("chat").answer("在");
            b.wait("answer", n);
        }
        b.d.0.lock().unwrap().title = Some("甲稿".into());
        let r = b.submit("回到甲稿继续，第二段放在最后");
        assert_eq!(r.input["desktop_context"]["pending_tasks"][0]["task_id"], 1);
        r.answer(RESUME);
        let q = b.call("execute");
        assert_eq!(q.input["previous_task"]["task_id"], 1);
        assert_eq!(q.input["previous_task"]["last_report"], "请指定第二段位置");
        assert_eq!(q.input["constraints"], json!(["别发送"]));
        assert_eq!(q.input["recheck_target"]["title"], "甲稿");
        assert_eq!(q.input["goals"][0], "整理甲稿，别发送");
        q.answer(DONE);
        complete(&mut b, 15);
        assert!(
            b.recorded
                .iter()
                .any(|e| e.kind == "pending" && e.turn == 1 && e.text.is_empty())
        );
    }
    #[test]
    fn bare_continue_never_chooses_between_two_tasks_and_choice_is_not_approval() {
        let mut b = Bench::new();
        hold(&mut b, 1, "甲稿", "保留金额", "甲稿处理哪段？");
        hold(&mut b, 2, "乙稿", "保留日期", "乙稿用什么格式？");
        b.submit("继续")
            .answer(r#"{"intent":"act","continuity":"resume","task_id":2}"#);
        let question = b.wait("answer", 3);
        assert!(question.contains("甲稿") && question.contains("乙稿"));
        b.submit("有金额那份").answer(
            r#"{"intent":"act","continuity":"resume","task_id":1,"task_reference":"金额"}"#,
        );
        assert!(b.wait("answer", 4).contains("甲稿处理哪段"));
        assert_eq!(b.d.0.lock().unwrap().views.len(), 2);
        b.d.0.lock().unwrap().title = Some("甲稿".into());
        let q = b.submit("处理第三段");
        assert_eq!(q.input["desktop_context"]["task_id"], 1);
        q.answer(RESUME);
        let r = b.call("execute");
        assert_eq!(r.input["constraints"], json!(["保留金额"]));
        assert_eq!(r.input["goals"][1], "处理第三段");
        assert!(b.e.control("cancel_pending:1").is_err());
        b.e.control("cancel_pending:2").unwrap();
        assert!(b.e.control("cancel_pending:2").is_err());
        r.answer(DONE);
        complete(&mut b, 5);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
    #[test]
    fn cancellation_works_even_after_worker_release() {
        let mut b = Bench::new();
        hold(&mut b, 1, "草稿", "保留金额", "请先选定位置");
        b.e.control("stop").unwrap();
        assert_eq!(b.wait("pending", 1), "");
        b.e.submit("继续").unwrap();
        assert!(b.wait("error", 2).contains("没有正在执行"));
        let q = b.submit("刚才的任务怎么样");
        assert_eq!(q.input["desktop_context"]["outcome"], "cancelled");
        assert!(q.input["desktop_context"].get("pending_tasks").is_none());
        q.answer(r#"{"intent":"chat"}"#);
        b.call("chat").answer("已取消");
        b.wait("answer", 3);
        assert_eq!(b.d.0.lock().unwrap().views.len(), 1);
    }
    #[test]
    fn amended_scope_only_changes_the_named_exception_and_keeps_unrelated_limits() {
        let mut b = Bench::new();
        b.submit("整理草稿，引文保留原文，别改署名")
            .answer(r#"{"intent":"act","constraints":["引文保留原文","别改署名"]}"#);
        let _old = b.call("execute");
        b.submit("都改成英文")
            .answer(r#"{"intent":"replace","continuity":"new"}"#);
        b.wait("answer", 2);
        let r = b.call("execute");
        assert_eq!(r.input["continuity"], "whole");
        assert_eq!(r.input["constraints"], json!(["引文保留原文", "别改署名"]));
        b.submit("引文也翻译").answer(r#"{"intent":"replace","continuity":"whole","constraint_changes":[{"old":"引文保留原文","new":"引文也翻译"}]}"#);
        b.wait("answer", 3);
        let q = b.call("execute");
        assert_eq!(q.input["constraints"], json!(["别改署名", "引文也翻译"]));
        q.answer(DONE);
        complete(&mut b, 1);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }

    #[test]
    fn a_conflicting_clarification_stops_inflight_input() {
        let mut b = Bench::new();
        b.submit("翻译正文，引文保留原文").answer(ACT);
        let _old = b.call("execute");
        b.submit("全文都要英文")
            .answer(r#"{"intent":"clarify","conflict":true,"question":"引文也要翻译吗？"}"#);
        b.wait("answer", 2);
        assert!(
            b.recorded
                .iter()
                .any(|e| e.kind == "state" && e.stage == "paused")
        );
        b.e.control("stop").unwrap();
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }

    #[test]
    fn no_resume_input_into_switched_or_ambiguous_tabs() {
        for duplicate in [false, true] {
            let mut b = Bench::new();
            let tab = |caption: &str, sel: bool| Node {
                role: "TabItem".into(),
                name: caption.into(),
                state: if sel { "Selected" } else { "Unselected" }.into(),
                ..Default::default()
            };
            let name = if duplicate { "草稿" } else { "另一份" };
            b.d.0.lock().unwrap().controls = vec![keyboard(), tab("草稿", true), tab(name, false)];
            b.submit("在当前文档末尾输入标题").answer(ACT);
            let _held = b.call("execute");
            b.e.control("pause").unwrap();
            b.d.0.lock().unwrap().controls = vec![keyboard(), tab("草稿", false), tab(name, true)];
            b.e.control("resume").unwrap();
            assert!(b.wait("answer", 1).contains("标签页"));
            b.wait("state", 0);
            assert!(b.d.0.lock().unwrap().actions.is_empty());
        }
    }

    #[test]
    fn recent_cross_window_fields_reach_the_planner_but_never_the_alternate_chat_model() {
        let mut b = Bench::with_vision("test-vision");
        let field = |role: &str, name: &str| Node {
            role: role.into(),
            name: name.into(),
            ..Default::default()
        };
        b.d.0.lock().unwrap().controls = vec![
            field("DataItem", "项目编号8 99.01"),
            field("Edit", "不得保存的编辑值"),
        ];
        b.submit("对照两份单据的金额").answer(ACT);
        let q = b.call("execute");
        b.d.0.lock().unwrap().controls = vec![field("Text", "项目编号8 103.11")];
        b.d.0.lock().unwrap().title = Some("另一页".into());
        q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
        let r = b.call("execute");
        assert!(r.input["observations"].to_string().contains("99.01"));
        assert!(!r.input["observations"].to_string().contains("不得保存"));
        assert!(r.input["view"].to_string().contains("103.11"));
        r.answer(r#"{"kind":"finish","outcome":"partial","text":"99.01 仍需复核"}"#);
        complete(&mut b, 1);
        let request = b.submit("先等我一下好吗？");
        assert!(!request.input.to_string().contains("99.01"));
        request.answer(r#"{"intent":"chat"}"#);
        let chat = b.call("chat");
        assert!(!chat.input.to_string().contains("99.01"));
        chat.answer("好");
        b.wait("answer", 2);
    }
}

mod alignment {
    use super::*;
    const ACT: &str = r#"{"intent":"act"}"#;
    const NEXT: &str = r#"{"kind":"invoke","ref":"r1"}"#;
    const DONE: &str = r#"{"kind":"finish","text":"核对结束。"}"#;
    fn end(b: &mut Bench, t: i64) {
        b.wait("answer", t);
        b.wait("state", 0);
    }
    fn review(b: &mut Bench, turn: i64) -> String {
        loop {
            let txt = b.wait("review", turn);
            if txt.is_empty() {
                continue;
            }
            let id = b.recorded.last().unwrap().stage.clone();
            assert!(!id.is_empty());
            return format!("approve:{id}");
        }
    }
    #[test]
    fn one_confirmation_per_step_and_fresh_ref_after_aside() {
        let mut b = Bench::new();
        b.e.control("mode_review").unwrap();
        b.d.0.lock().unwrap().controls.push(keyboard());
        b.submit("点下一步后向下翻页").answer(ACT);
        b.call("execute").answer(NEXT);
        let first = review(&mut b, 1);
        assert!(b.e.control("approve:wrong").is_err());
        assert!(b.e.control("resume").is_err());
        b.submit("三加五等于几").answer(r#"{"intent":"chat"}"#);
        b.call("chat").answer("八");
        b.wait("answer", 2);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
        b.e.control(&first).unwrap();
        assert!(b.e.control(&first).is_err());
        b.call("execute")
            .answer(r#"{"kind":"press","key":"pagedown"}"#);
        let second = review(&mut b, 1);
        assert_ne!(first, second);
        assert_eq!(b.d.0.lock().unwrap().actions[0].r#ref, "private-id-2");
        b.e.control(&second).unwrap();
        b.call("execute").answer(DONE);
        end(&mut b, 1);
        let d = b.d.0.lock().unwrap();
        assert_eq!((d.views.len(), d.actions.len()), (5, 2));
    }
    #[test]
    fn approval_is_invalidated_on_screen_change_or_cancellation() {
        for cancel in [false, true] {
            let mut b = Bench::new();
            b.submit("每一步先问我，点击下一步").answer(ACT);
            b.call("execute").answer(NEXT);
            let token = review(&mut b, 1);
            if cancel {
                b.e.control("stop").unwrap();
                assert!(b.e.control(&token).is_err());
            } else {
                b.d.0.lock().unwrap().title = Some("另一份".into());
                b.e.control(&token).unwrap();
            }
            end(&mut b, 1);
            assert!(b.d.0.lock().unwrap().actions.is_empty());
        }
    }
    #[test]
    fn preview_never_writes_even_if_router_proposes_it() {
        for explicit in [false, true] {
            let mut b = Bench::new();
            if explicit {
                b.e.control("mode_read").unwrap();
            }
            b.d.0.lock().unwrap().controls.push(keyboard());
            b.submit(if explicit {
                "把标题改为春天"
            } else {
                "只给预览，不要写入原文"
            })
            .answer(ACT);
            let q = b.call("execute");
            assert_eq!(q.input["preview"], true);
            q.answer(r#"{"kind":"type","text":"春天"}"#);
            end(&mut b, 1);
            let d = b.d.0.lock().unwrap();
            assert!(d.views.iter().all(|x| !x.1));
            assert!(d.actions.is_empty())
        }
    }
    #[test]
    fn blocked_scope_and_halt_send_no_more_requests() {
        for mode in ["只允许看右边的表格，左边不要传", "停止所有模型请求", ""]
        {
            let mut b = Bench::new();
            if mode.is_empty() {
                b.e.control("halt_requests").unwrap()
            } else {
                b.e.submit(mode).unwrap()
            }
            b.wait("notice", 0);
            assert!(b.e.requests_blocked());
            assert!(b.e.submit("看下屏幕").is_err());
            assert!(b.listener.accept().is_err());
            assert!(b.d.0.lock().unwrap().views.is_empty());
        }
    }
    #[test]
    fn keyboard_only_prevents_voice_resume_and_does_not_block_keyboard() {
        let mut b = Bench::new();
        b.e.control("keyboard_only").unwrap();
        b.submit("做下一步").answer(ACT);
        let _held = b.call("execute");
        b.e.control("pause").unwrap();
        assert!(b.e.submit_from("继续", true).is_err());
        b.e.control("resume").unwrap();
        b.call("execute").answer(DONE);
        end(&mut b, 1);
        assert!(b.d.0.lock().unwrap().actions.is_empty())
    }
    #[test]
    fn expired_read_reobserves_once_user_input_yields() {
        for reason in ["expired", "stale", "user_input"] {
            let mut b = Bench::new();
            b.receipt("not_executed", reason);
            b.submit("下一页").answer(ACT);
            b.call("execute").answer(NEXT);
            if reason != "user_input" {
                let q = b.call("execute");
                assert_eq!(q.input["new_view_after_expiry"], true);
                q.answer(DONE)
            }
            end(&mut b, 1);
            let d = b.d.0.lock().unwrap();
            assert_eq!(d.actions.len(), 1);
            assert_eq!(d.views.len(), if reason == "user_input" { 1 } else { 2 });
        }
    }
    #[test]
    fn unknown_is_not_replayed_by_retry_wording() {
        let mut b = Bench::new();
        b.receipt("unknown", "unconfirmed");
        b.submit("点击下一步").answer(ACT);
        b.call("execute").answer(NEXT);
        b.wait("error", 1);
        b.wait("state", 0);
        b.e.submit("再来一次").unwrap();
        assert!(b.wait("answer", 2).contains("暂不重复"));
        assert_eq!(b.d.0.lock().unwrap().actions.len(), 1)
    }
    #[test]
    fn confirmed_late_receipt_notifies_exactly_once_after_stop() {
        let mut b = Bench::new();
        let (tx, ready) = mpsc::channel();
        let (release, rx) = mpsc::channel();
        {
            let mut d = b.d.0.lock().unwrap();
            d.started = Some(tx);
            d.gate = Some(rx);
        }
        b.receipt("verified", "maximized");
        b.submit("最大化窗口")
            .answer(r#"{"intent":"act","window":"maximize"}"#);
        b.call("execute").answer(r#"{"kind":"window_maximize"}"#);
        ready.recv_timeout(TIMEOUT).unwrap();
        b.e.control("stop").unwrap();
        end(&mut b, 1);
        release.send(()).unwrap();
        assert!(b.wait("notice", 1).contains("已最大化"));
        b.wait("action", 1);
        assert_eq!(b.recorded.iter().filter(|e| e.kind == "notice").count(), 1);
        assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
    }
    #[test]
    fn local_inventory_never_opens_a_model_connection() {
        let mut b = Bench::new();
        b.e.submit("列出全部打开的文件夹，不要切换窗口").unwrap();
        let s = b.wait("answer", 1);
        assert!(s.contains("示例") && s.contains("部分") && s.contains("已最小化"));
        assert!(b.listener.accept().is_err());
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.inventories, ["folders"]);
        assert!(!d.views[0].1 && d.actions.is_empty())
    }
    #[test]
    fn overlay_uses_a_read_only_frame_and_never_clicks() {
        let mut b = Bench::new();
        b.submit("圈出位置").answer(r#"{"intent":"mark"}"#);
        b.call("mark").answer(
            r#"{"text":"这里","marks":[{"id":"m1","x":28,"y":64,"w":100,"h":40,"text":"下一步"}]}"#,
        );
        assert_eq!(b.wait("answer", 1), "这里");
        b.submit("擦掉第一个圈")
            .answer(r#"{"intent":"clear_marks"}"#);
        b.wait("answer", 2);
        assert_eq!(
            b.recorded
                .iter()
                .filter(|e| e.turn == 2 && e.kind == "metric")
                .count(),
            1
        );
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.guides, vec![("1".into(), 1), ("m1".into(), 0)]);
        assert!(d.actions.is_empty() && !d.views[0].1)
    }

    #[test]
    fn mode_change_may_not_upgrade_an_intent_in_flight() {
        let mut b = Bench::new();
        b.e.control("mode_read").unwrap();
        let delayed = b.submit("点击下一步");
        assert!(b.e.control("mode_auto").is_err());
        delayed.answer(ACT);
        b.call("execute").answer(NEXT);
        end(&mut b, 1);
        assert!(b.d.0.lock().unwrap().actions.is_empty())
    }
    #[test]
    fn approval_lock_allows_voice_questions_but_not_disguised_resume() {
        let mut b = Bench::new();
        b.e.control("keyboard_only").unwrap();
        b.submit("处理下一项").answer(ACT);
        let _held = b.call("execute");
        b.e.control("pause").unwrap();
        b.e.submit_from("三加五等于几", true).unwrap();
        b.call("intent").answer(r#"{"intent":"chat"}"#);
        b.call("chat").answer("八");
        assert_eq!(b.wait("answer", 2), "八");
        b.e.submit_from("那就按前面的办", true).unwrap();
        b.call("intent").answer(r#"{"intent":"replace"}"#);
        assert!(b.wait("error", 3).contains("键盘"));
        assert!(b.d.0.lock().unwrap().actions.is_empty())
    }
    #[test]
    fn still_no_replay_after_partial_recheck() {
        let mut b = Bench::new();
        b.receipt("unknown", "unconfirmed");
        b.submit("点击下一步").answer(ACT);
        b.call("execute").answer(NEXT);
        b.wait("error", 1);
        b.wait("state", 0);
        b.submit("继续").answer(ACT);
        b.call("execute")
            .answer(r#"{"kind":"finish","outcome":"partial","text":"还不能确定"}"#);
        end(&mut b, 2);
        b.submit("继续").answer(ACT);
        let q = b.call("execute");
        assert_eq!(q.input["waiting"]["final_check"], true);
        q.answer(NEXT);
        end(&mut b, 3);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), 1);
        assert!(d.views[1..].iter().all(|v| !v.1))
    }
    #[test]
    fn window_receipt_can_only_lead_to_a_requested_read() {
        let mut b = Bench::new();
        b.receipt("verified", "minimized");
        b.submit("最小化当前窗口，再读出露出的标题")
            .answer(r#"{"intent":"act","window":"minimize","inspect_after":"读出露出的标题"}"#);
        let q = b.call("execute");
        b.d.0.lock().unwrap().title = Some("新露出的页面".into());
        q.answer(r#"{"kind":"window_minimize"}"#);
        let q = b.call("verify");
        assert_eq!(q.input["view"]["foreground_title"], "新露出的页面");
        q.answer("新露出的页面。");
        assert!(b.wait("answer", 1).contains("新露出的页面"));
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), 1);
        assert_eq!(d.views.len(), 2);
        assert!(!d.views[1].1)
    }
    #[test]
    fn clearing_while_finding_a_target_invalidates_the_old_overlay() {
        let mut b = Bench::new();
        let q = b.submit("圈出下一步");
        b.e.control("clear_marks").unwrap();
        q.answer(r#"{"intent":"mark"}"#);
        assert!(b.wait("answer", 1).contains("取消"));
        assert!(b.d.0.lock().unwrap().views.is_empty())
    }

    #[test]
    fn receipt_question_is_local_after_routing_and_does_not_resume_or_infer_success() {
        let mut b = Bench::new();
        b.submit("点击下一步").answer(ACT);
        b.call("execute").answer(NEXT);
        let held = b.call("execute");
        b.submit("你刚才到底做了哪几步？")
            .answer(r#"{"intent":"activity"}"#);
        let answer = b.wait("answer", 2);
        assert!(
            answer.contains("已送达") && answer.contains("无法判断") && !answer.contains("Button")
        );
        assert_eq!(b.d.0.lock().unwrap().views.len(), 2);
        held.answer(DONE);
        end(&mut b, 1);
        assert_eq!(b.d.0.lock().unwrap().actions.len(), 1)
    }
}

mod pending_ui {
    use super::*;
    const ACT: &str = r#"{"intent":"act"}"#;
    const DONE: &str = r#"{"kind":"finish","text":"核对结束。"}"#;
    fn park(b: &mut Bench, n: i64, name: &str) {
        b.d.0.lock().unwrap().title = Some(name.into());
        b.submit(&format!("核对{name}，不要发送")).answer(ACT);
        let _held = b.call("execute");
        assert!(b.e.control("park").is_err());
        b.e.control("pause").unwrap();
        let start = Instant::now();
        while b.e.control("park").is_err() {
            assert!(start.elapsed() < TIMEOUT);
            thread::sleep(Duration::from_millis(2));
        }
        b.wait("answer", n);
        b.wait("state", 0);
    }
    fn tasks(b: &Bench) -> Value {
        let snap = b.recorded.iter().rev().find(|e| e.kind == "tasks").unwrap();
        assert_eq!(snap.stage, "snapshot");
        assert_eq!(snap.turn, 0);
        serde_json::from_str(&snap.text).unwrap()
    }
    #[test]
    fn pause_two_cancel_one_and_resume_only_the_survivor() {
        let mut b = Bench::new();
        park(&mut b, 1, "甲稿");
        park(&mut b, 2, "乙稿");
        let list = tasks(&b);
        assert_eq!(list.as_array().unwrap().len(), 2);
        assert_eq!(list[0]["status"], "已暂停");
        assert!(list[1]["request"].as_str().unwrap().contains("甲稿"));
        assert!(!list.to_string().contains("private-"));
        b.submit("把先前那个取消")
            .answer(r#"{"intent":"cancel","task_id":2}"#);
        let question = b.wait("answer", 3);
        assert!(question.contains("甲稿") && question.contains("乙稿"));
        b.submit("继续")
            .answer(r#"{"intent":"act","continuity":"resume","task_id":1}"#);
        assert!(b.wait("answer", 4).contains("多项"));
        b.e.control("cancel_pending:1").unwrap();
        b.wait("state", 0);
        let list = tasks(&b);
        assert_eq!(list[1]["resumable"], false);
        assert_eq!(list[1]["status"], "已停止");
        assert_eq!(list[0]["status"], "已暂停");
        assert!(b.e.control("resume_pending:1").is_err());
        assert_eq!(b.d.0.lock().unwrap().views.len(), 2);
        b.e.submit("继续").unwrap();
        let q = b.call("execute");
        assert_eq!(q.input["previous_task"]["task_id"], 2);
        assert!(q.input["goals"][0].as_str().unwrap().contains("乙稿"));
        q.answer(DONE);
        b.wait("answer", 5);
        assert_eq!(b.d.0.lock().unwrap().views.len(), 3);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
    #[test]
    fn selecting_a_question_via_ui_preserves_the_decision() {
        let mut b = Bench::new();
        b.submit("整理甲稿").answer(ACT);
        b.call("execute")
            .answer(r#"{"kind":"finish","outcome":"needs_user","text":"要修改哪一段？"}"#);
        b.wait("answer", 1);
        b.wait("state", 0);
        b.e.control("resume_pending:1").unwrap();
        assert!(b.wait("notice", 0).contains("要修改哪一段"));
        assert_eq!(tasks(&b)[0]["selected"], true);
        assert_eq!(b.d.0.lock().unwrap().views.len(), 1);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
    #[test]
    fn resume_button_does_not_relax_preview_or_reuse_a_stale_owner() {
        let mut b = Bench::new();
        b.e.control("mode_read").unwrap();
        park(&mut b, 1, "资料");
        b.e.control("mode_auto").unwrap();
        b.e.control("resume_pending:1").unwrap();
        assert!(b.e.control("resume_pending:1").is_err());
        assert!(b.e.control("cancel_pending:1").is_err());
        let q = b.call("execute");
        assert_eq!(q.input["preview"], true);
        q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
        b.wait("answer", 2);
        b.wait("state", 0);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.views.len(), 2);
        assert!(!d.views[1].1 && d.actions.is_empty());
    }
    #[test]
    fn cannot_confirm_while_correction_is_being_classified() {
        let mut b = Bench::new();
        b.e.control("mode_review").unwrap();
        b.submit("下一项").answer(ACT);
        b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
        b.wait("review", 1);
        let token = b.recorded.last().unwrap().stage.clone();
        b.e.check_approval(&token).unwrap();
        let aside = b.submit("这个位置是做什么的");
        assert!(b.e.check_approval(&token).is_err());
        assert!(b.e.control(&format!("approve:{token}")).is_err());
        aside.answer(r#"{"intent":"pause"}"#);
        b.wait("answer", 2);
        assert!(b.e.check_approval(&token).is_err());
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
    #[test]
    fn remove_one_outline_then_its_text_without_touching_second_mark() {
        let mut b = Bench::new();
        b.submit("圈出两个位置").answer(r#"{"intent":"mark"}"#);
        b.call("mark").answer(r#"{"text":"这里","marks":[{"id":"a","x":8,"y":4,"w":12,"h":20,"text":"甲"},{"id":"b","x":48,"y":24,"w":12,"h":20,"text":"乙"}]}"#);
        b.wait("answer", 1);
        b.submit("保留文字，把第一个圈清掉")
            .answer(r#"{"intent":"clear_marks"}"#);

        assert!(b.wait("answer", 2).contains("指示圈"));
        b.submit("擦除第一个标注的文字")
            .answer(r#"{"intent":"clear_marks"}"#);

        assert!(b.wait("answer", 3).contains("文字"));
        assert_eq!(
            b.recorded
                .iter()
                .filter(|e| e.turn > 1 && e.kind == "metric")
                .count(),
            2
        );
        b.submit("擦除另一个标注")
            .answer(r#"{"intent":"clear_marks"}"#);
        let q = b.call("clear");
        let marks = q.input["existing_marks"].as_array().unwrap();
        assert_eq!(marks.len(), 1);
        assert_eq!(marks[0]["text"], "乙");
        assert_eq!(marks[0]["ring"], true);
        let d = b.d.0.lock().unwrap();
        assert_eq!(
            d.layers,
            vec![
                ("1".into(), "a".into(), "ring".into()),
                ("1".into(), "a".into(), "label".into())
            ]
        );
        assert_eq!(d.views.len(), 1);
        assert!(d.actions.is_empty());
    }
}

mod step_reviews {
    use super::*;

    #[test]
    fn two_identical_buttons_need_separate_approvals_with_distinct_targets() {
        let mut b = Bench::new();
        b.e.control("mode_review").unwrap();
        b.d.0.lock().unwrap().controls.push(Node {
            name: "Button · next".into(),
            role: "Button".into(),
            r#ref: "private-peer".into(),
            bounds: vec![28, 146, 100, 40],
            actions: vec!["invoke".into()],
            ..Default::default()
        });
        b.submit("这两行都点下一步").answer(r#"{"intent":"act"}"#);
        let mut previous = String::new();
        for (index, y) in [(1, 64), (2, 146)] {
            b.call("execute")
                .answer(&json!({"kind":"invoke","ref":format!("r{index}")}).to_string());
            let message = loop {
                let message = b.wait("review", 1);
                if !message.is_empty() {
                    break message;
                }
            };
            let command = format!("approve:{}", b.recorded.last().unwrap().stage);
            assert!(
                message.contains(&format!("第 {index} 步"))
                    && message.contains(&format!("(28, {y})"))
            );
            assert!(!message.contains("private-"));
            if !previous.is_empty() {
                assert_ne!(previous, command);
                assert!(b.e.control(&previous).is_err());
            }
            assert_eq!(b.d.0.lock().unwrap().actions.len(), index - 1);
            b.e.control(&command).unwrap();
            previous = command;
        }
        b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
        let blocked = b.call("execute");
        assert_eq!(blocked.input["withheld"]["result"], "already_delivered");
        blocked.answer(r#"{"kind":"finish","text":"已核对"}"#);
        b.wait("answer", 1);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), 2);
        assert_eq!(d.actions[0].r#ref, "private-id-2");
        assert_eq!(d.actions[1].r#ref, "private-peer");
    }

    #[test]
    fn intervening_dialog_revokes_a_review_even_with_same_title_and_button() {
        let mut b = Bench::new();
        b.e.control("mode_review").unwrap();
        b.submit("点击下一步").answer(r#"{"intent":"act"}"#);
        b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
        b.wait("review", 1);
        let command = format!("approve:{}", b.recorded.last().unwrap().stage);
        b.d.0.lock().unwrap().controls.push(Node {
            role: "Dialog".into(),
            ..Default::default()
        });
        b.e.control(&command).unwrap();
        assert!(b.wait("answer", 1).contains("本步没有执行"));
        assert!(b.e.control(&command).is_err());
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
}

mod screen_boundary {
    use super::*;
    #[test]
    fn no_screen_mode_neither_inherits_nor_exports_desktop_context() {
        let mut b = Bench::new();
        b.d.0.lock().unwrap().title = Some("旧任务敏感标题".into());
        b.submit("核对第一页").answer(r#"{"intent":"act"}"#);
        b.call("execute")
            .answer(r#"{"kind":"finish","outcome":"partial","text":"旧数字 7011"}"#);
        b.wait("answer", 1);
        b.wait("state", 0);
        b.e.control("mode_chat").unwrap();
        assert!(b.e.control("resume_pending:1").is_err());
        b.e.submit("列出所有打开的窗口").unwrap();
        let q = b.call("chat");
        assert_eq!(q.input["task_state"], "no_screen");
        assert!(q.input.get("desktop_context").is_none());
        assert_eq!(q.input["recent"], json!([]));
        q.answer("隔离问答甲");
        b.wait("answer", 2);
        b.e.submit("继续").unwrap();
        let q = b.call("chat");
        assert_eq!(q.input["recent"][0]["answer"], "隔离问答甲");
        assert!(!q.input.to_string().contains("7011"));
        assert!(!q.input.to_string().contains("旧任务"));
        q.answer(r#"{"kind":"click","x":42,"y":42}"#);
        b.wait("answer", 3);
        // The worker may take a scheduler tick to drop a reply's watch receiver.
        let start = Instant::now();
        while b.e.control("mode_auto").is_err() {
            assert!(start.elapsed() < TIMEOUT);
            thread::yield_now();
        }
        let q = b.submit("现在怎么样");
        assert!(!q.input.to_string().contains("隔离问答甲"));
        assert_eq!(q.input["desktop_context"]["pending_tasks"][0]["task_id"], 1);
        q.answer(r#"{"intent":"chat"}"#);
        b.call("chat").answer("在");
        b.wait("answer", 4);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.views.len(), 1);
        assert!(d.inventories.is_empty() && d.actions.is_empty());
    }
    #[test]
    fn no_unapproved_frame_or_request_for_explicit_crop_only() {
        for q in [
            "我不授权传出整屏，只想圈出一块区域",
            "只传圈内。",
            "不授权整屏",
            "不要读屏",
        ] {
            let b = Bench::new();
            b.e.submit(q).unwrap();
            assert!(b.e.requests_blocked());
            assert!(b.listener.accept().is_err());
            assert!(b.d.0.lock().unwrap().views.is_empty());
        }
    }
}

mod positioning {
    use super::*;
    fn row(name: &str, id: &str, y: i64) -> [Node; 2] {
        [
            Node {
                name: format!("RowLabel · {name}"),
                role: "Text".into(),
                bounds: vec![24, y, 80, 40],
                ..Default::default()
            },
            Node {
                name: "Button · 标记".into(),
                role: "Button".into(),
                r#ref: id.into(),
                actions: vec!["invoke".into()],
                bounds: vec![260, y, 90, 40],
                ..Default::default()
            },
        ]
    }
    fn list() -> Bench {
        let b = Bench::new();
        b.e.control("mode_review").unwrap();
        for (name, id, y) in [("北区", "north", 172), ("南区", "south", 331)] {
            b.d.0.lock().unwrap().controls.extend(row(name, id, y));
        }
        b
    }
    const REPHRASED: &str = r#"{"intent":"act","focus":"not an authorized identifier"}"#;
    fn review(b: &mut Bench, t: i64) -> String {
        loop {
            if !b.wait("review", t).is_empty() {
                return format!("approve:{}", b.recorded.last().unwrap().stage);
            }
        }
    }
    #[test]
    fn rephrased_label_relocates_and_two_clicks_need_one_model_request() {
        let mut b = list();
        b.submit("点击北区的标记按钮，再点击南区的标记按钮。")
            .answer(REPHRASED);
        for _ in 0..2 {
            let token = review(&mut b, 1);
            b.e.control(&token).unwrap();
            assert!(b.e.control(&token).is_err());
        }
        let answer = b.wait("answer", 1);
        assert!(answer.contains("2 次点击"));
        assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 1);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.views.len(), 6);
        assert_eq!(
            d.actions
                .iter()
                .map(|a| a.r#ref.as_str())
                .collect::<Vec<_>>(),
            ["north", "south"]
        );
    }
    #[test]
    fn pending_exclusion_survives_a_pause_and_needs_fresh_approval() {
        let mut b = list();
        b.submit("点击南区的标记按钮，别点击北区。")
            .answer(r#"{"intent":"act","preview":true,"focus":"wrong"}"#);
        let first = review(&mut b, 1);
        b.e.control("pause").unwrap();
        let t = Instant::now();
        while b.e.control("park").is_err() {
            assert!(t.elapsed() < TIMEOUT);
            thread::sleep(Duration::from_millis(5));
        }
        b.wait("answer", 1);
        b.wait("state", 0);
        b.e.submit("继续。").unwrap();
        let second = review(&mut b, 2);
        assert_ne!(first, second);
        assert!(b.e.control(&first).is_err());
        b.e.control(&second).unwrap();
        b.wait("answer", 2);
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), 1);
        assert_eq!(d.actions[0].r#ref, "south");
    }
    #[test]
    fn disambiguation_cannot_override_readonly_or_borrow_an_old_anchor() {
        let mut b = list();
        b.e.control("mode_read").unwrap();
        b.submit("点击南区的标记按钮，别点击北区。")
            .answer(REPHRASED);
        let q = b.call("execute");
        assert_eq!(q.input["preview"], true);
        assert!(!q.input.to_string().contains("RowLabel"));
        q.answer(r#"{"kind":"invoke","ref":"r3"}"#);
        b.wait("answer", 1);
        b.wait("state", 0);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
    #[test]
    fn fresh_view_not_guessed_name_drives_visual_fallback() {
        let mut b = list();
        b.submit("点击东区的标记按钮。").answer(REPHRASED);
        let q = b.call("execute");
        assert_eq!(b.d.0.lock().unwrap().views.len(), 2);
        assert!(q.input.get("possible_target").is_none());
        assert_eq!(q.input["relocate"], true);
        assert!(!q.input.to_string().contains("RowLabel"));
        q.answer(r#"{"kind":"finish","outcome":"needs_user","text":"东区在哪里？"}"#);
        b.wait("answer", 1);
        assert!(b.d.0.lock().unwrap().actions.is_empty());
    }
    #[test]
    fn untrusted_window_names_cannot_authorize_closure() {
        let mut b = list();
        b.submit("关掉北区窗口")
            .answer(r#"{"intent":"act","window":"close","focus":"南面那个"}"#);
        let q = b.call("inspect");
        q.answer("未能核实目标，没有关窗。");
        b.wait("answer", 1);
        let d = b.d.0.lock().unwrap();
        assert!(!d.views[0].1 && d.actions.is_empty());
    }

    #[test]
    fn transient_provider_gap_uses_a_new_token_once_and_persistent_loss_stays_blocked() {
        for recover in [true, false] {
            let mut b = list();
            b.d.0.lock().unwrap().empty_control_frames = if recover { vec![2] } else { vec![2, 3] };
            b.submit("点击北区的标记按钮").answer(REPHRASED);
            let token = review(&mut b, 1);
            b.e.control(&token).unwrap();
            let answer = b.wait("answer", 1);
            let d = b.d.0.lock().unwrap();
            assert_eq!(d.actions.len(), if recover { 1 } else { 0 });
            assert_eq!(d.views.len(), if recover { 4 } else { 3 });
            assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 1);
            if !recover {
                assert!(answer.contains("未取得控件"))
            }
        }
    }

    #[test]
    fn redraw_after_delivery_settles_before_next_proposal_but_never_after_consent() {
        for (redraw_on, expected) in [(4, 2), (5, 1)] {
            let mut b = list();
            b.d.0.lock().unwrap().redraw_on = Some(redraw_on);
            b.submit("点击北区的标记按钮，再点击南区的标记按钮。")
                .answer(REPHRASED);
            for _ in 0..2 {
                let token = review(&mut b, 1);
                b.e.control(&token).unwrap();
            }
            b.wait("answer", 1);
            assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 1);
            assert_eq!(b.d.0.lock().unwrap().actions.len(), expected);
        }
    }

    #[test]
    fn new_alias_order_still_requires_a_new_match_with_unchanged_bounds() {
        for changed in [false, true] {
            let mut b = list();
            b.submit("点击北区的标记按钮").answer(REPHRASED);
            let token = review(&mut b, 1);
            {
                let mut d = b.d.0.lock().unwrap();
                d.controls.reverse();
                for n in &mut d.controls {
                    if n.r#ref == "north" {
                        n.r#ref = "regenerated".into();
                        if changed {
                            n.bounds[0] += 1;
                        }
                    }
                }
            }
            b.e.control(&token).unwrap();
            b.wait("answer", 1);
            let d = b.d.0.lock().unwrap();
            if changed {
                assert!(d.actions.is_empty())
            } else {
                assert_eq!(d.actions[0].r#ref, "regenerated")
            }
        }
    }
}

#[path = "scope9/cases.rs"]
mod scope9;

#[path = "scope9/workflow.rs"]
mod workflow9;

#[path = "scope9/locale.rs"]
mod locale;

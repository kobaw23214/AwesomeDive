use crate::{
    INVALID, Result,
    badge::{self, Indicator},
    check::Check,
    config::{self, Local, Prefs},
    download, os,
    pipe::{DISCONNECTED, NoDesktop, Worker},
    speech::{self, Speech},
    transcript::Transcript,
    voice_config::VoiceConfig,
};
use awesome_engine::{Desktop, Engine, Event};
use serde_json::{Value, json};
use std::{
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicI32, Ordering},
    },
    time::Duration,
};
use tauri::{Emitter, WebviewWindow};

struct Session {
    engine: Engine,
    worker: Option<Arc<Worker>>,
    enabled: Arc<AtomicBool>,
    state: Value,
    check: Option<Arc<Check>>,
    submitted: usize,
    indicator: Indicator,
    fold_after_permission: bool,
}
impl Drop for Session {
    fn drop(&mut self) {
        self.enabled.store(false, Ordering::Release);
        self.engine.close();
        if let Some(w) = &self.worker {
            w.shutdown()
        }
        if let Some(c) = &self.check {
            c.end()
        }
    }
}
pub struct Host {
    path: PathBuf,
    pub prefs: Prefs,
    pub quitting: bool,
    native: Option<Arc<Worker>>,
    local: Option<Session>,
    speaker: speech::Shared,
    speech_configured: bool,
    download: Arc<AtomicI32>,
    dark: Option<bool>,
    handoff: &'static str,
    pub tip: String,
    pub diagnostic: bool,
}
pub type Shared = Arc<Mutex<Host>>;
fn foreground(w: &WebviewWindow) -> bool {
    w.hwnd().is_ok_and(|v| os::foreground(v.0 as isize))
}
fn require_focus(w: &WebviewWindow) -> Result<()> {
    if foreground(w) {
        Ok(())
    } else {
        Err("请在 AwesomeDive 前台窗口中操作。".into())
    }
}
fn emit(w: &WebviewWindow, e: Event) {
    let _ = w.emit("local:dive", e);
}
impl Host {
    pub fn new(diagnostic: bool) -> Result<Self> {
        let path = os::data_dir()?;
        Ok(Self {
            prefs: Prefs::read(&path),
            path,
            native: None,
            local: None,
            speaker: Default::default(),
            speech_configured: false,
            download: Arc::new(AtomicI32::new(-1)),
            dark: None,
            handoff: "",
            quitting: false,
            tip: String::new(),
            diagnostic,
        })
    }
    pub fn exit(&mut self, w: &WebviewWindow) {
        self.quitting = true;
        self.end(w, "");
        self.native = None;
    }
    pub fn stop(&mut self, w: &WebviewWindow) {
        self.end(w, "");
        if self.native.is_some() {
            let _ = self.remote("stop", json!({}));
        }
    }
    pub fn end(&mut self, w: &WebviewWindow, why: &str) {
        self.speaker.lock().unwrap().stop();
        let _ = w.emit("local:speech", json!({"warm":"idle"}));
        if self.local.take().is_some() {
            emit(
                w,
                Event {
                    kind: "ended".into(),
                    text: why.into(),
                    ..Default::default()
                },
            );
        }
    }
    pub fn refresh(&mut self, w: &WebviewWindow) -> String {
        if self
            .local
            .as_ref()
            .and_then(|s| s.worker.as_ref())
            .is_some_and(|w| !w.alive())
        {
            self.end(w, "")
        }
        if self.local.is_some() {
            return self
                .prefs
                .language
                .pick(
                    "AwesomeDive · 本机会话 · Ctrl+Alt+F10 急停",
                    "AwesomeDive · Local session · Ctrl+Alt+F10 to stop",
                )
                .into();
        }
        if self.native.is_some() {
            let _ = self.remote("status", json!({}));
        }
        self.tip.clone()
    }
    fn native(&mut self) -> Result<Arc<Worker>> {
        if let Some(p) = &self.native {
            return Ok(p.clone());
        }
        let w = Worker::open(false, self.prefs.language, crate::pipe::no_panel)?;
        w.request(json!({"cmd":"limits","control":self.prefs.control,"visual":self.prefs.visual}))?;
        if let Some(d) = self.dark {
            w.request(json!({"cmd":"appearance","dark":d}))?;
        }
        self.native = Some(w.clone());
        Ok(w)
    }
    pub fn diagnose(&mut self, rendered: bool) -> Result<()> {
        let snap = self.remote("status", json!({}))?;
        let safety = config::validate_command("approve", &json!({})).is_err()
            && snap["control"] == self.prefs.control
            && snap["visual"] == self.prefs.visual;
        // Verify the real native badge only in interactive UI diagnostics.
        // No Engine, observe/act, model key, audio device or Pogo connection.
        let (badge, conversation) =
            if rendered && snap["interactive"] == true && snap["hotkey"] == true {
                self.native = None;
                let worker = Worker::open(true, self.prefs.language, crate::pipe::no_panel)?;
                worker.request(json!({"cmd":"start","model":"ui-check"}))?;
                let ack = worker.request(Indicator::default().message(true, false))?;
                let result = badge::check_dialogue(&worker)?;
                let _ = worker.request(json!({"cmd":"stop"}));
                (ack["gesture"].is_string(), result)
            } else {
                (false, Value::Null)
            };
        let bytes = serde_json::to_vec(&json!({
            "version":env!("CARGO_PKG_VERSION"), "rendered":rendered, "worker":true, "safety":safety,
            "hotkey":snap["hotkey"], "interactive":snap["interactive"], "badge":badge, "overlay":conversation
        })).unwrap();
        config::write_file(&self.path.join("diagnostic.json"), &bytes)?;
        if safety { Ok(()) } else { Err(INVALID.into()) }
    }
    pub fn installer_pair(shared: Shared, w: WebviewWindow) {
        let args: Vec<_> = std::env::args().collect();
        if args.len() != 4 {
            return;
        }
        std::thread::spawn(move || {
            let payload = json!({"server":args[2],"pin":args[3],"name":std::env::var("COMPUTERNAME").unwrap_or_else(|_|"Windows PC".into())});
            for i in 0..60 {
                std::thread::sleep(Duration::from_millis(250));
                let mut state = shared.lock().unwrap();
                let Ok(mut snapshot) = state.remote("status", json!({})) else {
                    return;
                };
                if i == 0 {
                    if snapshot["phase"] != "idle"
                        || snapshot["paired"] != false
                        || snapshot["interactive"] != true
                    {
                        return;
                    }
                    let Ok(v) = state.command(&w, "pair", payload.clone()) else {
                        return;
                    };
                    snapshot = v;
                }
                if snapshot["phase"] != "pairing" {
                    return;
                }
                if snapshot["server"] == payload["server"]
                    && snapshot["code"].as_str().is_some_and(|v| !v.is_empty())
                    && snapshot["fingerprint"]
                        .as_str()
                        .is_some_and(|s| s.len() == 64 && s.bytes().all(|x| x.is_ascii_hexdigit()))
                {
                    println!(
                        "{}",
                        json!({"code":snapshot["code"],"fingerprint":snapshot["fingerprint"]})
                    );
                    return;
                }
            }
        });
    }
    fn remote(&mut self, cmd: &str, mut args: Value) -> Result<Value> {
        if self.quitting {
            return Err(DISCONNECTED.into());
        }
        let mut state = if let Some(local) = &self.local {
            if !matches!(cmd, "status" | "appearance") {
                return Err("请先退出本机会话。".into());
            }
            local.state.clone()
        } else {
            let worker = self.native()?;
            args["cmd"] = json!(cmd);
            match worker.request(args) {
                Ok(s) => s,
                Err(e) => {
                    if !worker.alive() || e == DISCONNECTED {
                        self.native = None;
                        self.handoff = "";
                        self.tip = self
                            .prefs
                            .language
                            .pick("AwesomeDive · 未连接", "AwesomeDive · Disconnected")
                            .into()
                    }
                    return Err(self.prefs.language.component_error(e));
                }
            }
        };
        let phase = state["phase"].as_str().unwrap_or("idle");
        if matches!(phase, "idle" | "pairing" | "error" | "stopping")
            || state["foreground_access"] != true
            || state["control"] != true
        {
            self.handoff = "";
        }
        self.tip = self.prefs.language.tooltip(phase);
        state["foreground_handoff"] = json!(self.handoff);
        state["computer"] =
            json!(std::env::var("COMPUTERNAME").unwrap_or_else(|_| "Windows PC".into()));
        state["version"] = json!(env!("CARGO_PKG_VERSION"));
        state["startup"] = json!(os::startup(None).unwrap_or(false));
        state["tray"] = json!(self.prefs.tray);
        Ok(state)
    }
    fn command(&mut self, w: &WebviewWindow, cmd: &str, args: Value) -> Result<Value> {
        config::validate_command(cmd, &args)?;
        if self.diagnostic {
            return Err(INVALID.into());
        }
        match cmd {
            "stop" => {
                self.stop(w);
                self.remote("status", json!({}))
            }
            "hide" | "quit" => {
                self.end(w, "");
                let v = self
                    .remote("status", json!({}))
                    .unwrap_or_else(|_| json!({"phase":"idle"}));
                let _ = w.hide();
                if cmd == "quit" {
                    self.exit(w);
                    use tauri::Manager;
                    w.app_handle().exit(0);
                }
                Ok(v)
            }
            "settings" => {
                require_focus(w)?;
                let old = os::startup(None).unwrap_or(false);
                os::startup(args["startup"].as_bool())?;
                let next = Prefs {
                    tray: args["tray"] == true,
                    ..self.prefs
                };
                if let Err(e) = next.save(&self.path) {
                    let _ = os::startup(Some(old));
                    return Err(e);
                }
                self.prefs = next;
                self.remote("status", json!({}))
            }
            "connect_overview" => {
                require_focus(w)?;
                if self.local.is_some() || self.native.is_none() {
                    return Err(INVALID.into());
                }
                let mut s = self.remote("status", json!({}))?;
                if s["paired"] != true
                    || s["interactive"] != true
                    || !matches!(s["phase"].as_str(), Some("idle" | "error"))
                    || s["device"].as_str().unwrap_or("").is_empty()
                {
                    return Err("请先解锁电脑并完成配对。".into());
                }
                if s["control"] != true || s["visual"] != true {
                    s = self.remote("limits", json!({"control":true,"visual":true}))?;
                }
                if s["control"] != true || s["visual"] != true {
                    return Err(INVALID.into());
                }
                require_focus(w)?;
                self.handoff = "";
                self.speaker.lock().unwrap().stop();
                let _ = w.emit("local:speech", json!({"warm":"idle"}));
                let mut next = self.remote(cmd, args)?;
                if ![
                    "desktop_overview",
                    "desktop_fusion",
                    "foreground_access",
                    "interactive",
                    "visual",
                    "control",
                ]
                .iter()
                .all(|k| next[*k] == true)
                    || !matches!(
                        next["phase"].as_str(),
                        Some("connecting" | "online" | "reconnecting")
                    )
                {
                    self.native = None;
                    return Err("未能开启桌面访问，连接已停止。".into());
                }
                self.handoff =
                    if foreground(w) && self.native.as_ref().is_some_and(|p| os::allow(p.pid())) {
                        "granted"
                    } else {
                        "denied"
                    };
                next["foreground_handoff"] = json!(self.handoff);
                if self.handoff == "granted" {
                    let _ = w.hide();
                }
                Ok(next)
            }
            _ => {
                require_focus(w)?;
                self.remote(cmd, args)
            }
        }
    }
    pub fn indicator(&self) -> Option<(bool, Indicator)> {
        let session = self.local.as_ref().filter(|s| s.worker.is_some())?;
        Some((self.dark.unwrap_or(true), session.indicator.clone()))
    }
    pub fn fold_after_permission(&mut self, fold: bool) {
        if let Some(session) = self.local.as_mut() {
            session.fold_after_permission = fold;
        }
    }
    fn setup_speech(&mut self) -> Result<()> {
        if self.speech_configured {
            return Ok(());
        }
        let endpoint = VoiceConfig::read(&self.path)?.endpoint()?;
        self.speaker.lock().unwrap().configure(endpoint);
        self.speech_configured = true;
        Ok(())
    }
    pub fn download(shared: &Shared, w: &WebviewWindow) -> Result<Value> {
        let progress = {
            let h = shared.lock().map_err(|_| INVALID)?;
            if h.diagnostic
                || h.quitting
                || h.local.is_some()
                || h.download.load(Ordering::Acquire) >= 0
            {
                return Err(INVALID.into());
            }
            require_focus(w)?;
            h.download.store(0, Ordering::Release);
            h.download.clone()
        };
        // No host lock across network transfer or model conversion.
        let win = w.clone();
        let result = std::thread::Builder::new()
            .name("download-voice".into())
            .spawn(move || {
                download::install(move |pct| {
                    progress.store(pct.into(), Ordering::Release);
                    let _ = win.emit("local:download", pct);
                })
            })
            .ok()
            .and_then(|t| t.join().ok())
            .unwrap_or_else(|| Err("下载任务未能完成。".into()));
        let mut h = shared.lock().map_err(|_| INVALID)?;
        h.download.store(-1, Ordering::Release);
        result?;
        if h.quitting || h.local.is_some() {
            return Err(INVALID.into());
        }
        h.save_voice(json!({"mode":"local"}))
    }
    fn save_voice(&mut self, value: Value) -> Result<Value> {
        if self.local.is_some() || self.download.load(Ordering::Acquire) >= 0 {
            return Err(INVALID.into());
        }
        let new = VoiceConfig::save(&self.path, value)?;
        self.speaker.lock().unwrap().stop();
        self.speech_configured = false;
        Ok(new.display(-1))
    }
    fn start(&mut self, w: &WebviewWindow, qa: bool) -> Result<Value> {
        if self.local.is_some() || self.diagnostic {
            return Err(INVALID.into());
        }
        require_focus(w)?;
        if self.download.load(Ordering::Acquire) >= 0 {
            return Err("请等待本机音色包安装完成。".into());
        }
        if qa {
            self.setup_speech()?;
        }
        let cfg = Local::read(&self.path)?.runtime()?;
        let state = self.remote("status", json!({}))?;
        if state["interactive"] != true
            || state["management_online"] == true
            || state["control_active"] == true
            || !matches!(state["phase"].as_str(), Some("idle" | "error"))
        {
            return Err("请先停止并断开 Pogo 连接。".into());
        }
        require_focus(w)?;
        self.native = None;
        let mut worker = None;
        let mut check = None;
        let desktop: Arc<dyn Desktop> = if qa {
            check = Some(Check::new(
                &self.path,
                cfg.thinking,
                self.speaker.lock().unwrap().status(),
            )?);
            Arc::new(NoDesktop)
        } else {
            let win = w.clone();
            let p = Worker::open(true, self.prefs.language, move |control| {
                crate::foreground::before_read(&win, control)
            })?;
            p.request(json!({"cmd":"start","model":cfg.vision_model}))?;
            worker = Some(p.clone());
            p
        };
        let enabled = Arc::new(AtomicBool::new(true));
        let valid = enabled.clone();
        // The callback runs under the engine state lock. It may update a
        // bounded in-memory view but must not wait for the host or desktop.
        let display = Arc::new(Mutex::new(Transcript::new(self.prefs.language)));
        let output = display.clone();
        let log = check.clone();
        let win = w.clone();
        let engine = Engine::new_with_language(
            cfg,
            desktop,
            Arc::new(move |ev| {
                if !valid.load(Ordering::Acquire) {
                    return;
                }
                if let Some(c) = &log {
                    c.engine(&ev)
                } else if let Ok(mut transcript) = output.lock() {
                    transcript.accept(&ev);
                }
                emit(&win, ev);
            }),
            self.prefs.language.english(),
        );
        let session = Session {
            enabled,
            engine,
            worker,
            state,
            check,
            submitted: 0,
            indicator: Indicator::default(),
            fold_after_permission: !qa,
        };
        if let Some(worker) = &session.worker {
            // Keep the webview visible for the Windows permission dialog.
            // LocalIndicator folds it only when listening actually starts.
            worker.request(session.indicator.message(self.dark.unwrap_or(true), true))?;
            badge::monitor(
                w.clone(),
                Arc::downgrade(worker),
                session.enabled.clone(),
                display,
            )?;
            require_focus(w)?;
        }
        self.local = Some(session);
        Ok(Value::Null)
    }
    pub fn invoke(
        &mut self,
        w: &WebviewWindow,
        method: &str,
        mut args: Vec<Value>,
    ) -> Result<Value> {
        if self.quitting || args.len() > 3 {
            return Err(INVALID.into());
        }
        if self.diagnostic
            && !matches!(
                method,
                "Ready"
                    | "GetLanguage"
                    | "Snapshot"
                    | "Appearance"
                    | "LocalConfig"
                    | "LocalQA"
                    | "VoiceConfig"
            )
        {
            return Err(INVALID.into());
        }
        match (method, args.len()) {
            ("Snapshot", 0) => return self.remote("status", json!({})),
            ("Ready", 0) => {}
            ("GetLanguage", 0) => return Ok(json!(self.prefs.language.tag())),
            ("SetLanguage", 1) => {
                require_focus(w)?;
                if self.local.is_some() {
                    return Err("请先退出本机会话。".into());
                }
                let next = crate::locale::Language::parse(&args[0])?;
                if next != self.prefs.language {
                    // Changing presentation must not alter startup, pairing,
                    // microphone consent, or the active remote control grant.
                    if let Some(worker) = self.native.as_ref().filter(|p| p.alive()) {
                        worker.request(json!({"cmd":"language","language":next.tag()}))?;
                    }
                    let prefs = Prefs {
                        language: next,
                        ..self.prefs
                    };
                    if prefs.save(&self.path).is_err() {
                        if let Some(worker) = &self.native {
                            let _ = worker.request(
                                json!({"cmd":"language","language":self.prefs.language.tag()}),
                            );
                        }
                        return Err("无法保存界面语言，请重试。".into());
                    }
                    self.prefs = prefs;
                    crate::app::update_language(w, next);
                }
                return Ok(json!(next.tag()));
            }
            ("Appearance", 1) => {
                let dark = args[0].as_bool().ok_or(INVALID)?;
                self.dark = Some(dark);
                crate::app::theme_icons(w, dark);
                let _ = w.set_theme(Some(if dark {
                    tauri::Theme::Dark
                } else {
                    tauri::Theme::Light
                }));
                self.remote("appearance", json!({"dark":dark}))?;
            }
            ("Command", 1 | 2) => {
                let p = if args.len() == 2 {
                    args.pop().unwrap()
                } else {
                    json!({})
                };
                return self.command(w, args[0].as_str().ok_or(INVALID)?, p);
            }
            ("VoiceConfig", 0) if self.diagnostic => return Ok(VoiceConfig::default().display(-1)),
            ("VoiceConfig", 0) => {
                return Ok(
                    VoiceConfig::read(&self.path)?.display(self.download.load(Ordering::Acquire))
                );
            }
            ("VoiceSave", 1) => {
                require_focus(w)?;
                return self.save_voice(args.remove(0));
            }
            ("LocalConfig", 0) if self.diagnostic => return Ok(Local::initial().display(false)),
            ("LocalConfig", 0) => return Ok(Local::read(&self.path)?.display(self.local.is_some())),
            ("LocalSave", 1) => {
                require_focus(w)?;
                if self.local.is_some() {
                    return Err(INVALID.into());
                }
                return Local::save(&self.path, args.remove(0));
            }
            ("LocalStart", 1) => return self.start(w, args[0].as_bool().ok_or(INVALID)?),
            ("LocalCollapse", 0) if self.indicator().is_some() => {
                require_focus(w)?;
                w.hide().map_err(|_| "无法收起本机窗口。")?;
            }
            ("LocalIndicator", 3) => {
                let s = self
                    .local
                    .as_mut()
                    .filter(|s| s.worker.is_some())
                    .ok_or(INVALID)?;
                s.indicator = Indicator::parse(&args[0], &args[1])?;
                if s.fold_after_permission && !args[2].as_bool().ok_or(INVALID)? {
                    if s.indicator.mic {
                        let _ = w.hide();
                    }
                    s.fold_after_permission = false;
                }
            }
            ("LocalStop", 0) => self.end(w, ""),
            ("LocalQA", 0) => return Ok(json!(true)),
            ("LocalSubmit", 1 | 2) => {
                let l = self.local.as_mut().ok_or(DISCONNECTED)?;
                let text = args[0].as_str().ok_or(INVALID)?;
                if l.check.is_some() && (!Check::accepted(text) || l.submitted >= 3) {
                    return Err("语音自测转写未匹配，已停止提交。".into());
                }
                l.submitted += 1;
                let voice = match args.get(1).map(Value::as_str) {
                    None => false,
                    Some(Some("voice")) => true,
                    _ => return Err(INVALID.into()),
                };
                l.engine
                    .submit_from(text, voice)
                    .map_err(|e| self.prefs.language.component_error(e))?;
                if l.engine.requests_blocked() {
                    self.speaker.lock().unwrap().stop();
                }
            }
            ("LocalControl", 1) => {
                let cmd = args[0].as_str().ok_or(INVALID)?;
                if cmd.starts_with("approve:")
                    || cmd.starts_with("resume_pending:")
                    || cmd.starts_with("cancel_pending:")
                    || cmd.starts_with("mode_")
                    || cmd == "park"
                {
                    require_focus(w)?;
                }
                let local = self.local.as_ref().ok_or(DISCONNECTED)?;
                if local.check.is_some() {
                    return Err(INVALID.into());
                }
                if let Some(token) = cmd.strip_prefix("approve:") {
                    local
                        .engine
                        .check_approval(token)
                        .map_err(|e| self.prefs.language.component_error(e))?;
                    // Drop the pre-review capture and user-input watermark
                    // before the engine can request a fresh frame.
                    local
                        .worker
                        .as_ref()
                        .ok_or(DISCONNECTED)?
                        .request(json!({"cmd":"suspend"}))?;
                    require_focus(w)?;
                }
                local
                    .engine
                    .control(cmd)
                    .map_err(|e| self.prefs.language.component_error(e))?;
                if local.engine.requests_blocked() {
                    self.speaker.lock().unwrap().stop();
                }
            }
            ("LocalWarm", 0) => {
                if self.local.is_none() {
                    let status = self.remote("status", json!({}))?;
                    if !matches!(status["phase"].as_str(), Some("idle" | "error")) {
                        return Err("连接服务器期间不预热本机语音。".into());
                    }
                }
                let win = w.clone();
                self.setup_speech()?;
                Speech::warm(
                    &self.speaker,
                    Arc::new(move |e| {
                        let _ = win.emit("local:speech", e);
                    }),
                )?;
            }
            ("LocalMark", 2 | 3) => {
                let c = self
                    .local
                    .as_ref()
                    .and_then(|l| l.check.as_ref())
                    .ok_or(INVALID)?;
                c.mark(
                    args[0].as_str().ok_or(INVALID)?,
                    args[1].as_str().ok_or(INVALID)?,
                    args.get(2).and_then(Value::as_u64),
                )?;
            }
            ("LocalSpeak", 2) => {
                if self
                    .local
                    .as_ref()
                    .is_some_and(|l| l.engine.requests_blocked())
                {
                    return Err("本次会话已停止新请求。".into());
                }
                let req = args.pop().unwrap();
                let id = args[0].as_str().ok_or(INVALID)?;
                speech::validate(id, &req, self.local.is_none())?;
                let log = self.local.as_ref().and_then(|l| l.check.clone());
                if let Some(c) = &log {
                    c.preset(&req)
                }
                let win = w.clone();
                self.setup_speech()?;
                Speech::speak(
                    &self.speaker,
                    id.to_owned(),
                    req,
                    Arc::new(move |v| {
                        if let Some(c) = &log {
                            c.speech(&v)
                        }
                        let _ = win.emit("local:speech", v);
                    }),
                )?;
            }
            ("LocalCancelSpeech", 1) => self
                .speaker
                .lock()
                .unwrap()
                .cancel(args[0].as_str().ok_or(INVALID)?),
            _ => return Err(INVALID.into()),
        }
        Ok(Value::Null)
    }
}

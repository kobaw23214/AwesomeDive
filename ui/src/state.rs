use crate::i18n::tr;
use crate::{
    interaction::{Interaction, Origin},
    voice_settings::VoiceConfig,
};
use leptos::{prelude::*, task::spawn_local};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use wasm_bindgen::prelude::*;

#[wasm_bindgen]
extern "C" {
    #[wasm_bindgen(catch, js_namespace = diveHost)]
    async fn invoke(method: &str, json: &str) -> Result<JsValue, JsValue>;
    #[wasm_bindgen(catch, js_namespace = diveHost)]
    async fn events(handler: &js_sys::Function) -> Result<JsValue, JsValue>;
    #[wasm_bindgen(js_namespace = diveHost)]
    pub fn action(act: &str, data: &str);
    #[wasm_bindgen(js_namespace = diveHost)]
    pub fn markdown(text: &str) -> String;
    #[wasm_bindgen(js_namespace = diveHost)]
    pub fn theme(mode: &str);
}

#[derive(Clone, Default, Deserialize, PartialEq)]
#[serde(default)]
pub struct Snapshot {
    pub phase: String,
    pub paired: bool,
    pub server: String,
    pub name: String,
    pub device: String,
    pub code: String,
    pub fingerprint: String,
    pub message: String,
    pub hotkey: bool,
    pub interactive: bool,
    pub high_integrity: bool,
    pub management_online: bool,
    pub control_active: bool,
    pub agent: String,
    pub run: String,
    pub pending: usize,
    pub startup: bool,
    pub tray: bool,
    pub version: String,
    pub computer: String,
    pub events: Option<Vec<Activity>>,
    pub foreground_access: bool,
    pub desktop_overview: bool,
    pub desktop_fusion: bool,
}
#[derive(Clone, Default, Deserialize, PartialEq)]
#[serde(default)]
pub struct Activity {
    pub at: f64,
    pub kind: String,
    pub title: String,
    pub detail: String,
}
impl Snapshot {
    pub fn remote(&self) -> bool {
        self.control_active
            || self.management_online
            || !matches!(self.phase.as_str(), "" | "idle" | "error")
    }
    pub fn status(&self) -> &'static str {
        match self.phase.as_str() {
            "pairing" => tr("配对中", "Pairing"),
            "connecting" => tr("正在连接", "Connecting"),
            "online" => tr("管理在线", "Connected"),
            "locked" => tr("已锁屏", "Locked"),
            "authorizing" => tr("正在授权", "Authorizing"),
            "reconnecting" => tr("重新连接中", "Reconnecting"),
            "active" => tr("共享中", "Sharing"),
            "paused" => tr("已暂停", "Paused"),
            "stopping" => tr("正在断开", "Disconnecting"),
            "error" => tr("连接异常", "Connection error"),
            "idle" if self.paired => tr("未连接", "Disconnected"),
            "idle" => tr("未配对", "Not paired"),
            _ => tr("正在读取", "Loading"),
        }
    }
}

#[derive(Clone, Default, Deserialize, PartialEq)]
#[serde(default)]
pub struct Config {
    pub base_url: String,
    pub model: String,
    pub vision_model: String,
    pub has_key: bool,
    pub thinking: bool,
    pub active: bool,
}
impl Config {
    pub fn usable(&self) -> bool {
        let url = self
            .base_url
            .split("://")
            .nth(1)
            .unwrap_or_default()
            .split('/')
            .next()
            .unwrap_or_default();
        !self.model.is_empty()
            && (self.has_key
                || matches!(url.split(':').next(), Some("localhost" | "127.0.0.1"))
                || url.starts_with("[::1]"))
    }
}
#[derive(Clone, Serialize, Deserialize, PartialEq)]
pub struct Preset {
    pub voice: String,
    pub style: String,
    pub rate: f64,
}
impl Default for Preset {
    fn default() -> Self {
        Self {
            voice: "serena".into(),
            style: "natural".into(),
            rate: 1.2,
        }
    }
}
pub const VOICES: [(&str, &str); 5] = [
    ("serena", "Serena"),
    ("vivian", "Vivian"),
    ("uncle_fu", "Uncle Fu"),
    ("dylan", "Dylan"),
    ("eric", "Eric"),
];
pub const STYLES: [(&str, &str); 4] = [
    ("natural", "自然"),
    ("warm", "温柔"),
    ("bright", "轻快"),
    ("calm", "沉稳"),
];
pub fn label(items: &[(&'static str, &'static str)], key: &str) -> &'static str {
    items
        .iter()
        .find(|(k, _)| *k == key)
        .map(|(_, v)| *v)
        .unwrap_or_default()
}
impl Preset {
    pub fn saved() -> Self {
        read("awesome.voice")
            .and_then(|raw| serde_json::from_str::<Self>(&raw).ok())
            .filter(|p| {
                !label(&VOICES, &p.voice).is_empty()
                    && !label(&STYLES, &p.style).is_empty()
                    && (0.75..=1.35).contains(&p.rate)
            })
            .unwrap_or_default()
    }
}
pub fn read(k: &str) -> Option<String> {
    window().local_storage().ok()??.get_item(k).ok()?
}
#[derive(Clone, Default, Deserialize)]
#[serde(default)]
struct Event {
    kind: String,
    text: String,
    turn: u32,
    stage: String,
    count: u32,
    ms: u64,
    output_tokens: u32,
    generation_ms: u64,
    quiet: bool,
}
fn now() -> String {
    let at = js_sys::Date::new_0();
    format!(
        "{:02}:{:02}:{:02}",
        at.get_hours(),
        at.get_minutes(),
        at.get_seconds()
    )
}
#[derive(Clone, Copy, Default, PartialEq)]
struct AnswerTime {
    elapsed: u64,
    rate: Option<f64>,
    approximate: bool,
}
#[derive(Clone, Default, PartialEq)]
pub struct Line {
    pub turn: u32,
    pub user: bool,
    pub text: String,
    pub failed: bool,
    pub pending: bool,
    // A silent completion belongs to its original instruction. It must not
    // push an unrelated answer down in the log when tasks finish out of order.
    pub receipt: Option<String>,
    at: String,
    timing: AnswerTime,
}
impl Line {
    pub fn metadata(&self) -> String {
        let mut meta = self.at.clone();
        if !self.user || self.receipt.is_some() {
            if self.timing.elapsed > 0 {
                meta.push_str(&format!(" · {:.2} s", self.timing.elapsed as f64 / 1000.));
            }
            if let Some(rate) = self.timing.rate {
                let prefix = if self.timing.approximate { "≈" } else { "" };
                meta.push_str(&format!(" · {prefix}{rate:.1} tokens/s"));
            }
        }
        meta
    }
    pub fn rate_hint(&self) -> &'static str {
        if self.user && self.receipt.is_some() {
            tr(
                "发送时间 · 任务总耗时 · 可查看操作记录",
                "Sent time · Total duration · Action details available",
            )
        } else if self.user {
            tr("发送时间", "Sent time")
        } else if self.timing.rate.is_none() {
            tr("回复时间和任务总耗时", "Reply time and total duration")
        } else if self.timing.approximate {
            tr(
                "回复时间 · 任务总耗时 · 最后一次模型请求的平均输出速率（含等待）",
                "Reply time · Total duration · Average output speed of the last request, including wait time",
            )
        } else {
            tr(
                "回复时间 · 任务总耗时 · 最后一次模型回复首段到末段的输出速率",
                "Reply time · Total duration · Output speed from the first to last chunk of the last reply",
            )
        }
    }
}
#[derive(Clone, Copy)]
pub struct AppState {
    pub english: RwSignal<bool>,
    pub input: RwSignal<Interaction>,
    pub voice: RwSignal<VoiceConfig>,
    pub voice_loaded: RwSignal<bool>,
    pub voice_editor: RwSignal<&'static str>,
    pub snapshot: RwSignal<Snapshot>,
    pub config: RwSignal<Config>,
    pub preset: RwSignal<Preset>,
    pub page: RwSignal<u8>,
    pub loaded: RwSignal<bool>,
    pub busy: RwSignal<bool>,
    polling: RwSignal<bool>,
    pub error: RwSignal<String>,
    pub live: RwSignal<bool>,
    pub testing: RwSignal<bool>,
    pub running: RwSignal<&'static str>,
    pub standby: RwSignal<bool>,
    pub composer: RwSignal<String>,
    pub messages: RwSignal<Vec<Line>>,
    pub count: RwSignal<u32>,
    pub step_note: RwSignal<Option<(u32, String)>>,
    pub activity: RwSignal<&'static str>,
    pub mic: RwSignal<String>,
    pub progress: RwSignal<String>,
    pub partial: RwSignal<String>,
    pub sound: RwSignal<bool>,
    pub play: RwSignal<String>,
    pub buffered: RwSignal<bool>,
    pub warm: RwSignal<&'static str>,
    pub waiting: RwSignal<bool>,
    preheat: RwSignal<u32>,
    pub timing: RwSignal<Vec<Vec<String>>>,
    pub preview: RwSignal<bool>,
    pub follow: RwSignal<bool>,
    silent: RwSignal<u32>,
}
fn sig<T: Send + Sync + 'static>(v: T) -> RwSignal<T> {
    RwSignal::new(v)
}
fn message(value: JsValue) -> String {
    value
        .as_string()
        .and_then(|t| {
            if t.len() > 400 || t.chars().any(char::is_control) {
                return None;
            }
            if let Some(s) = t.strip_prefix("DIVE_PUBLIC:").filter(|s| !s.is_empty()) {
                return Some(s.to_owned());
            }
            // Do not expose raw JS or IPC errors as localized product messages.
            (!crate::i18n::english() && t.contains(|c| ('\u{4e00}'..='\u{9fff}').contains(&c)))
                .then_some(t)
        })
        .unwrap_or_else(|| {
            tr(
                "本机请求未完成，请检查应用状态后重试。",
                "The local request failed. Check the app and try again.",
            )
            .into()
        })
}
pub(crate) async fn call<T: serde::de::DeserializeOwned>(
    method: &str,
    args: Value,
) -> Result<T, String> {
    let v = invoke(method, &args.to_string()).await.map_err(message)?;
    serde_json::from_str(&v.as_string().unwrap_or_default()).map_err(|_| {
        tr(
            "应用返回的数据不完整。",
            "The app returned incomplete data.",
        )
        .into()
    })
}
impl AppState {
    pub fn new() -> Self {
        Self {
            english: sig(crate::i18n::initial()),
            input: sig(Interaction::default()),
            voice: sig(VoiceConfig::default()),
            voice_loaded: sig(false),
            voice_editor: sig(""),
            snapshot: sig(Snapshot::default()),
            config: sig(Config::default()),
            preset: sig(Preset::saved()),
            page: sig(0),
            loaded: sig(false),
            busy: sig(false),
            polling: sig(false),
            error: sig(String::new()),
            live: sig(false),
            testing: sig(false),
            running: sig("idle"),
            standby: sig(false),
            composer: sig(String::new()),
            messages: sig(vec![]),
            count: sig(0),
            step_note: sig(None),
            activity: sig(""),
            mic: sig("off".into()),
            progress: sig("0".into()),
            partial: sig(String::new()),
            sound: sig(false),
            play: sig("ready".into()),
            buffered: sig(false),
            warm: sig(""),
            waiting: sig(false),
            preheat: sig(0),
            timing: sig(vec![]),
            preview: sig(false),
            follow: sig(true),
            silent: sig(0),
        }
    }
    pub fn preload_reset(self) {
        self.preheat.update(|v| *v = v.wrapping_add(1));
        self.warm.set("");
        self.waiting.set(false);
    }
    pub fn warm_voice(self) {
        if self.live.get_untracked()
            || self.page.get_untracked() != 0
            || !self.config.with_untracked(Config::usable)
            || self
                .voice
                .with_untracked(|v| !v.local() || !v.active() || v.downloading())
            || self.snapshot.with_untracked(Snapshot::remote)
            || !matches!(self.warm.get_untracked(), "" | "idle" | "error")
        {
            return;
        }
        self.warm.set("loading");
        self.preheat.update(|n| *n = n.wrapping_add(1));
        let id = self.preheat.get_untracked();
        let failed = move || {
            if self.preheat.get_untracked() == id && self.warm.get_untracked() == "loading" {
                self.warmed("error");
            }
        };
        set_timeout(failed, std::time::Duration::from_secs(90));
        spawn_local(async move {
            if call::<Value>("LocalWarm", json!([])).await.is_err() {
                failed();
            }
        });
    }
    pub fn test_voice(self) {
        if self.waiting.get_untracked() {
            self.waiting.set(false);
            return;
        }
        if self
            .voice
            .with_untracked(|v| !v.active() || v.downloading())
        {
            return;
        }
        if !self.voice.with_untracked(VoiceConfig::local) || self.warm.get_untracked() == "ready" {
            self.begin(true);
            return;
        }
        self.error.set(String::new());
        self.waiting.set(true);
        self.warm_voice();
    }
    fn warmed(self, status: &str) {
        match status {
            "idle" => {
                self.warm.set("idle");
                self.waiting.set(false);
            }
            "loading" => self.warm.set("loading"),
            "ready" => {
                self.warm.set("ready");
                if self.waiting.get_untracked() {
                    self.waiting.set(false);
                    if self.page.get_untracked() == 0
                        && !document().hidden()
                        && document().has_focus().unwrap_or(false)
                        && !self.live.get_untracked()
                    {
                        self.begin(true);
                    } else {
                        self.error.set(
                            tr(
                                "语音已就绪，请回到本机页启动语音自测。",
                                "Voice is ready. Return to Local Dive to run the voice test.",
                            )
                            .into(),
                        );
                    }
                }
            }
            "error" => {
                self.warm.set("error");
                if self.waiting.get_untracked() {
                    self.waiting.set(false);
                    self.error.set(
                        tr(
                            "语音预热未完成。请检查本机音色包后重试自测。",
                            "Voice warm-up failed. Check the local voice pack and retry the test.",
                        )
                        .into(),
                    );
                }
            }
            _ => {}
        }
    }
    pub fn start_events(self) {
        let h = Closure::wrap(
            Box::new(move |kind: String, text: String| self.receive(&kind, text))
                as Box<dyn FnMut(String, String)>,
        );
        let handle = h.into_js_value();
        spawn_local(async move {
            if events(handle.unchecked_ref()).await.is_err() {
                if let Some(el) = document().get_element_by_id("boot") {
                    el.remove();
                }
                self.error.set(
                    tr(
                        "无法连接本机服务，请重启 AwesomeDive。",
                        "Cannot reach the local service. Restart AwesomeDive.",
                    )
                    .into(),
                );
                return;
            }
            match call::<VoiceConfig>("VoiceConfig", json!([])).await {
                Ok(cfg) => self.set_voice(cfg),
                Err(msg) => self.error.set(msg),
            }
            match call::<Config>("LocalConfig", json!([])).await {
                Ok(cfg) => {
                    if cfg.active {
                        let _ = call::<Value>("LocalStop", json!([])).await;
                    }
                    self.config.set(cfg);
                }
                Err(msg) => self.error.set(msg),
            }
            self.poll();
        });
    }
    pub fn poll(self) {
        if self.polling.get_untracked() || self.busy.get_untracked() {
            return;
        }
        self.polling.set(true);
        spawn_local(async move {
            let result = call::<Snapshot>("Snapshot", json!([])).await;
            if !self.busy.get_untracked() {
                match result {
                    Ok(s) => {
                        if self.snapshot.with_untracked(|prev| prev != &s) {
                            self.snapshot.set(s);
                        }
                        if !self.loaded.get_untracked() {
                            self.loaded.set(true);
                        }
                    }
                    Err(err) => {
                        self.loaded.set(false);
                        self.error.set(err);
                    }
                }
            }
            self.polling.set(false);
        });
    }
    pub fn safe(self) -> bool {
        self.loaded.get()
            && !self.busy.get()
            && self.snapshot.with(|s| s.interactive && !s.remote())
    }
    pub fn set_language(self, english: bool) {
        if self.live.get_untracked()
            || self.busy.get_untracked()
            || self.english.get_untracked() == english
        {
            return;
        }
        self.busy.set(true);
        self.error.set(String::new());
        spawn_local(async move {
            let tag = if english { "en" } else { "zh-CN" };
            let result = call::<String>("SetLanguage", json!([tag])).await;
            self.busy.set(false);
            match result {
                Ok(saved) if saved == tag => {
                    crate::i18n::set(english);
                    self.english.set(english);
                    self.poll();
                }
                _ => self.error.set(
                    tr(
                        "无法保存界面语言，请重试。",
                        "Could not save the interface language. Please try again.",
                    )
                    .into(),
                ),
            }
        });
    }
    pub fn switch(self, page: u8) {
        if self.live.get_untracked() || self.busy.get_untracked() {
            return;
        }
        self.error.set(String::new());
        if self.preview.get_untracked() {
            self.silence();
        }
        self.waiting.set(false);
        self.voice_editor.set("");
        self.page.set(page);
    }
    pub fn configure(self) {
        if !self.voice.with_untracked(VoiceConfig::active) {
            return;
        }
        action("preset", &json!(self.preset.get_untracked()).to_string());
    }
    pub fn settings(self, update: impl FnOnce(&mut Preset)) {
        self.preset.update(update);
        if let Ok(Some(local)) = window().local_storage() {
            let _ = local.set_item(
                "awesome.voice",
                &json!(self.preset.get_untracked()).to_string(),
            );
        }
        self.configure();
    }
    pub fn sample(self) {
        if self
            .voice
            .with_untracked(|v| !v.active() || v.downloading())
        {
            return;
        }
        self.waiting.set(false);
        if self.preview.get_untracked() {
            self.silence();
            return;
        }
        if self.testing.get_untracked() {
            return;
        }
        self.error.set(String::new());
        self.configure();
        self.preview.set(true);
        action("demo", "");
    }
    pub fn save(self, config: Value) {
        if self.busy.get_untracked() || self.live.get_untracked() {
            return;
        }
        self.busy.set(true);
        self.error.set(String::new());
        spawn_local(async move {
            let result = call::<Config>("LocalSave", json!([config])).await;
            self.busy.set(false);
            match result {
                Ok(cfg) => {
                    self.config.set(cfg);
                    self.switch(0);
                }
                Err(msg) => self.error.set(msg),
            }
        });
    }
    pub fn remote(self, operation: &'static str, data: Value) {
        if self.busy.get_untracked() || self.live.get_untracked() {
            return;
        }
        self.waiting.set(false);
        self.silence();
        self.busy.set(true);
        self.error.set(String::new());
        spawn_local(async move {
            let result = call::<Value>("Command", json!([operation, data])).await;
            self.busy.set(false);
            match result {
                Ok(v) => {
                    if v.get("phase").is_some()
                        && let Ok(s) = serde_json::from_value(v)
                    {
                        self.snapshot.set(s)
                    }
                }
                Err(msg) => self.error.set(msg),
            }
            self.poll();
        });
    }
    pub fn watch_badge(self) {
        let status = Memo::new(move |_| {
            if !self.live.get() || self.testing.get() {
                return None;
            }
            let input = self.mic.get();
            let state = if self.standby.get()
                || self.running.get() == "paused"
                || self.input.with(|v| {
                    v.review.is_some()
                        || (v.has_pending() && self.running.get() == "idle")
                        || v.blocked
                }) {
                "paused"
            } else if self.running.get() == "running" {
                "working"
            } else if self.play.get() == "talking" {
                "talking"
            } else if !self.activity.get().is_empty() || input == "loading" {
                "thinking"
            } else if input == "listening" {
                "listening"
            } else {
                "idle"
            };
            Some((input, state))
        });
        Effect::new(move |_| {
            if let Some((mic, state)) = status.get() {
                spawn_local(async move {
                    let _ = call::<Value>(
                        "LocalIndicator",
                        json!([mic != "off", state, mic == "loading"]),
                    )
                    .await;
                });
            }
        });
    }
    pub fn collapse(self) {
        if self.live.get_untracked() && !self.testing.get_untracked() {
            spawn_local(async move {
                if let Err(msg) = call::<Value>("LocalCollapse", json!([])).await {
                    self.error.set(msg);
                }
            });
        }
    }
    pub fn begin(self, qa: bool) {
        self.start(qa, false);
    }
    pub fn begin_text(self) {
        self.start(false, true);
    }
    fn start(self, qa: bool, text_only: bool) {
        if self
            .voice
            .with_untracked(|v| v.downloading() || (qa && !v.active()))
        {
            return;
        }
        self.voice_editor.set("");
        self.waiting.set(false);
        if !self.loaded.get_untracked()
            || self.busy.get_untracked()
            || self.live.get_untracked()
            || self
                .snapshot
                .with_untracked(|s| s.remote() || !s.interactive)
        {
            return;
        }
        self.silence();
        self.configure();
        self.error.set(String::new());
        self.busy.set(true);
        spawn_local(async move {
            let result = call::<Value>("LocalStart", json!([qa])).await;
            self.busy.set(false);
            match result {
                Ok(_) => {
                    self.timing.set(vec![]);
                    self.count.set(0);
                    self.testing.set(qa);
                    self.input.update(Interaction::reset);
                    // Only a trusted click and a successful local grant can
                    // reach this branch. Self-check uses its own synthetic input.
                    if !qa && !text_only {
                        self.mic.set("loading".into());
                    }
                    self.live.set(true);
                    self.page.set(0);
                    if qa {
                        self.sound.set(true);
                        action("check", "");
                    } else if text_only {
                        self.mic.set("off".into());
                        self.sound.set(false);
                    } else {
                        action("mic", "");
                    }
                }
                Err(msg) => {
                    action("close", "");
                    self.error.set(msg);
                }
            }
        });
    }
    fn release(self) {
        if self.testing.get_untracked() && self.timing.with_untracked(|v| !v.is_empty()) {
            action("results", "");
        }
        action("close", "");
        self.input.update(Interaction::reset);
        self.sound
            .set(self.voice.with_untracked(VoiceConfig::active));
        self.live.set(false);
        self.testing.set(false);
        self.standby.set(false);
        self.running.set("idle");
        self.activity.set("");
        self.step_note.set(None);
        self.messages.set(vec![]);
        self.composer.set(String::new());
        self.silent.set(0);
        self.follow.set(true);
    }
    pub fn end(self) {
        if !self.live.get_untracked() || self.busy.get_untracked() {
            return;
        }
        self.busy.set(true);
        action("close", "");
        spawn_local(async move {
            match call::<Value>("LocalStop", json!([])).await {
                Ok(_) => self.release(),
                Err(msg) => self.error.set(msg),
            }
            self.busy.set(false);
            self.poll();
        });
    }
    pub fn silence(self) {
        self.preview.set(false);
        action("silence", "");
    }
    pub fn ctrl(self, op: &'static str) {
        if !self.live.get_untracked() || self.testing.get_untracked() {
            return;
        }
        self.clear_voice();
        self.silence();
        self.request_control(op);
    }
    pub fn rest(self, pause: bool) {
        self.silence();
        self.standby.set(true);
        self.activity.set("");
        self.partial.set(String::new());
        // A desktop decision may still be in classification, even while the
        // UI reports idle. The engine, not the view, owns the pause boundary.
        if pause {
            self.ctrl("standby");
        }
    }
    pub fn wake(self) {
        if self.standby.get_untracked() {
            self.ctrl("wake");
        }
    }
    fn receive(self, kind: &str, text: String) {
        match kind {
            "badge" if self.live.get_untracked() && !self.testing.get_untracked() => {
                match text.as_str() {
                    "mic-on"
                        if self.mic.get_untracked() == "off"
                            && !self.input.with_untracked(|s| s.blocked) =>
                    {
                        self.toggle_mic(true)
                    }
                    "mic-off" if self.mic.get_untracked() != "off" => self.toggle_mic(false),
                    _ => {}
                }
            }
            "poll" => self.poll(),
            "download" => self.voice_progress(&text),
            "warm" if self.voice.with_untracked(VoiceConfig::local) => self.warmed(&text),
            "mode" => self.buffered.set(text == "buffered"),
            "visible" if self.warm.get_untracked().is_empty() && self.loaded.get_untracked() => {
                self.warm_voice()
            }
            "warning"
                if text.starts_with("Qwen3-TTS")
                    && !self.voice.with_untracked(VoiceConfig::local) =>
            {
                self.error
                    .set(tr("语音服务器未能播报，请检查接口地址、语音密钥和音色设置。", "Speech playback failed. Check the API URL, voice API key and voice settings.").into())
            }
            "warning" => self.error.set(text),
            "mic" => self.mic.set(text),
            "partial" => self.provisional(text),
            "speech-start" => self.speech_started(),
            "speech-long" => self.notice(&text),
            "recover" => self.recover(text),
            "route-change" => {
                self.sound_on(false);
                self.notice(&text);
            }
            "bookmark" if self.live.get_untracked() && self.sound.get_untracked() => {
                if let Ok(v) = serde_json::from_str::<Value>(&text)
                    && let (Some(turn), Some(index)) = (v["turn"].as_u64(), v["index"].as_u64())
                {
                    self.input
                        .update(|s| s.bookmark = Some((turn as u32, index as usize)));
                }
            }
            "progress" => self.progress.set(text),
            "preview" => self.preview.set(true),
            "play" => {
                if text == "ready" || text == "error" || text == "unavailable" {
                    self.preview.set(false)
                }
                self.play.set(text);
            }
            "submit" => self.submit_input(
                text,
                if self.testing.get_untracked() {
                    Origin::Check
                } else {
                    Origin::Speech
                },
            ),
            "checked" => {
                self.end();
                if !text.is_empty() {
                    self.error.set(text);
                }
            }
            "timing" => self
                .timing
                .update(|v| v.push(text.split(',').map(str::to_owned).collect())),
            "dive" => {
                if let Ok(ev) = serde_json::from_str::<Event>(&text) {
                    self.dive(ev)
                }
            }
            _ => {}
        }
    }
    fn dive(self, e: Event) {
        if !self.live.get_untracked() {
            return;
        }
        // A different task's completion (or an unrelated status update)
        // cannot release the mode lock for this pending request.
        if matches!(e.kind.as_str(), "answer" | "error" | "state")
            && self.input.with_untracked(|i| i.resolving == Some(e.turn))
        {
            self.input.update(|i| i.resolving = None);
        }
        match e.kind.as_str() {
            "action" => self
                .input
                .update(|s| s.record_action(e.turn, &e.stage, &e.text)),
            "review" => self.input.update(|s| {
                s.approving = false;
                s.review = (!s.blocked && !e.stage.is_empty()).then_some((e.stage, e.text));
            }),
            "tasks" if e.stage == "snapshot" => self.input.update(|s| s.snapshot(&e.text)),
            "pending" => self.input.update(|s| {
                if !s.blocked && s.tasks.is_none() {
                    s.pending = (!e.text.is_empty()).then_some((e.turn, e.text));
                }
            }),
            "notice" => {
                match e.stage.as_str() {
                    "blocked" => self.apply_halt(),
                    "mode_chat" | "mode_auto" | "mode_read" | "mode_review" => {
                        self.input.update(|i| {
                            i.mode = match e.stage.as_str() {
                                "mode_chat" => "mode_chat",
                                "mode_read" => "mode_read",
                                "mode_review" => "mode_review",
                                _ => "mode_auto",
                            };
                        })
                    }
                    "keyboard_only" | "keyboard_auto" => self
                        .input
                        .update(|i| i.keyboard = e.stage == "keyboard_only"),
                    _ => {}
                }
                self.notice(&e.text);
            }
            "ended" => {
                self.release();
                if !e.text.is_empty() {
                    self.error.set(e.text);
                }
            }
            "session" => {
                self.silent.set(e.turn);
                if e.stage == "standby" {
                    self.rest(false);
                } else {
                    self.silence();
                }
            }
            "state" => {
                if e.stage != "running" {
                    self.step_note.set(None);
                    action("cancel-step", "");
                }
                self.running.set(match e.stage.as_str() {
                    "paused" => "paused",
                    "running" => "running",
                    "stopped" => return self.release(),
                    _ => "idle",
                });
                self.activity.set("");
            }
            "metric" | "timing" => {
                let metric = e.kind == "metric";
                if metric {
                    self.count.update(|v| *v += e.count.max(1));
                }
                if (metric && !matches!(e.stage.as_str(), "chat" | "inspect" | "execute"))
                    || (!metric && e.stage != "turn")
                {
                    return;
                }
                // A side question can finish before a desktop task. Use the
                // corresponding input's turn, never the last visible bubble.
                self.messages.update_untracked(|rows| {
                    if let Some(q) = rows.iter_mut().rev().find(|l| l.user && l.turn == e.turn) {
                        if metric {
                            let duration = if e.generation_ms > 0 {
                                e.generation_ms
                            } else {
                                e.ms
                            };
                            q.timing.approximate = e.generation_ms == 0;
                            q.timing.rate = (e.text == "ok" && e.output_tokens > 0 && duration > 0)
                                .then(|| e.output_tokens as f64 * 1000. / duration as f64);
                        } else {
                            q.timing.elapsed = e.ms;
                        }
                    }
                });
            }
            "intent" => {
                if e.stage == "inventory" {
                    self.local_only(e.turn);
                }
                if matches!(e.stage.as_str(), "inspect" | "chat")
                    && !self.testing.get_untracked()
                    && self.may_speak(e.turn)
                {
                    action("expect", &e.turn.to_string());
                }
                self.activity.set(match e.stage.as_str() {
                    "inspect" => tr("正在读屏", "Reading screen"),
                    "inventory" => tr("正在本机核对窗口", "Checking windows"),
                    "chat" => tr("正在回答", "Replying"),
                    _ => "",
                })
            }
            "feedback" if e.stage == "linked" => {
                // Only the engine can associate a later instruction with the
                // owner of a running job. Its answer remains visible in full.
                if self.input.try_update(|s| s.link_voice(e.turn, e.count)) == Some(true) {
                    action("quiet", &e.turn.to_string());
                }
            }
            "feedback" if matches!(e.stage.as_str(), "report" | "action_only" | "step_by_step") => {
                let steps = e.stage == "step_by_step";
                self.input.update(|s| s.narration = Some((e.turn, steps)));
                if !steps {
                    action("cancel-step", &e.turn.to_string());
                    if self
                        .step_note
                        .with_untracked(|note| note.as_ref().is_some_and(|(id, _)| *id == e.turn))
                    {
                        self.step_note.set(None);
                    }
                }
            }
            "progress" if !self.testing.get_untracked() && !self.standby.get_untracked() => {
                // Explicit step feedback only. Never replace a newer answer or
                // queue old progress behind a question that interrupted it.
                let eligible = self.input.with_untracked(|s| {
                    !s.blocked
                        && s.review.is_none()
                        && s.resolving.is_none_or(|id| id == e.turn)
                        && s.narration != Some((e.turn, false))
                });
                if eligible && self.running.get_untracked() == "running" {
                    self.step_note.set(Some((e.turn, e.text.clone())));
                    if self.may_speak(e.turn)
                        && self.silent.get_untracked() != e.turn
                        && self.partial.get_untracked().is_empty()
                    {
                        action("step", &json!({"turn":e.turn,"body":e.text}).to_string());
                    }
                }
            }
            "user" => {
                self.input.update(|i| i.resolving = Some(e.turn));
                self.bind_output(e.turn, &e.text);
                self.step_note.set(None);
                action("cancel-step", "");
                self.messages.update(|lines| {
                    for prior in lines.iter_mut() {
                        prior.pending = false;
                    }
                    lines.push(Line {
                        turn: e.turn,
                        user: true,
                        at: now(),
                        text: e.text,
                        ..Default::default()
                    })
                });
                self.follow.set(true);
                self.activity.set(tr("正在理解", "Processing"));
                action("scroll", "");
            }
            "answer" | "delta" | "error" => {
                let done = e.kind != "delta";
                let quiet = e.kind == "answer" && e.quiet && !self.testing.get_untracked();
                if e.kind != "error"
                    && self.messages.with_untracked(|rows| {
                        rows.iter().any(|l| l.turn == e.turn && l.receipt.is_some())
                    })
                {
                    return;
                }
                let mut body = String::new();
                self.messages.update(|lines| {
                    let owner = lines.iter().rposition(|l| l.user && l.turn == e.turn);
                    let answer = lines.iter().rposition(|l| !l.user && l.turn == e.turn);
                    if quiet
                        && answer.is_none()
                        && let Some(index) = owner
                    {
                        lines[index].receipt = Some(e.text);
                        return;
                    }
                    let pos = answer.unwrap_or_else(|| {
                        lines.push(Line {
                            turn: e.turn,
                            ..Default::default()
                        });
                        lines.len() - 1
                    });
                    let timing = owner.map(|i| lines[i].timing).unwrap_or_default();
                    let line = &mut lines[pos];
                    if done {
                        line.at = now();
                        line.timing = timing;
                        if quiet {
                            line.text.clear();
                            line.receipt = Some(e.text);
                        } else {
                            line.receipt = None;
                            line.text = e.text;
                        }
                    } else {
                        line.text += &e.text;
                    }
                    line.pending = !done;
                    line.failed = e.kind == "error";
                    body = line.text.clone();
                });
                if done
                    && self.messages.with_untracked(|lines| {
                        lines
                            .iter()
                            .rev()
                            .find(|l| l.user)
                            .is_some_and(|l| l.turn == e.turn)
                    })
                {
                    self.activity.set("");
                }
                if done
                    && self
                        .step_note
                        .with_untracked(|note| note.as_ref().is_some_and(|(id, _)| *id == e.turn))
                {
                    self.step_note.set(None);
                }
                if self.testing.get_untracked() && e.kind == "error" {
                    action("failed", "");
                } else if quiet {
                    action("quiet", &e.turn.to_string());
                } else if self.silent.get_untracked() != e.turn
                    && self.may_speak(e.turn)
                    && (!self.testing.get_untracked() || done)
                {
                    action(
                        "say",
                        &json!({"turn":e.turn,"body":body,"final":done}).to_string(),
                    );
                }
                if self.follow.get_untracked() {
                    action("scroll", "");
                }
            }
            _ => {}
        }
    }
}

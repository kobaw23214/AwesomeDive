// Transient state for one local session. Only typed, accepted text clears
// its own draft. Speech previews can veto an action but never authorize one.
use crate::i18n::tr;
use crate::state::{AppState, action, call};
use leptos::{prelude::*, task::spawn_local};
use serde_json::{Value, json};
use wasm_bindgen::prelude::*;

#[wasm_bindgen]
extern "C" {
    #[wasm_bindgen(js_namespace = diveHost)]
    fn command(text: &str, active: bool) -> String;
    #[wasm_bindgen(js_namespace = diveHost, js_name=holdInput)]
    fn hold_input(text: &str) -> bool;
    #[wasm_bindgen(js_namespace = diveHost, js_name=replyMode)]
    fn reply_mode(text: &str) -> String;
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Origin {
    Typed,
    Speech,
    Check,
}

// Keep only allowlisted categories, never native labels, typed values,
// window titles, key names or raw receipts in this session-only list.
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct ActionReceipt {
    pub serial: u64,
    pub turn: u32,
    pub kind: &'static str,
    pub status: &'static str,
    pub uncertain: bool,
}
// Public, short descriptions only. The engine validates the owner on
// each command. A task id can survive a restart of that task's worker.
#[derive(Clone, Debug, PartialEq, Eq, Hash, serde::Deserialize)]
pub struct TaskRow {
    pub owner: u32,
    pub id: u32,
    pub request: String,
    pub status: String,
    pub progress: String,
    pub selected: bool,
    pub resumable: bool,
}
#[derive(Default)]
pub struct Interaction {
    pub receipts: std::collections::VecDeque<ActionReceipt>,
    pub mode: &'static str,
    pub pace: &'static str,
    pub keyboard: bool,
    pub configuring: bool,
    pub blocked: bool,
    pub review: Option<(String, String)>,
    pub approving: bool,
    pub pending: Option<(u32, String)>,
    pub tasks: Option<Vec<TaskRow>>,
    pub switching: bool,
    pub notice: String,
    pub dictate: bool,
    pub scratch: String,
    pub once: bool,
    pub bookmark: Option<(u32, usize)>,
    pub submitting: bool,
    // A submitted operation must not outlive a change to a less
    // restrictive mode. Classification may precede the running event.
    inflight: usize,
    pub resolving: Option<u32>,
    pub narration: Option<(u32, bool)>,
    pub revision: u64,
    pub session: u64,
    // Consent is bound to the original question even if another answer
    // finishes first. Never use the last visible message as a speech key.
    muted_turns: std::collections::HashSet<u32>,
    // Only a single-use text directive can follow an explicit task link.
    // A muted aside, device change or private inventory is not a task edit.
    text_directives: std::collections::HashSet<u32>,
    retired: bool,
    held: bool,
    last: Option<(Origin, String, f64)>,
}
impl Interaction {
    fn bind_voice(&mut self, turn: u32, mode: &str, sound: bool) {
        if self.once || mode == "once" {
            self.text_directives.insert(turn);
        }
        if self.once || !mode.is_empty() || !sound {
            self.muted_turns.insert(turn);
        }
        self.once = false;
    }
    pub fn link_voice(&mut self, owner: u32, amendment: u32) -> bool {
        if owner == 0 || amendment <= owner || !self.text_directives.remove(&amendment) {
            return false;
        }
        self.muted_turns.insert(owner);
        true
    }
    pub fn snapshot(&mut self, payload: &str) {
        if self.blocked {
            return;
        }
        let rows = serde_json::from_str::<Vec<TaskRow>>(payload)
            .ok()
            .filter(|rows| {
                rows.len() <= 9
                    && rows.iter().enumerate().all(|(n, t)| {
                        t.owner > 0 && t.id > 0 && !rows[..n].iter().any(|row| row.owner == t.owner)
                    })
            });
        if rows.is_none() {
            self.notice = tr(
                "待办状态暂时无法核对，请重新查询。",
                "Couldn’t verify pending tasks. Check again.",
            )
            .into();
        }
        // A missing or invalid snapshot can never reactivate old buttons.
        self.tasks = Some(rows.unwrap_or_default());
        self.pending = None;
    }
    pub fn record_action(&mut self, turn: u32, stage: &str, result: &str) {
        let kind = match stage {
            "window_close" => tr("关闭窗口", "Close window"),
            "window_minimize" => tr("最小化窗口", "Minimize window"),
            "window_maximize" => tr("最大化窗口", "Maximize window"),
            "invoke" => tr("调用控件", "Activate control"),
            "click" => tr("单击", "Click"),
            "double_click" => tr("双击", "Double-click"),
            "right_click" => tr("右键单击", "Right-click"),
            "move" => tr("移动指针", "Move pointer"),
            "drag" => tr("拖动", "Drag"),
            "wheel" => tr("滚动", "Scroll"),
            "press" => tr("按键", "Key press"),
            "hotkey" => tr("快捷键", "Shortcut"),
            "type" | "insert" => tr("输入文字", "Type text"),
            _ => tr("桌面操作", "Desktop action"),
        };
        let (status, uncertain) = match result {
            "verified:closed" => (tr("已核实窗口关闭", "Closed and verified"), false),
            "verified:maximized" => (tr("已核实窗口最大化", "Maximized and verified"), false),
            "verified:minimized" => (tr("已核实窗口最小化", "Minimized and verified"), false),
            "verified" => (tr("已发送，效果未核实", "Sent, effect unverified"), false),
            "not_executed" | "not_executed:target_gone" => (tr("未执行", "Not executed"), true),
            _ => (
                tr("结果不明，请核对", "Unknown outcome. Check again."),
                true,
            ),
        };
        let serial = self.receipts.front().map_or(1, |r| r.serial + 1);
        self.receipts.truncate(7);
        self.receipts.push_front(ActionReceipt {
            serial,
            turn,
            kind,
            status,
            uncertain,
        });
    }
    pub fn reset(&mut self) {
        *self = Self {
            mode: "mode_auto",
            pace: "pace_normal",
            session: self.session.wrapping_add(1),
            ..Self::default()
        };
    }
    pub fn has_pending(&self) -> bool {
        self.pending.is_some()
            || self
                .tasks
                .as_ref()
                .is_some_and(|rows| rows.iter().any(|r| r.resumable))
    }
    pub fn mode_locked(&self) -> bool {
        self.switching
            || self.inflight > 0
            || self.resolving.is_some()
            || self.review.is_some()
            || self.configuring
            || self.blocked
    }
    fn duplicate(&self, source: Origin, text: &str, time: f64) -> bool {
        let Some((old, prior, then)) = &self.last else {
            return false;
        };
        if source == *old || time - *then > 2500. || time < *then {
            return false;
        }
        let normalize = |s: &str| {
            s.trim_end_matches(['。', '!', '！', '.'])
                .split_whitespace()
                .collect::<String>()
                .to_lowercase()
        };
        normalize(text) == normalize(prior)
    }
}

fn next_text_notice() -> &'static str {
    tr(
        "下一条回复仅显示文字，不合成语音。",
        "The next reply will be text only. No speech will be generated.",
    )
}

impl AppState {
    pub fn clear_voice(self) {
        self.input.update(|s| {
            // A partial/final event can never reopen a retired utterance.
            s.retired = true;
            s.held = false;
        });
        self.partial.set(String::new());
        action("discard", "");
    }
    pub fn notice(self, text: &str) {
        self.input.update(|s| s.notice = text.to_string());
    }
    pub fn sound_on(self, on: bool) {
        self.silence();
        if !on {
            self.input.update(|s| {
                s.once = false;
                s.bookmark = None;
                // Do not resume the tail of a previously muted stream.
                for turn in self.messages.with_untracked(|rows| {
                    rows.iter()
                        .filter(|l| l.user)
                        .map(|q| q.turn)
                        .collect::<Vec<_>>()
                }) {
                    s.muted_turns.insert(turn);
                }
            });
        }
        self.sound.set(on);
    }
    pub fn read_on(self) {
        if !self.sound.get_untracked() || self.input.with_untracked(|s| s.blocked) {
            return self.notice(tr(
                "播报已关闭，请先手动开启。",
                "Turn voice playback on first.",
            ));
        }
        let Some((turn, index)) = self.input.with_untracked(|s| s.bookmark) else {
            return self.notice(tr(
                "未找到上次被打断的句子。",
                "Couldn’t find the last interrupted sentence.",
            ));
        };
        if !self.may_speak(turn) {
            self.input.update(|s| s.bookmark = None);
            return self.notice(tr(
                "这条回复仅显示文字，已跳过朗读。",
                "This reply is text only. Playback skipped.",
            ));
        }
        let body = self.messages.with_untracked(|lines| {
            lines
                .iter()
                .find(|q| {
                    q.turn == turn && !q.user && q.receipt.is_none() && !q.failed && !q.pending
                })
                .map(|q| q.text.clone())
        });
        let Some(body) = body else {
            return self.notice(tr(
                "上条回复还不完整，请等文字显示完再接读。",
                "Wait for the previous reply to finish before resuming playback.",
            ));
        };
        self.silence();
        self.input.update(|s| s.bookmark = None);
        action(
            "read-on",
            &json!({"turn":turn,"index":index,"body":body}).to_string(),
        );
        self.notice(tr(
            "从上次被打断的短句开头接读，使用本次会话中的回复。",
            "Resuming at the start of the interrupted sentence in this session.",
        ));
    }
    pub fn may_speak(self, turn: u32) -> bool {
        self.sound.get_untracked()
            && !self.standby.get_untracked()
            && self
                .input
                .with_untracked(|s| !s.blocked && !s.muted_turns.contains(&turn))
    }
    pub fn local_only(self, turn: u32) {
        self.input.update(|s| {
            s.muted_turns.insert(turn);
            s.notice = tr("窗口清单可能含后台标题，仅显示文字，不发送给语音服务。", "The window list may include background titles. It stays in text and won’t be sent to the speech service.").into();
        });
    }
    pub fn bind_output(self, turn: u32, text: &str) {
        if self.testing.get_untracked() {
            return;
        }
        let mode = reply_mode(text);
        if mode == "session" {
            self.sound_on(false);
        }
        self.input.update(|s| {
            if s.once && s.notice == next_text_notice() {
                s.notice.clear();
            }
            s.bind_voice(turn, &mode, self.sound.get_untracked());
        });
    }
    pub fn speech_started(self) {
        self.input.update(|s| {
            s.retired = false;
            s.held = false;
        });
    }
    pub fn provisional(self, text: String) {
        if self.standby.get_untracked() || self.input.with_untracked(|s| s.blocked) {
            return;
        }
        if !text.is_empty() {
            if self.input.with_untracked(|s| s.retired) {
                return;
            }
            if self.running.get_untracked() == "running"
                && hold_input(&text)
                && self
                    .input
                    .with_untracked(|s| !s.dictate && !s.held && !s.retired)
            {
                self.input.update(|s| s.held = true);
                self.request_control("pause");
                self.notice(tr(
                    "听到暂停要求，已请求暂停，等你说完。",
                    "Pause requested. Listening for the rest of your instruction.",
                ));
            }
        }
        self.partial.set(text);
    }
    pub fn recover(self, message: String) {
        let partial = self.partial.get_untracked();
        if !partial.is_empty() && self.input.with_untracked(|s| !s.retired) {
            self.input.update(|s| s.append(&partial));
        }
        self.input.update(|s| s.dictate = false);
        self.clear_voice();
        self.error.set(message);
    }
    pub fn dictate(self, enabled: bool) {
        if enabled
            && (self.mic.get_untracked() != "listening" || self.running.get_untracked() != "idle")
        {
            return self.notice(tr(
                "请在任务空闲时开启麦克风，再开始听写。",
                "Wait until the task is idle, then turn on the mic to start dictating.",
            ));
        }
        self.clear_voice();
        self.silence();
        self.input.update(|s| {
            s.dictate = enabled;
            s.notice = if enabled {
                String::new()
            } else {
                tr(
                    "已结束听写，草稿未发送。",
                    "Dictation ended. Your draft hasn’t been sent.",
                )
                .into()
            };
        });
    }
    // Preserve in-flight typed edits. A denied native submission must
    // leave the original text and selection intact.
    pub fn send_draft(self) {
        if self.input.with_untracked(|s| s.submitting) {
            return;
        }
        self.submit_input(self.composer.get_untracked(), Origin::Typed);
    }
    pub fn submit_input(self, text: String, source: Origin) {
        let typed = source == Origin::Typed;
        let voice = source == Origin::Speech;
        let check = source == Origin::Check;
        if !self.live.get_untracked()
            || self.busy.get_untracked()
            || self.testing.get_untracked() != check
            || self.input.with_untracked(|s| s.blocked)
        {
            return;
        }
        let text = text.trim().to_owned();
        if text.is_empty() {
            return;
        }
        if typed {
            self.clear_voice();
        }
        let held = self.input.with_untracked(|s| s.held);
        if voice {
            let retired = self.input.with_untracked(|s| s.retired);
            self.input.update(|s| {
                s.retired = true;
                s.held = false;
            });
            if retired {
                return;
            }
        }
        let op = if check {
            String::new()
        } else {
            command(&text, self.running.get_untracked() != "idle")
        };
        if voice && self.input.with_untracked(|s| s.dictate) {
            if op == "dictate-end" {
                self.dictate(false);
            } else if op == "stop-dictation" {
                self.dictate(false);
                self.ctrl("stop");
            } else {
                self.input.update(|s| s.append(&text));
            }
            return;
        }
        if !check {
            self.silence();
            if self.local_action(&op, voice) {
                if typed {
                    self.composer.set(String::new());
                }
                return;
            }
            if self.input.with_untracked(|s| s.configuring) {
                if voice {
                    self.input.update(|s| s.append(&text));
                }
                return self.notice(tr(
                    "正在更新操作方式，本条未发送。",
                    "Changing control mode. This message wasn’t sent.",
                ));
            }
            if self
                .input
                .with_untracked(|s| s.duplicate(source, &text, js_sys::Date::now()))
            {
                if voice {
                    self.input.update(|s| s.append(&text));
                }
                self.input.update(|s| s.last = None);
                return self
                    .notice(tr("语音和键盘内容相同，已保留第二条，未重复执行。确需再做请重新发送。", "The spoken and typed messages match. The second was kept but not executed again. Resend it to repeat the action."));
            }
            if !held && hold_input(&text) && self.running.get_untracked() == "running" {
                self.request_control("pause");
            }
            if reply_mode(&text) == "session" {
                self.sound_on(false);
            }
            self.input.update(|s| {
                s.inflight += 1;
                s.last = Some((source, text.clone(), js_sys::Date::now()));
                if typed {
                    s.submitting = true;
                }
            });
        }
        let (session, revision) = self.input.with_untracked(|s| (s.session, s.revision));
        self.error.set(String::new());
        spawn_local(async move {
            let args = if voice {
                json!([text, "voice"])
            } else {
                json!([text])
            };
            let res = call::<Value>("LocalSubmit", args).await;
            if self.input.with_untracked(|s| s.session != session) {
                return;
            }
            if !check {
                self.input
                    .update(|s| s.inflight = s.inflight.saturating_sub(1));
            }
            if typed {
                self.input.update(|s| s.submitting = false);
                if res.is_ok() && self.input.with_untracked(|s| s.revision == revision) {
                    self.composer.set(String::new());
                }
            }
            if let Err(msg) = res {
                if check {
                    action("failed", "");
                }
                if voice && !self.input.with_untracked(|s| s.blocked) {
                    self.input.update(|s| s.append(&text));
                }
                self.input.update(|s| {
                    if s.last
                        .as_ref()
                        .is_some_and(|(o, q, _)| *o == source && *q == text)
                    {
                        s.last = None;
                    }
                });
                self.error.set(msg);
            }
        });
    }
    fn local_action(self, op: &str, voice: bool) -> bool {
        let idle = self.running.get_untracked() == "idle";
        match op {
            "exit" => self.end(),
            "mute" => self.toggle_mic(false),
            "quiet" => {}
            "stop" => self.ctrl("stop"),
            "wake" => self.wake(),
            "resume" if self.standby.get_untracked() => self.wake(),
            _ if self.standby.get_untracked() => {}
            "standby" => self.rest(true),
            "halt" => self.halt(),
            "text-all" => {
                self.sound_on(false);
                self.notice(tr("本次会话仅显示文字。已停止本机播报，已发出的合成请求可能仍在处理。", "Text only for this session. Playback has stopped. Speech requests already sent may still be processing."));
            }
            "text-next" => {
                self.input.update(|s| s.once = true);
                self.notice(next_text_notice());
            }
            "read-on" => self.read_on(),
            "takeover" | "pause" => {
                self.ctrl("pause");
            }
            "resume" if self.input.with_untracked(|s| s.review.is_some()) => self.notice(tr(
                "请在待确认栏核对这一步并点击确认。",
                "Review this step in the approval panel and click Approve this step.",
            )),
            "resume" if voice && self.input.with_untracked(|s| s.keyboard) => self.notice(tr(
                "启用了键盘确认，请使用键盘或确认按钮。",
                "Keyboard approval is on. Use your keyboard or the approval button.",
            )),
            "resume" if !voice && !idle => self.ctrl("resume"),
            "dictate" => self.dictate(true),
            "dictate-end" => self.dictate(false),
            "keyboard" => {
                if self.running.get_untracked() == "running" {
                    self.ctrl("pause");
                }
                self.preference("keyboard_only")
            }
            "clear-marks" => self.request_control("clear_marks"),
            _ => return false,
        }
        true
    }
    pub fn toggle_mic(self, on: bool) {
        if !on {
            let partial = self.partial.get_untracked();
            self.input.update(|s| {
                s.dictate = false;
                if !partial.trim().is_empty() && !s.retired {
                    s.append(&partial);
                    s.notice = tr(
                        "已停麦，未发送的语音片段已存为草稿，请先核对。",
                        "Mic off. Review the unsent transcript in your draft.",
                    )
                    .into();
                }
            });
            self.clear_voice();
        }
        action(if on { "mic" } else { "mute" }, "");
    }
    pub fn apply_halt(self) {
        self.clear_voice();
        self.sound_on(false);
        action("mute", "");
        self.input.update(|s| {
            s.blocked = true;
            s.review = None;
            s.pending = None;
            s.tasks = None;
            s.dictate = false;
            s.once = false;
            s.bookmark = None;
        });
    }
    pub fn halt(self) {
        self.apply_halt();
        self.notice(tr(
            "正在停止本次会话的模型请求与播报…",
            "Stopping model requests and playback for this session…",
        ));
        self.request_control("halt_requests");
    }
    pub fn request_control(self, op: &'static str) {
        if matches!(
            op,
            "pause" | "stop" | "resume" | "standby" | "halt_requests"
        ) {
            self.input.update(|s| s.resolving = None);
        }
        let session = self.input.with_untracked(|s| s.session);
        spawn_local(async move {
            let res = call::<Value>("LocalControl", json!([op])).await;
            if self.input.with_untracked(|s| s.session != session) {
                return;
            }
            match res {
                Ok(_) if op == "wake" => self.standby.set(false),
                Err(msg) => {
                    if op == "standby" {
                        self.standby.set(false);
                    }
                    if op == "halt_requests" {
                        self.notice(tr(
                            "停止请求未获确认，请立即退出会话。",
                            "Couldn’t confirm the stop request. Exit this session immediately.",
                        ));
                    }
                    self.error.set(msg);
                }
                _ => {}
            }
        });
    }
    pub fn preference(self, op: &'static str) {
        if (op.starts_with("mode_") || op.starts_with("pace_"))
            && (self.input.with_untracked(|i| i.mode_locked())
                || self.running.get_untracked() != "idle"
                || self.standby.get_untracked())
        {
            return;
        }
        if self.input.with_untracked(|s| s.configuring || s.blocked) {
            return;
        }
        self.clear_voice();
        self.input.update(|s| s.configuring = true);
        let session = self.input.with_untracked(|s| s.session);
        spawn_local(async move {
            let res = call::<Value>("LocalControl", json!([op])).await;
            if self.input.with_untracked(|s| s.session != session) {
                return;
            }
            self.input.update(|s| {
                s.configuring = false;
                if res.is_ok() {
                    match op {
                        "keyboard_only" | "keyboard_auto" => s.keyboard = op == "keyboard_only",
                        "pace_fast" | "pace_normal" | "pace_slow" => s.pace = op,
                        "mode_auto" | "mode_read" | "mode_review" | "mode_chat" => s.mode = op,
                        _ => (),
                    }
                }
            });
            if let Err(msg) = res {
                self.error.set(msg);
            }
        });
    }
    pub fn switch_task(self, task: Option<&TaskRow>, resume: bool) {
        if !self.live.get_untracked()
            || self.busy.get_untracked()
            || self.standby.get_untracked()
            || self.input.with_untracked(|i| i.mode_locked() || i.dictate)
        {
            return;
        }
        let command = match task {
            None if self.running.get_untracked() == "paused" => "park".to_string(),
            Some(row)
                if self.running.get_untracked() == "idle"
                    && (!resume || self.input.with_untracked(|i| i.mode != "mode_chat"))
                    && row.resumable
                    && self.input.with_untracked(|i| {
                        i.tasks.as_ref().is_some_and(|tasks| tasks.contains(row))
                    }) =>
            {
                let op = if resume {
                    "resume_pending"
                } else {
                    "cancel_pending"
                };
                format!("{op}:{}", row.owner)
            }
            _ => return,
        };
        self.clear_voice();
        self.silence();
        self.input.update(|i| i.switching = true);
        let session = self.input.with_untracked(|i| i.session);
        spawn_local(async move {
            let res = call::<Value>("LocalControl", json!([command])).await;
            if self.input.with_untracked(|i| i.session != session) {
                return;
            }
            self.input.update(|i| i.switching = false);
            if let Err(msg) = res {
                self.error.set(msg)
            }
        });
    }
    pub fn cancel_pending(self, turn: u32) {
        if self
            .input
            .with_untracked(|s| s.blocked || s.pending.as_ref().is_none_or(|(id, _)| *id != turn))
        {
            return;
        }
        self.clear_voice();
        let session = self.input.with_untracked(|s| s.session);
        spawn_local(async move {
            if let Err(msg) =
                call::<Value>("LocalControl", json!([format!("cancel_pending:{turn}")])).await
                && self.input.with_untracked(|s| s.session == session)
            {
                self.error.set(msg);
            }
        })
    }
    pub fn approve(self, token: &str) {
        if !self.live.get_untracked()
            || self.busy.get_untracked()
            || self.standby.get_untracked()
            || self.input.with_untracked(|s| {
                s.blocked || s.approving || s.review.as_ref().is_none_or(|(id, _)| id != token)
            })
        {
            return;
        }
        self.clear_voice();
        self.input.update(|s| s.approving = true);
        let op = format!("approve:{token}");
        let session = self.input.with_untracked(|s| s.session);
        spawn_local(async move {
            let result = call::<Value>("LocalControl", json!([op])).await;
            if self.input.with_untracked(|s| s.session != session) {
                return;
            }
            if let Err(msg) = result {
                self.input.update(|s| s.approving = false);
                self.error.set(msg);
            }
        });
    }
}

impl Interaction {
    fn append(&mut self, s: &str) {
        if !self.scratch.is_empty() {
            self.scratch.push('\n');
        }
        self.scratch.push_str(s);
    }
}

#[cfg(test)]
mod tests {
    use super::Interaction;

    #[test]
    fn single_use_voice_veto_follows_only_an_accepted_amendment() {
        let mut io = Interaction::default();
        io.bind_voice(1, "", true);
        io.bind_voice(2, "once", true); // Independent question.
        io.bind_voice(3, "", true);
        assert!(!io.link_voice(1, 3));
        assert!(!io.muted_turns.contains(&1));
        io.bind_voice(4, "once", true);
        assert!(io.link_voice(1, 4));
        assert!(io.muted_turns.contains(&1));
        assert!(io.muted_turns.contains(&4));
        assert!(!io.link_voice(3, 4));
        io.bind_voice(5, "", true);
        assert!(!io.muted_turns.contains(&5));
        io.reset();
        assert!(!io.link_voice(1, 2));
        assert!(io.muted_turns.is_empty());
    }

    #[test]
    fn explicit_next_reply_mute_can_link_but_unrelated_mute_cannot() {
        let mut io = Interaction::default();
        io.bind_voice(2, "", false);
        assert!(!io.link_voice(1, 2));
        io.once = true;
        io.bind_voice(3, "", true);
        assert!(io.link_voice(1, 3));
        assert!(!io.once);
    }
}

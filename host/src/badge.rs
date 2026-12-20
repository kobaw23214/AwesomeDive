// Gestures and visual state are independent of the private display snapshot.
// A caption cannot supply an action, screen contents or device grants.
use crate::{INVALID, Result};
use serde_json::{Value, json};

#[derive(Clone, Default, PartialEq, Eq)]
pub struct Indicator {
    pub mic: bool,
    pub state: String,
}
impl Indicator {
    pub fn parse(mic: &Value, state: &Value) -> Result<Self> {
        let mic = mic.as_bool().ok_or(INVALID)?;
        let state = state.as_str().ok_or(INVALID)?;
        if !matches!(
            state,
            "idle" | "listening" | "thinking" | "talking" | "working" | "paused"
        ) || (state == "listening" && !mic)
        {
            return Err(INVALID.into());
        }
        Ok(Self {
            mic,
            state: state.into(),
        })
    }
    pub fn message(&self, dark: bool, expanded: bool) -> Value {
        json!({"cmd":"badge","dark":dark,"mic":self.mic,"expanded":expanded,
               "state": if self.state.is_empty() {"idle"} else {&self.state}})
    }
}

#[cfg(windows)]
pub fn monitor(
    window: tauri::WebviewWindow,
    worker: std::sync::Weak<crate::pipe::Worker>,
    live: std::sync::Arc<std::sync::atomic::AtomicBool>,
    display: std::sync::Arc<std::sync::Mutex<crate::transcript::Transcript>>,
) -> Result<()> {
    use crate::{app, session::Shared};
    use std::{sync::atomic::Ordering, thread, time::Duration};
    use tauri::{Emitter, Manager};
    thread::Builder::new()
        .name("local-badge".into())
        .spawn(move || {
            let host = window.state::<Shared>();
            let open =
                || window.is_visible().unwrap_or(false) && !window.is_minimized().unwrap_or(false);
            let mut draining = false;
            loop {
                thread::sleep(Duration::from_millis(if draining { 12 } else { 200 }));
                if !live.load(Ordering::Acquire) {
                    break;
                }
                let Some(worker) = worker.upgrade() else {
                    break;
                };
                let (dark, status) = {
                    let Ok(current) = host.try_lock() else {
                        continue;
                    };
                    let Some(status) = current.indicator() else {
                        break;
                    };
                    status
                };
                // The pipe is serial. Never hold the application lock behind an
                // observation or action; the user must still be able to stop it.
                let expanded = open();
                let mut packet = status.message(dark, expanded);
                draining = display
                    .lock()
                    .is_ok_and(|mut transcript| transcript.fill(&mut packet));
                let Ok(reply) = worker.request(packet) else {
                    worker.shutdown();
                    break;
                };
                let Some(gesture) = reply["gesture"].as_str().filter(|s| !s.is_empty()) else {
                    continue;
                };
                let Ok(mut current) = host.lock() else { break };
                if !live.load(Ordering::Acquire) {
                    break;
                }
                if current.indicator().as_ref().map(|p| &p.1) != Some(&status) || expanded != open()
                {
                    continue;
                }
                match gesture {
                    "toggle" if expanded => {
                        let _ = window.hide();
                    }
                    "toggle" => app::show(&window),
                    "mic" if status.mic => {
                        let _ = window.emit("local:badge", "mic-off");
                    }
                    "mic" => {
                        // WebView2 can prompt for permission only on a visible page.
                        app::show(&window);
                        current.fold_after_permission(!expanded);
                        let _ = window.emit("local:badge", "mic-on");
                    }
                    _ => {}
                }
            }
        })
        .map(|_| ())
        .map_err(|_| "无法启动本机悬浮图标。".to_string())
}

// Fixed synthetic dialogue for --check-ui. Only booleans and row counts
// leave the worker. Never exercise the microphone, model or capture path.
#[cfg(windows)]
pub fn check_dialogue(worker: &crate::pipe::Worker) -> Result<Value> {
    use crate::transcript::Transcript;
    use awesome_engine::Event;
    let mut view = Transcript::default();
    let mut check = |turn: i64, kind: &str, text: &str, expanded: bool| -> Result<Value> {
        if !kind.is_empty() {
            view.accept(&Event {
                kind: kind.into(),
                turn,
                text: text.into(),
                ..Default::default()
            });
        }
        let mut packet = Indicator::default().message(true, expanded);
        view.fill(&mut packet);
        worker.request(packet)
    };
    let user = check(1, "user", "悬浮对话测试", false)?;
    let partial = check(1, "delta", "正在", false)?;
    let reply = check(1, "answer", "**显示正常**", false)?;
    let second = check(2, "user", "第二条测试提问", false)?;
    let _ = check(2, "answer", "第二条回复", false)?;
    let third = check(3, "user", "第三条测试提问", false)?;
    let _ = check(3, "answer", "第三条回复", false)?;
    let hidden = check(3, "", "", true)?;
    let restored = check(3, "", "", false)?;
    // Allow the newest-turn animation to settle before the freeze check.
    std::thread::sleep(std::time::Duration::from_millis(300));
    let probe = worker.request(json!({"cmd":"check_overlay"}))?;
    let pending = check(3, "pending", "等待你选择", false)?;
    let cleared = check(3, "pending", "", false)?;
    let _ = check(4, "user", "静默回执测试", false)?;
    view.accept(&Event {
        kind: "answer".into(),
        turn: 4,
        text: "已核对".into(),
        quiet: true,
        ..Default::default()
    });
    let mut quiet = Indicator::default().message(true, false);
    view.fill(&mut quiet);
    let quiet = worker.request(quiet)?;
    Ok(json!({
        "pending":pending["pending_visible"]==true && cleared["pending_visible"]==false,
        "protected_hold":probe["held"]==true,
        "capture_hide_restore":probe["hidden"]==true && probe["restored"]==true,
        "quiet_receipt":quiet["reply_visible"]==false && quiet["history_count"]==8,
        "user":user["preview"]==true && user["history_count"]==1,
        "draft":partial["reply_visible"]==true && partial["history_count"]==1,
        "reply":reply["reply_visible"]==true && reply["history_count"]==2,
        "two_turns": user["preview_turns"]==1 && second["preview_turns"]==2 && third["preview_turns"]==2,
        "hidden":hidden["preview"]==false && hidden["preview_turns"]==0,
        "restored":restored["reply_visible"]==true && restored["history_count"]==6 && restored["preview_turns"]==2
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn boot_is_muted_and_only_status_can_be_set() {
        assert_eq!(
            Indicator::default().message(true, false),
            json!({"cmd":"badge","dark":true,"mic":false,"expanded":false,"state":"idle"})
        );
        for s in ["mic", "toggle", "quit", "listening"] {
            assert!(Indicator::parse(&json!(false), &json!(s)).is_err());
        }
        assert!(Indicator::parse(&json!(true), &json!("working")).is_ok());
    }
}

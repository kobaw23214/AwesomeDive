// The renderer cannot write to either pipe. A dispatch receives one correlated
// receipt, including when a model is interrupted. We never retry an input.
use crate::{Result, os};
use awesome_engine::{Action, Desktop, Observation, Receipt};
use serde_json::{Value, json};
use std::{
    io::{BufRead, BufReader, Read, Write},
    path::Path,
    process::{Child, ChildStdin, ChildStdout, Command, Stdio},
    sync::{Arc, Mutex, mpsc},
    time::{Duration, Instant},
};

pub const DISCONNECTED: &str = "本机组件未响应或已停止，未重发任何操作。";
pub fn spawn(path: &Path, args: &[&str]) -> Result<Child> {
    spawn_with_language(path, args, None)
}
fn spawn_with_language(
    path: &Path,
    args: &[&str],
    language: Option<crate::locale::Language>,
) -> Result<Child> {
    if !path.symlink_metadata().is_ok_and(|m| m.is_file()) {
        return Err(DISCONNECTED.into());
    }
    let mut c = Command::new(path);
    if let Some(language) = language {
        c.env("AWESOMEDIVE_UI_LANG", language.tag());
    }
    if path
        .file_name()
        .is_some_and(|s| s == "awesomedive-voice.exe")
    {
        c.env("RAYON_NUM_THREADS", "6");
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        c.creation_flags(0x08000000);
    }
    c.args(args)
        .current_dir(path.parent().ok_or(DISCONNECTED)?)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|_| DISCONNECTED.into())
}
pub fn read(r: &mut BufReader<ChildStdout>, limit: u64) -> Result<Value> {
    let mut raw = vec![];
    if r.take(limit + 1).read_until(b'\n', &mut raw).is_err()
        || raw.last() != Some(&b'\n')
        || raw.len() > limit as usize
    {
        return Err(DISCONNECTED.into());
    }
    serde_json::from_slice(raw.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&raw))
        .map_err(|_| DISCONNECTED.into())
}
pub fn send(input: &mut ChildStdin, msg: &Value) -> Result<()> {
    let mut raw = serde_json::to_vec(msg).map_err(|_| DISCONNECTED)?;
    raw.push(b'\n');
    if raw.len() > 16384 {
        return Err(DISCONNECTED.into());
    }
    input
        .write_all(&raw)
        .and_then(|_| input.flush())
        .map_err(|_| DISCONNECTED.into())
}
struct Channel {
    seq: u64,
    stdin: ChildStdin,
    stdout: BufReader<ChildStdout>,
}
pub type AfterRead = Box<dyn FnOnce() -> Result<()> + Send>;
pub fn no_panel(_: bool) -> Result<AfterRead> {
    Ok(Box::new(|| Ok(())))
}
pub struct Worker {
    child: Arc<Mutex<Child>>,
    pipe: Mutex<Channel>,
    watchdog: mpsc::Sender<Option<Instant>>,
    local: bool,
    before_read: Box<dyn Fn(bool) -> Result<AfterRead> + Send + Sync>,
}
impl Worker {
    pub fn open(
        local: bool,
        language: crate::locale::Language,
        before_read: impl Fn(bool) -> Result<AfterRead> + Send + Sync + 'static,
    ) -> Result<Arc<Self>> {
        let path = os::app_dir()?.join("worker").join("Pogo.WindowsClient.exe");
        let mut c = spawn_with_language(
            &path,
            &[if local { "--local-worker" } else { "--worker" }],
            Some(language),
        )?;
        let ch = Channel {
            seq: 0,
            stdin: c.stdin.take().unwrap(),
            stdout: BufReader::new(c.stdout.take().unwrap()),
        };
        // One watchdog per pipe. The badge polls on the same serial channel;
        // a long conversation must not create a fresh thread on every poll.
        let child = Arc::new(Mutex::new(c));
        let handle = child.clone();
        let (watchdog, rx) = mpsc::channel::<Option<Instant>>();
        std::thread::spawn(move || {
            while let Ok(Some(deadline)) = rx.recv() {
                match rx.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
                    Ok(None) => {}
                    Err(mpsc::RecvTimeoutError::Disconnected) => break,
                    _ => {
                        let _ = handle.lock().unwrap().kill();
                        break;
                    }
                }
            }
        });
        Ok(Arc::new(Self {
            child,
            watchdog,
            pipe: Mutex::new(ch),
            local,
            before_read: Box::new(before_read),
        }))
    }
    pub fn pid(&self) -> u32 {
        self.child.lock().unwrap().id()
    }
    pub fn alive(&self) -> bool {
        matches!(self.child.lock().unwrap().try_wait(), Ok(None))
    }
    pub fn shutdown(&self) {
        if !self.local && self.alive() {
            let _ = self.request(json!({"cmd":"shutdown"}));
            for _ in 0..75 {
                if !self.alive() {
                    return;
                }
                std::thread::sleep(Duration::from_millis(40));
            }
        }
        let mut c = self.child.lock().unwrap();
        if matches!(c.try_wait(), Ok(None)) {
            let _ = c.kill();
        }
        let _ = c.wait();
    }
    pub fn request(&self, mut msg: Value) -> Result<Value> {
        let mut ch = self.pipe.lock().map_err(|_| DISCONNECTED)?;
        if !self.alive() {
            return Err(DISCONNECTED.into());
        }
        ch.seq += 1;
        let id = if self.local {
            json!(ch.seq)
        } else {
            json!(ch.seq.to_string())
        };
        msg["id"] = id.clone();
        let timeout = match msg["cmd"].as_str() {
            Some("shutdown") => 1600,
            _ if self.local || ch.seq == 1 => 15000,
            _ => 5000,
        };
        self.watchdog
            .send(Some(Instant::now() + Duration::from_millis(timeout)))
            .map_err(|_| DISCONNECTED)?;
        let res = send(&mut ch.stdin, &msg)
            .and_then(|_| read(&mut ch.stdout, if self.local { 6 << 20 } else { 256 << 10 }));
        let _ = self.watchdog.send(None);
        let mut r = match res {
            Ok(v) if v["id"] == id => v,
            _ => {
                let _ = self.child.lock().unwrap().kill();
                return Err(DISCONNECTED.into());
            }
        };
        if self.local {
            if r["ok"] != true {
                return Err("当前桌面无法读取或操作，请核对窗口。".into());
            }
            return Ok(r);
        }
        if let Some(e) = r["error"].as_str().filter(|v| !v.is_empty()) {
            if e.chars().count() <= 130 && !e.chars().any(char::is_control) {
                return Err(e.into());
            }
            return Err(DISCONNECTED.into());
        }
        let mut s = r["state"].take();
        filter_state(&mut s)?;
        Ok(s)
    }
}
impl Drop for Worker {
    fn drop(&mut self) {
        self.shutdown();
    }
}
fn filter_state(st: &mut Value) -> Result<()> {
    let allowed = "phase paired server name device code fingerprint message hotkey interactive high_integrity foreground_access desktop_overview desktop_fusion management_online control_active pending agent run capabilities control visual events";
    st.as_object_mut()
        .ok_or(DISCONNECTED)?
        .retain(|k, _| allowed.split_ascii_whitespace().any(|x| x == k));
    if let Some(items) = st["events"].as_array_mut() {
        for item in items.iter_mut() {
            item.as_object_mut()
                .ok_or(DISCONNECTED)?
                .retain(|k, _| matches!(k.as_str(), "at" | "title" | "kind" | "detail"))
        }
    }
    if !matches!(
        st["phase"].as_str(),
        Some(
            "idle"
                | "pairing"
                | "connecting"
                | "reconnecting"
                | "online"
                | "locked"
                | "authorizing"
                | "active"
                | "paused"
                | "stopping"
                | "error"
        )
    ) {
        return Err(DISCONNECTED.into());
    }
    if st["phase"] != "pairing" {
        st["code"] = json!("")
    }
    Ok(())
}
impl Desktop for Worker {
    fn observe(&self, task: &str, control: bool) -> Result<Observation> {
        let after = (self.before_read)(control)?;
        let mut r = self.request(json!({"cmd":"observe","task":task,"control":control}))?;
        after()?;
        serde_json::from_value(r["observation"].take()).map_err(|_| DISCONNECTED.into())
    }
    fn act(&self, _: &str, id: &str, action: &Action) -> Result<Receipt> {
        let mut r = self.request(json!({"cmd":"act","observation":id,"op":action}))?;
        serde_json::from_value(r["receipt"].take()).map_err(|_| DISCONNECTED.into())
    }
    fn annotate(&self, observation: &str, marks: &[awesome_engine::Mark]) -> Result<()> {
        if marks
            .iter()
            .any(|m| m.text != crate::transcript::clean(&m.text) || m.text.contains(['\n', '\r']))
        {
            return Err(crate::INVALID.into());
        }
        self.request(json!({"cmd":"annotate","observation":observation,"marks":marks}))?;
        Ok(())
    }
    fn erase_marks(&self, observation: &str, id: Option<&str>, part: &str) -> Result<()> {
        if !matches!(part, "ring" | "label" | "both") || id == Some("all") {
            return Err(crate::INVALID.into());
        }
        let receipt = self.request(json!({"cmd":"clear_marks","observation":observation,
            "mark":id.unwrap_or("all"),"part":part}))?;
        if receipt["erased"] != true {
            return Err("无法核实标注是否已移除。".into());
        }
        Ok(())
    }
    fn clear_marks(&self, mark: Option<&str>) -> Result<()> {
        let mut m = json!({"cmd":"clear_marks"});
        if let Some(key) = mark {
            m["mark"] = key.into();
        }
        self.request(m)?;
        Ok(())
    }
    fn inventory(&self, task: &str, scope: &str) -> Result<Observation> {
        if !matches!(scope, "windows" | "tabs" | "folders") {
            return Err(DISCONNECTED.into());
        }
        let after = (self.before_read)(false)?;
        let mut r =
            self.request(json!({"cmd":"observe","task":task,"control":false,"inventory":scope}))?;
        after()?;
        serde_json::from_value(r["observation"].take()).map_err(|_| DISCONNECTED.into())
    }
    fn release(&self, task: &str) {
        let _ = self.request(json!({"cmd":"release","task":task}));
    }
}
/// Self-test deliberately has no real desktop on the other end.
pub struct NoDesktop;
impl Desktop for NoDesktop {
    fn observe(&self, _: &str, _: bool) -> Result<Observation> {
        Err("语音自测不能读屏。".into())
    }
    fn act(&self, _: &str, _: &str, _: &Action) -> Result<Receipt> {
        Err("语音自测不能操作桌面。".into())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn status_does_not_expose_extra_fields() {
        let mut s = json!({"phase":"idle","code":"1234","credential":"no","events":[{"image":"secret","at":2}]});
        filter_state(&mut s).unwrap();
        assert_eq!(s, json!({"phase":"idle","code":"","events":[{"at":2}]}));
        assert!(filter_state(&mut json!({"phase":"unexpected"})).is_err())
    }
}

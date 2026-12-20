use crate::{
    INVALID, Result, os, pipe,
    speech_api::{Endpoint, Queue},
};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use std::{
    io::BufReader,
    process::{Child, ChildStdin},
    sync::{Arc, Mutex, Weak},
    time::{Duration, Instant},
};
pub const EN_PREVIEW: &str = "Take your time. Let me know when you are ready to continue.";
pub const PREVIEW: &str = "好，先停在这里。你慢慢看，想继续了就告诉我。";
const FAILED: &str = "本机 Qwen3-TTS 合成失败，请检查模型文件和可用内存。";
pub(crate) type SendEvent = Arc<dyn Fn(Value) + Send + Sync>;
pub fn validate(id: &str, req: &Value, preview: bool) -> Result<()> {
    let text = req["text"].as_str().ok_or(INVALID)?;
    if req.as_object().map(|v| v.len()) != Some(4)
        || id.is_empty()
        || id.len() > 96
        || id.chars().any(char::is_control)
        || !matches!(
            req["voice"].as_str(),
            Some("serena" | "vivian" | "uncle_fu" | "dylan" | "eric")
        )
        || !matches!(
            req["style"].as_str(),
            Some("natural" | "warm" | "bright" | "calm")
        )
        || !(0.75..=1.35).contains(&req["rate"].as_f64().ok_or(INVALID)?)
        || text.trim().is_empty()
        || text.chars().count() > 128
        || text.contains("<|")
        || text.chars().any(char::is_control)
        || preview && !matches!(text, PREVIEW | EN_PREVIEW)
    {
        return Err(INVALID.into());
    }
    Ok(())
}
// The only internal command is a silent inference on a constant phrase.
// Real playback requests always carry their own reply sink: a warm-up or a
// previous local session must never receive a new session's PCM or metrics.
const WARM: &str = "#warm";
struct Ticket {
    key: String,
    deadline: Instant,
    at: Instant,
    send: SendEvent,
}
#[derive(Clone)]
enum Heat {
    Cold,
    Warming,
    Ready { ms: u64, backend: String },
}
impl Heat {
    fn status(&self) -> Value {
        match self {
            Self::Cold => json!({"warm":"idle"}),
            Self::Warming => json!({"warm":"loading"}),
            Self::Ready { ms, backend } => json!({"warm":"ready","ms":ms,"backend":backend}),
        }
    }
}
struct Renderer {
    child: Child,
    stdin: ChildStdin,
    queue: std::collections::VecDeque<Ticket>,
    heat: Heat,
    generation: u64,
}
impl Drop for Renderer {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}
#[derive(Default)]
pub struct Speech {
    renderer: Option<Renderer>,
    endpoint: Option<Endpoint>,
    api: Option<Queue>,
    next: u64,
}
pub type Shared = Arc<Mutex<Speech>>;
impl Speech {
    pub fn configure(&mut self, endpoint: Option<Endpoint>) {
        if self.endpoint != endpoint {
            self.stop();
            self.endpoint = endpoint;
        }
    }
    pub fn stop(&mut self) {
        self.renderer = None;
        self.api = None;
    }
    pub fn status(&self) -> Value {
        if self.endpoint.is_some() {
            return json!({"warm":"ready","backend":"api","ms":0});
        }
        self.renderer
            .as_ref()
            .map(|r| r.heat.status())
            .unwrap_or_else(|| Heat::Cold.status())
    }
    pub fn cancel(&mut self, id: &str) {
        if let Some(api) = &mut self.api {
            return api.cancel(id);
        }
        let Some(r) = self.renderer.as_mut() else {
            return;
        };
        if let Some(t) = r
            .queue
            .iter_mut()
            .find(|t| t.key == id && t.key != WARM && !t.key.is_empty())
        {
            t.key.clear();
            t.deadline = Instant::now() + Duration::from_secs(12);
            if r.queue.iter().all(|t| t.key.is_empty())
                && pipe::send(&mut r.stdin, &json!({"cancel":true})).is_err()
            {
                self.stop();
            }
        }
    }
    pub fn warm(shared: &Shared, send: SendEvent) -> Result<()> {
        Self::enqueue(shared, WARM.to_string(), json!({"warm":true}), send)
    }
    pub fn speak(shared: &Shared, id: String, req: Value, send: SendEvent) -> Result<()> {
        if id == WARM {
            return Err(INVALID.into());
        }
        Self::enqueue(shared, id, req, send)
    }
    fn enqueue(shared: &Shared, id: String, req: Value, send: SendEvent) -> Result<()> {
        let at = Instant::now();
        let mut s = shared.lock().unwrap();
        if let Some(endpoint) = &s.endpoint {
            if id == WARM {
                // API mode is ready for user requests without any background
                // synthesis, local model loading or connectivity check.
                let status = s.status();
                drop(s);
                send(status);
                return Ok(());
            }
            if s.api.is_none() {
                s.api = Some(Queue::start(endpoint.clone())?);
            }
            return s.api.as_mut().unwrap().enqueue(id, req, send);
        }
        if id == WARM
            && let Some(r) = &s.renderer
            && !matches!(r.heat, Heat::Cold)
        {
            let status = r.heat.status();
            drop(s);
            send(status);
            return Ok(());
        }
        if s.renderer.is_none() {
            let dir = os::data_dir()?.join("models/Qwen3-TTS-1.7B-CustomVoice-v1");
            if !dir.join("model.safetensors").is_file() {
                return Err("尚未安装 Qwen3-TTS 本机音色包。".into());
            }
            let mut c = pipe::spawn(
                &os::app_dir()?.join("worker/awesomedive-voice.exe"),
                &[dir.to_str().ok_or(FAILED)?],
            )
            .map_err(|_| FAILED)?;
            let stdin = c.stdin.take().unwrap();
            let stdout = c.stdout.take().unwrap();
            s.next += 1;
            let generation = s.next;
            s.renderer = Some(Renderer {
                child: c,
                stdin,
                queue: Default::default(),
                heat: Heat::Cold,
                generation,
            });
            let weak = Arc::downgrade(shared);
            std::thread::spawn(move || {
                let mut r = BufReader::new(stdout);
                loop {
                    let line = pipe::read(&mut r, 4 << 20);
                    if !Self::deliver(&weak, generation, line) {
                        break;
                    }
                }
            });
            let watcher = Arc::downgrade(shared);
            std::thread::spawn(move || {
                loop {
                    std::thread::sleep(Duration::from_millis(500));
                    let Some(s) = watcher.upgrade() else { break };
                    let mut s = s.lock().unwrap();
                    let Some(r) = s.renderer.as_mut().filter(|r| r.generation == generation) else {
                        break;
                    };
                    if r.queue.iter().any(|t| Instant::now() >= t.deadline) {
                        let _ = r.child.kill();
                        break;
                    }
                }
            });
        }
        let r = s.renderer.as_mut().unwrap();
        let warm = id == WARM;
        if r.queue.len() >= 4 || r.queue.iter().any(|t| t.key == id) {
            return Err("请等待当前语音播放结束。".into());
        }
        if pipe::send(&mut r.stdin, &req).is_err() {
            s.stop();
            return Err(FAILED.into());
        }
        if warm {
            r.heat = Heat::Warming
        }
        r.queue.push_back(Ticket {
            key: id,
            at,
            deadline: at + Duration::from_secs(if warm { 90 } else { 180 }),
            send: send.clone(),
        });
        drop(s);
        if warm {
            send(Heat::Warming.status())
        }
        Ok(())
    }
    fn deliver(weak: &Weak<Mutex<Self>>, generation: u64, msg: Result<Value>) -> bool {
        let Some(shared) = weak.upgrade() else {
            return false;
        };
        let mut s = shared.lock().unwrap();
        let Some(r) = s.renderer.as_mut().filter(|r| r.generation == generation) else {
            return false;
        };
        let Some(t) = r.queue.front() else {
            s.stop();
            return false;
        };
        let Ok(data) = msg else {
            let pending = std::mem::take(&mut r.queue);
            s.stop();
            drop(s);
            for t in pending.into_iter().filter(|t| !t.key.is_empty()) {
                (t.send)(if t.key == WARM {
                    json!({"warm":"error"})
                } else {
                    json!({"id":t.key,"error":FAILED})
                });
            }
            return false;
        };
        let id = t.key.clone();
        let send = t.send.clone();
        let ev = if id == WARM {
            let elapsed = t.at.elapsed().as_millis() as u64;
            let valid = data["warm"] == true && data["done"] == true && !data["pcm"].is_string();
            r.queue.pop_front();
            r.heat = if valid {
                Heat::Ready {
                    ms: elapsed,
                    backend: data["backend"].as_str().unwrap_or("cpu").to_owned(),
                }
            } else {
                Heat::Cold
            };
            if valid {
                r.heat.status()
            } else {
                json!({"warm":"error"})
            }
        } else if data["done"] == true {
            r.queue.pop_front();
            json!({"id":id,"done":true,"elapsed_ms":data["elapsed_ms"],"backend":data["backend"],"first_ms":data["first_pcm_ms"],"load_ms":data["load_ms"],"prefill_ms":data["prefill_ms"],"chunks":data["chunks"],"samples":data["samples"]})
        } else if let Some(p) = data["pcm"].as_str().filter(|p| {
            STANDARD
                .decode(p)
                .is_ok_and(|b| !b.is_empty() && b.len() % 2 == 0)
        }) {
            json!({"id":id,"pcm":p})
        } else {
            r.queue.pop_front();
            json!({"id":id,"error":FAILED})
        };
        drop(s);
        if !id.is_empty() {
            send(ev)
        }
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_known_preview_and_preset() {
        let mut q = json!({"text":PREVIEW,"voice":"serena","style":"natural","rate":1.2});
        assert!(validate("p", &q, true).is_ok());
        q["text"] = json!(EN_PREVIEW);
        assert!(validate("p", &q, true).is_ok());
        q["text"] = json!("其他文字");
        assert!(validate("p", &q, true).is_err());
        assert!(validate("p", &q, false).is_ok());
        q["voice"] = json!("system");
        assert!(validate("p", &q, false).is_err());
    }
}

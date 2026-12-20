use crate::policy::{Checked, PROTOCOL, valid};
use crate::{Config, Event};
use reqwest::{Client, Url};
use serde_json::{Value, json};
use std::time::{Duration, Instant};
use tokio::sync::watch;

const ADDRESS: &str = "请填写有效的 HTTPS 模型地址，HTTP 只支持本机。";
const NETWORK: &str = "无法连接模型服务，请检查网络和模型地址。";
const TIMEOUT: &str = "模型响应超时，没有发送后续操作。";
const MAX_BYTES: usize = 2 << 20;
const MAX_LINE: usize = 256 << 10;

pub struct Model {
    pub config: Config,
    client: Checked<Client>,
}
pub struct Call<'a> {
    pub stage: &'static str,
    pub system: &'static str,
    pub input: Value,
    pub image: &'a str,
    pub max_tokens: u32,
}
impl Call<'_> {
    fn stream(&self) -> bool {
        matches!(self.stage, "inspect" | "chat")
    }
}

fn endpoint(raw: &str) -> Checked<Url> {
    let raw = raw.trim().trim_end_matches('/');
    let mut url = Url::parse(raw).map_err(|_| ADDRESS)?;
    let authority = raw
        .split_once("://")
        .ok_or(ADDRESS)?
        .1
        .split('/')
        .next()
        .ok_or(ADDRESS)?;
    let host = url.host_str().ok_or(ADDRESS)?;
    let local = host.eq_ignore_ascii_case("localhost")
        || host
            .trim_matches(['[', ']'])
            .parse::<std::net::IpAddr>()
            .is_ok_and(|ip| ip.is_loopback());
    if (url.scheme() != "https" && !(url.scheme() == "http" && local))
        || authority.contains('@')
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || raw.contains(['\\', '%'])
        || raw.contains("..")
        || raw.chars().any(|c| c.is_control() || c.is_whitespace())
    {
        return Err(ADDRESS);
    }
    if !url.path().ends_with("/chat/completions") {
        url.set_path(&format!(
            "{}/chat/completions",
            url.path().trim_end_matches('/')
        ));
    }
    Ok(url)
}
fn status_error(code: u16) -> &'static str {
    match code {
        401 | 403 => "模型服务拒绝访问，请检查 API Key 和模型权限。",
        404 => "没有找到模型接口，请检查地址和模型名称。",
        429 => "模型服务繁忙或额度不足，请稍后再试。",
        400 | 422 => "模型不支持本次请求，请检查模型名称、图像支持和思考参数。",
        _ => "模型服务暂时不可用，请稍后再试。",
    }
}
impl Model {
    pub fn new(mut config: Config) -> Self {
        if config.vision_model.is_empty() {
            config.vision_model = config.model.clone();
        }
        // Never forward credentials, frames or user context to redirects.
        let client = Client::builder()
            .connect_timeout(Duration::from_secs(8))
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .retry(reqwest::retry::never())
            .pool_max_idle_per_host(4)
            .pool_idle_timeout(Duration::from_secs(90))
            .build()
            .map_err(|_| NETWORK);
        Self { config, client }
    }

    fn request(&self, q: &Call<'_>) -> Checked<reqwest::Request> {
        let url = endpoint(&self.config.base_url)?;
        let client = self.client.as_ref().map_err(|err| *err)?;
        let model = if q.image.is_empty() {
            &self.config.model
        } else {
            &self.config.vision_model
        };
        if !valid(model, 256) {
            return Err("请先配置有效的模型名称。");
        }
        let key = &self.config.api_key;
        if key.len() > 4096 || !key.bytes().all(|c| c.is_ascii_graphic()) {
            return Err("请核对 API Key 格式。");
        }
        let payload = q.input.to_string();
        let content = if q.image.is_empty() {
            Value::String(payload)
        } else {
            let mime = if q.image.starts_with("/9j/") {
                "jpeg"
            } else {
                "png"
            };
            json!([{"type":"text","text":payload},{"type":"image_url","image_url":{"url":format!("data:image/{mime};base64,{}",q.image)}}])
        };
        let mut body = json!({
            "model":model,"stream":q.stream(),"max_tokens":q.max_tokens,
            "messages":[{"role":"system","content":q.system},{"role":"user","content":content}],
        });
        if q.stream() {
            body["stream_options"] = json!({"include_usage":true});
        } else {
            body["temperature"] = 0.into();
        }
        let host = url.host_str().ok_or(ADDRESS)?;
        if host.ends_with(".aliyuncs.com") || host.ends_with(".aliyun.com") {
            body["enable_thinking"] = self.config.thinking.into();
        }
        let mut req = client.post(url).json(&body);
        if !key.is_empty() {
            req = req.bearer_auth(key);
        }
        if q.stream() {
            req = req.header("Accept", "text/event-stream");
        }
        req.build().map_err(|_| NETWORK)
    }

    /// Cancellable model I/O. Only a fixed failure vocabulary can reach callers.
    pub async fn complete(
        &self,
        turn: i64,
        q: Call<'_>,
        mut cancel: watch::Receiver<()>,
        deadline: Option<Instant>,
        emit: impl Fn(Event) + Sync,
    ) -> Checked<String> {
        let req = self.request(&q)?;
        let client = self.client.as_ref().map_err(|err| *err)?;
        let start = Instant::now();
        let mut limit = Duration::from_secs(if q.stage == "intent" { 6 } else { 25 });
        if let Some(end) = deadline {
            limit = limit.min(end.saturating_duration_since(start));
        }
        if limit.is_zero() {
            return Err(TIMEOUT);
        }
        if !matches!(cancel.has_changed(), Ok(false)) {
            return Err(PROTOCOL);
        }
        let mut output = Output {
            turn,
            key: &self.config.api_key,
            stream: q.stream(),
            stage: q.stage,
            start,
            emit: &emit,
            partial: String::new(),
            sent: 0,
            reasoning: 0,
            usage: Usage::default(),
            done: false,
        };
        let run = async {
            let mut res = client.execute(req).await.map_err(|_| NETWORK)?;
            let code = res.status().as_u16();
            if code != 200 {
                return Err(status_error(code));
            }
            let sse = res
                .headers()
                .get("Content-Type")
                .and_then(|v| v.to_str().ok())
                .and_then(|v| v.split(';').next())
                .is_some_and(|v| v.trim().eq_ignore_ascii_case("text/event-stream"));
            let mut bytes = 0;
            let mut pending = Vec::new();
            'body: while let Some(chunk) = res.chunk().await.map_err(|_| NETWORK)? {
                bytes += chunk.len();
                if bytes > MAX_BYTES {
                    return Err(PROTOCOL);
                }
                if !sse {
                    pending.extend_from_slice(&chunk);
                    continue;
                }
                for part in chunk.split_inclusive(|&c| c == b'\n') {
                    pending.extend_from_slice(part);
                    if pending.len() > MAX_LINE {
                        return Err(PROTOCOL);
                    }
                    if pending.ends_with(b"\n") {
                        let done = output.line(&pending)?;
                        pending.clear();
                        if done {
                            break 'body;
                        }
                    }
                }
            }
            if sse && !pending.is_empty() {
                output.line(&pending)?;
            }
            if !sse {
                output.packet(&pending, false)?;
            }
            output.finish()
        };
        let (outcome, answer) = tokio::select! {
            biased;
            _=cancel.changed()=>("cancelled",Err(PROTOCOL)),
            _=tokio::time::sleep(limit)=>("timeout",Err(TIMEOUT)),
            result=run=>(if result.is_ok(){"ok"}else{"failed"},result),
        };
        let mut metric = Event::new("metric", turn, q.stage, outcome)
            .elapsed(start)
            .count(1);
        if answer.is_ok() {
            metric.output_tokens = output.usage.tokens;
            metric.generation_ms = output.usage.span();
        }
        emit(metric);
        answer
    }
}

#[derive(Default)]
struct Usage {
    tokens: u32,
    first: Option<Instant>,
    last: Option<Instant>,
}
impl Usage {
    fn content(&mut self, now: Instant) {
        self.first.get_or_insert(now);
        self.last = Some(now);
    }
    fn span(&self) -> u64 {
        self.first.zip(self.last).map_or(0, |(a, b)| {
            b.saturating_duration_since(a).as_millis() as u64
        })
    }
}

struct Output<'a> {
    usage: Usage,
    turn: i64,
    key: &'a str,
    stream: bool,
    stage: &'static str,
    start: Instant,
    emit: &'a (dyn Fn(Event) + Sync),
    partial: String,
    sent: usize,
    reasoning: i64,
    done: bool,
}
impl Output<'_> {
    fn line(&mut self, bytes: &[u8]) -> Checked<bool> {
        let s = std::str::from_utf8(bytes).map_err(|_| PROTOCOL)?;
        let Some(data) = s.strip_prefix("data:") else {
            return Ok(false);
        };
        if data.trim() == "[DONE]" {
            return Ok(true);
        }
        self.packet(data.as_bytes(), true)?;
        Ok(false)
    }
    fn packet(&mut self, bytes: &[u8], sse: bool) -> Checked<()> {
        let packet: Value = serde_json::from_slice(bytes).map_err(|_| PROTOCOL)?;
        if packet.get("error").is_some() {
            return Err(PROTOCOL);
        }
        // In streaming mode, the usage-only chunk can follow finish_reason.
        // Never derive token counts from byte, character or chunk counts.
        if let Some(n) = packet["usage"]["completion_tokens"]
            .as_u64()
            .and_then(|v| u32::try_from(v).ok())
        {
            self.usage.tokens = n;
        }
        self.reasoning = self.reasoning.max(
            packet["usage"]["completion_tokens_details"]["reasoning_tokens"]
                .as_i64()
                .unwrap_or(0),
        );
        let choices = packet["choices"].as_array().ok_or(PROTOCOL)?;
        if choices.is_empty() && sse {
            return Ok(());
        }
        if self.done || choices.len() != 1 {
            return Err(PROTOCOL);
        }
        let choice = &choices[0];
        match choice["finish_reason"].as_str() {
            Some("stop") => self.done = true,
            Some("") if sse => (),
            None if sse && choice["finish_reason"].is_null() => (),
            _ => return Err(PROTOCOL),
        }
        let field = &choice[if sse { "delta" } else { "message" }]["content"];
        if field.is_null() {
            return Ok(());
        }
        let text = field.as_str().ok_or(PROTOCOL)?;
        if self.partial.is_empty() && !text.is_empty() {
            (self.emit)(Event::new("timing", self.turn, "ttft", self.stage).elapsed(self.start));
        }
        if !text.is_empty() {
            self.usage.content(Instant::now());
        }
        self.partial.push_str(text);
        self.flush(false);
        Ok(())
    }
    // Buffer a suffix of an echoed key even if split across SSE packets.
    fn flush(&mut self, final_chunk: bool) {
        if !self.stream {
            return;
        }
        let mut text = &self.partial[self.sent..];
        if !final_chunk && !self.key.is_empty() {
            let limit = text
                .rfind(self.key)
                .map_or(text.len(), |i| text.len() - i - self.key.len())
                .min(self.key.len() - 1);
            if let Some(n) = (1..=limit).rev().find(|&i| text.ends_with(&self.key[..i])) {
                text = &text[..text.len() - n];
            }
        }
        if text.is_empty() {
            return;
        }
        self.sent += text.len();
        let redacted = if self.key.is_empty() {
            text.to_owned()
        } else {
            text.replace(self.key, "[已隐藏]")
        };
        (self.emit)(Event::new("delta", self.turn, "", &redacted));
    }
    fn finish(&mut self) -> Checked<String> {
        if !self.done || self.partial.trim().is_empty() {
            return Err(PROTOCOL);
        }
        if self.reasoning > 0 {
            (self.emit)(
                Event::new("timing", self.turn, "reasoning", self.stage).count(self.reasoning),
            );
        }
        self.flush(true);
        let text = self.partial.trim();
        if !self.key.is_empty() && text.contains(self.key) {
            if !self.stream {
                return Err(PROTOCOL);
            }
            Ok(text.replace(self.key, "[已隐藏]"))
        } else {
            Ok(text.into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn output_usage_can_arrive_after_finish() {
        let start = Instant::now();
        let mut out = Output {
            stream: true,
            turn: 1,
            stage: "chat",
            key: "",
            start,
            emit: &|_| {},
            partial: String::new(),
            sent: 0,
            reasoning: 0,
            done: false,
            usage: Usage::default(),
        };
        out.packet(
            br#"{"choices":[{"delta":{"content":"one"},"finish_reason":null}],"usage":null}"#,
            true,
        )
        .unwrap();
        assert_eq!(out.usage.span(), 0);
        out.packet(
            br#"{"choices":[{"delta":{"content":" two"},"finish_reason":"stop"}]}"#,
            true,
        )
        .unwrap();
        out.packet(
            br#"{"choices":[],"usage":{"completion_tokens":23,"prompt_tokens":820}}"#,
            true,
        )
        .unwrap();
        assert_eq!(out.finish().unwrap(), "one two");
        assert_eq!(out.usage.tokens, 23);
        let mut usage = Usage::default();
        usage.content(start);
        usage.content(start + Duration::from_millis(840));
        assert_eq!(usage.span(), 840);
        let model = Model::new(Config {
            model: "test".into(),
            base_url: "http://localhost/v1".into(),
            ..Config::default()
        });
        let req = model
            .request(&Call {
                stage: "chat",
                system: "test",
                input: json!({}),
                image: "",
                max_tokens: 48,
            })
            .unwrap();
        let body: Value = serde_json::from_slice(req.body().unwrap().as_bytes().unwrap()).unwrap();
        assert_eq!(body["stream_options"]["include_usage"], true);
    }

    #[test]
    fn explicit_no_thinking_only_for_supported_provider() {
        for (url, expect) in [
            (
                "https://dashscope.aliyuncs.com/compatible-mode/v1",
                Some(false),
            ),
            ("https://example.com/v1/", None),
            ("http://127.0.0.1:11434/v1/chat/completions", None),
            ("http://[::1]:11434/v1", None),
        ] {
            let c = Model::new(Config {
                base_url: url.into(),
                api_key: "test-key".into(),
                model: "test".into(),
                ..Config::default()
            });
            let req = c
                .request(&Call {
                    stage: "intent",
                    system: "test",
                    input: json!({}),
                    image: "",
                    max_tokens: 128,
                })
                .unwrap();
            let body: Value =
                serde_json::from_slice(req.body().unwrap().as_bytes().unwrap()).unwrap();
            assert!(req.url().path().ends_with("/v1/chat/completions"));
            assert_eq!(req.headers()["authorization"], "Bearer test-key");
            assert!(!body.to_string().contains("test-key"));
            assert!(
                !serde_json::to_string(&c.config)
                    .unwrap()
                    .contains("test-key")
            );
            assert_eq!(body["enable_thinking"].as_bool(), expect);
        }
        for url in [
            "http://example.org/v1",
            "https://foo@host",
            "https://host/?key=x",
            "http://localhost.example/",
            "https://host/#fragment",
        ] {
            assert!(endpoint(url).is_err());
        }
    }
}

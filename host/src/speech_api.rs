// A dedicated speech client keeps credentials, custom TLS roots and audio
// strictly scoped to one user-selected TTS service.
use crate::{Result, speech::SendEvent};
use base64::{Engine, engine::general_purpose::STANDARD};
use reqwest::{Client, StatusCode, header::CONTENT_TYPE};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::time::{Duration, Instant};
use tokio::sync::{mpsc, oneshot};
use url::{Host, Url};

const INVALID: &str = "请核对语音服务地址、模型、音色和密钥。";
const CERT: &str = "语音服务的 HTTPS 证书无效。";
const UNAVAILABLE: &str = "无法连接语音服务，请检查地址、证书和网络。";
const AUDIO: &str = "语音服务未提供 24 kHz 单声道 PCM 音频。";
const BUSY: &str = "请等待当前语音播放结束。";
const LIMIT: usize = 24_000 * 2 * 120;

#[derive(Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct Endpoint {
    pub url: String,
    pub key: String,
    pub model: String,
    pub voice: String,
    pub certificate: String,
}

impl Endpoint {
    pub fn validate(&self) -> Result<()> {
        if self.certificate.is_empty() {
            return self.check_fields();
        }
        // Under rustls, DER validity is checked on client construction.
        self.client().map(|_| ())
    }

    fn check_fields(&self) -> Result<()> {
        let url = Url::parse(&self.url).map_err(|_| INVALID)?;
        let loopback = match url.host() {
            Some(Host::Ipv4(ip)) => ip.is_loopback(),
            Some(Host::Ipv6(ip)) => ip.is_loopback(),
            Some(Host::Domain("localhost")) => true,
            Some(_) => false,
            None => return Err(INVALID.into()),
        };
        let test = loopback
            && url.scheme() == "http"
            && self.key.is_empty()
            && self.certificate.is_empty();
        if (!test && url.scheme() != "https")
            || self.url.len() > 1024
            || self.url.contains(['\\', '?', '#', '@', '%'])
            || self.url.contains("..")
            || self
                .url
                .chars()
                .any(|c| c.is_control() || c.is_whitespace())
            || !url.path().ends_with("/audio/speech")
            || url.port() == Some(0)
            || self.model.is_empty()
            || self.model.len() > 160
            || self
                .model
                .chars()
                .any(|c| c.is_control() || c.is_whitespace())
            || self.voice.len() > 160
            || self.voice.trim() != self.voice
            || self.voice.chars().any(char::is_control)
            || self.key.len() > 4096
            || !self.key.bytes().all(|b| b.is_ascii_graphic())
        {
            return Err(INVALID.into());
        }
        Ok(())
    }

    fn client(&self) -> Result<Client> {
        self.check_fields()?;
        let mut builder = Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .retry(reqwest::retry::never())
            .connect_timeout(Duration::from_secs(6))
            .timeout(Duration::from_secs(60));
        if !self.certificate.is_empty() {
            let pem = self.certificate.trim();
            if pem.len() > 16_384
                || !pem.starts_with("-----BEGIN CERTIFICATE-----")
                || !pem.ends_with("-----END CERTIFICATE-----")
                || pem.contains("PRIVATE KEY")
            {
                return Err(CERT.into());
            }
            let mut certs =
                reqwest::Certificate::from_pem_bundle(pem.as_bytes()).map_err(|_| CERT)?;
            if certs.len() != 1 {
                return Err(CERT.into());
            }
            builder = builder
                .tls_built_in_root_certs(false)
                .add_root_certificate(certs.remove(0));
        }
        builder.build().map_err(|_| CERT.into())
    }

    fn request(&self, client: &Client, req: &Value) -> reqwest::RequestBuilder {
        let mut body = json!({
            "model": self.model,
            "input": req["text"],
            "voice": if self.voice.is_empty() { req["voice"].clone() } else { json!(self.voice) },
            "speed": req["rate"],
            "response_format": "pcm",
        });
        if self.model == "qwen3-tts" {
            body["style"] = req["style"].clone();
        }
        let request = client.post(&self.url).json(&body);
        if self.key.is_empty() {
            request
        } else {
            request.bearer_auth(&self.key)
        }
    }

    async fn stream(&self, client: &Client, job: &Job) -> Result<Value> {
        let at = Instant::now();
        let mut res = self
            .request(client, &job.req)
            .send()
            .await
            .map_err(|_| UNAVAILABLE)?;
        match res.status() {
            StatusCode::OK => {}
            StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN => {
                return Err("语音服务拒绝访问，请检查播报密钥。".into());
            }
            _ => return Err("语音服务请求失败，请检查模型、音色或服务状态。".into()),
        }
        let headers = res.headers();
        let mime = headers
            .get(CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or_default();
        if !pcm_type(mime)
            || headers
                .get("X-Pogo-Sample-Rate")
                .is_some_and(|v| v != "24000")
            || res
                .content_length()
                .is_some_and(|n| n == 0 || n > LIMIT as u64 || n % 2 != 0)
        {
            return Err(AUDIO.into());
        }

        // Network and TLS boundaries need not be sample boundaries. Carry
        // only the trailing byte, without rechunking an entire phrase.
        let (mut size, mut chunks, mut first_ms) = (0, 0, None);
        let mut bytes = Vec::new();
        while let Some(part) = res.chunk().await.map_err(|_| UNAVAILABLE)? {
            size += part.len();
            if size > LIMIT {
                return Err(AUDIO.into());
            }
            bytes.extend_from_slice(&part);
            let n = bytes.len() & !1;
            if n == 0 {
                continue;
            }
            chunks += 1;
            first_ms.get_or_insert_with(|| at.elapsed().as_millis());
            (job.send)(json!({"id":job.id,"backend":"api","pcm":STANDARD.encode(&bytes[..n])}));
            bytes.drain(..n);
            tokio::task::yield_now().await;
        }
        if chunks == 0 || !bytes.is_empty() {
            return Err(AUDIO.into());
        }
        Ok(json!({"id":job.id,"backend":"api","done":true,
            "elapsed_ms":at.elapsed().as_millis(),"first_ms":first_ms,
            "load_ms":0,"prefill_ms":null,"samples":size/2,"chunks":chunks}))
    }
}

fn pcm_type(mime: &str) -> bool {
    let lower = mime.to_ascii_lowercase();
    let mut pieces = lower.split(';').map(str::trim);
    matches!(
        pieces.next(),
        Some("audio/pcm" | "audio/x-pcm" | "application/octet-stream")
    ) && pieces.all(|p| match p.split_once('=') {
        Some(("rate" | "samplerate" | "sample-rate", value)) => value == "24000",
        Some(("channels", value)) => value == "1",
        _ => true,
    })
}

struct Job {
    id: String,
    req: Value,
    send: SendEvent,
}

// Only one HTTP stream can advance at a time. Dropping a sender cancels
// a queued or active phrase, including a blocked connect or read. Dropping
// the whole queue aborts all responses on stop or endpoint replacement.
pub(crate) struct Queue {
    tx: mpsc::Sender<(Job, oneshot::Receiver<()>)>,
    pending: std::collections::HashMap<String, oneshot::Sender<()>>,
}
impl Queue {
    pub fn start(endpoint: Endpoint) -> Result<Self> {
        let client = endpoint.client()?;
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .map_err(|_| UNAVAILABLE)?;
        let (tx, mut rx) = mpsc::channel::<(Job, oneshot::Receiver<()>)>(4);
        std::thread::Builder::new().name("speech-api".into()).spawn(move || {
            runtime.block_on(async move {
                while let Some((job, cancel)) = rx.recv().await {
                    tokio::select! {
                        biased;
                        _ = cancel => {}
                        result = endpoint.stream(&client, &job) => {
                            let reply = result.unwrap_or_else(|error| json!({"id":job.id,"backend":"api","error":error}));
                            (job.send)(reply);
                        }
                    }
                }
            });
        }).map_err(|_| UNAVAILABLE)?;
        Ok(Self {
            tx,
            pending: Default::default(),
        })
    }

    pub fn enqueue(&mut self, id: String, req: Value, send: SendEvent) -> Result<()> {
        self.pending.retain(|_, tx| !tx.is_closed());
        if self.pending.len() >= 4 || self.pending.contains_key(&id) {
            return Err(BUSY.into());
        }
        let (tx, cancel) = oneshot::channel();
        self.tx
            .try_send((
                Job {
                    id: id.clone(),
                    req,
                    send,
                },
                cancel,
            ))
            .map_err(|_| BUSY)?;
        self.pending.insert(id, tx);
        Ok(())
    }

    pub fn cancel(&mut self, id: &str) {
        self.pending.remove(id);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::speech::{Shared, Speech};
    use std::{
        io::{BufRead, BufReader, Read, Write},
        net::{TcpListener, TcpStream},
        sync::{Arc, mpsc as sync},
    };

    fn preset() -> Value {
        json!({"text":"测试", "voice":"serena","style":"natural","rate":1.2})
    }

    #[test]
    fn request_uses_only_selected_tts_credential_and_custom_voice() {
        let endpoint = Endpoint {
            url: "https://voice.example/v1/audio/speech".into(),
            key: "private-tts-token".into(),
            model: "speaker-v1".into(),
            voice: "custom".into(),
            ..Default::default()
        };
        let client = endpoint.client().unwrap();
        let request = endpoint.request(&client, &preset()).build().unwrap();
        assert_eq!(
            request.headers()["authorization"],
            "Bearer private-tts-token"
        );
        let body: Value =
            serde_json::from_slice(request.body().unwrap().as_bytes().unwrap()).unwrap();
        assert_eq!(
            body,
            json!({"model":"speaker-v1","input":"测试","speed":1.2,"voice":"custom","response_format":"pcm"})
        );
        for url in [
            "http://localhost/v1/audio/speech",
            "https://x@host/v1/audio/speech",
            "https://x/v1/audio/speech?token=example",
            "https://x/v1/chat/completions",
        ] {
            assert!(
                Endpoint {
                    url: url.into(),
                    ..endpoint.clone()
                }
                .validate()
                .is_err()
            );
        }
        assert!(
            Endpoint {
                certificate: "-----BEGIN CERTIFICATE-----\nAQID\n-----END CERTIFICATE-----".into(),
                ..endpoint.clone()
            }
            .validate()
            .is_err()
        );
        assert!(
            Endpoint {
                key: String::new(),
                url: "http://example.org/v1/audio/speech".into(),
                ..endpoint
            }
            .validate()
            .is_err()
        );
    }

    struct Mock {
        addr: TcpListener,
        shared: Shared,
        send: SendEvent,
        events: sync::Receiver<Value>,
    }
    impl Mock {
        fn new() -> Self {
            let addr = TcpListener::bind("127.0.0.1:0").unwrap();
            let shared = Shared::default();
            shared.lock().unwrap().configure(Some(Endpoint {
                url: format!("http://{}/v1/audio/speech", addr.local_addr().unwrap()),
                model: "qwen3-tts".into(),
                ..Default::default()
            }));
            let (sender, events) = sync::channel();
            let send: SendEvent = Arc::new(move |v| sender.send(v).unwrap());
            let this = Self {
                addr,
                shared,
                send,
                events,
            };
            Speech::warm(&this.shared, this.send.clone()).unwrap();
            assert_eq!(this.next(), json!({"warm":"ready","backend":"api","ms":0}));
            this.addr.set_nonblocking(true).unwrap();
            assert_eq!(
                this.addr.accept().unwrap_err().kind(),
                std::io::ErrorKind::WouldBlock
            );
            this
        }
        fn speak(&self, id: &str) {
            Speech::speak(&self.shared, id.to_owned(), preset(), self.send.clone()).unwrap();
        }
        fn next(&self) -> Value {
            self.events.recv_timeout(Duration::from_secs(3)).unwrap()
        }
        fn accept(&self) -> TcpStream {
            let at = Instant::now();
            let mut stream = loop {
                if let Ok((socket, _)) = self.addr.accept() {
                    break socket;
                }
                assert!(at.elapsed() < Duration::from_secs(3));
                std::thread::sleep(Duration::from_millis(2));
            };
            stream.set_nonblocking(false).unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(3)))
                .unwrap();
            let mut reader = BufReader::new(&mut stream);
            let mut size = 0;
            let mut lines = reader.by_ref().lines();
            assert_eq!(
                lines.next().unwrap().unwrap(),
                "POST /v1/audio/speech HTTP/1.1"
            );
            for line in lines {
                let line = line.unwrap().to_ascii_lowercase();
                if line.is_empty() {
                    break;
                }
                assert!(!line.starts_with("authorization"));
                if let Some(length) = line.strip_prefix("content-length: ") {
                    size = length.parse().unwrap();
                }
            }
            let mut bytes = vec![0; size];
            reader.read_exact(&mut bytes).unwrap();
            assert_eq!(
                serde_json::from_slice::<Value>(&bytes).unwrap(),
                json!({
                    "input":"测试","model":"qwen3-tts","response_format":"pcm","voice":"serena","style":"natural","speed":1.2
                })
            );
            stream
        }
    }

    #[test]
    fn api_streams_before_eof_reassembles_samples_and_keeps_request_order() {
        let m = Mock::new();
        m.speak("a");
        m.speak("b");
        let mut first = m.accept();
        first.write_all(b"HTTP/1.1 200 OK\r\nContent-Type: audio/pcm;rate=24000\r\nContent-Length: 4\r\nConnection: close\r\n\r\n\x01\x02\x03").unwrap();
        assert_eq!(m.next(), json!({"id":"a","pcm":"AQI=","backend":"api"}));
        assert!(m.addr.accept().is_err());
        first.write_all(&[4]).unwrap();
        assert_eq!(m.next(), json!({"id":"a","pcm":"AwQ=","backend":"api"}));
        let end = m.next();
        assert!(
            end["done"] == true
                && end["chunks"] == 2
                && end["samples"] == 2
                && end["first_ms"].is_number()
        );
        let mut second = m.accept();
        second.write_all(b"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n2\r\n\x01\x02\r\n0\r\n\r\n").unwrap();
        assert_eq!(m.next(), json!({"id":"b","pcm":"AQI=","backend":"api"}));
        assert_eq!(m.next()["done"], true);
    }

    #[test]
    fn cancel_active_and_queued_then_abort_on_reconfigure() {
        let m = Mock::new();
        m.speak("active");
        let mut active = m.accept();
        m.speak("skip");
        m.speak("next");
        {
            let mut s = m.shared.lock().unwrap();
            s.cancel("skip");
            s.cancel("active");
        }
        let mut next = m.accept();
        next.write_all(b"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 4\r\n\r\n\x01\x02").unwrap();
        assert_eq!(m.next(), json!({"id":"next","pcm":"AQI=","backend":"api"}));
        m.shared.lock().unwrap().configure(None);
        let mut b = [0; 1];
        assert_eq!(active.read(&mut b).unwrap(), 0);
        assert_eq!(next.read(&mut b).unwrap(), 0);
        assert!(m.events.try_recv().is_err());
    }

    #[test]
    fn no_redirect_playback_or_reflection_of_error_payloads() {
        let m = Mock::new();
        for (index, response) in [
            "307 Temporary Redirect\r\nLocation: /other",
            "200 OK\r\nContent-Type: audio/pcm;rate=44100",
            "200 OK\r\nContent-Type: application/json",
            "403 Forbidden",
        ]
        .into_iter()
        .enumerate()
        {
            m.speak(&index.to_string());
            let mut session = m.accept();
            write!(
                session,
                "HTTP/1.1 {response}\r\nConnection: close\r\nContent-Length: 6\r\n\r\nsecret"
            )
            .unwrap();
            let reply = m.next();
            assert!(
                reply["error"].is_string()
                    && reply["pcm"].is_null()
                    && !reply.to_string().contains("secret")
            );
        }
        assert!(m.addr.accept().is_err());
    }
}

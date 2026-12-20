//! One local process, one resident model, serialized utterances. The only
//! runtime transport is the pair of inherited anonymous pipes.
mod audio;
mod prepare;

use audio::{Stretch, trim_lead};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    env,
    io::{self, BufRead, Read, Write},
    path::Path,
    process::ExitCode,
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
        mpsc,
    },
    time::Instant,
};
use talechime_qwen3_tts::{Device, Language, ModelType, Qwen3TTS, Speaker, SynthesisOptions};

const RATE: u32 = 24_000;
const NAME: &str = "Qwen3-TTS-12Hz-1.7B-CustomVoice";
const MAX_LINE: u64 = 4096;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Request {
    text: String,
    voice: String,
    style: String,
    rate: f64,
}

impl Request {
    fn options(&self) -> Option<(Speaker, &'static str, Language, SynthesisOptions)> {
        let n = self.text.chars().count();
        if self.text.trim().is_empty()
            || n > 128
            || self.text.contains("<|")
            || self
                .text
                .chars()
                .any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}'))
            || !(0.75..=1.35).contains(&self.rate)
        {
            return None;
        }
        let (speaker, seed) = match self.voice.as_str() {
            "serena" => (Speaker::Serena, 303),
            "vivian" => (Speaker::Vivian, 17),
            "uncle_fu" => (Speaker::UncleFu, 42),
            "dylan" => (Speaker::Dylan, 306),
            "eric" => (Speaker::Eric, 307),
            _ => return None,
        };
        let style = match self.style.as_str() {
            "natural" => "轻松随和，像在跟朋友聊天。",
            "warm" => "用温柔亲切的语气说话，平和、放松，像朋友在一旁耐心回应。",
            "bright" => "语气轻快开朗，带一点笑意，自然有活力。",
            "calm" => "声音沉稳平静，语气简洁，清楚地说，停顿自然。",
            _ => return None,
        };
        // The local backend uses explicit language IDs. Digits and isolated
        // abbreviations should keep the same speaker as nearby Chinese text.
        let language = if self.text.chars().any(|c| ('ぁ'..='ヿ').contains(&c)) {
            Language::Japanese
        } else if self.text.is_ascii() && self.text.split_whitespace().count() > 1 {
            Language::English
        } else {
            Language::Chinese
        };
        let options = SynthesisOptions {
            temperature: 0.85,
            seed: Some(if self.text == "好，先停在这里。" {
                42
            } else {
                seed
            }),
            max_length: 500.min(20 + 6 * n),
            chunk_frames: 24,
            ..Default::default()
        };
        Some((speaker, style, language, options))
    }
}

struct Job {
    warm: bool,
    epoch: u64,
    request: Option<Request>,
}

fn read_commands(
    input: impl BufRead,
    epoch: &AtomicU64,
    queue: mpsc::SyncSender<Job>,
) -> io::Result<()> {
    let mut input = input;
    loop {
        let mut line = Vec::new();
        let n = (&mut input)
            .take(MAX_LINE + 1)
            .read_until(b'\n', &mut line)?;
        if n == 0 {
            break;
        }
        let mut warm = false;
        let request = if n as u64 > MAX_LINE {
            if line.last() != Some(&b'\n') {
                input.skip_until(b'\n')?;
            }
            None
        } else if let Ok(value) = serde_json::from_slice::<Value>(&line) {
            if value == json!({"cancel":true}) {
                epoch.fetch_add(1, Ordering::SeqCst);
                continue;
            }
            if value == json!({"warm":true}) {
                warm = true;
                // Internal calibration only. Discard all PCM and generated tokens.
                // This phrase never comes from the user's voice or model.
                Some(Request {
                    text: "准备就绪。".into(),
                    voice: "serena".into(),
                    style: "natural".into(),
                    rate: 1.2,
                })
            } else {
                serde_json::from_value(value).ok()
            }
        } else {
            None
        };
        let job = Job {
            warm,
            epoch: epoch.load(Ordering::SeqCst),
            request,
        };
        if queue.send(job).is_err() {
            break;
        }
    }
    Ok(())
}

fn write_json(out: &mut impl Write, event: &Value) -> io::Result<()> {
    serde_json::to_writer(&mut *out, event)?;
    out.write_all(b"\n")?;
    out.flush()
}

fn write_audio(out: &mut impl Write, samples: &[f32]) -> Result<(), &'static str> {
    let mut bytes = Vec::with_capacity(samples.len() * 2);
    for &sample in samples {
        if !sample.is_finite() {
            return Err("invalid_audio");
        }
        bytes.extend_from_slice(&((sample.clamp(-1., 1.) * 32767.).round() as i16).to_le_bytes());
    }
    write_json(out, &json!({"pcm":STANDARD.encode(bytes)})).map_err(|_| "closed")
}

fn load(dir: &Path) -> anyhow::Result<Qwen3TTS> {
    for name in [
        "config.json",
        "model.safetensors",
        "speech_tokenizer/model.safetensors",
    ] {
        anyhow::ensure!(dir.join(name).is_file());
    }
    let cfg: Value = serde_json::from_slice(&std::fs::read(dir.join("config.json"))?)?;
    anyhow::ensure!(
        cfg["tts_model_type"] == "custom_voice"
            && cfg["tts_model_size"] == "1b7"
            && cfg.get("quantization").is_none()
            && cfg.get("quantization_config").is_none()
    );
    let model = Qwen3TTS::from_pretrained(
        dir.to_str().ok_or_else(|| anyhow::anyhow!("path"))?,
        Device::Cpu,
    )?;
    anyhow::ensure!(model.model_type() == Some(&ModelType::CustomVoice));
    Ok(model)
}

fn render(
    dir: &Path,
    resident: &mut Option<Qwen3TTS>,
    job: Job,
    epoch: &AtomicU64,
    out: &mut (impl Write + Send),
) -> Result<Value, &'static str> {
    let cancelled = || job.epoch != epoch.load(Ordering::SeqCst);
    let abort = || Ok(json!({"done":true,"cancelled":true}));
    if cancelled() {
        return abort();
    }
    let start = Instant::now();
    #[cfg(windows)]
    let initial = candle_nn::voice_gpu::telemetry();
    #[cfg(not(windows))]
    let initial = ("cpu", 0u64, 0u64, 0u128);
    let request = job.request.ok_or("invalid_request")?;
    let (speaker, style, language, mut options) = request.options().ok_or("invalid_request")?;
    if resident.is_none() {
        *resident = Some(load(dir).map_err(|_| "model_unavailable")?);
    }
    let m = resident.as_ref().ok_or("model_unavailable")?;
    let load_ms = start.elapsed().as_millis();
    if cancelled() {
        return abort();
    }
    // Very short utterances (an isolated number, for example) can end
    // almost immediately after the first block. Avoid a gap before EOS.
    let chars = request.text.chars().filter(|c| c.is_alphanumeric()).count();
    options.chunk_frames = if job.warm {
        2
    } else if chars <= 3 {
        12
    } else {
        6
    };
    let mut stream = m
        .synthesize_styled_streaming(&request.text, style, speaker, language, options)
        .map_err(|_| "synthesis_failed")?;
    let prefill_ms = start.elapsed().as_millis() - load_ms;
    if job.warm {
        // Exercise generation, projections and the waveform decoder without
        // publishing a sample. The next request creates a clean session.
        let block = stream
            .next_chunk_with_cancel(cancelled)
            .map_err(|_| "warm_failed")?;
        if cancelled() {
            return abort();
        }
        if block.is_none() {
            return Err("warm_failed");
        }
        #[cfg(windows)]
        let gpu = candle_nn::voice_gpu::stats().1 > 0;
        #[cfg(not(windows))]
        let gpu = false;
        return Ok(
            json!({"done":true,"warm":true,"backend":if gpu{"cuda-gemv"}else{"cpu"},"elapsed_ms":start.elapsed().as_millis(),"load_ms":load_ms}),
        );
    }
    let mut stretch = Stretch::new(request.rate);
    let mut count = 0;
    let mut first_ms = None;
    let mut chunks = 0;
    stream
        .render_pipeline(16, cancelled, |audio| {
            anyhow::ensure!(
                audio.sample_rate == RATE && audio.samples.iter().all(|x| x.is_finite())
            );
            let samples = if count == 0 {
                trim_lead(&audio.samples)
            } else {
                &audio.samples
            };
            let pcm = stretch.push(samples, false);
            if !pcm.is_empty() && !cancelled() {
                first_ms.get_or_insert_with(|| start.elapsed().as_millis());
                count += pcm.len();
                chunks += 1;
                write_audio(out, &pcm).map_err(anyhow::Error::msg)?;
            }
            Ok(())
        })
        .map_err(|_| "synthesis_failed")?;
    if cancelled() {
        return abort();
    }
    let rest = stretch.push(&[], true);
    if !rest.is_empty() {
        first_ms.get_or_insert_with(|| start.elapsed().as_millis());
        count += rest.len();
        write_audio(out, &rest)?;
    }
    if count == 0 {
        return Err("empty_audio");
    }
    #[cfg(windows)]
    let stats = candle_nn::voice_gpu::stats();
    #[cfg(not(windows))]
    let stats = (0, 0);
    #[cfg(windows)]
    let gpu = candle_nn::voice_gpu::telemetry();
    #[cfg(not(windows))]
    let gpu = initial;
    Ok(json!({
        "done":true,"model":NAME,"voice":request.voice,"style":request.style,
        "rate":request.rate,"sample_rate":RATE,"samples":count,"backend":if stats.1>0{"cuda-gemv"}else{"cpu"},"gpu_matrices":stats.0,"gpu_calls":stats.1,
        "transfer":gpu.0,"grouped":gpu.1.saturating_sub(initial.1),"waits":gpu.2.saturating_sub(initial.2),
        "gpu_ms":gpu.3.saturating_sub(initial.3),"prefill_ms":prefill_ms,"chunks":chunks,"load_ms":load_ms,"first_pcm_ms":first_ms,"elapsed_ms":start.elapsed().as_millis()
    }))
}

fn serve(dir: &Path) -> io::Result<()> {
    // The host submits at most three jobs at once. Keep all three readable
    // even during model load, so a fourth (cancel) line is processed promptly.
    let (tx, rx) = mpsc::sync_channel(4);
    let epoch = Arc::new(AtomicU64::new(0));
    let control = Arc::clone(&epoch);
    std::thread::spawn(move || {
        let _ = read_commands(io::stdin().lock(), &control, tx);
    });
    let mut resident = None;
    let mut out = std::io::BufWriter::new(io::stdout());
    for job in rx {
        let reply = match render(dir, &mut resident, job, &epoch, &mut out) {
            Ok(msg) => msg,
            Err("closed") => break,
            Err(code) => json!({"error":code}),
        };
        write_json(&mut out, &reply)?;
    }
    Ok(())
}

fn main() -> ExitCode {
    // Never copy model errors, file names or utterances to the parent log.
    std::panic::set_hook(Box::new(|_| eprintln!("voice: inference process stopped")));
    let args = env::args_os().skip(1).collect::<Vec<_>>();
    match args.as_slice() {
        [v] if v == "--version" => {
            println!(
                "{}",
                json!({"name":env!("CARGO_PKG_NAME"),"version":env!("CARGO_PKG_VERSION"),"model":NAME,"sample_rate":RATE,"backend":"auto"})
            );
        }
        [v, src, dest] if v == "--prepare-mlx" => {
            let start = Instant::now();
            if let Err(e) = prepare::prepare(Path::new(src), Path::new(dest)) {
                eprintln!("voice: model preparation failed: {e}");
                return ExitCode::FAILURE;
            }
            println!(
                "{}",
                json!({"prepared":true,"model":NAME,"elapsed_ms":start.elapsed().as_millis()})
            );
        }
        [dir] => {
            if serve(Path::new(dir)).is_err() {
                return ExitCode::FAILURE;
            }
        }
        _ => {
            eprintln!(
                "usage: awesomedive-voice MODEL_DIR | --prepare-mlx MLX_DIR NEW_DIR | --version"
            );
            return ExitCode::FAILURE;
        }
    }
    ExitCode::SUCCESS
}

#[cfg(test)]
mod tests {
    use super::*;

    fn command() -> Value {
        json!({"text":"好，先停在这里。","voice":"serena","style":"natural","rate":1.2})
    }

    fn valid(v: Value) -> bool {
        serde_json::from_value::<Request>(v)
            .ok()
            .and_then(|r| r.options())
            .is_some()
    }

    #[test]
    fn matches_server_presets_and_seed_policy() {
        for (voice, speaker_id) in [
            ("serena", 3066),
            ("vivian", 3065),
            ("uncle_fu", 3010),
            ("dylan", 2878),
            ("eric", 2875),
        ] {
            for style in ["natural", "warm", "bright", "calm"] {
                let mut v = command();
                v["style"] = json!(style);
                v["voice"] = json!(voice);
                let req: Request = serde_json::from_value(v).unwrap();
                let (speaker, instruction, lang, opts) = req.options().unwrap();
                assert_eq!(lang, Language::Chinese);
                assert_eq!(speaker.token_id(), speaker_id);
                assert!(!instruction.is_empty());
                assert_eq!(opts.seed, Some(42));
            }
        }
    }

    #[test]
    fn reject_bad_requests_before_loading_weights() {
        for (key, value) in [
            ("rate", json!(1.36)),
            ("rate", json!(0.74)),
            ("rate", json!("1.0")),
            ("voice", json!("system")),
            ("style", json!("unknown")),
            ("text", json!("  ")),
            ("text", json!("a\tb")),
            ("text", json!("<|x|>")),
            ("text", json!("啊".repeat(129))),
            ("url", json!("https://example.org/")),
        ] {
            let mut q = command();
            q[key] = value;
            assert!(!valid(q));
        }
        for rate in [0.75, 1.0, 1.35] {
            let mut q = command();
            q["rate"] = json!(rate);
            q["text"] = json!("啊".repeat(128));
            assert!(valid(q));
        }
    }

    #[test]
    fn cancel_marks_every_queued_job_and_not_the_next() {
        let cmd = command().to_string() + "\n";
        let input = cmd.repeat(3) + "{\"cancel\":true}\n" + &cmd;
        let epoch = AtomicU64::new(0);
        let (tx, rx) = mpsc::sync_channel(4);
        read_commands(input.as_bytes(), &epoch, tx).unwrap();
        for _ in 0..3 {
            let job = rx.recv().unwrap();
            let mut output = Vec::new();
            let done = render(Path::new("missing"), &mut None, job, &epoch, &mut output).unwrap();
            assert_eq!(done, json!({"done":true,"cancelled":true}));
            assert!(output.is_empty());
        }
        let next = rx.recv().unwrap();
        assert_eq!(next.epoch, epoch.load(Ordering::SeqCst));
        assert!(next.request.is_some());
    }

    #[test]
    fn malformed_line_has_one_error_and_does_not_desynchronize() {
        let input = "a".repeat(65536) + "\n" + &command().to_string() + "\n";
        let epoch = AtomicU64::new(0);
        let (tx, rx) = mpsc::sync_channel(4);
        read_commands(input.as_bytes(), &epoch, tx).unwrap();
        assert!(rx.recv().unwrap().request.is_none());
        assert!(rx.recv().unwrap().request.is_some());
        assert!(rx.recv().is_err());
    }
    #[test]
    fn pcm_is_signed_clipped_and_little_endian() {
        let mut buf = Vec::new();
        assert!(write_audio(&mut buf, &[f32::NAN]).is_err());
        assert!(buf.is_empty());
        write_audio(&mut buf, &[-1.2, 0., 1.3]).unwrap();
        let out: Value = serde_json::from_slice(&buf).unwrap();
        assert_eq!(
            STANDARD.decode(out["pcm"].as_str().unwrap()).unwrap(),
            vec![1, 128, 0, 0, 255, 127]
        );
    }
}

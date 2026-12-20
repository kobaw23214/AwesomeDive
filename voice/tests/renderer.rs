//! Opt-in real inference test. No audio device, samples or network required.
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use std::{
    io::{BufRead, BufReader, Write},
    process::{Command, Stdio},
};

#[test]
#[ignore = "requires the prepared local model in AWESOMEDIVE_VOICE_MODEL"]
fn render_cancel_and_render_again() {
    let model = std::env::var_os("AWESOMEDIVE_VOICE_MODEL").expect("AWESOMEDIVE_VOICE_MODEL");
    let mut child = Command::new(env!("CARGO_BIN_EXE_awesomedive-voice"))
        .arg(model)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    let mut input = child.stdin.take().unwrap();
    let mut events = BufReader::new(child.stdout.take().unwrap()).lines();
    let mut next =
        || serde_json::from_str::<Value>(&events.next().expect("response").unwrap()).unwrap();
    writeln!(input, "{{}}").unwrap();
    assert_eq!(next(), json!({"error":"invalid_request"}));
    writeln!(input, "{{\"warm\":true}}").unwrap();
    let warm = next();
    assert_eq!(warm["done"], true);
    assert_eq!(warm["warm"], true);
    assert!(warm.get("pcm").is_none());
    assert!(warm["elapsed_ms"].as_u64().is_some());
    let mut sizes = Vec::new();
    for (rate, cancel) in [(1., false), (1., true), (1.2, false)] {
        let q =
            json!({"text":"你好，我是语音助手。","voice":"serena","style":"natural","rate":rate});
        writeln!(input, "{q}").unwrap();
        let mut count = 0;
        let mut peak = 0;
        loop {
            let event = next();
            if let Some(pcm) = event["pcm"].as_str() {
                let bytes = STANDARD.decode(pcm).unwrap();
                assert!(!bytes.is_empty() && bytes.len() % 2 == 0);
                if count == 0 && cancel {
                    writeln!(input, "{{\"cancel\":true}}").unwrap();
                }
                count += bytes.len() / 2;
                for word in bytes.chunks_exact(2) {
                    peak = peak.max(i16::from_le_bytes([word[0], word[1]]).unsigned_abs());
                }
            } else {
                assert_eq!(event["done"], true, "{event}");
                if cancel {
                    assert_eq!(event["cancelled"], true);
                } else {
                    assert_eq!(event["sample_rate"], 24000);
                    assert_eq!(event["load_ms"], 0);
                    assert!(event["chunks"].as_u64().unwrap() > 1);
                    assert_eq!(event["samples"], count);
                    assert_eq!(event["voice"], "serena");
                    assert_eq!(event["style"], "natural");
                    assert_eq!(event["rate"], rate);
                    assert!(event["first_pcm_ms"].as_u64().is_some());
                    assert!(peak > 100);
                    sizes.push(count as f64);
                }
                break;
            }
        }
    }
    assert!((sizes[1] * 1.2 - sizes[0]).abs() < 2.);
    drop(input);
    assert!(child.wait().unwrap().success());
}

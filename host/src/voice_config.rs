// Server synthesis has its own credential and trust root. Neither is returned
// to WebView2 or borrowed from the Pogo pairing / conversation model config.
use crate::{INVALID, Result, config::write_file, download, os, speech_api::Endpoint};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{fs, path::Path};
use zeroize::Zeroizing;

const FILE: &str = "speech-output.dat";
const CONFIG: &str = "无法读取或保存播报设置。请核对 Windows 账户。";
#[derive(Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct VoiceConfig {
    local: bool,
    api: Endpoint,
}
#[derive(Default, Deserialize)]
#[serde(default, deny_unknown_fields)]
struct Edit {
    mode: String,
    url: String,
    model: String,
    voice: String,
    api_key: String,
    clear_key: bool,
}

fn full_url(input: &str) -> Result<String> {
    let base = input.trim().trim_end_matches('/');
    let u = url::Url::parse(base).map_err(|_| INVALID)?;
    if base.contains(['?', '#', '@', '\\']) || base.contains("..") {
        return Err(INVALID.into());
    }
    Ok(if base.ends_with("/audio/speech") {
        base.to_owned()
    } else if u.path() == "/" {
        format!("{base}/v1/audio/speech")
    } else {
        format!("{base}/audio/speech")
    })
}
impl VoiceConfig {
    pub fn display(&self, progress: i32) -> Value {
        json!({"mode":if self.local {"local"}else{"api"}, "url":self.api.url, "model":self.api.model,
            "voice":self.api.voice,"has_key":!self.api.key.is_empty(),"installed":download::installed(),"progress":progress})
    }
    pub fn read(dir: &Path) -> Result<Self> {
        let file = dir.join(FILE);
        match file.symlink_metadata() {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Self::default()),
            Ok(m) if m.is_file() && (1..=32768).contains(&m.len()) => {}
            _ => return Err(CONFIG.into()),
        }
        let data = Zeroizing::new(os::protect(&fs::read(file).map_err(|_| CONFIG)?, false)?);
        let c: Self = serde_json::from_slice(&data).map_err(|_| CONFIG)?;
        if !c.api.url.is_empty() {
            c.api.validate()?;
        }
        Ok(c)
    }
    fn edit(mut self, edit: Edit) -> Result<Self> {
        match edit.mode.as_str() {
            "local" => {
                if !download::installed() {
                    return Err("请先下载本机音色包。".into());
                }
                self.local = true;
            }
            "api" => {
                let url = full_url(&edit.url)?;
                if self.api.url != url {
                    self.api = Endpoint::default();
                }
                self.local = false;
                self.api.url = url;
                self.api.model = edit.model.trim().to_owned();
                self.api.voice = edit.voice.trim().to_owned();
                if edit.clear_key {
                    self.api.key.clear();
                } else if !edit.api_key.trim().is_empty() {
                    self.api.key = edit.api_key.trim().to_owned();
                }
                self.api.validate()?;
            }
            _ => return Err(INVALID.into()),
        }
        Ok(self)
    }
    pub fn save(dir: &Path, value: Value) -> Result<Self> {
        let new = Self::read(dir)?.edit(serde_json::from_value(value).map_err(|_| INVALID)?)?;
        let raw = Zeroizing::new(serde_json::to_vec(&new).map_err(|_| CONFIG)?);
        write_file(&dir.join(FILE), &os::protect(&raw, true)?)?;
        Ok(new)
    }
    pub fn endpoint(self) -> Result<Option<Endpoint>> {
        if self.local {
            if !download::installed() {
                return Err("本机音色包不可用，请检查播报设置。".into());
            }
            Ok(None)
        } else if self.api.url.is_empty() {
            Err("请先配置播报 API 或选择本机音色。".into())
        } else {
            Ok(Some(self.api))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn edit(url: &str) -> Edit {
        Edit {
            mode: "api".into(),
            url: url.into(),
            model: "tts-1".into(),
            voice: "alloy".into(),
            ..Default::default()
        }
    }
    #[test]
    fn no_implicit_speaker() {
        assert!(VoiceConfig::default().endpoint().is_err());
        assert!(
            serde_json::from_value::<Edit>(json!({"mode":"api","certificate":"fake"})).is_err()
        );
        assert_eq!(
            full_url("https://host").unwrap(),
            "https://host/v1/audio/speech"
        );
        assert_eq!(
            full_url("https://host/custom/v1/").unwrap(),
            "https://host/custom/v1/audio/speech"
        );
        assert!(full_url("https://host?token=p").is_err());
    }
    #[test]
    fn credentials_never_follow_an_address_change() {
        let mut v = VoiceConfig::default()
            .edit(Edit {
                api_key: "unit-test-key".into(),
                ..edit("https://speaker.example")
            })
            .unwrap();
        let output = v.display(-1);
        assert_eq!(output["has_key"], true);
        assert!(!output.to_string().contains("unit-test-key"));
        v = v.edit(edit("https://speaker.example/v1")).unwrap();
        assert_eq!(v.api.key, "unit-test-key");
        v.api.certificate = "private-root".into();
        let other = v.edit(edit("https://other.example/v1")).unwrap();
        assert!(other.api.key.is_empty() && other.api.certificate.is_empty());
    }
}

// Manual connectivity check. Fixed public text, no audio device, chat model,
// management session, microphone or screen. Only timing/counters are saved.
#[cfg(windows)]
pub fn check_server(dir: &Path) -> Result<()> {
    use crate::speech::{self, Speech};
    use std::{
        sync::{Arc, mpsc},
        time::{Duration, Instant},
    };
    let endpoint = VoiceConfig::read(dir)?.endpoint()?.ok_or(INVALID)?;
    let speaker = speech::Shared::default();
    speaker.lock().unwrap().configure(Some(endpoint));
    let (tx, rx) = mpsc::channel();
    let started = Instant::now();
    Speech::speak(
        &speaker,
        "preview".into(),
        json!({"text":speech::PREVIEW,"voice":"serena","style":"natural","rate":1.2}),
        Arc::new(move |ev| {
            if ev["done"] == true || ev.get("error").is_some() {
                let _ = tx.send(ev);
            }
        }),
    )?;
    let done = rx
        .recv_timeout(Duration::from_secs(50))
        .map_err(|_| INVALID)?;
    if done["done"] != true || done["samples"].as_u64().unwrap_or_default() == 0 {
        return Err(INVALID.into());
    }
    let stats = json!({"version":env!("CARGO_PKG_VERSION"),"elapsed_ms":started.elapsed().as_millis(),
        "first_ms":done["first_ms"],"chunks":done["chunks"],"samples":done["samples"]});
    write_file(
        &dir.join("diagnostic-speech.json"),
        stats.to_string().as_bytes(),
    )
}

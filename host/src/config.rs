use crate::{INVALID, Result};
use awesome_engine::Config;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{fs, io::Write, path::Path};
use zeroize::Zeroizing;

#[derive(Deserialize, Serialize, Default)]
#[serde(default, deny_unknown_fields)]
pub struct Local {
    pub base_url: String,
    pub model: String,
    pub vision_model: String,
    pub thinking: bool,
    pub api_key: String,
    pub clear_key: bool,
}
const CONFIG: &str = "无法读取或保存本机模型配置。请检查当前 Windows 账户。";

fn valid_model(s: &str) -> bool {
    !s.is_empty()
        && s.chars().count() <= 160
        && !s.chars().any(|c| c.is_whitespace() || c.is_control())
}
fn endpoint(s: &str, pair: bool) -> Result<bool> {
    let u = url::Url::parse(s).map_err(|_| INVALID)?;
    let local = match u.host() {
        Some(url::Host::Ipv4(v)) => v.is_loopback(),
        Some(url::Host::Ipv6(v)) => v.is_loopback(),
        Some(url::Host::Domain("localhost")) => true,
        None => return Err(INVALID.into()),
        _ => false,
    };
    if s.len() > 1024
        || s.contains(['\\', '?', '#', '@', '%'])
        || s.contains("..")
        || s.ends_with(':')
        || s.chars().any(|c| c.is_control() || c.is_whitespace())
        || !u.username().is_empty()
        || u.password().is_some()
        || u.port() == Some(0)
        || (pair && u.path() != "/")
        || !(u.scheme() == "https" || (!pair && local && u.scheme() == "http"))
    {
        return Err(INVALID.into());
    }
    Ok(local)
}
pub fn validate_command(cmd: &str, args: &Value) -> Result<()> {
    let obj = args.as_object().ok_or(INVALID)?;
    match cmd {
        "pair" if obj.len() == 3 => {
            let server = args["server"].as_str().ok_or(INVALID)?;
            let name = args["name"].as_str().ok_or(INVALID)?;
            let pin = args["pin"].as_str().ok_or(INVALID)?;
            endpoint(server, true)?;
            if server.len() > 256
                || name.trim().is_empty()
                || name.chars().count() > 40
                || name.contains(['<', '>'])
                || name.chars().any(char::is_control)
                || pin.len() != 64
                || !pin.bytes().all(|b| b.is_ascii_hexdigit())
            {
                return Err(INVALID.into());
            }
        }
        "settings"
            if obj.len() == 2 && args["startup"].is_boolean() && args["tray"].is_boolean() => {}
        "connect_overview" | "stop" | "forget" | "review" | "hide" | "quit" if obj.is_empty() => {}
        _ => return Err(INVALID.into()),
    }
    Ok(())
}
pub fn write_file(path: &Path, data: &[u8]) -> Result<()> {
    let mut tmp =
        tempfile::NamedTempFile::new_in(path.parent().ok_or(CONFIG)?).map_err(|_| CONFIG)?;
    tmp.write_all(data)
        .and_then(|_| tmp.as_file().sync_all())
        .map_err(|_| CONFIG)?;
    tmp.persist(path).map_err(|_| CONFIG)?;
    Ok(())
}
impl Local {
    pub fn initial() -> Self {
        Self {
            base_url: "https://dashscope.aliyuncs.com/compatible-mode/v1".into(),
            model: "deepseek-v4.1-flash-1214".into(),
            ..Self::default()
        }
    }
    pub fn display(&self, active: bool) -> Value {
        json!({"base_url":self.base_url,"model":self.model,"vision_model":self.vision_model,"thinking":self.thinking,"has_key":!self.api_key.is_empty(),"active":active})
    }
    pub fn runtime(self) -> Result<Config> {
        if !endpoint(&self.base_url, false)? && self.api_key.is_empty() {
            return Err("请先在模型设置中保存 API Key。".into());
        }
        Ok(Config {
            base_url: self.base_url,
            vision_model: if self.vision_model.is_empty() {
                self.model.clone()
            } else {
                self.vision_model
            },
            model: self.model,
            api_key: self.api_key,
            thinking: self.thinking,
        })
    }
    fn normalized(mut self, old: Self) -> Result<Self> {
        self.base_url = self.base_url.trim().trim_end_matches('/').to_owned();
        self.model = self.model.trim().to_owned();
        self.vision_model = self.vision_model.trim().to_owned();
        self.api_key = self.api_key.trim().to_owned();
        endpoint(&self.base_url, false)
            .map_err(|_| "请填写 HTTPS 模型接口地址。本机可用 http://127.0.0.1。")?;
        if !valid_model(&self.model)
            || (!self.vision_model.is_empty() && !valid_model(&self.vision_model))
        {
            return Err("请检查模型名称。".into());
        }
        if self.clear_key {
            self.api_key.clear()
        } else if self.api_key.is_empty() && self.base_url == old.base_url {
            self.api_key = old.api_key;
        }
        if self.api_key.len() > 4096 || !self.api_key.bytes().all(|c| c.is_ascii_graphic()) {
            return Err("请检查 API Key 格式。".into());
        }
        self.clear_key = false;
        Ok(self)
    }
    pub fn read(dir: &Path) -> Result<Self> {
        let p = dir.join("local-model.dat");
        match fs::symlink_metadata(&p) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Self::initial()),
            Ok(m) if m.is_file() && (1..=32768).contains(&m.len()) => {}
            _ => return Err(CONFIG.into()),
        }
        let raw = Zeroizing::new(crate::os::protect(
            &fs::read(p).map_err(|_| CONFIG)?,
            false,
        )?);
        serde_json::from_slice::<Self>(&raw)
            .map_err(|_| CONFIG)?
            .normalized(Self::default())
    }
    pub fn save(dir: &Path, value: Value) -> Result<Value> {
        let config = serde_json::from_value::<Self>(value)
            .map_err(|_| INVALID)?
            .normalized(Self::read(dir)?)?;
        let data = Zeroizing::new(serde_json::to_vec(&config).map_err(|_| CONFIG)?);
        let protected = crate::os::protect(&data, true)?;
        write_file(&dir.join("local-model.dat"), &protected)?;
        Ok(config.display(false))
    }
}
#[derive(Serialize, Deserialize, Clone, Copy)]
pub struct Prefs {
    #[serde(default, deserialize_with = "crate::locale::read_preference")]
    pub language: crate::locale::Language,
    pub tray: bool,
    pub control: bool,
    pub visual: bool,
}
impl Prefs {
    pub fn read(dir: &Path) -> Self {
        let path = dir.join("settings.json");
        match fs::read(&path) {
            Ok(data) => serde_json::from_slice(&data).unwrap_or(Self {
                language: Default::default(),
                tray: true,
                control: false,
                visual: false,
            }),
            Err(e) => Self {
                language: Default::default(),
                tray: true,
                control: e.kind() == std::io::ErrorKind::NotFound,
                visual: e.kind() == std::io::ErrorKind::NotFound,
            },
        }
    }
    pub fn save(&self, dir: &Path) -> Result<()> {
        write_file(
            &dir.join("settings.json"),
            &serde_json::to_vec(self).map_err(|_| CONFIG)?,
        )
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn language_round_trip_does_not_change_legacy_access_settings() {
        let d = tempfile::tempdir().unwrap();
        let path = d.path().join("settings.json");
        for value in [None, Some(json!("xx")), Some(json!(false))] {
            let mut data = json!({"tray":false,"control":false,"visual":true});
            if let Some(v) = value {
                data["language"] = v;
            }
            fs::write(&path, data.to_string()).unwrap();
            let mut p = Prefs::read(d.path());
            assert!(!p.language.english());
            assert!(!p.tray && !p.control && p.visual);
            p.language = crate::locale::Language::En;
            p.save(d.path()).unwrap();
            let stored = Prefs::read(d.path());
            assert!(stored.language.english() && !stored.tray && !stored.control && stored.visual);
            assert!(!d.path().join("local-model.dat").exists());
        }
    }
    #[test]
    fn different_server_cannot_inherit_key() {
        let old = || Local {
            api_key: "secret-value".into(),
            ..Local::initial()
        };
        assert!(!old().display(true).to_string().contains("secret-value"));
        assert_eq!(
            Local::initial().normalized(old()).unwrap().api_key,
            "secret-value"
        );
        assert!(
            Local {
                base_url: "https://other.host/v1".into(),
                ..Local::initial()
            }
            .normalized(old())
            .unwrap()
            .api_key
            .is_empty()
        );
        assert!(
            Local {
                clear_key: true,
                ..Local::initial()
            }
            .normalized(old())
            .unwrap()
            .api_key
            .is_empty()
        );
    }
    #[test]
    fn private_ipc_only() {
        assert!(validate_command("act", &json!({})).is_err());
        assert!(validate_command("connect_overview", &json!({"cmd":"status"})).is_err());
        assert!(validate_command("settings", &json!({"tray":true,"startup":true})).is_ok());
        for s in [
            "http://example.org",
            "https://one@other",
            "https://a/b?token",
            "https://a:0",
            "file:///a",
        ] {
            assert!(endpoint(s, false).is_err())
        }
        assert_eq!(endpoint("http://127.0.0.1:1234/v1", false), Ok(true));
    }
}

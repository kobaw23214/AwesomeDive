// The host owns the persisted interface language. It is independent of model,
// voice, system region, remote protocol values and conversation contents.
use crate::{INVALID, Result};
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::Value;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize)]
pub enum Language {
    #[default]
    #[serde(rename = "zh-CN")]
    ZhCn,
    #[serde(rename = "en")]
    En,
}

// Invalid preferences must not reset unrelated consent or startup flags.
pub fn read_preference<'de, D: Deserializer<'de>>(d: D) -> std::result::Result<Language, D::Error> {
    Ok(Language::parse(&Value::deserialize(d)?).unwrap_or_default())
}

impl Language {
    pub fn parse(v: &Value) -> Result<Self> {
        match v.as_str() {
            Some("en") => Ok(Self::En),
            Some("zh-CN") => Ok(Self::ZhCn),
            _ => Err(INVALID.into()),
        }
    }
    pub fn english(self) -> bool {
        self == Self::En
    }
    pub fn tag(self) -> &'static str {
        self.pick("zh-CN", "en")
    }
    pub fn pick(self, zh: &'static str, en: &'static str) -> &'static str {
        if self.english() { en } else { zh }
    }
    pub fn menu(self) -> [&'static str; 3] {
        [
            self.pick("打开 AwesomeDive", "Open AwesomeDive"),
            self.pick("立即停止并断开", "Stop and disconnect now"),
            self.pick("退出 AwesomeDive", "Quit AwesomeDive"),
        ]
    }
    pub fn tooltip(self, phase: &str) -> String {
        let status = match phase {
            "active" => self.pick("正在共享", "Sharing"),
            "paused" => self.pick("控制已暂停", "Control paused"),
            "online" => self.pick("已连接，等待任务", "Connected, waiting for a task"),
            "connecting" | "reconnecting" => self.pick("连接中", "Connecting"),
            "locked" => self.pick("锁屏，控制停用", "Screen locked, control disabled"),
            "pairing" => self.pick("配对中", "Pairing"),
            "authorizing" => self.pick("核验授权中", "Checking authorization"),
            _ => self.pick("未连接", "Disconnected"),
        };
        format!(
            "AwesomeDive · {status} · {}",
            self.pick("右键可停止", "Right-click to stop")
        )
    }
    // Only mark already sanitized strings from the engine or native worker.
    pub fn component_error(self, message: String) -> String {
        if self.english()
            && message.len() <= 360
            && !message.is_empty()
            && !message
                .chars()
                .any(|c| c.is_control() || ('一'..='鿿').contains(&c))
        {
            format!("DIVE_PUBLIC:{message}")
        } else {
            message
        }
    }
    pub fn public_error(self, message: String) -> String {
        if !self.english() || message.starts_with("DIVE_PUBLIC:") {
            return message;
        }
        let translated = match message.as_str() {
            INVALID => "Invalid request. Check the values and try again.",
            crate::pipe::DISCONNECTED => {
                "The local component stopped responding. No action was retried."
            }
            "无法保存界面语言，请重试。" => {
                "Could not save the interface language. Please try again."
            }
            "请在 AwesomeDive 前台窗口中操作。" => {
                "Bring AwesomeDive to the foreground and try again."
            }
            "请先退出本机会话。" => "End your local session first.",
            "请先解锁电脑并完成配对。" => {
                "Unlock the computer and finish pairing first."
            }
            "未能开启桌面访问，连接已停止。" => {
                "Could not start desktop access. Disconnected."
            }
            "请先停止并断开 Pogo 连接。" => "Stop and disconnect from Pogo first.",
            "无法收起本机窗口。" => "Could not hide the main window.",
            "无法启动本机悬浮图标。" => "Could not start the floating icon.",
            "语音自测转写未匹配，已停止提交。" => {
                "Voice test stopped because the transcript did not match."
            }
            "连接服务器期间不预热本机语音。" => {
                "Local speech warm-up is disabled while connected to a server."
            }
            "本次会话已停止新请求。" => {
                "New requests have been stopped for this session."
            }
            "无法读取或保存本机模型配置。请检查当前 Windows 账户。" => {
                "Could not read or save model settings. Check your Windows account."
            }
            "请先在模型设置中保存 API Key。" => {
                "Save an API key in Model settings first."
            }
            "请填写 HTTPS 模型接口地址。本机可用 http://127.0.0.1。" => {
                "Enter an HTTPS model endpoint. For local services you can use http://127.0.0.1."
            }
            "请检查模型名称。" => "Check the model name.",
            "请检查 API Key 格式。" => "Check the API key format.",
            "无法修改登录启动。请检查 Windows 启动项。" => {
                "Could not change startup behavior. Check Windows startup settings."
            }
            "无法读取或保存播报设置。请核对 Windows 账户。" => {
                "Could not read or save speech settings. Check your Windows account."
            }
            "请先下载本机音色包。" => "Download the local voice pack first.",
            "本机音色包不可用，请检查播报设置。" => {
                "Local voice pack unavailable. Check speech settings."
            }
            "请先配置播报 API 或选择本机音色。" => {
                "Set up a speech API or select a local voice first."
            }
            "下载任务未能完成。" => "Could not finish the download.",
            "请等待本机音色包安装完成。" => {
                "Wait for the local voice pack to finish installing."
            }
            "无法从 Hugging Face 下载音色包，请检查网络或使用离线安装包。" => {
                "Could not download the voice pack from Hugging Face. Check your network or use the offline installer."
            }
            "音色包不完整或校验失败，已取消安装。" => {
                "Voice pack incomplete or verification failed. Installation canceled."
            }
            "无法写入本机音色包，请确认目录可写且至少有 7 GB 可用空间。" => {
                "Could not save the voice pack. Check write access and allow at least 7 GB of free disk space."
            }
            "音色包转换失败，请检查客户端安装、可用内存和磁盘空间。" => {
                "Voice pack conversion failed. Check the installation, memory and free disk space."
            }
            "已有音色目录，未覆盖原有文件。请先检查现有安装。" => {
                "A voice folder already exists. No files were replaced. Check your existing installation."
            }
            "本机音色包正在安装。" => "The local voice pack is being installed.",
            "本机 Qwen3-TTS 合成失败，请检查模型文件和可用内存。" => {
                "Local Qwen3-TTS failed. Check the model files and available memory."
            }
            "尚未安装 Qwen3-TTS 本机音色包。" => {
                "The local Qwen3-TTS voice pack is not installed."
            }
            "请等待当前语音播放结束。" => "Wait for playback to finish.",
            "请核对语音服务地址、模型、音色和密钥。" => {
                "Check the speech endpoint, model, voice and API key."
            }
            "语音服务的 HTTPS 证书无效。" => {
                "The speech service HTTPS certificate is invalid."
            }
            "无法连接语音服务，请检查地址、证书和网络。" => {
                "Cannot reach the speech service. Check the endpoint, certificate and network."
            }
            "语音服务未提供 24 kHz 单声道 PCM 音频。" => {
                "The speech service did not return 24 kHz mono PCM audio."
            }
            "语音服务拒绝访问，请检查播报密钥。" => {
                "Speech service access denied. Check your speech API key."
            }
            "语音服务请求失败，请检查模型、音色或服务状态。" => {
                "Speech request failed. Check the model, voice or service status."
            }
            "当前桌面无法读取或操作，请核对窗口。" => {
                "Could not read or control the desktop. Check the window."
            }
            "无法核实标注是否已移除。" => {
                "Could not verify that annotations were removed."
            }
            _ => "The local request failed. Check the app and try again.",
        };
        format!("DIVE_PUBLIC:{translated}")
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn strict_tags_and_safe_host_messages() {
        for tag in [
            json!("EN"),
            json!(""),
            json!("fr"),
            json!(true),
            json!(["en"]),
            Value::Null,
        ] {
            assert!(Language::parse(&tag).is_err());
        }
        for lang in [Language::ZhCn, Language::En] {
            assert_eq!(Language::parse(&json!(lang.tag())), Ok(lang));
            assert_eq!(lang.tooltip("active").contains("Sharing"), lang.english());
            assert_eq!(lang.menu()[0].starts_with("Open"), lang.english());
        }
        assert_eq!(
            Language::En.public_error("请检查模型名称。".into()),
            "DIVE_PUBLIC:Check the model name."
        );
        assert!(
            !Language::En
                .public_error("ERR: private-data".into())
                .contains("private-data")
        );
        assert_eq!(Language::ZhCn.public_error(INVALID.into()), INVALID);
    }
}

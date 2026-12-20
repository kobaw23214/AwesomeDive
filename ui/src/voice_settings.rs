//! Playback is configured separately from the chat model. No voice key is
//! returned from the native host or held in reactive state.
use crate::i18n::{english, tr};
use crate::{Icon, state::*, trusted};
use leptos::{prelude::*, task::spawn_local};
use serde::Deserialize;
use serde_json::{Value, json};

#[derive(Clone, Deserialize)]
pub struct VoiceConfig {
    pub mode: String,
    pub url: String,
    pub model: String,
    pub voice: String,
    pub has_key: bool,
    pub installed: bool,
    pub progress: i32,
}

impl Default for VoiceConfig {
    fn default() -> Self {
        Self {
            mode: "api".into(),
            url: String::new(),
            model: String::new(),
            voice: String::new(),
            has_key: false,
            installed: false,
            progress: -1,
        }
    }
}

impl VoiceConfig {
    pub fn local(&self) -> bool {
        self.mode == "local"
    }
    pub fn active(&self) -> bool {
        if self.local() {
            self.installed
        } else {
            self.mode == "api" && !self.url.trim().is_empty()
        }
    }
    pub fn qwen(&self) -> bool {
        self.local() || self.model == "qwen3-tts"
    }
    pub fn fixed(&self) -> bool {
        !self.local() && !self.voice.trim().is_empty()
    }
    pub fn downloading(&self) -> bool {
        self.progress >= 0
    }
    fn host(&self) -> String {
        // Display just the destination. Do not expose credentials or paths.
        self.url
            .split_once("://")
            .map(|(_, rest)| {
                rest.split('/')
                    .next()
                    .unwrap_or("")
                    .rsplit('@')
                    .next()
                    .unwrap_or("")
            })
            .unwrap_or("")
            .into()
    }
}

impl AppState {
    pub fn voice_ready(self) -> bool {
        self.voice.with(VoiceConfig::active)
    }
    pub fn downloading(self) -> bool {
        self.voice.with(VoiceConfig::downloading)
    }
    pub fn voice_name(self) -> String {
        self.voice.with(|v| {
            if v.fixed() {
                v.voice.clone()
            } else {
                self.preset.with(|p| label(&VOICES, &p.voice).to_string())
            }
        })
    }
    pub fn set_voice(self, config: VoiceConfig) {
        self.preload_reset();
        self.voice_editor.set("");
        self.sound.set(config.active());
        self.voice.set(config);
        self.voice_loaded.set(true);
    }
    fn edit_voice(self, tab: &'static str) {
        self.silence();
        self.waiting.set(false);
        self.error.set(String::new());
        self.voice_editor.set(tab);
        if !tab.is_empty() {
            request_animation_frame(move || {
                if let Some(panel) = document().get_element_by_id("voice-panel") {
                    panel.scroll_into_view_with_bool(false);
                }
            });
        }
    }
    fn voice_error(self, msg: String) {
        self.error.set(msg);
        request_animation_frame(move || {
            if let Ok(Some(notice)) = document().query_selector(".problem") {
                notice.scroll_into_view_with_bool(true);
            }
        });
    }
    fn save_voice(self, data: Value) {
        if self.busy.get_untracked()
            || self.live.get_untracked()
            || self.voice.with_untracked(VoiceConfig::downloading)
        {
            return;
        }
        self.silence();
        self.error.set(String::new());
        self.busy.set(true);
        spawn_local(async move {
            let result = call::<VoiceConfig>("VoiceSave", json!([data])).await;
            self.busy.set(false);
            match result {
                Ok(cfg) => {
                    self.set_voice(cfg);
                    self.warm_voice();
                }
                Err(err) => self.voice_error(err),
            }
        });
    }
    fn install_voice(self) {
        if self.live.get_untracked()
            || self.busy.get_untracked()
            || self
                .voice
                .with_untracked(|v| v.installed || v.downloading())
        {
            return;
        }
        self.error.set(String::new());
        self.silence();
        self.waiting.set(false);
        self.voice.update(|v| v.progress = 0);
        spawn_local(async move {
            // The host picks and verifies a pinned release. Never pass a user
            // supplied URL, API credential, or path to the installer.
            match call::<VoiceConfig>("VoiceDownload", json!([])).await {
                Ok(cfg) => {
                    self.set_voice(cfg);
                    self.warm_voice();
                }
                Err(msg) => {
                    self.voice.update(|v| v.progress = -1);
                    self.voice_error(msg);
                }
            }
        });
    }
    pub fn voice_progress(self, text: &str) {
        if let Ok(n @ 0..=100) = text.parse::<i32>() {
            self.voice.update(|v| {
                if v.downloading() {
                    v.progress = v.progress.max(n)
                }
            });
        }
    }
}

#[component]
fn ApiEditor() -> impl IntoView {
    let s = expect_context::<AppState>();
    let cfg = s.voice.get_untracked();
    let url = RwSignal::new(cfg.url);
    let model = RwSignal::new(if cfg.model.is_empty() {
        "qwen3-tts".into()
    } else {
        cfg.model
    });
    let voice = RwSignal::new(cfg.voice);
    let clear = RwSignal::new(false);
    let secret = NodeRef::<leptos::html::Input>::new();
    let changed = move || s.voice.with(|saved| saved.url.trim() != url.get().trim());
    let save = move |e: web_sys::SubmitEvent| {
        e.prevent_default();
        if !e.is_trusted() || !document().has_focus().unwrap_or(false) {
            return;
        }
        let Some(el) = secret.get_untracked() else {
            return;
        };
        let key = el.value();
        el.set_value("");
        let address = url.get_untracked();
        let reset = clear.get_untracked()
            || address.trim().is_empty()
            || (key.trim().is_empty()
                && s.voice.with_untracked(|v| v.url.trim() != address.trim()));
        s.save_voice(json!({
            "mode":"api","url":address.trim(),"model":model.get_untracked().trim(),
            "voice":voice.get_untracked().trim(),"api_key":if reset{""}else{key.trim()},"clear_key":reset
        }));
    };
    view! {
        <form class="fields voice-form" autocomplete="off" on:submit=save>
            <small>{tr("仅向语音服务器发送待播报文字和音色参数，不发送麦克风音频、画面或对话模型密钥。", "Only the text to read aloud and voice settings go to the speech server. The speech server never receives mic audio, screenshots or the chat API key.")}</small>
            <label>{tr("语音接口地址", "Speech API URL")}<input type="url" required maxlength="1024" placeholder="https://example.com/v1/audio/speech" spellcheck="false"
               prop:value=url on:input=move|e|{
                   if let Some(el)=secret.get_untracked(){el.set_value("");}
                   clear.set(false);
                   url.set(event_target_value(&e));
               }/></label>
            <small>{tr("可填写基础地址或完整的 /v1/audio/speech 接口，需支持返回 24 kHz 单声道 PCM。", "Enter the base URL or the full /v1/audio/speech URL. The service must return 24 kHz mono PCM.")}</small>
            <div class="twins">
              <label>{tr("语音模型", "Speech model")}<input autocomplete="off" spellcheck="false" placeholder="qwen3-tts" required maxlength="160" prop:value=model
                  on:input=move|e|model.set(event_target_value(&e))/></label>
              <label>{tr("指定音色 ID（可选）", "Voice ID (optional)")}<input autocomplete="off" spellcheck="false" placeholder={tr("留空使用预设音色", "Leave blank to use a preset")} maxlength="160" prop:value=voice
                  on:input=move|e|voice.set(event_target_value(&e))/></label>
            </div>
            <label>{tr("语音 API Key（可选）", "Speech API key (optional)")}<input type="password" autocomplete="new-password" spellcheck="false" node_ref=secret maxlength="4096"
                disabled=move||clear.get() || url.get().trim().is_empty()
                placeholder=move||if cfg.has_key && !changed(){tr("已保存，留空保留原值", "Saved. Leave blank to keep the key")}else{tr("独立密钥，仅保存在本机", "Separate key stored on this PC")}/></label>
            <Show when=move||cfg.has_key && !changed()>
                <label class="inline"><input type="checkbox" prop:checked=clear on:change=move|e|{
                    clear.set(event_target_checked(&e));
                    if let Some(el)=secret.get_untracked(){el.set_value("");}
                }/>{tr("清除已保存的语音密钥", "Remove saved speech API key")}</label>
            </Show>
            <Show when=move||cfg.has_key && changed()>
                <small class="accent">{tr("接口地址已更改。原密钥不会发送到新地址，请按需重新填写。", "The API URL changed. Your old key won’t be sent to the new URL. Enter a key if required.")}</small>
            </Show>
            <footer><button class="primary" disabled=move||s.busy.get() type="submit">
                {tr("保存并使用", "Save and use")}
            </button>
            <button class="secondary" type="button" disabled=move||s.busy.get() on:click=move|_|s.edit_voice("")>{tr("取消", "Cancel")}</button></footer>
        </form>
    }
}

#[component]
fn LocalEditor() -> impl IntoView {
    let s = expect_context::<AppState>();
    let installed = move || s.voice.with(|v| v.installed);
    let apply = move |e: web_sys::MouseEvent| {
        if !trusted(&e) {
            return;
        }
        let current = s.voice.get_untracked();
        if current.installed {
            s.save_voice(json!({"mode":"local","url":current.url,"model":current.model,"voice":current.voice,"api_key":"","clear_key":false}));
        } else {
            s.install_voice();
        }
    };
    view! {
        <div class="voice-form">
            <strong>{tr("Qwen3-TTS 1.7B · 本机离线合成", "Qwen3-TTS 1.7B · Offline on this PC")}</strong>
            <p>{move||if installed(){tr("已检测到本机音色包，切换后无需重新下载。", "The voice pack is already installed. You can switch without downloading it again.")}else{
                tr("从 Hugging Face 下载约 2.31 GB 音色包，请预留 7 GB 可用空间。完成校验和转换后自动切换到本机播报。", "The voice pack is about 2.31 GB on Hugging Face. Allow 7 GB of free space. Playback switches to local voices after verification and conversion.")
            }}</p>
            <footer>
              <button class="primary" disabled=move||!s.safe() on:click=apply>
                {move||if installed(){tr("切换到本机音色", "Use local voices")}else{tr("下载并使用", "Download and use")}}
              </button>
              <button class="secondary" disabled=move||s.busy.get() on:click=move|_|s.edit_voice("")>{tr("取消", "Cancel")}</button>
            </footer>
        </div>
    }
}

#[component]
pub fn VoiceSettings() -> impl IntoView {
    let s = expect_context::<AppState>();
    let selected_local = move || match s.voice_editor.get() {
        "api" => false,
        "local" => true,
        _ => s.downloading() || s.voice.with(VoiceConfig::local),
    };
    let blocked = move || !s.voice_loaded.get() || s.busy.get() || s.downloading();
    let local_active = move || s.voice.with(|v| v.local() && v.installed);
    let show_warm = move || local_active() && !matches!(s.warm.get(), "" | "idle");
    view! {
        <div class="row voice-heading">
            <span class="glyph"><Icon name="listen"/></span><h2>{tr("语音播报", "Voice playback")}</h2>
            <div class="flex"></div>
            <div class="segmented" role="group" aria-label={tr("播报来源", "Voice source")}>
                <button disabled=blocked class:selected=move||!selected_local() aria-pressed=move||(!selected_local()).to_string()
                   on:click=move|_|s.edit_voice(if s.voice.with_untracked(|v|v.local() || !v.active()){"api"}else{""})>{tr("服务器 API", "Server API")}</button>
                <button disabled=blocked class:selected=selected_local aria-pressed=move||selected_local().to_string()
                   on:click=move|_|s.edit_voice(if s.voice.with_untracked(|v|v.local() && v.installed){""}else{"local"})>{tr("本机音色", "Local voices")}</button>
            </div>
        </div>
        <Show when=move||s.downloading()>
           <div class="voice-form" role="status">
              <div class="row"><span class="flex">{move||match s.voice.with(|v|v.progress){
                 100=>tr("正在完成安装", "Finishing installation"),95..=99=>tr("正在转换本机音色包", "Converting voice pack"),_=>tr("正在下载本机音色包", "Downloading voice pack")
              }}</span><strong>{move||s.voice.with(|v|format!("{}%",v.progress))}</strong></div>
              <progress aria-label={tr("音色包安装进度", "Voice pack installation progress")} max="100" value=move||s.voice.with(|v|v.progress)></progress>
              <small>{tr("安装完成后可启动本机会话。请保持应用运行。", "Keep AwesomeDive open. You can start a local session once installation finishes.")}</small>
           </div>
        </Show>
        <Show when=move||!s.downloading() && s.voice_loaded.get()>
            <Show when=move||s.voice_editor.get()=="api"><ApiEditor/></Show>
            <Show when=move||s.voice_editor.get()=="local"><LocalEditor/></Show>
            <Show when=move||s.voice_editor.get().is_empty()>
                <div class="row voice-summary">
                    <Show when=move||s.voice.with(VoiceConfig::local) fallback=move||view!{
                        <small class="flex">{move||s.voice.with(|v|if v.active(){
                            if english(){
                                format!("{} · Only text to read aloud and voice settings go to {}.", v.model, v.host())
                            }else{
                                format!("{} · 仅向 {} 发送待播报文字和音色参数。",v.model,v.host())
                            }
                        }else{tr("尚未配置播报服务，仍可使用文字和麦克风。", "Voice playback isn’t set up. You can still type or use the microphone.").to_string()})}</small>
                        <button class="sub" disabled=blocked on:click=move|_|s.edit_voice("api")>
                           <Icon name="settings"/>{move||if s.voice_ready(){tr("编辑接口", "Edit API")}else{tr("配置接口", "Set up API")}}
                        </button>
                    }>
                       <small class="flex">{tr("Qwen3-TTS 1.7B · 本机离线合成", "Qwen3-TTS 1.7B · Offline on this PC")}</small>
                       <Show when=show_warm>
                           <span class="badge" role="status" class:green=move||s.warm.get()=="ready" class:red=move||s.warm.get()=="error">
                            <i class="dot"></i>{move||match s.warm.get(){"loading"=>tr("语音预热中", "Warming up"),"ready"=>tr("语音已就绪", "Voice ready"),_=>tr("预热未完成", "Warm-up incomplete")}}
                           </span>
                           <Show when=move||s.warm.get()=="error">
                             <button class="sub" on:click=move|_|{s.error.set(String::new());s.warm_voice()}>{tr("重试预热", "Retry warm-up")}</button>
                           </Show>
                       </Show>
                       <Show when=move||!local_active()><button class="sub" disabled=blocked on:click=move|_|s.edit_voice("local")>{tr("下载音色包", "Download voice pack")}</button></Show>
                    </Show>
                </div>
            </Show>
        </Show>
    }
}

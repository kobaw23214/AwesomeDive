use crate::i18n::{english, tr};
use crate::session_tools::{DraftTools, SessionTools};
use crate::voice_settings::{VoiceConfig, VoiceSettings};
use crate::{Icon, state::*, trusted};
use leptos::prelude::*;
use serde_json::json;
use wasm_bindgen::JsCast;

#[component]
pub fn Editor() -> impl IntoView {
    let s = expect_context::<AppState>();
    let cfg = s.config.get_untracked();
    let url = RwSignal::new(cfg.base_url);
    let model = RwSignal::new(cfg.model);
    let vision = RwSignal::new(cfg.vision_model);
    let thinking = RwSignal::new(cfg.thinking);
    let clear = RwSignal::new(false);
    let secret = NodeRef::<leptos::html::Input>::new();
    let save = move |ev: web_sys::SubmitEvent| {
        ev.prevent_default();
        if !ev.is_trusted() || !document().has_focus().unwrap_or(false) {
            return;
        }
        let Some(key) = secret.get_untracked() else {
            return;
        };
        let k = key.value();
        key.set_value("");
        s.save(
            json!({"base_url":url.get_untracked().trim(),"model":model.get_untracked().trim(),
            "vision_model":vision.get_untracked().trim(),"thinking":thinking.get_untracked(),
            "api_key":k.trim(),"clear_key":clear.get_untracked()}),
        );
    };
    let changed = move || {
        s.config
            .with(|v| v.has_key && v.base_url != url.get().trim().trim_end_matches('/'))
    };
    view! {
        <p>{tr("客户端直接访问兼容 OpenAI Chat Completions 的模型接口。", "AwesomeDive connects directly to an API that supports OpenAI Chat Completions.")}</p>
        <form autocomplete="off" class="card fields" on:submit=save>
            <label>{tr("模型接口地址", "Model API URL")}<input type="url" spellcheck="false" required maxlength="1024" prop:value=url on:input=move|e|url.set(event_target_value(&e))/></label>
            <div class="twins">
              <label>{tr("对话模型", "Chat model")}<input required spellcheck="false" maxlength="160" prop:value=model on:input=move|e|model.set(event_target_value(&e))/></label>
              <label>{tr("视觉模型（可选）", "Vision model (optional)")}<input spellcheck="false" placeholder={tr("留空沿用对话模型", "Leave blank to use the chat model")} maxlength="160" prop:value=vision on:input=move|e|vision.set(event_target_value(&e))/></label>
            </div>
            <label>"API Key"<input node_ref=secret disabled=move||clear.get() type="password" spellcheck="false" autocomplete="new-password" maxlength="4096"
               placeholder=move||if cfg.has_key && !changed() {tr("已保存，留空保留原值", "Saved. Leave blank to keep the key")}else{tr("仅保存在当前 Windows 账户", "Stored only in this Windows account")}/></label>
            <Show when=changed><p class="red">{tr("接口已变更，请重新输入密钥。保存后将清除旧密钥。", "The API URL changed. Enter your key again. Saving will remove the previous key.")}</p></Show>
            <div class="row wrap">
              <label class="inline"><input type="checkbox" prop:checked=thinking on:change=move|e|thinking.set(event_target_checked(&e))/>{tr("开启深度思考", "Enable reasoning")}</label>
              <Show when=move||cfg.has_key><label class="inline"><input type="checkbox" prop:checked=clear on:change=move|e|clear.set(event_target_checked(&e))/>{tr("清除已保存的密钥", "Remove saved key")}</label></Show>
            </div>
            <small>{tr("使用支持图像输入的模型。密钥由 Windows 按当前用户加密存储。", "Use a model that accepts images. Windows encrypts the key for your account.")}</small>
            <footer>
                <button type="submit" class="primary" disabled=move||s.busy.get()>{tr("保存配置", "Save settings")}</button>
                <button type="button" class="secondary" disabled=move||s.busy.get() on:click=move|_|s.switch(0)>{tr("取消", "Cancel")}</button>
            </footer>
        </form>
    }
}

fn style_name(value: &str, name: &'static str) -> &'static str {
    match value {
        "natural" => tr(name, "Natural"),
        "warm" => tr(name, "Warm"),
        "bright" => tr(name, "Bright"),
        "calm" => tr(name, "Calm"),
        _ => name,
    }
}

#[component]
fn VoicePanel() -> impl IntoView {
    let s = expect_context::<AppState>();
    let update = move |e| s.settings(|v| v.voice = event_target_value(&e));
    let loading = move || s.play.get() == "loading";
    let working = move || loading() || s.play.get() == "talking";
    view! {
        <div class="voice">
          <Show when=move||!s.voice.with(VoiceConfig::fixed) fallback=move||view!{
              <div class="fixed-voice"><span>{tr("音色", "Voice")}</span><strong title=move||s.voice_name()>{move||s.voice_name()}</strong></div>
          }>
          <label><span>{tr("音色", "Voice")}</span><select on:change=update>
            {VOICES.into_iter().map(|(value,name)|view!{<option value=value selected=move||s.preset.with(|p|p.voice==value)>{name}</option>}).collect_view()}
          </select></label>
          </Show>
          <Show when=move||s.voice.with(VoiceConfig::qwen)>
          <label><span>{tr("情绪", "Style")}</span><select on:change=move|e|s.settings(|v|v.style=event_target_value(&e))>
            {STYLES.into_iter().map(|(value,name)|view!{<option value=value selected=move||s.preset.with(|p|p.style==value)>{style_name(value,name)}</option>}).collect_view()}
          </select></label>
          </Show>
          <label class="speed"><span>{tr("语速", "Speed")}</span><input type="range" min="0.75" max="1.35" step="0.05" prop:value=move||s.preset.with(|p|p.rate.to_string())
            on:input=move|e|if let Ok(v)=event_target_value(&e).parse(){s.settings(|p|p.rate=v)}/>
            <output>{move||s.preset.with(|p|format!("{}×",p.rate))}</output>
          </label>
          <button class="secondary mini" disabled=move||s.busy.get() || (!s.preview.get() && working()) || s.running.get()!="idle" || s.standby.get()
             on:click=move|e|if trusted(&e){s.sample()}>
             {move||if s.preview.get(){view!{<Icon name="stop"/> {tr("停止试听", "Stop preview")}}.into_any()}else{view!{<Icon name="play"/> {tr("试听", "Preview")}}.into_any()}}
          </button>
        </div>
        <Show when=move||s.preview.get() && loading()>
          <small class="accent" role="status">{move||if s.buffered.get(){tr("当前生成速度偏慢，正在缓冲试听音频…", "Speech generation is slow. Buffering preview…")}else if s.voice.with(VoiceConfig::local) {tr("正在用本机 Qwen3-TTS 合成试听音频，首次加载可能需要一些时间…", "Generating a preview with Qwen3-TTS on this PC. The first preview may take longer.")}else{tr("正在从语音服务器获取试听音频…", "Getting a preview from the speech server…")}}</small>
        </Show>
    }
}

#[component]
fn Timing() -> impl IntoView {
    let s = expect_context::<AppState>();
    view! {
        <Show when=move||!s.timing.get().is_empty()>
            <section class="stats" title={tr("从语音结束时开始计时", "Times are measured from the end of the spoken prompt")}>
              <div><b>{tr("语音自测", "Voice test")}</b><span>{tr("句末至识别", "To text")}</span><span>{tr("句末至首音", "To first audio")}</span><span>{tr("句末至播完", "To finish")}</span><span>{tr("播放方式", "Playback")}</span><span>{tr("播放断流", "Dropouts")}</span></div>
              {move||s.timing.get().into_iter().filter(|row|row.len()==7).map(|r|view!{
                <div><span>{if english(){format!("Run {}",r[0])}else{format!("第 {} 次",r[0])}}</span><span>{format!("{} ms",r[1])}</span><span>{format!("{} ms",r[2])}</span><span>{format!("{} ms",r[3])}</span>
                   <span>{match r[6].as_str(){"stream"=>tr("流式", "Streaming"),"buffered"=>tr("短句缓冲", "Buffered"),_=>tr("混合", "Mixed")}}</span>
                   <span class:red={r[4]!="0"}>{if r[4]=="0"{tr("无", "None").into()}else if english(){format!("{} · {} ms",r[4],r[5])}else{format!("{} 次 · {} ms",r[4],r[5])}}</span></div>
              }).collect_view()}
            </section>
        </Show>
    }
}

#[component]
pub fn Local() -> impl IntoView {
    let s = expect_context::<AppState>();
    let saved = move || s.config.with(Config::usable);
    let remote = move || s.snapshot.with(Snapshot::remote);
    // Only re-entering the page or an explicit self-test can trigger
    // another warm-up after a session has been deliberately closed.
    let entered_idle = s.warm.get_untracked() == "idle" && !s.live.get_untracked();
    let attempted = RwSignal::new(false);
    Effect::new(move |_| {
        if !attempted.get_untracked()
            && s.loaded.get()
            && !remote()
            && !s.live.get()
            && saved()
            && s.voice
                .with(|v| v.local() && v.installed && !v.downloading())
            && (s.warm.get_untracked().is_empty()
                || entered_idle && s.warm.get_untracked() == "idle")
            && !document().hidden()
        {
            attempted.set(true);
            s.warm_voice();
        }
    });
    view! {
      <Show when=move||!s.live.get() fallback=||view!{<Session/>}>
        <Show when=remote><div class="notice row"><span class="flex">{tr("请先停止服务器连接，再使用本机模式。", "Disconnect from the server before starting a local session.")}</span><button class="sub" on:click=move|_|s.switch(1)>{tr("服务器连接", "Server connection")}<Icon name="arrow"/></button></div></Show>
        <section class="card welcome">
          <div class="row">
            <div class="flex"><h2>{tr("本机独立运行", "Standalone mode")}</h2><p>{tr("直接与自己的模型对话，按需查看和操作桌面。", "Use your own model to chat and work on this PC.")}</p></div>
            <button class="secondary mini" disabled=move||!s.loaded.get() || s.busy.get() on:click=move|_|s.switch(4)><Icon name="settings"/>{tr("模型设置", "Model settings")}</button>
          </div>
          <div class="engine row">
            <Icon name="pc"/>
            <div class="flex"><strong>{move||s.config.with(|v|if v.model.is_empty(){tr("正在读取模型…", "Loading model settings…").to_string()}else{v.model.clone()})}</strong>
              <small>{move||s.config.with(|v|format!("{} · {}{}",
                if v.vision_model.is_empty(){tr("视觉沿用对话模型", "Vision uses the chat model")}else{v.vision_model.as_str()},tr("思考", "Reasoning "),if v.thinking{tr("开启", "on")}else{tr("关闭", "off")}))}</small></div>
            <span class="badge" class:green=saved><i class="dot"></i>{move||if saved(){tr("已配置", "Configured")}else{tr("待配置", "Setup needed")}}</span>
          </div>
          <div class="disclosure row"><Icon name="shield"/>
            <p>{tr("启动后，桌面画面、控件文字和对话将按需发往 ", "During a session, AwesomeDive sends screenshots, control labels and conversation text as needed to ")}
              <bdi>{move||s.config.with(|c|c.base_url.split('/').nth(2).unwrap_or(tr("所选模型", "the selected model")).to_string())}</bdi>{tr("。请移开私人窗口和通知。", ". Hide private windows and notifications before you start.")}
              {move||if s.snapshot.with(|v|v.high_integrity){tr("当前可操作管理员窗口。", " AwesomeDive can control administrator windows.")}else{""}}
            </p>
          </div>
          <footer>
            <button class="primary" disabled=move||!s.safe() || s.downloading() on:click=move|e|if trusted(&e){if s.config.with_untracked(Config::usable){s.begin(false)}else{s.switch(4)}}>
                <Icon name="play"/>{move||if saved(){tr("启动本机会话", "Start local session")}else{tr("配置本机模型", "Set up model")}}
            </button>
            <Show when=saved>
             <button class="secondary" title={tr("在主窗口打字，不开麦克风，不朗读。桌面权限与语音会话相同。", "Type in the main window with the microphone and voice playback off. Desktop permissions stay the same.")}
              disabled=move||!s.safe() || s.downloading() on:click=move|e|if trusted(&e){s.begin_text()}><Icon name="key"/>{tr("仅文字启动", "Text only")}</button>
            </Show>
            <small>{tr("普通启动会开启麦克风并收为悬浮图标", "Starting a voice session turns on the mic and shows a floating icon.")}</small>
          </footer>
        </section>
        <section id="voice-panel" class="card audio">
          <VoiceSettings/>
          <Show when=move||s.voice_ready() && !s.downloading() && s.voice_editor.get().is_empty()>
          <VoicePanel/>
          <div class="check row">
            <small class="flex">{move||if s.waiting.get(){tr("语音预热中，完成后将自动开始自测。保持应用在前台。", "Warming up speech. Keep this window in front. The test will start automatically.")}else{tr("用合成语音向当前模型提问三次「3 加 5 等于几？」并播放回答。不开麦克风，不读屏。", "Asks your model “What is 3 plus 5?” three times in synthesized Mandarin and plays the replies. No mic or screen capture.")}}</small>
            <button class="sub" disabled=move||!s.waiting.get() && (!s.safe() || !saved() || s.preview.get()) on:click=move|e|if trusted(&e){s.test_voice()}>{move||if s.waiting.get(){tr("取消等待", "Cancel test")}else{tr("语音自测", "Voice test")}}<Icon name="arrow"/></button>
          </div>
          <Timing/>
          </Show>
        </section>
      </Show>
    }
}

#[component]
fn Session() -> impl IntoView {
    let s = expect_context::<AppState>();
    let expanded = RwSignal::new(false);
    let recording = move || s.mic.get() != "off";
    let composing = move || s.play.get() == "loading";
    let working = move || s.running.get() != "idle";
    let send = move || s.send_draft();
    let blocked = move || s.input.with(|i| i.blocked);
    let review = move || s.input.with(|i| i.review.is_some());
    let composing_text = RwSignal::new(false);
    let caption = move || {
        if blocked() {
            return tr("已停止请求", "Requests stopped").to_string();
        }
        if s.standby.get() {
            return tr(
                "对话已暂停，唤醒后桌面任务仍保持暂停",
                "Chat paused. Desktop tasks will stay paused when you resume chat.",
            )
            .to_string();
        }
        if !s.partial.get().is_empty() {
            return s.partial.get();
        }
        if let Some((_, text)) = s.step_note.get() {
            return text;
        }
        if s.mic.get() == "loading" {
            return if english() {
                format!("Loading speech recognition {}%", s.progress.get())
            } else {
                format!("加载本地语音模型 {}%", s.progress.get())
            };
        }
        if s.testing.get() {
            let run = (s.timing.get().len() + 1).min(3);
            return if english() {
                format!("Voice test · {run} / 3 · Mic off")
            } else {
                format!("合成语音自测 · {run} / 3 · 麦克风未开启")
            };
        }
        if recording() {
            tr(
                "正在听 · 说“结束对话”可退出",
                "Listening · Say “end chat” to exit",
            )
            .to_string()
        } else {
            tr("麦克风已关闭", "Mic off").to_string()
        }
    };
    view! {
        <section class="chat">
          <div class="row toolbar">
            <span class="badge green"><i class="dot"></i>{move||if blocked(){tr("已停止", "Stopped")}else if review(){tr("等你确认", "Awaiting approval")}else if s.input.with(|i|i.has_pending() && !working() && !s.standby.get()){tr("待你处理", "Needs attention")}else if s.standby.get(){tr("对话暂停", "Chat paused")}else if s.running.get()=="paused"{tr("任务暂停", "Task paused")}else if working(){tr("正在操作", "Working")}else if !s.activity.get().is_empty(){s.activity.get()}else if recording(){tr("正在听", "Listening")}else{tr("等待输入", "Ready")}}</span>
            <strong class="flex">{move||s.config.with(|v|v.model.clone())}</strong>
            <Show when=move||!s.testing.get()>
              <button class="sub speaker-name" disabled=move||!s.voice_ready() || blocked() aria-expanded=move||expanded.get().to_string() on:click=move|_|expanded.update(|v|*v = !*v)>
                <span>{move||if s.voice_ready(){s.preset.with(|p|format!("{} · {}×",s.voice_name(),p.rate))}else{tr("未配置播报", "Voice not set up").into()}}</span><Icon name="down"/>
              </button>
            </Show>
            <Show when=move||working() && !s.standby.get() && !review() && !blocked()>
              <button class="sub" on:click=move|_|if s.running.get_untracked()=="paused"{s.ctrl("resume")}else{s.ctrl("pause")}>
                {move||if s.running.get()=="paused"{tr("继续", "Resume")}else{tr("暂停", "Pause")}}
              </button>
              <button class="sub red" on:click=move|_|s.ctrl("stop")>{tr("停止任务", "Stop task")}</button>
            </Show>
            <button class="secondary mini" on:click=move|_|s.end()><Icon name="power"/>{tr("退出", "Exit")}</button>
          </div>
          <Show when=move||expanded.get() && !blocked()><div class="speech"><VoicePanel/></div></Show>
          <Show when=move||!s.testing.get()><SessionTools/></Show>
          <Timing/>
          <div id="messages" class="messages" data-follow=move||s.follow.get().to_string() role="log" aria-label={tr("本机对话", "Local chat")}
            on:scroll=move|e|{
                if let Some(el)=e.target().and_then(|v|v.dyn_into::<web_sys::HtmlElement>().ok()){
                    s.follow.set(el.scroll_height()-el.scroll_top()-el.client_height()<44);
                }
            }>
            <Show when=move||s.messages.with(|v|v.is_empty())>
             <div class="empty">
               <span class="glyph"><Icon name="listen"/></span>
               <h2>{move||if s.testing.get(){tr("正在准备合成语音", "Preparing test audio")}else{tr("想让我做什么？", "What can I help with?")}}</h2>
               <p>{move||if s.testing.get(){tr("等待本机语音识别就绪", "Waiting for speech recognition to start")}else{tr("说话或输入任务，操作时可以随时提问、补充要求或改口。", "Speak or type a task. You can ask questions, add details or change instructions at any time.")}}</p>
             </div>
            </Show>
            // Lines are append-only until the session exits. Keep earlier nodes
            // mounted during deltas so scroll position and open receipts survive.
            <For each=move||0..s.messages.with(Vec::len) key=|index|*index
                children=move|index|view!{<Message index=index/>}/>
          </div>
          <Show when=move||!s.follow.get()><button class="latest" aria-label={tr("消息底部", "Jump to latest message")} on:click=move|_|action("scroll","")><Icon name="down"/></button></Show>
          <div class="caption row">
            <span class="flex">{caption}</span>
            <Show when=move||s.play.get()=="talking" || composing()>
              <button disabled=move||s.testing.get() on:click=move|_|s.silence()>
                {move||if composing(){if s.buffered.get(){tr("正在缓冲短句", "Buffering")}else{tr("正在合成语音", "Generating speech")}}else{tr("正在播报", "Speaking")}}
                {move||if s.testing.get(){""}else{tr(" · 点击打断", " · Click to interrupt")}}
              </button>
            </Show>
            <ActionReceipts/>
            <span>{move||{
                let count=s.count.get();
                if !english(){format!("{count} 次模型请求")}
                else if count==1{"1 model request".to_string()}
                else{format!("{count} model requests")}
            }}</span>
          </div>
          <DraftTools/>
          <div class="compose row">
            <button disabled=move||s.testing.get() || blocked() || !s.voice_ready() aria-label=move||if !s.voice_ready(){tr("未配置播报", "Voice not set up")}else if s.sound.get(){tr("关闭播报", "Turn off voice playback")}else{tr("开启播报", "Turn on voice playback")} on:click=move|_|{
                s.sound_on(!s.sound.get_untracked());
            }>{move||if s.sound.get(){view!{<Icon name="speaker"/>}.into_any()}else{view!{<Icon name="quiet"/>}.into_any()}}</button>
            <button class:recording=recording disabled=move||s.testing.get()||blocked() aria-label=move||if recording(){tr("关闭麦克风", "Turn off microphone")}else{tr("开启麦克风", "Turn on microphone")}
                on:click=move|e|if trusted(&e){s.toggle_mic(s.mic.get_untracked()=="off")}>
                {move||if recording(){view!{<Icon name="mic"/>}.into_any()}else{view!{<Icon name="off"/>}.into_any()}}
            </button>
            <Show when=move||s.standby.get() fallback=move||view!{
              <input class="flex" maxlength="512" aria-label={tr("消息", "Message")} placeholder={tr("提问或输入电脑任务，按回车发送", "Ask a question or describe a task. Press Enter to send.")}
                prop:value=s.composer disabled=move||s.testing.get() || s.busy.get() || blocked()
                on:compositionstart=move|_|composing_text.set(true)
                on:compositionend=move|_|composing_text.set(false)
                on:input=move|e|{s.input.update(|i|i.revision+=1);s.composer.set(event_target_value(&e));}
                on:keydown=move|e|if !composing_text.get_untracked() && !e.is_composing() && e.key_code()!=229 && e.key()=="Enter" && !e.repeat(){e.prevent_default();send()}/>
              <button class="primary" aria-label={tr("发送消息", "Send message")} disabled=move||s.composer.with(|v|v.trim().is_empty())||s.testing.get()||s.busy.get()||composing_text.get()||s.input.with(|i|i.submitting||i.blocked) on:click=move|_|send()><Icon name="up"/></button>
            }>
              <button class="primary flex" on:click=move|_|s.wake()>{tr("继续对话", "Resume chat")}</button>
            </Show>
          </div>
        </section>
    }
}

#[component]
fn ActionReceipts() -> impl IntoView {
    let s = expect_context::<AppState>();
    let rows = Memo::new(move |_| s.input.with(|i| i.receipts.clone()));
    view! {
        <Show when=move||rows.with(|r| !r.is_empty())>
          <details class="action-receipts" on:keydown=move|e|{
            if e.key()=="Escape"
                && let Some(el)=e.target().and_then(|v|v.dyn_into::<web_sys::Element>().ok())
                && let Ok(Some(panel))=el.closest("details")
            {
                let _=panel.remove_attribute("open");
            }
          }>
            <summary>{tr("操作回执", "Action log")}</summary>
            <div class="action-list" role="region" aria-label={tr("最近操作回执", "Recent action log")}>
              <strong>{tr("最近操作", "Recent actions")}</strong><span>{tr("按消息编号核对 · 最多保留 8 条", "Last 8 actions by message number")}</span>
              <ol tabindex="0">
                <For each=move||rows.get() key=|r|r.serial children=move|r|view!{
                  <li>
                   <span>{format!("#{}",r.turn)}</span>
                   <span>{r.kind}</span>
                   <span class:uncertain=r.uncertain>{r.status}</span>
                  </li>
                }/>
              </ol>
            </div>
          </details>
        </Show>
    }
}

#[component]
fn Message(index: usize) -> impl IntoView {
    let s = expect_context::<AppState>();
    let line = Memo::new(move |_| {
        s.messages
            .with(|items| items.get(index).cloned().unwrap_or_default())
    });
    let mine = line.with_untracked(|v| v.user);
    let body = Memo::new(move |_| {
        line.with(|v| {
            if mine {
                v.text.clone()
            } else {
                markdown(&v.text)
            }
        })
    });
    let receipt = move || line.with(|v| v.receipt.is_some());
    view! {
      <div class="line" class:user=mine class:failed=move||line.with(|v|v.failed) class:receipt=receipt>
         {if mine {view!{<div class="bubble">{move||body.get()}</div>}.into_any()}
          else {view!{
             <Show when=move||!receipt()>
                 <div class="bubble answer" class:pending=move||line.with(|v|v.pending) inner_html=move||body.get()></div>
             </Show>
          }.into_any()}}
         <Show when=move||line.with(|v|!v.pending)>
           <div class="line-info">
             <small class="message-meta" title=move||line.with(Line::rate_hint)>{move||line.with(Line::metadata)}
              {move||line.with(|m|if mine && s.input.with(|i|i.receipts.iter().any(|r| r.turn == m.turn)){format!(" · #{}",m.turn)}else{String::new()})}
             </small>
             <Show when=receipt>
               <details><summary>{tr("查看操作记录", "View action details")}</summary><div class="answer"
                 inner_html=move||line.with(|v|markdown(v.receipt.as_deref().unwrap_or_default()))></div></details>
             </Show>
           </div>
         </Show>
      </div>
    }
}

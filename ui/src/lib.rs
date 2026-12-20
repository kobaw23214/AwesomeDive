use crate::i18n::tr;
mod i18n;
mod interaction;
mod local;
mod server;
mod session_tools;
mod state;
mod voice_settings;
use leptos::prelude::*;
use local::{Editor, Local};
use serde_json::json;
use server::{Connection, History, Settings};
use state::*;
use wasm_bindgen::prelude::*;

#[wasm_bindgen(start)]
pub fn main() {
    leptos::mount::mount_to_body(App);
}

fn trusted(e: &web_sys::MouseEvent) -> bool {
    e.is_trusted() && document().has_focus().unwrap_or(false) && !document().hidden()
}

#[component]
fn Icon(name: &'static str) -> impl IntoView {
    let d = match name {
        "listen" => "M3 11v2m4-6v10m5-14v18m5-15v12m4-8v4",
        "link" => {
            "M10 13a5 5 0 0 0 7.5.5l3-3a5 5 0 0 0-7-7l-1.7 1.7M14 11a5 5 0 0 0-7.5-.5l-3 3a5 5 0 0 0 7 7l1.7-1.7"
        }
        "history" => "M3 5v5h5M3 10a9 9 0 1 1 .5 6M12 7v5l3 2",
        "shield" => "M12 2 4 5v6q0 7 8 11 8-4 8-11V5zM9 12l2 2 4-4",
        "settings" => {
            "M3 7h5m4 0h9M3 17h10m4 0h4M8 7a2 2 0 1 0 4 0 2 2 0 1 0-4 0m5 10a2 2 0 1 0 4 0 2 2 0 1 0-4 0"
        }
        "pc" => "M4 3h16q2 0 2 2v11q0 2-2 2H4q-2 0-2-2V5q0-2 2-2M12 18v3m-5 0h10",
        "play" => "M7 4 20 12 7 20Z",
        "hide" => "M4 17v3h16v-3M12 3v12m-5-5 5 5 5-5",
        "mic" => "M9 5a3 3 0 1 1 6 0v7a3 3 0 1 1-6 0zM5 11v1a7 7 0 0 0 14 0v-1M12 19v3",
        "off" => {
            "M3 3l18 18M9 9v3a3 3 0 0 0 5 2m1-5V5a3 3 0 0 0-6-1M5 11v1a7 7 0 0 0 12 5m2-4v-2M12 19v3"
        }
        "speaker" => "M3 9h4l5-5v16l-5-5H3zM16 8q4 4 0 8m3-11q7 7 0 14",
        "quiet" => "M3 9h4l5-5v16l-5-5H3zM16 10l5 5m0-5-5 5",
        "x" => "M6 6l12 12M6 18 18 6",
        "up" => "M12 20V4m-7 7 7-7 7 7",
        "down" => "M6 9l6 6 6-6",
        "stop" => "M6 6h12v12H6z",
        "pause" => "M8 5v14m8-14v14",
        "power" => "M12 2v10m-5-7a9 9 0 1 0 10 0",
        "key" => "M14 14a6 6 0 1 0-4-4L2 18v4h5v-3h3v-2zM16 8h.1",
        _ => "M4 12h16m-6-6 6 6-6 6",
    };
    view! {<svg viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round"><path d=d/></svg>}
}

#[component]
fn App() -> impl IntoView {
    let s = AppState::new();
    if js_sys::Reflect::get(&window(), &JsValue::from_str("__DIVE_CONNECTION__"))
        .ok()
        .and_then(|v| v.as_bool())
        == Some(true)
    {
        s.page.set(1);
    }
    provide_context(s);
    s.start_events();
    s.watch_badge();
    // Keep listeners and the session at the root. Rebuild only the shell on
    // a successful language change so static labels and attributes update too.
    view! { {move || { s.english.track(); view!{<Shell/>} }} }
}

#[component]
fn Shell() -> impl IntoView {
    let s = expect_context::<AppState>();
    let pages = [
        ("listen", tr("本机 Dive", "Local Dive")),
        ("link", tr("服务器连接", "Server connection")),
        ("history", tr("任务记录", "Activity")),
        ("settings", tr("设置", "Settings")),
    ];
    let remote = move || s.snapshot.with(Snapshot::remote);
    view! {
        <div class="shell">
          <aside>
            <div class="brand"><img src="/brand.svg" alt="" width="34" height="34"/>AwesomeDive</div>
            <nav aria-label=tr("主菜单", "Main navigation")>
             {pages.into_iter().enumerate().map(|(id,(key,title))|{
                let id=id as u8;
                view!{<button class:selected=move||s.page.get()==id || (id==0 && s.page.get()==4)
                    disabled=move||s.live.get() || s.busy.get() on:click=move|_| s.switch(id)>
                  <Icon name=key/>{title}</button>}
             }).collect_view()}
            </nav>
            <div class="spacer"></div>
            <Show when=move||s.live.get() || remote()>
                <button class="danger block" disabled=move||s.busy.get() on:click=move|_|{
                    if s.live.get_untracked(){s.end()}else{s.remote("stop",json!({}))}
                }><Icon name="stop"/>{move||if s.live.get(){tr("退出本机会话", "End session")}else{tr("停止并断开", "Stop and disconnect")}}</button>
            </Show>
            <div class="hotkey">{tr("本机急停", "Emergency stop")}<div><kbd>Ctrl</kbd>" + "<kbd>Alt</kbd>" + "<kbd>F10</kbd></div>
              <Show when=move|| s.loaded.get() && !s.live.get() && s.snapshot.with(|v|!v.hotkey)><small class="red">{tr("急停快捷键不可用", "Emergency shortcut unavailable")}</small></Show>
            </div>
            <div class="device"><Icon name="pc"/><div class="flex"><strong>{move||s.snapshot.with(|v|if v.computer.is_empty(){"Windows PC".to_owned()}else{v.computer.clone()})}</strong>
              <small>{move||if s.live.get(){tr("本机独立运行", "Standalone mode")}else{s.snapshot.with(Snapshot::status)}}</small></div><i class="dot" class:active=move||s.live.get()||remote()></i>
            </div>
          </aside>
          <main class:live=move||s.live.get()>
            <header class="row"><h1 class="flex">{move|| if s.page.get()==4{tr("模型设置", "Model settings")}else{pages[s.page.get() as usize].1}}</h1>
              <Show when=move||!s.live.get()>
                <button class="sub" disabled=move||s.busy.get() on:click=move|_|s.remote("hide",json!({}))><Icon name="hide"/>{tr("收起到托盘", "Minimize to tray")}</button>
              </Show>
              <Show when=move||s.live.get() && !s.testing.get()>
                <button class="sub" title=tr("本机会话会继续，点击桌面上的 Dive 图标可展开", "The session will keep running. Click the Dive icon to reopen it.") disabled=move||s.busy.get() on:click=move|e|if trusted(&e){s.collapse()}><Icon name="hide"/>{tr("收起为图标", "Minimize to icon")}</button>
              </Show>
            </header>
            <Show when=move||!s.error.get().is_empty()>
              <div class="problem row" role="alert"><span class="flex">{move||s.error.get()}</span>
                <button aria-label=tr("关闭提示", "Dismiss") on:click=move|_|s.error.set(String::new())><Icon name="x"/></button>
              </div>
            </Show>
            {move||match s.page.get() {
                1=>view!{<Connection/>}.into_any(),
                2=>view!{<History/>}.into_any(),
                3=>view!{<Settings/>}.into_any(),
                4=>view!{<Editor/>}.into_any(),
                _=>view!{<Local/>}.into_any()
            }}
          </main>
        </div>
    }
}

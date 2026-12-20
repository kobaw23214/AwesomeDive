use crate::i18n::tr;
use crate::{Icon, state::*, trusted};
use leptos::prelude::*;
use serde_json::json;

#[component]
fn Sharing() -> impl IntoView {
    let s = expect_context::<AppState>();
    view! {
        <div class="summary">
            <p>{tr("连接后，配对账号的 Agent 可点击、输入、启动和切换应用。配对账号可实时预览所有显示器，本机会显示共享浮标。", "When connected, the paired account’s agent can click, type, open apps and switch between them. The account can view all displays live. A sharing indicator appears on this PC.")}</p>
            <p>{tr("实时任务会向配对服务器和所选模型发送所有显示器的画面，可能包含高权限窗口、通知和私人信息。请先移开私人内容。", "Live tasks send images of all displays to the paired server and selected model. These can include administrator windows, notifications and private information. Hide private content first.")}</p>
            <p><strong>{move|| if s.snapshot.with(|v|v.high_integrity){tr("高权限模式 · 可操作管理员窗口，启动的程序可能继承高权限。", "Administrator mode · The agent can control elevated windows. Apps it opens may also run as administrator.")}else{tr("普通模式 · 可操作同级或更低权限的窗口。", "Standard mode · The agent can control windows at the same or a lower privilege level.")}}</strong></p>
            <p>{tr("使用键鼠不会自动中断任务。点击「停止并断开」或从托盘停止共享。", "Using the keyboard or mouse does not stop the task. Select “Stop and disconnect” here or in the system tray to stop sharing.")}</p>
        </div>
    }
}
#[component]
fn Pair() -> impl IntoView {
    let s = expect_context::<AppState>();
    let server = RwSignal::new(String::new());
    let pin = RwSignal::new(String::new());
    let name = RwSignal::new(s.snapshot.with_untracked(|v| v.computer.clone()));
    let send = move |ev: web_sys::SubmitEvent| {
        ev.prevent_default();
        if !ev.is_trusted() || !document().has_focus().unwrap_or(false) {
            return;
        }
        let hash = pin
            .get_untracked()
            .chars()
            .filter(|c| !c.is_whitespace() && !matches!(c, ':' | '-'))
            .collect::<String>()
            .to_lowercase();
        if hash.len() != 64 || !hash.bytes().all(|b| b.is_ascii_hexdigit()) {
            s.error.set(
                tr(
                    "请核对 64 位 SHA-256 证书指纹。",
                    "Check the 64-digit SHA-256 certificate fingerprint.",
                )
                .into(),
            );
            return;
        }
        s.remote("pair",json!({"name":name.get_untracked().trim(),"server":server.get_untracked().trim().trim_end_matches('/'),"pin":hash}));
    };
    view! {
        <p>{tr("从兼容服务器获取连接信息。使用 Pogo 时，打开「电脑管理 → 添加电脑」。", "Get the connection details from your server. In Pogo, go to Computer management → Add computer.")}</p>
        <form class="card fields" on:submit=send autocomplete="off">
            <label>{tr("设备网关地址", "Device gateway URL")}<input type="url" required maxlength="256" spellcheck="false" placeholder="https://192.168.1.20:8443" on:input=move|e|server.set(event_target_value(&e))/></label>
            <label>{tr("服务器证书指纹 · SHA-256", "Server certificate fingerprint · SHA-256")}<input class="mono" maxlength="192" spellcheck="false" required placeholder=tr("粘贴 64 位十六进制指纹", "Paste the 64-digit hexadecimal fingerprint") on:input=move|e|pin.set(event_target_value(&e))/></label>
            <label>{tr("本机名称", "Computer name")}<input required maxlength="40" prop:value=name on:input=move|e|name.set(event_target_value(&e))/></label>
            <p>{tr("请通过可信渠道核对服务器指纹。配对后需要在本机确认才能连接。", "Verify the server fingerprint through a trusted channel. After pairing, confirm the connection on this PC.")}</p>
            <footer><button class="primary" disabled=move||!s.safe()>{tr("申请配对码", "Get pairing code")}<Icon name="arrow"/></button></footer>
        </form>
    }
}
#[component]
pub fn Connection() -> impl IntoView {
    let s = expect_context::<AppState>();
    let moving = move || s.snapshot.with(Snapshot::remote);
    let unknown = move || !s.loaded.get();
    let armed = RwSignal::new(false);
    view! {
        <Show when=move||s.loaded.get() fallback=||view!{<p>{tr("正在读取连接状态…", "Checking connection…")}</p>}>
            <Show when=move||s.snapshot.with(|v|!v.message.is_empty())><div class="notice">{move||s.snapshot.with(|v|v.message.clone())}</div></Show>
            <Show when=move||s.snapshot.with(|v|!v.paired && !v.remote())><Pair/></Show>
            <Show when=move||s.snapshot.with(|v|v.phase=="pairing")>
                <section class="card">
                    <h2>{tr("等待配对", "Waiting for pairing")}</h2>
                    <p>{tr("将配对码和设备指纹前 12 位填入服务器，只提供给你信任的管理员。配对码最多 5 分钟内有效。", "Enter the pairing code and the first 12 characters of the device fingerprint on the server. Only share them with a trusted administrator. The code expires within 5 minutes.")}</p>
                    <code class="code">{move||s.snapshot.with(|v|v.code.clone())}</code>
                    <code>{move||s.snapshot.with(|v|v.fingerprint.clone())}</code>
                    <footer><button class="secondary" disabled=move||s.busy.get() on:click=move|_|s.remote("stop",json!({}))>{tr("取消配对", "Cancel pairing")}</button></footer>
                </section>
            </Show>
            <Show when=move||s.snapshot.with(|v|v.phase!="pairing" && (v.paired || v.remote()))>
              <section class="card">
                <div class="row"><Icon name="link"/><h2 class="flex">{move||s.snapshot.with(|v|v.name.clone())}</h2>
                    <span class="badge" class:green=moving><i class="dot"></i>{move||s.snapshot.with(Snapshot::status)}</span>
                </div>
                <dl>
                    <dt>{tr("设备网关", "Device gateway")}</dt><dd>{move||s.snapshot.with(|v|v.server.clone())}</dd>
                    <dt>{tr("设备 ID", "Device ID")}</dt><dd class="mono">{move||s.snapshot.with(|v|v.device.clone())}</dd>
                    <dt>{tr("设备指纹", "Fingerprint")}</dt><dd class="mono">{move||s.snapshot.with(|v|v.fingerprint.clone())}</dd>
                    <dt>{tr("管理连接", "Management")}</dt><dd>{move||if s.snapshot.with(|v|v.management_online){tr("在线", "Online")}else{tr("离线", "Offline")}}</dd>
                    <dt>{tr("实时控制", "Live control")}</dt><dd>{move||if s.snapshot.with(|v|v.control_active){tr("已建立", "Connected")}else{tr("未建立", "Disconnected")}}</dd>
                </dl>
                <Sharing/>
                <footer>
                  <Show when=moving fallback=move||view!{
                    <button class="primary" disabled=move||!s.safe() || s.snapshot.with(|v|v.device.is_empty())
                      on:click=move|e|if trusted(&e) && s.snapshot.with_untracked(|v|!v.remote() && v.interactive && v.paired && !v.device.is_empty()){s.remote("connect_overview",json!({}))}>
                      <Icon name="link"/>{tr("连接并允许操作", "Connect and allow control")}
                    </button>
                  }><button class="danger" disabled=move||s.busy.get() on:click=move|_|s.remote("stop",json!({}))>{tr("停止并断开", "Stop and disconnect")}</button></Show>
                </footer>
              </section>
              <div class="card row"><div class="flex"><h2>{tr("移除本机凭据", "Remove local credentials")}</h2><p>{tr("先在服务器解除配对并核对历史操作。移除后需要重新配对。", "Unpair on the server and review past activity first. After removal, you’ll need to pair this PC again.")}</p></div>
                <button class="secondary red" disabled=move||unknown() || !s.safe() || s.snapshot.with(|v|v.pending>0)
                   on:click=move|_|if armed.get_untracked(){armed.set(false);s.remote("forget",json!({}))}else{armed.set(true)}>
                    {move||if armed.get(){tr("确认移除", "Confirm removal")}else{tr("移除凭据", "Remove credentials")}}
                </button>
                <Show when=move||armed.get()><button class="sub" on:click=move|_|armed.set(false)>{tr("取消", "Cancel")}</button></Show>
              </div>
            </Show>
        </Show>
    }
}
#[component]
pub fn History() -> impl IntoView {
    let s = expect_context::<AppState>();
    let query = RwSignal::new(String::new());
    let kind = RwSignal::new(String::new());
    let options = [
        ("", tr("全部记录", "All activity")),
        ("task", tr("任务", "Tasks")),
        ("action", tr("操作", "Actions")),
        ("connection", tr("连接", "Connections")),
        ("security", tr("安全", "Security")),
        ("error", tr("异常", "Errors")),
    ];
    view! {
        <p>{tr("本机保存的服务器连接和操作记录。", "Connection and action history stored on this PC.")}</p>
        <Show when=move||s.snapshot.with(|v|v.pending>0)>
            <div class="notice row"><span class="flex">{move||s.snapshot.with(|v|if crate::i18n::english() {
                format!("{} past {} could not be verified. No action will be repeated.",v.pending,if v.pending==1{"result"}else{"results"})
            } else {format!("{} 项历史结果未核实，系统不会重复执行。",v.pending)})}</span>
              <button class="secondary" disabled=move||!s.safe() on:click=move|_|s.remote("review",json!({}))>{tr("核对操作", "Review actions")}</button>
            </div>
        </Show>
        <section class="card">
          <div class="row">
            <input type="search" placeholder=tr("搜索任务记录", "Search activity") class="flex" on:input=move|e|query.set(event_target_value(&e))/>
            <select aria-label=tr("记录类型", "Activity type") on:change=move|e|kind.set(event_target_value(&e))>
             {options.into_iter().map(|(k,n)|view!{<option value=k>{n}</option>}).collect_view()}
            </select>
          </div>
          {move||{
              let filter=kind.get();
              let q=query.get().to_lowercase();
              let logs=s.snapshot.with(|v|v.events.clone().unwrap_or_default());
              let records=logs.into_iter().filter(|item|
                 (filter.is_empty() || filter==item.kind) && (q.is_empty() || item.title.to_lowercase().contains(&q) || item.detail.to_lowercase().contains(&q))
              ).collect::<Vec<_>>();
              if records.is_empty(){view!{<div class="empty"><Icon name="history"/><p>{tr("暂无匹配的记录", "No matching activity")}</p></div>}.into_any()}else{
               records.into_iter().map(|item|{
                 let date=js_sys::Date::new(&wasm_bindgen::JsValue::from_f64(item.at));
                 let at=format!("{:02}-{:02} {:02}:{:02}:{:02}",date.get_month()+1,date.get_date(),date.get_hours(),date.get_minutes(),date.get_seconds());
                 view!{<article><div class="row"><strong class="flex">{item.title}</strong><small>{at}</small></div><p>{item.detail}</p></article>}
               }).collect_view().into_any()
              }
          }}
        </section>
    }
}
#[component]
pub fn Settings() -> impl IntoView {
    let s = expect_context::<AppState>();
    let mode = RwSignal::new(read("pogo.connect.theme").unwrap_or_else(|| "system".into()));
    view! {
        <section class="card">
         <div class="row"><h2 id="language-heading" class="flex">{tr("界面语言", "Language")}</h2>
            <div class="segmented" role="group" aria-labelledby="language-heading">
             {[(false,"zh-CN","简体中文"),(true,"en","English")].into_iter().map(|(en,tag,text)| view! {
               <button lang=tag type="button" disabled=move||s.busy.get()
                aria-pressed=move||if s.english.get()==en{"true"}else{"false"}
                class:selected=move||s.english.get()==en
                on:click=move|e|if trusted(&e){s.set_language(en)}>{text}</button>
             }).collect_view()}
            </div>
         </div>
         <article class="row"><h2 class="flex">{tr("外观", "Appearance")}</h2>
           <div class="segmented">{[("system",tr("跟随系统", "System")),("light",tr("浅色", "Light")),("dark",tr("深色", "Dark"))].into_iter().map(|(id,name)|view!{
             <button class:selected=move||mode.get()==id on:click=move|_|{mode.set(id.into());theme(id);}>{name}</button>
           }).collect_view()}</div>
         </article>
         <article class="row"><div class="flex"><strong>{tr("登录 Windows 后启动", "Start when I sign in to Windows")}</strong><p>{tr("仅打开客户端，不自动连接或开始本机会话。", "Opens the app without connecting or starting a local session.")}</p></div>
           <input type="checkbox" aria-label=tr("登录 Windows 后启动", "Start when I sign in to Windows") disabled=move||s.busy.get() || !s.loaded.get()
             prop:checked=move||s.snapshot.with(|v|v.startup) on:change=move|e|s.remote("settings",json!({"startup":event_target_checked(&e),"tray":s.snapshot.with_untracked(|v|v.tray)}))/>
         </article>
         <article class="row"><div class="flex"><strong>{tr("关闭时收起到托盘", "Minimize to tray on close")}</strong><p>{tr("本机会话关闭时会停止语音和桌面操作。", "Closing a local session stops voice and desktop actions.")}</p></div>
           <input type="checkbox" aria-label=tr("关闭时收起到托盘", "Minimize to tray on close") disabled=move||s.busy.get() || !s.loaded.get()
             prop:checked=move||s.snapshot.with(|v|v.tray) on:change=move|e|s.remote("settings",json!({"tray":event_target_checked(&e),"startup":s.snapshot.with_untracked(|v|v.startup)}))/>
         </article>
         <article class="row"><div class="flex"><strong>{tr("模型与 API Key", "Model and API key")}</strong><p>{tr("保存在当前 Windows 账户下。", "Saved for this Windows account.")}</p></div>
           <button class="secondary" on:click=move|_|s.switch(4)>{tr("模型设置", "Model settings")}</button>
         </article>
        </section>
        <section class="card row"><div class="flex"><strong>AwesomeDive</strong><small>{move||s.snapshot.with(|v|v.version.clone())}</small></div>
          <button class="secondary red" disabled=move||s.busy.get() on:click=move|_|s.remote("quit",json!({}))>{tr("退出应用", "Quit AwesomeDive")}</button>
        </section>
    }
}

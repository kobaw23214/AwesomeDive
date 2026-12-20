use crate::i18n::{english, tr};
use crate::{Icon, state::*, trusted};
use leptos::prelude::*;

#[component]
pub fn SessionTools() -> impl IntoView {
    let s = expect_context::<AppState>();
    let mode = Memo::new(move |_| s.input.with(|i| i.mode));
    let pace = Memo::new(move |_| s.input.with(|i| i.pace));
    let blocked = Memo::new(move |_| s.input.with(|i| i.blocked));
    let locked =
        move || s.input.with(|i| i.mode_locked()) || s.running.get() != "idle" || s.standby.get();
    let checked = Memo::new(move |_| s.input.with(|i| i.keyboard));
    let notice = Memo::new(move |_| s.input.with(|i| i.notice.clone()));
    let pending = Memo::new(move |_| {
        s.input
            .with(|i| i.pending.clone().into_iter().collect::<Vec<_>>())
    });
    let tasks = Memo::new(move |_| s.input.with(|i| i.tasks.clone().unwrap_or_default()));
    let task_locked =
        move || s.busy.get() || s.standby.get() || s.input.with(|i| i.mode_locked() || i.dictate);
    let reviews = Memo::new(move |_| {
        s.input
            .with(|i| i.review.clone().into_iter().collect::<Vec<_>>())
    });
    view! {
        <div class="interaction">
         <Show when=move||!blocked.get() fallback=move||view!{
            <div class="task-note warning" role="alert">
             <strong>{tr("已阻止新请求，麦克风与播报已关闭", "New requests blocked. Mic and voice playback are off.")}</strong>
             <span>{tr("已发出的请求可能仍有费用。请退出后重新启动会话。", "Requests already sent may still incur charges. Exit and restart the session.")}</span>
            </div>
         }>
          <div class="row wrap tools">
           <div class="segmented operation-choice" role="group" aria-label={tr("操作方式", "Control mode")}>
             { [
                ("mode_auto",tr("自动操作", "Auto"),tr("根据指令自动操作", "Act on your instructions automatically")),
                ("mode_read",tr("仅指导", "Guide only"),tr("仍读取整屏，圈选不会裁切共享画面。不会发送键鼠输入。", "The full screen is still shared, even when marked. No mouse or keyboard input will be sent.")),
                ("mode_review",tr("逐步确认", "Confirm steps"),tr("每次操作前等待确认", "Wait for your approval before each action")),
                ("mode_chat",tr("不读屏", "Chat only"),tr("仅向模型发送当前问题和本模式内的对话，不采集桌面或调用桌面操作。屏幕标注不能限制共享范围。", "Only the current question and chat in this mode are sent to the model. No screenshots or desktop actions. Markings do not limit screen sharing.")),
             ].into_iter().map(move |(op,label,title)| view!{
               <button title=title disabled=locked aria-pressed=move||(mode.get()==op).to_string() class:selected=move||mode.get()==op on:click=move|e|if trusted(&e) && mode.get_untracked()!=op{s.preference(op)}>{label}</button>}).collect_view() }
           </div>
           <button disabled=move||locked() || mode.get()=="mode_chat" class="sub pace" title={tr("点按切换动作节奏，不影响语速", "Change action speed without changing speech speed")} on:click=move|e|if trusted(&e){ s.preference(match pace.get_untracked(){"pace_normal"=>"pace_slow","pace_slow"=>"pace_fast",_=>"pace_normal"}); }>{move||match pace.get(){"pace_slow"=>tr("动作 · 慢", "Pace · Slow"),"pace_fast"=>tr("动作 · 快", "Pace · Fast"),_=>tr("动作 · 标准", "Pace · Normal")}}<Icon name="arrow"/></button>
           <label class="inline" title={tr("语音不能确认或恢复受限的任务。", "Voice commands cannot approve or resume restricted tasks.")}>
            <input type="checkbox" prop:checked=checked disabled=move||s.input.with(|i|i.configuring)
             on:change=move|e|{
              let enabled=event_target_checked(&e);
              event_target::<web_sys::HtmlInputElement>(&e).set_checked(checked.get_untracked());
              if e.is_trusted(){s.preference(if enabled{"keyboard_only"}else{"keyboard_auto"});}
             }/>{tr("仅键盘确认", "Keyboard approval only")}
           </label>
           <button class="sub clear" on:click=move|_|s.request_control("clear_marks")>{tr("清除标注", "Clear marks")}</button>
           <button class="sub red halt" title={tr("停止本次会话的新模型请求，已发出的请求可能仍会产生费用。", "Block new model requests for this session. Requests already sent may still incur charges.")}
             on:click=move|_|s.halt()>{tr("停止请求", "Stop requests")}</button>
          </div>
          <For each=move||reviews.get() key=|(id,_)|id.clone() children=move|(id,text)|{
           view!{
            <div class="task-note review" role="alert">
             <div class="flex"><strong>{tr("请确认这一步", "Review this step")}</strong><p>{text}</p></div>
             <button class="secondary mini" disabled=move||s.input.with(|i|i.approving) on:click=move|_|s.ctrl("stop")>{tr("取消任务", "Cancel task")}</button>
             <button class="primary mini" disabled=move||s.standby.get() || s.input.with(|i|i.approving)
               on:click=move|e|if trusted(&e){s.approve(&id)}>{tr("仅确认这一步", "Approve this step")}</button>
            </div>
           }
          }/>
          <Show when=move||reviews.with(Vec::is_empty)>
            <Show when=move||s.running.get()=="paused">
             <div class="task-note park">
              <span class="flex">{tr("已暂停。留作待办后，可以先做其他任务。", "Paused. Set this task aside to work on something else.")}</span>
              <button class="secondary mini" disabled=task_locked on:click=move|e|if trusted(&e){s.switch_task(None,false)}>{tr("留作待办", "Set aside")}</button>
             </div>
            </Show>
            <Show when=move||!tasks.with(Vec::is_empty)>
             <details class="session-tasks" open=true>
              <summary>{move||tasks.with(|rows|{
               let n=rows.iter().filter(|r|r.resumable).count();
               if english(){format!("Task progress · {n} pending")}else{format!("任务进度　{n} 项待办")}
              })}</summary>
              <ul aria-label={tr("任务进度", "Task progress")}>
               <For each=move||tasks.get() key=|row|row.clone() children=move|row|{
                let caption=format!("#{}{}{}",row.id,tr("　"," "),row.status);
                let request=row.request.clone();
                let progress=row.progress.clone();
                let selected=row.selected; let cancel=row.clone();
                let disabled=move||task_locked() || s.running.get()!="idle";
                view!{
                 <li class:selected=selected>
                  <div class="flex">
                   <div><strong>{caption}</strong>{request}</div>
                   <p>{progress}</p>
                  </div>
                  {row.resumable.then(move||view!{
                    <button class="secondary mini" title={tr("重新读屏核对这一项，仍须单独确认受限步骤", "Check the screen again before resuming. Restricted steps still need separate approval.")} disabled=move||disabled() || mode.get()=="mode_chat"
                     on:click=move|e|if trusted(&e){s.switch_task(Some(&row),true)}>{tr("核对并继续", "Check and resume")}</button>
                    <button class="sub red" disabled=disabled
                     on:click=move|e|if trusted(&e){s.switch_task(Some(&cancel),false)}>{tr("取消此待办", "Cancel task")}</button>
                  })}
                 </li>
                }
               }/>
              </ul>
             </details>
            </Show>
            <For each=move||pending.get() key=|(id,text)|(*id,text.clone()) children=move|(id,text)|view!{
             <div class="task-note" role="status">
              <div class="flex"><strong>{tr("待你处理", "Needs attention")}</strong><p>{text}</p></div>
              <button class="sub red" on:click=move|e|if trusted(&e){s.cancel_pending(id)}>{tr("取消此待办", "Cancel task")}</button>
             </div>
            }/>
          </Show>
         </Show>
         <Show when=move||!notice.with(String::is_empty)>
          <div class="task-note info" role="status">
           <span class="flex">{notice}</span>
           <button class="sub" aria-label={tr("收起这条提示", "Dismiss notice")} on:click=move|_|s.notice("")><Icon name="x"/></button>
          </div>
         </Show>
        </div>
    }
}

#[component]
pub fn DraftTools() -> impl IntoView {
    let s = expect_context::<AppState>();
    let recording = move || s.mic.get() == "listening";
    let dictating = Memo::new(move |_| s.input.with(|i| i.dictate));
    let once = Memo::new(move |_| s.input.with(|i| i.once));
    let scratch = Memo::new(move |_| s.input.with(|i| i.scratch.clone()));
    let has_draft = move || scratch.with(|d| !d.is_empty());
    let insert = move |_| {
        let text = scratch.get_untracked();
        if text.trim().is_empty() {
            return;
        }
        let mut body = s.composer.get_untracked();
        if !body.is_empty() {
            body.push(' ');
        }
        body.push_str(&text.replace(['\n', '\r'], " "));
        if body.encode_utf16().count() > 512 {
            s.notice(tr(
                "合并后超过 512 个字符，请分段选取草稿。",
                "The combined message exceeds 512 characters. Add the draft in smaller sections.",
            ));
            return;
        }
        s.composer.set(body);
        s.input.update(|i| {
            i.revision += 1;
            i.scratch.clear();
        });
    };
    view! {
      <Show when=move||!s.testing.get() && !s.standby.get() && !s.input.with(|i|i.blocked)>
        <div class="draft-tools">
         <div class="row">
          <Show when=recording>
           <button class="sub" class:selected=move||dictating.get() disabled=move||s.running.get()!="idle" && !dictating.get()
            aria-pressed=move||dictating.get().to_string() title={tr("只记录到本页，不把听写当桌面指令", "Keep dictation on this page without executing it as desktop commands")}
            on:click=move|e|if trusted(&e){s.dictate(!dictating.get_untracked())}>
            {move||if dictating.get(){tr("结束听写", "End dictation")}else{tr("听写到草稿", "Dictate a draft")}}
           </button>
          </Show>
          <Show when=move||s.sound.get()>
           <button class="sub" class:selected=move||once.get() aria-pressed=move||once.get().to_string()
            title={tr("仅下一条回复不合成语音", "Skip speech synthesis for the next reply only")} on:click=move|_|s.input.update(|i|i.once = !i.once)>
            {move||if once.get(){tr("下一条仅文字 ✓", "Next reply as text only ✓")}else{tr("下一条仅文字", "Next reply as text only")}}
           </button>
           <Show when=move||s.input.with(|i|i.bookmark.is_some())>
            <button class="sub" on:click=move|e|if trusted(&e){s.read_on()}>{tr("从上句接读", "Resume reading")}</button>
           </Show>
          </Show>
          <Show when=move||!s.sound.get()>
           <small>{move||if recording(){tr("仅文字回复", "Text replies only")}else{tr("语音输入与播报已关闭", "Mic and voice playback are off")}}</small>
          </Show>
         </div>
         <Show when=move||dictating.get() || has_draft()>
          <div class="scratch">
            <div class="row wrap">
             <small class="flex">{move||if dictating.get(){tr("听写中 · 仅记录原话，急停请用界面按钮", "Dictation on · Speech goes to your draft. Use the stop button to stop immediately.")}else{tr("未发送草稿 · 请先校对", "Unsent draft · Review before sending")}}</small>
             <button class="sub" on:click=move|_|s.input.update(|i|i.scratch.clear()) disabled=move||!has_draft()>{tr("清空", "Clear")}</button>
             <button class="sub" on:click=insert disabled=move||!has_draft()||dictating.get()>{tr("追加到输入框", "Add to message")}</button>
            </div>
            <textarea aria-label={tr("未发送草稿", "Unsent draft")} rows=2 prop:value=scratch
              on:input=move|e|s.input.update(|i|i.scratch=event_target_value(&e))></textarea>
          </div>
         </Show>
        </div>
      </Show>
    }
}

// These controls are local to one Engine. Only the host may answer a challenge.
// A natural-language utterance or model response is never an approval token.
use crate::{
    Event,
    policy::{CHANGED, Checked},
    session::{Core, Engine, State, spoken_control},
};
use std::time::{Duration, Instant};
use tokio::sync::oneshot;

pub const SCOPE: &str = "当前不支持只共享指定区域。已停止本次会话的新模型请求。如只需问答，请重新开始会话并在提问前选择“不读屏”。";
pub const HALT: &str =
    "已停止本次会话的新模型请求。已经发出的请求可能仍在处理，费用以服务方记录为准。";
pub const KEYBOARD: &str = "当前只接受键盘确认，请在本机界面操作。";
#[derive(Default, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Mode {
    #[default]
    Auto,
    Chat,
    Read,
    Review,
}
pub(crate) struct Challenge {
    pub owner: i64,
    pub epoch: u64,
    pub id: String,
    pub send: oneshot::Sender<()>,
}
#[derive(Default)]
pub(crate) struct Guard {
    pub labels: Vec<crate::marks::Label>,
    pub cleared_at: i64,
    pub mode: Mode,
    pub chat_since: i64,
    pub pace: u64,
    pub challenge: Option<Challenge>,
    pub blocked: Option<&'static str>,
    pub keyboard: bool,
    pub last_submission: Option<(String, bool, Instant)>,
}
impl Guard {
    pub fn reviewing(&self) -> bool {
        self.challenge.is_some()
    }
}
fn has(text: &str, fragments: &[&str]) -> bool {
    fragments.iter().any(|f| text.contains(f))
}
pub(crate) fn wants_review(text: &str) -> bool {
    has(
        &text.to_lowercase(),
        &[
            "每一步先",
            "每步先",
            "每次都先问",
            "操作前先问",
            "执行前先问",
            "逐步确认",
            "每一步都要确认",
            "每一步都要我",
            "我同意后",
            "我确认后",
            "等我同意",
            "等我确认",
            "ask before",
            "confirm each step",
            "wait for my approval",
        ],
    )
}
pub(crate) fn wants_preview(text: &str) -> bool {
    let t = text.to_lowercase();
    has(
        &t,
        &[
            "只预览",
            "先预览",
            "只给预览",
            "只给我预览",
            "只看不动",
            "只读不",
            "只标",
            "只圈",
            "只教",
            "只指导",
            "只说位置",
            "别点",
            "不要点",
            "先不点",
            "不要操作",
            "别操作",
            "不要动",
            "不要写入",
            "别动原文",
            "不要修改原文",
            "不要改原文",
            "不改原文",
            "别改原文",
            "不操作电脑",
            "只列出",
            "不允许点击",
            "preview only",
            "only show me",
            "do not click",
            "don't click",
            "read-only",
            "do not modify",
            "don't change",
        ],
    ) && !has(&t, &["是按钮名字", "是按钮名称", "这个词是什么意思"])
}
fn restricted(t: &str) -> bool {
    // This gate runs before intent inference, which can itself contain
    // desktop context. Do not send an ambiguous sharing limit to a model
    // to determine its meaning. Account for spaces inserted by dictation.
    let words = t
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .replace('’', "'");
    let compact = words.replace(' ', "");
    let t = compact.as_str();
    if has(
        t,
        &[
            "只允许看",
            "只共享",
            "只允许传",
            "只准上传",
            "不授权整屏",
            "不授权全屏",
            "只授权局部",
            "仅限这块",
            "只传圈内",
            "只发圈内",
            "只截圈内",
            "不许截屏",
            "不许读屏",
            "禁止读屏",
            "不要读屏",
            "别读屏",
            "仅共享",
            "仅允许共享",
            "仅允许看",
            "只能共享",
            "只允许共享",
            "只准共享",
            "不要共享",
            "禁止共享",
            "不能分享",
            "不要分享",
            "只分享",
            "仅分享",
            "别共享",
            "只准看",
            "只许看",
            "不要传出",
            "不授权传",
            "不许传",
            "禁止传",
            "禁止采集",
            "不要上传",
            "别上传",
            "不能上传",
            "不得上传",
            "禁止上传",
            "不允许上传",
            "不要发给模型",
            "不要把屏幕",
            "不要发出去",
            "别发出去",
            "不能共享",
        ],
    ) || has(
        &words,
        &[
            "only share",
            "share only",
            "don't upload",
            "do not upload",
            "never upload",
            "don't share",
            "do not share",
            "never share",
        ],
    ) {
        return true;
    }
    // A request to inspect a window, or to avoid interaction while looking,
    // does not by itself restrict the data shared for inference.
    let scope = has(
        t,
        &[
            "上半",
            "下半",
            "右边",
            "右半",
            "右栏",
            "右侧",
            "左边",
            "左半",
            "左栏",
            "左侧",
            "区域",
            "这一块",
            "这一处",
            "这部分",
            "选区",
            "共享",
            "新合同",
            "以前的内容",
            "这扇窗口",
            "这个窗口",
            "当前窗口",
            "前台窗口",
            "活动窗口",
            "这个应用",
            "这一页",
            "这个屏幕",
            "这一屏",
        ],
    );
    let viewing = t
        .replace("只看不动", "")
        .replace("只看不操作", "")
        .replace("只用键盘", "")
        .replace("只用鼠标", "");
    if scope
        && has(
            &viewing,
            &[
                "只看",
                "仅看",
                "只能看",
                "只让你看",
                "只给你看",
                "只让你用",
                "只用",
                "只能用",
                "不许看",
                "不准看",
                "别看",
                "不要看",
            ],
        )
    {
        return true;
    }
    let screen = has(t, &["整屏", "全屏", "屏幕", "桌面", "截图", "画面"]);
    if screen
        && has(t, &["别把", "不要把", "禁止把", "不能把", "不许把"])
        && has(t, &["发给", "传给", "传到", "传出", "发到", "发出", "分享"])
    {
        return true;
    }
    (scope || screen)
        && has(
            t,
            &[
                "仅发",
                "只发",
                "只能发",
                "仅传",
                "只传",
                "仅上传",
                "只上传",
                "不发整屏",
                "不发全屏",
                "不发整个",
                "不发截图",
                "不要发",
                "不得发",
                "不许上传",
                "只截取",
                "仅截取",
                "只采集",
                "仅采集",
                "不能发",
                "别发",
                "禁止发",
                "不许发",
                "不要传",
                "别传",
                "不能传",
                "不传整屏",
                "不传全屏",
                "不要截",
                "禁止截",
            ],
        )
        || has(
            &words,
            &[
                "only see",
                "only look at",
                "only view",
                "only send",
                "send only",
                "only upload",
                "upload only",
                "only capture",
                "capture only",
                "don't send",
                "do not send",
                "never send",
                "don't capture",
                "do not capture",
                "never capture",
                "do not transmit",
                "don't transmit",
                "never transmit",
            ],
        ) && has(
            &words,
            &[
                "screen",
                "desktop",
                "window",
                "region",
                "selection",
                "top half",
                "bottom half",
                "right half",
                "left half",
            ],
        )
}
fn correction(t: &str) -> bool {
    has(
        t,
        &[
            "先别点",
            "不要点",
            "暂时别",
            "先停",
            "别动",
            "我来操作",
            "我先接手",
            "这一步我来",
            "这步我来",
            "让我来操作",
            "别继续",
            "先别操作",
            "先不操作",
            "暂不操作",
            "暂时不操作",
            "我自己来",
            "别再点",
            "别打开",
            "先别碰",
            "先别改",
            "先别输入",
            "先别写",
            "不要再点",
            "等我说完",
            "don't click",
            "let me take over",
        ],
    ) && !has(
        t,
        &[
            "按钮名字",
            "按钮名称",
            "停止播报",
            "先停播",
            "先停一下朗读",
            "先停声音",
            "先停朗读",
            "先停这段声音",
            "是什么意思",
        ],
    )
}
fn valid_approval(s: &State, token: &str) -> Checked<()> {
    if s.resolving() {
        return Err("正在核对新指令，请稍后再确认。");
    }
    let Some(review) = s.guard.challenge.as_ref() else {
        return Err(CHANGED);
    };
    if review.id != token
        || !s.matches_job(review.owner, review.epoch)
        || !s
            .job
            .as_ref()
            .is_some_and(|j| !j.paused && j.deadline > Instant::now())
    {
        return Err("这份确认已经失效，请重新核对。");
    }
    Ok(())
}
impl Engine {
    pub fn check_approval(&self, token: &str) -> Result<(), String> {
        valid_approval(&self.shared.state.lock().unwrap(), token)
            .map_err(|e| self.shared.lang.error(e))
    }
    pub fn requests_blocked(&self) -> bool {
        let s = self.shared.state.lock().unwrap();
        s.stopped || s.guard.blocked.is_some()
    }

    pub(crate) fn guard_control(&self, cmd: &str) -> Option<Result<(), String>> {
        if cmd == "clear_marks" {
            let mut s = self.shared.state.lock().unwrap();
            s.invalidate_marks();
            let core = self.shared.clone();
            let worker = self.shared.desktop.clone();
            let emit = self.shared.emit.clone();
            let rt = self.runtime.as_ref()?;
            rt.spawn(async move {
                // Serialize against a rendering call already in the native pipe.
                let _screen = core.screen.lock().await;
                core.state.lock().unwrap().guard.labels.clear();
                if !matches!(
                    tokio::task::spawn_blocking(move || worker.clear_marks(None)).await,
                    Ok(Ok(()))
                ) {
                    emit(Event::new(
                        "notice",
                        0,
                        "marks",
                        core.lang.text("未能清除标注。"),
                    ));
                }
            });
            return Some(Ok(()));
        }
        if !cmd.starts_with("approve:")
            && !matches!(
                cmd,
                "mode_chat"
                    | "mode_read"
                    | "mode_review"
                    | "mode_auto"
                    | "pace_slow"
                    | "pace_fast"
                    | "pace_normal"
                    | "keyboard_only"
                    | "keyboard_auto"
                    | "halt_requests"
            )
        {
            return None;
        }
        let c = &self.shared;
        let mut s = c.state.lock().unwrap();
        Some((|| -> Result<(), String> {
            if s.stopped {
                return Err(CHANGED.into());
            }
            if let Some(token) = cmd.strip_prefix("approve:") {
                valid_approval(&s, token)?;
                return s
                    .guard
                    .challenge
                    .take()
                    .unwrap()
                    .send
                    .send(())
                    .map_err(|_| CHANGED.into());
            }
            match cmd {
                "halt_requests" => c.block(&mut s, HALT),
                "keyboard_only" | "keyboard_auto" => {
                    s.guard.keyboard = cmd == "keyboard_only";
                    (c.emit)(Event::new(
                        "notice",
                        0,
                        cmd,
                        c.lang.text(if s.guard.keyboard {
                            KEYBOARD
                        } else {
                            "已恢复语音确认。"
                        }),
                    ));
                }
                _ if s.job.is_some()
                    || s.guard.reviewing()
                    || s.side.as_ref().is_some_and(|tx| !tx.is_closed()) =>
                {
                    return Err("请等当前任务停止后再更换模式。".into());
                }
                "mode_chat" => {
                    s.guard.chat_since = s.next;
                    s.guard.mode = Mode::Chat;
                }
                "mode_read" => s.guard.mode = Mode::Read,
                "mode_review" => s.guard.mode = Mode::Review,
                "mode_auto" => s.guard.mode = Mode::Auto,
                "pace_fast" => s.guard.pace = 0,
                "pace_normal" => s.guard.pace = 140,
                "pace_slow" => s.guard.pace = 800,
                _ => return Err(CHANGED.into()),
            }
            Ok(())
        })())
    }
}
impl Core {
    fn block(&self, s: &mut State, message: &'static str) {
        s.guard.blocked = Some(message);
        s.side = None;
        if s.job.is_some() {
            let _ = self.control_locked(s, "stop");
        }
        (self.emit)(Event::new("session", 0, "quiet", ""));
        (self.emit)(Event::new("notice", 0, "blocked", self.lang.text(message)));
    }
    fn local_reply(&self, s: &mut State, text: &str, reply: &'static str) {
        let t = s.record(text);
        s.set_kind(t, "control");
        (self.emit)(Event::new("user", t.id, "", text));
        self.finish(s, t, Ok(self.lang.text(reply).into()));
    }
    pub fn before_submit(&self, s: &mut State, text: &str, voice: bool) -> Checked<bool> {
        if let Some(reason) = s.guard.blocked {
            return Err(reason);
        }
        let lower = text
            .trim_end_matches(['。', '！', '!', '.', '，'])
            .to_lowercase();
        let t = lower.as_str();
        if restricted(t) {
            self.block(s, SCOPE);
            return Ok(true);
        }
        if has(
            t,
            &[
                "不要再产生费用",
                "不要再扣费",
                "停止计费请求",
                "停止所有请求",
                "不再发请求",
                "停止所有模型请求",
                "stop all requests",
            ],
        ) {
            self.block(s, HALT);
            return Ok(true);
        }
        if has(
            t,
            &[
                "只接受键盘确认",
                "仅键盘确认",
                "仅接受键盘确认",
                "只接受我在键盘",
                "只允许键盘确认",
            ],
        ) {
            s.guard.keyboard = true;
            (self.emit)(Event::new(
                "notice",
                0,
                "keyboard_only",
                self.lang.text(KEYBOARD),
            ));
            if s.job.is_some() {
                let _ = self.control_locked(s, "pause");
            }
            self.local_reply(s, text, KEYBOARD);
            return Ok(true);
        }
        let control = spoken_control(t);
        if voice && s.locked_confirmation() && control == Some("resume") {
            return Err(KEYBOARD);
        }
        if matches!(control, Some("pause" | "stop")) {
            return Ok(false);
        }
        if (s.awaiting_choice() || s.guard.reviewing())
            && matches!(
                t,
                "行" | "好"
                    | "好的"
                    | "嗯"
                    | "是的"
                    | "没问题"
                    | "可以"
                    | "同意"
                    | "确认"
                    | "ok"
                    | "yes"
            )
        {
            self.local_reply(
                s,
                text,
                "请说明要确认的操作和对象。若有待确认步骤，请在确认栏选择。",
            );
            return Ok(true);
        }
        if control.is_none() {
            let now = Instant::now();
            if let Some((prior, from_voice, when)) = &s.guard.last_submission
                && voice != *from_voice
                && now.duration_since(*when) < Duration::from_millis(1800)
                && prior == t
                && t.chars().count() >= 3
                && !t.ends_with(['?', '？'])
            {
                self.local_reply(
                    s,
                    text,
                    "刚才已收到相同内容，没有重复执行。若要再做一次，请说明目标和次数。",
                );
                return Ok(true);
            }
            s.guard.last_submission = Some((lower.clone(), voice, now));
        }
        if s.unresolved()
            && matches!(
                t,
                "再来一次"
                    | "再试一次"
                    | "再试试"
                    | "重试"
                    | "重做"
                    | "再点一次"
                    | "再点一下"
                    | "retry"
                    | "try again"
            )
        {
            self.local_reply(
                s,
                text,
                "上次操作的结果还不确定，暂不重复发送。请先核对结果，或说明要检查哪一项。",
            );
            return Ok(true);
        }
        if s.job.is_some() && (correction(t) || wants_preview(text)) {
            let _ = self.control_locked(s, "pause");
        }
        Ok(false)
    }
    pub(crate) fn cancel_review(&self, id: &str, owner: i64) {
        let mut s = self.state.lock().unwrap();
        if s.guard.challenge.as_ref().is_some_and(|c| c.id == id) {
            s.guard.challenge = None;
        }
        (self.emit)(Event::new("review", owner, "", ""));
    }
}

#[cfg(test)]
mod sharing_tests {
    use super::restricted;

    #[test]
    fn sharing_limits_precede_intent_inference() {
        for text in [
            "仅共享当前窗口，帮我看一下里面写了什么",
            "只看当前窗口，不能上传整屏",
            "只看上半屏，下半屏不要发出去",
            "只看前台窗口",
            "只用选区里的内容回答",
            "仅 共享 右边 这个窗口",
            "不要把整个桌面发给模型",
            "不发整屏，告诉我当前标题",
            "Share only the active window.",
            "Only look at the top half.",
            "Do not send the entire screen.",
            "Don’t  share my desktop.",
            "Never capture the bottom half.",
        ] {
            // before_submit normalizes the case before calling restricted.
            assert!(restricted(&text.to_lowercase()), "{text}");
        }
    }

    #[test]
    fn ordinary_screen_requests_can_still_be_routed() {
        for text in [
            "帮我看一下当前窗口",
            "前台窗口里写了什么？",
            "只看不动，帮我看一下当前窗口",
            "请只用键盘切换当前窗口",
            "看一下屏幕右边的内容，不要点击。",
            "看看当前窗口的共享按钮在哪儿",
            "只看一下桌面上有什么",
            "Inspect the active window without clicking.",
            "What do you see on the right half of the screen?",
        ] {
            assert!(!restricted(&text.to_lowercase()), "{text}");
        }
    }
}

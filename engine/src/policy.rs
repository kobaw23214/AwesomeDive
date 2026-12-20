use crate::language::{Language, localized};
use crate::{Action, ForegroundReason, Node, Observation};
use serde::{Deserialize, Serialize, de::DeserializeOwned};
use serde_json::{Value, json};

pub const PROTOCOL: &str = "模型回复格式无法确认，未发送后续操作。";
pub const UNCLEAR: &str = "还不能确定你指的对象，请补充一下目标或位置。";
pub const CHANGED: &str = "任务状态已变化，没有执行这条指令。";

pub type Checked<T> = Result<T, &'static str>;

pub fn valid(text: &str, n: usize) -> bool {
    !text.trim().is_empty() && text.chars().count() <= n && !text.chars().any(char::is_control)
}
pub fn clip(text: &str, n: usize) -> String {
    text.chars().take(n).collect()
}

#[derive(Clone, Serialize)]
pub struct Entry {
    #[serde(skip)]
    pub turn: i64,
    pub kind: String,
    pub question: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub answer: String,
}
#[derive(Serialize)]
pub struct Utterance {
    pub current: String,
    pub task_state: &'static str,
    pub recent: Vec<Entry>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub desktop_context: Option<DesktopContext>,
}

// Per-session reference memory. Only labels and input receipts survive a
// frame. Never serialize handles, control references, pixels or typed values.
#[derive(Default, Clone, Serialize)]
pub struct DesktopContext {
    #[serde(skip)]
    pub transition: Option<crate::desktop::Transition>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub session_limits: Vec<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub steps: Vec<String>,
    #[serde(skip)]
    pub required_window: String,
    #[serde(skip)]
    pub inspect_after: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub task_id: Option<i64>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub pending_tasks: Vec<crate::context::TaskCard>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub recent_inputs: Vec<Attempt>,
    #[serde(skip)]
    pub observations: Vec<crate::context::Evidence>,
    #[serde(skip)]
    pub constraint_changes: Vec<crate::context::ConstraintChange>,
    #[serde(default)]
    pub review: bool,
    #[serde(default)]
    pub preview: bool,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub goals: Vec<String>,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub original_request: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub task_window_title: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub last_report: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub possible_target: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub last_foreground_title: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub last_window_state: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub last_input: Option<Attempt>,
    pub outcome: &'static str,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub constraints: Vec<String>,
    pub feedback: Feedback,
    pub inputs_delivered: usize,
    pub next_step: &'static str,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub observation_age_ms: Option<u64>,
}
#[derive(Clone, Serialize)]
pub struct Attempt {
    pub kind: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub target: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub shortcut: String,
    pub result: String,
    pub observed_after: bool,
}
impl Attempt {
    pub fn from(p: &Proposal, result: String) -> Self {
        Self {
            kind: p.action.kind.clone(),
            target: clip(&p.name, 94),
            shortcut: if p.action.kind == "hotkey" {
                p.action.key.clone()
            } else {
                String::new()
            },
            result,
            observed_after: false,
        }
    }
}

// Auto can suppress a verified visible result, never an answer or a blocker.
#[derive(Clone, Copy, Default, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Feedback {
    #[default]
    Auto,
    ActionOnly,
    Report,
    StepByStep,
}

#[derive(Clone, Copy, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Completion {
    VisibleSuccess,
    // Set by the execution budget only, not by model output.
    #[serde(skip)]
    Budget,
    #[serde(skip)]
    Parked,
    Partial,
    Blocked,
    Uncertain,
    NeedsUser,
    Answer,
    #[default]
    #[serde(other)]
    Reported,
}

#[derive(Default, Clone, Copy, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Continuity {
    #[default]
    New,
    Remaining,
    Whole,
    Resume,
}

#[derive(Default, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Resolution {
    #[serde(default)]
    pub feedback_change: String,
    #[serde(default)]
    pub session_limits: Vec<String>,
    #[serde(default)]
    pub conflicts_with: String,
    #[serde(default)]
    pub steps: Vec<String>,
    // Local only. A classifier can give a hint, never claim a match.
    #[serde(skip)]
    pub relocate: bool,
    #[serde(default)]
    pub task_id: Option<i64>,
    #[serde(default)]
    pub task_reference: String,
    #[serde(default)]
    pub conflict: bool,
    #[serde(default)]
    pub inspect_after: String,
    #[serde(default)]
    pub constraint_changes: Vec<crate::context::ConstraintChange>,
    #[serde(default)]
    pub review: bool,
    #[serde(default)]
    pub preview: bool,
    pub intent: String,
    #[serde(default)]
    pub continuity: Option<Continuity>,
    #[serde(default)]
    pub confirmed_return: String,
    #[serde(default)]
    pub focus: String,
    #[serde(default)]
    pub window: String,
    #[serde(default)]
    pub question: String,
    #[serde(default)]
    pub feedback: Feedback,
    #[serde(default)]
    pub constraints: Vec<String>,
}

#[derive(Default, Clone, Serialize)]
pub struct Plan {
    #[serde(skip)]
    pub transition: Option<crate::desktop::Transition>,
    // Unfinished, verbatim clauses. Never executable instructions or references.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub steps: Vec<String>,
    pub relocate: bool,
    #[serde(skip)]
    pub answered_choice: bool,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub inspect_after: String,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub observations: Vec<crate::context::Evidence>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub constraint_changes: Vec<crate::context::ConstraintChange>,
    #[serde(default)]
    pub review: bool,
    #[serde(default)]
    pub preview: bool,
    pub goals: Vec<String>,
    pub continuity: Continuity,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub original_request: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub recheck_target: Option<TaskWindow>,
    pub feedback: Feedback,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub constraints: Vec<String>,
    #[serde(rename = "possible_target", skip_serializing_if = "String::is_empty")]
    pub focus: String,
    #[serde(
        rename = "required_window_operation",
        skip_serializing_if = "String::is_empty"
    )]
    pub window: String,
    // A local identity is a constraint against switching targets, not a grant.
    #[serde(skip)]
    pub bound: String,
}

// A remembered window is a constraint, never an input grant. Only the
// display title and application label leave the local process.
#[derive(Clone, Serialize)]
pub struct TaskWindow {
    #[serde(skip)]
    id: String,
    pub title: String,
    program: String,
    #[serde(skip)]
    tab: TabIdentity,
    #[serde(skip)]
    choices: Vec<crate::context::Choice>,
    #[serde(skip)]
    pub restoring: bool,
}

// "TabItem · label [selected]" is the Windows adapter representation.
// Accept native typed nodes as well. A duplicate selected label has no
// durable identity: do not key it to a position or a regenerated UIA ref.
#[derive(Clone, PartialEq, Eq)]
enum TabIdentity {
    None,
    Unique(String),
    Ambiguous,
}
impl TabIdentity {
    fn read(view: &Observation) -> Self {
        fn label(n: &Node) -> Option<(&str, bool)> {
            let name = if n.role == "TabItem" {
                n.name.as_str()
            } else {
                n.name.strip_prefix("TabItem · ")?
            };
            if let Some((text, hint)) = name.rsplit_once(" [")
                && hint.starts_with("selected")
                && hint.ends_with(']')
            {
                return Some((text, true));
            }
            Some((
                name,
                n.state
                    .split(',')
                    .any(|s| s.trim().eq_ignore_ascii_case("selected")),
            ))
        }
        let mut tabs = view.nodes.iter().filter_map(label);
        let Some((name, _)) = tabs.find(|(_, selected)| *selected) else {
            return Self::None;
        };
        if !valid(name, 160)
            || tabs.any(|(_, selected)| selected)
            || view
                .nodes
                .iter()
                .filter_map(label)
                .filter(|(title, _)| *title == name)
                .count()
                != 1
        {
            return Self::Ambiguous;
        }
        Self::Unique(name.to_string())
    }
}

fn program_label(v: &Observation) -> Option<&str> {
    v.nodes
        .iter()
        .find(|n| n.r#ref == "surface")
        .and_then(|n| n.name.strip_prefix("Desktop · "))
        // The native adapter trims the final space on untitled surfaces.
        .and_then(|name| {
            name.split_once(" · ")
                .map(|p| p.0)
                .or_else(|| name.strip_suffix(" ·"))
        })
}

impl TaskWindow {
    pub fn from_view(v: &Observation) -> Option<Self> {
        if v.restriction().is_some() {
            return None;
        }
        Some(Self {
            id: v.foreground.clone(),
            title: clip(&v.title, 180),
            program: clip(program_label(v).unwrap_or_default(), 100),
            restoring: false,
            tab: TabIdentity::read(v),
            choices: crate::context::Choice::in_view(v),
        })
    }
    pub fn current(&self, v: &Observation) -> bool {
        if v.restriction().is_some() {
            return false;
        }
        if self.tab == TabIdentity::Ambiguous || self.tab != TabIdentity::read(v) {
            return false;
        }
        let same_title = self.title == v.title;
        if self.restoring {
            // Switching away and back can reissue a foreground token. Even
            // after Focus or a user confirmation, do not trust a duplicate.
            return same_title
                && !self.title.is_empty()
                && !self.program.is_empty()
                && program_label(v) == Some(self.program.as_str())
                && self.focus_candidates(v).next().is_none();
        }
        self.id == v.foreground && same_title
    }
    fn focus_candidates<'a>(&self, v: &'a Observation) -> impl Iterator<Item = usize> + 'a {
        let label = format!("Focus · {} · {}", self.program, self.title);
        v.nodes
            .iter()
            .enumerate()
            .filter_map(move |(i, n)| (n.name == label && available(n, "invoke")).then_some(i))
    }
    fn candidate(&self, v: &Observation) -> Option<usize> {
        if self.restoring
            || self.tab == TabIdentity::Ambiguous
            || self.title.is_empty()
            || self.program.is_empty()
            || v.title == self.title
            || v.restriction().is_some()
            || self.id == v.foreground
        {
            return None;
        }
        let mut matching = self.focus_candidates(v);
        let only = matching.next()?;
        matching.next().is_none().then_some(only)
    }
    fn question(&self, v: &Observation, lang: Language) -> String {
        if self.title == v.title
            && (self.tab == TabIdentity::Ambiguous || self.tab != TabIdentity::read(v))
        {
            return lang
                .text("标签页已变化或存在同名项。请先切回要继续的文档，确认当前版本和目标位置。")
                .into();
        }
        if self.title.is_empty() || self.title == v.title {
            return lang
                .text("无法确认当前窗口是否是原来的目标。请先切回要继续的窗口，再告诉我。")
                .into();
        }
        localized!(
            lang,
            "要继续操作先前的「{}」，还是改为当前窗口？",
            "Continue with the previous window “{}” or use the current window?",
            clip(&self.title, 70)
        )
    }
}

impl Plan {
    pub fn window_matches(&self, view: &Observation) -> bool {
        view.restriction().is_none()
            && (self.focus.is_empty() || matches_title(&view.title, &self.focus))
    }
    pub fn choice_guard(&self, view: &Observation, lang: Language) -> Option<(String, Completion)> {
        let target = self.recheck_target.as_ref()?;
        if !self.answered_choice || !target.current(view) {
            return None;
        }
        crate::context::Choice::check(&target.choices, view, self.goals.last()?, lang)
    }
    pub fn target_question(&self, v: &Observation, lang: Language) -> Option<String> {
        let target = self.recheck_target.as_ref()?;
        (!target.current(v) && target.candidate(v).is_none()).then(|| target.question(v, lang))
    }
}

// Deserialize directly into a typed object, never via a map that would silently
// accept repeated keys. Optional fields are only optional when absent, not null.
fn object<T: DeserializeOwned>(text: &str) -> Checked<T> {
    let mut text = text.trim();
    if text.starts_with("```") {
        let (header, body) = text.split_once('\n').ok_or(PROTOCOL)?;
        if !matches!(header.trim().to_lowercase().as_str(), "```" | "```json") {
            return Err(PROTOCOL);
        }
        text = body.strip_suffix("\n```").ok_or(PROTOCOL)?.trim();
    }
    if !text.starts_with('{') || text.len() > 16_384 {
        return Err(PROTOCOL);
    }
    serde_json::from_str(text).map_err(|_| PROTOCOL)
}

pub fn mentions(text: &str, label: &str) -> bool {
    fn compact(s: &str) -> String {
        s.to_lowercase().split_whitespace().collect()
    }
    let label = compact(label);
    !label.is_empty() && compact(text).contains(&label)
}
fn matches_title(text: &str, label: &str) -> bool {
    fn normal(s: &str) -> String {
        s.to_lowercase()
            .chars()
            .filter(|c| c.is_alphanumeric())
            .collect()
    }
    let label = normal(label);
    !label.is_empty() && normal(text).contains(&label)
}

#[cfg(test)]
pub fn resolve(text: &str, u: &Utterance) -> Checked<Resolution> {
    resolve_for(text, u, Language::Chinese)
}
pub fn resolve_for(text: &str, u: &Utterance, lang: Language) -> Checked<Resolution> {
    let mut r: Resolution = object(text)?;
    if let Some(question) = crate::questions::missing_target(&u.current) {
        r.intent = "clarify".into();
        if r.question.is_empty() {
            r.question = lang.text(question).into();
        }
    }
    // A model may highlight verbatim restrictions but never invent an
    // authorization or a new instruction. User speech remains authoritative.
    r.constraints
        .retain(|v| valid(v, 40) && u.current.contains(v));
    r.constraints.truncate(3);
    for limit in crate::questions::explicit_limits(&u.current) {
        if !r.constraints.iter().any(|s| s == limit) {
            r.constraints.push(limit.to_owned());
        }
    }
    if r.continuity.is_none() && matches!(r.intent.as_str(), "replace" | "act") {
        // Compatibility for older routers. A standalone request containing
        // a quantity of "remaining" items is not an implicit task resumption.
        r.continuity = crate::questions::continuation(&u.current)
            .filter(|c| *c == Continuity::Resume || r.intent == "replace");
    }
    if matches!(r.intent.as_str(), "act" | "replace")
        && u.desktop_context
            .as_ref()
            .is_some_and(|c| !c.goals.is_empty())
        && matches!(r.continuity, None | Some(Continuity::New))
        && [
            "都改成",
            "全部改为",
            "整份改",
            "全文改",
            "改整份",
            "全都改",
            "都换成",
            "change all of it",
            "change the whole",
        ]
        .iter()
        .any(|prefix| u.current.trim_start().to_lowercase().starts_with(prefix))
    {
        // An old router may call "all of it" a new task. This veto prevents
        // silently dropping pre-existing limits when the object is unchanged.
        r.continuity = Some(Continuity::Whole);
    }
    crate::workflow::prepare(&mut r, &u.current);
    if !r.question.is_empty() && (r.intent != "clarify" || !valid(&r.question, 120)) {
        return Err(PROTOCOL);
    }
    match r.intent.as_str() {
        "act" if u.task_state != "idle" => return Err(CHANGED),
        "append" | "replace" if u.task_state == "idle" => return Err(CHANGED),
        "act" | "append" | "replace" => (),
        "activity" | "chat" | "inspect" | "mark" | "clear_marks" | "cancel" | "clarify"
        | "pause" | "standby" | "quiet" => {
            r.focus.clear();
            r.window.clear();
            return Ok(r);
        }
        _ => return Err(PROTOCOL),
    }
    if r.task_id.is_some() && r.intent != "act" {
        return Err(CHANGED);
    }
    if !matches!(r.window.as_str(), "" | "maximize" | "minimize" | "close") {
        return Err(PROTOCOL);
    }
    if !r.focus.is_empty()
        && (!valid(&r.focus, 80)
            || !(mentions(&u.current, &r.focus)
                || u.recent.iter().any(|old| {
                    mentions(&old.question, &r.focus) || mentions(&old.answer, &r.focus)
                })
                || (r.continuity.is_some_and(|scope| scope != Continuity::New)
                    && u.desktop_context.as_ref().is_some_and(|ctx| {
                        mentions(&ctx.original_request, &r.focus)
                            || ctx.goals.iter().any(|g| mentions(g, &r.focus))
                    }))))
    {
        // A paraphrase is not an authenticated target. Drop it instead of
        // rejecting the speaker's words without ever looking at the screen.
        // Never remove a binding on a window operation or allow typing into
        // an unconfirmed destination.
        if !r.window.is_empty() {
            return Err(UNCLEAR);
        }
        r.focus.clear();
        if crate::ground::explicit_clicks(&u.current).is_some() {
            r.relocate = true;
            r.review = true;
        } else {
            r.intent = "inspect".into();
            r.relocate = true;
        }
    }
    Ok(r)
}

pub fn is_receipt_only(text: &str) -> bool {
    let t = text.to_lowercase();
    const ATTENTION: &str = "请|不|没|未能|未确认|未完成|未生效|未显示|未找到|未操作|未知|未成功|未提交|未核实|未执行|未发送|登录|登陆|授权|权限|确认|验证码|失败|错误|无法|但|部分|需要|等候|等待|提示|警告|风险|限制|超时|建议|下一步|please|sign in|log in|login|confirm|authoriz|permission|need|error|fail|blocked|can't|cannot|partial|not |unable|waiting|however| but ";
    valid(text, 100)
        && !text.contains(['?', '？'])
        && !crate::workflow::requires_answer(text)
        && !ATTENTION.split('|').any(|word| t.contains(word))
}

fn available(n: &Node, op: &str) -> bool {
    n.actions.iter().any(|s| s == op)
}

impl Observation {
    pub(crate) fn restriction(&self) -> Option<ForegroundReason> {
        (self.state == "restricted"
            || self.foreground.is_empty()
            || self.foreground_reason != ForegroundReason::Unspecified)
            .then_some(self.foreground_reason)
    }
}

impl ForegroundReason {
    pub(crate) fn detail(self) -> &'static str {
        match self {
            Self::NoForeground => "Windows 暂时没有指定接收输入的窗口。",
            Self::Hidden => "当前窗口已隐藏或最小化。",
            Self::Changed => "读屏期间前台窗口发生了切换。",
            Self::OwnProcess => "当前仍是助手自己的窗口，尚未切回操作目标。",
            Self::Unavailable => "暂时无法核实前台窗口的身份或范围。",
            Self::Elevated => "目标窗口的权限高于当前客户端。",
            Self::Protected => "当前窗口开启了系统屏幕保护限制。",
            Self::Sensitive => "当前窗口涉及敏感输入，请在本机处理。",
            Self::ViewOnly => "当前窗口只允许查看。",
            Self::OtherUser => "当前窗口属于另一个用户。",
            Self::OtherSession => "当前窗口属于另一个系统会话。",
            Self::TargetClosed => "上一步的目标窗口已关闭，未向后面的窗口发送操作。",
            Self::UserInput => "检测到本机键鼠活动，已暂停操作。",
            Self::Unknown | Self::Unspecified => "暂时无法确认哪个窗口可以接收输入。",
        }
    }

    // Only these native findings can leave independent launch or focus
    // actions usable. Never infer a target from an image or a previous ref.
    pub(crate) fn permits(self, n: &Node) -> bool {
        matches!(
            self,
            Self::NoForeground | Self::Hidden | Self::Unavailable | Self::Unspecified
        ) && (n.name.starts_with("Focus · ") || n.name.starts_with("Open · "))
            && !n.r#ref.is_empty()
            && available(n, "invoke")
    }
}
pub(crate) fn alias(i: usize) -> String {
    format!("r{}", i + 1)
}

/// The native surface label is built from the current process identity.
/// A "Focus" item, in contrast, refers to a *different* live window,
/// possibly with the same application label.
pub fn open_foreground(label: &str, v: &Observation) -> bool {
    let Some(app) = label.strip_prefix("Open · ") else {
        return false;
    };
    if app.trim().is_empty() || v.restriction().is_some() {
        return false;
    }
    program_label(v).is_some_and(|p| p.eq_ignore_ascii_case(app))
}

pub(crate) fn local_anchor(n: &crate::Node) -> bool {
    n.role == "Text" && n.name.starts_with("RowLabel · ")
}
/// Only observation-scoped aliases cross the model boundary. No native IDs.
pub fn describe(v: &Observation) -> Value {
    let issue = v.restriction();
    let controls: Vec<_> = v
        .nodes
        .iter()
        .enumerate()
        .filter(|(_, n)| !local_anchor(n))
        // The old worker's generic restriction labels would make a model
        // invent a missing foreground even for a perfectly stable window.
        .filter(|(_, n)| {
            issue.is_none() || !matches!(n.r#ref.as_str(), "surface" | "desktop_restricted")
        })
        .map(|(i, n)| {
            let mut item = json!({"name":clip(&n.name,180)});
            if !n.state.is_empty() {
                item["state"] = clip(&n.state, 80).into();
            }
            if !n.bounds.is_empty() {
                item["bounds"] = json!(n.bounds);
            }
            if let Some(reason) = issue {
                if reason.permits(n) {
                    item["ref"] = alias(i).into();
                }
            } else if n.r#ref == "keyboard" && available(n, "set_value") {
                item["ref"] = "keyboard".into();
            } else if available(n, "invoke") {
                item["ref"] = alias(i).into();
                if open_foreground(&n.name, v) {
                    item["already_foreground"] = true.into();
                }
            }
            item
        })
        .collect();
    let mut view = json!({"foreground_title":clip(&v.title,180), "window_state":v.state,
        "width":v.width,"height":v.height,"controls":controls});
    if let Some(reason) = issue {
        view["window_state"] = "restricted".into();
        view["foreground_reason"] = json!(reason);
        view["input_limit"] = reason.detail().into();
    }
    view
}

#[derive(Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case", deny_unknown_fields)]
enum Decision {
    Finish {
        text: String,
        #[serde(default)]
        outcome: Completion,
        #[serde(default)]
        completed_steps: Vec<String>,
    },
    Observe {},
    WindowClose {},
    WindowMaximize {},
    WindowMinimize {},
    Invoke {
        r#ref: String,
    },
    Click {
        x: i64,
        y: i64,
    },
    DoubleClick {
        x: i64,
        y: i64,
    },
    RightClick {
        x: i64,
        y: i64,
    },
    Move {
        x: i64,
        y: i64,
    },
    Wheel {
        x: i64,
        y: i64,
        direction: String,
        steps: i64,
    },
    Drag {
        x: i64,
        y: i64,
        to_x: i64,
        to_y: i64,
    },
    Press {
        key: String,
    },
    Hotkey {
        key: String,
    },
    Type {
        text: String,
    },
    Insert {
        text: String,
    },
}

#[derive(Default, Clone)]
pub struct Proposal {
    pub action: Action,
    pub name: String,
    pub outcome: Completion,
    pub completed_steps: Vec<String>,
}

#[cfg(test)]
pub fn decide(text: &str, v: &Observation, p: &Plan) -> Checked<Proposal> {
    decide_for(text, v, p, Language::Chinese)
}
pub fn decide_for(text: &str, v: &Observation, p: &Plan, lang: Language) -> Checked<Proposal> {
    use Decision::*;
    let mut out = Proposal::default();
    let action = &mut out.action;
    let d: Decision = object(text)?;
    if let Some(target) = &p.recheck_target
        && !target.current(v)
    {
        // Only a single, freshly advertised original target can be focused.
        // Never type or click through an unexpected foreground.
        let restoring = match &d {
            Invoke { r#ref } => target.candidate(v).is_some_and(|i| alias(i) == *r#ref),
            _ => false,
        };
        if !restoring {
            action.kind = "finish".into();
            action.text = target.question(v, lang);
            out.outcome = Completion::NeedsUser;
            return Ok(out);
        }
    }
    let kind = match &d {
        Finish { .. } => "finish",
        Observe {} => "observe",
        WindowClose {} => "window_close",
        WindowMaximize {} => "window_maximize",
        WindowMinimize {} => "window_minimize",
        Invoke { .. } => "invoke",
        Click { .. } => "click",
        DoubleClick { .. } => "double_click",
        RightClick { .. } => "right_click",
        Move { .. } => "move",
        Drag { .. } => "drag",
        Wheel { .. } => "wheel",
        Press { .. } => "press",
        Hotkey { .. } => "hotkey",
        Type { .. } => "type",
        Insert { .. } => "insert",
    };
    action.kind = kind.into();
    let position = |x: i64, y: i64| (0..v.width).contains(&x) && (0..v.height).contains(&y);
    match d {
        Finish {
            text,
            outcome,
            completed_steps,
        } if !text.trim().is_empty() && text.len() <= 8192 => {
            action.text = text;
            if !p.steps.starts_with(&completed_steps) {
                return Err(PROTOCOL);
            }
            out.completed_steps = completed_steps;
            out.outcome = outcome;
        }
        Finish { .. } => return Err(PROTOCOL),
        Observe {} => (),
        WindowClose {} | WindowMaximize {} | WindowMinimize {} => {
            if kind.strip_prefix("window_") != Some(p.window.as_str())
                || v.restriction().is_some()
                || v.state == "minimized"
                || (!p.focus.is_empty() && !matches_title(&v.title, &p.focus))
            {
                return Err(UNCLEAR);
            }
        }
        Invoke { r#ref } => {
            let Some((_, n)) =
                v.nodes.iter().enumerate().find(|(i, n)| {
                    alias(*i) == r#ref && available(n, "invoke") && !n.r#ref.is_empty()
                })
            else {
                return Err(PROTOCOL);
            };
            let focus = n.name.starts_with("Focus · ");
            if !p.window.is_empty() && (!focus || !matches_title(&n.name, &p.focus))
                || v.restriction().is_some_and(|reason| {
                    !reason.permits(n)
                        || v.nodes
                            .iter()
                            .filter(|m| m.name == n.name && reason.permits(m))
                            .count()
                            != 1
                })
            {
                return Err(UNCLEAR);
            }
            action.r#ref = n.r#ref.clone();
            out.name = n.name.clone();
        }
        _ if !p.window.is_empty() || v.restriction().is_some() => {
            return Err(UNCLEAR);
        }
        Click { x, y }
        | DoubleClick { x, y }
        | RightClick { x, y }
        | Move { x, y }
        | Wheel { x, y, .. }
        | Drag { x, y, .. } => {
            if !position(x, y) {
                return Err(PROTOCOL);
            }
            action.x = x;
            action.y = y;
            if matches!(kind, "click" | "double_click") {
                let mut hit = v.nodes.iter().filter(|node| {
                    available(node,"invoke") && matches!(node.bounds.as_slice(), &[left, top, width, height]
                         if (left..left.saturating_add(width)).contains(&x) && (top..top.saturating_add(height)).contains(&y))
                });
                // Use a unique UIA hit as a duplicate guard, never as input authority.
                if let Some(n) = hit.next()
                    && hit.next().is_none()
                {
                    out.name.clone_from(&n.name);
                }
            }
            match d {
                Drag { to_x, to_y, .. } => {
                    if !position(to_x, to_y) {
                        return Err(PROTOCOL);
                    }
                    action.to_x = to_x;
                    action.to_y = to_y;
                }
                Wheel {
                    direction, steps, ..
                } => {
                    if !matches!(direction.as_str(), "up" | "down") || !(1..=5).contains(&steps) {
                        return Err(PROTOCOL);
                    }
                    action.direction = direction;
                    action.steps = steps;
                }
                _ => (),
            }
        }
        Press { .. } | Hotkey { .. } | Type { .. } | Insert { .. } => {
            if !v
                .nodes
                .iter()
                .any(|n| n.r#ref == "keyboard" && available(n, "set_value"))
            {
                return Err(UNCLEAR);
            }
            action.r#ref = "keyboard".into();
            match d {
                Press { key } | Hotkey { key } if valid(&key, 17) => action.key = key,
                Type { text } | Insert { text } if valid(&text, 512) => action.text = text,
                _ => return Err(PROTOCOL),
            }
        }
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn one_strict_action_with_no_extra_keys_and_no_implicit_coordinates() {
        let v = Observation {
            width: 300,
            height: 300,
            foreground: "frame".into(),
            title: "Test · Editor".into(),
            nodes: vec![Node {
                r#ref: "opaque".into(),
                actions: vec!["invoke".into()],
                ..Node::default()
            }],
            ..Observation::default()
        };
        for raw in [
            r#"{"kind":"shell"}"#,
            r#"{"kind":"click","x":1}"#,
            r#"{"kind":"click","x":-1,"y":0}"#,
            r#"{"kind":"click","x":0,"y":300}"#,
            r#"{"kind":"move","x":1,"y":5,"x":0}"#,
            r#"{"kind":"wheel","x":0,"y":1,"direction":"up","steps":6}"#,
            r#"{"kind":"drag","x":0,"y":0,"to_y":1}"#,
            r#"{"kind":"invoke","ref":"opaque"}"#,
            r#"{"kind":"window_close"}"#,
            r#"{"kind":"press","key":"enter"}"#,
            r#"{"kind":"invoke","ref":"r1","kind":"click"}"#,
            r#"{"kind":"invoke","ref":"r1","k\u0069nd":"click"}"#,
            r#"{"kind":"click","x":4,"y":3,"then":[]}"#,
            r#"{"kind":"click","x":"4","y":3}"#,
            r#"{"kind":"observe","extra":null}"#,
            r#"{"kind":"click","x":3,"y":3} {}"#,
        ] {
            assert!(decide(raw, &v, &Plan::default()).is_err(), "{raw}");
        }
        let p = Plan {
            focus: "TEST EDITOR".into(),
            window: "close".into(),
            ..Plan::default()
        };
        for raw in [
            r#"{"kind":"click","x":5,"y":5}"#,
            r#"{"kind":"hotkey","key":"alt+f4"}"#,
            r#"{"kind":"window_maximize"}"#,
            r#"{"kind":"invoke","ref":"r1"}"#,
            r#"{"kind":"window_close","ref":"r1"}"#,
        ] {
            assert!(decide(raw, &v, &p).is_err(), "{raw}");
        }
        assert!(decide(r#"{"kind":"window_close"}"#, &v, &p).is_ok());
        let u = Utterance {
            current: "Please close Test Editor".into(),
            task_state: "idle",
            recent: vec![],
            desktop_context: None,
        };
        assert!(
            resolve(
                r#"{"intent":"act","window":"close","focus":"testeditor"}"#,
                &u
            )
            .is_ok()
        );
        assert!(resolve(r#"{"intent":"act","window":"close","focus":"other"}"#, &u).is_err());
        assert!(resolve(r#"{"intent":"chat","intent":"act"}"#, &u).is_err());
        assert!(resolve(r#"{"intent":"replace"}"#, &u).is_err());
        assert!(resolve(r#"{"intent":"resume"}"#, &u).is_err());
    }
    #[test]
    fn foreground_reasons_are_bounded_and_compatible() {
        for raw in [json!(null), json!("")] {
            let v: Observation = serde_json::from_value(json!({
                "foreground":"id", "state":"normal", "foreground_reason":raw
            }))
            .unwrap();
            assert!(v.restriction().is_none());
            assert!(describe(&v).get("input_limit").is_none());
        }
        let v: Observation = serde_json::from_value(json!({
            "foreground":"id", "state":"normal", "foreground_reason":"private-diagnostic",
            "nodes":[{"name":"Focus · target","ref":"id","actions":["invoke"]}]
        }))
        .unwrap();
        let view = describe(&v);
        assert!(!view.to_string().contains("private-"));
        assert_eq!(view["window_state"], "restricted");
        assert_eq!(view["foreground_reason"], "unknown");
        assert!(view["controls"][0].get("ref").is_none());
        assert!(decide(r#"{"kind":"invoke","ref":"r1"}"#, &v, &Plan::default()).is_err());
        assert!(decide(r#"{"kind":"click","x":1,"y":1}"#, &v, &Plan::default()).is_err());
    }
    #[test]
    fn no_title_does_not_require_another_launch_or_invalidate_desktop_input() {
        let v: Observation = serde_json::from_value(json!({
            "foreground":"id", "state":"normal", "width":1200,"height":800,
            "nodes":[{"ref":"surface","name":"Desktop · Test ·"}]
        }))
        .unwrap();
        assert!(open_foreground("Open · Test", &v));
        assert!(decide(r#"{"kind":"click","x":1,"y":1}"#, &v, &Plan::default()).is_ok());
    }
    #[test]
    fn native_pipe_compatibility() {
        let v:Observation=serde_json::from_value(json!({
            "width":1024,"height":768,"foreground":"private","state":"normal",
            "nodes":[{"name":"button","ref":"private-id","state":null,"bounds":null,"actions":["invoke"]}]
        })).unwrap();
        assert!(!describe(&v).to_string().contains("private"));
        let p = decide(
            "```json\n{\"kind\":\"invoke\",\"ref\":\"r1\"}\n```",
            &v,
            &Plan::default(),
        )
        .unwrap();
        assert_eq!(
            json!(p.action),
            json!({"kind":"invoke","ref":"private-id","x":0,"y":0})
        );
    }
}

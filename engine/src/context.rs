//! Session-only checkpoints. An archived task contains neither authority to
//! send another input nor a copy of the desktop. Job IDs used by the Windows
//! worker are separate, freshly generated, and never submitted to a model.
use crate::Observation;
use crate::language::{Language, localized};
use crate::policy::{DesktopContext, Plan, Resolution, TaskWindow, clip, valid};
use serde::{Deserialize, Serialize};
use std::time::Instant;

const MAX_PENDING: usize = 8;

#[derive(Clone, Serialize)]
pub struct TaskCard {
    task_id: i64,
    request: String,
    constraints: Vec<String>,
    status: &'static str,
}

#[derive(Clone)]
pub struct Checkpoint {
    pub owner: i64,
    pub context: DesktopContext,
    pub window: Option<TaskWindow>,
    pub observed: Option<Instant>,
}

impl DesktopContext {
    /// Keep this usable while the desktop lane is occupied. No model
    /// reconstruction, screen labels, pasted values or raw keys in the reply.
    pub fn activity(&self, lang: Language) -> String {
        if self.recent_inputs.is_empty() {
            return lang.text("当前任务还没有可核对的操作回执。").into();
        }
        let mut lines = vec![lang.text("这项任务最近的操作回执（最多 8 条）").to_string()];
        for step in &self.recent_inputs {
            let action = lang.text(match step.kind.as_str() {
                "invoke" => "使用控件",
                "click" => "点击",
                "double_click" => "双击",
                "right_click" => "右击",
                "type" | "insert" => "输入文字",
                "press" | "hotkey" => "按键",
                "drag" => "拖动",
                "move" => "移动指针",
                "wheel" => "滚动",
                "window_close" => "请求关窗",
                "window_maximize" => "请求最大化",
                "window_minimize" => "请求最小化",
                _ => "操作",
            });
            let evidence = lang.text(match step.result.as_str() {
                "verified:closed" => "已核实窗口关闭",
                "verified:minimized" => "已核实窗口最小化",
                "verified:maximized" => "已核实窗口最大化",
                "verified" if step.observed_after => "输入已送达，之后已重新观察",
                "verified" => "输入已送达，还没有后续画面",
                x if x.starts_with("not_executed") => "未执行",
                _ => "结果不明，需核对",
            });
            lines.push(localized!(
                lang,
                "{}．{action}，{evidence}。",
                "{}. {action} — {evidence}.",
                lines.len()
            ));
        }
        if self.recent_inputs.iter().any(|i| i.result == "verified") {
            lines.push(lang.text("仅凭输入已送达，无法判断目标是否达成。").into());
        }
        lines.join("\n")
    }
    pub fn resumable(&self) -> bool {
        matches!(
            self.outcome,
            "needs_user" | "partial" | "uncertain" | "blocked" | "budget" | "parked"
        ) && !self.goals.is_empty()
            && !self
                .last_input
                .as_ref()
                .is_some_and(|i| i.result.ends_with(":target_gone"))
    }
    pub fn unresolved(&self) -> bool {
        self.outcome == "uncertain"
            || self.last_input.as_ref().is_some_and(|i| {
                i.result.starts_with("unknown")
                    || (self.resumable() && i.result == "verified" && !i.observed_after)
            })
    }
    fn request(&self) -> &str {
        if self.original_request.is_empty() {
            self.goals.first().map_or("", String::as_str)
        } else {
            &self.original_request
        }
    }
    fn references(&self, part: &str) -> bool {
        self.original_request.contains(part)
            || self
                .goals
                .iter()
                .chain(&self.constraints)
                .any(|g| g.contains(part))
    }
}

// UI only. No observations, model output, raw input values or native IDs.
// owner changes on every resumption; id remains the stable user-facing number.
#[derive(Serialize, Clone)]
struct Row {
    owner: i64,
    id: i64,
    request: String,
    status: &'static str,
    progress: String,
    selected: bool,
    resumable: bool,
}

impl DesktopContext {
    pub fn progress(&self, lang: Language) -> String {
        let mut effects = 0;
        let mut delivered = 0;
        let mut skipped = 0;
        let mut unknown = 0;
        for step in &self.recent_inputs {
            match step.result.as_str() {
                "verified:closed" | "verified:minimized" | "verified:maximized" => effects += 1,
                "verified" => delivered += 1,
                s if s.starts_with("not_executed") => skipped += 1,
                _ => unknown += 1,
            }
        }
        if self.recent_inputs.is_empty() {
            return lang.text("尚无操作回执").into();
        }
        let evidence = [
            ("核实窗口变化", effects),
            ("输入送达", delivered),
            ("未执行", skipped),
            ("结果不明", unknown),
        ]
        .into_iter()
        .filter(|(_, n)| *n > 0)
        .map(|(k, n)| localized!(lang, "{} {n} 次", "{} ({n})", lang.text(k)))
        .collect::<Vec<_>>();
        localized!(
            lang,
            "最近 {} 次回执，{}",
            "Recent actions ({}) · {}",
            self.recent_inputs.len(),
            evidence.join(if lang.english() { ", " } else { "，" })
        )
    }
    fn display_status(&self, lang: Language) -> &'static str {
        lang.text(match self.outcome {
            "parked" => "已暂停",
            "needs_user" => "等你补充",
            "partial" => "部分完成",
            "uncertain" => "结果待核对",
            "budget" => "到达执行上限",
            "cancelled" => "已停止",
            _ => "操作受阻",
        })
    }
    fn row(&self, owner: i64, selected: bool, lang: Language) -> Row {
        Row {
            owner,
            id: self.task_id.unwrap_or(owner),
            request: clip(self.request(), 64),
            status: self.display_status(lang),
            progress: self.progress(lang),
            selected,
            resumable: self.resumable(),
        }
    }
}
#[derive(Default)]
pub struct Suspended {
    tasks: Vec<Checkpoint>,
    cancelled: Option<Row>,
    pub selected: Option<i64>,
}

impl Suspended {
    pub fn snapshot(&self, lang: Language) -> String {
        let mut rows = self
            .tasks
            .iter()
            .map(|p| {
                p.context
                    .row(p.owner, p.context.task_id == self.selected, lang)
            })
            .collect::<Vec<_>>();
        if let Some(row) = &self.cancelled {
            rows.push(row.clone());
        }
        serde_json::to_string(&rows).expect("serializable task rows")
    }
    pub fn record_stop(&mut self, owner: i64, context: &DesktopContext, lang: Language) {
        let mut stopped = context.row(owner, false, lang);
        stopped.resumable = false;
        stopped.status = lang.text("已停止");
        self.cancelled = Some(stopped);
    }
    pub fn full(&self) -> bool {
        self.tasks.len() >= MAX_PENDING
    }
    pub fn is_empty(&self) -> bool {
        self.tasks.is_empty()
    }
    pub fn has_uncertain(&self) -> bool {
        self.tasks.iter().any(|p| p.context.unresolved())
    }
    pub fn push(&mut self, checkpoint: Checkpoint) {
        let id = checkpoint.context.task_id;
        self.tasks.retain(|p| p.context.task_id != id);
        self.tasks.insert(0, checkpoint);
        self.tasks.truncate(MAX_PENDING);
        self.selected = None;
    }
    pub fn single_or_selected(&self) -> Option<i64> {
        self.selected.or_else(|| {
            if self.tasks.len() == 1 {
                self.tasks[0].context.task_id
            } else {
                None
            }
        })
    }
    pub fn pending_id(&self, owner: i64) -> Option<i64> {
        self.tasks
            .iter()
            .find(|p| p.owner == owner)
            .and_then(|p| p.context.task_id)
    }
    pub fn get(&self, id: i64) -> Option<&Checkpoint> {
        self.tasks.iter().find(|p| p.context.task_id == Some(id))
    }
    pub fn take(&mut self, id: i64) -> Option<Checkpoint> {
        let idx = self
            .tasks
            .iter()
            .position(|p| p.context.task_id == Some(id))?;
        self.selected = None;
        Some(self.tasks.remove(idx))
    }
    pub fn current(&self) -> Option<&Checkpoint> {
        self.tasks
            .iter()
            .find(|p| p.context.task_id == self.selected)
            .or(self.tasks.first())
    }
    pub fn cards(&self) -> Vec<TaskCard> {
        self.tasks
            .iter()
            .filter_map(|p| {
                let c = &p.context;
                // Only user-supplied strings may appear in the non-visual router.
                Some(TaskCard {
                    task_id: c.task_id?,
                    request: clip(c.request(), 128),
                    constraints: c.constraints.iter().take(6).cloned().collect(),
                    status: c.outcome,
                })
            })
            .collect()
    }
    pub fn question(&self, lang: Language) -> String {
        let parts = self
            .tasks
            .iter()
            .map(|p| {
                let c = &p.context;
                localized!(
                    lang,
                    "#{}「{}」{}，{}",
                    "#{} “{}” · {} · {}",
                    c.task_id.unwrap_or_default(),
                    clip(c.request(), 32),
                    c.display_status(lang),
                    c.progress(lang)
                )
            })
            .collect::<Vec<_>>();
        let intro = if parts.len() > 1 {
            lang.text("有多项未完成。请指明要处理哪项，例如任务编号或原要求。")
        } else {
            lang.text("请核对是否指这项待办。")
        };
        format!("{intro}\n{}", parts.join("\n"))
    }
    /// A task name alone is never approval for its pending choice.
    pub fn pick(
        &self,
        current: &str,
        r: &Resolution,
        lang: Language,
    ) -> Result<Option<(i64, bool)>, String> {
        if self.is_empty() {
            return if r.task_id.is_some() {
                Err(lang.text("找不到指定的待办，请重新说明任务和限制。").into())
            } else {
                Ok(None)
            };
        }
        let quoted_id = task_number(current);
        if quoted_id.is_some() && r.task_id.is_some() && quoted_id != r.task_id {
            return Err(self.question(lang));
        }
        let reference = r.task_reference.trim();
        let named = if reference.chars().count() >= 2 && current.contains(reference) {
            let mut found = self
                .tasks
                .iter()
                .filter(|p| p.context.references(reference))
                .filter_map(|p| p.context.task_id);
            found.next().filter(|_| found.next().is_none())
        } else {
            None
        };
        if quoted_id.is_some() && named.is_some() && named != quoted_id {
            return Err(self.question(lang));
        }
        // A guessed model id or prior selection cannot settle an ambiguous
        // cancellation. An unmatched name may refer to an already stopped task.
        if quoted_id.is_none()
            && named.is_none()
            && (!reference.is_empty() || self.tasks.len() > 1 && r.intent == "cancel")
        {
            return Err(self.question(lang));
        }
        let id = quoted_id
            .or(named)
            .or(self.single_or_selected())
            .ok_or_else(|| self.question(lang))?;
        if !self.tasks.iter().any(|p| p.context.task_id == Some(id))
            || r.task_id.is_some_and(|k| k != id)
        {
            return Err(lang
                .text("未能核实要继续的任务。请确认编号或重新说明目标。")
                .into());
        }
        // A router must not silently elect the most recent task. When several
        // require a decision, first identify one then re-state its question.
        let select_only = self.tasks.len() > 1 && self.selected != Some(id);
        Ok(Some((id, select_only)))
    }
}

fn task_number(message: &str) -> Option<i64> {
    let mut parsed = message
        .split(['#', '＃'])
        .skip(1)
        .chain(message.split("任务").skip(1))
        .filter_map(|s| {
            let s = s.trim_start();
            let digits = s
                .as_bytes()
                .iter()
                .take_while(|v| v.is_ascii_digit())
                .count();
            s[..digits].parse::<i64>().ok()
        });
    let id = parsed.next()?;
    Some(if parsed.any(|another| another != id) {
        -1
    } else {
        id
    })
}

/// A narrow change affects a named sub-range only. A whole-task change
/// supersedes exactly the quoted old clause. Nothing else is silently dropped.
#[derive(Clone, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub struct ConstraintChange {
    old: String,
    new: String,
    #[serde(default)]
    scope: String,
}

impl ConstraintChange {
    pub fn checked(&self, current: &str, limits: &[String]) -> bool {
        // A model can identify changed formatting or wording. Lifting
        // prohibitions, grants or privacy limits is never its decision.
        let old = self.old.to_lowercase();
        let protected = [
            "不要",
            "不许",
            "不得",
            "别",
            "只能",
            "禁止",
            "不准",
            "仅",
            "不允许",
            "发送",
            "删除",
            "分享",
            "授权",
            "权限",
            "同意",
            "共享",
            "隐私",
            "支付",
            "密钥",
            "提交",
            "保存",
            "确认",
            "never",
            "don't",
            "do not",
            "only",
            "send",
            "submit",
            "permit",
            "delete",
            "share",
            "save",
            "approve",
        ]
        .iter()
        .any(|word| old.contains(word));
        !protected
            && valid(&self.old, 80)
            && valid(&self.new, 80)
            && current.contains(&self.new)
            && limits.contains(&self.old)
            && (self.scope.is_empty() || (valid(&self.scope, 40) && self.new.contains(&self.scope)))
            && self
                .old
                .chars()
                .zip(self.old.chars().skip(1))
                .any(|(a, b)| {
                    a.is_alphanumeric()
                        && b.is_alphanumeric()
                        && self.new.contains(&format!("{a}{b}"))
                })
    }
    pub fn apply(&self, plan: &mut Plan) {
        if self.scope.is_empty() {
            plan.constraints.retain(|c| c != &self.old);
            plan.constraint_changes.retain(|ch| ch.old != self.old);
        }
        if !plan.constraints.contains(&self.new) {
            plan.constraints.push(self.new.clone());
        }
        plan.constraint_changes.push(self.clone());
    }
}

// Captions and text labels are untrusted historical observations, not
// locators. Keep just the latest bounded evidence per surface. Never retain
// pixels, native references, edit fields, keyboard contents or coordinates.
#[derive(Clone, Serialize)]
pub struct Evidence {
    #[serde(skip)]
    owner: String,
    title: String,
    fields: Vec<String>,
}

impl Plan {
    pub fn record_view(&mut self, v: &Observation) {
        if v.state == "restricted" || v.foreground.is_empty() {
            return;
        }
        let title = clip(&v.title, 140);
        let fields = v
            .nodes
            .iter()
            .filter(|n| !crate::policy::local_anchor(n))
            .filter(|n| !matches!(n.r#ref.as_str(), "surface" | "keyboard" | "screen_mode"))
            .filter(|n| {
                matches!(
                    n.role.as_str(),
                    "Text" | "DataItem" | "ListItem" | "TabItem"
                ) || ["DataItem · ", "ListItem · ", "TabItem · "]
                    .iter()
                    .any(|prefix| n.name.starts_with(prefix))
            })
            .filter(|n| valid(&n.name, 96) && !n.name.starts_with("Edit · "))
            .take(12)
            .map(|n| n.name.clone())
            .collect::<Vec<_>>();
        self.observations
            .retain(|o| o.owner != v.foreground || o.title != title);
        self.observations.push(Evidence {
            owner: v.foreground.clone(),
            title,
            fields,
        });
        if self.observations.len() > 4 {
            self.observations.remove(0);
        }
    }
}

// Narrow, fail-closed compatibility for old intent routers. These signals
// can pause an already-ambiguous job, never promote chat to an operation.
pub fn amendment(current: &str) -> bool {
    let t = current.trim().to_lowercase();
    [
        "先别",
        "不对",
        "改为",
        "改成",
        "都改",
        "全文都",
        "剩下",
        "不要再",
        "instead",
        "change the ",
    ]
    .iter()
    .any(|prefix| t.starts_with(prefix))
}

/// Only used locally to reject stale ordinal choices and redundant selections.
/// Dynamic IDs, absolute coordinates and application names are not retained.
#[derive(Clone)]
pub struct Choice {
    name: String,
    selected: bool,
}
impl Choice {
    pub fn in_view(view: &Observation) -> Vec<Choice> {
        view.nodes
            .iter()
            .filter_map(|n| {
                let (role, name) = n.name.split_once(" · ").unwrap_or((&n.role, &n.name));
                if !matches!(
                    role,
                    "Button"
                        | "ListItem"
                        | "MenuItem"
                        | "RadioButton"
                        | "CheckBox"
                        | "TabItem"
                        | "ComboBox"
                        | "TreeItem"
                ) {
                    return None;
                }
                let (label, state) = name
                    .rsplit_once(" [")
                    .filter(|(_, s)| s.ends_with(']'))
                    .map_or((name, n.state.as_str()), |(label, s)| {
                        (label, s.trim_end_matches(']'))
                    });
                valid(label, 96).then(|| Choice {
                    name: label.to_owned(),
                    selected: state
                        .split(',')
                        .any(|x| x.trim().eq_ignore_ascii_case("selected")),
                })
            })
            .take(48)
            .collect()
    }
    pub fn check(
        previous: &[Self],
        view: &Observation,
        reply: &str,
        lang: Language,
    ) -> Option<(String, crate::policy::Completion)> {
        use crate::policy::Completion;
        let raw = reply.trim_matches([' ', '。', '.', '!', '！']);
        let answer = ["请选择", "选择", "就选", "请选", "选", "pick ", "select "]
            .iter()
            .find_map(|prefix| raw.strip_prefix(prefix))
            .unwrap_or(raw)
            .trim();
        let ordinal = answer
            .strip_prefix('第')
            .and_then(|s| s.strip_suffix(['个', '项', '条']))
            .is_some_and(|s| {
                !s.is_empty()
                    && s.chars()
                        .all(|c| c.is_ascii_digit() || "一二三四五六七八九十两".contains(c))
            })
            || matches!(
                answer,
                "第一个" | "最后一个" | "first" | "second" | "third" | "last"
            );
        let fresh = Self::in_view(view);
        if ordinal
            && (previous.is_empty()
                || previous
                    .iter()
                    .map(|c| &c.name)
                    .ne(fresh.iter().map(|c| &c.name)))
        {
            return Some((
                lang.text("前后选项顺序无法核实。请告诉我想选的名称，我会重新核对。")
                    .into(),
                Completion::NeedsUser,
            ));
        }
        let mut matches = fresh
            .iter()
            .filter(|item| item.name.eq_ignore_ascii_case(answer));
        let chosen = matches.next()?;
        if matches.next().is_some() {
            return Some((
                localized!(
                    lang,
                    "当前有多个「{}」。请补充目标所在的位置。",
                    "Several items are named “{}”. Specify where the target is.",
                    clip(answer, 40)
                ),
                Completion::NeedsUser,
            ));
        }
        if chosen.selected {
            return Some((
                localized!(
                    lang,
                    "「{}」已经选中，没有重复点击。",
                    "“{}” is already selected. No repeat click was sent.",
                    clip(answer, 40)
                ),
                Completion::Answer,
            ));
        }
        None
    }
}

// Limits explicitly spanning tasks belong to this live session. Keep them
// outside the task archive: restoring an older checkpoint must never roll
// back a newer restriction. No persistence beyond the current session.
#[derive(Default)]
pub(crate) struct SessionLimits {
    pub clauses: Vec<String>,
    // One pending conflict, not a reusable authorization. A restated request
    // and the exact exception marker are both required on the next turn.
    pending: Option<(i64, String, String)>,
}

const NEGATIVES: &[&str] = &[
    "不要",
    "禁止",
    "不允许",
    "不准",
    "不得",
    "别",
    "do not ",
    "don't ",
    "never ",
];
fn prohibition(clause: &str) -> Option<&str> {
    NEGATIVES
        .iter()
        .find_map(|word| clause.split_once(word).map(|(_, subject)| subject.trim()))
        .filter(|s| !s.is_empty())
}

fn clauses(text: &str) -> impl Iterator<Item = &str> {
    text.split(['。', '，', ',', '；', ';', '!', '！'])
        .map(str::trim)
        .filter(|s| !s.is_empty())
}

fn persistent(clause: &str) -> bool {
    let lower = clause.to_lowercase();
    let t = lower.trim_start_matches("请");
    if t.starts_with("never ") {
        return true;
    }
    // Restrict the fallback to a direct, persistent negative imperative.
    // "The user previously said today ..." and a quoted example must not
    // become a durable order merely because they contain a negative word.
    let Some(rest) = [
        "从现在起",
        "从现在开始",
        "今天",
        "本次会话",
        "整个会话",
        "这次会话",
        "以后",
        "始终",
        "一直",
        "today ",
        "this session ",
        "from now on ",
    ]
    .iter()
    .find_map(|prefix| t.strip_prefix(prefix)) else {
        return false;
    };
    let body = rest.trim_start_matches([' ', '都', '请', '也', '再']);
    NEGATIVES.iter().any(|p| body.starts_with(p))
}

fn canonical(text: &str) -> String {
    text.to_lowercase()
        .replace("点击", "点")
        .replace("点一下", "点")
        .chars()
        .filter(|c| c.is_alphanumeric())
        .collect()
}

fn conflicts(limit: &str, request: &str) -> bool {
    let lower = limit.to_lowercase();
    let Some(deny) = prohibition(&lower) else {
        return false;
    };
    let key = canonical(deny);
    // This fallback can only veto an action. In particular, identifying a
    // matching phrase cannot turn an answer or a model suggestion into input.
    !key.is_empty()
        && clauses(request).any(|part| {
            prohibition(&part.to_lowercase()).is_none() && canonical(part).contains(&key)
        })
}

impl SessionLimits {
    pub fn remember(&mut self, current: &str, route: &Resolution) -> Result<(), &'static str> {
        // A model-proposed scope must be quoted in the user's new words,
        // never copied from prior observations, history or a model summary.
        if current.contains(['？', '?', '“', '”', '「', '」', '"'])
            || current.ends_with(['吗', '呢'])
        {
            return Ok(());
        }
        let quoted = route.session_limits.iter().take(3);
        for s in clauses(current).filter(|s| {
            persistent(s) && (current.starts_with(*s) || quoted.clone().any(|q| q == s))
        }) {
            if self.clauses.iter().any(|v| v == s) {
                continue;
            }
            if self.clauses.len() >= 12 || !valid(s, 80) {
                return Err("会话限制较长，请保留现有限制并简短说明新要求。");
            }
            self.clauses.push(s.to_owned());
        }
        Ok(())
    }

    pub fn authorize(
        &mut self,
        current: &str,
        route: &Resolution,
        turn: i64,
        lang: Language,
    ) -> Result<Option<String>, String> {
        let prior = self.pending.take();
        let exempt = prior
            .as_ref()
            .filter(|(id, _, request)| {
                *id + 1 == turn
                    && route.intent == "act"
                    && route.task_id.is_none()
                    && matches!(
                        route.continuity,
                        None | Some(crate::policy::Continuity::New)
                    )
                    && [
                        "仅这次例外",
                        "这次例外",
                        "这一次例外",
                        "仅本次例外",
                        "just this once",
                    ]
                    .iter()
                    .any(|prefix| {
                        current
                            .to_lowercase()
                            .strip_prefix(prefix)
                            .is_some_and(|suffix| {
                                suffix
                                    .trim_start_matches([' ', '，', ',', '：', ':'])
                                    .trim_end_matches(['。', '！', '!', '.'])
                                    == request
                                        .to_lowercase()
                                        .trim_end_matches(['。', '！', '!', '.'])
                            })
                    })
            })
            .map(|(_, limit, _)| limit.clone());
        let hit = self.clauses.iter().find(|limit| {
            Some(*limit) != exempt.as_ref()
                && (*limit == &route.conflicts_with || conflicts(limit, current))
        });
        if let Some(limit) = hit {
            self.pending = Some((turn, limit.clone(), current.to_owned()));
            return Err(localized!(
                lang,
                "你要求“{limit}”。这次要破例吗？如需破例，请说“仅这次例外”，并重复刚才的操作和对象。",
                "Your instruction was “{limit}”. Make a one-time exception? To do so, say “just this once” and repeat the action and target."
            ));
        }
        Ok(exempt)
    }

    pub fn conflicts_with_goals(&self, goals: &[String]) -> bool {
        self.clauses
            .iter()
            .any(|limit| goals.iter().any(|g| conflicts(limit, g)))
    }
}

// A missing field is not a request to undo narration. A quoted preference
// may change presentation, never the review gate or a pending permission.
pub(crate) fn feedback_change(current: &str, route: &Resolution) -> bool {
    use crate::policy::Feedback;
    let quote = route.feedback_change.as_str();
    valid(quote, 80)
        && current.contains(quote)
        && !matches!(route.feedback, Feedback::Auto)
        && feedback_phrase(quote)
        && [
            "每步",
            "每一步",
            "逐步",
            "全程",
            "只",
            "不必",
            "不用",
            "不要",
            "别",
            "无需",
            "静默",
            "静音",
            "不再",
            "改成",
            "恢复",
            "step",
            "silent",
            "stop",
            "only",
            "don't",
        ]
        .iter()
        .any(|s| quote.to_lowercase().contains(s))
}

pub(crate) fn feedback_phrase(quote: &str) -> bool {
    let words = quote.to_lowercase();
    [
        "反馈", "提示", "说", "讲", "汇报", "报", "念", "告诉", "解释", "静默", "出声", "narrat",
        "report", "silent", "tell", "speak",
    ]
    .iter()
    .any(|s| words.contains(s))
}

pub(crate) fn position_choice(current: &str) -> bool {
    let words = current
        .trim_end_matches(['。', '！', '!', '.'])
        .trim()
        .to_lowercase();
    let answer = words
        .strip_prefix("选")
        .or_else(|| words.strip_prefix("就"))
        .unwrap_or(&words);
    let label = answer
        .trim_end_matches("那个")
        .trim_end_matches("这个")
        .trim_end_matches('的');
    matches!(
        label,
        "上面"
            | "下面"
            | "上边"
            | "下边"
            | "左边"
            | "右边"
            | "左侧"
            | "右侧"
            | "前面"
            | "后面"
            | "中间"
            | "the bottom one"
            | "the top one"
            | "the left one"
            | "the right one"
    )
}

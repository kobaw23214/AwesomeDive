use crate::language::{Language, localized};
use crate::{
    Config, Desktop, Event, Observation,
    model::{Call, Model},
    policy::*,
    prompts,
};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tokio::{
    runtime::{Builder, Runtime},
    sync::{Mutex as Lane, watch},
};
use uuid::Uuid;

type Sink = Arc<dyn Fn(Event) + Send + Sync>;

/// A single continuing conversation. The sink receives ordered notifications and
/// must enqueue them promptly without calling back into this engine. Public
/// methods never wait for inference, a screenshot, or a desktop write.
pub struct Engine {
    pub(crate) shared: Arc<Core>,
    pub(crate) runtime: Option<Runtime>,
}

pub(crate) struct Core {
    pub lang: Language,
    pub state: Mutex<State>,
    pub desktop: Arc<dyn Desktop>,
    pub model: Model,
    pub emit: Sink,
    // Do not interleave a side inspection with a one-use observation/act pair.
    pub screen: Lane<()>,
    // Do not let a delayed release overtake a successor task.
    pub workers: Lane<()>,
}

#[derive(Clone, Copy)]
pub(crate) struct Turn {
    pub id: i64,
    pub start: Instant,
}

pub(crate) struct Job {
    pub owner: Turn,
    pub deadline: Instant,
    pub epoch: u64,
    pub paused: bool,
    paused_at: Option<Instant>,
    pub plan: Plan,
    pub previous: Option<DesktopContext>,
    pub wake: watch::Sender<()>,
}
impl Job {
    pub fn set_paused(&mut self, paused: bool) {
        if self.paused == paused {
            return;
        }
        self.set_paused_at(paused, Instant::now());
    }
    fn set_paused_at(&mut self, paused: bool, now: Instant) {
        if paused {
            self.paused_at = Some(now);
        } else if let Some(start) = self.paused_at.take() {
            // Only active execution consumes the deadline. Native frame leases
            // remain independent; a new observation is mandatory after resume.
            self.deadline = now + self.deadline.saturating_duration_since(start);
        }
        self.paused = paused;
        self.invalidate();
    }
    pub fn invalidate(&mut self) {
        self.epoch += 1;
        self.wake.send_replace(());
    }
}

#[derive(Default)]
pub(crate) struct State {
    pub stopped: bool,
    pub(crate) standby: bool,
    pub job: Option<Job>,
    pub(crate) side: Option<watch::Sender<()>>,
    history: Vec<Entry>,
    last_desktop: i64,
    last_edit: i64,
    pub(crate) next: i64,
    subject_turn: i64,
    foreground: String,
    context: DesktopContext,
    tasks: crate::context::Suspended,
    limits: crate::context::SessionLimits,
    last_observed: Option<Instant>,
    // Independent of side inspections and unrelated conversation.
    pub task_window: Option<TaskWindow>,
    pub guard: crate::guard::Guard,
    pending_question: i64,
    routing: Option<i64>,
}

const STOPPED: &str = "本机对话已停止。";
const STANDBY: &str = "对话已暂停，请先唤醒对话。";
const IDLE: &str = "当前没有正在执行的操作。";
const INVALID: &str = "无效的本机口令。";

impl State {
    pub(crate) fn invalidate_marks(&mut self) {
        if self
            .history
            .last()
            .is_some_and(|e| matches!(e.kind.as_str(), "mark" | "clear_marks"))
        {
            self.side = None;
        }
        self.guard.labels.clear();
        self.guard.cleared_at = self.next;
    }
    pub(crate) fn resolving(&self) -> bool {
        self.routing.is_some() && self.side.as_ref().is_some_and(|s| !s.is_closed())
    }
    pub(crate) fn locked_confirmation(&self) -> bool {
        self.guard.keyboard
            && (self.job.as_ref().is_some_and(|j| j.paused)
                || self.awaiting_choice()
                || self.guard.reviewing())
    }
    fn status(&self) -> &'static str {
        match self.job.as_ref() {
            None => "idle",
            Some(j) if j.paused => "paused",
            Some(_) => "running",
        }
    }
    fn snapshot(&self) -> Option<(i64, u64)> {
        self.job.as_ref().map(|j| (j.owner.id, j.epoch))
    }
    pub(crate) fn awaiting_choice(&self) -> bool {
        self.pending_question != 0 || !self.tasks.is_empty() || self.context.resumable()
    }
    pub(crate) fn unresolved(&self) -> bool {
        self.context.unresolved() || self.tasks.has_uncertain()
    }
    pub fn matches_job(&self, id: i64, epoch: u64) -> bool {
        self.snapshot() == Some((id, epoch))
    }
    pub(crate) fn record(&mut self, question: &str) -> Turn {
        self.next += 1;
        let turn = Turn {
            id: self.next,
            start: Instant::now(),
        };
        self.history.push(Entry {
            turn: turn.id,
            kind: "unsubmitted".into(),
            question: question.into(),
            answer: String::new(),
        });
        if self.history.len() > 10
            && let Some(i) = self.history.iter().position(|e| {
                e.turn != self.last_desktop
                    && e.turn != self.last_edit
                    && e.turn != self.subject_turn
                    && e.turn != self.pending_question
            })
        {
            self.history.remove(i);
        }
        turn
    }
    pub(crate) fn set_kind(&mut self, turn: Turn, kind: &str) {
        if let Some(entry) = self.history.iter_mut().find(|e| e.turn == turn.id) {
            entry.kind = kind.into();
        }
    }
    pub fn remember(&mut self, t: Turn, v: &Observation) {
        // Caller holds the screen lane. The latest observation can belong
        // to a desktop job older than an intervening read-only question.
        self.subject_turn = t.id;
        self.last_observed = Some(Instant::now());
        if let Some(job) = self.job.as_mut().filter(|job| job.owner.id == t.id) {
            let matched = v.restriction().is_none()
                && job
                    .plan
                    .recheck_target
                    .as_ref()
                    .is_none_or(|target| target.current(v));
            if matched {
                job.plan.recheck_target = None;
                self.task_window = TaskWindow::from_view(v);
                job.plan.record_view(v);
                self.context.observations.clone_from(&job.plan.observations);
                self.context.task_window_title = clip(&v.title, 180);
                self.context.next_step = "review_fresh_view";
                if let Some(input) = &mut self.context.last_input {
                    input.observed_after = true;
                    if let Some(latest) = self.context.recent_inputs.last_mut() {
                        latest.observed_after = true;
                    }
                }
            } else {
                // The wrong foreground is evidence, never the new subject.
                self.context.next_step = "reacquire_target";
            }
        }
        self.foreground = v.foreground.clone();
        self.context.last_foreground_title = clip(&v.title, 180);
        self.context.last_window_state = clip(&v.state, 32);
    }
    pub fn remember_input(&mut self, t: Turn, input: Attempt) {
        if self.last_desktop == t.id && !self.stopped {
            if input.result.starts_with("verified") {
                self.context.inputs_delivered += 1;
                if input.kind == "invoke"
                    && input.target.starts_with("Focus · ")
                    && let Some(target) = self
                        .job
                        .as_mut()
                        .and_then(|j| j.plan.recheck_target.as_mut())
                {
                    target.restoring = true;
                }
            }
            if self.context.outcome != "cancelled" {
                self.context.next_step = "verify_on_new_view";
            }
            self.context.recent_inputs.push(input.clone());
            if self.context.recent_inputs.len() > 8 {
                self.context.recent_inputs.remove(0);
            }
            self.context.last_input = Some(input);
        }
    }
    pub(crate) fn note_plan(&mut self) {
        if let Some(job) = &self.job {
            self.context.task_id.get_or_insert(job.owner.id);
            self.context.goals.clone_from(&job.plan.goals);
            self.context.steps.clone_from(&job.plan.steps);
            self.context.transition.clone_from(&job.plan.transition);
            self.context
                .constraint_changes
                .clone_from(&job.plan.constraint_changes);
            self.context
                .original_request
                .clone_from(&job.plan.original_request);
            self.context.possible_target.clone_from(&job.plan.focus);
            self.context.constraints.clone_from(&job.plan.constraints);
            self.context.feedback = job.plan.feedback;
            self.context.required_window.clone_from(&job.plan.window);
            self.context
                .inspect_after
                .clone_from(&job.plan.inspect_after);
            self.context.review = job.plan.review || self.guard.mode == crate::guard::Mode::Review;
            self.context.preview = job.plan.preview || self.guard.mode == crate::guard::Mode::Read;
            self.context.next_step = "observe";
            self.context.outcome = "active";
        }
    }
    fn plan(&self, u: Utterance, r: Resolution, exception: Option<&str>) -> Checked<Plan> {
        let changed_feedback = crate::context::feedback_change(&u.current, &r);
        let current = &u.current;
        let changes = &r.constraint_changes;
        if !changes.is_empty()
            && (changes.len() > 3
                || changes
                    .iter()
                    .any(|c| !c.checked(current, &self.context.constraints)))
        {
            return Err("没有修改原来的限制。请具体说明希望更改哪一项要求。");
        }
        let bound = if r.window.is_empty() || mentions(&u.current, &r.focus) {
            String::new()
        } else {
            self.foreground.clone()
        };
        // A negative qualifier is narrow only in the strict, disjoint target
        // grammar. Desktop::step still requires a fresh positive UIA match
        // and a separate user review. Read-only modes always take precedence.
        let exclusion = crate::ground::has_exclusion(&u.current);
        let mut plan = Plan {
            relocate: r.relocate,
            continuity: if spoken_control(&u.current) == Some("resume") {
                Continuity::Resume
            } else {
                r.continuity.unwrap_or_default()
            },
            inspect_after: if !r.window.is_empty()
                && valid(&r.inspect_after, 128)
                && u.current.contains(&r.inspect_after)
            {
                r.inspect_after
            } else {
                String::new()
            },
            review: r.review || exclusion || crate::guard::wants_review(&u.current),
            preview: r.preview || (!exclusion && crate::guard::wants_preview(&u.current)),
            goals: vec![u.current.clone()],
            steps: r.steps,
            feedback: r.feedback,
            constraints: r.constraints,
            focus: r.focus,
            window: r.window,
            bound,
            ..Plan::default()
        };
        // A presentation directive inside an ordered request is not an
        // additional operation. Preserve the literal final answer clause.
        if changed_feedback {
            plan.steps.retain(|step| {
                !r.feedback_change.contains(step.as_str())
                    || !crate::context::feedback_phrase(step)
                    || crate::workflow::requires_answer(step)
            });
        }
        if !changes.is_empty() && plan.continuity == Continuity::New {
            plan.continuity = Continuity::Whole;
        }
        if plan.continuity != Continuity::New {
            let old = &self.context;
            plan.original_request = if old.original_request.is_empty() {
                old.goals.first().cloned().unwrap_or_default()
            } else {
                old.original_request.clone()
            };
            for limit in &old.constraints {
                if !plan.constraints.contains(limit) {
                    plan.constraints.push(limit.clone());
                }
            }
            plan.constraint_changes.clone_from(&old.constraint_changes);
            for change in changes {
                change.apply(&mut plan);
            }
            if plan.constraints.len() > 24 || plan.constraint_changes.len() > 12 {
                return Err("这份任务的限制较多，请整理成完整要求再继续。");
            }
            plan.observations.clone_from(&old.observations);
            if !changed_feedback {
                plan.feedback = plan.feedback.max(old.feedback);
            }
            plan.review |= old.review;
            plan.preview |= old.preview;
            if plan.focus.is_empty() {
                plan.focus.clone_from(&old.possible_target);
            }
            plan.recheck_target = self.task_window.clone();
            if plan.continuity == Continuity::Resume {
                // The same app/title must still be unique on the new view.
                if old.outcome == "needs_user"
                    && valid(&r.confirmed_return, 80)
                    && r.confirmed_return.chars().count() >= 3
                    && plan.goals[0].contains(&r.confirmed_return)
                    && spoken_control(&plan.goals[0]).is_none()
                    && let Some(target) = plan.recheck_target.as_mut()
                {
                    target.restoring = true;
                }
                // Only a deliberately resumed, incomplete task may bring its
                // outstanding goals back. Repeated handoffs must not append
                // an endless sequence of bare resume commands.
                if old.resumable() {
                    // The executor keeps a queue of outstanding steps. The
                    // answer chooses a target, it never requeues old inputs.
                    if self.limits.conflicts_with_goals(&old.goals) {
                        return Err("待办与当前会话限制冲突，请先核对目标和限制。");
                    }
                    plan.steps.clone_from(&old.steps);
                    plan.transition.clone_from(&old.transition);
                    if plan.transition.is_some() {
                        plan.recheck_target = None;
                    }
                    if plan.window.is_empty() {
                        plan.window.clone_from(&old.required_window);
                    }
                    if plan.inspect_after.is_empty() && plan.window == old.required_window {
                        plan.inspect_after.clone_from(&old.inspect_after);
                    }
                    plan.answered_choice = old.outcome == "needs_user"
                        && spoken_control(&plan.goals[0]) != Some("resume");
                    let mut goals = old.goals.clone();
                    if spoken_control(&plan.goals[0]) != Some("resume") {
                        // Never drop the newest correction on a long task.
                        if goals.len() >= 10 {
                            goals.remove(1);
                        }
                        goals.extend(plan.goals);
                    }
                    plan.goals = goals;
                }
            }
        }
        for limit in &self.limits.clauses {
            if exception != Some(limit.as_str()) && !plan.constraints.contains(limit) {
                plan.constraints.push(limit.clone());
            }
        }
        if plan.constraints.len() > 24 {
            return Err("任务和会话限制较多，请先整理要求。");
        }
        Ok(plan)
    }
    fn restore(&mut self, p: crate::context::Checkpoint) {
        self.context = p.context;
        self.task_window = p.window;
        self.last_observed = p.observed;
    }
    fn reset_task(&mut self) {
        self.context = DesktopContext::default();
        self.task_window = None;
        self.last_observed = None;
    }
}

pub(crate) fn stale(rx: &watch::Receiver<()>) -> bool {
    !matches!(rx.has_changed(), Ok(false))
}
pub(crate) fn task_id() -> String {
    Uuid::new_v4().simple().to_string()
}

impl Engine {
    pub fn new(config: Config, desktop: Arc<dyn Desktop>, emit: Sink) -> Self {
        Self::new_with_language(config, desktop, emit, false)
    }
    /// Selects the language of built-in messages. Model output and user text pass through unchanged.
    pub fn new_with_language(
        config: Config,
        desktop: Arc<dyn Desktop>,
        emit: Sink,
        english: bool,
    ) -> Self {
        let runtime = Builder::new_multi_thread()
            .worker_threads(1)
            .thread_name("awesome-engine")
            .max_blocking_threads(4)
            .enable_all()
            .build()
            .ok();
        let shared = Arc::new(Core {
            lang: if english {
                Language::English
            } else {
                Language::Chinese
            },
            model: Model::new(config),
            desktop,
            emit,
            state: Mutex::new(State::default()),
            screen: Lane::new(()),
            workers: Lane::new(()),
        });
        Self { runtime, shared }
    }

    /// Accept only explicit input and final transcripts. A new utterance can
    /// cancel the previous answer stream without cancelling the desktop job.
    pub fn submit(&self, text: &str) -> Result<(), String> {
        self.submit_from(text, false)
    }
    pub fn submit_from(&self, text: &str, voice: bool) -> Result<(), String> {
        self.submit_from_inner(text, voice)
            .map_err(|e| self.shared.lang.error(&e))
    }
    fn submit_from_inner(&self, text: &str, voice: bool) -> Result<(), String> {
        let text = text.trim();
        if !valid(text, 512) || text.starts_with('/') {
            return Err("请用简短的文字描述你的问题或任务。".into());
        }
        let Some(rt) = &self.runtime else {
            return Err("本机执行引擎不可用。".into());
        };
        let c = &self.shared;
        let mut s = c.state.lock().unwrap();
        if s.stopped {
            return Err(STOPPED.into());
        }
        // Reject late transcripts even if their host calls reached this
        // session out of order after standby. Wake is a separate command.
        if s.standby {
            return Err(STANDBY.into());
        }
        let key = &c.model.config.api_key;
        if key.len() > 7 && text.contains(key) {
            return Err("请勿在对话中输入 API Key。".into());
        }
        if c.before_submit(&mut s, text, voice)? {
            return Ok(());
        }
        s.side = None;
        s.routing = None;
        let turn = s.record(text);
        (c.emit)(Event::new("user", turn.id, "", text));
        let isolated = s.guard.mode == crate::guard::Mode::Chat;
        if let Some(action) = spoken_control(text)
            && !isolated
            && !(action == "resume"
                && s.job.is_none()
                && (!s.tasks.is_empty() || s.context.resumable()))
        {
            s.set_kind(turn, "control");
            let result = c.control_locked(&mut s, action).map(|_| {
                c.lang
                    .text(match action {
                        "pause" => "操作已暂停。",
                        "resume" => "继续操作。",
                        _ => "操作已停止。",
                    })
                    .to_owned()
            });
            c.finish(&mut s, turn, result);
            return Ok(());
        }
        let (tx, rx) = watch::channel(());
        s.side = Some(tx);
        // No router, inventory, pending tasks, native reads or pre-switch
        // answers in this mode. The model cannot promote itself to an action.
        if isolated {
            let recent = s
                .history
                .iter()
                .filter(|e| e.turn > s.guard.chat_since && e.kind == "isolated")
                .cloned()
                .collect();
            let u = Utterance {
                current: text.into(),
                task_state: "no_screen",
                recent,
                desktop_context: None,
            };
            s.set_kind(turn, "isolated");
            (c.emit)(Event::new("intent", turn.id, "chat", ""));
            rt.spawn(c.clone().answer(turn, u, false, false, rx));
            return Ok(());
        }
        let u = Utterance {
            current: text.into(),
            task_state: s.status(),
            recent: c.recent(&s, turn, false),
            desktop_context: c.desktop_context(&s, false),
        };
        if let Some(scope) = crate::inventory::scope(&u.current) {
            s.set_kind(turn, "inventory");
            (c.emit)(Event::new("intent", turn.id, "inventory", ""));
            rt.spawn(c.clone().list_local(turn, scope, rx));
        } else if crate::questions::direct_chat(&u) {
            s.set_kind(turn, "chat");
            (c.emit)(Event::new("intent", turn.id, "chat", ""));
            rt.spawn(c.clone().answer(turn, u, false, false, rx));
        } else {
            s.routing = Some(turn.id);
            rt.spawn(c.clone().route(
                turn,
                u,
                s.snapshot(),
                rx,
                voice,
                voice && s.locked_confirmation(),
            ));
        }
        Ok(())
    }
    /// Standby gates future submissions, invalidates unresolved intent and
    /// pauses the desktop job under the same lock. Wake reopens conversation
    /// only. It never resumes a paused job or replays a pending utterance.
    pub fn control(&self, action: &str) -> Result<(), String> {
        self.control_inner(action)
            .map_err(|e| self.shared.lang.error(&e))
    }
    fn control_inner(&self, action: &str) -> Result<(), String> {
        if action == "park" {
            let mut s = self.shared.state.lock().unwrap();
            return self.shared.park(&mut s).map_err(Into::into);
        }
        if let Some(value) = action.strip_prefix("resume_pending:") {
            let rt = self.runtime.as_ref().ok_or(STOPPED)?;
            let c = &self.shared;
            let mut s = c.state.lock().unwrap();
            if s.stopped
                || s.guard.mode == crate::guard::Mode::Chat
                || s.standby
                || s.guard.blocked.is_some()
                || s.job.is_some()
                || s.resolving()
                || s.guard.reviewing()
            {
                return Err("当前无法恢复，请先核对会话和任务状态。".into());
            }
            let (id, p) = value
                .parse::<i64>()
                .ok()
                .and_then(|owner| s.tasks.pending_id(owner))
                .and_then(|id| s.tasks.get(id).map(|p| (id, p.clone())))
                .ok_or("这项待办已变化，请核对最新状态。")?;
            // Selection cannot answer a question, grant a requested permission
            // or lift any restriction imposed by an earlier mode.
            s.side = None;
            s.tasks.selected = Some(id);
            s.restore(p.clone());
            if s.context.outcome == "needs_user" {
                s.pending_question = p.owner;
                c.pending(&s, p.owner);
                (c.emit)(Event::new(
                    "notice",
                    0,
                    "choice",
                    &localized!(
                        c.lang,
                        "已选中待办 #{id}，请补充要求。{}",
                        "Selected pending task #{id}. Please provide more details. {}",
                        clip(&s.context.last_report, 144)
                    ),
                ));
                return Ok(());
            }
            let plan = s.plan(
                Utterance {
                    current: "继续".into(),
                    task_state: s.status(),
                    recent: vec![],
                    desktop_context: None,
                },
                Resolution::default(),
                None,
            )?;
            let msg = localized!(c.lang, "继续待办 #{id}", "Resume pending task #{id}");
            let t = s.record(&msg);
            (c.emit)(Event::new("user", t.id, "", &msg));
            (c.emit)(Event::new("intent", t.id, "act", ""));
            c.begin(&mut s, t, plan);
            rt.spawn(c.clone().work(t));
            return Ok(());
        }
        if let Some(value) = action.strip_prefix("cancel_pending:") {
            let mut s = self.shared.state.lock().unwrap();
            let id = value
                .parse::<i64>()
                .ok()
                .and_then(|owner| s.tasks.pending_id(owner))
                .ok_or("这项待办已变化，请核对最新状态。")?;
            self.shared.cancel_pending(&mut s, id);
            return Ok(());
        }
        if let Some(result) = self.guard_control(action) {
            return result;
        }
        if !matches!(action, "pause" | "resume" | "stop" | "standby" | "wake") {
            return Err(INVALID.into());
        }
        let c = &self.shared;
        let mut s = c.state.lock().unwrap();
        if action != "wake" {
            s.side = None;
        }
        c.control_locked(&mut s, action).map_err(String::from)
    }
    pub fn close(&self) {
        let mut s = self.shared.state.lock().unwrap();
        if !s.stopped {
            *s = State {
                stopped: true,
                ..State::default()
            };
            (self.shared.emit)(Event::new("state", 0, "stopped", ""));
        }
    }
}

impl Drop for Engine {
    fn drop(&mut self) {
        self.close();
        // May be dropped by an async host or while native IPC is draining.
        if let Some(rt) = self.runtime.take() {
            rt.shutdown_background();
        }
    }
}

impl Core {
    fn begin(&self, s: &mut State, t: Turn, plan: Plan) {
        let previous = self.desktop_context(s, true).map(|mut snapshot| {
            // Other tasks are routing hints, never execution context.
            snapshot.pending_tasks.clear();
            if plan.continuity == Continuity::New {
                // Keep observations, subjects and earlier receipts for
                // references. Only the current plan carries active limits.
                snapshot.constraints.clear();
                snapshot.steps.clear();
                snapshot.session_limits.clear();
            }
            snapshot
        });
        if plan.continuity == Continuity::New {
            s.reset_task();
            s.tasks.selected = None;
        } else if let Some(id) = s.context.task_id
            && let Some(p) = s.tasks.take(id)
        {
            self.pending(s, p.owner);
        }
        s.pending_question = 0;
        s.set_kind(t, "desktop");
        s.last_desktop = t.id;
        s.last_edit = 0;
        s.job = Some(Job {
            owner: t,
            deadline: Instant::now() + Duration::from_secs(180),
            epoch: 0,
            paused: false,
            paused_at: None,
            plan,
            previous,
            wake: watch::channel(()).0,
        });
        s.note_plan();
        self.announce(s);
    }
    fn park(&self, s: &mut State) -> Checked<()> {
        if s.stopped
            || s.standby
            || s.guard.blocked.is_some()
            || s.resolving()
            || s.guard.reviewing()
        {
            return Err("请先核对会话和任务状态。");
        }
        let job = s
            .job
            .as_ref()
            .filter(|job| job.paused)
            .ok_or("请先暂停当前操作。")?;
        if s.tasks.full() {
            return Err("已有 8 项待办，请先处理一项。");
        }
        // The screen lane spans dispatch and receipt capture. Do not detach
        // the owner until a late write has been accounted for.
        let _screen = self
            .screen
            .try_lock()
            .map_err(|_| "正在等上一步结束，请稍后再保存待办。")?;
        let t = job.owner;
        s.job = None;
        s.pending_question = 0;
        self.finish_detail(
            s,
            t,
            Ok(localized!(
                self.lang,
                "已暂停并留作待办。{}。继续时会重新核对画面。",
                "Task paused and saved for later. {}. I’ll recheck the screen before resuming.",
                s.context.progress(self.lang)
            )),
            Completion::Parked,
            false,
        );
        self.announce(s);
        Ok(())
    }
    pub fn control_locked(&self, s: &mut State, action: &str) -> Checked<()> {
        if s.stopped {
            return Err(STOPPED);
        }
        if action == "resume" && s.guard.reviewing() {
            return Err("请在本机界面确认当前这一步。");
        }
        match action {
            "wake" => {
                s.standby = false;
                return Ok(());
            }
            "standby" => {
                s.standby = true;
                s.pending_question = 0;
                s.side = None;
                for item in &mut s.history {
                    if item.kind == "unsubmitted" {
                        item.kind = "cancelled".into();
                    }
                }
                if s.job.is_none() {
                    return Ok(());
                }
            }
            "resume" if s.standby => return Err(STANDBY),
            _ => (),
        }
        let Some(job) = &mut s.job else {
            if s.guard.mode == crate::guard::Mode::Chat && action == "stop" {
                return Ok(());
            }
            if action == "stop" && !s.tasks.is_empty() {
                let id = s
                    .tasks
                    .single_or_selected()
                    .ok_or("有多项待办，请说明要取消的任务编号。")?;
                self.cancel_pending(s, id);
                return Ok(());
            }
            return Err(IDLE);
        };
        match action {
            "stop" => {
                let turn = job.owner;
                s.job = None;
                s.tasks.record_stop(turn.id, &s.context, self.lang);
                self.finish(s, turn, Ok(self.lang.text("已停止发送后续操作。").into()));
                s.pending_question = 0;
                s.context.outcome = "cancelled";
                s.context.next_step = "none";
            }
            "standby" | "pause" | "resume" => {
                let pause = action != "resume";
                if job.paused == pause {
                    return Ok(());
                }
                if !pause && s.limits.conflicts_with_goals(&job.plan.goals) {
                    return Err("当前任务与会话限制冲突。请先核对目标和限制。");
                }
                job.set_paused(pause);
                if !pause {
                    job.plan.recheck_target = s.task_window.clone();
                }
            }
            _ => return Err(INVALID),
        }
        self.announce(s);
        Ok(())
    }
    fn cancel_pending(&self, s: &mut State, id: i64) {
        if let Some(p) = s.tasks.take(id) {
            s.tasks.record_stop(p.owner, &p.context, self.lang);
            if s.job.is_none() {
                // Invalidate a stale router that might now elect the sole
                // remaining task after an unrelated task has been cancelled.
                s.side = None;
            }
            if s.context.task_id == Some(id) {
                s.context.outcome = "cancelled";
                s.context.next_step = "none";
                s.context.last_report = self.lang.text("这份任务已取消，未继续操作。").into();
                s.context.observations.clear();
                s.task_window = None;
                s.pending_question = 0;
            }
            self.pending(s, p.owner);
            self.announce(s);
        }
    }
    fn pending(&self, s: &State, owner: i64) {
        let event = if let Some(p) = s.tasks.current() {
            let c = &p.context;
            let id = c.task_id.unwrap_or(p.owner);
            let text = localized!(
                self.lang,
                "待办 #{id}　{}",
                "Pending task #{id} · {}",
                clip(&c.last_report, 200)
            );
            Event::new("pending", p.owner, c.outcome, &text)
        } else {
            Event::new("pending", owner, "", "")
        };
        (self.emit)(event);
        (self.emit)(Event::new(
            "tasks",
            0,
            "snapshot",
            &s.tasks.snapshot(self.lang),
        ));
    }
    fn feedback(&self, owner: Turn, feedback: Feedback) {
        let stage = match feedback {
            Feedback::StepByStep => "step_by_step",
            Feedback::Report => "report",
            Feedback::ActionOnly | Feedback::Auto => "action_only",
        };
        (self.emit)(Event::new("feedback", owner.id, stage, ""));
    }
    pub fn announce(&self, s: &State) {
        let turn = s.job.as_ref().map_or(0, |j| j.owner.id);
        (self.emit)(Event::new("state", turn, s.status(), ""));
    }
    pub fn finish(&self, s: &mut State, t: Turn, result: Checked<String>) {
        self.finish_detail(s, t, result, Completion::Reported, false);
    }
    pub fn finish_detail(
        &self,
        s: &mut State,
        t: Turn,
        result: Checked<String>,
        completion: Completion,
        quiet: bool,
    ) {
        if s.stopped {
            return;
        }
        if t.id == s.last_desktop {
            // A planner reply may itself report a blocker. Never infer that
            // the user's goal succeeded just because the job stopped.
            (s.context.outcome, s.context.next_step) = match completion {
                Completion::Budget => ("budget", "resume_fresh"),
                Completion::Parked => ("parked", "resume_fresh"),
                Completion::Uncertain => ("uncertain", "await_user"),
                _ if result.is_err() => ("blocked", "await_user"),
                Completion::NeedsUser => ("needs_user", "await_user"),
                Completion::Partial => ("partial", "await_user"),
                Completion::Blocked => ("blocked", "await_user"),
                Completion::VisibleSuccess => ("visible_success", "none"),
                _ => ("reported", "none"),
            };
        }
        let (kind, text) = match result {
            Ok(text) => ("answer", text),
            Err(e) => ("error", self.lang.error(e)),
        };
        if t.id == s.last_desktop {
            s.context.last_report = clip(&text, 500);
            if !s.context.resumable() {
                s.context.steps.clear();
                s.context.transition = None;
            }
        }
        if let Some(entry) = s.history.iter_mut().find(|e| e.turn == t.id) {
            entry.answer = clip(&text, 500);
        }
        (self.emit)(Event::new("timing", t.id, "turn", "").elapsed(t.start));
        let mut answer = Event::new(kind, t.id, "", &text);
        answer.quiet = quiet && kind == "answer";
        (self.emit)(answer);
        if t.id == s.last_desktop && s.job.is_none() {
            if s.context.resumable() {
                s.tasks.push(crate::context::Checkpoint {
                    owner: t.id,
                    context: s.context.clone(),
                    window: s.task_window.clone(),
                    observed: s.last_observed,
                });
            }
            self.pending(s, t.id);
        }
    }

    fn desktop_context(&self, s: &State, visual: bool) -> Option<DesktopContext> {
        if s.last_desktop == 0 && s.subject_turn == 0 && s.limits.clauses.is_empty() {
            return None;
        }
        if !visual && self.model.config.model != self.model.config.vision_model {
            // The chat model sees user goals and the host's task outcome
            // only. Never forward desktop labels or a vision-model proposal.
            return (!s.context.goals.is_empty() || !s.limits.clauses.is_empty()).then(|| {
                DesktopContext {
                    session_limits: s.limits.clauses.clone(),
                    steps: s.context.steps.clone(),
                    task_id: s.context.task_id,
                    pending_tasks: s.tasks.cards(),
                    goals: s.context.goals.clone(),
                    original_request: s.context.original_request.clone(),
                    constraints: s.context.constraints.clone(),
                    feedback: s.context.feedback,
                    outcome: s.context.outcome,
                    next_step: s.context.next_step,
                    ..DesktopContext::default()
                }
            });
        }
        let mut snapshot = s.context.clone();
        snapshot.session_limits.clone_from(&s.limits.clauses);
        snapshot.pending_tasks = s.tasks.cards();
        snapshot.observation_age_ms = s.last_observed.map(|at| at.elapsed().as_millis() as u64);
        if snapshot.outcome.is_empty() {
            snapshot.outcome = "observed";
            snapshot.next_step = "none";
        }
        if s.job.as_ref().is_some_and(|j| j.paused) {
            snapshot.next_step = "await_resume";
        }
        Some(snapshot)
    }

    /// Preserve utterances and public answers only. Separate vision and chat
    /// models may share the user's words, not each other's output.
    pub fn recent(&self, s: &State, skip: Turn, visual: bool) -> Vec<Entry> {
        let split = self.model.config.model != self.model.config.vision_model;
        s.history
            .iter()
            .filter(|e| e.turn != skip.id && e.kind != "isolated")
            .cloned()
            .map(|mut e| {
                // Inventories can contain background/minimized titles. Keep
                // that answer local even when both models are the same.
                if e.kind == "inventory"
                    || split && matches!(e.kind.as_str(), "desktop" | "inspect" | "mark") != visual
                {
                    e.answer.clear();
                }
                e
            })
            .collect()
    }

    pub async fn request(
        &self,
        t: Turn,
        call: Call<'_>,
        rx: &watch::Receiver<()>,
        deadline: Option<Instant>,
    ) -> Checked<String> {
        self.model
            .complete(t.id, call, rx.clone(), deadline, |event| {
                let s = self.state.lock().unwrap();
                if !s.stopped && (event.kind != "delta" || !stale(rx)) {
                    (self.emit)(event)
                }
            })
            .await
    }
    async fn route(
        self: Arc<Self>,
        t: Turn,
        mut u: Utterance,
        previous: Option<(i64, u64)>,
        rx: watch::Receiver<()>,
        voice: bool,
        restricted_voice: bool,
    ) {
        let call = Call {
            stage: "intent",
            system: prompts::INTENT,
            input: serde_json::json!(u),
            image: "",
            // Leave room for a bounded set of literal step and limit quotes.
            max_tokens: if u.current.chars().count() > 96 {
                1024
            } else {
                320
            },
        };
        // A single explicitly parked job has already been classified. A
        // bare resume never answers a pending question or grants approval.
        let resume_parked = previous.is_none() && spoken_control(&u.current) == Some("resume") && {
            let s = self.state.lock().unwrap();
            s.tasks
                .single_or_selected()
                .and_then(|id| s.tasks.get(id))
                .is_some_and(|p| p.context.outcome == "parked" && !p.context.unresolved())
        };
        let result = if resume_parked {
            Ok(Resolution {
                intent: "act".into(),
                continuity: Some(Continuity::Resume),
                ..Default::default()
            })
        } else {
            self.request(t, call, &rx, None).await.and_then(|text| {
                match resolve_for(&text, &u, self.lang) {
                    // Never strip an unverified window binding in order to write.
                    Err(UNCLEAR) => Ok(Resolution {
                        intent: "inspect".into(),
                        relocate: true,
                        ..Default::default()
                    }),
                    other => other,
                }
            })
        };
        let mut s = self.state.lock().unwrap();
        if stale(&rx) || s.stopped {
            return;
        }
        s.routing = None;
        let mut r = match result {
            Ok(r) => r,
            Err(err) => return self.finish(&mut s, t, Err(err)),
        };
        // An explicit new pair of named positive and excluded targets
        // describes a scoped action. Never grant an earlier task authority.
        if previous.is_none()
            && r.intent == "act"
            && r.window.is_empty()
            && r.task_id.is_none()
            && !r.conflict
            && crate::ground::has_exclusion(&u.current)
            && matches!(r.continuity, None | Some(Continuity::New))
        {
            r.review = true;
            r.preview = false;
        }
        // A side question may still be answered while an approval is pending.
        // Neither classification nor a concurrent checkbox change grants control.
        if (restricted_voice || voice && s.locked_confirmation())
            && !matches!(
                r.intent.as_str(),
                "activity" | "chat" | "inspect" | "cancel" | "pause" | "clarify"
            )
        {
            return self.finish(&mut s, t, Err(crate::guard::KEYBOARD));
        }
        let mut exception = None;
        if !matches!(r.intent.as_str(), "pause" | "cancel" | "standby" | "quiet") {
            let before = s.limits.clauses.len();
            if let Err(reason) = s.limits.remember(&u.current, &r) {
                if s.job.is_some() {
                    let _ = self.control_locked(&mut s, "pause");
                }
                return self.finish(&mut s, t, Err(reason));
            }
            if before != s.limits.clauses.len() && s.job.is_some() {
                // An active decision was made without the new prohibition.
                // Revoke that decision and bind any later resume to the new limits.
                let added = s.limits.clauses[before..].to_vec();
                if let Some(job) = &mut s.job {
                    for limit in added {
                        if !job.plan.constraints.contains(&limit) {
                            job.plan.constraints.push(limit);
                        }
                    }
                    job.invalidate();
                }
                s.note_plan();
                let _ = self.control_locked(&mut s, "pause");
            }
            if matches!(r.intent.as_str(), "act" | "append" | "replace")
                || (r.intent == "clarify" && !r.conflicts_with.is_empty())
            {
                match s.limits.authorize(&u.current, &r, t.id, self.lang) {
                    Ok(limit) => exception = limit,
                    Err(question) => {
                        if s.job.is_some() {
                            let _ = self.control_locked(&mut s, "pause");
                        }
                        s.set_kind(t, "clarify");
                        s.pending_question = t.id;
                        (self.emit)(Event::new("intent", t.id, "clarify", ""));
                        return self.finish(&mut s, t, Ok(question));
                    }
                }
            }
        }
        if matches!(r.intent.as_str(), "mark" | "clear_marks") && t.id <= s.guard.cleared_at {
            return self.finish(&mut s, t, Ok(self.lang.text("已取消这次标注。").into()));
        }
        (self.emit)(Event::new("intent", t.id, &r.intent, ""));
        s.set_kind(t, &r.intent);
        match r.intent.as_str() {
            "activity" => {
                // Render from input receipts only. This cannot advance or
                // verify the desktop job, even when a question interrupts it.
                let reply = s.context.activity(self.lang);
                self.finish(&mut s, t, Ok(reply));
            }
            "mark" | "clear_marks" => {
                let clear = r.intent == "clear_marks";
                u.recent = self.recent(&s, t, true);
                u.desktop_context = self.desktop_context(&s, true);
                tokio::spawn(self.clone().mark(t, u, rx, clear));
            }
            "chat" | "inspect" => {
                let visual = r.intent == "inspect";
                // An explicit narration request changes presentation only;
                // the active decision and its one-use input remain valid.
                let explicit = crate::context::feedback_change(&u.current, &r);
                if (r.feedback == Feedback::StepByStep || explicit)
                    && let Some(job) = s.job.as_mut()
                {
                    job.plan.feedback = r.feedback;
                    let owner = job.owner;
                    s.context.feedback = r.feedback;
                    self.feedback(owner, r.feedback);
                    if explicit
                        && !visual
                        && u.current.trim_matches([' ', '。', '！', '!', '.'])
                            == r.feedback_change.trim_matches([' ', '。', '！', '!', '.'])
                        && !u.current.contains(['?', '？'])
                    {
                        self.finish_detail(
                            &mut s,
                            t,
                            Ok(self.lang.text("已调整当前任务的反馈方式。").into()),
                            Completion::Reported,
                            true,
                        );
                        return;
                    }
                }
                u.task_state = s.status();
                u.recent = self.recent(&s, t, visual);
                u.desktop_context = self.desktop_context(&s, visual);
                tokio::spawn(self.clone().answer(t, u, visual, r.relocate, rx));
            }
            "clarify" => {
                if s.job.is_some() && (r.conflict || crate::context::amendment(&u.current)) {
                    let _ = self.control_locked(&mut s, "pause");
                }
                s.pending_question = t.id;
                let question = if !r.question.is_empty() {
                    r.question
                } else if s.job.is_some() {
                    self.lang
                        .text("你想补充当前任务，还是改成新的目标？")
                        .into()
                } else {
                    self.lang.text("请再说一下要操作的目标名称或位置。").into()
                };
                self.finish(&mut s, t, Ok(question));
            }
            "quiet" | "standby" | "pause" => {
                if r.intent != "quiet" {
                    let _ = self.control_locked(&mut s, &r.intent);
                }
                if r.intent != "pause" {
                    (self.emit)(Event::new("session", t.id, &r.intent, ""));
                }
                let msg = match r.intent.as_str() {
                    "quiet" => "已停止播报。",
                    "standby" => "对话已暂停。",
                    "pause" if s.job.is_none() => IDLE,
                    _ => "操作已暂停。",
                };
                self.finish(&mut s, t, Ok(self.lang.text(msg).into()));
            }
            "cancel" => {
                if s.job.is_some() {
                    let _ = self.control_locked(&mut s, "pause");
                    return self.finish(
                        &mut s,
                        t,
                        Ok(self
                            .lang
                            .text("已暂停。要取消当前操作，请说“取消任务”。")
                            .into()),
                    );
                }
                let result = match s.tasks.pick(&u.current, &r, self.lang) {
                    Ok(Some((id, _))) => {
                        self.cancel_pending(&mut s, id);
                        localized!(
                            self.lang,
                            "已取消待办 #{id}。",
                            "Canceled pending task #{id}."
                        )
                    }
                    Ok(None) => self.lang.text(IDLE).to_owned(),
                    Err(question) => {
                        s.tasks.selected = None;
                        self.pending(&s, t.id);
                        question
                    }
                };
                self.finish(&mut s, t, Ok(result));
            }
            "act" => {
                if previous.is_some() || s.job.is_some() {
                    return self.finish(&mut s, t, Err(CHANGED));
                }
                // A positional answer can continue only an existing, uniquely
                // identified question. It never authorizes an action on its own.
                let choice = r.window.is_empty()
                    && crate::context::position_choice(&u.current)
                    && s.tasks
                        .single_or_selected()
                        .and_then(|id| s.tasks.get(id))
                        .is_some_and(|p| {
                            p.context.outcome == "needs_user"
                                && p.window.is_some()
                                && !p.context.unresolved()
                        });
                let resume = choice
                    || spoken_control(&u.current) == Some("resume")
                    || r.continuity == Some(Continuity::Resume)
                    || r.task_id.is_some();
                if resume {
                    if choice
                        || !matches!(
                            r.continuity,
                            Some(Continuity::Whole | Continuity::Remaining)
                        )
                    {
                        r.continuity = Some(Continuity::Resume);
                    }
                    match s.tasks.pick(&u.current, &r, self.lang) {
                        Err(question) => {
                            s.set_kind(t, "clarify");
                            s.pending_question = t.id;
                            return self.finish(&mut s, t, Ok(question));
                        }
                        Ok(Some((id, true))) => {
                            s.tasks.selected = Some(id);
                            // The prompt we re-display may quote the prior visual
                            // answer. Never forward that to a separate chat model.
                            s.set_kind(t, "desktop");
                            s.pending_question = t.id;
                            let p = s.tasks.current().unwrap().clone();
                            s.restore(p.clone());
                            let text = localized!(
                                self.lang,
                                "已选中待办 #{id}。{}\n请确认要从哪里继续。",
                                "Selected pending task #{id}. {}\nPlease confirm where to resume.",
                                clip(&p.context.last_report, 144)
                            );
                            self.pending(&s, p.owner);
                            return self.finish(&mut s, t, Ok(text));
                        }
                        Ok(Some((id, false))) => {
                            let checkpoint = s.tasks.get(id).unwrap().clone();
                            s.restore(checkpoint);
                        }
                        Ok(None) => (),
                    }
                }
                let plan = match s.plan(u, r, exception.as_deref()) {
                    Ok(p) => p,
                    Err(reason) => return self.finish(&mut s, t, Err(reason)),
                };
                if plan.continuity != Continuity::New
                    && (s.context.goals.is_empty() || s.context.outcome == "cancelled")
                {
                    s.set_kind(t, "clarify");
                    s.pending_question = t.id;
                    return self.finish(
                        &mut s,
                        t,
                        Ok(self
                            .lang
                            .text("要继续哪个目标？请补充原来的要求和仍需遵守的限制。")
                            .into()),
                    );
                }
                self.begin(&mut s, t, plan);
                tokio::spawn(self.clone().work(t));
            }
            "append" | "replace" => {
                if previous.is_none()
                    || s.snapshot() != previous
                    || s.job
                        .as_ref()
                        .is_none_or(|j| !j.paused && Instant::now() >= j.deadline)
                {
                    return self.finish(&mut s, t, Err(CHANGED));
                }
                let append = r.intent == "append";
                let feedback_change = crate::context::feedback_change(&u.current, &r);
                let plan = match s.plan(u, r, None) {
                    Ok(p) => p,
                    Err(reason) => {
                        let _ = self.control_locked(&mut s, "pause");
                        return self.finish(&mut s, t, Err(reason));
                    }
                };
                let previous = self.desktop_context(&s, true).map(|mut snapshot| {
                    // Other tasks are routing hints, never execution context.
                    snapshot.pending_tasks.clear();
                    snapshot
                });
                let continuing = plan.continuity != Continuity::New;
                let no_receipts = s.context.recent_inputs.is_empty();
                let j = s.job.as_mut().unwrap();
                let old_feedback = j.plan.feedback;
                let feedback = if feedback_change {
                    plan.feedback
                } else {
                    old_feedback.max(plan.feedback)
                };
                if append {
                    if j.plan.goals.len() >= 10 {
                        return self.finish(&mut s, t, Err("追加要求过多，请先完成当前操作。"));
                    }
                    // Do not replay already delivered work to reconstruct an
                    // unstructured old plan. Keep its complete goals instead.
                    if !j.plan.window.is_empty() {
                        // Later goals may add more input. A prior read-only
                        // shortcut must not swallow them after a window receipt.
                        j.plan.inspect_after.clear();
                    }
                    if j.plan.steps.is_empty() && (no_receipts || !j.plan.window.is_empty()) {
                        j.plan.steps.clone_from(&j.plan.goals);
                    }
                    if !j.plan.steps.is_empty() {
                        if plan.steps.is_empty() {
                            j.plan.steps.extend(plan.goals.iter().cloned());
                        } else {
                            j.plan.steps.extend(plan.steps);
                        }
                    }
                    j.plan.goals.extend(plan.goals);
                    j.plan.review |= plan.review;
                    j.plan.preview |= plan.preview;
                    if continuing {
                        j.plan.constraints = plan.constraints;
                        j.plan.constraint_changes = plan.constraint_changes;
                    } else {
                        for constraint in plan.constraints {
                            if !j.plan.constraints.contains(&constraint) {
                                j.plan.constraints.push(constraint);
                            }
                        }
                    }
                    if continuing {
                        j.plan.recheck_target = plan.recheck_target;
                    }
                    if !plan.focus.is_empty() && j.plan.window.is_empty() {
                        j.plan.focus = plan.focus;
                    }
                } else {
                    j.previous = previous;
                    j.plan = plan;
                }
                j.plan.feedback = feedback;
                j.invalidate();
                let mut msg = String::from(if append {
                    self.lang.text("已追加要求。")
                } else {
                    self.lang.text("已更新目标。")
                });
                if j.paused {
                    msg.push_str(self.lang.text("任务仍暂停。"));
                }
                // This only acknowledges accepting an edit, never a claim of
                // task success. A paused task always needs a visible reminder.
                let quiet = !j.paused && feedback != Feedback::StepByStep;
                if old_feedback != feedback {
                    self.feedback(j.owner, feedback);
                }
                // Output preferences on an accepted amendment belong to its
                // running job. Side questions never acquire this link.
                (self.emit)(Event::new("feedback", j.owner.id, "linked", "").count(t.id));
                if !append && !continuing {
                    s.reset_task();
                }
                s.pending_question = 0;
                s.last_edit = t.id;
                s.note_plan();
                self.finish_detail(&mut s, t, Ok(msg), Completion::Reported, quiet);
            }
            _ => self.finish(&mut s, t, Err(PROTOCOL)),
        }
    }
    async fn answer(
        self: Arc<Self>,
        t: Turn,
        u: Utterance,
        visual: bool,
        locate: bool,
        rx: watch::Receiver<()>,
    ) {
        let mut call = Call {
            stage: "chat",
            system: if u.task_state == "no_screen" {
                prompts::WITHOUT_DESKTOP
            } else {
                prompts::CHAT
            },
            input: serde_json::json!(u),
            image: "",
            max_tokens: 1024,
        };
        let frame;
        if visual {
            let _lock = self.screen.lock().await;
            if stale(&rx) {
                return;
            }
            let result = self.observe(t, task_id(), false, &rx).await;
            let mut s = self.state.lock().unwrap();
            if stale(&rx) || s.stopped {
                return;
            }
            let v = match result {
                Ok(v) => v,
                Err(err) => return self.finish(&mut s, t, Err(err)),
            };
            s.remember(t, &v);
            call.input["view"] = describe(&v);
            frame = v.image;
            call.image = &frame;
            call.stage = "inspect";
            call.system = if locate {
                prompts::LOCATE
            } else {
                prompts::INSPECT
            };
        }
        let result = self.request(t, call, &rx, None).await;
        let mut s = self.state.lock().unwrap();
        if !stale(&rx) {
            self.finish(&mut s, t, result)
        }
    }
}

// Only full task commands bypass the intent model. In particular a question,
// negation or quote cannot wake a paused desktop job.
pub(crate) fn spoken_control(text: &str) -> Option<&'static str> {
    let words = text.trim_end_matches(['。', '!', '！', '.']).to_lowercase();
    let words = words.strip_prefix("请").unwrap_or(&words).trim();
    match words {
        "暂停" | "暂停任务" | "暂停操作" | "先停一下" | "先停一停" | "暂停一下" | "暂时别动"
        | "pause" | "pause task" => Some("pause"),
        "继续" | "继续操作" | "继续任务" | "恢复任务" | "继续执行" | "继续吧" | "resume"
        | "resume task" => Some("resume"),
        "停止" | "停止任务" | "结束任务" | "取消操作" | "停止操作" | "取消任务" | "stop"
        | "stop task" | "cancel task" => Some("stop"),
        _ => None,
    }
}

#[cfg(test)]
mod pause_tests {
    use super::*;
    #[test]
    fn ten_minutes_away_does_not_consume_budget_or_revalidate_an_old_frame() {
        let start = Instant::now();
        let mut job = Job {
            owner: Turn { id: 5, start },
            deadline: start + Duration::from_secs(180),
            epoch: 0,
            paused: false,
            paused_at: None,
            plan: Plan::default(),
            previous: None,
            wake: watch::channel(()).0,
        };
        let prior = job.wake.subscribe();
        job.set_paused_at(true, start + Duration::from_secs(29));
        let returned = start + Duration::from_secs(629);
        job.set_paused_at(false, returned);
        assert_eq!(
            job.deadline.saturating_duration_since(returned),
            Duration::from_secs(151)
        );
        assert!(stale(&prior));
        assert!(!stale(&job.wake.subscribe()));
    }
}

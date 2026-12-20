// Real engine session and protocol with loopback inference + the normal
// in-memory desktop fixture. No desktop, microphone or API access.
use super::*;

const ACT: &str = r#"{"intent":"act"}"#;
const DONE: &str = r#"{"kind":"finish","text":"已核对。","outcome":"answer"}"#;
fn complete(b: &mut Bench, turn: i64) {
    b.wait("answer", turn);
    b.wait("state", 0);
}

#[test]
fn an_explicit_downgrade_drops_step_updates_and_keeps_the_final_answer() {
    let mut b = Bench::new();
    b.submit("核对第一栏，再核对第二栏，每一步告诉我").answer(
        r#"{"intent":"act","steps":["核对第一栏","核对第二栏"],"feedback":"step_by_step"}"#,
    );
    let _before = b.call("execute");
    b.submit("后面不用每一步都播报，最后只告诉我总数").answer(
        r#"{"intent":"append","feedback":"report","feedback_change":"后面不用每一步都播报"}"#,
    );
    b.wait("answer", 2);
    assert!(b.recorded.last().unwrap().quiet);
    assert!(
        b.recorded
            .iter()
            .any(|e| e.kind == "feedback" && e.stage == "report" && e.turn == 1)
    );
    let next = b.call("execute");
    assert_eq!(next.input["feedback"], "report");
    assert_eq!(
        next.input["goals"][1],
        "后面不用每一步都播报，最后只告诉我总数"
    );
    assert_eq!(
        next.input["steps"],
        json!(["核对第一栏", "核对第二栏", "最后只告诉我总数"])
    );
    next.answer(
        r#"{"kind":"finish","outcome":"needs_user","text":"有两个同名列，你要核对哪一栏？"}"#,
    );
    b.wait("answer", 1);
    assert!(!b.recorded.last().unwrap().quiet);
    b.wait("state", 0);
}

#[test]
fn presentation_alone_never_invalidates_a_review_or_sends_an_input() {
    let mut b = Bench::new();
    b.submit("点一下前进，操作要先问我，每步都讲")
        .answer(r#"{"intent":"act","review":true,"feedback":"step_by_step"}"#);
    b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
    b.wait("review", 1);
    let approve = format!("approve:{}", b.recorded.last().unwrap().stage);
    b.submit("不用逐步讲解了")
        .answer(r#"{"intent":"chat","feedback":"action_only","feedback_change":"不用逐步讲解了"}"#);
    b.wait("answer", 2);
    assert!(b.recorded.last().unwrap().quiet);
    assert!(b.d.0.lock().unwrap().actions.is_empty());
    b.e.control(&approve).unwrap();
    assert!(b.e.control(&approve).is_err());
    let q = b.call("execute");
    assert_eq!(q.input["feedback"], "action_only");
    assert_eq!(q.input["review"], true);
    q.answer(DONE);
    complete(&mut b, 1);
    assert!(!b.recorded.iter().any(|e| e.kind == "progress"));
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
}

#[test]
fn ordinary_progress_question_and_unquoted_override_cannot_cancel_the_goal() {
    let mut b = Bench::new();
    b.submit("看看这批记录，每步都报")
        .answer(r#"{"intent":"act","feedback":"step_by_step"}"#);
    let current = b.call("execute");
    b.submit("进度如何？")
        .answer(r#"{"intent":"chat","feedback":"action_only","feedback_change":"不要再播报"}"#);
    let chat = b.call("chat");
    assert_eq!(chat.input["desktop_context"]["feedback"], "step_by_step");
    chat.answer("正在核对。");
    b.wait("answer", 2);
    current.answer(DONE);
    complete(&mut b, 1);
    assert!(!b.recorded.iter().any(|e| e.kind == "feedback"));
}

#[test]
fn single_pending_position_answer_reuses_remaining_steps_and_reobserves() {
    let mut b = Bench::new();
    b.submit("展开折叠项，再统计剩余条数")
        .answer(r#"{"intent":"act","steps":["展开折叠项","统计剩余条数"]}"#);
    b.call("execute")
        .answer(r#"{"kind":"finish","outcome":"needs_user","text":"展开上面的还是下面的？"}"#);
    complete(&mut b, 1);
    b.submit("下边那个。").answer(ACT);
    let next = b.call("execute");
    assert_eq!(
        next.input["goals"],
        json!(["展开折叠项，再统计剩余条数", "下边那个。"])
    );
    assert_eq!(next.input["continuity"], "resume");
    assert_eq!(next.input["steps"], json!(["展开折叠项", "统计剩余条数"]));
    assert_eq!(b.d.0.lock().unwrap().views.len(), 2);
    next.answer(
        r#"{"kind":"finish","outcome":"needs_user","text":"下面的项目仍不唯一，请说明名称。"}"#,
    );
    complete(&mut b, 2);
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

#[test]
fn one_task_exclusion_cannot_leak_into_new_plan_or_be_promoted_to_session() {
    let mut b = Bench::new();
    b.submit("核对南区的数量，这次别改北区").answer(r#"{"intent":"act","constraints":["这次别改北区"],"session_limits":["这次别改北区","今天都别改北区"]}"#);
    let q = b.call("execute");
    assert_eq!(q.input["constraints"], json!(["这次别改北区"]));
    q.answer(DONE);
    complete(&mut b, 1);
    b.submit("改北区的标题").answer(ACT);
    let q = b.call("execute");
    assert!(q.input.get("constraints").is_none());
    assert!(q.input["previous_task"].get("constraints").is_none());
    assert!(q.input["previous_task"].get("steps").is_none());
    q.answer(DONE);
    complete(&mut b, 2);
}

#[test]
fn persistent_exclusion_stops_direct_conflict_and_requires_specific_one_time_exception() {
    let mut b = Bench::new();
    b.submit("今天都别点北区")
        .answer(r#"{"intent":"chat","session_limits":["今天都别点北区"]}"#);
    b.call("chat").answer("本次会话内保留该限制。");
    b.wait("answer", 1);
    let q = b.submit("点击北区的记录按钮");
    assert_eq!(
        q.input["desktop_context"]["session_limits"],
        json!(["今天都别点北区"])
    );
    q.answer(ACT);
    assert!(b.wait("answer", 2).contains("破例"));
    assert!(b.d.0.lock().unwrap().views.is_empty());
    b.submit("仅这次例外，点击北区的另一个按钮").answer(ACT);
    assert!(b.wait("answer", 3).contains("破例"));
    assert!(b.d.0.lock().unwrap().views.is_empty());
    b.submit("仅这次例外，点击北区的另一个按钮").answer(ACT);
    // Repeating a differently scoped request did not echo the full pending action.
    assert!(b.wait("answer", 4).contains("破例"));
    b.submit("点击北区的记录按钮").answer(ACT);
    assert!(b.wait("answer", 5).contains("破例"));
    b.submit("仅这次例外，点击北区的记录按钮").answer(ACT);
    let q = b.call("execute");
    assert!(q.input.get("constraints").is_none());
    q.answer(DONE);
    complete(&mut b, 6);
    b.submit("点击北区的记录按钮").answer(ACT);
    assert!(b.wait("answer", 7).contains("破例"));
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

#[test]
fn a_quoted_or_hypothetical_restriction_is_not_a_session_command() {
    let mut b = Bench::with_vision("visual");
    b.submit("今天都别点北区是之前说过的话吗？")
        .answer(r#"{"intent":"chat","session_limits":["今天都别点北区"]}"#);
    b.call("chat").answer("这个问题是在讨论操作范围。");
    b.wait("answer", 1);
    b.submit("他说“今天都别点北区”。")
        .answer(r#"{"intent":"chat","session_limits":["今天都别点北区"]}"#);
    b.call("chat").answer("这只是转述。");
    b.wait("answer", 2);
    b.submit("打开北区预览").answer(ACT);
    let q = b.call("execute");
    assert!(q.input.get("constraints").is_none());
    q.answer(DONE);
    complete(&mut b, 3);
}

#[test]
fn a_session_limit_applies_after_a_pending_task_is_restored() {
    let mut b = Bench::with_vision("visual");
    b.submit("点北区，再展开南区")
        .answer(r#"{"intent":"act","steps":["点北区","展开南区"]}"#);
    b.call("execute")
        .answer(r#"{"kind":"finish","text":"需先选北区位置","outcome":"needs_user"}"#);
    complete(&mut b, 1);
    b.submit("本次会话都别点北区")
        .answer(r#"{"intent":"chat","session_limits":["本次会话都别点北区"]}"#);
    b.call("chat").answer("本次会话保留该限制。");
    b.wait("answer", 2);
    let r = b.submit("继续");
    assert_eq!(
        r.input["desktop_context"]["session_limits"],
        json!(["本次会话都别点北区"])
    );
    r.answer(r#"{"intent":"act","continuity":"resume"}"#);
    assert!(b.wait("error", 3).contains("会话限制"));
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.views.len(), 1);
    assert!(d.actions.is_empty());
}

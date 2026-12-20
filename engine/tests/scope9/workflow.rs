// One model transport in loopback, freshly issued UIA refs and real engine
// scheduling. No installed desktop application, screenshots or microphone.
use super::*;

const ACT: &str = r#"{"intent":"act"}"#;
const CLICK: &str = r#"{"kind":"invoke","ref":"r1"}"#;
const MAX: &str = r#"{"kind":"window_maximize"}"#;
fn end(b: &mut Bench, quiet: bool) -> String {
    let reply = b.wait("answer", 1);
    assert_eq!(b.recorded.last().unwrap().quiet, quiet, "{reply}");
    b.wait("state", 0);
    assert_eq!(
        b.recorded
            .iter()
            .filter(|e| e.turn == 1 && e.kind == "answer")
            .count(),
        1
    );
    assert!(
        !b.recorded
            .iter()
            .any(|e| e.turn == 1 && matches!(e.kind.as_str(), "progress" | "delta"))
    );
    reply
}
#[test]
fn ordered_goal_continues_after_maximization_on_a_new_native_lease() {
    for already in [false, true] {
        let mut b = Bench::new();
        b.d.0.lock().unwrap().maximized = already;
        b.submit("把测试列表窗口最大化，再展开乙组，告诉我有几项。")
 .answer(r#"{"intent":"act","window":"maximize","steps":["最大化","展开乙组","告诉我有几项"],"feedback":"report"}"#);
        if !already {
            let q = b.call("execute");
            assert_eq!(q.input["required_window_operation"], "maximize");
            b.receipt("verified", "maximized");
            b.d.0.lock().unwrap().maximized = true;
            q.answer(MAX);
        }
        let q = b.call("execute");
        assert_eq!(q.input["window_transition"], "maximized");
        assert_eq!(q.input["steps"], json!(["展开乙组", "告诉我有几项"]));
        assert_eq!(q.input["view"]["window_state"], "maximized");
        assert!(q.input.get("required_window_operation").is_none());
        q.answer(CLICK);
        let q = b.call("execute");
        assert!(
            q.input["previous_inputs"]
                .as_array()
                .unwrap()
                .last()
                .unwrap()["observed_after"]
                == true
        );
        q.answer(r#"{"kind":"finish","outcome":"answer","text":"乙组共 6 项。","completed_steps":["展开乙组","告诉我有几项"]}"#);
        assert_eq!(end(&mut b, false), "乙组共 6 项。");
        let d = b.d.0.lock().unwrap();
        assert_eq!(d.actions.len(), if already { 1 } else { 2 });
        assert_eq!(d.views.len(), 3);
        assert_eq!(d.views[0].0 == d.views[1].0, already);
        assert_eq!(d.actions.last().unwrap().r#ref, "private-id-2");
    }
}
#[test]
fn changed_window_after_maximize_does_not_inherit_the_next_click() {
    let mut b = Bench::new();
    b.submit("先最大化窗口，再点击明细")
        .answer(r#"{"intent":"act","window":"maximize"}"#);
    let q = b.call("execute");
    b.receipt("verified", "maximized");
    {
        let mut d = b.d.0.lock().unwrap();
        d.maximized = true;
        d.switch = true;
    }
    q.answer(MAX);
    assert!(end(&mut b, false).contains("后续操作"));
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
}
#[test]
fn verified_window_operations_are_silent_for_polite_requests_unless_a_report_was_requested() {
    for (word, op, effect) in [
        ("关闭", "close", "closed"),
        ("最小化", "minimize", "minimized"),
        ("最大化", "maximize", "maximized"),
    ] {
        for report in [false, true] {
            let mut b = Bench::new();
            let tail = if report { "，做好后告诉我" } else { "" };
            b.submit(&format!("能帮我把当前窗口{word}吗{tail}？"))
                .answer(&json!({"intent":"act","window":op}).to_string());
            b.receipt("verified", effect);
            b.call("execute")
                .answer(&json!({"kind":format!("window_{op}")}).to_string());
            assert!(end(&mut b, !report).contains(word));
            assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
        }
    }
}
#[test]
fn an_early_finish_rechecks_the_remaining_task_without_repeating_the_input() {
    let mut b = Bench::new();
    b.submit("打开筛选，选择未读，点应用")
        .answer(r#"{"intent":"act","steps":["打开筛选","选择未读","点应用"]}"#);
    b.call("execute").answer(CLICK);
    b.call("execute").answer(r#"{"kind":"finish","text":"已打开筛选。","outcome":"visible_success","completed_steps":["打开筛选"]}"#);
    let q = b.call("execute");
    assert_eq!(q.input["completion_check"], true);
    assert_eq!(q.input["previous_inputs"][0]["result"], "verified");
    q.answer(r#"{"kind":"click","x":300,"y":244}"#);
    let q = b.call("execute");
    b.d.0.lock().unwrap().title = Some("未读".into());
    q.answer(r#"{"kind":"click","x":404,"y":491}"#);
    b.call("execute").answer(r#"{"kind":"finish","text":"已切到未读。","outcome":"visible_success","completed_steps":["打开筛选","选择未读","点应用"]}"#);
    end(&mut b, true);
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 3);
}
#[test]
fn repeated_incomplete_finish_stays_visible_and_does_not_loop() {
    let mut b = Bench::new();
    b.submit("展开甲组，再展开乙组").answer(ACT);
    b.call("execute").answer(CLICK);
    for _ in 0..2 {
        b.call("execute")
            .answer(r#"{"kind":"finish","text":"已展开甲组","outcome":"visible_success"}"#);
    }
    assert!(end(&mut b, false).contains("没有核实全部"));
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
}
#[test]
fn six_confirmed_actions_can_end_silently_after_a_progress_question() {
    let mut b = Bench::new();
    b.submit("切到最后一页").answer(ACT);
    for i in 0..6 {
        let q = b.call("execute");
        if i == 1 {
            b.submit("你做到哪了？").answer(r#"{"intent":"chat"}"#);
            b.call("chat").answer("目前已核对一页。");
            b.wait("answer", 2);
        }
        b.d.0.lock().unwrap().title = Some(format!("第{}页", i + 2));
        q.answer(&json!({"kind":"click","x":243+i*30,"y":442}).to_string());
    }
    b.call("execute")
        .answer(r#"{"kind":"finish","outcome":"visible_success","text":"已到末页。"}"#);
    end(&mut b, true);
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 6);
}
fn counters(covered: bool) -> Bench {
    let b = Bench::new();
    {
        let mut d = b.d.0.lock().unwrap();
        d.count_steps = true;
        d.cover_after_first = covered;
        for (name, y) in [("北区", 172), ("南区", 331)] {
            for (label, x) in [(name, 24), ("已记录 0 次", 132)] {
                d.controls.push(Node {
                    name: format!("RowLabel · {label}"),
                    role: "Text".into(),
                    bounds: vec![x, y, 90, 40],
                    ..Default::default()
                });
            }
            d.controls.push(Node {
                name: "Button · 标记".into(),
                role: "Button".into(),
                actions: vec!["invoke".into()],
                r#ref: format!("row{y}-first"),
                bounds: vec![260, y, 90, 40],
                ..Default::default()
            });
        }
    }
    b
}
#[test]
fn automatic_ordered_clicks_reacquire_refs_and_check_each_counter() {
    let mut b = counters(false);
    b.submit("点击北区的标记按钮，再点击南区的标记按钮。")
        .answer(ACT);
    assert!(end(&mut b, true).contains("2 次点击"));
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.actions.len(), 2);
    assert_eq!(d.actions[0].r#ref, "row172-first");
    assert!(d.actions[1].r#ref.starts_with("row331-3-"));
    assert_eq!(b.recorded.iter().filter(|e| e.kind == "metric").count(), 1);
    assert!(!b.recorded.iter().any(|e| e.kind == "review"));
}
#[test]
fn covered_counter_stops_the_chain_without_a_second_click_or_a_false_success() {
    let mut b = counters(true);
    b.d.0.lock().unwrap().redraw_on = Some(2);
    b.submit("点击北区的标记按钮，再点击南区的标记按钮。")
        .answer(ACT);
    assert!(end(&mut b, false).contains("计数"));
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.actions.len(), 1);
    assert!(d.views.len() >= 3);
}
#[test]
fn an_already_expanded_target_needs_no_input_and_has_a_truthful_history() {
    let mut b = Bench::new();
    b.d.0.lock().unwrap().controls.push(Node {
        name: "TreeItem · 乙组".into(),
        state: "expanded".into(),
        role: "Button".into(),
        r#ref: "open".into(),
        actions: vec!["invoke".into()],
        bounds: vec![12, 102, 75, 40],
    });
    b.submit("能帮我把乙组展开吗？").answer(ACT);
    assert!(end(&mut b, true).contains("原已展开"));
    assert!(b.d.0.lock().unwrap().actions.is_empty());
    b.submit("乙组现在是展开的吗？")
        .answer(r#"{"intent":"inspect"}"#);
    b.call("inspect").answer("乙组已展开。");
    b.wait("answer", 2);
    assert!(!b.recorded.last().unwrap().quiet);
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

#[test]
fn intermediate_observation_does_not_release_the_original_window() {
    let mut b = Bench::new();
    b.submit("最大化测试窗口，再点击明细")
        .answer(r#"{"intent":"act","window":"maximize"}"#);
    let q = b.call("execute");
    b.receipt("verified", "maximized");
    b.d.0.lock().unwrap().maximized = true;
    q.answer(MAX);
    let q = b.call("execute");
    b.d.0.lock().unwrap().switch = true;
    q.answer(r#"{"kind":"observe"}"#);
    assert!(end(&mut b, false).contains("后续操作"));
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
}
#[test]
fn a_caption_that_happens_to_equal_the_next_button_is_not_a_window_goal() {
    let mut b = Bench::new();
    b.submit("最小化当前窗口，再点击记录")
        .answer(r#"{"intent":"act","window":"minimize"}"#);
    let q = b.call("execute");
    b.receipt("verified", "minimized");
    {
        let mut d = b.d.0.lock().unwrap();
        d.title = Some("记录".into());
        d.switch = true;
    }
    q.answer(r#"{"kind":"window_minimize"}"#);
    assert!(end(&mut b, false).contains("窗口操作已完成"));
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
}
#[test]
fn a_new_target_never_rebinds_the_window_operation_that_precedes_it() {
    let mut b = Bench::new();
    b.d.0.lock().unwrap().title = Some("甲".into());
    b.submit("关闭甲窗口")
        .answer(r#"{"intent":"act","window":"close","focus":"甲"}"#);
    let _cancelled = b.call("execute");
    b.submit("再在乙窗口点击明细")
        .answer(r#"{"intent":"append","focus":"乙"}"#);
    b.wait("answer", 2);
    assert!(
        b.recorded
            .iter()
            .any(|e| e.kind == "feedback" && e.stage == "linked" && e.turn == 1 && e.count == 2)
    );
    let q = b.call("execute");
    assert_eq!(q.input["possible_target"], "甲");
    b.receipt("verified", "closed");
    {
        let mut d = b.d.0.lock().unwrap();
        d.title = Some("丙".into());
        d.switch = true;
    }
    q.answer(r#"{"kind":"window_close"}"#);
    assert!(end(&mut b, false).contains("窗口操作已完成"));
    b.d.0.lock().unwrap().title = Some("乙".into());
    b.submit("继续")
        .answer(r#"{"intent":"act","continuity":"resume"}"#);
    let q = b.call("execute");
    assert!(q.input.get("required_window_operation").is_none());
    assert_eq!(q.input["steps"], json!(["再在乙窗口点击明细"]));
    q.answer(CLICK);
    b.call("execute").answer(r#"{"kind":"finish","text":"已核对明细","outcome":"answer","completed_steps":["再在乙窗口点击明细"]}"#);
    b.wait("answer", 3);
    b.wait("state", 0);
    assert_eq!(
        b.d.0
            .lock()
            .unwrap()
            .actions
            .iter()
            .map(|a| a.kind.clone())
            .collect::<Vec<_>>(),
        ["window_close", "invoke"]
    );
}
#[test]
fn fabricated_accessibility_labels_cannot_mark_a_goal_as_complete() {
    let mut b = Bench::new();
    b.d.0.lock().unwrap().controls.push(Node {
        name: "Button · 甲组 [expanded]".into(),
        role: "Button".into(),
        r#ref: "fakehint".into(),
        actions: vec!["invoke".into()],
        bounds: vec![30, 169, 102, 20],
        ..Default::default()
    });
    b.submit("展开甲组").answer(ACT);
    b.call("execute")
        .answer(r#"{"kind":"finish","text":"无法核对目标","outcome":"uncertain"}"#);
    end(&mut b, false);
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}
#[test]
fn question_attached_to_a_presentation_change_is_still_answered() {
    let mut b = Bench::new();
    b.submit("展开两组，每步都讲")
        .answer(r#"{"intent":"act","feedback":"step_by_step"}"#);
    let q = b.call("execute");
    b.submit("不用逐步讲了，你做到哪了？")
        .answer(r#"{"intent":"chat","feedback_change":"不用逐步讲了","feedback":"action_only"}"#);
    b.call("chat").answer("还没有操作。");
    assert_eq!(b.wait("answer", 2), "还没有操作。");
    assert!(!b.recorded.last().unwrap().quiet);
    q.answer(CLICK);
    b.call("execute")
        .answer(r#"{"kind":"finish","text":"一项状态不明确。","outcome":"partial"}"#);
    end(&mut b, false);
}

#[test]
fn position_answer_consumes_only_the_missing_suffix_and_keeps_the_answer_silent() {
    let mut b = Bench::new();
    b.submit("展开甲组、乙组和丙组。")
        .answer(r#"{"intent":"act","steps":["甲组","乙组","丙组"]}"#);
    b.call("execute").answer(CLICK);
    b.call("execute").answer(r#"{"kind":"finish","outcome":"needs_user","text":"两个乙组，上面还是下面？","completed_steps":["甲组"]}"#);
    assert!(end(&mut b, false).contains("乙组"));
    b.submit("下边那个。").answer(ACT);
    let q = b.call("execute");
    assert_eq!(q.input["steps"], json!(["乙组", "丙组"]));
    assert_eq!(q.input["previous_task"]["inputs_delivered"], 1);
    q.answer(r#"{"kind":"click","x":239,"y":340}"#);
    let q = b.call("execute");
    b.d.0.lock().unwrap().title = Some("丙组已展开".into());
    q.answer(r#"{"kind":"click","x":350,"y":391}"#);
    b.call("execute").answer(r#"{"kind":"finish","outcome":"visible_success","text":"三组均已展开","completed_steps":["乙组","丙组"]}"#);
    b.wait("answer", 2);
    assert!(b.recorded.last().unwrap().quiet);
    b.wait("state", 0);
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 3);
}

#[test]
fn separate_visible_instructions_do_not_generate_a_running_commentary() {
    let mut b = Bench::new();
    for (i, (request, select, from, to)) in [
        ("请展开甲组", "甲组", "collapsed", "expanded"),
        ("能把乙组展开吗？", "乙组", "collapsed", "expanded"),
        ("帮我折叠甲组", "甲组", "expanded", "collapsed"),
    ]
    .into_iter()
    .enumerate()
    {
        b.d.0.lock().unwrap().controls = vec![Node {
            name: format!("TreeItem · {select}"),
            role: "Button".into(),
            r#ref: "tree".into(),
            actions: vec!["invoke".into()],
            bounds: vec![40, 180, 105, 50],
            state: from.into(),
        }];
        b.submit(request).answer(ACT);
        let q = b.call("execute");
        b.d.0.lock().unwrap().controls[0].state = to.into();
        q.answer(r#"{"kind":"invoke","ref":"r2"}"#);
        b.call("execute")
            .answer(r#"{"kind":"finish","text":"已完成操作。","outcome":"visible_success"}"#);
        b.wait("answer", i as i64 + 1);
        assert!(b.recorded.last().unwrap().quiet);
        b.wait("state", 0);
    }
    assert!(!b.recorded.iter().any(|e| e.kind == "progress"));
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 3);
}

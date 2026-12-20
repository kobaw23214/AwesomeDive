use super::*;

#[test]
fn language_is_session_local_including_errors_and_approval() {
    let mut en = Bench::with_language("test", true);
    let mut zh = Bench::new();
    assert_eq!(
        en.e.submit_from("", true).unwrap_err(),
        "Enter a short question or task description."
    );
    assert_eq!(
        zh.e.submit("").unwrap_err(),
        "请用简短的文字描述你的问题或任务。"
    );
    assert_eq!(
        en.e.control("pause").unwrap_err(),
        "No desktop task is running."
    );
    assert_eq!(
        zh.e.control("pause").unwrap_err(),
        "当前没有正在执行的操作。"
    );
    assert!(en.e.check_approval("invalid").unwrap_err().is_ascii());
    assert!(
        zh.e.check_approval("invalid")
            .unwrap_err()
            .contains("已变化")
    );
    for b in [&mut zh, &mut en] {
        b.e.submit("pause").unwrap();
        b.wait("error", 1);
    }
    assert!(
        zh.recorded
            .iter()
            .any(|e| e.text == "当前没有正在执行的操作。")
    );
    assert!(
        en.recorded
            .iter()
            .any(|e| e.text == "No desktop task is running.")
    );
}

#[test]
fn review_localizes_the_prompt_but_not_the_window_or_control() {
    let mut b = Bench::with_language("test", true);
    b.e.control("mode_review").unwrap();
    b.d.0.lock().unwrap().title = Some("已停止".into());
    b.submit("点击下一步").answer(r#"{"intent":"act"}"#);
    let q = b.call("execute");
    assert_eq!(q.input["view"]["foreground_title"], "已停止");
    q.answer(r#"{"kind":"invoke","ref":"r1"}"#);
    let text = b.wait("review", 1);
    assert!(
        text.contains("Step 1")
            && text.contains("已停止")
            && text.contains("next")
            && text.contains("Approve this step only."),
        "{text}"
    );
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

#[test]
fn user_model_and_quoted_visible_text_never_enter_the_message_catalog() {
    let mut b = Bench::with_language("test", true);
    b.submit("你想打开什么？").answer(r#"{"intent":"chat"}"#);
    b.call("chat").answer("操作已暂停。");
    assert_eq!(b.wait("answer", 1), "操作已暂停。");
    assert!(
        b.recorded
            .iter()
            .any(|e| e.kind == "user" && e.text == "你想打开什么？")
    );
    b.submit("帮我打开一下").answer(r#"{"intent":"act"}"#);
    assert_eq!(b.wait("answer", 2), "What would you like to open?");
    b.submit("继续核对")
        .answer(r#"{"intent":"clarify","question":"你想打开什么？"}"#);
    assert_eq!(b.wait("answer", 3), "你想打开什么？");
    assert!(b.d.0.lock().unwrap().views.is_empty());
}

#[test]
fn no_screen_access_or_model_call_added_for_local_inventory() {
    let mut b = Bench::with_language("test", true);
    b.e.submit("列出全部打开的文件夹，不要切换窗口").unwrap();
    let text = b.wait("answer", 1);
    assert!(
        text.contains("示例") && text.contains("minimized") && text.contains("partial list"),
        "{text}"
    );
    assert!(b.listener.accept().is_err());
    let d = b.d.0.lock().unwrap();
    assert_eq!(d.inventories, ["folders"]);
    assert_eq!(d.views.len(), 1);
    assert!(!d.views[0].1 && d.actions.is_empty());
}

#[test]
fn progress_and_history_respond_to_ui_locale_not_input_language() {
    let mut b = Bench::with_language("test", true);
    b.submit("点击下一步")
        .answer(r#"{"intent":"act","feedback":"step_by_step"}"#);
    b.call("execute").answer(r#"{"kind":"invoke","ref":"r1"}"#);
    let held = b.call("execute");
    assert!(b.wait("progress", 1).contains("Checking the screen"));
    b.submit("你刚才执行了哪些操作？")
        .answer(r#"{"intent":"activity"}"#);
    let text = b.wait("answer", 2);
    assert!(
        text.contains("input delivered") && text.contains("alone does not confirm"),
        "{text}"
    );
    held.answer(r#"{"kind":"finish","text":"已停止","outcome":"answer"}"#);
    assert_eq!(b.wait("answer", 1), "已停止");
    assert_eq!(b.d.0.lock().unwrap().actions.len(), 1);
}

#[test]
fn pending_rows_localize_only_labels_and_preserve_machine_state() {
    let mut b = Bench::with_language("test", true);
    let goal = "点击已停止";
    b.submit(goal).answer(r#"{"intent":"act"}"#);
    b.call("execute")
        .answer(r#"{"kind":"finish","text":"请核对是否指这项待办。","outcome":"needs_user"}"#);
    let pending = b.wait("pending", 1);
    assert!(
        pending.starts_with("Pending task #1") && pending.ends_with("请核对是否指这项待办。"),
        "{pending}"
    );
    assert_eq!(b.recorded.last().unwrap().stage, "needs_user");
    let rows: Value = serde_json::from_str(&b.wait("tasks", 0)).unwrap();
    let row = &rows[0];
    assert_eq!(row["status"], "Needs details");
    assert_eq!(row["progress"], "No action receipts yet");
    assert_eq!(row["request"], goal);
    assert_eq!(row["resumable"], true);
    b.e.control("cancel_pending:1").unwrap();
    let rows: Value = serde_json::from_str(&b.wait("tasks", 0)).unwrap();
    assert_eq!(rows[0]["status"], "Stopped");
    assert_eq!(rows[0]["resumable"], false);
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

#[test]
fn model_errors_are_localized_without_showing_the_provider_response() {
    let mut b = Bench::with_language("test", true);
    b.submit("read the selection").raw(
        401,
        "application/json",
        r#"{"error":"private service payload"}"#,
    );
    let message = b.wait("error", 1);
    assert!(
        message.contains("API key") && !message.contains("private"),
        "{message}"
    );
    assert!(b.d.0.lock().unwrap().actions.is_empty());
}

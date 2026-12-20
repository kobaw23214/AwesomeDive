// Session-scoped output for the private Windows overlay. Only public engine
// events belong here, never model prompts, speech drafts, screenshots or tools.
use awesome_engine::Event;
use icu_properties::{CodePointMapData, props::GeneralCategory};
use serde_json::{Value, json};
use std::collections::{HashSet, VecDeque};

const PREVIEW: usize = 400;
// The private pipe has a 16 KiB line limit including JSON escapes, both
// previews and metadata. Each sanitized input byte can expand to two.
const PART: usize = 6144;
const LINE: usize = 1 << 20;
const HISTORY: usize = 16 << 20;

pub(crate) fn clean(raw: &str) -> String {
    let category = CodePointMapData::<GeneralCategory>::new();
    raw.chars()
        .filter_map(|c| match c {
            '\n' | '\u{2028}' | '\u{2029}' => Some('\n'),
            '\t' => Some(' '),
            _ if c.is_control() || category.get(c) == GeneralCategory::Format => None,
            _ => Some(c),
        })
        .collect()
}

fn preview(text: &str) -> String {
    let mut out = String::new();
    let mut space = false;
    for c in text.chars() {
        if c.is_whitespace() {
            space = !out.is_empty();
            continue;
        }
        if space {
            out.push(' ');
            space = false;
        }
        out.push(c);
        if out.len() > PREVIEW {
            out.truncate(out.floor_char_boundary(PREVIEW - '…'.len_utf8()));
            out.truncate(out.trim_end().len());
            out.push('…');
            break;
        }
    }
    out
}

struct Pending {
    index: usize,
    role: &'static str,
    quiet: bool,
    text: String,
    offset: usize,
    part: usize,
}

#[derive(Default)]
pub struct Transcript {
    language: crate::locale::Language,
    current: i64,
    user: String,
    agent: String,
    quiet: bool,
    // The native collapsed summary uses the last history entry, which can
    // belong to an older task than the visible question.
    history_quiet: bool,
    review: bool,
    pending: String,
    notice: Option<(std::time::Instant, String)>,
    finished: HashSet<i64>,
    entries: VecDeque<Pending>,
    next: usize,
    total: usize,
}
fn badge_text(s: &str) -> String {
    let mut units = 0;
    clean(s)
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .chars()
        .take_while(|c| {
            units += c.len_utf16();
            units <= 230
        })
        .collect()
}
impl Transcript {
    pub fn new(language: crate::locale::Language) -> Self {
        Self {
            language,
            ..Self::default()
        }
    }
    fn append(&mut self, role: &'static str, line: &str, quiet: bool) {
        let mut line = line.trim();
        if line.is_empty() || self.total >= HISTORY {
            return;
        }
        if line.len() > LINE {
            line = self.language.pick(
                "本条消息过长，请在主窗口查看全文。",
                "Open the main window to read the full message.",
            );
        }
        if line.len() > HISTORY - self.total {
            // Let the native history show its usual incomplete-history notice.
            self.next += 1;
            line = self.language.pick(
                "历史记录已达上限，请在主窗口查看。",
                "History is full. Open the main window to see more.",
            );
            self.total = HISTORY;
        }
        self.next += 1;
        self.total += line.len();
        self.entries.push_back(Pending {
            index: self.next,
            role,
            quiet,
            text: line.into(),
            offset: 0,
            part: 0,
        });
    }
    pub fn accept(&mut self, event: &Event) {
        // A pending choice belongs to its own task, including after an aside.
        // Never put approval tokens or proposed private edits on the badge.
        match event.kind.as_str() {
            "review" => {
                self.review = !event.stage.is_empty();
                return;
            }
            "pending" => {
                self.pending = badge_text(&event.text);
                return;
            }
            "notice" => {
                self.notice = Some((std::time::Instant::now(), badge_text(&event.text)));
                return;
            }
            _ => (),
        }
        let turn = event.turn;
        if turn <= 0 {
            return;
        }
        match event.kind.as_str() {
            "user" if turn > self.current => {
                let text = clean(&event.text);
                self.current = turn;
                self.user = preview(&text);
                self.agent.clear();
                self.quiet = false;
                self.append("user", &text, false);
            }
            "delta"
                if turn == self.current
                    && !self.finished.contains(&turn)
                    && self.agent.len() <= PREVIEW =>
            {
                // The final answer replaces this transient prefix, even on error.
                let chunk = &event.text;
                self.agent.push_str(&clean(
                    &chunk[..chunk.floor_char_boundary(chunk.len().min(PREVIEW + 4))],
                ));
            }
            "answer" | "error" if turn <= self.current && self.finished.insert(turn) => {
                let text = clean(&event.text);
                let quiet = event.kind == "answer" && event.quiet;
                self.append("assistant", &text, quiet);
                // A desktop job may finish after an intervening question. Keep
                // its result in history without pairing it with the newer user.
                if turn == self.current {
                    // A visible action still has a complete private receipt.
                    // It must not resurface later as a spoken or floating reply.
                    self.quiet = quiet;
                    self.agent = if self.quiet {
                        String::new()
                    } else {
                        preview(&text)
                    };
                } else if event.kind == "error" {
                    // A late failure must be visible without replacing an
                    // intervening answer or being spoken as part of it.
                    self.notice = Some((std::time::Instant::now(), badge_text(&text)));
                }
            }
            _ => {}
        }
    }
    pub fn fill(&mut self, request: &mut Value) -> bool {
        let mut frame = json!({"user_text":self.user,"agent_text":preview(&self.agent)});
        if self.review {
            frame["review"] = true.into();
            frame["pending"] = self
                .language
                .pick(
                    "请点开 Dive 图标，核对并确认下一步。",
                    "Open the Dive icon to review and confirm the next step.",
                )
                .into();
        } else if let Some((_, note)) = self
            .notice
            .as_ref()
            .filter(|(at, _)| at.elapsed().as_secs() < 12)
        {
            frame["pending"] = note.as_str().into();
        } else if !self.pending.is_empty() {
            frame["pending"] = self.pending.as_str().into();
        }
        if let Some(p) = self.entries.front_mut() {
            let end = p
                .text
                .floor_char_boundary((p.offset + PART).min(p.text.len()));
            let last = end == p.text.len();
            p.part += 1;
            frame["history_entry"] = json!({"index":p.index,"role":p.role,"text":&p.text[p.offset..end],"part":p.part,"last":last});
            p.offset = end;
            if last {
                self.history_quiet = p.quiet;
                self.entries.pop_front();
            }
        }
        if self.quiet || self.history_quiet {
            frame["quiet"] = json!(true);
        }
        request["display"] = frame;
        !self.entries.is_empty()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn event(kind: &str, turn: i64, text: &str) -> Event {
        Event {
            kind: kind.into(),
            turn,
            text: text.into(),
            ..Default::default()
        }
    }
    fn frame(t: &mut Transcript) -> Value {
        let mut v = crate::badge::Indicator::default().message(true, false);
        t.fill(&mut v);
        v["id"] = json!(123456789);
        assert!(serde_json::to_vec(&v).unwrap().len() < 16384);
        v["display"].take()
    }
    #[test]
    fn updates_coalesce_but_history_is_exactly_once() {
        let mut t = Transcript::default();
        t.accept(&event("user", 1, "看一下"));
        t.accept(&event("delta", 1, "正在"));
        t.accept(&event("delta", 1, "回答"));
        let one = frame(&mut t);
        assert_eq!(one["agent_text"], "正在回答");
        assert_eq!(one["history_entry"]["role"], "user");
        t.accept(&event(
            "answer",
            1,
            "**完成**\r\n- 甲\u{2028}- 乙\t\u{202e}\0",
        ));
        t.accept(&event("answer", 1, "重复"));
        t.accept(&event("delta", 1, "late"));
        let two = frame(&mut t);
        assert_eq!(two["agent_text"], "**完成** - 甲 - 乙");
        assert_eq!(two["history_entry"]["text"], "**完成**\n- 甲\n- 乙");
        assert!(frame(&mut t).get("history_entry").is_none());
    }
    #[test]
    fn interruption_does_not_misattribute_late_results() {
        let mut t = Transcript::default();
        for e in [
            event("user", 1, "再试试"),
            event("user", 2, "再试试"),
            event("error", 2, "未找到"),
            event("answer", 1, "后台任务完成"),
            event("action", 1, "private"),
            event("timing", 2, "private"),
        ] {
            t.accept(&e);
        }
        for (i, text) in ["再试试", "再试试", "未找到", "后台任务完成"]
            .iter()
            .enumerate()
        {
            let f = frame(&mut t);
            assert_eq!(f["history_entry"]["text"], *text);
            assert_eq!(f["history_entry"]["index"], i + 1);
            assert_eq!(f["agent_text"], "未找到");
        }
        assert!(frame(&mut t).get("history_entry").is_none());
        assert_eq!(frame(&mut Transcript::default())["user_text"], "");
    }
    #[test]
    fn quiet_hides_only_the_visible_completion_and_never_the_receipt() {
        let mut t = Transcript::default();
        t.accept(&event("user", 1, "展开这个窗口"));
        let _ = frame(&mut t);
        t.accept(&Event {
            quiet: true,
            ..event("answer", 1, "已展开")
        });
        let f = frame(&mut t);
        assert_eq!(f["quiet"], true);
        assert_eq!(f["agent_text"], "");
        assert_eq!(f["history_entry"]["text"], "已展开");
        assert_eq!(frame(&mut t)["quiet"], true);
        t.accept(&event("user", 2, "这个页面上有什么？"));
        assert!(frame(&mut t).get("quiet").is_none());
        t.accept(&Event {
            quiet: true,
            ..event("error", 2, "无法获取画面")
        });
        assert_eq!(frame(&mut t)["agent_text"], "无法获取画面");
    }

    #[test]
    fn late_quiet_job_cannot_replace_the_aside_or_appear_in_the_summary() {
        let mut t = Transcript::default();
        t.accept(&event("user", 1, "展开三组"));
        t.accept(&event("user", 2, "三加五"));
        t.accept(&event("answer", 2, "八"));
        t.accept(&Event {
            quiet: true,
            ..event("answer", 1, "已展开三组")
        });
        for _ in 0..3 {
            assert_eq!(frame(&mut t)["agent_text"], "八");
        }
        let result = frame(&mut t);
        assert_eq!(result["history_entry"]["text"], "已展开三组");
        assert_eq!(result["agent_text"], "八");
        assert_eq!(result["quiet"], true);
        assert_eq!(frame(&mut t)["quiet"], true);
        t.accept(&event("user", 3, "现在有几项？"));
        assert!(frame(&mut t).get("quiet").is_none());
    }

    #[test]
    fn steps_do_not_become_replies_and_late_errors_stay_visible() {
        let mut t = Transcript::default();
        t.accept(&event("user", 1, "展开三组"));
        for kind in ["action", "progress", "feedback", "timing"] {
            t.accept(&event(kind, 1, "内部步骤"));
        }
        assert_eq!(frame(&mut t)["agent_text"], "");
        assert!(frame(&mut t).get("history_entry").is_none());
        t.accept(&event("user", 2, "三加五"));
        t.accept(&event("answer", 2, "八"));
        t.accept(&event("error", 1, "目标窗口已关闭"));
        let f = frame(&mut t);
        assert_eq!(f["agent_text"], "八");
        assert_eq!(f["pending"], "目标窗口已关闭");
    }

    #[test]
    fn utf8_and_escaped_markdown_fit_the_pipe() {
        let mut t = Transcript::default();
        t.accept(&event("user", 1, &"\\".repeat(500)));
        let _ = frame(&mut t);
        for text in ["\"".repeat(15000), "中文🦀".repeat(1500)] {
            let mut s = Transcript::default();
            s.accept(&event("user", 1, &"\\".repeat(500)));
            s.accept(&event("answer", 1, &text));
            let _ = frame(&mut s);
            let mut joined = String::new();
            loop {
                let f = frame(&mut s);
                let bubble = f["agent_text"].as_str().unwrap();
                assert!(bubble.len() <= 400 && bubble.ends_with('…'));
                let part = &f["history_entry"];
                joined.push_str(part["text"].as_str().unwrap());
                if part["last"] == true {
                    break;
                }
            }
            assert_eq!(joined, text);
        }
    }
}
#[cfg(test)]
mod pending_tests {
    use super::*;
    fn event(kind: &str, turn: i64, stage: &str, text: &str) -> Event {
        Event {
            kind: kind.into(),
            turn,
            stage: stage.into(),
            text: text.into(),
            ..Default::default()
        }
    }
    #[test]
    fn handoff_survives_aside_but_private_review_only_exposes_a_hint() {
        let mut t = Transcript::default();
        t.accept(&event("user", 1, "", "整理内容"));
        t.accept(&event("user", 2, "", "三加五"));
        t.accept(&event("answer", 2, "", "八"));
        t.accept(&event("pending", 1, "needs_user", "请选择位置"));
        let mut v = json!({});
        t.fill(&mut v);
        assert_eq!(v["display"]["pending"], "请选择位置");
        assert_eq!(v["display"]["agent_text"], "八");
        t.accept(&event("review", 1, "private-token", "敏感草稿内容"));
        t.fill(&mut v);
        assert_eq!(v["display"]["review"], true);
        assert!(!v.to_string().contains("敏感草稿") && !v.to_string().contains("private-token"));
        t.accept(&event("review", 1, "", ""));
        t.accept(&event("pending", 1, "", ""));
        t.fill(&mut v);
        assert!(v["display"].get("pending").is_none() && v["display"].get("review").is_none());
    }
}

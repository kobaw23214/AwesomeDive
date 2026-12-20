//! Remove the classifier round trip only for self-contained questions.
//! This is a read-only optimization, never an alternative action classifier.
//! No question is answered here, and no reply on this path is parsed as a tool.
use crate::policy::Utterance;

pub(crate) fn direct_chat(u: &Utterance) -> bool {
    if u.task_state != "idle"
        || u.recent.iter().any(|e| e.kind != "chat")
        || u.current.chars().count() > 100
    {
        return false;
    }
    let query = u
        .current
        .trim_end_matches(['?', '？', '。', '.', '!', '！'])
        .trim()
        .to_lowercase();
    let query = strip_intro(&query, &["请问一下", "请问", "我想知道", "please "]);
    arithmetic(query) || definition(query)
}

fn strip_intro<'a>(text: &'a str, prefixes: &[&str]) -> &'a str {
    prefixes
        .iter()
        .find_map(|p| text.strip_prefix(p))
        .map(|t| t.trim_start_matches([',', '，', ' ']))
        .unwrap_or(text)
}

// Recognize the syntax of a complete spoken or symbolic expression. No
// evaluation, lookup of canned results, or stripping of unrecognized words.
// This excludes an expression embedded in an instruction or a screen query.
fn arithmetic(text: &str) -> bool {
    let expr = strip_intro(
        text,
        &[
            "帮我算一下",
            "帮我算算",
            "算一下",
            "计算一下",
            "计算",
            "算算",
            "what is ",
            "what's ",
            "how much is ",
            "calculate ",
        ],
    );
    let expr = expr.split_whitespace().collect::<String>();
    let expr = expr.strip_suffix(['呀', '呢', '啊']).unwrap_or(&expr);
    let expr = [
        "等于多少",
        "等于几",
        "是多少",
        "得多少",
        "是几",
        "得几",
        "等于",
        "=",
        "＝",
    ]
    .iter()
    .find_map(|suffix| expr.strip_suffix(suffix))
    .unwrap_or(expr);
    let mut tail = expr;
    let mut operators = 0;
    let mut need_operand = true;
    while !tail.is_empty() {
        if need_operand {
            let number = tail.trim_start_matches(|c: char| {
                c.is_ascii_digit()
                    || ('０'..='９').contains(&c)
                    || "零〇一二三四五六七八九十百千万亿两".contains(c)
            });
            if number.len() == tail.len() {
                return false;
            }
            tail = number;
            if let Some(rest) = tail.strip_prefix(['.', '点']) {
                tail = rest.trim_start_matches(|c: char| {
                    c.is_ascii_digit()
                        || ('０'..='９').contains(&c)
                        || "零〇一二三四五六七八九".contains(c)
                });
                if tail.len() == rest.len() {
                    return false;
                }
            }
        } else {
            let Some(rest) = [
                "加上",
                "减去",
                "乘以",
                "除以",
                "加",
                "减",
                "乘",
                "除",
                "plus",
                "minus",
                "times",
                "dividedby",
                "multipliedby",
                "+",
                "＋",
                "-",
                "－",
                "−",
                "*",
                "×",
                "÷",
                "/",
                "^",
            ]
            .iter()
            .find_map(|op| tail.strip_prefix(op)) else {
                return false;
            };
            tail = rest;
            operators += 1;
        }
        need_operand = !need_operand;
    }
    !need_operand && operators > 0
}

// A short definition request with an explicit, simple subject. Descriptions
// of local state, pronouns and multi-clause requests stay with the full model
// router. Unrecognized languages or question forms simply use that router.
fn definition(text: &str) -> bool {
    let term = [
        "什么是",
        "什么叫",
        "请解释一下",
        "解释一下",
        "what is ",
        "what are ",
        "what does ",
        "define ",
    ]
    .iter()
    .find_map(|p| text.strip_prefix(p))
    .or_else(|| {
        ["是什么意思", "的定义是什么"]
            .iter()
            .find_map(|s| text.strip_suffix(s))
    });
    let Some(term) = term else { return false };
    let term = term.trim();
    if !(2..=32).contains(&term.chars().count())
        || !term.chars().all(|c| c.is_alphanumeric() || c == ' ')
    {
        return false;
    }
    // Ambiguous subjects must go through the intent model. Exclude both
    // deixis and common desktop/control vocabulary even in a definition.
    const REFERENCES: &str = "我 你 他 它 这 那 此 当前 刚才 上次 现在 刚刚 之前 屏 桌面
        窗口 电脑 页面 图标 标签 按键 按钮 画面 软件 文件 任务 鼠标 应用 指令 操作 上面 下面 前面
        旁边 左边 右边 打开 关掉 点击 退出 暂停 停止 继续 帮忙 再 密码 选中 显示";
    const CONTEXT_WORDS: &str = "it this these that those my your me you now here there screen
        window file app button icon computer desktop task click open close stop pause resume exit
        and then selected password displayed shown";
    !REFERENCES
        .split_whitespace()
        .any(|part| term.contains(part))
        && !term
            .split_whitespace()
            .any(|w| CONTEXT_WORDS.split_whitespace().any(|part| w == part))
}

// A conservative veto for an empty object even when the model tries to
// complete it from an old window. It can ask a question, never start input.
pub(crate) fn missing_target(text: &str) -> Option<&'static str> {
    let clean = text
        .trim_end_matches(['。', '！', '!', '.', '?', '？', '，', ','])
        .trim()
        .to_lowercase();
    let verb = strip_intro(
        &clean,
        &[
            "请你帮我",
            "请帮我",
            "帮我",
            "麻烦你",
            "请你",
            "请",
            "please ",
        ],
    );
    let verb = verb.strip_suffix("一下").unwrap_or(verb).trim();
    match verb {
        "打开" | "open" => Some("你想打开什么？"),
        "关闭" | "关掉" | "close" => Some("你想关闭哪个目标？"),
        "点击" | "点" | "选择" | "select" | "click" => {
            Some("要选哪个目标？请补充名称或位置。")
        }
        _ => None,
    }
}

// Older routers may omit continuity/constraints. These hints can only narrow
// an already classified action, never promote a question to an operation.
pub(crate) fn continuation(text: &str) -> Option<crate::policy::Continuity> {
    use crate::policy::Continuity;
    let t = text.trim().to_lowercase();
    if [
        "剩下",
        "剩余",
        "余下",
        "没做完",
        "未完成的",
        "the rest of ",
        "the remaining ",
    ]
    .iter()
    .any(|s| t.contains(s))
    {
        Some(Continuity::Remaining)
    } else if [
        "继续刚才",
        "继续之前",
        "接着刚才",
        "继续改刚才",
        "resume the previous ",
    ]
    .iter()
    .any(|s| t.contains(s))
    {
        Some(Continuity::Resume)
    } else {
        None
    }
}

pub(crate) fn explicit_limits(text: &str) -> impl Iterator<Item = &str> {
    text.split(['。', '，', ',', '；', ';', '！', '!'])
        .map(str::trim)
        .filter(|part| {
            part.chars().count() <= 80
                && [
                    "请勿",
                    "不要",
                    "别",
                    "不允许",
                    "禁止",
                    "不准",
                    "不得",
                    "仅限",
                    "只能",
                    "do not ",
                    "don't ",
                    "never ",
                ]
                .iter()
                .any(|s| part.to_lowercase().starts_with(s))
        })
        .take(6)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::policy::Entry;
    fn alone(s: &str) -> Utterance {
        Utterance {
            current: s.into(),
            task_state: "idle",
            recent: vec![],
            desktop_context: None,
        }
    }

    #[test]
    fn expressions_and_definitions_cover_multiple_spellings() {
        for text in [
            "请问，二十四除以六是多少？",
            "九百减三十加十五等于几。",
            "1.25 × ８ = ?",
            "请问八加十一等于几呢？",
            "算一下十一乘以四得几",
            "１２３＋４５６",
            "What is 231 divided by 11?",
            "How much is 90 times 43?",
            "什么是引力波？",
            "熵增定律是什么意思？",
            "请解释一下板块构造",
            "What is cellular respiration?",
        ] {
            assert!(direct_chat(&alone(text)), "{text}");
        }
    }

    #[test]
    fn ambiguity_control_and_recent_tasks_require_normal_routing() {
        for text in [
            "你打开了吗？",
            "帮我在计算器输入 12+20",
            "算一下七加三，再关窗口",
            "一加手机多少钱？",
            "3.14",
            "三加",
            "我想知道现在的屏幕上有什么",
            "什么是这台电脑的主机名",
            "它是什么？",
            "左下角是什么？",
            "选中的是什么意思？",
            "什么是左边那个",
            "What is on my screen?",
            "What is it?",
            "请解释一下这个文件",
            "解释一下，先暂停",
            "继续操作？",
            "怎么暂停对话？",
            "将 8+5 输入表格",
            "what is the task now",
            "what is AI then click OK",
        ] {
            assert!(!direct_chat(&alone(text)), "{text}");
        }
        let mut q = alone("六除以二");
        for state in ["running", "paused"] {
            q.task_state = state;
            assert!(!direct_chat(&q));
        }
        q.task_state = "idle";
        for kind in [
            "desktop",
            "inspect",
            "clarify",
            "unsubmitted",
            "cancelled",
            "replace",
            "standby",
        ] {
            q.recent = vec![Entry {
                turn: 1,
                kind: kind.into(),
                question: String::new(),
                answer: String::new(),
            }];
            assert!(!direct_chat(&q));
        }
    }
}

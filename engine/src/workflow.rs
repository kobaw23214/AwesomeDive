//! Only the user's words define a goal. The router can identify ordered
//! clauses, never add a new instruction, input reference or authorization.
use crate::Observation;
use crate::language::{Language, localized};
use crate::policy::{Completion, Feedback, Plan, Resolution, valid};

const MAX_STEPS: usize = 12;

fn ordered_quotes(request: &str, steps: &[String]) -> bool {
    if !(2..=MAX_STEPS).contains(&steps.len()) {
        return false;
    }
    let mut rest = request;
    for step in steps {
        if !valid(step, 160) || step.trim() != step {
            return false;
        }
        let Some((_, tail)) = rest.split_once(step.as_str()) else {
            return false;
        };
        rest = tail;
    }
    true
}

// Older routers may not supply a step list. Only infer a checklist for
// explicit sequencers. The list never replaces the complete original goal.
fn sequence(request: &str) -> Vec<String> {
    let mut clauses = request
        .split(['，', ',', '；', ';'])
        .map(str::trim)
        .map(|s| s.trim_end_matches(['。', '.', '!', '！', '？', '?']))
        .filter(|s| !s.is_empty());
    let Some(first) = clauses.next() else {
        return vec![];
    };
    let mut out = vec![first.to_owned()];
    for clause in clauses {
        let lower = clause.to_lowercase();
        if [
            "然后",
            "接着",
            "再",
            "最后",
            "并且",
            "then ",
            "and then ",
            "finally ",
        ]
        .iter()
        .any(|w| lower.starts_with(w))
            || (out.len() > 1 && requires_answer(clause))
        {
            out.push(clause.to_owned());
        }
    }
    if ordered_quotes(request, &out) {
        out
    } else {
        vec![]
    }
}

pub(crate) fn prepare(r: &mut Resolution, request: &str) {
    // A noun phrase or a polite question mark isn't a request to narrate.
    // The intent must still be classified independently by the router.
    if r.feedback <= Feedback::ActionOnly && requires_answer(request) {
        r.feedback = Feedback::Report;
    }
    if !matches!(r.intent.as_str(), "act" | "replace" | "append") {
        r.steps.clear();
        return;
    }
    if !ordered_quotes(request, &r.steps) {
        r.steps = sequence(request);
    }
    // inspect_after is a genuinely read-only tail. Never collapse intervening
    // operations into that single observation.
    if r.steps.len() > 2
        || r.steps
            .get(1)
            .is_some_and(|last| !last.contains(&r.inspect_after))
    {
        r.inspect_after.clear();
    }
}

pub(crate) fn requires_answer(text: &str) -> bool {
    let lower = text.to_lowercase();
    lower
        .split(['，', ',', '。', ';', '；', '！', '!', '\n'])
        .any(|part| {
            let mut clause = part.trim();
            // A later positive request ("…最后只告诉我总数") still wins.
            while let Some((i, word)) = [
                "不用",
                "不要",
                "无需",
                "不必",
                "别",
                "不需要",
                "do not ",
                "don't ",
                "no need to ",
            ]
            .iter()
            .filter_map(|x| clause.find(x).map(|i| (i, *x)))
            .min_by_key(|p| p.0)
            {
                if asks_for_result(&clause[..i]) {
                    return true;
                }
                clause = &clause[i + word.len()..];
                if let Some((pos, _)) = [
                    "最后",
                    "但是",
                    "但要",
                    "只需",
                    "只要",
                    "只告诉",
                    "but ",
                    "finally ",
                ]
                .iter()
                .filter_map(|x| clause.find(x).map(|i| (i, *x)))
                .min_by_key(|p| p.0)
                {
                    clause = &clause[pos..];
                } else {
                    return false;
                }
            }
            asks_for_result(clause)
        })
}
fn asks_for_result(part: &str) -> bool {
    [
        "告诉我",
        "说一下",
        "说一声",
        "通知我",
        "播报",
        "反馈",
        "解释",
        "说明",
        "汇报",
        "读给",
        "是否",
        "帮我看",
        "几项",
        "几条",
        "多少",
        "总数",
        "列出",
        "tell me",
        "report",
        "explain",
        "read out",
        "let me know",
        "how many",
    ]
    .iter()
    .any(|word| part.contains(word))
}

// This is used only to prevent an unnecessary toggle or confirm an existing
// state. It never infers permission to click. Require one actual stateful
// UIA node whose exact label occurs in the user's goal.
pub(crate) fn satisfied(plan: &Plan, v: &Observation, lang: Language) -> Option<String> {
    if v.restriction().is_some()
        || !plan.window.is_empty()
        || plan.relocate
        || plan.goals.len() != 1
        || !plan.steps.is_empty()
        || plan.preview
        || !plan.constraints.is_empty()
        || plan.answered_choice
    {
        return None;
    }
    let goal = plan
        .goals
        .first()?
        .trim()
        .trim_end_matches(['？', '?', '。', '.', '!', '！']);
    let goal = [
        "你能帮我",
        "能不能帮我",
        "可以帮我",
        "能帮我",
        "请帮我",
        "麻烦帮我",
        "帮我",
        "请",
        "能",
        "可以",
    ]
    .iter()
    .find_map(|p| goal.strip_prefix(p))
    .unwrap_or(goal)
    .trim();
    let goal = goal.trim_end_matches(['吗', '吧']).trim();
    for (verb, wanted, description) in [
        ("展开", "expanded", "展开"),
        ("折叠", "collapsed", "折叠"),
        ("收起", "collapsed", "收起"),
        ("选中", "selected", "选中"),
        ("选择", "selected", "选中"),
    ] {
        let Some(label) = goal
            .strip_prefix(verb)
            .or_else(|| goal.strip_prefix('把')?.strip_suffix(verb))
        else {
            continue;
        };
        let label = label.trim();
        if !valid(label, 64) {
            continue;
        }
        let mut states = v.nodes.iter().filter_map(|n| {
            if n.bounds.len() != 4 || !n.actions.iter().any(|a| a == "invoke") {
                return None;
            }
            let raw = n.name.split_once(" · ").map(|(_, s)| s).unwrap_or(&n.name);
            (raw == label).then_some(n.state.as_str())
        });
        let state = states.next()?;
        if states.next().is_none() && state.split(',').any(|s| s.trim() == wanted) {
            return Some(localized!(
                lang,
                "「{label}」原已{description}，未发送操作。",
                "“{label}” was already {wanted}. No action was sent."
            ));
        }
    }
    None
}

pub(crate) fn completed(outcome: Completion) -> bool {
    matches!(
        outcome,
        Completion::VisibleSuccess | Completion::Answer | Completion::Reported
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn quotes_cannot_invent_or_reorder_goals() {
        let text = "打开筛选，选择未读，点应用";
        for bad in [
            vec!["选择未读", "打开筛选"],
            vec!["打开筛选", "删除"],
            vec!["点应用", "点应用"],
        ] {
            assert!(!ordered_quotes(
                text,
                &bad.into_iter().map(str::to_string).collect::<Vec<_>>()
            ));
        }
        assert!(ordered_quotes(
            text,
            &["打开筛选".into(), "选择未读".into(), "点应用".into()]
        ));
    }
    #[test]
    fn a_question_mark_or_negated_feedback_is_not_a_report_request() {
        for s in [
            "能帮我把乙组展开吗？",
            "不用每一步都播报",
            "不用汇报，直接展开",
            "do not report",
        ] {
            assert!(!requires_answer(s), "{s}");
        }
        for s in [
            "展开后告诉我数量",
            "不用每步讲解，最后只告诉我总数",
            "不要逐步播报但要告诉我结果",
            "选中后通知我",
        ] {
            assert!(requires_answer(s), "{s}");
        }
    }
}

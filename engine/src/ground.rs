//! Resolve only explicit, fully named button presses on the fresh foreground.
//! This is an optimization for simple commands, not a general intent parser.
//! A parse failure, incomplete UIA data or ambiguity requires visual planning.
use crate::{Node, Observation};

#[derive(PartialEq)]
struct Target<'a> {
    row: Option<&'a str>,
    button: &'a str,
}

struct Request<'a> {
    positive: Vec<Target<'a>>,
    excluded: Vec<Target<'a>>,
}

fn label(text: &str) -> Option<&str> {
    let name = text.trim();
    let mut chars = name.chars();
    if !(1..=32).contains(&chars.clone().count())
        || !chars.all(|c| c.is_alphanumeric() || matches!(c, ' ' | '-' | '_'))
        || [
            "不",
            "没",
            "别",
            "勿",
            "禁止",
            "取消",
            "停止",
            "撤销",
            "如果",
            "假设",
            "是否",
            "怎么",
            "示例",
            "例如",
            "引用",
            "这个",
            "那个",
            "按钮",
            "点击",
            "只看",
            "只读",
            "只预览",
            "先预览",
            "只给预览",
            "只说",
            "只标",
            "只指导",
            "然后",
            "再点",
            "告诉",
            "等我",
            "上一个",
            "下一个",
            "原来",
            "之前",
        ]
        .iter()
        .any(|s| name.contains(s))
        || name.split_whitespace().any(|s| {
            matches!(
                s,
                "no" | "not"
                    | "never"
                    | "cancel"
                    | "if"
                    | "stop"
                    | "except"
                    | "without"
                    | "only"
                    | "example"
            )
        })
    {
        return None;
    }
    Some(name)
}

fn target(clause: &str) -> Option<Target<'_>> {
    let body = ["点击", "单击", "点一下", "点"]
        .iter()
        .find_map(|verb| clause.strip_prefix(verb))?
        .trim();
    let body = body.strip_suffix("按钮")?.trim();
    match body.split_once('的') {
        Some((row, button)) if !button.contains('的') => Some(Target {
            row: Some(label(row)?),
            button: label(button)?,
        }),
        Some(_) => None,
        None => Some(Target {
            row: None,
            button: label(body)?,
        }),
    }
}

fn parse(text: &str) -> Option<Request<'_>> {
    let text = text.trim().trim_end_matches(['。', '！', '!', '.']).trim();
    let text = ["请帮我", "请", "帮我"]
        .iter()
        .find_map(|s| text.strip_prefix(s))
        .unwrap_or(text)
        .trim();
    let mut request = Request {
        positive: vec![],
        excluded: vec![],
    };
    for (i, clause) in text.split(['，', ',']).enumerate() {
        if i >= 4 {
            return None;
        }
        let clause = clause.trim();
        if i == 0 {
            let clause = clause
                .strip_prefix("首先")
                .or_else(|| clause.strip_prefix("先"))
                .unwrap_or(clause)
                .trim();
            request.positive.push(target(clause)?);
        } else if let Some(clause) = clause
            .strip_prefix("别")
            .or_else(|| clause.strip_prefix("不要"))
        {
            let excluded = target(clause.trim()).or_else(|| {
                // In “click the button on X, not on Y” the second clause
                // may omit the repeated button label. Inherit it only when
                // the one positive clause itself identified a named row.
                let [positive] = request.positive.as_slice() else {
                    return None;
                };
                positive.row?;
                let row = ["点击", "单击", "点一下", "点"]
                    .iter()
                    .find_map(|verb| clause.trim().strip_prefix(verb))?;
                if row.contains('的') {
                    return None;
                }
                Some(Target {
                    row: Some(label(row)?),
                    button: positive.button,
                })
            })?;
            if request.positive.contains(&excluded) {
                return None;
            }
            request.excluded.push(excluded);
        } else {
            let next = ["然后再", "然后", "再", "接着"]
                .iter()
                .find_map(|s| clause.strip_prefix(s))?;
            let next = target(next.trim())?;
            if !request.excluded.is_empty() || request.positive.contains(&next) {
                return None;
            }
            request.positive.push(next);
        }
    }
    Some(request)
}

pub(crate) fn explicit_clicks(text: &str) -> Option<usize> {
    parse(&text.to_lowercase()).map(|r| r.positive.len())
}

pub(crate) fn has_exclusion(text: &str) -> bool {
    parse(&text.to_lowercase()).is_some_and(|r| !r.excluded.is_empty())
}

type Rect = [i64; 4];
fn rect(n: &Node, v: &Observation) -> Option<Rect> {
    let [x, y, w, h]: Rect = n.bounds.as_slice().try_into().ok()?;
    (x >= 0
        && y >= 0
        && w > 0
        && h > 0
        && x.checked_add(w)? <= v.width
        && y.checked_add(h)? <= v.height)
        .then_some([x, y, w, h])
}

// A short left-hand label must be on the same baseline as the control.
// Never resolve "the first item" by the order of UIA nodes or by proximity.
fn same_row([x, y, w, h]: Rect, [left, top, _, height]: Rect) -> bool {
    x + w <= left
        && left - x - w <= 10 * h.max(height)
        && (2 * y + h - 2 * top - height).abs() * 3 <= 2 * h.min(height)
}

fn resolve<'a>(goal: &Target<'_>, v: &'a Observation) -> Option<&'a str> {
    let anchor = if let Some(row) = goal.row {
        let mut anchors = v.nodes.iter().filter(|n| {
            n.role == "Text"
                && n.actions.is_empty()
                && n.name
                    .strip_prefix("RowLabel · ")
                    .is_some_and(|s| s.to_lowercase() == row)
        });
        let label = anchors.next()?;
        if anchors.next().is_some() {
            return None;
        }
        Some(rect(label, v)?)
    } else {
        None
    };
    let mut matched = None;
    for n in &v.nodes {
        if n.role != "Button"
            || !n
                .name
                .strip_prefix("Button · ")
                .is_some_and(|s| s.to_lowercase() == goal.button)
        {
            continue;
        }
        let area = rect(n, v)?;
        if anchor.is_some_and(|r| !same_row(r, area)) {
            continue;
        }
        if matched.is_some()
            || n.r#ref.is_empty()
            || !n.state.is_empty()
            || !n.actions.iter().any(|op| op == "invoke")
            || v.nodes
                .iter()
                .filter(|other| other.r#ref == n.r#ref)
                .count()
                != 1
        {
            return None;
        }
        matched = Some(n.r#ref.as_str())
    }
    matched
}

// The resulting references belong only to this frame. Call again with the
// next observation, including after user confirmation, before another action.
pub(crate) fn clicks(text: &str, v: &Observation) -> Option<Vec<String>> {
    if v.foreground.is_empty()
        || v.state == "restricted"
        || !(1..=8192).contains(&v.width)
        || !(1..=8192).contains(&v.height)
    {
        return None;
    }
    let text = text.to_lowercase();
    let req = parse(&text)?;
    let mut selected = Vec::new();
    for goal in req.positive {
        let id = resolve(&goal, v)?.to_owned();
        if selected.contains(&id) {
            return None;
        }
        selected.push(id);
    }
    for excluded in req.excluded {
        if selected.contains(&resolve(&excluded, v)?.to_owned()) {
            return None;
        }
    }
    Some(selected)
}

// Some providers advertise the buttons without their row captions. In that
// case a vision response may associate human-supplied labels with existing
// actionable aliases. It cannot create an action, invent a coordinate,
// override contradictory local evidence, or dispense with step review.
pub(crate) fn visual_rows(text: &str, v: &Observation) -> Option<Vec<String>> {
    let text = text.to_lowercase();
    let req = parse(&text)?;
    if req.positive.len() != 1
        || req.excluded.is_empty()
        || v.foreground.is_empty()
        || !matches!(v.state.as_str(), "normal" | "maximized")
    {
        return None;
    }
    let mut rows = Vec::new();
    for goal in req.positive.iter().chain(&req.excluded) {
        let row = goal.row?;
        if rows.iter().any(|x| x == row) {
            return None;
        }
        if v.nodes.iter().any(|n| {
            crate::policy::local_anchor(n)
                && n.name
                    .strip_prefix("RowLabel · ")
                    .is_some_and(|s| s.to_lowercase() == row)
        }) {
            return None;
        }
        rows.push(row.to_owned());
    }
    Some(rows)
}
pub(crate) fn map_visual(text: &str, v: &Observation, raw: &str) -> Option<String> {
    #[derive(serde::Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Mapping {
        rows: Vec<String>,
        refs: Vec<String>,
    }
    let matched: Mapping = serde_json::from_str(raw.trim()).ok()?;
    if visual_rows(text, v)? != matched.rows || matched.refs.len() != matched.rows.len() {
        return None;
    }
    let text = text.to_lowercase();
    let req = parse(&text)?;
    let mut occupied: Vec<Rect> = vec![];
    for (goal, id) in req.positive.iter().chain(&req.excluded).zip(&matched.refs) {
        let (_, node) = v
            .nodes
            .iter()
            .enumerate()
            .find(|(i, _)| crate::policy::alias(*i) == *id)?;
        if node.role != "Button"
            || node.r#ref.is_empty()
            || !node.state.is_empty()
            || !node.actions.iter().any(|a| a == "invoke")
            || node.name.strip_prefix("Button · ")?.to_lowercase() != goal.button
            || v.nodes.iter().filter(|n| n.r#ref == node.r#ref).count() != 1
        {
            return None;
        }
        let [x, y, w, h] = rect(node, v)?;
        if occupied
            .iter()
            .any(|[a, b, c, d]| x < a + c && x + w > *a && y < b + d && y + h > *b)
        {
            return None;
        }
        occupied.push([x, y, w, h]);
    }
    Some(serde_json::json!({"kind":"invoke","ref":matched.refs.first()?}).to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    fn page() -> Observation {
        let mut v = Observation {
            foreground: "fg1".into(),
            width: 800,
            height: 600,
            ..Default::default()
        };
        // Keep the order unrelated to display order and include other static labels.
        for (id, label, y) in [("recheck", "新稿", 110), ("selected", "草稿", 40)] {
            v.nodes.push(Node {
                r#ref: id.into(),
                role: "Button".into(),
                name: "Button · 预览".into(),
                bounds: vec![350, y, 110, 40],
                actions: vec!["invoke".into()],
                ..Default::default()
            });
            for (x, txt) in [(30, label), (170, "共 2 页")] {
                v.nodes.push(Node {
                    r#ref: format!("{id}-{x}"),
                    role: "Text".into(),
                    name: format!("RowLabel · {txt}"),
                    bounds: vec![x, y, 110, 40],
                    ..Default::default()
                });
            }
        }
        v
    }
    #[test]
    fn unique_rows_not_provider_order_or_first_match() {
        let mut v = page();
        let text = "请先点击草稿的预览按钮，再点击新稿的预览按钮。";
        assert_eq!(explicit_clicks(text), Some(2));
        assert_eq!(clicks(text, &v).unwrap(), ["selected", "recheck"]);
        v.nodes[3].r#ref = "fresh".into();
        v.nodes.reverse();
        assert_eq!(clicks(text, &v).unwrap(), ["fresh", "recheck"]);
        assert!(clicks("点击预览按钮", &v).is_none());
        assert!(clicks("点击共 2 页的预览按钮", &v).is_none());
    }
    #[test]
    fn excluded_target_must_exist_and_be_distinct() {
        let mut v = page();
        let text = "点击新稿的预览按钮，别点击草稿的预览按钮。";
        assert!(has_exclusion(text));
        assert_eq!(explicit_clicks(text), Some(1));
        assert_eq!(clicks(text, &v).unwrap(), ["recheck"]);
        v.nodes[4].bounds[1] = 110;
        assert!(clicks(text, &v).is_none());
    }
    #[test]
    fn unknown_or_untrusted_references_never_choose_a_button() {
        let text = "点击新稿的预览按钮";
        for i in 0..11 {
            let mut v = page();
            match i {
                0 => v.nodes[1].bounds[1] = 170,
                1 => v.state = "restricted".into(),
                2 => v.nodes[1].bounds[0] = i64::MAX,
                3 => v.nodes[0].actions.clear(),
                4 => v.nodes[0].state = "disabled".into(),
                5 => v.nodes[1].actions.push("invoke".into()),
                6 => v.nodes[0].name = "Open · 预览".into(),
                7 => v.nodes[0].bounds.clear(),
                8 => v.nodes[1].name = "Text · 新稿".into(),
                9 => v.nodes[3].r#ref = "recheck".into(),
                _ => v.nodes[3].bounds[1] = 110,
            }
            assert!(clicks(text, &v).is_none(), "{i}");
        }
    }
    #[test]
    fn refusal_discussion_approval_and_quotes_defer_to_the_router() {
        for text in [
            "不要点击预览按钮。",
            "取消点击预览按钮",
            "假设点击预览按钮",
            "点击预览按钮？",
            "只读，点击预览按钮",
            "告诉我怎样点击预览按钮",
            "点击预览按钮，然后等我确认",
            "输入原文：点击预览按钮",
            "‘点击预览按钮’",
            "点击预览按钮，别点击预览按钮。",
            "点击预览按钮，再点击预览按钮。",
            "点击第一个按钮，再撤销第二个按钮",
            "点击预览按钮之前先等我批准",
            "点击新稿的预览按钮，别点。",
        ] {
            assert_eq!(explicit_clicks(text), None, "{text}");
        }
    }

    #[test]
    fn visual_refs_must_identify_different_live_buttons_and_never_supersede_native_rows() {
        let mut v = page();
        v.state = "normal".into();
        let text = "点击新稿的预览按钮，别点草稿";
        let mapping = r#"{"rows":["新稿","草稿"],"refs":["r1","r2"]}"#;
        assert!(map_visual(text, &v, mapping).is_none());
        v.nodes.retain(|n| n.role == "Button");
        assert!(map_visual(text, &v, mapping).is_some());
        assert!(map_visual(text, &v, &mapping.replace("r2", "r1")).is_none());
        assert!(map_visual(text, &v, &mapping.replace("草稿", "编造")).is_none());
        assert!(map_visual(text, &v, &mapping.replace("r1", "r9")).is_none());
        v.nodes[0].bounds = v.nodes[1].bounds.clone();
        assert!(map_visual(text, &v, mapping).is_none());
    }
}

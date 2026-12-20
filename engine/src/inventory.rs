// Inventory is an explicit local query. Never add names of hidden windows
// to routine screenshots. Render the verified rows locally, without inference.
use crate::language::{Language, localized};
use crate::{
    Observation,
    policy::{Checked, valid},
    session::{Core, Turn, stale, task_id},
};
use std::{collections::HashSet, sync::Arc};
use tokio::{sync::watch, task::spawn_blocking};

const NOT_AVAILABLE: &str = "没有取得可核实的窗口清单，无法确定全部打开项目。未切换窗口。";
/// Enter only on an explicit enumeration, not a mutation or incidental mention.
pub(crate) fn scope(text: &str) -> Option<&'static str> {
    let t = text.trim().to_lowercase();
    let has = |values: &[&str]| values.iter().any(|v| t.contains(v));
    if !has(&[
        "列出",
        "列一下",
        "有哪些",
        "开了几个",
        "有多少",
        "打开了哪些",
        "打开了几个",
        "打开的都有",
        "清单",
        "list all open",
        "list open",
        "which windows are open",
        "how many open",
    ]) || has(&[
        "只看",
        "只列",
        "仅列",
        "只要",
        "只查",
        "只需",
        "不要包括",
        "排除",
        "除了",
        "当前窗口",
        "这个窗口",
        "该窗口",
        "本窗口",
        "前台窗口",
        "当前应用",
        "这个应用",
        "前台的",
        "当前页",
        "最前面",
        "最上面",
        "其中一个",
        "指定窗口",
        "这一个",
        "开头",
        "结尾",
        "前两",
        "前几个",
        "第一个",
        "最后一个",
        "一个窗口",
        "current window",
        "this window",
        "active window",
        "only ",
        "first ",
        "exclude ",
        "不要列",
        "别列",
        "不要看",
        "可见",
        "眼前",
        "屏幕上",
        "只列当前画面",
        "不要读取",
        "最小化所有",
        "关掉",
        "关闭",
        "帮我打开",
        "给我打开",
        "全部最小化",
        "切换到",
        "选中",
        "后再",
        "然后",
        "不包括",
        "不含",
        "don't",
        "visible only",
        "except",
        "close ",
    ]) || !has(&[
        "打开",
        "开了",
        "开着",
        "全部",
        "所有",
        "当前",
        "清单",
        "all open",
        "list open",
        "are open",
        "many open",
    ]) {
        return None;
    }
    // A restriction on another operation is not a request to enumerate its objects.
    let end = [
        "不要切换",
        "别切换",
        "不能切换",
        "不要动",
        "别动",
        "不要点",
        "别点",
        "without switching",
    ]
    .iter()
    .filter_map(|p| t.find(p))
    .min()
    .unwrap_or(t.len());
    let object = &t[..end];
    let has = |values: &[&str]| values.iter().any(|v| object.contains(v));
    match (
        has(&["文件夹", "目录窗口", "folder"]),
        has(&["标签", "页签", "tabs"]),
        has(&["窗口", "windows"]),
    ) {
        (true, false, _) => Some("folders"),
        (false, true, _) => Some("tabs"),
        (false, false, true) => Some("windows"),
        _ => None,
    }
}
fn number(s: Option<&str>) -> Option<usize> {
    s?.parse::<usize>().ok().filter(|n| *n <= 48)
}
#[cfg(test)]
fn describe(v: &Observation, scope: &str) -> Option<String> {
    describe_for(v, scope, Language::Chinese)
}
fn describe_for(v: &Observation, scope: &str, lang: Language) -> Option<String> {
    let mut hdr = v.nodes.iter().filter(|n| n.r#ref == "inventory");
    let mut fields = hdr.next()?.name.split(':');
    if hdr.next().is_some() || fields.next() != Some(scope) {
        return None;
    }
    let complete = match fields.next()? {
        "complete" => true,
        "partial" => false,
        _ => return None,
    };
    let groups = number(fields.next())?;
    let size = number(fields.next())?;
    if fields.next().is_some() || groups > size {
        return None;
    }
    let rows: Vec<_> = v
        .nodes
        .iter()
        .filter(|n| n.r#ref.starts_with("inventory_"))
        .collect();
    if rows.len() != size {
        return None;
    }
    let mut lines = Vec::with_capacity(size);
    let mut seen = HashSet::new();
    let mut selected = HashSet::new();
    let mut no_tabs = HashSet::new();
    let mut minimized = vec![None; groups + 1];
    for (i, row) in rows.into_iter().enumerate() {
        if row.r#ref != format!("inventory_{}", i + 1) {
            return None;
        }
        let mut f = row.name.splitn(5, ':');
        let win = number(f.next())?;
        let tab = number(f.next())?;
        let hidden = match f.next()? {
            "1" => true,
            "0" => false,
            _ => return None,
        };
        let active = match f.next()? {
            "1" => true,
            "0" => false,
            _ => return None,
        };
        let label = f.next()?;
        if !valid(label, 96)
            || win == 0
            || win > groups
            || !seen.insert((win, tab))
            || minimized[win].replace(hidden).is_some_and(|h| h != hidden)
            || (scope == "windows" && tab != 1)
            || (tab == 0 && (scope != "tabs" || active))
            || (active && !selected.insert(win))
        {
            return None;
        }
        if tab == 0 {
            no_tabs.insert(win);
            continue;
        }
        let state = if hidden {
            lang.text("（已最小化）")
        } else {
            ""
        };
        let index = if scope == "windows" {
            String::new()
        } else {
            localized!(
                lang,
                " · 标签 {tab}{}",
                " · Tab {tab}{}",
                if active {
                    lang.text("（已选中）")
                } else {
                    ""
                }
            )
        };
        let safe: String = label
            .chars()
            .map(|ch| {
                if r#"\*_[]()<>!|~#"#.contains(ch) || ch == '\u{60}' {
                    ' '
                } else {
                    ch
                }
            })
            .collect();
        lines.push(localized!(
            lang,
            "- 窗口 {win}{state}{index}　{safe}",
            "- Window {win}{state}{index} · {safe}"
        ));
    }
    if selected.len() + no_tabs.len() != groups
        || !no_tabs.is_disjoint(&selected)
        || seen.iter().any(|(w, n)| *n > 0 && no_tabs.contains(w))
    {
        return None;
    }
    let kind = match scope {
        "windows" => lang.text("个窗口"),
        "folders" => lang.text("个文件夹视图"),
        "tabs" => lang.text("个标签页"),
        _ => return None,
    };
    let mut msg = localized!(
        lang,
        "当前虚拟桌面已核实 {}{kind}。",
        "Verified {kind} on this virtual desktop · {}.",
        lines.len()
    );
    if !complete {
        msg.push_str(lang.text("只取得部分清单，可能还有未核实的项目。"))
    }
    if !lines.is_empty() {
        msg.push_str("\n\n");
        msg.push_str(&lines.join("\n"))
    }
    msg.push_str("\n\n");
    msg.push_str(
        lang.text("按窗口和标签分别列出，同名项目未合并。仅依据可核实的显示名称，未切换窗口。"),
    );
    Some(msg)
}
impl Core {
    pub async fn list_local(
        self: Arc<Self>,
        t: Turn,
        scope: &'static str,
        rx: watch::Receiver<()>,
    ) {
        let _screen = self.screen.lock().await;
        if stale(&rx) {
            return;
        }
        let worker = self.desktop.clone();
        let gate = rx.clone();
        let lang = self.lang;
        let result: Checked<String> = spawn_blocking(move || {
            if stale(&gate) {
                return Err(NOT_AVAILABLE);
            }
            let view = worker
                .inventory(&task_id(), scope)
                .map_err(|e| crate::desktop::handoff_error(&e).unwrap_or(NOT_AVAILABLE))?;
            describe_for(&view, scope, lang).ok_or(NOT_AVAILABLE)
        })
        .await
        .unwrap_or(Err(NOT_AVAILABLE));
        let mut s = self.state.lock().unwrap();
        if !stale(&rx) && !s.stopped {
            self.finish(&mut s, t, result)
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::Node;
    #[test]
    fn requires_explicit_scope() {
        assert_eq!(scope("列出所有打开的窗口，不要切换窗口"), Some("windows"));
        assert_eq!(scope("帮我看一下打开的文件夹有哪些。"), Some("folders"));
        assert_eq!(scope("列出所有打开的标签页"), Some("tabs"));
        for q in [
            "只列出可见窗口",
            "列出当前窗口的标签页",
            "只列出当前窗口打开的标签页",
            "list open tabs in this window",
            "列出所有打开的文档，别切换窗口",
            "当前目录有哪些文件，不要点别的窗口",
            "关闭所有窗口",
            "屏幕上有哪些文件夹",
            "列出当前窗口然后关闭",
        ] {
            assert_eq!(scope(q), None)
        }
    }
    #[test]
    fn count_complete_partial_and_duplicates() {
        let mut v = Observation::default();
        for (k, n) in [
            ("inventory", "tabs:partial:3:3"),
            ("inventory_1", "1:1:0:1:草稿:1"),
            ("inventory_2", "2:1:1:1:草稿:1"),
            ("inventory_3", "3:0:1:0:无标签窗口"),
        ] {
            v.nodes.push(Node {
                r#ref: k.into(),
                name: n.into(),
                ..Default::default()
            });
        }
        let list = describe(&v, "tabs").unwrap();
        assert_eq!(list.matches("草稿:1").count(), 2);
        assert!(list.contains("2个标签页") && list.contains("已最小化") && list.contains("部分"));
        assert!(describe(&v, "windows").is_none());
        v.nodes[2].name = "1:1:1:1:草稿:1".into();
        assert!(describe(&v, "tabs").is_none());
    }
}

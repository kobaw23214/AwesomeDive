//! Short-lived corroboration of a *delivered* action. A fresh frame ID,
//! regenerated UIA references or an unrelated repaint are not outcomes.
//! Never serialize a probe or use its hashes/geometry as input authority.
use crate::{Action, Node, Observation};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use std::hash::{DefaultHasher, Hash, Hasher};

fn key(value: impl Hash) -> u64 {
    let mut h = DefaultHasher::new();
    value.hash(&mut h);
    h.finish()
}

type Rect = [i64; 4];

fn bounds(node: &Node, v: &Observation) -> Option<Rect> {
    let [x, y, w, h]: Rect = node.bounds.as_slice().try_into().ok()?;
    (x >= 0
        && y >= 0
        && w > 0
        && h > 0
        && x.checked_add(w)? <= v.width
        && y.checked_add(h)? <= v.height)
        .then_some([x, y, w, h])
}

fn one<T>(mut items: impl Iterator<Item = T>) -> Option<T> {
    let item = items.next()?;
    items.next().is_none().then_some(item)
}

// Accessible names are untrusted text. Only the native state field can
// corroborate selection and expansion. Never compare volatile aliases.
fn parts(n: &Node) -> (&str, &str) {
    (&n.name, &n.state)
}

fn selection(v: &Observation) -> Option<u64> {
    one(v.nodes.iter().filter_map(|n| {
        let (name, state) = parts(n);
        (bounds(n, v).is_some() && state.split(',').any(|s| s.eq_ignore_ascii_case("selected")))
            .then(|| key((&n.role, name)))
    }))
}

fn target<'a>(v: &'a Observation, a: &Action) -> Option<&'a Node> {
    one(v.nodes.iter().filter(|n| {
        if !n.actions.iter().any(|s| s == "invoke") || n.name.starts_with("Zoom · ") {
            return false;
        }
        match a.kind.as_str() {
            "invoke" => !a.r#ref.is_empty() && a.r#ref == n.r#ref,
            "click" | "double_click" | "right_click" => bounds(n, v)
                .is_some_and(|[x, y, w, h]| (x..x + w).contains(&a.x) && (y..y + h).contains(&a.y)),
            _ => false,
        }
    }))
}

// No arbitrary digit extraction from dates, amounts, file names or row IDs.
// Only a single whole number and a short, explicit count unit are eligible.
fn count(label: &str) -> Option<(u64, i64)> {
    let start = label.find(|ch: char| ch.is_ascii_digit())?;
    let (prefix, rest) = label.split_at(start);
    let len = rest.bytes().take_while(u8::is_ascii_digit).count();
    let (digits, suffix) = rest.split_at(len);
    if len > 9
        || suffix.chars().any(|c| c.is_numeric())
        || prefix.ends_with(['.', ',', '/', '-', '+'])
    {
        return None;
    }
    let unit = suffix.trim().to_ascii_lowercase();
    let label = prefix
        .trim_end_matches([' ', ':', '：'])
        .to_ascii_lowercase();
    // A quantity (e.g. 3 items), a price and a group number are not
    // evidence of how often this control was operated.
    let explicit = matches!(
        label.as_str(),
        "计数" | "次数" | "count" | "counter" | "click count"
    ) || label.ends_with("次数");
    if !matches!(unit.as_str(), "次" | "times" | "clicks" | "click")
        && !(unit.is_empty() && explicit)
    {
        return None;
    }
    Some((key((prefix, suffix)), digits.parse().ok()?))
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Counter {
    Uncounted(u64),
    Ambiguous,
    Known(u64, i64),
}

// A local row label has passed native visibility and ownership checks.
// Bind the count to both its geometry and the other labels on this exact
// row so that reordering two otherwise identical rows cannot confirm a click.
fn same_row([left, top, w, h]: Rect, [x, y, _, height]: Rect) -> bool {
    left + w <= x
        && x - left - w <= 10 * height.max(h)
        && (2 * top + h - 2 * y - height).abs() * 3 <= 2 * height.min(h)
}

fn counter(v: &Observation, target: Rect) -> Counter {
    let mut anchor = vec![];
    let mut found = None;
    for n in &v.nodes {
        let Some(label) = n.name.strip_prefix("RowLabel · ") else {
            continue;
        };
        let Some(r) = bounds(n, v) else {
            continue;
        };
        if n.role != "Text" || !n.actions.is_empty() || !same_row(r, target) {
            continue;
        }
        if let Some((stem, value)) = count(label) {
            if found.is_some() {
                return Counter::Ambiguous;
            }
            found = Some((r, stem, value));
        } else {
            anchor.push((r, key(label)));
        }
    }
    anchor.sort_unstable();
    let Some((area, stem, value)) = found else {
        return Counter::Uncounted(key(anchor));
    };
    // Do not assign the same count to two adjacent controls on a row.
    if v.nodes
        .iter()
        .filter(|n| n.name.starts_with("Button · ") && n.actions.iter().any(|a| a == "invoke"))
        .filter_map(|n| bounds(n, v))
        .filter(|r| same_row(area, *r))
        .nth(1)
        .is_some()
    {
        return Counter::Ambiguous;
    }
    Counter::Known(key((area, stem, anchor)), value)
}

// The native worker sends non-interlaced, screen-sized PNGs. Only process
// bounded rows and retain tile fingerprints, never pixels or the frame.
// Visual change is a hint for a planner checking the result, not evidence
// that an external operation succeeded.
type Patch = [u32; 16];
fn patch(v: &Observation, [x, y, w, h]: Rect) -> Option<Patch> {
    if v.image.len() > 3 << 20
        || !v.image.starts_with("iVBOR")
        || w < 8
        || h < 8
        || v.width > 1920
        || v.height > 1920
    {
        return None;
    }
    let data = STANDARD.decode(&v.image).ok()?;
    let mut decoder =
        png::Decoder::new_with_limits(std::io::Cursor::new(data), png::Limits { bytes: 8 << 20 });
    decoder.set_ignore_text_chunk(true);
    decoder.set_ignore_iccp_chunk(true);
    let info = decoder.read_header_info().ok()?;
    if info.interlaced || info.width as i64 != v.width || info.height as i64 != v.height {
        return None;
    }
    let mut reader = decoder.read_info().ok()?;
    if reader.info().animation_control.is_some() {
        return None;
    }
    let channels = match reader.output_color_type() {
        (png::ColorType::Rgb, png::BitDepth::Eight) => 3,
        (png::ColorType::Rgba, png::BitDepth::Eight) => 4,
        _ => return None,
    };
    let mut tiles: [DefaultHasher; 16] = Default::default();
    // The area must already have been clipped to the image. A fully black
    // mask supplies no proof, nor does an alpha-only change.
    let mut visible = false;
    for i in 0..y + h {
        let row = reader.next_row().ok()??;
        if i < y {
            continue;
        }
        let pixels = row
            .data()
            .get((x * channels) as usize..((x + w) * channels) as usize)?;
        for (j, rgb) in pixels.chunks_exact(channels as usize).enumerate() {
            visible |= rgb[..3] != [0, 0, 0];
            tiles[((i - y) * 4 / h * 4) as usize + j * 4 / w as usize].write(&rgb[..3]);
        }
    }
    reader.finish().ok()?;
    visible.then(|| tiles.map(|x| x.finish() as u32))
}

struct Hit {
    area: Rect,
    // Role-qualified label for geometry-based reacquisition, no UIA ID.
    control: Option<(u64, u64)>,
    state: u64,
    patch: Option<Patch>,
    row: Counter,
}

enum Probe {
    Launch(u64),
    Keyboard(Option<u64>),
    Navigation,
    Point(Hit),
    None,
}

pub(crate) struct Evidence {
    frame: u64,
    owner: u64,
    title: u64,
    mode: u64,
    size: (i64, i64),
    probe: Probe,
}

impl Evidence {
    pub(crate) fn capture(v: &Observation, a: &Action) -> Self {
        let n = target(v, a);
        let probe = if let Some(name) = n.and_then(|n| {
            n.name
                .strip_prefix("Open · ")
                .or_else(|| n.name.strip_prefix("Focus · "))
        }) {
            Probe::Launch(key(name.to_lowercase()))
        } else if v.restriction().is_some()
            || !(1..=8192).contains(&v.width)
            || !(1..=8192).contains(&v.height)
        {
            Probe::None
        } else if matches!(a.kind.as_str(), "type" | "insert" | "press" | "hotkey") {
            Probe::Keyboard(selection(v))
        } else if let Some(area) = n.and_then(|n| bounds(n, v)).or_else(|| {
            if !matches!(
                a.kind.as_str(),
                "click" | "right_click" | "double_click" | "drag"
            ) {
                return None;
            }
            let (cx, cy) = if a.kind == "drag" {
                (a.to_x, a.to_y)
            } else {
                (a.x, a.y)
            };
            if !(0..v.width).contains(&cx) || !(0..v.height).contains(&cy) {
                return None;
            }
            let x = (cx - 24).max(0);
            let y = (cy - 24).max(0);
            Some([
                x,
                y,
                (cx + 24).min(v.width) - x,
                (cy + 24).min(v.height) - y,
            ])
        }) {
            let row = counter(v, area);
            Probe::Point(Hit {
                area,
                row,
                control: n.map(|n| (key(&n.role), key(parts(n).0))),
                state: n.map(|n| key(parts(n).1)).unwrap_or_default(),
                patch: if matches!(row, Counter::Uncounted(_)) && area[2] <= 512 && area[3] <= 256 {
                    patch(v, area)
                } else {
                    None
                },
            })
        } else if n.is_some_and(|n| {
            n.bounds.is_empty() && n.name != "Inspect foreground" && n.name != "Show desktop view"
        }) {
            Probe::Navigation
        } else {
            Probe::None
        };
        Self {
            frame: key(&v.id),
            owner: key(&v.foreground),
            title: key(&v.title),
            mode: key(&v.state),
            size: (v.width, v.height),
            probe,
        }
    }

    fn fresh(&self, v: &Observation) -> bool {
        !v.id.is_empty()
            && self.frame != key(&v.id)
            && v.restriction().is_none()
            && matches!(v.state.as_str(), "normal" | "maximized")
            && self.size == (v.width, v.height)
    }

    fn reacquire<'a>(&self, v: &'a Observation) -> Option<&'a Node> {
        let Probe::Point(hit) = &self.probe else {
            return None;
        };
        let (role, _) = hit.control?;
        one(v.nodes.iter().filter(|n| {
            bounds(n, v) == Some(hit.area)
                && key(&n.role) == role
                && !n.name.starts_with("Zoom · ")
                && n.actions.iter().any(|s| s == "invoke")
        }))
    }

    pub(crate) fn has_counter(&self) -> bool {
        matches!(&self.probe, Probe::Point(h) if !matches!(h.row,Counter::Uncounted(_)))
    }

    pub(crate) fn counter_delta(&self, v: &Observation) -> Option<i64> {
        if !self.fresh(v) || self.owner != key(&v.foreground) || self.title != key(&v.title) {
            return None;
        }
        let Probe::Point(hit) = &self.probe else {
            return None;
        };
        let (_, name) = hit.control?;
        if key(parts(self.reacquire(v)?).0) != name {
            return None;
        }
        let Counter::Known(id, before) = hit.row else {
            return None;
        };
        let Counter::Known(now, after) = counter(v, hit.area) else {
            return None;
        };
        (id == now).then_some(after - before)
    }

    // A window change or altered pixels alone must never confirm a counter.
    pub(crate) fn confirmed(&self, v: &Observation) -> bool {
        if !self.fresh(v) {
            return false;
        }
        if let Probe::Launch(wanted) = self.probe {
            let Some(label) = v
                .nodes
                .iter()
                .find(|n| n.r#ref == "surface")
                .and_then(|n| n.name.strip_prefix("Desktop · "))
            else {
                return false;
            };
            return self.owner != key(&v.foreground)
                && [label, label.split(" · ").next().unwrap_or_default()]
                    .into_iter()
                    .any(|name| !name.is_empty() && key(name.to_lowercase()) == wanted);
        }
        if self.owner != key(&v.foreground) || self.title != key(&v.title) {
            return false;
        }
        if self.has_counter() {
            return self.counter_delta(v) == Some(1);
        }
        let Probe::Point(hit) = &self.probe else {
            return false;
        };
        let Some(node) = self.reacquire(v) else {
            return false;
        };
        let (stem, state) = parts(node);
        let Some((_, name)) = hit.control else {
            return false;
        };
        name == key(stem)
            && matches!(
                state.to_ascii_lowercase().as_str(),
                "expanded"
                    | "collapsed"
                    | "selected"
                    | "selected,expanded"
                    | "selected,collapsed"
                    | "checked"
                    | "unchecked"
            )
            && key(state) != hit.state
            && hit.row == counter(v, hit.area)
    }

    // Wider than confirmed(): allow a model to corroborate a navigation,
    // changed label or local visual result with its own goal-specific check.
    pub(crate) fn changed(&self, v: &Observation) -> bool {
        if self.confirmed(v) {
            return true;
        }
        if !self.fresh(v)
            || self.has_counter()
            || self.owner != key(&v.foreground)
            || matches!(self.probe, Probe::None | Probe::Launch(_))
        {
            return false;
        }
        if self.title != key(&v.title) || self.mode != key(&v.state) {
            return true;
        }
        match &self.probe {
            Probe::Keyboard(old) => selection(v).is_some_and(|now| Some(now) != *old),
            Probe::Point(hit) => {
                if hit.row != counter(v, hit.area) {
                    return false;
                }
                if let Some(n) = self.reacquire(v)
                    && let Some((_, prior)) = hit.control
                    && prior != key(parts(n).0)
                {
                    return true;
                }
                hit.patch.as_ref().is_some_and(|old| {
                    patch(v, hit.area).is_some_and(|new| {
                        old.iter().zip(new).filter(|(a, b)| **a != *b).count() >= 4
                    })
                })
            }
            _ => false,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn control(name: &str, y: i64) -> Node {
        Node {
            r#ref: format!("t{y}"),
            role: "Button".into(),
            name: name.into(),
            actions: vec!["invoke".into()],
            bounds: vec![88, y, 32, 20],
            ..Default::default()
        }
    }
    fn row(name: &str, x: i64, y: i64) -> Node {
        Node {
            role: "Text".into(),
            name: format!("RowLabel · {name}"),
            bounds: vec![x, y, 30, 20],
            ..Default::default()
        }
    }
    fn view() -> Observation {
        Observation {
            id: "one".into(),
            width: 128,
            height: 96,
            title: "List".into(),
            foreground: "fg".into(),
            state: "normal".into(),
            nodes: vec![control("Button · Go", 12), control("Button · Go", 58)],
            ..Default::default()
        }
    }
    fn press() -> Action {
        Action {
            kind: "invoke".into(),
            r#ref: "t12".into(),
            ..Default::default()
        }
    }
    fn fresh(v: &Observation) -> Observation {
        let mut new = v.clone();
        new.id = "two".into();
        for (k, n) in new.nodes.iter_mut().enumerate() {
            n.r#ref = format!("updated-{k}");
        }
        new
    }
    #[test]
    fn local_count_requires_explicit_unit_and_stable_row() {
        let mut v = view();
        v.nodes.extend([
            row("北部", 2, 12),
            row("已处理 4 次", 36, 12),
            row("已处理 0 次", 36, 58),
        ]);
        let e = Evidence::capture(&v, &press());
        assert!(e.has_counter());
        let mut n = fresh(&v);
        n.nodes[4] = row("已处理 1 次", 36, 58);
        assert_eq!(e.counter_delta(&n), Some(0));
        assert!(!e.changed(&n));
        n.nodes.remove(3);
        assert_eq!(e.counter_delta(&n), None);
        assert!(!e.changed(&n));
        n.nodes.push(row("已处理 6 次", 36, 12));
        assert_eq!(e.counter_delta(&n), Some(2));
        assert!(!e.confirmed(&n));
        n.nodes[4] = row("已处理 5 次", 36, 12);
        n.nodes.reverse();
        assert_eq!(e.counter_delta(&n), Some(1));
        assert!(e.confirmed(&n));
        n.nodes[2] = row("南部", 2, 12);
        assert_eq!(e.counter_delta(&n), None);
        for label in [
            "第3组",
            "资料 007",
            "12:05",
            "2.0 次",
            "2/3 次",
            "编号 219-03",
            "￥12.50",
            "7 items",
            "7 个",
            "已选 2 项",
            "2 条",
            "item count 3",
        ] {
            assert!(count(label).is_none(), "{label}");
        }
        assert!(count("Counter 2").is_some());
    }

    #[test]
    fn two_counts_or_a_disappeared_target_do_not_supply_evidence() {
        let mut v = view();
        v.nodes
            .extend([row("计数 0", 4, 12), row("计数 2", 44, 12)]);
        let mut n = fresh(&v);
        n.nodes[3] = row("计数 3", 44, 12);
        let e = Evidence::capture(&v, &press());
        assert!(e.has_counter());
        assert_eq!(e.counter_delta(&n), None);
        v.nodes.remove(2);
        n.nodes.remove(2);
        let e = Evidence::capture(&v, &press());
        assert!(e.confirmed(&n));
        n.nodes.remove(0);
        assert!(!e.changed(&n));
    }

    #[test]
    fn uia_checks_same_owner_target_and_state_not_aliases() {
        let mut v = view();
        v.nodes[0].name = "TreeItem · Alpha".into();
        v.nodes[0].state = "collapsed".into();
        let e = Evidence::capture(&v, &press());
        let mut n = fresh(&v);
        assert!(!e.changed(&n));
        n.nodes[1].state = "selected".into();
        assert!(!e.changed(&n));
        n.nodes[0].state = "expanded".into();
        n.nodes[0].bounds[2] -= 1;
        assert!(!e.confirmed(&n));
        n.nodes[0].bounds[2] += 1;
        assert!(e.confirmed(&n));
        n.nodes.push(row("other", 12, 12));
        assert!(!e.changed(&n));
        n.nodes.pop();
        n.nodes[0].name = "TreeItem · Beta".into();
        assert!(!e.confirmed(&n));
        assert!(e.changed(&n));
        n.foreground = "other".into();
        assert!(!e.changed(&n));
        n.foreground = v.foreground.clone();
        n.id = v.id.clone();
        assert!(!e.changed(&n));
        n.id = "again".into();
        n.state = "restricted".into();
        assert!(!e.changed(&n));
    }

    fn picture(box_at: Option<Rect>) -> String {
        let mut rgb = vec![96; 128 * 96 * 3];
        if let Some([left, top, w, h]) = box_at {
            for y in top..top + h {
                for x in left..left + w {
                    rgb[(y * 128 + x) as usize * 3] = 246;
                }
            }
        }
        let mut bytes = Vec::new();
        let mut encoder = png::Encoder::new(&mut bytes, 128, 96);
        encoder.set_color(png::ColorType::Rgb);
        encoder.set_depth(png::BitDepth::Eight);
        encoder
            .write_header()
            .unwrap()
            .write_image_data(&rgb)
            .unwrap();
        STANDARD.encode(bytes)
    }

    #[test]
    fn unrelated_clock_repaint_and_counter_obstruction_cannot_confirm() {
        let mut v = view();
        v.image = picture(None);
        let e = Evidence::capture(&v, &press());
        let mut n = fresh(&v);
        n.image = picture(Some([83, 74, 42, 17]));
        assert!(!e.changed(&n));
        n.image = picture(Some([88, 12, 32, 20]));
        assert!(e.changed(&n));
        assert!(!e.confirmed(&n));
        v.nodes.push(row("已处理 1 次", 36, 12));
        let counted = Evidence::capture(&v, &press());
        assert!(!counted.changed(&n));
        let bytes = STANDARD.decode(&n.image).unwrap();
        n.image = STANDARD.encode(&bytes[..bytes.len() - 12]);
        assert!(!e.changed(&n));
        n.image = "iVBOR-not-a-PNG".into();
        assert!(!e.changed(&n));
    }

    #[test]
    fn hovering_over_a_button_is_not_a_confirmed_effect() {
        let mut v = view();
        v.image = picture(None);
        let e = Evidence::capture(&v, &press());
        let mut n = fresh(&v);
        n.image = picture(Some([88, 12, 32, 20]));
        n.nodes[0].state = "hovered".into();
        assert!(!e.confirmed(&n));
        v.nodes.push(row("计数 1", 12, 12));
        v.nodes[1].bounds = vec![49, 12, 27, 20];
        let e = Evidence::capture(&v, &press());
        let mut n = fresh(&v);
        n.nodes[2] = row("计数 2", 12, 12);
        assert_eq!(e.counter_delta(&n), None);
        assert!(!e.confirmed(&n));
    }

    #[test]
    fn coordinate_only_and_keyboard_have_separate_rules() {
        let mut v = view();
        v.image = picture(None);
        let a = Action {
            kind: "click".into(),
            x: 25,
            y: 26,
            ..Default::default()
        };
        let click = Evidence::capture(&v, &a);
        let key = Evidence::capture(
            &v,
            &Action {
                kind: "press".into(),
                ..Default::default()
            },
        );
        let mut n = fresh(&v);
        n.image = picture(Some([8, 8, 32, 32]));
        assert!(click.changed(&n));
        assert!(!key.changed(&n));
        n.nodes[1].state = "selected".into();
        assert!(key.changed(&n));
    }

    #[test]
    fn focus_requires_both_a_transition_and_the_requested_name() {
        let mut v = view();
        v.nodes[0].name = "Focus · Tool · Work".into();
        v.nodes[0].bounds.clear();
        let e = Evidence::capture(&v, &press());
        let mut n = fresh(&v);
        n.nodes[0].r#ref = "surface".into();
        n.nodes[0].name = "Desktop · Tool · Work".into();
        assert!(!e.changed(&n));
        n.foreground = "new".into();
        assert!(e.confirmed(&n));
        n.nodes[0].name = "Desktop · Tool · Another".into();
        assert!(!e.changed(&n));
        v.nodes[0].name = "Open · Tool".into();
        assert!(Evidence::capture(&v, &press()).confirmed(&n));
    }
}

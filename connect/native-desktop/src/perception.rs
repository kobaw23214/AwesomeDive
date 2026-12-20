//! One local desktop epoch. Pixel selection has no authority over actions.
//! Motion probes are short-lived and wiped on release.
use std::collections::VecDeque;
use std::hash::{DefaultHasher, Hash, Hasher};

pub(crate) const TILE: usize = 64;
pub(crate) const MAX_HINTS: usize = 64;
const MAX_SIDE: u32 = 16_384;
const MAX_PIXELS: u64 = 16_777_216;
const MAX_CYCLE: usize = 4;
// At most 2 MiB of extra observations, even for full-screen video.
const MAX_PROBES: usize = 128;
// Deferred UIA state hints can provide evidence about the immediately
// preceding motion sample. Never carry it across a focus or layout change.
const PRIOR_MS: u64 = 170;
const MAX_PRIOR: usize = 16;
const STABLE_RUNS: u32 = 4;
const HISTORY: usize = MAX_CYCLE * 3;
const MIN_BURST: u8 = 5;
const FAST_MS: u64 = 180;
const HOT_SAMPLE_MS: u64 = 300;
const FOCUS_MS: u64 = 2_000;
const HINT_MS: u64 = 300;
const SETTLE_MS: u64 = 160;
const HISTORY_MS: u64 = 4_000;
const COALESCE_MS: u64 = 120;

// Orthogonal reasons can all hold for the same selected frame.
pub(crate) const INITIAL: u32 = 1;
pub(crate) const NOVEL: u32 = 2;
pub(crate) const ATTENTION: u32 = 4;
pub(crate) const EVENT: u32 = 8;
pub(crate) const TRANSIENT: u32 = 16;
pub(crate) const SETTLED: u32 = 32;
pub(crate) const HOT_SAMPLE: u32 = 64;
pub(crate) const INTERRUPT: u32 = 128;
pub(crate) const PRIOR: u32 = 256;

// Absolute physical pixels. A missing rectangle (0, 0 dimensions) is a
// non-spatial hint; an offscreen rectangle has no effect on this surface.
#[derive(Clone, Copy, Default, Debug, Eq, PartialEq)]
#[repr(C)]
pub(crate) struct Hint {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
    pub kind: u32,
}
const _: () = assert!(size_of::<Hint>() == 20);

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) struct Bounds {
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
}

impl Bounds {
    fn tiles(self, rect: Hint) -> Option<(usize, usize, usize, usize)> {
        let along = |start: i32, len: i32, origin: i32, limit: u32| {
            let lo = i64::from(start) - i64::from(origin);
            let hi = (lo + i64::from(len)).min(i64::from(limit));
            let lo = lo.max(0);
            (hi > lo).then(|| (lo as usize / TILE, (hi as usize).div_ceil(TILE)))
        };
        let (left, right) = along(rect.x, rect.width, self.x, self.width)?;
        let (top, bottom) = along(rect.y, rect.height, self.y, self.height)?;
        Some((left, top, right, bottom))
    }
}

#[derive(Default, Clone, Copy)]
struct State {
    hash: u64,
    at: u64,
}

// A badge or label can stay fixed inside an otherwise noisy tile. Track
// consecutive equal RGB values only in a bounded set of busy tiles. The
// unused high byte counts observations. Never retain more than one sample.
#[derive(Clone)]
struct MotionProbe(Box<[u32]>);
impl MotionProbe {
    fn update(
        &mut self,
        pixels: &[u32],
        stride: usize,
        x: usize,
        y: usize,
        w: usize,
        h: usize,
    ) -> bool {
        let mut novel = false;
        for row in 0..h {
            let start = (y + row) * stride + x;
            for (old, new) in self.0[row * w..(row + 1) * w]
                .iter_mut()
                .zip(&pixels[start..start + w])
            {
                let rgb = *new & 0xffffff;
                let runs = *old >> 24;
                if rgb != *old & 0xffffff {
                    novel |= runs >= STABLE_RUNS;
                    *old = rgb | (1 << 24);
                } else if runs < STABLE_RUNS {
                    *old += 1 << 24;
                }
            }
        }
        novel
    }
}
impl Drop for MotionProbe {
    fn drop(&mut self) {
        for v in &mut self.0 {
            // SAFETY: no references to the owned pixels escape the probe.
            unsafe {
                std::ptr::write_volatile(v, 0);
            }
        }
    }
}

#[derive(Default, Clone)]
struct Block {
    probe: Option<MotionProbe>,
    // Only rapidly changing target tiles need the second level. Unlike
    // pixel probes these 16x16 cells hold fingerprints and clocks, not RGB.
    detail: Option<Box<Detail>>,
    // Run-length history: an idle screen never displaces a learned pattern.
    history: [State; HISTORY],
    used: usize,
    period: usize,
    rapid: u8,
    last_kept: u64,
    pending: bool,
    attention_until: u64,
}

const CELL: usize = 16;
#[derive(Clone, Default)]
struct Detail {
    cells: [State; 16],
    seeded: bool,
}

impl Detail {
    // A quiet label inside a scrolling tile must not wait for a motion
    // deadline. One event spanning several cells still wakes the window
    // once. The larger pixel probe (if available) also catches changes
    // INSIDE a cell that never went quiet.
    fn observe(&mut self, pixels: &[u32], stride: usize, r: Patch, now: u64) -> bool {
        let mut wake = false;
        for dy in (0..r.h).step_by(CELL) {
            for dx in (0..r.w).step_by(CELL) {
                let cell = &mut self.cells[(dy / CELL) * 4 + dx / CELL];
                let hash = fingerprint(
                    pixels,
                    stride,
                    r.x + dx,
                    r.y + dy,
                    (r.w - dx).min(CELL),
                    (r.h - dy).min(CELL),
                );
                if !self.seeded || hash != cell.hash {
                    wake |= self.seeded && now.saturating_sub(cell.at) > FAST_MS;
                    *cell = State { hash, at: now };
                }
            }
        }
        self.seeded = true;
        wake
    }
}

#[derive(Clone, Copy)]
struct Patch {
    x: usize,
    y: usize,
    w: usize,
    h: usize,
}

impl Patch {
    fn clip(self, r: Self) -> Option<Self> {
        let (x, y) = (self.x.max(r.x), self.y.max(r.y));
        let (right, bottom) = (
            (self.x + self.w).min(r.x + r.w),
            (self.y + self.h).min(r.y + r.h),
        );
        if right <= x || bottom <= y {
            return None;
        }
        Some(Self {
            x,
            y,
            w: right - x,
            h: bottom - y,
        })
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Change {
    Still,
    Fresh,
    Repeating,
    Motion,
    FollowUp,
    Highlight,
}

impl Block {
    fn learn(&self) -> usize {
        // Distinct runs only. Require three complete cycles, not simply a
        // frequent area. Matching the order matters as much as the hashes.
        for n in 2..=MAX_CYCLE {
            if self.used >= n * 3
                && (0..n * 2).all(|i| self.history[i].hash == self.history[i + n].hash)
                && (0..n * 2 - 1).all(|i| {
                    let duration = |j: usize| self.history[j].at - self.history[j + 1].at;
                    let previous = duration(i + n);
                    duration(i).abs_diff(previous) <= (previous / 2).max(90)
                })
            {
                return n;
            }
        }
        0
    }

    fn observe(&mut self, hash: u64, now: u64, motion_allowed: bool) -> (Change, u32) {
        let previous = self.history[0];
        let age = now - previous.at;
        let attention = now < self.attention_until;
        if self.used > 0 && previous.hash == hash {
            if self.pending && age >= SETTLE_MS {
                self.pending = false;
                self.last_kept = now;
                return (Change::FollowUp, SETTLED);
            }
            // A learned oscillation that stopped is also useful evidence.
            if self.period > 0 && age > self.expected_duration().saturating_mul(2).max(SETTLE_MS) {
                self.period = 0;
                self.used = 1;
                self.rapid = 0;
                return (Change::FollowUp, SETTLED);
            }
            return (Change::Still, 0);
        }
        // When a familiar transition arrives with a different cadence, e.g.
        // after a loading indicator pauses, do not treat it as background.
        let interrupted = self.period != 0
            && (self.history[self.period - 1].hash != hash
                || self.expected_duration().abs_diff(age) > (self.expected_duration() / 2).max(90));
        if interrupted {
            self.used = 0;
            self.period = 0;
        }
        if age > HISTORY_MS {
            self.used = 0;
            self.period = 0;
        }
        self.rapid = if self.used > 0 && age <= FAST_MS {
            self.rapid.saturating_add(1)
        } else {
            0
        };
        self.history.copy_within(..HISTORY - 1, 1);
        self.history[0] = State { hash, at: now };
        self.used = (self.used + 1).min(HISTORY);
        self.period = self.learn();
        if attention || interrupted {
            self.pending = false;
            self.rapid = 0;
            self.last_kept = now;
            return if attention {
                (Change::Highlight, ATTENTION)
            } else {
                (Change::Fresh, TRANSIENT)
            };
        }
        if self.period != 0 {
            self.pending = false;
            return (Change::Repeating, 0);
        }
        if self.rapid >= MIN_BURST && (!motion_allowed || now - self.last_kept < HOT_SAMPLE_MS) {
            self.pending = true;
            return (Change::Motion, 0);
        }
        self.pending = false;
        self.last_kept = now;
        if self.rapid >= MIN_BURST {
            (Change::Motion, HOT_SAMPLE)
        } else {
            (Change::Fresh, NOVEL)
        }
    }

    fn expected_duration(&self) -> u64 {
        // The prior occurrence of this state and its following transition.
        self.history[self.period - 1].at - self.history[self.period].at
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub(crate) struct Region {
    // Absolute, clipped physical rectangle for a future crop consumer.
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub tiles: u32,
}

// A borrowed previous tile is visual evidence only, not the latest frame.
// Moving the probe here keeps the private data under the same wipe policy.
pub(crate) struct EarlierTile {
    pub area: Region,
    pub at: u64,
    probe: MotionProbe,
}
impl EarlierTile {
    pub fn pixels(&self) -> &[u32] {
        &self.probe.0
    }
}
#[derive(Default, Clone, Copy, Debug)]
#[repr(C)]
pub(crate) struct Report {
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub cols: u32,
    pub rows: u32,
    pub reason: u32,
    pub changed: u32,
    pub repeating: u32,
    pub motion: u32,
    pub attention: u32,
    pub events: u32,
    pub regions: u32,
    pub largest: u32,
    pub prior: u32,
}
const _: () = assert!(size_of::<Report>() == 60);

pub(crate) struct Frame<'a> {
    pub report: Report,
    pub map: &'a [u8],
    pub regions: &'a [Region],
    // Valid only until the next acquisition. A frame can be selected solely
    // because UIA changed; an old action can never use this as a fresh view.
    pub selected: Option<&'a [u32]>,
    pub prior: &'a [EarlierTile],
}

pub(crate) struct Selector {
    bounds: Bounds,
    cols: usize,
    rows: usize,
    blocks: Vec<Block>,
    map: Vec<u8>,
    visited: Vec<bool>,
    stack: Vec<usize>,
    regions: Vec<Region>,
    prior: Vec<EarlierTile>,
    last: Option<u64>,
    recent: VecDeque<(Hint, u64)>,
    motion_due: u64,
    target: Option<Patch>,
    probes: usize,
    pending_events: u32,
    event_due: u64,
}

impl Selector {
    pub fn new(bounds: Bounds) -> Option<Self> {
        let Bounds {
            x,
            y,
            width,
            height,
        } = bounds;
        if width == 0
            || height == 0
            || width > MAX_SIDE
            || height > MAX_SIDE
            || u64::from(width) * u64::from(height) > MAX_PIXELS
        {
            return None;
        }
        x.checked_add(width as i32)?;
        y.checked_add(height as i32)?;
        let cols = (width as usize).div_ceil(TILE);
        let rows = (height as usize).div_ceil(TILE);
        let len = cols * rows;
        Some(Self {
            bounds,
            cols,
            rows,
            blocks: vec![Block::default(); len],
            map: vec![0; len],
            visited: vec![false; len],
            stack: Vec::new(),
            regions: Vec::new(),
            prior: Vec::new(),
            last: None,
            recent: VecDeque::with_capacity(MAX_HINTS),
            motion_due: 0,
            target: None,
            probes: 0,
            pending_events: 0,
            event_due: 0,
        })
    }

    // Installed once per authorized foreground capture. This is only a
    // filter on local observations; it cannot grant access to pixels.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub(crate) fn bind_target(&mut self, rect: Bounds) -> bool {
        if self.last.is_some() || self.target.is_some() || rect.width == 0 || rect.height == 0 {
            return false;
        }
        let b = self.bounds;
        let left = (i64::from(rect.x) - i64::from(b.x)).max(0);
        let top = (i64::from(rect.y) - i64::from(b.y)).max(0);
        let right =
            (i64::from(rect.x) + i64::from(rect.width) - i64::from(b.x)).min(i64::from(b.width));
        let bottom =
            (i64::from(rect.y) + i64::from(rect.height) - i64::from(b.y)).min(i64::from(b.height));
        if left >= right || top >= bottom {
            return false;
        }
        self.target = Some(Patch {
            x: left as usize,
            y: top as usize,
            w: (right - left) as usize,
            h: (bottom - top) as usize,
        });
        true
    }

    fn patch(&self, index: usize) -> Option<Patch> {
        let (x, y) = (index % self.cols * TILE, index / self.cols * TILE);
        let tile = Patch {
            x,
            y,
            w: TILE.min(self.bounds.width as usize - x),
            h: TILE.min(self.bounds.height as usize - y),
        };
        self.target.map_or(Some(tile), |t| tile.clip(t))
    }

    fn hints(&mut self, now: u64, hints: &[Hint], report: &mut Report) {
        if now >= self.event_due {
            report.reason |= self.pending_events;
            self.pending_events = 0;
        }
        self.prior.clear();
        if hints.iter().any(|h| h.kind != 2) {
            for block in &mut self.blocks {
                block.probe = None;
                block.detail = None;
            }
            self.probes = 0;
        }
        // Merge the entire batch, including new popups and the latest focus.
        if hints.iter().any(|h| h.kind == 1 || h.kind == 4) {
            for b in &mut self.blocks {
                b.attention_until = 0;
            }
        }
        while self
            .recent
            .front()
            .is_some_and(|(_, at)| now - *at >= COALESCE_MS)
        {
            self.recent.pop_front();
        }
        for &h in hints {
            let range = self.bounds.tiles(h);
            if range.is_none() && h.width > 0 {
                continue;
            }
            report.events += 1;
            if h.kind >= 4 {
                // Never debounce an interrupt, even with identical geometry.
                report.reason |= INTERRUPT | EVENT;
            } else if let Some((_, at)) = self.recent.iter().find(|(e, _)| *e == h) {
                let due = at.saturating_add(COALESCE_MS);
                if self.pending_events == 0 || due < self.event_due {
                    self.event_due = due;
                }
                self.pending_events |= EVENT;
            } else {
                report.reason |= EVENT;
                if self.recent.len() >= MAX_HINTS {
                    self.recent.pop_front();
                }
                self.recent.push_back((h, now));
            }
            if let Some((left, top, right, bottom)) = range {
                // UIA roots can report their entire parent on any scroll.
                // Keep the event without promoting the whole desktop.
                if h.kind == 3 && (right - left) * (bottom - top) * 4 > self.blocks.len() {
                    continue;
                }
                for y in top..bottom {
                    for x in left..right {
                        let i = y * self.cols + x;
                        let Some(patch) = self.patch(i) else { continue };
                        let block = &mut self.blocks[i];
                        if h.kind == 2
                            && block.pending
                            && self.prior.len() < MAX_PRIOR
                            && now - block.history[0].at <= PRIOR_MS
                            && let Some(mut probe) = block.probe.take()
                        {
                            self.probes -= 1;
                            for v in &mut probe.0 {
                                *v &= 0xffffff;
                            }
                            self.prior.push(EarlierTile {
                                area: Region {
                                    x: self.bounds.x + patch.x as i32,
                                    y: self.bounds.y + patch.y as i32,
                                    width: patch.w as u32,
                                    height: patch.h as u32,
                                    tiles: 1,
                                },
                                at: block.history[0].at,
                                probe,
                            });
                            report.reason |= EVENT | PRIOR;
                            report.prior += 1;
                        }
                        let ttl = if h.kind == 1 { FOCUS_MS } else { HINT_MS };
                        block.attention_until = block.attention_until.max(now.saturating_add(ttl));
                        self.map[i] = 5;
                    }
                }
            }
        }
    }

    // The replay harness supplies raw images without DXGI metadata.
    #[allow(dead_code)]
    pub fn sample<'a>(
        &'a mut self,
        pixels: &'a [u32],
        now: u64,
        updated: bool,
        hints: &[Hint],
    ) -> Option<Frame<'a>> {
        self.sample_dirty(pixels, now, updated, hints, None)
    }

    pub fn sample_dirty<'a>(
        &'a mut self,
        pixels: &'a [u32],
        now: u64,
        updated: bool,
        hints: &[Hint],
        dirty: Option<&[u8]>,
    ) -> Option<Frame<'a>> {
        let dirty = dirty.filter(|m| m.len() == self.blocks.len() && m.contains(&1));
        let b = self.bounds;
        if pixels.len() != b.width as usize * b.height as usize
            || self.last.is_some_and(|t| now < t)
            || hints.len() > MAX_HINTS
            || hints.iter().any(|h| {
                !(1..=5).contains(&h.kind)
                    || h.width < 0
                    || h.height < 0
                    || (h.width == 0) != (h.height == 0)
            })
        {
            return None;
        }
        let first = self.last.is_none();
        self.last = Some(now);
        let mut report = Report {
            x: b.x,
            y: b.y,
            width: b.width,
            height: b.height,
            cols: self.cols as u32,
            rows: self.rows as u32,
            ..Default::default()
        };
        self.map.fill(0);
        self.hints(now, hints, &mut report);
        let stride = b.width as usize;
        for index in 0..self.blocks.len() {
            let Some(patch) = self.patch(index) else {
                continue;
            };
            let Patch {
                x,
                y,
                w: width,
                h: height,
            } = patch;
            let block = &mut self.blocks[index];
            // An idle DXGI poll still advances settling and receives UIA events.
            let hash = if first || (updated && dirty.is_none_or(|m| m[index] != 0)) {
                fingerprint(pixels, stride, x, y, width, height)
            } else {
                block.history[0].hash
            };
            // Unbound diagnostic lab preserves its global budget. In an
            // authorized window each block has its own last_kept deadline.
            let (change, mut reason) =
                block.observe(hash, now, self.target.is_some() || now >= self.motion_due);
            if change == Change::Motion {
                if block.probe.is_none() && self.probes < MAX_PROBES {
                    block.probe = Some(MotionProbe(vec![0; width * height].into_boxed_slice()));
                    self.probes += 1;
                }
                // Pixel probes already detect finer changes. Use 16x16
                // cells as a bounded overflow tier. Keep them active until
                // the burst ends if a pixel probe later becomes available.
                let mut detail = false;
                if self.target.is_some() && (block.probe.is_none() || block.detail.is_some()) {
                    detail = block
                        .detail
                        .get_or_insert_with(Box::default)
                        .observe(pixels, stride, patch, now);
                }
                let transient = block
                    .probe
                    .as_mut()
                    .is_some_and(|probe| probe.update(pixels, stride, x, y, width, height));
                if detail || transient {
                    reason |= TRANSIENT;
                    block.pending = false;
                    block.last_kept = now;
                }
            } else if change != Change::Still || now - block.history[0].at >= SETTLE_MS {
                block.detail = None;
                if block.probe.take().is_some() {
                    self.probes -= 1;
                }
            }
            if !matches!(change, Change::Still | Change::FollowUp) {
                report.changed += 1;
            }
            if block.attention_until > now {
                report.attention += 1;
            }
            if !first {
                report.reason |= reason
            }
            let label = match change {
                Change::Still if block.attention_until > now => 9,
                Change::Still if block.period > 0 => 8,
                Change::Still => 0,
                Change::Fresh => 1,
                Change::Repeating => 2,
                Change::Motion if reason & TRANSIENT != 0 => 1,
                Change::Motion if reason != 0 => 7,
                Change::Motion => 3,
                Change::Highlight => 4,
                Change::FollowUp => 6,
            };
            if self.map[index] != 5 {
                self.map[index] = label;
            }
            if change == Change::Repeating || (change == Change::Still && block.period != 0) {
                report.repeating += 1;
            }
            if change == Change::Motion {
                report.motion += 1;
            }
        }
        if first {
            report.reason |= INITIAL;
        }
        if report.reason != 0 {
            self.pending_events = 0;
        }
        if self.target.is_none() && report.reason & HOT_SAMPLE != 0 {
            self.motion_due = now.saturating_add(HOT_SAMPLE_MS);
        }
        if self.target.is_some() && report.reason & HOT_SAMPLE != 0 {
            self.join_motion();
        }
        self.group();
        report.regions = self.regions.len() as u32;
        report.largest = self.regions.iter().map(|r| r.tiles).max().unwrap_or(0);
        Some(Frame {
            report,
            map: &self.map,
            regions: &self.regions,
            prior: &self.prior,
            selected: (report.reason != 0).then_some(pixels),
        })
    }

    // One scroll can cross tiles whose motion clocks started on
    // different ticks. Only attach adjacent moving tiles to a due sample
    // when the last three changes agree. Never postpone their own deadlines
    // or consume a pending stop, hint or transient. This merges the damage
    // description of an already requested window read, not its permissions.
    fn join_motion(&mut self) {
        self.stack
            .extend((0..self.map.len()).filter(|&i| self.map[i] == 7));
        while let Some(i) = self.stack.pop() {
            let x = i % self.cols;
            let n = self.map.len();
            let mut extend = |j: usize| {
                if self.map[j] != 3 {
                    return;
                }
                let (a, b) = (&self.blocks[i], &self.blocks[j]);
                if a.used >= 3 && b.used >= 3 && (0..3).all(|k| a.history[k].at == b.history[k].at)
                {
                    self.map[j] = 7;
                    self.stack.push(j);
                }
            };
            if x > 0 {
                extend(i - 1)
            }
            if x + 1 < self.cols {
                extend(i + 1)
            }
            if i >= self.cols {
                extend(i - self.cols)
            }
            if i + self.cols < n {
                extend(i + self.cols)
            }
        }
    }

    fn group(&mut self) {
        // Four-connected components, so a diagonal gap does not join controls.
        // Coalesced animation and throttled motion cannot bridge two targets.
        self.regions.clear();
        self.visited.fill(false);
        for start in 0..self.map.len() {
            if self.visited[start] || !evidence(self.map[start]) {
                continue;
            }
            let (mut x0, mut y0) = (self.cols, self.rows);
            let (mut x1, mut y1, mut count) = (0, 0, 0u32);
            self.stack.push(start);
            self.visited[start] = true;
            while let Some(i) = self.stack.pop() {
                let (x, y) = (i % self.cols, i / self.cols);
                x0 = x0.min(x);
                y0 = y0.min(y);
                x1 = x1.max(x + 1);
                y1 = y1.max(y + 1);
                count += 1;
                let mut visit = |j: usize| {
                    // Distinct rhythms touching at an edge are independent
                    // motion groups. Keep ordinary UI evidence four-connected.
                    let coherent = self.target.is_none()
                        || self.map[i] != 7 && self.map[j] != 7
                        || self.map[i] == 7
                            && self.map[j] == 7
                            && (0..3).all(|k| {
                                self.blocks[i].history[k].at == self.blocks[j].history[k].at
                            });
                    if !self.visited[j] && evidence(self.map[j]) && coherent {
                        self.visited[j] = true;
                        self.stack.push(j)
                    }
                };
                if x > 0 {
                    visit(i - 1)
                }
                if x + 1 < self.cols {
                    visit(i + 1)
                }
                if y > 0 {
                    visit(i - self.cols)
                }
                if y + 1 < self.rows {
                    visit(i + self.cols)
                }
            }
            let a = self.patch(y0 * self.cols + x0).unwrap();
            let b = self.patch((y1 - 1) * self.cols + x1 - 1).unwrap();
            self.regions.push(Region {
                x: self.bounds.x + a.x as i32,
                y: self.bounds.y + a.y as i32,
                width: (b.x + b.w - a.x) as u32,
                height: (b.y + b.h - a.y) as u32,
                tiles: count,
            });
        }
    }
}

fn evidence(label: u8) -> bool {
    matches!(label, 1 | 4..=7)
}

fn fingerprint(pixels: &[u32], stride: usize, x: usize, y: usize, w: usize, h: usize) -> u64 {
    let mut state = DefaultHasher::new();
    let mut row = [0u32; TILE];
    for j in y..y + h {
        let start = j * stride + x;
        for (d, s) in row[..w].iter_mut().zip(&pixels[start..start + w]) {
            *d = s & 0x00ff_ffff;
        }
        row[..w].hash(&mut state);
    }
    state.finish()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn selector(w: u32, h: u32) -> Selector {
        Selector::new(Bounds {
            x: -128,
            y: -64,
            width: w,
            height: h,
        })
        .unwrap()
    }
    fn hint(kind: u32, x: i32) -> Hint {
        Hint {
            x,
            y: -60,
            width: 8,
            height: 9,
            kind,
        }
    }
    fn repeating(s: &mut Selector, p: &mut [u32]) {
        for i in 0..12 {
            p[0] = (i % 2) as u32;
            let f = s.sample(p, i * 300, true, &[]).unwrap();
            if i >= 5 {
                assert!(f.selected.is_none(), "cycle remained noisy at {i}");
                assert_eq!(f.report.repeating, 1);
            }
        }
    }

    #[test]
    fn target_edges_exclude_foreign_damage_and_preserve_subpixel_changes() {
        let mut s = selector(192, 64);
        let target = Bounds {
            x: -96,
            y: -63,
            width: 72,
            height: 28,
        };
        assert!(s.bind_target(target));
        assert!(!s.bind_target(target));
        let mut pixels = vec![0; 192 * 64];
        let f = s.sample(&pixels, 0, true, &[]).unwrap();
        assert_eq!(
            f.regions,
            &[Region {
                x: -96,
                y: -63,
                width: 72,
                height: 28,
                tiles: 2
            }]
        );
        pixels[192 + 31] = 1;
        assert!(s.sample(&pixels, 83, true, &[]).unwrap().selected.is_none());
        pixels[192 + 32] = 1;
        assert!(
            s.sample(&pixels, 166, true, &[])
                .unwrap()
                .selected
                .is_some()
        );
        pixels[192 + 103] = 1;
        assert!(
            s.sample(&pixels, 249, true, &[])
                .unwrap()
                .selected
                .is_some()
        );
        pixels[192 + 104] = 1;
        assert!(
            s.sample(&pixels, 332, true, &[])
                .unwrap()
                .selected
                .is_none()
        );
    }

    #[test]
    fn coherent_motion_merges_without_moving_independent_clocks() {
        let mut s = selector(320, 64);
        assert!(s.bind_target(s.bounds));
        s.map.copy_from_slice(&[7, 3, 7, 3, 2]);
        for b in &mut s.blocks {
            b.used = 6;
            b.pending = true;
            b.last_kept = 140;
            for k in 0..3 {
                b.history[k].at = 800 - k as u64 * 83;
            }
        }
        s.blocks[3].history[2].at -= 83;
        s.join_motion();
        s.group();
        assert_eq!(s.map, &[7, 7, 7, 3, 2]);
        assert_eq!(s.regions.len(), 1);
        assert_eq!(s.regions[0].width, 192);
        assert!(s.blocks[1].pending && s.blocks[1].last_kept == 140);
    }

    #[test]
    fn local_clocks_do_not_starve_a_staggered_region() {
        let mut s = selector(128, 64);
        assert!(s.bind_target(s.bounds));
        let mut pixels = vec![0; 128 * 64];
        let mut hits = [0; 2];
        for i in 0..240 {
            let k = i % 2;
            pixels[k * 64] = i as u32;
            let f = s.sample(&pixels, i as u64 * 83, true, &[]).unwrap();
            if i >= 40 && evidence(f.map[k]) {
                hits[k] += 1;
            }
        }
        assert_eq!(hits, [50, 50]);
    }

    #[test]
    fn unprobed_quiet_cell_detects_new_detail_and_trailing_edge() {
        let mut s = selector(129 * 64, 64);
        assert!(s.bind_target(s.bounds));
        let mut pixels = vec![0; 129 * 64 * 64];
        for i in 1..20 {
            for x in 0..129 {
                pixels[x * 64] = i;
            }
            if i == 16 {
                pixels[128 * 64 + 39] = 1;
            }
            let f = s.sample(&pixels, u64::from(i) * 83, true, &[]).unwrap();
            if i == 16 {
                assert_eq!(f.map[128], 1);
            }
        }
        assert!(s.blocks[128].probe.is_none());
        let f = s.sample(&pixels, 2000, false, &[]).unwrap();
        assert_ne!(f.report.reason & SETTLED, 0);
        assert!(s.blocks[128].detail.is_none());
    }

    #[test]
    fn exact_first_frame_then_idle_even_with_alpha_noise() {
        let mut s = selector(65, 65);
        let mut p = vec![0; 65 * 65];
        let f = s.sample(&p, 0, true, &[]).unwrap();
        assert_eq!(f.report.reason, INITIAL);
        assert_eq!(f.selected.unwrap().len(), p.len());
        assert_eq!(f.report.changed, 4);
        assert_eq!(
            f.regions,
            [Region {
                x: -128,
                y: -64,
                width: 65,
                height: 65,
                tiles: 4
            }]
        );
        p.fill(0xff00_0000);
        let f = s.sample(&p, 200, true, &[]).unwrap();
        assert_eq!(f.report.changed, 0);
        assert!(f.selected.is_none());
        assert!(f.regions.is_empty());
        p[65 * 65 - 1] += 1;
        let f = s.sample(&p, 400, true, &[]).unwrap();
        assert_eq!(f.report.reason, NOVEL);
        assert_eq!(
            f.regions,
            [Region {
                x: -64,
                y: 0,
                width: 1,
                height: 1,
                tiles: 1
            }]
        );
        assert_eq!(f.selected.unwrap().last().unwrap() & 0xffffff, 1);
    }

    #[test]
    fn adjacent_and_diagonal_changes_group_separately() {
        let mut s = selector(200, 90);
        let mut p = vec![0; 18000];
        s.sample(&p, 0, true, &[]).unwrap();
        p[0] = 1;
        p[68] = 4;
        p[200 * 64 + 150] = 1;
        let f = s.sample(&p, 50, true, &[]).unwrap();
        assert_eq!(f.map, [1, 1, 0, 0, 0, 0, 1, 0]);
        assert_eq!(
            f.regions,
            [
                Region {
                    x: -128,
                    y: -64,
                    width: 128,
                    height: 64,
                    tiles: 2
                },
                Region {
                    x: 0,
                    y: 0,
                    width: 64,
                    height: 26,
                    tiles: 1
                }
            ]
        );
        assert_eq!(f.report.largest, 2);
    }

    #[test]
    fn short_novelty_in_periodic_region_and_elsewhere_survives() {
        for index in [0, 33, 65] {
            let mut s = selector(128, 1);
            let mut p = vec![0; 128];
            repeating(&mut s, &mut p);
            p[0] = 0;
            p[index] = 7;
            let f = s.sample(&p, 3600, true, &[]).unwrap();
            assert_eq!(f.selected.unwrap()[index], 7);
            assert_eq!(f.report.reason, if index < 64 { TRANSIENT } else { NOVEL });
            assert_eq!(f.regions.len(), 1);
            assert_eq!(f.regions[0].x, if index < 64 { -128 } else { -64 });
            p[index] = 0;
            assert!(s.sample(&p, 3690, true, &[]).unwrap().selected.is_some());
        }
    }

    #[test]
    fn a_stalled_oscillation_has_one_terminal_sample() {
        let mut s = selector(128, 1);
        let mut p = vec![0; 128];
        repeating(&mut s, &mut p);
        assert_eq!(s.sample(&p, 3810, false, &[]).unwrap().report.reason, 0);
        assert_eq!(
            s.sample(&p, 4000, false, &[]).unwrap().report.reason,
            SETTLED
        );
        assert_eq!(s.sample(&p, 4900, false, &[]).unwrap().report.reason, 0);
    }

    #[test]
    fn burst_throttles_locally_and_emits_trailing_evidence() {
        let mut s = selector(128, 1);
        let mut p = vec![0; 128];
        let mut selected = vec![];
        for i in 0..25 {
            p[0] = i;
            if i == 9 {
                p[127] = 2;
            }
            let f = s.sample(&p, u64::from(i) * 40, true, &[]).unwrap();
            if f.selected.is_some() {
                selected.push(i)
            }
            if i == 9 {
                assert_eq!(f.report.reason, NOVEL);
                assert_eq!(f.map, [3, 1]);
            }
        }
        assert_eq!(selected, [0, 1, 2, 3, 4, 9, 12, 20]);
        let f = s.sample(&p, 1200, false, &[]).unwrap();
        assert_eq!(f.report.reason, SETTLED);
        assert_eq!(f.selected.unwrap()[0], 24);
        assert!(s.sample(&p, 1500, false, &[]).unwrap().selected.is_none());
    }

    #[test]
    fn uia_coordinates_are_clipped_and_move_attention() {
        let mut s = selector(200, 64);
        let p = vec![0; 12800];
        s.sample(&p, 0, true, &[]).unwrap();
        let f = s.sample(&p, 10, false, &[hint(1, -131)]).unwrap();
        assert_eq!(f.map, [5, 0, 0, 0]);
        assert_eq!(f.report.attention, 1);
        let f = s.sample(&p, 50, false, &[hint(1, -2)]).unwrap();
        assert_eq!(f.map, [0, 5, 5, 0]);
        assert_eq!(f.report.attention, 2);
        assert_eq!(f.report.reason, EVENT);
        assert_eq!(f.report.changed, 0);
        assert_eq!(f.regions[0].x, -64);
        let f = s.sample(&p, 100, false, &[hint(2, i32::MAX)]).unwrap();
        assert!(f.selected.is_none());
        assert_eq!(f.report.events, 0);
        let f = s.sample(&p, 2080, false, &[]).unwrap();
        assert_eq!(f.report.attention, 0);
        for k in 2..=5 {
            let h = Hint {
                kind: k,
                ..Default::default()
            };
            let f = s.sample(&p, 3000, false, &[h]).unwrap();
            assert_eq!(f.report.reason, EVENT | if k >= 4 { INTERRUPT } else { 0 });
            assert_eq!(f.report.regions, 0);
        }
    }

    #[test]
    fn returning_focus_reactivates_a_known_animation() {
        let mut s = selector(128, 64);
        let mut p = vec![0; 8192];
        repeating(&mut s, &mut p);
        p[0] = 0;
        let f = s.sample(&p, 3600, true, &[hint(1, -128)]).unwrap();
        assert_eq!(f.report.reason, ATTENTION | EVENT);
        p[0] = 1;
        let f = s.sample(&p, 3900, true, &[]).unwrap();
        assert_eq!(f.report.reason, ATTENTION);
        p[0] = 0;
        let f = s.sample(&p, 4200, true, &[hint(1, -38)]).unwrap();
        assert_eq!(f.report.reason, EVENT);
        assert_eq!(f.map, [2, 5]);
    }

    #[test]
    fn duplicate_events_coalesce_and_a_second_change_is_not_lost() {
        let mut s = selector(200, 64);
        let p = vec![0; 12800];
        s.sample(&p, 0, true, &[]).unwrap();
        let event = [hint(2, -120)];
        assert_eq!(
            s.sample(&p, 20, false, &event).unwrap().report.reason,
            EVENT
        );
        assert_eq!(s.sample(&p, 30, false, &event).unwrap().report.reason, 0);
        assert_eq!(s.sample(&p, 150, false, &[]).unwrap().report.reason, EVENT);
        assert_eq!(s.sample(&p, 200, false, &[]).unwrap().report.reason, 0);
    }

    #[test]
    fn invalid_observations_do_not_advance_time_or_touch_state() {
        for (x, w, h) in [(0, 0, 20), (0, 16385, 2), (0, 8000, 8000), (i32::MAX, 1, 1)] {
            assert!(
                Selector::new(Bounds {
                    x,
                    y: 0,
                    width: w,
                    height: h
                })
                .is_none()
            )
        }
        let mut s = selector(1, 1);
        s.sample(&[1], 100, true, &[]).unwrap();
        assert!(s.sample(&[], 110, true, &[]).is_none());
        assert!(s.sample(&[1], 99, true, &[]).is_none());
        assert!(s.sample(&[1], 111, true, &[hint(9, 0)]).is_none());
        assert!(s.sample(&[1], 111, true, &[hint(1, 0); 65]).is_none());
        assert_eq!(s.sample(&[1], 101, true, &[]).unwrap().report.reason, 0);
    }

    #[test]
    fn same_batch_keeps_focus_and_popups_even_on_overflow() {
        let mut s = selector(320, 64);
        let p = vec![0; 320 * 64];
        let events = [
            hint(1, -126),
            hint(4, -40),
            hint(4, 8),
            Hint {
                x: -128,
                y: -64,
                width: 320,
                height: 64,
                kind: 3,
            },
            Hint {
                kind: 5,
                ..Default::default()
            },
        ];
        for t in [0, 10] {
            let f = s.sample(&p, t, t == 0, &events).unwrap();
            assert_eq!(f.report.attention, 3);
            assert_eq!(f.report.events, 5);
            assert_ne!(f.report.reason & INTERRUPT, 0);
            assert_eq!(&f.map[..3], &[5, 5, 5]);
        }
    }

    #[test]
    fn two_event_sources_cannot_defeat_duplicate_coalescing() {
        let mut s = selector(200, 64);
        let p = vec![0; 12800];
        let events = [hint(2, -120), hint(2, 20)];
        s.sample(&p, 0, true, &events).unwrap();
        assert!(s.sample(&p, 20, false, &events).unwrap().selected.is_none());
        assert!(s.sample(&p, 120, false, &[]).unwrap().selected.is_some());
    }

    #[test]
    fn changed_cadence_is_not_silenced() {
        let mut s = selector(1, 1);
        for (i, t) in [0, 300, 600, 900, 1200, 3000].into_iter().enumerate() {
            assert!(
                s.sample(&[(i % 2) as u32], t, true, &[])
                    .unwrap()
                    .selected
                    .is_some()
            );
        }
    }

    #[test]
    fn offset_motion_is_coalesced_across_regions() {
        let mut s = selector(4 * 64, 1);
        let mut p = vec![0; 256];
        let mut last = None;
        for i in 0..180 {
            p[(i % 4) * 64] += 1;
            let f = s.sample(&p, i as u64 * 30, true, &[]).unwrap();
            if f.report.reason & HOT_SAMPLE != 0 {
                if let Some(prev) = last {
                    assert!((i - prev) * 30 >= HOT_SAMPLE_MS as usize)
                }
                last = Some(i);
            }
        }
        assert!(last.is_some());
    }

    #[test]
    fn a_stable_detail_inside_a_busy_tile_bypasses_rate_limiting() {
        let mut s = selector(64, 1);
        let mut p = [1; 64];
        for i in 0..12 {
            p[0] = i;
            s.sample(&p, u64::from(i) * 40, true, &[]).unwrap();
        }
        assert_eq!(s.probes, 1);
        p[0] = 12;
        p[37] = 0x102;
        let f = s.sample(&p, 480, true, &[]).unwrap();
        assert_ne!(f.report.reason & TRANSIENT, 0);
        assert_eq!(f.selected.unwrap()[37], 0x102);
        assert_eq!(f.regions[0].width, 64);
        s.sample(&p, 700, false, &[]).unwrap();
        assert_eq!(s.probes, 0);
    }

    #[test]
    fn probes_are_bounded_even_on_many_displays() {
        let mut s = selector(9000, 1);
        for n in 0..7 {
            s.sample(&[n; 9000], u64::from(n) * 50, true, &[]).unwrap();
        }
        assert_eq!(s.probes, MAX_PROBES);
        s.sample(&[6; 9000], 900, false, &[]).unwrap();
        assert_eq!(s.probes, 0);
    }

    #[test]
    fn sparse_updates_match_full_scan_and_idle_uia() {
        let mut a = selector(137, 96);
        let mut b = selector(137, 96);
        let mut pixels = vec![20; 137 * 96];
        for i in 0..200 {
            let j = (i * 3301) % pixels.len();
            let mut dirty = [0; 6];
            let changed = i % 5 != 0;
            if changed {
                pixels[j] ^= 1;
                dirty[(j / 137 / 64) * 3 + j % 137 / 64] = 1;
            }
            let hints = if i % 7 == 0 {
                vec![hint(2, -84)]
            } else {
                vec![]
            };
            let now = i as u64 * 83;
            let x = a
                .sample_dirty(&pixels, now, changed, &hints, Some(&dirty))
                .unwrap();
            let y = b.sample(&pixels, now, true, &hints).unwrap();
            assert_eq!(x.map, y.map);
            assert_eq!(x.report.reason, y.report.reason);
            assert_eq!(x.regions, y.regions);
        }
        pixels[1] += 1;
        assert_eq!(
            a.sample_dirty(&pixels, 18000, true, &[], Some(&[0; 6]))
                .unwrap()
                .report
                .changed,
            1
        );
    }

    #[test]
    fn delayed_property_hint_recovers_prior_only_within_scope_and_age() {
        for (age, reset) in [(80, 0), (171, 0), (80, 1), (80, 3), (80, 4), (80, 5)] {
            let mut s = selector(128, 1);
            let mut p = vec![0; 128];
            for i in 0..9 {
                p[1] = i;
                s.sample(&p, i as u64 * 50, true, &[]).unwrap();
            }
            p[1] = 9;
            let mut events = vec![Hint {
                x: -128,
                y: -64,
                width: 1,
                height: 1,
                kind: 2,
            }];
            if reset > 0 {
                events.push(Hint {
                    kind: reset,
                    ..Default::default()
                });
            }
            let f = s.sample(&p, 400 + age, true, &events).unwrap();
            if age <= PRIOR_MS && reset == 0 {
                assert_eq!(f.report.prior, 1);
                assert_eq!(f.prior[0].area.x, -128);
                assert_eq!(f.prior[0].at, 400);
                assert_eq!(f.prior[0].pixels()[1], 8);
                assert_eq!(f.selected.unwrap()[1], 9);
            } else {
                assert_eq!(f.report.prior, 0);
            }
            assert_eq!(s.sample(&p, 900, false, &[]).unwrap().prior.len(), 0);
        }
    }
}

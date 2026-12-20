//! Local, explicitly requested desktop duplication. The regular window
//! capture lane never enters this module. All coordinates are physical.
use crate::perception::TILE;

#[cfg(windows)]
mod dxgi;
#[cfg(windows)]
pub(crate) use dxgi::Desktop;
#[cfg(windows)]
pub(crate) const PROTECTED_CONTENT: &str = "protected content";

const LIMIT_PIXELS: usize = 16_777_216;
const LIMIT_AXIS: i32 = 16_384;
const LIMIT_OUTPUTS: usize = 8;

// A DXGI acquisition is not necessarily a new desktop image. Do not
// composite a separately delivered cursor into the evidence pixels.
// If a driver baked the cursor in, or a hover repainted the window,
// keep the whole update. Never guess or mask a cursor-sized rectangle.
#[derive(Debug, PartialEq, Eq)]
enum Update {
    Idle,
    PointerOnly,
    Pixels,
}
fn classify_update(present: i64, mouse: i64) -> Update {
    match (present, mouse) {
        (0, 0) => Update::Idle,
        (0, _) => Update::PointerOnly,
        _ => Update::Pixels,
    }
}

// User-object names are case insensitive. Compare the entire terminated
// name, rejecting truncated names and non-ASCII lookalikes.
fn default_desktop(name: &[u16]) -> bool {
    let expected = b"default";
    name.get(expected.len()) == Some(&0)
        && name.iter().zip(expected).all(|(&got, &want)| {
            got == u16::from(want) || got == u16::from(want.to_ascii_uppercase())
        })
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Rect {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}

impl Rect {
    fn new(left: i32, top: i32, right: i32, bottom: i32) -> Option<Self> {
        let w = right.checked_sub(left)?;
        let h = bottom.checked_sub(top)?;
        if !(1..=LIMIT_AXIS).contains(&w)
            || !(1..=LIMIT_AXIS).contains(&h)
            || w as usize * h as usize > LIMIT_PIXELS
        {
            return None;
        }
        Some(Self {
            left,
            top,
            right,
            bottom,
        })
    }

    fn width(self) -> usize {
        (self.right - self.left) as usize
    }

    fn height(self) -> usize {
        (self.bottom - self.top) as usize
    }

    fn contains(self, r: Self) -> bool {
        self.left <= r.left && self.right >= r.right && self.top <= r.top && self.bottom >= r.bottom
    }

    fn overlaps(self, r: Self) -> bool {
        self.left < r.right && self.right > r.left && self.top < r.bottom && self.bottom > r.top
    }
}

// Empty areas between staggered monitors remain black. Never stitch
// ambiguous overlaps or allocate based on an unchecked virtual area.
fn layout(outputs: &[Rect]) -> Option<Rect> {
    if outputs.len() > LIMIT_OUTPUTS {
        return None;
    }
    let mut total = *outputs.first()?;
    for (i, r) in outputs.iter().enumerate().skip(1) {
        if outputs[..i].iter().any(|o| r.overlaps(*o)) {
            return None;
        }
        total = Rect::new(
            total.left.min(r.left),
            total.top.min(r.top),
            total.right.max(r.right),
            total.bottom.max(r.bottom),
        )?;
    }
    Some(total)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Rotation {
    Identity,
    Clockwise,
    HalfTurn,
    CounterClockwise,
}

impl Rotation {
    // Desktop Duplication always returns an unrotated resource.
    fn texture(self, output: Rect) -> Rect {
        let (w, h) = (output.width() as i32, output.height() as i32);
        let (right, bottom) = match self {
            Self::Clockwise | Self::CounterClockwise => (h, w),
            Self::Identity | Self::HalfTurn => (w, h),
        };
        Rect {
            left: 0,
            top: 0,
            right,
            bottom,
        }
    }
}

struct Canvas {
    bounds: Rect,
    pixels: Vec<u32>,
    cols: usize,
    dirty: Vec<u8>,
}

impl Canvas {
    fn new(bounds: Rect) -> Result<Self, &'static str> {
        let mut pixels = Vec::new();
        let count = bounds.width() * bounds.height();
        pixels
            .try_reserve_exact(count)
            .map_err(|_| "desktop memory")?;
        pixels.resize(count, 0);
        let cols = bounds.width().div_ceil(TILE);
        let rows = bounds.height().div_ceil(TILE);
        Ok(Self {
            bounds,
            pixels,
            cols,
            dirty: vec![0; cols * rows],
        })
    }

    // Reset once per poll, before ANY output contributes. Initial black
    // pixels and gaps between monitors also need a first fingerprint.
    fn begin(&mut self, first: bool) {
        self.dirty.fill(u8::from(first));
    }

    fn sample(&self) -> (&[u32], bool, &[u8]) {
        (&self.pixels, self.dirty.contains(&1), &self.dirty)
    }

    // Partition each span on the virtual desktop grid, including when the
    // patch or monitor starts partway through a tile. Accumulating XORs
    // with OR preserves even one changed pixel and allows vectorization.
    fn update_row(&mut self, x: usize, y: usize, src: &[u32]) {
        let base = y * self.bounds.width();
        let tile_row = y / TILE * self.cols;
        let mut i = 0;
        while i < src.len() {
            let pos = x + i;
            let count = (TILE - pos % TILE).min(src.len() - i);
            let dst = &mut self.pixels[base + pos..base + pos + count];
            let mut diff = 0;
            for (pixel, &p) in dst.iter_mut().zip(&src[i..i + count]) {
                let rgb = p & 0x00ff_ffff;
                diff |= *pixel ^ rgb;
                *pixel = rgb;
            }
            self.dirty[tile_row + pos / TILE] |= u8::from(diff != 0);
            i += count;
        }
    }

    // Read only copied spans. A mapped GPU row can have undefined padding
    // or untouched pixels, neither of which may become part of a Rust slice.
    fn blit<'a>(
        &mut self,
        output: Rect,
        rotation: Rotation,
        patch: Rect,
        row: impl Fn(usize, usize, usize) -> &'a [u32],
    ) -> Result<(), &'static str> {
        if !self.bounds.contains(output) || !rotation.texture(output).contains(patch) {
            return Err("desktop patch");
        }
        let stride = self.bounds.width();
        let origin_x = (output.left - self.bounds.left) as usize;
        let origin_y = (output.top - self.bounds.top) as usize;
        let (width, height) = (output.width(), output.height());
        let left = patch.left as usize;
        for y in patch.top as usize..patch.bottom as usize {
            let src = row(y, left, patch.width());
            if src.len() != patch.width() {
                return Err("desktop pitch");
            }
            if rotation == Rotation::Identity {
                self.update_row(origin_x + left, origin_y + y, src);
                continue;
            }
            for (i, &p) in src.iter().enumerate() {
                let x = i + left;
                let (dx, dy) = match rotation {
                    Rotation::Identity => (x, y),
                    Rotation::Clockwise => (width - 1 - y, x),
                    Rotation::HalfTurn => (width - 1 - x, height - 1 - y),
                    Rotation::CounterClockwise => (y, height - 1 - x),
                };
                let (x, y) = (origin_x + dx, origin_y + dy);
                let dst = &mut self.pixels[y * stride + x];
                let rgb = p & 0x00ff_ffff;
                if *dst != rgb {
                    self.dirty[y / TILE * self.cols + x / TILE] = 1;
                    *dst = rgb;
                }
            }
        }
        Ok(())
    }

    fn clear(&mut self) {
        self.dirty.fill(0);
        for p in &mut self.pixels {
            // SAFETY: exclusive access to each initialized word. Preserve the
            // write on the path that drops the allocation immediately.
            unsafe { core::ptr::write_volatile(p, 0) };
        }
    }
}

impl Drop for Canvas {
    fn drop(&mut self) {
        self.clear();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn separate_cursor_never_seeds_a_frame_and_hover_is_not_masked() {
        assert_eq!(classify_update(0, 0), Update::Idle);
        assert_eq!(classify_update(0, 123), Update::PointerOnly);
        assert_eq!(classify_update(124, 0), Update::Pixels);
        assert_eq!(classify_update(125, 125), Update::Pixels);
        let mut c = Canvas::new(Rect::new(0, 0, 128, 8).unwrap()).unwrap();
        c.begin(false);
        // A single changed red pixel under a baked cursor must survive.
        c.update_row(63, 2, &[0xffffff, 0xff0000]);
        assert_eq!(c.sample().2, &[1, 1]);
    }

    #[test]
    fn only_default_interactive_desktop_is_eligible() {
        let allowed = |s: &str| default_desktop(&s.encode_utf16().chain([0]).collect::<Vec<_>>());
        assert!(allowed("Default") && allowed("default") && allowed("DEFAULT"));
        assert!(!allowed("Winlogon") && !allowed("default-2") && !allowed(""));
        assert!(!default_desktop(
            &"Default".encode_utf16().collect::<Vec<_>>()
        ));
    }

    #[test]
    fn desktop_composes_negative_origins_gaps_pitch_and_partial_updates() {
        let a = Rect::new(-2, -1, 0, 1).unwrap();
        let b = Rect::new(0, 0, 2, 1).unwrap();
        let mut frame = Canvas::new(layout(&[a, b]).unwrap()).unwrap();
        let padded = [0xaa00_0001, 2, 999, 3, 4, 999];
        frame
            .blit(
                a,
                Rotation::Identity,
                Rotation::Identity.texture(a),
                |y, x, w| &padded[y * 3 + x..y * 3 + x + w],
            )
            .unwrap();
        frame
            .blit(
                b,
                Rotation::Identity,
                Rotation::Identity.texture(b),
                |_, _, _| &[5, 6],
            )
            .unwrap();
        assert_eq!(frame.pixels, [1, 2, 0, 0, 3, 4, 5, 6]);
        let patch = Rect::new(1, 0, 2, 1).unwrap();
        frame
            .blit(a, Rotation::Identity, patch, |y, x, w| {
                assert_eq!((y, x, w), (0, 1, 1));
                &[7]
            })
            .unwrap();
        assert_eq!(frame.pixels, [1, 7, 0, 0, 3, 4, 5, 6]);
        frame.clear();
        assert_eq!(frame.pixels, [0; 8]);
    }

    #[test]
    fn sample_distinguishes_initial_black_repaint_and_rgb_change() {
        let output = Rect::new(0, 0, 2, 2).unwrap();
        let mut f = Canvas::new(output).unwrap();
        let id = Rotation::Identity;
        f.begin(true);
        f.blit(output, id, output, |_, _, _| &[0, 0]).unwrap();
        assert!(f.sample().1);
        assert_eq!(f.sample().2, [1]);
        f.begin(false);
        assert!(!f.sample().1);
        f.blit(output, id, output, |_, _, _| &[0xff00_0000, 0])
            .unwrap();
        assert!(!f.sample().1);
        f.blit(output, id, output, |_, _, _| &[0xff00_0001, 0])
            .unwrap();
        f.blit(output, id, output, |_, _, _| &[1, 0]).unwrap();
        assert!(f.sample().1);
        f.begin(false);
        assert!(!f.sample().1);
        assert_eq!(f.sample().2, [0]);
    }

    #[test]
    fn merged_damage_spans_outputs_and_move_destinations() {
        let a = Rect::new(-63, -2, 0, 64).unwrap();
        let b = Rect::new(0, 0, 66, 64).unwrap();
        let mut f = Canvas::new(layout(&[a, b]).unwrap()).unwrap();
        f.begin(true);
        assert_eq!(f.sample().2, [1; 6]);
        f.begin(false);
        let id = Rotation::Identity;
        f.blit(a, id, Rect::new(3, 0, 4, 1).unwrap(), |_, _, _| &[7])
            .unwrap();
        // b is offset by 63x2. This span crosses both horizontal tile edges.
        f.blit(b, id, Rect::new(0, 61, 66, 63).unwrap(), |y, _, _| {
            if y == 61 { &[2; 66] } else { &[0; 66] }
        })
        .unwrap();
        f.blit(b, id, Rect::new(65, 63, 66, 64).unwrap(), |_, _, _| &[9])
            .unwrap();
        assert_eq!(f.sample().2, [1, 1, 1, 0, 0, 1]);
        f.begin(false);
        // An unchanged overlap must not erase a prior dirty flag. A later
        // destination can be marked even though it lies on another display.
        f.blit(a, id, Rect::new(3, 0, 4, 1).unwrap(), |_, _, _| &[0])
            .unwrap();
        f.blit(a, id, Rect::new(3, 0, 4, 1).unwrap(), |_, _, _| &[0])
            .unwrap();
        f.blit(b, id, Rect::new(1, 62, 2, 63).unwrap(), |_, _, _| &[7])
            .unwrap();
        assert_eq!(f.sample().2, [1, 0, 0, 0, 1, 0]);
        f.begin(false);
        assert_eq!(f.sample().2, [0; 6]);
    }

    #[test]
    fn all_rotations_match_full_virtual_canvas_pixel_diff() {
        let whole = Rect::new(-90, -70, 103, 95).unwrap();
        let output = Rect::new(-42, -16, 68, 58).unwrap();
        let mut f = Canvas::new(whole).unwrap();
        for turn in [
            Rotation::Identity,
            Rotation::Clockwise,
            Rotation::HalfTurn,
            Rotation::CounterClockwise,
        ] {
            let size = turn.texture(output);
            let mut src = vec![0; size.width() * size.height()];
            for phase in 0..24 {
                f.begin(false);
                let before = f.pixels.clone();
                let index = (phase * 1337) % src.len();
                src[index] ^= 1;
                f.blit(output, turn, size, |y, x, w| {
                    &src[y * size.width() + x..y * size.width() + x + w]
                })
                .unwrap();
                let mut expected = vec![0; f.cols * whole.height().div_ceil(TILE)];
                for (i, (&old, &new)) in before.iter().zip(&f.pixels).enumerate() {
                    if old != new {
                        let row = i / whole.width();
                        let col = i % whole.width();
                        expected[row / TILE * f.cols + col / TILE] = 1;
                    }
                }
                let (_, changed, dirty) = f.sample();
                assert!(changed);
                assert_eq!(dirty, expected, "rotation={turn:?} phase={phase}");
            }
        }
    }

    #[test]
    fn rotation_preserves_pixel_placement() {
        let src = [1, 2, 3, 4, 5, 6];
        for (turn, w, h, pixels) in [
            (Rotation::Identity, 3, 2, [1, 2, 3, 4, 5, 6]),
            (Rotation::Clockwise, 2, 3, [4, 1, 5, 2, 6, 3]),
            (Rotation::HalfTurn, 3, 2, [6, 5, 4, 3, 2, 1]),
            (Rotation::CounterClockwise, 2, 3, [3, 6, 2, 5, 1, 4]),
        ] {
            let output = Rect::new(0, 0, w, h).unwrap();
            let mut f = Canvas::new(output).unwrap();
            f.blit(output, turn, turn.texture(output), |y, x, n| {
                &src[y * 3 + x..y * 3 + x + n]
            })
            .unwrap();
            assert_eq!(f.pixels, pixels);
        }
    }

    #[test]
    fn desktop_rejects_invalid_bounds_and_ambiguous_layouts() {
        let a = Rect::new(-3840, 0, 0, 2160).unwrap();
        let b = Rect::new(0, 0, 3840, 2160).unwrap();
        assert_eq!(layout(&[a, b]), Rect::new(-3840, 0, 3840, 2160));
        assert!(layout(&[]).is_none());
        assert!(layout(&[a, a]).is_none());
        assert!(layout(&[a, b, Rect::new(3840, 0, 7680, 2160).unwrap()]).is_none());
        assert!(Rect::new(i32::MIN, 0, i32::MAX, 1).is_none());
        assert!(Rect::new(0, 0, 0, 1).is_none());
        let small = Rect::new(0, 0, 2, 2).unwrap();
        let mut f = Canvas::new(small).unwrap();
        assert!(
            f.blit(small, Rotation::Identity, b, |_, _, _| unreachable!())
                .is_err()
        );
        assert!(
            f.blit(small, Rotation::Identity, small, |_, _, _| &[1])
                .is_err()
        );
    }
}

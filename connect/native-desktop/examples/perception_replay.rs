//! Offline pixels and synthetic event rectangles, no desktop or model.
//! cargo run --locked --offline --release --example perception_replay
#[path = "../src/perception.rs"]
mod perception;

use perception::{Bounds, EVENT, Hint, INTERRUPT, SETTLED, Selector};
use std::{hint::black_box, time::Instant};

const PHASES: u64 = 1000;
const ALERT_MS: u64 = 120;
const ALERT: u32 = 0x00ff3300;

fn selector(width: usize, height: usize) -> Selector {
    let bounds = Bounds {
        x: -64,
        y: -16,
        width: width as u32,
        height: height as u32,
    };
    let mut s = Selector::new(bounds).unwrap();
    if std::env::args().any(|v| v == "--bound") {
        assert!(s.bind_target(bounds));
    }
    s
}

#[derive(Default)]
struct Counts {
    sampled: u64,
    changed: u64,
    kept: u64,
    merged_changes: u64,
    any_hits: u64,
    fixed_hits: u64,
    dive_hits: u64,
}

// The flash is one pixel wide. Two other pixels alternate without UIA,
// one in its immediate neighbourhood and one in a distant tile.
// Sweep all integer-ms start times in one second. Score real selected
// pixel content, not a decision merely coinciding with an alert time.
fn alerts(hz: u64, inside: bool) {
    const W: usize = 137;
    const H: usize = 28;
    let x = if inside { 19 } else { 93 };
    let y = 15;
    let at = W * y + x;
    let mut c = Counts::default();
    for offset in 0..PHASES {
        let mut s = selector(W, H);
        let mut p = vec![0x00112233; W * H];
        let (mut fixed, mut any, mut dive) = (false, false, false);
        let start = 4000 + offset;
        for i in 0..7 * hz {
            let ms = i * 1000 / hz;
            let checker = 1 + ((ms / 500) % 2) as u32;
            let flash = if (start..start + ALERT_MS).contains(&ms) {
                ALERT
            } else {
                0
            };
            let updated = p[0] != checker || p[at] != flash;
            p[0] = checker;
            p[W - 1] = 3 - checker;
            p[at] = flash;
            let f = s.sample(&p, ms, updated, &[]).unwrap();
            // Learn six runs over 3s, excluded from every strategy.
            if i < 3 * hz {
                continue;
            }
            if i == 3 * hz {
                assert_eq!(f.report.repeating, 2)
            }
            assert_eq!(f.report.changed > 0, updated);
            c.sampled += 1;
            c.changed += u64::from(updated);
            fixed |= i % hz == 0 && p[at] == ALERT;
            any |= updated && p[at] == ALERT;
            if let Some(selected) = f.selected {
                c.kept += 1;
                if selected[at] == ALERT {
                    let (px, py) = (x as i32 - 64, y as i32 - 16);
                    dive |= f.regions.iter().any(|r| {
                        (r.x..r.x + r.width as i32).contains(&px)
                            && (r.y..r.y + r.height as i32).contains(&py)
                    });
                }
            } else if updated {
                c.merged_changes += 1;
            }
        }
        c.fixed_hits += u64::from(fixed);
        c.any_hits += u64::from(any);
        c.dive_hits += u64::from(dive);
    }
    assert_eq!(c.fixed_hits, ALERT_MS);
    assert_eq!(c.any_hits, (hz * ALERT_MS).min(PHASES));
    assert_eq!(c.dive_hits, c.any_hits);
    assert!(c.kept < c.changed && c.merged_changes > 0);
    let region = if inside { "inside " } else { "outside" };
    println!(
        "{hz:>2}Hz {region} | {:>5} {:>5} {:>5} {:>5} | {:>4} {:>4} {:>4}",
        c.sampled, c.changed, c.kept, c.merged_changes, c.fixed_hits, c.any_hits, c.dive_hits
    );
}

fn events() {
    let mut s = selector(192, 80);
    let p = vec![0; 192 * 80];
    s.sample(&p, 0, true, &[]).unwrap();
    let h = Hint {
        x: 4,
        y: -2,
        width: 10,
        height: 8,
        kind: 2,
    };
    let mut kept = vec![];
    let mut received = 0;
    for (ms, hints) in [
        (10, &[h][..]),
        (20, &[h][..]),
        (30, &[h][..]),
        (140, &[][..]),
        (170, &[Hint { kind: 4, ..h }][..]),
        (180, &[Hint { kind: 4, ..h }][..]),
        (800, &[][..]),
    ] {
        let f = s.sample(&p, ms, false, hints).unwrap();
        assert_eq!(f.report.changed, 0);
        received += f.report.events;
        if f.selected.is_some() {
            assert_ne!(f.report.reason & EVENT, 0);
            kept.push(ms);
        }
        if ms == 170 || ms == 180 {
            assert_ne!(f.report.reason & INTERRUPT, 0);
        }
    }
    assert_eq!(kept, [10, 140, 170, 180]);
    assert_eq!(received, 5);
    println!(
        "UIA-only | 7 idle polls, {received} hints, {} retained at {kept:?} ms (both interrupts)",
        kept.len()
    );
}

// A novel value in a tile which never repeats is ambiguous. Demonstrate
// both dropped visual transients and the effect of a matching UIA hint.
fn motion(delay: Option<u64>, stable: bool, trace: bool) {
    let mut s = selector(160, 90);
    let mut p = vec![0; 160 * 90];
    let mut seed = 42u32;
    let mut kept = 0;
    let mut flashes = 0;
    let mut direct = 0;
    let mut recovered = 0;
    let mut throttled = 0;
    for i in 0..180 {
        // Repaint the whole left tile with deterministic noise. The same
        // sequence is replayed with and without a synthetic property event.
        for row in p.chunks_exact_mut(160).take(64) {
            for pixel in &mut row[..64] {
                seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                *pixel = seed >> 8;
            }
        }
        let flash = i > 0 && i % 13 == 0;
        flashes += usize::from(flash);
        if flash {
            p[32] = ALERT;
        } else if stable {
            p[32] = 0;
        }
        let hint = [Hint {
            x: -32,
            y: -16,
            width: 1,
            height: 1,
            kind: 2,
        }];
        let signal = delay.is_some_and(|lag| i > lag && (i - lag) % 13 == 0);
        let f = s
            .sample(&p, i * 1000 / 12, true, if signal { &hint } else { &[] })
            .unwrap();
        assert!(f.report.changed > 0);
        let found = f.prior.iter().any(|r| {
            r.area.x == -64
                && r.area.y == -16
                && r.at == i.saturating_sub(1) * 1000 / 12
                && r.pixels()[32] == ALERT
        });
        if found {
            recovered += 1;
        }
        if trace {
            println!(
                "{stable},{},{i},{},{flash},{signal},{},{},{found}",
                delay.map_or(-1, |d| d as i32),
                i * 1000 / 12,
                f.report.reason,
                f.selected.is_some()
            );
        }
        if let Some(p) = f.selected {
            kept += 1;
            direct += usize::from(flash && p[32] == ALERT);
        } else {
            assert_eq!(f.report.motion, 1);
            throttled += 1;
        }
    }
    let final_frame = s.sample(&p, 15_200, false, &[]).unwrap();
    assert_ne!(final_frame.report.reason & SETTLED, 0);
    assert_eq!(final_frame.selected.unwrap(), p);
    assert_eq!(kept + throttled, 180);
    assert!(throttled > 0);
    let caught = direct + recovered;
    if delay.is_some() || stable {
        assert_eq!(caught, flashes);
    }
    if trace {
        return;
    }
    let timing = match delay {
        None => "none",
        Some(0) => "sync",
        _ => "late",
    };
    println!(
        "64x64 noise 12Hz | stable detail={stable:<5} UIA={timing:<4} | sampled=180 kept={kept} merged={throttled} flash_hits={caught}/{flashes} (direct {direct}, recovered {recovered}) + one trailing stable frame"
    );
}

fn cost(w: usize, h: usize, updated: bool, sparse: bool) {
    let mut dirty = vec![0u8; w.div_ceil(64) * h.div_ceil(64)];
    dirty[(h / 2 / 64) * w.div_ceil(64)] = 1;
    let mut s = selector(w, h);
    let mut p = vec![0x00fafafa; w * h];
    let mut timings = Vec::with_capacity(101);
    for i in 0..111 {
        if updated {
            p[(w * h) / 2] = i as u32;
        }
        let t = Instant::now();
        let f = s
            .sample_dirty(
                black_box(&p),
                i * 83,
                updated || i == 0,
                &[],
                sparse.then_some(&dirty),
            )
            .unwrap();
        black_box((f.report, f.map, f.regions, f.selected));
        if i >= 10 {
            timings.push(t.elapsed().as_secs_f64() * 1000.0);
        }
    }
    timings.sort_unstable_by(f64::total_cmp);
    let mode = if sparse {
        "single tile "
    } else if updated {
        "full rehash "
    } else {
        "idle poll   "
    };
    println!(
        "{w}x{h} {mode} | p50={:.3} ms p95={:.3} ms",
        timings[50], timings[95]
    );
}

fn main() {
    if std::env::args().nth(1).as_deref() == Some("--trace") {
        println!("stable,hint_lag,frame,time_ms,alert,hint,reason,selected,recovered");
        for stable in [false, true] {
            for lag in [None, Some(0), Some(1)] {
                motion(lag, stable, true);
            }
        }
        return;
    }
    println!(
        "Synthetic BGRX | 4s x {PHASES} phases | {ALERT_MS}ms flash inside/outside a learned cycle"
    );
    println!("            | polls  diff  kept merged | hits/1000: 1Hz diff Dive+region");
    for hz in [6, 12] {
        alerts(hz, true);
        alerts(hz, false);
    }
    println!(
        "diff = every changed frame. merged = changed but not selected. 1 Hz baseline = 4000 frames/row."
    );
    events();
    for stable in [false, true] {
        for lag in [None, Some(0), Some(1)] {
            motion(lag, stable, false);
        }
    }
    println!(
        "Selector CPU only, 10 warmups + 101 timed samples, no DXGI, UIA provider, encoding, upload or inference"
    );
    for (w, h) in [(1920, 1080), (3840, 2160)] {
        cost(w, h, true, false);
        cost(w, h, true, true);
        cost(w, h, false, false);
    }
}

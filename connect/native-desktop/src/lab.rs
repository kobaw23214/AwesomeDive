//! Desktop lab ABI. This DLL never returns desktop pixel pointers through
//! this API. C# receives a per-tile classification, plus scalar counts.
use crate::desktop::Desktop;
use crate::perception::{Bounds, Hint, MAX_HINTS, Report, Selector};
use std::time::Instant;
use std::{ptr, slice};

struct Lab {
    desktop: Desktop,
    selector: Selector,
    start: Instant,
    failed: bool,
    overview: bool,
    full: bool,
    fresh: bool,
}

#[unsafe(no_mangle)]
pub extern "C" fn pogo_lab_open_v1() -> *mut core::ffi::c_void {
    open(false, false)
}

// A lab or fusion-only handle can never read the overview. Only the
// separate, explicitly negotiated overlay session supports a bounded copy.
#[unsafe(no_mangle)]
pub extern "C" fn pogo_agent_overview_open_v1() -> *mut core::ffi::c_void {
    open(true, false)
}

// The v10 live desktop path has a separate handle. The lab and v8
// overview exports cannot be asked to provide the larger desktop pixels.
#[unsafe(no_mangle)]
pub extern "C" fn pogo_agent_desktop_open_v1() -> *mut core::ffi::c_void {
    open(false, true)
}

fn open(overview: bool, full: bool) -> *mut core::ffi::c_void {
    let Ok(desktop) = Desktop::open() else {
        return ptr::null_mut();
    };
    let (x, y, width, height) = desktop.bounds();
    let Some(selector) = Selector::new(Bounds {
        x,
        y,
        width,
        height,
    }) else {
        return ptr::null_mut();
    };
    Box::into_raw(Box::new(Lab {
        desktop,
        selector,
        start: Instant::now(),
        failed: false,
        overview,
        full,
        fresh: false,
    }))
    .cast()
}

/// Bind the stable physical client rectangle before the first poll.
/// # Safety
/// The handle is exclusively owned by the creating sampling thread.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pogo_lab_target_v1(
    session: *mut core::ffi::c_void,
    x: i32,
    y: i32,
    width: u32,
    height: u32,
) -> i32 {
    if session.is_null() {
        return -1;
    }
    // SAFETY: same ownership contract as the sampling call.
    let lab = unsafe { &mut *session.cast::<Lab>() };
    if lab.failed
        || !lab.selector.bind_target(Bounds {
            x,
            y,
            width,
            height,
        })
    {
        lab.failed = true;
        return -1;
    }
    1
}

/// # Safety
/// The creating thread owns this live context exclusively. Hints, report
/// and map must be disjoint, aligned buffers of the stated size. No caller
/// buffers are kept. A failed session must be closed, never reused.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pogo_lab_poll_v1(
    session: *mut core::ffi::c_void,
    hints: *const Hint,
    count: u32,
    report: *mut Report,
    map: *mut u8,
    capacity: u32,
) -> i32 {
    if session.is_null()
        || report.is_null()
        || map.is_null()
        || count as usize > MAX_HINTS
        || (count != 0 && hints.is_null())
    {
        return -1;
    }
    // SAFETY: owner and buffers are valid per the call contract.
    let lab = unsafe { &mut *session.cast::<Lab>() };
    if lab.failed {
        return -1;
    }
    lab.failed = true;
    let hints = if count == 0 {
        &[][..]
    } else {
        // SAFETY: a non-null array of at most MAX_HINTS, borrowed only here.
        unsafe { slice::from_raw_parts(hints, count as usize) }
    };
    let (pixels, updated, dirty) = match lab.desktop.sample() {
        Ok(frame) => frame,
        // No pixels leave the failed sensor. The desktop controller can
        // still offer verified app entry points over a blank placeholder.
        Err(crate::desktop::PROTECTED_CONTENT) if lab.full => return -5,
        Err(_) => return -2,
    };
    let now = lab.start.elapsed().as_millis() as u64;
    // A new DXGI revision allows the selector to skip re-hashing entirely
    // on an idle desktop without skipping UIA-only transitions or deadlines.
    let Some(frame) = lab
        .selector
        .sample_dirty(pixels, now, updated, hints, Some(dirty))
    else {
        return -3;
    };
    if frame.prior.iter().any(|tile| {
        tile.at > now || tile.pixels().len() != tile.area.width as usize * tile.area.height as usize
    }) || frame.map.len() > capacity as usize
        || frame.regions.len() != frame.report.regions as usize
    {
        return -4;
    }
    // SAFETY: the map size has been checked and the scalar report is fixed.
    unsafe {
        ptr::copy_nonoverlapping(frame.map.as_ptr(), map, frame.map.len());
        report.write(frame.report);
    }
    lab.failed = false;
    lab.fresh = lab.overview || lab.full;
    if frame.selected.is_some() { 2 } else { 1 }
}

/// # Safety
/// Call once on the opening thread, never concurrently with a poll.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pogo_lab_close_v1(session: *mut core::ffi::c_void) {
    if !session.is_null() {
        // SAFETY: restore single ownership of the handle returned by open.
        unsafe {
            drop(Box::from_raw(session.cast::<Lab>()));
        }
    }
}

/// Copy at most one aspect-preserving thumbnail per successful poll, into
/// caller-owned memory. No raw desktop address crosses the boundary.
/// # Safety
/// Same thread and ownership as poll. Output must point to a disjoint,
/// writable BGRX buffer of width*height words. No pointers are retained.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pogo_agent_overview_copy_v1(
    session: *mut core::ffi::c_void,
    output: *mut u32,
    width: u32,
    height: u32,
    capacity: u32,
) -> i32 {
    if session.is_null()
        || output.is_null()
        || !output.is_aligned()
        || !(1..=800).contains(&width)
        || !(1..=600).contains(&height)
        || width * height != capacity
    {
        return -1;
    }
    // SAFETY: the opaque handle is exclusive to this sampling thread.
    let lab = unsafe { &mut *session.cast::<Lab>() };
    if lab.failed || !lab.overview || !std::mem::take(&mut lab.fresh) {
        return -1;
    }
    let (_, _, sw, sh) = lab.desktop.bounds();
    if width > sw || height > sh || (width * sh).abs_diff(height * sw) > sw.max(sh) {
        return -1;
    }
    // SAFETY: checked capacity, ownership and alignment above.
    let dst = unsafe { slice::from_raw_parts_mut(output, capacity as usize) };
    render(lab, dst, width, height, [0, 0, sw, sh])
}

/// Render one virtual-desktop frame or a foreground crop. Preview can
/// request a 2160-pixel long edge. Agent observations retain their own
/// smaller bounds in the caller. Only one copy is allowed per fresh poll.
/// # Safety
/// Same thread and ownership as poll. Output must point to a disjoint,
/// writable BGRX buffer of capacity words. No pointers are retained.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pogo_agent_desktop_copy_v1(
    session: *mut core::ffi::c_void,
    output: *mut u32,
    width: u32,
    height: u32,
    capacity: u32,
    x: u32,
    y: u32,
    sw: u32,
    sh: u32,
) -> i32 {
    if session.is_null()
        || output.is_null()
        || !output.is_aligned()
        || !(1..=2160).contains(&width)
        || !(1..=2160).contains(&height)
        || width * height != capacity
        || capacity > 4_665_600
    {
        return -1;
    }
    // SAFETY: exclusive ownership for the duration of this call.
    let lab = unsafe { &mut *session.cast::<Lab>() };
    if lab.failed || !lab.full || !std::mem::take(&mut lab.fresh) {
        return -1;
    }
    let (_, _, w, h) = lab.desktop.bounds();
    if x >= w
        || y >= h
        || sw > w - x
        || sh > h - y
        || width > sw
        || height > sh
        || (width * sh).abs_diff(height * sw) > sw.max(sh)
    {
        return -1;
    }
    // SAFETY: caller guarantees the disjoint output, capacity checked above.
    let dst = unsafe { slice::from_raw_parts_mut(output, capacity as usize) };
    render(lab, dst, width, height, [x, y, sw, sh])
}

fn render(
    lab: &mut Lab,
    dst: &mut [u32],
    width: u32,
    height: u32,
    [x0, y0, sw, sh]: [u32; 4],
) -> i32 {
    let (_, _, stride, rows) = lab.desktop.bounds();
    let Ok(src) = lab.desktop.latest() else {
        lab.failed = true;
        return -2;
    };
    if src.len() != stride as usize * rows as usize {
        lab.failed = true;
        return -2;
    }
    for (y, row) in dst.chunks_exact_mut(width as usize).enumerate() {
        let top = y0 as usize + y * sh as usize / height as usize;
        let bottom = y0 as usize + (y + 1) * sh as usize / height as usize;
        if sw == width && sh == height {
            let start = top * stride as usize + x0 as usize;
            row.copy_from_slice(&src[start..start + width as usize]);
            continue;
        }
        for (x, pixel) in row.iter_mut().enumerate() {
            let left = x * sw as usize / width as usize;
            let right = (x + 1) * sw as usize / width as usize;
            let mut r = 0u64;
            let mut g = 0u64;
            let mut b = 0u64;
            for sy in top..bottom {
                let start = sy * stride as usize + x0 as usize;
                for &p in &src[start + left..start + right] {
                    r += u64::from((p >> 16) & 255);
                    g += u64::from((p >> 8) & 255);
                    b += u64::from(p & 255);
                }
            }
            let count = ((right - left) * (bottom - top)) as u64;
            *pixel = ((r / count) << 16 | (g / count) << 8 | b / count) as u32;
        }
    }
    1
}

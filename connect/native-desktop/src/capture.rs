//! A single foreground client area and a single most recent RGB surface.
//! The local worker owns each capture on a dedicated thread. No pixels or
//! pointers are accepted over the wire. All native calls are synchronous.
const MAX_REVISION: i64 = (1_i64 << 53) - 1;

fn pixel_count(width: i32, height: i32) -> Option<usize> {
    if !(1..=4096).contains(&width) || !(1..=4096).contains(&height) {
        return None;
    }
    let count = (width as usize).checked_mul(height as usize)?;
    (count <= 4_000_000).then_some(count)
}

fn wipe(pixels: &mut [u32]) {
    for pixel in pixels {
        // SAFETY: each pixel is a live, exclusively owned word. Keep this
        // teardown write even if the buffer is immediately deallocated.
        unsafe { core::ptr::write_volatile(pixel, 0) };
    }
}

struct Latest {
    pixels: Box<[u32]>,
    revision: i64,
}

impl Latest {
    fn new(len: usize, previous: i64) -> Option<Self> {
        if len == 0 || !(0..MAX_REVISION).contains(&previous) {
            return None;
        }
        Some(Self {
            pixels: vec![0; len].into_boxed_slice(),
            revision: previous,
        })
    }

    // BI_RGB 32-bit pixel layout is BGRX. X is undefined, so never compare or
    // export it. Inspect all pixels, including tiny cursor/label changes.
    fn observe(&mut self, drawn: &mut [u32]) -> Option<i64> {
        if drawn.len() != self.pixels.len() {
            return None;
        }
        for p in drawn.iter_mut() {
            *p &= 0x00ff_ffff;
        }
        if drawn.iter().all(|p| *p == drawn[0]) {
            return None; // common failure mode of unsupported renderers
        }
        if drawn != &*self.pixels {
            if self.revision >= MAX_REVISION {
                return None;
            }
            self.pixels.copy_from_slice(drawn);
            self.revision += 1;
        }
        Some(self.revision)
    }
}

impl Drop for Latest {
    fn drop(&mut self) {
        wipe(&mut self.pixels);
    }
}

#[cfg(windows)]
mod native {
    use super::{Latest, pixel_count, wipe};
    use crate::windows::eligible;
    use core::{ffi::c_void, mem::size_of, ptr, slice};

    #[repr(C)]
    #[derive(Default)]
    struct Rect {
        left: i32,
        top: i32,
        right: i32,
        bottom: i32,
    }

    #[repr(C)]
    #[derive(Default)]
    struct Point {
        x: i32,
        y: i32,
    }

    #[repr(C)]
    #[derive(Default)]
    struct BitmapInfoHeader {
        size: u32,
        width: i32,
        height: i32,
        planes: u16,
        bits: u16,
        compression: u32,
        image_bytes: u32,
        x_ppm: i32,
        y_ppm: i32,
        used: u32,
        important: u32,
    }

    const _: () = assert!(size_of::<BitmapInfoHeader>() == 40);

    #[link(name = "user32")]
    unsafe extern "system" {
        fn GetForegroundWindow() -> isize;
        fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
        fn GetWindowDisplayAffinity(hwnd: isize, affinity: *mut u32) -> i32;
        fn GetWindowLongW(hwnd: isize, index: i32) -> i32;
        fn GetDpiForWindow(hwnd: isize) -> u32;
        fn GetClientRect(hwnd: isize, rect: *mut Rect) -> i32;
        fn ClientToScreen(hwnd: isize, origin: *mut Point) -> i32;
        fn PrintWindow(hwnd: isize, dc: isize, flags: u32) -> i32;
    }

    #[link(name = "gdi32")]
    unsafe extern "system" {
        fn CreateCompatibleDC(dc: isize) -> isize;
        fn DeleteDC(dc: isize) -> i32;
        fn CreateDIBSection(
            dc: isize,
            info: *const BitmapInfoHeader,
            usage: u32,
            bits: *mut *mut c_void,
            section: isize,
            offset: u32,
        ) -> isize;
        fn SelectObject(dc: isize, object: isize) -> isize;
        fn DeleteObject(object: isize) -> i32;
        fn GdiFlush() -> i32;
    }

    // Immutable binding supplied by the worker after the user's local grant.
    struct Binding {
        hwnd: isize,
        thread: u32,
        pid: u32,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        dpi: u32,
    }

    impl Binding {
        fn current(&self) -> bool {
            const GWL_EXSTYLE: i32 = -20;
            const WS_EX_LAYERED: i32 = 0x80000;
            let h = self.hwnd;
            let mut pid = 0;
            let mut affinity = 0;
            let mut area = Rect::default();
            let mut origin = Point::default();
            // SAFETY: handles are opaque. Out parameters are local values
            // of the matching Win32 type; none are retained.
            unsafe {
                if h == 0
                    || h != GetForegroundWindow()
                    || !eligible(h)
                    || GetWindowThreadProcessId(h, &mut pid) != self.thread
                    || pid != self.pid
                    || GetDpiForWindow(h) != self.dpi
                {
                    return false;
                }
                // Affinity can only be queried reliably for layered windows.
                // Reject all positive restrictions and unknown layered status.
                if GetWindowDisplayAffinity(h, &mut affinity) == 0
                    && GetWindowLongW(h, GWL_EXSTYLE) & WS_EX_LAYERED != 0
                {
                    return false;
                }
                affinity == 0
                    && GetClientRect(h, &mut area) != 0
                    && area.left == 0
                    && area.top == 0
                    && area.right == self.width
                    && area.bottom == self.height
                    && ClientToScreen(h, &mut origin) != 0
                    && origin.x == self.x
                    && origin.y == self.y
                    && GetForegroundWindow() == h
            }
        }
    }

    struct Surface {
        dc: isize,
        bitmap: isize,
        replaced: isize,
        bits: *mut u32,
        len: usize,
    }

    impl Surface {
        fn new(width: i32, height: i32, len: usize) -> Option<Self> {
            let info = BitmapInfoHeader {
                size: size_of::<BitmapInfoHeader>() as u32,
                width,
                height: -height, // top-down, four bytes per pixel, no palette
                planes: 1,
                bits: 32,
                ..Default::default()
            };
            let mut bits = ptr::null_mut();
            // SAFETY: dimensions were bounded before allocation. This creates
            // an empty memory DC. It never obtains a desktop or monitor DC.
            unsafe {
                let dc = CreateCompatibleDC(0);
                if dc == 0 {
                    return None;
                }
                let bitmap = CreateDIBSection(dc, &info, 0, &mut bits, 0, 0);
                if bitmap == 0 || bits.is_null() || !bits.cast::<u32>().is_aligned() {
                    if bitmap != 0 {
                        DeleteObject(bitmap);
                    }
                    DeleteDC(dc);
                    return None;
                }
                let replaced = SelectObject(dc, bitmap);
                if replaced == 0 || replaced == -1 {
                    DeleteObject(bitmap);
                    DeleteDC(dc);
                    return None;
                }
                Some(Self {
                    dc,
                    bitmap,
                    replaced,
                    bits: bits.cast(),
                    len,
                })
            }
        }

        fn draw(&mut self, target: &Binding, latest: &mut Latest) -> Option<i64> {
            const PW_CLIENTONLY: u32 = 1;
            const PW_RENDERFULLCONTENT: u32 = 2;
            if !target.current() {
                return None;
            }
            // SAFETY: this thread exclusively owns the DC and the selected
            // DIB. No Rust slice is live during PrintWindow. Flush drawing
            // before touching the resulting u32 storage. Never BitBlt.
            unsafe {
                ptr::write_bytes(self.bits, 0, self.len);
                let ok = PrintWindow(target.hwnd, self.dc, PW_CLIENTONLY | PW_RENDERFULLCONTENT);
                let flushed = GdiFlush();
                if ok == 0 || flushed == 0 || !target.current() {
                    return None;
                }
                let pixels = slice::from_raw_parts_mut(self.bits, self.len);
                let revision = latest.observe(pixels);
                // The staging surface is never a second retained frame.
                pixels.fill(0);
                revision
            }
        }
    }

    impl Drop for Surface {
        fn drop(&mut self) {
            // SAFETY: the original bitmap is restored before deletion.
            unsafe {
                GdiFlush();
                wipe(slice::from_raw_parts_mut(self.bits, self.len));
                SelectObject(self.dc, self.replaced);
                DeleteObject(self.bitmap);
                DeleteDC(self.dc);
            }
        }
    }

    pub struct Capture {
        target: Binding,
        surface: Surface,
        latest: Latest,
    }

    /// The worker rechecks process start time, window class, authorization,
    /// UIA safety and explicit cancellation around this native boundary.
    #[unsafe(no_mangle)]
    pub extern "C" fn pogo_capture_open_v1(
        hwnd: isize,
        pid: u32,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        dpi: u32,
        previous: i64,
    ) -> *mut Capture {
        let Some(len) = pixel_count(width, height) else {
            return ptr::null_mut();
        };
        if hwnd == 0 || pid == 0 || pid == std::process::id() || dpi == 0 {
            return ptr::null_mut();
        }
        let mut actual = 0;
        // SAFETY: out parameter lives through this call.
        let thread = unsafe { GetWindowThreadProcessId(hwnd, &mut actual) };
        let target = Binding {
            hwnd,
            thread,
            pid,
            x,
            y,
            width,
            height,
            dpi,
        };
        if thread == 0 || pid != actual || !target.current() {
            return ptr::null_mut();
        }
        let Some(latest) = Latest::new(len, previous) else {
            return ptr::null_mut();
        };
        let Some(surface) = Surface::new(width, height, len) else {
            return ptr::null_mut();
        };
        Box::into_raw(Box::new(Capture {
            target,
            surface,
            latest,
        }))
    }

    /// Returns zero and no pixel pointer on failure.
    ///
    /// # Safety
    /// Use the owning worker thread. Pass a live exclusive capture from
    /// open, and a separate writable pointer. Returned read-only pixels are
    /// valid only until the next sample or close. Never retain or free them.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn pogo_capture_sample_v1(
        state: *mut Capture,
        output: *mut *const u32,
    ) -> i64 {
        if output.is_null() || !output.is_aligned() {
            return 0;
        }
        // SAFETY: guaranteed by the ABI contract above.
        unsafe {
            *output = ptr::null();
        }
        if state.is_null() || !state.is_aligned() {
            return 0;
        }
        let capture = unsafe { &mut *state };
        if let Some(seq) = capture.surface.draw(&capture.target, &mut capture.latest) {
            unsafe {
                *output = capture.latest.pixels.as_ptr();
            }
            seq
        } else {
            0
        }
    }

    /// # Safety
    /// Close a handle from open once, on its owning thread, after all
    /// uses of borrowed pixels finish.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn pogo_capture_close_v1(state: *mut Capture) {
        if !state.is_null() {
            // SAFETY: exclusive ownership is returned by the host.
            unsafe {
                drop(Box::from_raw(state));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bounded_native_surface_dimensions() {
        for (w, h) in [
            (0, 1),
            (-1, 20),
            (5, -7),
            (4097, 1),
            (100, 4097),
            (i32::MAX, i32::MAX),
            (2001, 2000),
        ] {
            assert_eq!(pixel_count(w, h), None);
        }
        assert_eq!(pixel_count(2000, 2000), Some(4_000_000));
        assert_eq!(pixel_count(4096, 1), Some(4096));
    }
    #[test]
    fn no_frame_for_blank_or_mismatched_inputs() {
        let mut f = Latest::new(3, 0).unwrap();
        assert_eq!(f.observe(&mut [5, 6]), None);
        assert_eq!(f.observe(&mut [1, 1, 0xff000001]), None);
        assert_eq!(f.revision, 0);
    }
    #[test]
    fn latest_only_and_exact_change_detection() {
        let mut f = Latest::new(4, 0).unwrap();
        let address = f.pixels.as_ptr();
        let mut a = [0, 0, 0xffff_ffff, 0];
        assert_eq!(f.observe(&mut a), Some(1));
        assert_eq!(f.observe(&mut [0xff00_0000, 0, 0xffff_ffff, 0]), Some(1));
        assert_eq!(f.observe(&mut [0, 1, 0xffffff, 0]), Some(2));
        assert_eq!(f.observe(&mut a), Some(3));
        assert_eq!(&*f.pixels, &[0, 0, 0xffffff, 0]);
        assert_eq!(address, f.pixels.as_ptr());
    }
    #[test]
    fn resumption_forces_fresh_revision_and_never_wraps() {
        let mut f = Latest::new(2, 101).unwrap();
        assert_eq!(f.observe(&mut [5, 6]), Some(102));
        assert!(Latest::new(2, -1).is_none());
        assert!(Latest::new(2, MAX_REVISION).is_none());
        let mut last = Latest::new(2, MAX_REVISION - 1).unwrap();
        assert_eq!(last.observe(&mut [5, 6]), Some(MAX_REVISION));
        assert_eq!(last.observe(&mut [5, 7]), None);
    }
}

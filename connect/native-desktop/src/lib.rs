//! Window candidates and scoped capture for a local Pogo Dive worker.
//! There is no process scan or title lookup. The host must still validate
//! the user, process, integrity level, application and window at dispatch.
#[cfg(any(windows, test))]
mod capture;

#[cfg(any(windows, test))]
mod desktop;
#[cfg(windows)]
mod lab;
#[cfg(any(windows, test))]
mod perception;

#[cfg(any(windows, test))]
const LIMIT: usize = 128;

#[cfg(any(windows, test))]
struct Candidates<'a> {
    slots: &'a mut [isize],
    used: usize,
    truncated: bool,
}

#[cfg(any(windows, test))]
impl<'a> Candidates<'a> {
    fn new(slots: &'a mut [isize]) -> Self {
        Self {
            slots,
            used: 0,
            truncated: false,
        }
    }

    fn push(&mut self, hwnd: isize) -> bool {
        if hwnd == 0 || self.slots[..self.used].contains(&hwnd) {
            return true;
        }
        if self.used == self.slots.len() {
            self.truncated = true;
            return false;
        }
        self.slots[self.used] = hwnd;
        self.used += 1;
        true
    }

    fn result(&self, success: bool) -> i32 {
        if self.truncated {
            (self.used + 1) as i32
        } else if success {
            self.used as i32
        } else {
            -1
        }
    }
}

#[cfg(windows)]
mod windows {
    use super::{Candidates, LIMIT};
    use core::mem::size_of;

    #[link(name = "user32")]
    unsafe extern "system" {
        fn EnumWindows(
            callback: unsafe extern "system" fn(isize, isize) -> i32,
            param: isize,
        ) -> i32;
        fn IsWindowVisible(hwnd: isize) -> i32;
        fn IsWindowEnabled(hwnd: isize) -> i32;
        fn IsIconic(hwnd: isize) -> i32;
        fn GetWindow(hwnd: isize, cmd: u32) -> isize;
        fn GetLastActivePopup(hwnd: isize) -> isize;
        fn GetWindowLongW(hwnd: isize, index: i32) -> i32;
    }

    #[link(name = "dwmapi")]
    unsafe extern "system" {
        fn DwmGetWindowAttribute(hwnd: isize, attribute: u32, value: *mut u32, size: u32) -> i32;
    }

    // Skip tool windows, owned dialogs, minimized windows and windows
    // cloaked by DWM (including apps on another virtual desktop).
    pub(super) fn eligible(hwnd: isize) -> bool {
        const GWL_EXSTYLE: i32 = -20;
        const WS_EX_TOOLWINDOW: i32 = 0x80;
        const GW_OWNER: u32 = 4;
        const DWMWA_CLOAKED: u32 = 14;
        let mut cloaked = 1u32;
        // SAFETY: HWNDs are opaque. DWM receives a writable DWORD and
        // exactly its size. No OS API retains a pointer to the buffer.
        unsafe {
            IsWindowVisible(hwnd) != 0
                && IsWindowEnabled(hwnd) != 0
                && IsIconic(hwnd) == 0
                && GetWindow(hwnd, GW_OWNER) == 0
                && GetLastActivePopup(hwnd) == hwnd
                && GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW == 0
                && DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &mut cloaked, size_of::<u32>() as u32)
                    == 0
                && cloaked == 0
        }
    }

    unsafe extern "system" fn visit(hwnd: isize, param: isize) -> i32 {
        if !eligible(hwnd) {
            return 1;
        }
        // SAFETY: EnumWindows calls us synchronously on the enumerating
        // thread with that call's Candidates. Nothing stores this pointer.
        let state = unsafe { &mut *(param as *mut Candidates<'_>) };
        i32::from(state.push(hwnd))
    }

    /// Enumerates the calling thread's desktop only. Returns count, -1 on
    /// error, or capacity+1 if the returned list is incomplete.
    ///
    /// # Safety
    /// The caller must supply exclusive, aligned writable storage for
    /// capacity pointer-sized handles for the duration of the call.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn pogo_windows_v1(buffer: *mut isize, capacity: usize) -> i32 {
        if buffer.is_null() || !buffer.is_aligned() || !(1..=LIMIT).contains(&capacity) {
            return -1;
        }
        // SAFETY: bounds checked above, allocation is owned by the caller.
        let slots = unsafe { core::slice::from_raw_parts_mut(buffer, capacity) };
        let mut state = Candidates::new(slots);
        // SAFETY: state lives until the last synchronous callback returns.
        let ok = unsafe { EnumWindows(visit, (&mut state as *mut Candidates<'_>) as isize) };
        state.result(ok != 0)
    }

    /// Immediately recheck visibility before the worker switches focus.
    #[unsafe(no_mangle)]
    pub extern "C" fn pogo_visible_v1(hwnd: isize) -> i32 {
        i32::from(hwnd != 0 && eligible(hwnd))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_fit_is_complete_and_duplicates_do_not_truncate() {
        let mut storage = [0; 2];
        let mut c = Candidates::new(&mut storage);
        assert!(c.push(0) && c.push(3) && c.push(1) && c.push(1));
        assert_eq!(c.result(true), 2);
        assert_eq!(c.result(false), -1);
        assert_eq!(storage, [3, 1]);
    }

    #[test]
    fn overflow_stops_without_writing_past_the_end() {
        let mut storage = [1234; LIMIT + 1];
        let mut c = Candidates::new(&mut storage[..LIMIT]);
        for i in 1..=LIMIT {
            assert!(c.push(i as isize));
        }
        assert!(!c.push(777));
        assert_eq!(c.result(false), LIMIT as i32 + 1);
        assert_eq!(storage[LIMIT], 1234);
    }
}

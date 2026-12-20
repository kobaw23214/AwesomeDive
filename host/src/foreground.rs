// Observe the return from our panel without ever activating another application.
// Neither the shell nor a window behind a just-closed target is an implicit
// substitute for the window the user was reviewing.
#[derive(Copy, Clone, Debug, Eq, PartialEq)]
struct Owner {
    hwnd: isize,
    process: u32,
    thread: u32,
}

#[derive(Default)]
struct ReturnCheck {
    expected: Option<Owner>,
    previous: Option<Owner>,
}

impl ReturnCheck {
    fn sample(&mut self, visible: bool, owner: Option<Owner>) -> bool {
        let sample = if visible { None } else { owner };
        let ready = sample.is_some()
            && sample == self.previous
            && self.expected.is_none_or(|id| sample == Some(id));
        self.previous = sample;
        ready
    }

    fn verify(&self, visible: bool, owner: Option<Owner>) -> crate::Result<()> {
        if visible {
            return Err("panel_visible".into());
        }
        if self.expected.is_some() && owner != self.expected {
            return Err("handoff_changed".into());
        }
        Ok(())
    }
}

#[cfg(windows)]
mod panel {
    use super::*;
    use std::{
        sync::Mutex,
        thread,
        time::{Duration, Instant},
    };
    use tauri::{Manager, WebviewWindow};
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        GetForegroundWindow, GetWindowThreadProcessId, IsIconic, IsWindowVisible,
    };

    // One-use provenance, never a focus request. The native worker remains
    // responsible for full owner identity, input checks and fresh UIA bindings.
    #[derive(Default)]
    pub struct Panel(Mutex<Option<Owner>>);

    fn current() -> Option<Owner> {
        unsafe {
            let hwnd = GetForegroundWindow();
            if hwnd.is_null() || IsWindowVisible(hwnd) == 0 || IsIconic(hwnd) != 0 {
                return None;
            }
            let mut process = 0;
            let thread = GetWindowThreadProcessId(hwnd, &mut process);
            (process != 0
                && process != std::process::id()
                && thread != 0
                && GetForegroundWindow() == hwnd)
                .then_some(Owner {
                    hwnd: hwnd as isize,
                    process,
                    thread,
                })
        }
    }

    pub fn remember(w: &WebviewWindow) {
        if w.hwnd().is_ok_and(|h| crate::os::foreground(h.0 as isize)) {
            return;
        }
        if let Ok(mut prior) = w.state::<Panel>().0.lock() {
            *prior = current();
        }
    }

    fn visible(w: &WebviewWindow) -> bool {
        w.is_visible().unwrap_or(true) && !w.is_minimized().unwrap_or(false)
    }

    pub fn before_read(w: &WebviewWindow, control: bool) -> crate::Result<crate::pipe::AfterRead> {
        let mut check = ReturnCheck::default();
        if visible(w) {
            let held = w.hwnd().is_ok_and(|h| crate::os::foreground(h.0 as isize));
            let previous = w
                .state::<Panel>()
                .0
                .lock()
                .map_err(|_| "panel_visible")?
                .take();
            // If the user already chose another window, use that new foreground.
            // A read-only question can always describe the current screen.
            if control {
                check.expected = if held { previous } else { current() };
            }
            w.hide().map_err(|_| "panel_visible")?;
            let until = Instant::now() + Duration::from_millis(560);
            loop {
                let shown = visible(w);
                let owner = current();
                if check.sample(shown, owner) {
                    break;
                }
                if Instant::now() >= until {
                    if shown {
                        return Err("panel_visible".into());
                    }
                    // Let the worker classify an absent foreground. Returning to a
                    // different window must never authorize a proposed input.
                    if owner.is_some() {
                        check.verify(false, owner)?;
                    }
                    break;
                }
                thread::sleep(Duration::from_millis(32));
            }
        }
        let w = w.clone();
        Ok(Box::new(move || check.verify(visible(&w), current())))
    }
}
#[cfg(windows)]
pub use panel::*;

#[cfg(test)]
mod tests {
    use super::*;
    const A: Owner = Owner {
        hwnd: 31,
        process: 4,
        thread: 9,
    };
    const B: Owner = Owner { thread: 10, ..A };
    #[test]
    fn waits_for_two_matching_external_samples_after_hide() {
        let mut check = ReturnCheck {
            expected: Some(A),
            ..Default::default()
        };
        for (visible, sample) in [
            (true, Some(A)),
            (false, None),
            (false, Some(B)),
            (false, Some(B)),
            (false, Some(A)),
        ] {
            assert!(!check.sample(visible, sample));
        }
        assert!(check.sample(false, Some(A)));
        assert!(check.verify(false, Some(A)).is_ok());
        assert_eq!(check.verify(false, Some(B)).unwrap_err(), "handoff_changed");
        assert_eq!(check.verify(false, None).unwrap_err(), "handoff_changed");
        assert_eq!(check.verify(true, Some(A)).unwrap_err(), "panel_visible");
    }
    #[test]
    fn no_prior_owner_does_not_require_an_app_window() {
        let mut check = ReturnCheck::default();
        assert!(check.verify(false, None).is_ok());
        assert!(!check.sample(false, Some(B)));
        assert!(!check.sample(false, None));
        assert!(!check.sample(false, Some(A)));
        assert!(check.sample(false, Some(A)));
    }
}

#![cfg_attr(windows, windows_subsystem = "windows")]
#![cfg_attr(not(windows), allow(dead_code))]
type Result<T> = std::result::Result<T, String>;
const INVALID: &str = "请求参数不正确，请核对后重试。";
#[cfg(windows)]
mod app;
mod badge;
mod check;
mod config;
mod download;
mod foreground;
mod locale;
#[cfg(windows)]
mod os;
mod pipe;
#[cfg(windows)]
mod session;
mod speech;
mod speech_api;
mod transcript;
mod voice_config;
#[cfg(windows)]
fn main() {
    if let Some(mode) = os::launch()
        && app::run(mode).is_err()
    {
        std::process::exit(1)
    }
}
#[cfg(not(windows))]
mod os {
    pub fn protect(_: &[u8], _: bool) -> crate::Result<Vec<u8>> {
        Err(crate::INVALID.into())
    }
    pub fn app_dir() -> crate::Result<std::path::PathBuf> {
        Err(crate::INVALID.into())
    }
    pub fn data_dir() -> crate::Result<std::path::PathBuf> {
        Err(crate::INVALID.into())
    }
}
#[cfg(not(windows))]
fn main() {
    eprintln!("The desktop host requires Windows.")
}

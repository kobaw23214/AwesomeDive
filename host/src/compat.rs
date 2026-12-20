#![windows_subsystem = "windows"]
// Windows releases the launcher handle immediately for non-blocking tray startup.
#[allow(clippy::zombie_processes)]
fn main() {
    let path = std::env::current_exe()
        .unwrap()
        .with_file_name("PogoDive.exe");
    let mut child = std::process::Command::new(path)
        .args(std::env::args_os().skip(1))
        .spawn()
        .unwrap();
    if std::env::args_os().nth(1).is_some_and(|a| a != "--tray") {
        std::process::exit(child.wait().ok().and_then(|s| s.code()).unwrap_or(1));
    }
}

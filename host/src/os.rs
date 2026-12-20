// No UI secret ever goes into a command line or the management pipe.
use crate::Result;
use std::{
    ffi::OsStr,
    os::windows::ffi::OsStrExt,
    path::PathBuf,
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::ConvertSidToStringSidW, Cryptography::*, *},
    System::Threading::*,
    UI::{Shell::*, WindowsAndMessaging::*},
};
use winreg::{RegKey, enums::*};

pub fn app_dir() -> Result<PathBuf> {
    std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(PathBuf::from))
        .ok_or_else(|| "找不到安装目录。".into())
}
pub fn data_dir() -> Result<PathBuf> {
    let p = PathBuf::from(std::env::var_os("LOCALAPPDATA").ok_or("无法读取当前用户目录。")?)
        .join("Pogo")
        .join("Connect");
    std::fs::create_dir_all(&p).map_err(|_| "无法建立配置目录。")?;
    Ok(p)
}
pub fn allow(pid: u32) -> bool {
    unsafe { AllowSetForegroundWindow(pid) != 0 }
}
pub fn foreground(hwnd: isize) -> bool {
    unsafe { hwnd != 0 && GetForegroundWindow() as isize == hwnd }
}
pub fn protect(bytes: &[u8], encrypt: bool) -> Result<Vec<u8>> {
    let fail = "请使用保存密钥的同一 Windows 账户。";
    if bytes.is_empty() || bytes.len() > 32768 {
        return Err(fail.into());
    }
    let input = CRYPT_INTEGER_BLOB {
        cbData: bytes.len() as u32,
        pbData: bytes.as_ptr().cast_mut(),
    };
    let mut out = CRYPT_INTEGER_BLOB::default();
    unsafe {
        let ok = if encrypt {
            CryptProtectData(
                &input,
                null(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out,
            )
        } else {
            CryptUnprotectData(
                &input,
                null_mut(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out,
            )
        };
        if ok == 0 || out.pbData.is_null() {
            return Err(fail.into());
        }
        let raw = std::slice::from_raw_parts_mut(out.pbData, out.cbData as usize);
        let data = raw.to_vec();
        zeroize::Zeroize::zeroize(raw);
        LocalFree(out.pbData.cast());
        Ok(data)
    }
}
fn wide(s: impl AsRef<OsStr>) -> Vec<u16> {
    s.as_ref().encode_wide().chain(Some(0)).collect()
}
fn current_sid() -> Option<String> {
    unsafe {
        let mut token = null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return None;
        }
        let mut buf = [0usize; 128];
        let mut size = 0;
        let ok = GetTokenInformation(
            token,
            TokenUser,
            buf.as_mut_ptr().cast(),
            std::mem::size_of_val(&buf) as u32,
            &mut size,
        );
        CloseHandle(token);
        if ok == 0 {
            return None;
        }
        let mut p = null_mut();
        if ConvertSidToStringSidW((*buf.as_ptr().cast::<TOKEN_USER>()).User.Sid, &mut p) == 0 {
            return None;
        }
        let mut n = 0;
        while *p.add(n) != 0 {
            n += 1
        }
        let sid = String::from_utf16(std::slice::from_raw_parts(p, n)).ok();
        LocalFree(p.cast());
        sid
    }
}
pub fn launch() -> Option<String> {
    let args: Vec<_> = std::env::args().skip(1).collect();
    let admin = unsafe { IsUserAnAdmin() != 0 };
    let mode = match args.as_slice() {
        [] => "main",
        [flag, server, pin]
            if flag == "--pair"
                && crate::config::validate_command(
                    "pair",
                    &serde_json::json!({"server":server,"pin":pin,"name":"setup"}),
                )
                .is_ok()
                && unsafe {
                    use windows_sys::Win32::{
                        Storage::FileSystem::{FILE_TYPE_PIPE, GetFileType},
                        System::Console::{GetStdHandle, STD_OUTPUT_HANDLE},
                    };
                    GetFileType(GetStdHandle(STD_OUTPUT_HANDLE)) == FILE_TYPE_PIPE
                } =>
        {
            return Some("--pair".into());
        }
        [m] if matches!(
            m.as_str(),
            "--tray" | "--connect" | "--check" | "--check-ui" | "--check-speech"
        ) =>
        {
            m
        }
        [flag, sid, mode]
            if flag == "--admin-return"
                && admin
                && current_sid().as_ref() == Some(sid)
                && matches!(mode.as_str(), "main" | "--tray" | "--connect") =>
        {
            mode
        }
        _ => return None,
    };
    if !admin && !mode.starts_with("--check") {
        let path = std::env::current_exe().ok()?;
        let handoff = format!("--admin-return {} {mode}", current_sid()?);
        unsafe {
            ShellExecuteW(
                null_mut(),
                wide("runas").as_ptr(),
                wide(&path).as_ptr(),
                wide(handoff).as_ptr(),
                wide(path.parent()?).as_ptr(),
                SW_SHOWNORMAL,
            );
        }
        return None;
    }
    Some(mode.to_owned())
}
const RUN: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
pub fn startup(update: Option<bool>) -> Result<bool> {
    let fail = "无法修改登录启动。请检查 Windows 启动项。";
    let cmd = format!(
        "\"{}\" --tray",
        app_dir()?.join("PogoConnect.exe").display()
    );
    let hive = RegKey::predef(HKEY_CURRENT_USER);
    let key = match update {
        None => hive.open_subkey(RUN).map_err(|_| fail)?,
        Some(_) => hive.create_subkey(RUN).map_err(|_| fail)?.0,
    };
    let name = "PogoConnect";
    let saved = match key.get_value::<String, _>(name) {
        Ok(v) => Some(v),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
        _ => return Err(fail.into()),
    };
    let enabled = saved.as_deref() == Some(cmd.as_str());
    if let Some(on) = update {
        if enabled != on {
            if on && saved.is_some() {
                return Err(fail.into());
            }
            if on {
                key.set_value(name, &cmd)
            } else {
                key.delete_value(name)
            }
            .map_err(|_| fail)?;
        }
        return Ok(on);
    }
    Ok(enabled)
}

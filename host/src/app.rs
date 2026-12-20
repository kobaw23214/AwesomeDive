use crate::{
    INVALID, Result,
    locale::Language,
    os,
    session::{Host, Shared},
};
use serde_json::Value;
use std::{
    sync::{Arc, Mutex},
    time::Duration,
};
use tauri::{
    Manager, WebviewWindow, WebviewWindowBuilder,
    menu::{Menu, MenuItem},
    tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent},
};

struct TrayLabels([MenuItem<tauri::Wry>; 3]);

pub fn update_language(w: &WebviewWindow, lang: Language) {
    if let Some(labels) = w.try_state::<TrayLabels>() {
        for (item, label) in labels.0.iter().zip(lang.menu()) {
            let _ = item.set_text(label);
        }
    }
}

#[tauri::command]
async fn bridge(window: WebviewWindow, method: String, args: Vec<Value>) -> Result<Value> {
    if window.label() != "main" {
        return Err(INVALID.into());
    }
    tauri::async_runtime::spawn_blocking(move || {
        let shared = window.state::<Shared>();
        if method == "VoiceDownload" && args.is_empty() {
            let result = Host::download(&shared, &window);
            let lang = shared.lock().map_err(|_| INVALID)?.prefs.language;
            return result.map_err(|err| lang.public_error(err));
        }
        let mut h = shared.lock().map_err(|_| INVALID)?;
        let v = h
            .invoke(&window, &method, args)
            .map_err(|err| h.prefs.language.public_error(err))?;
        if h.diagnostic && method == "Ready" {
            h.diagnose(true)?;
            h.exit(&window);
            window.app_handle().exit(0);
        }
        Ok(v)
    })
    .await
    .map_err(|_| INVALID)?
}

pub(crate) fn show(w: &WebviewWindow) {
    crate::foreground::remember(w);
    let _ = w.unminimize();
    let _ = w.show();
    let _ = w.set_focus();
}
pub(crate) fn theme_icons(w: &WebviewWindow, dark: bool) {
    let app = w.app_handle();
    let Some(source) = app.default_window_icon() else {
        return;
    };
    let mut pixels = source.rgba().to_owned();
    if dark {
        for pixel in pixels.as_chunks_mut::<4>().0 {
            // Preserve the logo's black arrow and the original alpha edges.
            let tint = u16::from(pixel[2]);
            for (channel, value) in pixel.iter_mut().zip([255u16, 136, 56]) {
                *channel = (value * tint / 255) as u8;
            }
        }
    }
    let icon = tauri::image::Image::new_owned(pixels, source.width(), source.height());
    let _ = w.set_icon(icon.clone());
    if let Some(tray) = app.tray_by_id("dive") {
        let _ = tray.set_icon(Some(icon));
    }
}
fn menu(w: WebviewWindow, cmd: String) {
    if cmd == "show" {
        show(&w);
        return;
    }
    std::thread::spawn(move || {
        let state = w.state::<Shared>();
        if let Ok(mut h) = state.lock() {
            match cmd.as_str() {
                "stop" => h.stop(&w),
                "exit" => {
                    h.exit(&w);
                    w.app_handle().exit(0);
                }
                "close" if h.prefs.tray => {
                    h.end(&w, "");
                    let _ = w.hide();
                }
                "close" => {
                    h.exit(&w);
                    w.app_handle().exit(0);
                }
                _ => {}
            }
        }
    });
}
fn resource(path: &str) -> Option<(&'static str, std::path::PathBuf)> {
    let name = path.strip_prefix("/dive-asr/")?;
    let mime = match name {
        "check.wav" => "audio/wav",
        "v2.0.4/sherpa-onnx-wasm-main-vad-asr.data" => "application/octet-stream",
        "v2.0.4/sherpa-onnx-wasm-main-vad-asr.wasm" => "application/wasm",
        "v2.0.4/sherpa-onnx-asr.js" | "v2.0.4/sherpa-onnx-wasm-main-vad-asr.js" => {
            "text/javascript"
        }
        _ => return None,
    };
    Some((mime, os::app_dir().ok()?.join("worker/dive-asr").join(name)))
}
pub fn run(mode: String) -> std::result::Result<(), Box<dyn std::error::Error>> {
    let diag = mode.starts_with("--check");
    if mode == "--check-speech" {
        crate::voice_config::check_server(&os::data_dir()?)?;
        return Ok(());
    }
    let state = Arc::new(Mutex::new(Host::new(diag)?));
    if mode == "--check" {
        state.lock().unwrap().diagnose(false)?;
        return Ok(());
    }
    let mut builder = tauri::Builder::default();
    if !diag {
        builder = builder.plugin(tauri_plugin_single_instance::init(|app, _, _| {
            if let Some(w) = app.get_webview_window("main") {
                show(&w)
            }
        }));
    }
    let app = builder
        .manage(state.clone())
        .manage(crate::foreground::Panel::default())
        .invoke_handler(tauri::generate_handler![bridge])
        .setup(move |app| {
            let win = WebviewWindowBuilder::from_config(app, &app.config().app.windows[0])?
                // Capture, endpointing and PCM playback stay on the same page
                // when the local session is folded into the desktop badge.
                .additional_browser_args("--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows")
                .initialization_script(if matches!(mode.as_str(), "--pair" | "--connect") {
                    "window.__DIVE_CONNECTION__=true"
                } else {
                    ""
                })
                .on_new_window(|_, _| tauri::webview::NewWindowResponse::Deny)
                .on_navigation(|url| {
                    url.host_str() == Some("tauri.localhost")
                        && matches!(url.scheme(), "http" | "https")
                        && matches!(url.path(), "/" | "/index.html")
                })
                .on_web_resource_request(|req, res| {
                    if let Some((mime, path)) = resource(req.uri().path()) {
                        let Ok(bytes) = std::fs::read(path) else {
                            *res.status_mut() = tauri::http::StatusCode::NOT_FOUND;
                            return;
                        };
                        res.headers_mut().remove("content-length");
                        res.headers_mut()
                            .insert("content-type", mime.parse().unwrap());
                        res.headers_mut()
                            .insert("cache-control", "no-store".parse().unwrap());
                        *res.status_mut() = tauri::http::StatusCode::OK;
                        *res.body_mut() = bytes.into();
                    }
                })
                .build()?;
            let w = win.clone();
            win.on_window_event(move |ev| {
                if let tauri::WindowEvent::CloseRequested { api, .. } = ev {
                    api.prevent_close();
                    menu(w.clone(), "close".into());
                }
            });
            if diag {
                let h = app.handle().clone();
                std::thread::spawn(move || {
                    std::thread::sleep(Duration::from_secs(20));
                    h.exit(2)
                });
                return Ok(());
            }
            let [open_text,stop_text,exit_text]=state.lock().unwrap().prefs.language.menu();
            let open = MenuItem::with_id(app, "show", open_text, true, None::<&str>)?;
            let stop = MenuItem::with_id(app, "stop", stop_text, true, None::<&str>)?;
            let exit = MenuItem::with_id(app, "exit", exit_text, true, None::<&str>)?;
            let popup = Menu::with_items(app, &[&open, &stop, &exit])?;
            app.manage(TrayLabels([open,stop,exit]));
            let w = win.clone();
            let tray = TrayIconBuilder::with_id("dive")
                .icon(app.default_window_icon().unwrap().clone())
                .tooltip("AwesomeDive")
                .show_menu_on_left_click(false)
                .menu(&popup)
                .on_menu_event(move |_, ev| menu(w.clone(), ev.id().as_ref().to_owned()))
                .on_tray_icon_event(|tray, ev| {
                    if matches!(
                        ev,
                        TrayIconEvent::Click {
                            button: MouseButton::Left,
                            button_state: MouseButtonState::Up,
                            ..
                        }
                    ) && let Some(w) = tray.app_handle().get_webview_window("main")
                    {
                        show(&w)
                    }
                })
                .build(app)?;
            if mode == "--pair" {
                Host::installer_pair(state.clone(), win.clone());
            }
            if mode != "--tray" {
                show(&win)
            }
            std::thread::spawn(move || {
                let mut old = String::new();
                loop {
                    std::thread::sleep(Duration::from_millis(900));
                    let tip = {
                        let Ok(mut h) = state.try_lock() else {
                            continue;
                        };
                        if h.quitting {
                            return;
                        }
                        h.refresh(&win)
                    };
                    if tip != old {
                        let _ = tray.set_tooltip(Some(&tip));
                        old = tip;
                    }
                }
            });
            Ok(())
        })
        .build(tauri::generate_context!())?;
    app.run(|app, ev| {
        if let tauri::RunEvent::Exit = ev
            && let Some(w) = app.get_webview_window("main")
        {
            let h = app.state::<Shared>();
            if let Ok(mut state) = h.try_lock() {
                state.exit(&w);
            }
        }
    });
    Ok(())
}

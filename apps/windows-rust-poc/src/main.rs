#![windows_subsystem = "windows"]

mod appearance;
mod native;
mod panel;
mod pictures;
mod smoke;
mod store;

use gpui_kit::*;
use std::{path::PathBuf, rc::Rc};
use store::Store;

#[derive(Debug)]
enum Command {
    Toggle,
    Hide,
    FinishHide(usize),
    Appearance,
    Release,
    Quit,
}

fn database() -> Result<Store, Box<dyn std::error::Error>> {
    let folder = PathBuf::from(std::env::var("LOCALAPPDATA")?).join("ClipRustPoc");
    std::fs::create_dir_all(&folder)?;
    Ok(Store::open(&folder.join("sample.sqlite3"))?)
}

fn main() {
    let smoke_mode = std::env::args().any(|arg| arg == "--smoke-test");
    let mut check = smoke_mode.then(smoke::Smoke::default);
    let db = if smoke_mode {
        Rc::new(Store::open(std::path::Path::new(":memory:")).unwrap())
    } else {
        match database() {
            Ok(db) => Rc::new(db),
            Err(e) => return native::error(&format!("无法打开示例数据库：{e}")),
        }
    };
    gpui_kit::application()
        .with_assets(assets::Assets)
        .with_quit_mode(QuitMode::Explicit)
        .run(move |cx| {
            gpui_kit::init(cx);
            let (tx, rx) = async_channel::unbounded();
            let tray = match native::Tray::new(tx.clone()) {
                Ok(tray) => tray,
                Err(e) => {
                    native::error(&format!("无法创建托盘：{e}"));
                    cx.quit();
                    return;
                }
            };
            tx.try_send(Command::Toggle).unwrap();
            // Serialize commands, including those received during asynchronous window creation.
            cx.spawn(async move |cx| {
                let hotkey = tray.hotkey;
                let mut handle: Option<(AnyWindowHandle, Entity<panel::Panel>)> = None;
                let mut generation = 0usize;
                let mut shown = false;
                while let Ok(command) = rx.recv().await {
                    if matches!(command, Command::Quit) {
                        break;
                    }
                    if matches!(command, Command::Appearance) {
                        if let Some((id, view)) = &handle {
                            cx.update(|cx| {
                                let _ = id.update(cx, |_, w, cx| {
                                    view.update(cx, |panel, cx| panel.appearance(w, cx))
                                });
                            });
                        }
                        continue;
                    }
                    if let Command::FinishHide(token) = command {
                        if token != generation {
                            continue;
                        }
                    } else {
                        generation += 1;
                    }
                    if matches!(command, Command::Toggle) && handle.is_none() {
                        let store = db.clone();
                        let sender = tx.clone();
                        let open = cx.update(|cx| {
                            let bounds = Bounds::centered(None, size(px(480.), px(680.)), cx);
                            let options = WindowOptions {
                                window_bounds: Some(WindowBounds::Windowed(bounds)),
                                titlebar: Some(TitlebarOptions {
                                    title: Some("Clip · Rust 原型".into()),
                                    appears_transparent: true,
                                    ..Default::default()
                                }),
                                is_minimizable: false,
                                is_resizable: false,
                                ..Default::default()
                            };
                            gpui_kit::open_window(options, cx, move |window, cx| {
                                let close = sender.clone();
                                window.on_window_should_close(cx, move |_, _| {
                                    let _ = close.try_send(Command::Hide);
                                    false
                                });
                                cx.new(|cx| panel::Panel::new(store, sender, hotkey, window, cx))
                            })
                        });
                        match open.await {
                            Ok((id, view)) => {
                                cx.update(|cx| {
                                    if smoke_mode {
                                        view.update(cx, |panel, cx| panel.check_multi_select(cx));
                                    }
                                    let _ = id.update(cx, |_, window, cx| {
                                        base::Root::update(window, cx, |root, _, cx| {
                                            root.style().background =
                                                Some(transparent_black().into());
                                            cx.notify();
                                        });
                                    });
                                });
                                handle = Some((id, view));
                                shown = true;
                            }
                            Err(e) => {
                                native::error(&format!("无法打开 Clip 窗口：{e}"));
                                break;
                            }
                        }
                    } else if let Some((id, view)) = &handle {
                        let show = matches!(command, Command::Toggle) && !shown;
                        let animate = cx.update(|cx| view.read(cx).palette.motion);
                        if shown
                            && !show
                            && animate
                            && matches!(command, Command::Hide | Command::Toggle)
                        {
                            shown = false;
                            cx.update(|cx| view.update(cx, |p, cx| p.disappear(cx)));
                            let sender = tx.clone();
                            let token = generation;
                            cx.spawn(async move |cx| {
                                cx.background_executor()
                                    .timer(std::time::Duration::from_millis(90))
                                    .await;
                                let _ = sender.try_send(Command::FinishHide(token));
                            })
                            .detach();
                            continue;
                        }
                        let release = matches!(command, Command::Release)
                            || (!show && db.enabled("release").unwrap_or(false));
                        let result = cx.update(|cx| {
                            id.update(cx, |_, window, cx| {
                                if release {
                                    window.remove_window();
                                } else {
                                    if show {
                                        view.update(cx, |panel, cx| panel.appear(window, cx));
                                    }
                                    native::visible(window, show);
                                }
                            })
                        });
                        if release || result.is_err() {
                            handle = None;
                        }
                        shown = show && handle.is_some();
                    }
                    if let Some(check) = check.as_mut() {
                        cx.background_executor()
                            .timer(std::time::Duration::from_millis(350))
                            .await;
                        cx.update(|cx| check.advance(cx, &tray, &db, &tx));
                    }
                }
                drop(tray);
                cx.update(|cx| cx.quit());
            })
            .detach();
        });
}

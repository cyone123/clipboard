#![windows_subsystem = "windows"]

mod appearance;
mod clipboard;
mod native;
mod panel;
mod smoke;
mod store;

use gpui_kit::*;
use std::{path::PathBuf, rc::Rc};
use store::Store;

#[derive(Debug)]
enum Command {
    Toggle,
    Capture(u32),
    Recorded(i64),
    Write(i64, bool),
    Written(Option<native::Target>, bool, u32),
    Status(String),
    Hide,
    FinishHide(usize),
    Appearance,
    Release,
    Quit,
}

fn database_path() -> std::io::Result<PathBuf> {
    let folder = PathBuf::from(
        std::env::var_os("LOCALAPPDATA").ok_or_else(|| std::io::Error::other("LOCALAPPDATA"))?,
    )
    .join("ClipRustPoc");
    std::fs::create_dir_all(&folder)?;
    Ok(folder.join("history.sqlite3"))
}

enum Job {
    Read(u32),
    Write(i64, bool, Option<native::Target>),
}

fn worker(
    db: Store,
    owner: usize,
    rx: async_channel::Receiver<Job>,
    tx: async_channel::Sender<Command>,
) {
    let owner = owner as windows_sys::Win32::Foundation::HWND;
    while let Ok(job) = rx.recv_blocking() {
        let result = match job {
            Job::Read(seq) => {
                if unsafe { windows_sys::Win32::System::DataExchange::GetClipboardSequenceNumber() }
                    != seq
                {
                    continue;
                }
                match clipboard::read(owner) {
                    Ok(Some((capture, source))) => match db.capture(capture, &source) {
                        Ok(id) => Command::Recorded(id),
                        Err(_) => Command::Status("无法保存剪贴板记录".into()),
                    },
                    Ok(None) => continue,
                    Err(_) => Command::Status("剪贴板忙或图片格式不受支持".into()),
                }
            }
            Job::Write(id, paste, target) => match db
                .payload(id)
                .map_err(std::io::Error::other)
                .and_then(|data| clipboard::write(owner, data))
            {
                Ok(seq) => Command::Written(target, paste, seq),
                Err(_) => Command::Status("写入剪贴板失败，请重试".into()),
            },
        };
        if tx.try_send(result).is_err() {
            break;
        }
    }
}

fn main() {
    let smoke_mode = std::env::args().any(|arg| arg == "--smoke-test");
    let mut check = smoke_mode.then(smoke::Smoke::default);
    let path = if smoke_mode {
        PathBuf::from(":memory:")
    } else {
        match database_path() {
            Ok(p) => p,
            Err(e) => return native::error(&e.to_string()),
        }
    };
    let db = match Store::open(&path) {
        Ok(store) => Rc::new(store),
        Err(e) => return native::error(&format!("无法打开历史数据库：{e}")),
    };
    if smoke_mode {
        for text in ["测试一", "测试二"] {
            db.capture(store::Capture::text(text.into()), "Smoke")
                .unwrap();
        }
    } else if let Err(e) = db.purge() {
        return native::error(&e.to_string());
    }
    gpui_kit::application()
        .with_assets(assets::Assets)
        .with_quit_mode(QuitMode::Explicit)
        .run(move |cx| {
            gpui_kit::init(cx);
            let (tx, rx) = async_channel::unbounded();
            let tray = match native::Tray::new(tx.clone(), !smoke_mode) {
                Ok(tray) => tray,
                Err(e) => {
                    native::error(&format!("无法创建托盘或注册剪贴板监听：{e}"));
                    cx.quit();
                    return;
                }
            };
            let (jobs, work) = async_channel::unbounded();
            let owner = tray.owner() as usize;
            let background = if smoke_mode {
                None
            } else {
                let db = match Store::open(&path) {
                    Ok(db) => db,
                    Err(e) => {
                        native::error(&e.to_string());
                        cx.quit();
                        return;
                    }
                };
                let notify = tx.clone();
                Some(std::thread::spawn(move || worker(db, owner, work, notify)))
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
                    match command {
                        Command::Capture(seq) => {
                            let _ = jobs.try_send(Job::Read(seq));
                            continue;
                        }
                        Command::Recorded(record) => {
                            if let Some((_, view)) = &handle {
                                cx.update(|cx| view.update(cx, |p, cx| p.recorded(record, cx)));
                            }
                            continue;
                        }
                        Command::Write(record, paste) => {
                            if !smoke_mode {
                                let _ = jobs.try_send(Job::Write(
                                    record,
                                    paste,
                                    native::Target::current(),
                                ));
                            }
                            continue;
                        }
                        Command::Written(target, paste, seq) => {
                            let mut sent = false;
                            if paste
                                && shown
                                && target == native::Target::current()
                                && let Some(target) = target
                                && handle.as_ref().is_some_and(|(id, _)| {
                                    cx.update(|cx| {
                                        id.update(cx, |_, w, _| w.is_window_active())
                                            .unwrap_or(false)
                                    })
                                })
                                && clipboard::owns(tray.owner(), seq)
                                && target.activate()
                            {
                                for _ in 0..20 {
                                    cx.background_executor()
                                        .timer(std::time::Duration::from_millis(15))
                                        .await;
                                    if target.ready() {
                                        sent = clipboard::owns(tray.owner(), seq) && target.paste();
                                        break;
                                    }
                                }
                            }
                            let next = if sent {
                                Command::Hide
                            } else if !clipboard::owns(tray.owner(), seq) {
                                Command::Status("剪贴板已变化，请重试".into())
                            } else if paste {
                                Command::Status("已复制，未能自动粘贴，请按 Ctrl+V".into())
                            } else {
                                Command::Status("已复制".into())
                            };
                            let _ = tx.try_send(next);
                            continue;
                        }
                        Command::Status(msg) => {
                            if let Some((_, view)) = &handle {
                                cx.update(|cx| view.update(cx, |p, cx| p.status(msg, cx)));
                            }
                            continue;
                        }
                        _ => {}
                    }
                    if matches!(command, Command::Toggle) {
                        if !smoke_mode
                            && shown
                            && let Some((id, _)) = &handle
                            && cx.update(|cx| {
                                id.update(cx, |_, w, _| !w.is_window_active())
                                    .unwrap_or(false)
                            })
                        {
                            shown = false;
                        }
                        if !shown {
                            native::Target::remember_foreground();
                        }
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
                                is_movable: true,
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
                                        native::track_target(window);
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
                            let _ = db.purge();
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
                drop(jobs);
                if let Some(worker) = background {
                    let _ = cx
                        .background_executor()
                        .spawn(async move { worker.join() })
                        .await;
                }
                let _ = db.purge();
                drop(tray);
                cx.update(|cx| cx.quit());
            })
            .detach();
        });
}

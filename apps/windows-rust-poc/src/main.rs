#![windows_subsystem = "windows"]

mod appearance;
mod clipboard;
mod dav;
mod lan;
mod native;
mod panel;
mod placement;
mod retention;
mod smoke;
mod store;

use gpui_kit::*;
use std::{path::PathBuf, rc::Rc};
use store::Store;

#[derive(Debug)]
enum Command {
    Toggle,
    FileRetry(String, String, Vec<lan::files::Entry>),
    Lan(lan::Action),
    Dav(Box<dav::Action>),
    LanView(Box<lan::View>),
    Synced,
    Trimmed,
    Live(i64, std::time::Instant),
    Capture(u32),
    Recorded(i64),
    Write(i64, bool),
    Written(Result<u32, ()>),
    Deactivated,
    Status(String),
    Hide,
    FinishHide(usize),
    Appearance,
    Placement(placement::Placement),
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
    Trim,
    Read(u32),
    Live(i64, std::time::Instant),
    Write(i64),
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
            Job::Trim => match db.trim() {
                Ok(0) => continue,
                Ok(_) => Command::Trimmed,
                Err(_) => Command::Status("自动清理失败，请检查存储空间".into()),
            },
            Job::Read(seq) => {
                if unsafe { windows_sys::Win32::System::DataExchange::GetClipboardSequenceNumber() }
                    != seq
                {
                    continue;
                }
                match clipboard::read(owner) {
                    Ok(Some((capture, source))) => {
                        if let store::Payload::Png(ref png) = capture.data {
                            if let Err(message) = retention::image_check(&db.db, png.len()) {
                                let _ = tx.try_send(Command::Status(message));
                                continue;
                            }
                        }
                        match db.capture(capture, &source) {
                            Ok(id) => Command::Recorded(id),
                            Err(_) => Command::Status("无法保存剪贴板记录".into()),
                        }
                    }
                    Ok(None) => continue,
                    Err(_) => Command::Status("剪贴板忙或图片格式不受支持".into()),
                }
            }
            Job::Live(id, expires) => {
                if std::time::Instant::now() >= expires
                    || !db.enabled("lan_receive").unwrap_or(false)
                {
                    continue;
                }
                if db
                    .payload(id)
                    .map_err(std::io::Error::other)
                    .and_then(|data| clipboard::write(owner, data))
                    .is_ok()
                {
                    continue;
                }
                Command::Status("实时剪贴板更新失败，请从历史手动复制".into())
            }
            Job::Write(id) => Command::Written(
                db.payload(id)
                    .map_err(std::io::Error::other)
                    .and_then(|data| clipboard::write(owner, data))
                    .map_err(|_| ()),
            ),
        };
        if tx.try_send(result).is_err() {
            break;
        }
    }
}

fn main() {
    let cycle = std::env::args().any(|arg| arg == "--hotkey-test");
    let smoke_mode = cycle || std::env::args().any(|arg| arg == "--smoke-test");
    let mut check = (smoke_mode && !cycle).then(smoke::Smoke::default);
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
    } else if let Err(e) = db.purge().and_then(|_| db.trim()) {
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
            let mut stress = cycle.then(|| smoke::HotkeyTest::start(cx, &db, owner, tx.clone()));
            tx.try_send(Command::Toggle).unwrap();
            let mut service = lan::Service::default();
            let mut network = lan::View::default();
            let mut cloud = dav::Service::new(&db);
            if !smoke_mode {
                let timer = tx.clone();

                cx.spawn(async move |cx| {
                    while timer
                        .try_send(Command::Dav(Box::new(dav::Action::Tick)))
                        .is_ok()
                    {
                        cx.background_executor()
                            .timer(std::time::Duration::from_secs(300))
                            .await;
                    }
                })
                .detach();
            }
            if !smoke_mode && db.enabled("lan_enabled").unwrap_or(false) {
                tx.try_send(Command::Lan(lan::Action::Enable(
                    db.option("lan_port", 47381, 65536) as u16,
                )))
                .unwrap();
            }
            // Serialize commands, including those received during asynchronous window creation.
            cx.spawn(async move |cx| {
                let hotkey = tray.hotkey;
                let mut handle: Option<(AnyWindowHandle, Entity<panel::Panel>)> = None;
                let mut generation = 0usize;
                let mut shown = false;
                let mut smoke_reopen = false;
                // A pending write belongs to one showing of the panel only.
                let mut pending = None;
                let mut target: Option<native::Target> = None;
                while let Ok(mut command) = rx.recv().await {
                    if let Some(test) = &mut stress {
                        test.observe(&command, handle.is_none());
                    }
                    if matches!(command, Command::Quit) {
                        break;
                    }
                    match command {
                        Command::Placement(bounds) => {
                            if bounds.save(&db).is_err() {
                                let _ = tx.try_send(Command::Status("窗口位置保存失败".into()));
                            }
                            continue;
                        }
                        Command::Dav(action) => {
                            if matches!(*action, dav::Action::Tick) {
                                let _ = jobs.try_send(Job::Trim);
                            }
                            if smoke_mode {
                                continue;
                            }
                            if matches!(*action, dav::Action::Save(_) | dav::Action::Probe(_))
                                && service.running()
                            {
                                cloud.view.status = "请先关闭局域网同步".into();
                            } else {
                                cloud.act(*action, &db, &path, tx.clone());
                            }
                            if let Some((id, view)) = &handle {
                                cx.update(|cx| {
                                    let _ = id.update(cx, |_, window, cx| {
                                        view.update(cx, |p, cx| {
                                            p.update_cloud(cloud.view.clone(), window, cx)
                                        })
                                    });
                                });
                            }
                            continue;
                        }
                        Command::Lan(action) => {
                            if matches!(action, lan::Action::Enable(_))
                                && (cloud.view.enabled || cloud.view.busy)
                            {
                                let _ = tx.try_send(Command::Status("请先关闭 WebDAV 同步".into()));
                                continue;
                            }
                            if smoke_mode {
                                continue;
                            }
                            if matches!(action, lan::Action::Disable) {
                                let _ = db.set("lan_enabled", false);
                                let _ = tx.try_send(Command::LanView(Box::default()));
                            }
                            if service.act(action, &path, tx.clone()).is_err() {
                                let _ = tx.try_send(Command::Status(
                                    "无法启动局域网同步，请检查端口".into(),
                                ));
                            }
                            continue;
                        }
                        Command::FileRetry(peer, id, entries) => {
                            if let Some((_, view)) = &handle {
                                cx.update(|cx| {
                                    view.update(cx, |p, cx| p.file_retry(peer, id, entries, cx))
                                });
                            }
                            continue;
                        }
                        Command::LanView(state) => {
                            if state.files.rows.iter().any(|r| {
                                !r.out
                                    && r.state == "pending"
                                    && !network.files.rows.iter().any(|old| old.id == r.id)
                            }) {
                                tray.invite();
                            }
                            network = *state;
                            if let Some((_, view)) = &handle {
                                cx.update(|cx| {
                                    view.update(cx, |p, cx| {
                                        p.network = network.clone();
                                        cx.notify()
                                    })
                                });
                            }
                            continue;
                        }
                        Command::Synced | Command::Trimmed => {
                            if matches!(command, Command::Synced) {
                                let _ = jobs.try_send(Job::Trim);
                            }
                            if let Some((_, view)) = &handle {
                                cx.update(|cx| view.update(cx, |p, cx| p.synced(cx)));
                            }
                            continue;
                        }
                        Command::Live(id, expires) => {
                            if pending.is_none() && network.enabled {
                                let _ = jobs.try_send(Job::Live(id, expires));
                            }
                            continue;
                        }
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
                            if shown
                                && !smoke_mode
                                && pending.is_none()
                                && jobs.try_send(Job::Write(record)).is_ok()
                            {
                                pending = Some((generation, paste));
                            }
                            continue;
                        }
                        Command::Written(result) => {
                            let Some((token, paste)) = pending.take() else {
                                continue;
                            };
                            if !shown || token != generation {
                                continue;
                            }
                            let Some((id, view)) = &handle else { continue };
                            let seq = match result {
                                Ok(seq) => seq,
                                Err(()) => {
                                    cx.update(|cx| {
                                        view.update(cx, |p, cx| {
                                            p.status("写入剪贴板失败，请重试".into(), cx)
                                        })
                                    });
                                    continue;
                                }
                            };
                            let owned = clipboard::owns(tray.owner(), seq);
                            if !owned || !paste {
                                let msg = if owned {
                                    "已复制"
                                } else {
                                    "剪贴板已变化，请重试"
                                };
                                cx.update(|cx| view.update(cx, |p, cx| p.status(msg.into(), cx)));
                                continue;
                            }
                            // Never raise the old editor after a deliberate focus change.
                            let hidden = cx.update(|cx| {
                                id.update(cx, |_, w, cx| {
                                    if !native::foreground(w) {
                                        return false;
                                    }
                                    native::visible(w, false, cx);
                                    true
                                })
                                .unwrap_or(false)
                            });
                            if !hidden {
                                continue;
                            }
                            shown = false;
                            let sent = if let Some(editor) = target
                                && editor.activate()
                            {
                                cx.background_executor()
                                    .timer(std::time::Duration::from_millis(80))
                                    .await;
                                clipboard::owns(tray.owner(), seq) && editor.paste()
                            } else {
                                false
                            };
                            if !sent {
                                let message = if clipboard::owns(tray.owner(), seq) {
                                    "内容已复制，未能自动粘贴，请手动 Ctrl+V。"
                                } else {
                                    "剪贴板已变化，请重试。"
                                };
                                cx.update(|cx| {
                                    let _ = id.update(cx, |_, w, cx| {
                                        view.update(cx, |p, cx| p.status(message.into(), cx));
                                        native::visible(w, true, cx);
                                    });
                                });
                                shown = true;
                                continue;
                            }
                            // Already hidden. Only the optional release is left.
                            if !db.enabled("release").unwrap_or(false) {
                                continue;
                            }
                            command = Command::Release;
                        }
                        Command::Deactivated => {
                            // WM_ACTIVATEAPP is queued, so foreground changes can settle first.
                            if !shown
                                || native::app_active()
                                || handle
                                    .as_ref()
                                    .is_some_and(|(_, view)| cx.update(|cx| view.read(cx).picking))
                            {
                                continue;
                            }
                        }
                        Command::Status(msg) => {
                            if let Some((_, view)) = &handle {
                                cx.update(|cx| view.update(cx, |p, cx| p.status(msg, cx)));
                            }
                            continue;
                        }
                        _ => {}
                    }
                    // A second toggle can interrupt the 90 ms hide animation
                    // while Clip still owns focus. Keep the original editor then.
                    if matches!(command, Command::Toggle) && !shown && !native::app_active() {
                        target = native::Target::foreground();
                    }
                    if matches!(command, Command::Appearance) {
                        if let Some((id, view)) = &handle {
                            cx.update(|cx| {
                                let _ = id.update(cx, |_, w, cx| {
                                    placement::constrain(native::hwnd(w), None);
                                    w.bounds_changed(cx);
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
                                // Windows creates PopUp as WS_EX_TOOLWINDOW from the first frame.
                                kind: WindowKind::PopUp,
                                window_bounds: Some(WindowBounds::Windowed(bounds)),
                                titlebar: Some(TitlebarOptions {
                                    title: Some("Clip · Rust 原型".into()),
                                    appears_transparent: true,
                                    ..Default::default()
                                }),
                                is_movable: true,
                                is_minimizable: false,
                                is_resizable: true,
                                window_min_size: Some(size(px(464.), px(520.))),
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
                                    view.update(cx, |p, _| {
                                        p.network = network.clone();
                                        p.cloud = cloud.view.clone();
                                    });
                                    if smoke_mode && !cycle && !smoke_reopen {
                                        view.update(cx, |panel, cx| panel.check_multi_select(cx));
                                    }
                                    let _ = id.update(cx, |_, window, cx| {
                                        if smoke_mode && !cycle {
                                            if smoke_reopen {
                                                view.update(cx, |p, cx| p.check_lan(window, cx));
                                            }
                                            smoke_reopen = true;
                                        }
                                        native::watch_activation(window);
                                        placement::install(native::hwnd(window), &db);
                                        native::visible(window, true, cx);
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
                                    native::visible(window, false, cx);
                                    window.remove_window();
                                } else {
                                    if show {
                                        view.update(cx, |panel, cx| {
                                            panel.appear(window, cx);
                                            if smoke_mode && !cycle {
                                                panel.open_dav(window, cx);
                                            }
                                        });
                                    }
                                    native::visible(window, show, cx);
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
                        if check.show_files()
                            && let Some((id, view)) = &handle
                        {
                            cx.update(|cx| {
                                let _ = id.update(cx, |_, w, cx| {
                                    view.update(cx, |p, cx| p.check_files(w, cx))
                                });
                            });
                            cx.background_executor()
                                .timer(std::time::Duration::from_millis(300))
                                .await;
                        }
                        cx.update(|cx| check.advance(cx, &tray, &db, &tx));
                    }
                }
                cloud.stop();
                service.stop();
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

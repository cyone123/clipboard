use crate::{
    Command,
    appearance::{Material, Options, Palette},
    native,
    store::Store,
};
use async_channel::Sender;
use gpui_kit::{App, WindowId};
use windows_sys::Win32::{
    Foundation::HWND,
    Graphics::Dwm::{DWMWA_SYSTEMBACKDROP_TYPE, DwmGetWindowAttribute},
    UI::WindowsAndMessaging::*,
};

#[derive(Default)]
pub struct Smoke {
    step: usize,
    initial: Option<(WindowId, HWND)>,
    hit: Option<std::thread::JoinHandle<(isize, isize)>>,
}

impl Smoke {
    pub fn show_files(&self) -> bool {
        self.step == 4
    }
    pub fn advance(&mut self, cx: &mut App, tray: &native::Tray, db: &Store, tx: &Sender<Command>) {
        let windows = cx.windows();
        assert!(tray.hotkey, "Hotkey registration failed");
        if self.step == 3 {
            assert!(windows.is_empty());
            assert_eq!(unsafe { IsWindow(self.initial.unwrap().1) }, 0);
            tray.simulate_toggle(true);
        } else {
            assert_eq!(windows.len(), 1);
            let id = windows[0];
            let hwnd = id.update(cx, |_, window, _| native::hwnd(window)).unwrap();
            assert_eq!(unsafe { IsWindowVisible(hwnd) } != 0, self.step != 1);
            let style = unsafe { GetWindowLongW(hwnd, GWL_EXSTYLE) } as u32;
            assert_ne!(style & WS_EX_TOOLWINDOW, 0);
            assert_eq!(style & WS_EX_APPWINDOW, 0);
            assert_eq!(style & WS_EX_TOPMOST != 0, self.step != 1);
            let identity = (id.window_id(), hwnd);
            match self.step {
                0 => {
                    id.update(cx, |_, window, cx| {
                        for (i, expected) in Material::ALL.into_iter().enumerate() {
                            let p = Palette::apply(
                                Options {
                                    material: i,
                                    theme: 1 + i % 2,
                                    motion: 2,
                                },
                                window,
                                cx,
                            );
                            assert!(cx.reduce_motion());
                            let mut actual = 0u32;
                            let result = unsafe {
                                DwmGetWindowAttribute(
                                    hwnd,
                                    DWMWA_SYSTEMBACKDROP_TYPE as u32,
                                    (&mut actual as *mut u32).cast(),
                                    4,
                                )
                            };
                            if result >= 0 {
                                assert_eq!(actual, p.actual as u32);
                            }
                            eprintln!("Backdrop {expected:?} -> {:?} (DWM {actual})", p.actual);
                        }
                        Palette::apply(Options::default(), window, cx);
                    })
                    .unwrap();
                    self.initial = Some(identity);
                    // Send only to the test window. Its message loop needs to be
                    // free to process GPUI hit testing, so probe off the UI thread.
                    let raw = hwnd as usize;
                    let sender = tx.clone();
                    self.hit = Some(std::thread::spawn(move || {
                        let result = hit_test(raw as HWND);
                        sender.try_send(Command::Toggle).unwrap();
                        result
                    }));
                }
                1 => {
                    assert_eq!(Some(identity), self.initial);
                    let (title, close) = self.hit.take().unwrap().join().unwrap();
                    assert_eq!(
                        title,
                        windows_sys::Win32::UI::WindowsAndMessaging::HTCAPTION as isize
                    );
                    assert_ne!(title, close);
                    eprintln!("PASS: native draggable title, independent close button");
                    tray.simulate_toggle(false);
                }
                2 => {
                    assert_eq!(Some(identity), self.initial);
                    let before = crate::placement::Placement::current(hwnd).unwrap();
                    unsafe {
                        SetWindowPos(
                            hwnd,
                            std::ptr::null_mut(),
                            before.x,
                            before.y,
                            before.width + 32,
                            before.height - 32,
                            SWP_NOACTIVATE | SWP_NOZORDER,
                        );
                        SendMessageW(hwnd, WM_EXITSIZEMOVE, 0, 0);
                    }
                    db.set("release", true).unwrap();
                    tx.try_send(Command::Hide).unwrap();
                }
                4 => {
                    assert_ne!(Some(identity.0), self.initial.map(|pair| pair.0));
                    let restored = crate::placement::Placement::load(db).expect("saved placement");
                    assert_eq!(Some(restored), crate::placement::Placement::current(hwnd));
                    id.update(cx, |_, window, _| {
                        let mut client = windows_sys::Win32::Foundation::RECT::default();
                        assert_ne!(unsafe { GetClientRect(hwnd, &mut client) }, 0);
                        let viewport = window.viewport_size();
                        let scale = window.scale_factor();
                        assert_eq!(
                            (
                                (f32::from(viewport.width) * scale).round() as i32,
                                (f32::from(viewport.height) * scale).round() as i32,
                            ),
                            (client.right, client.bottom),
                            "GPUI viewport must match the restored client area"
                        );
                    })
                    .unwrap();
                    eprintln!("PASS: resized tool window and GPUI viewport restored after release");
                    eprintln!("PASS: tray, hotkey, hide, reuse, destroy, reopen");
                    tx.try_send(Command::Quit).unwrap();
                }
                _ => unreachable!(),
            }
        }
        self.step += 1;
    }
}

fn hit_test(hwnd: HWND) -> (isize, isize) {
    use windows_sys::Win32::{
        Foundation::{POINT, RECT},
        Graphics::Gdi::ClientToScreen,
        UI::WindowsAndMessaging::*,
    };
    unsafe {
        let mut rect = RECT::default();
        GetClientRect(hwnd, &mut rect);
        let probe = |x| {
            let mut point = POINT {
                x,
                y: rect.bottom * 30 / 680,
            };
            let packed = |p: POINT| ((p.y as u16 as usize) << 16 | p.x as u16 as usize) as isize;
            SendMessageW(hwnd, WM_MOUSEMOVE, 0, packed(point));
            ClientToScreen(hwnd, &mut point);
            SendMessageW(hwnd, WM_NCHITTEST, 0, packed(point))
        };
        (probe(rect.right / 2), probe(rect.right * 438 / 480))
    }
}

#[derive(Default)]
pub struct HotkeyTest {
    toggles: usize,
    foreground: usize,
    reopened: usize,
}

impl HotkeyTest {
    // Exercise both sides of the 90 ms hide animation.
    const DELAYS: [u64; 8] = [220, 125, 105, 95, 75, 40, 10, 150];
    const REPEATS: usize = 12;

    pub fn start(cx: &mut App, db: &Store, owner: usize, tx: Sender<Command>) -> Self {
        use std::time::Duration;
        db.set("release", true).unwrap();
        cx.spawn(async move |cx| {
            for delay in Self::DELAYS {
                for _ in 0..Self::REPEATS {
                    cx.background_executor()
                        .timer(Duration::from_millis(delay))
                        .await;
                    unsafe {
                        assert_ne!(PostMessageW(owner as HWND, WM_HOTKEY, 1, 0), 0);
                    }
                }
            }
            cx.background_executor()
                .timer(Duration::from_millis(400))
                .await;
            tx.try_send(Command::Quit).unwrap();
        })
        .detach();
        Self::default()
    }

    pub fn observe(&mut self, command: &Command, closed: bool) {
        match command {
            Command::Toggle => {
                self.foreground += usize::from(native::app_active());
                self.reopened += usize::from(closed && self.toggles > 0);
                self.toggles += 1;
            }
            Command::Quit => {
                assert_eq!(self.toggles, Self::DELAYS.len() * Self::REPEATS + 1);
                assert!(self.reopened > 0);
                eprintln!(
                    "PASS: {} toggles, {} recreations, {} toggles while active",
                    self.toggles, self.reopened, self.foreground
                );
            }
            _ => {}
        }
    }
}

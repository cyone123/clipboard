use crate::{Command, native, store::Store};
use async_channel::Sender;
use gpui_kit::{App, WindowId};
use windows_sys::Win32::{
    Foundation::HWND,
    UI::WindowsAndMessaging::{IsWindow, IsWindowVisible},
};

#[derive(Default)]
pub struct Smoke {
    step: usize,
    initial: Option<(WindowId, HWND)>,
}

impl Smoke {
    pub fn advance(&mut self, cx: &mut App, tray: &native::Tray, db: &Store, tx: &Sender<Command>) {
        let windows = cx.windows();
        assert!(tray.hotkey, "Ctrl+Alt+B registration failed");
        if self.step == 3 {
            assert!(windows.is_empty());
            assert_eq!(unsafe { IsWindow(self.initial.unwrap().1) }, 0);
            tray.simulate_toggle(true);
        } else {
            assert_eq!(windows.len(), 1);
            let id = windows[0];
            let hwnd = id.update(cx, |_, window, _| native::hwnd(window)).unwrap();
            assert_eq!(unsafe { IsWindowVisible(hwnd) } != 0, self.step != 1);
            let identity = (id.window_id(), hwnd);
            match self.step {
                0 => {
                    self.initial = Some(identity);
                    tray.simulate_toggle(true);
                }
                1 => {
                    assert_eq!(Some(identity), self.initial);
                    tray.simulate_toggle(false);
                }
                2 => {
                    assert_eq!(Some(identity), self.initial);
                    db.set("release", true).unwrap();
                    tx.try_send(Command::Hide).unwrap();
                }
                4 => {
                    assert_ne!(Some(identity.0), self.initial.map(|pair| pair.0));
                    eprintln!("PASS: tray, hotkey, hide, reuse, destroy, reopen");
                    tx.try_send(Command::Quit).unwrap();
                }
                _ => unreachable!(),
            }
        }
        self.step += 1;
    }
}

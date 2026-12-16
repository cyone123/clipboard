use crate::Command;
use async_channel::Sender;
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use std::{cell::OnceCell, ptr::null_mut};
use windows_sys::{
    Win32::{
        Foundation::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{Input::KeyboardAndMouse::*, Shell::*, WindowsAndMessaging::*},
    },
    core::w,
};

thread_local! { static EVENTS: OnceCell<Sender<Command>> = const { OnceCell::new() }; }
const TRAY: u32 = WM_APP + 11;

fn send(command: Command) {
    EVENTS.with(|events| {
        if let Some(tx) = events.get() {
            let _ = tx.try_send(command);
        }
    });
}

unsafe extern "system" fn dispatch(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    unsafe {
        match msg {
            WM_SETTINGCHANGE | WM_THEMECHANGED | WM_DWMCOLORIZATIONCOLORCHANGED => {
                send(Command::Appearance)
            }
            WM_HOTKEY => send(Command::Toggle),
            TRAY if lp as u32 == WM_LBUTTONUP => send(Command::Toggle),
            TRAY if lp as u32 == WM_RBUTTONUP => {
                let menu = CreatePopupMenu();
                AppendMenuW(menu, MF_STRING, 1, w!("显示 / 隐藏"));
                AppendMenuW(menu, MF_STRING, 2, w!("释放窗口"));
                AppendMenuW(menu, MF_SEPARATOR, 0, null_mut());
                AppendMenuW(menu, MF_STRING, 3, w!("退出 Clip 原型"));
                let mut pt = POINT::default();
                GetCursorPos(&mut pt);
                SetForegroundWindow(hwnd);
                let choice = TrackPopupMenu(
                    menu,
                    TPM_RETURNCMD | TPM_RIGHTBUTTON,
                    pt.x,
                    pt.y,
                    0,
                    hwnd,
                    null_mut(),
                );
                PostMessageW(hwnd, WM_NULL, 0, 0);
                DestroyMenu(menu);
                match choice {
                    1 => send(Command::Toggle),
                    2 => send(Command::Release),
                    3 => send(Command::Quit),
                    _ => (),
                }
            }
            _ => return DefWindowProcW(hwnd, msg, wp, lp),
        }
        0
    }
}

// This independent HWND remains alive when GPUI destroys its last panel.
pub struct Tray {
    data: NOTIFYICONDATAW,
    pub hotkey: bool,
}
impl Tray {
    pub fn new(tx: Sender<Command>) -> std::io::Result<Self> {
        EVENTS.with(|cell| cell.set(tx).unwrap());
        unsafe {
            let class = WNDCLASSW {
                lpfnWndProc: Some(dispatch),
                hInstance: GetModuleHandleW(null_mut()),
                lpszClassName: w!("ClipRustPrototypeHost"),
                ..Default::default()
            };
            if RegisterClassW(&class) == 0 {
                return Err(std::io::Error::last_os_error());
            }
            let hwnd = CreateWindowExW(
                0,
                class.lpszClassName,
                w!("Clip POC Host"),
                0,
                0,
                0,
                0,
                0,
                null_mut(),
                null_mut(),
                class.hInstance,
                null_mut(),
            );
            if hwnd.is_null() {
                return Err(std::io::Error::last_os_error());
            }
            let hotkey =
                RegisterHotKey(hwnd, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, b'B' as u32) != 0;
            // The project's single-entry ICO contains one PNG at the directory offset.
            let ico = include_bytes!("../../windows/Clipboard.App/Assets/Clip.ico");
            let offset = u32::from_le_bytes(ico[18..22].try_into().unwrap()) as usize;
            let icon = &ico[offset..];
            let mut data = NOTIFYICONDATAW {
                cbSize: size_of::<NOTIFYICONDATAW>() as u32,
                hWnd: hwnd,
                uID: 1,
                uFlags: NIF_MESSAGE | NIF_TIP | NIF_ICON,
                uCallbackMessage: TRAY,
                hIcon: CreateIconFromResourceEx(
                    icon.as_ptr(),
                    icon.len() as u32,
                    1,
                    0x30000,
                    20,
                    20,
                    0,
                ),
                ..Default::default()
            };
            let tip = if hotkey {
                "Clip 原型 · Ctrl + Alt + B"
            } else {
                "Clip 原型 · 快捷键已占用"
            };
            for (ch, value) in data.szTip.iter_mut().zip(tip.encode_utf16()) {
                *ch = value;
            }
            let tray = Self { data, hotkey };
            if tray.data.hIcon.is_null() || Shell_NotifyIconW(NIM_ADD, &tray.data) == 0 {
                return Err(std::io::Error::last_os_error());
            }
            Ok(tray)
        }
    }
}

impl Tray {
    pub fn simulate_toggle(&self, via_hotkey: bool) {
        let (message, param) = if via_hotkey {
            (WM_HOTKEY, 0)
        } else {
            (TRAY, WM_LBUTTONUP as LPARAM)
        };
        unsafe {
            assert_ne!(PostMessageW(self.data.hWnd, message, 1, param), 0);
        }
    }
}

impl Drop for Tray {
    fn drop(&mut self) {
        unsafe {
            Shell_NotifyIconW(NIM_DELETE, &self.data);
            UnregisterHotKey(self.data.hWnd, 1);
            DestroyIcon(self.data.hIcon);
            DestroyWindow(self.data.hWnd);
        }
    }
}

pub fn hwnd(window: &gpui_kit::Window) -> HWND {
    let RawWindowHandle::Win32(raw) = HasWindowHandle::window_handle(window).unwrap().as_raw()
    else {
        unreachable!()
    };
    raw.hwnd.get() as HWND
}

pub fn visible(window: &gpui_kit::Window, show: bool) {
    unsafe {
        ShowWindow(hwnd(window), if show { SW_SHOW } else { SW_HIDE });
    }
    if show {
        window.activate_window();
    }
}

pub fn error(message: &str) {
    let msg: Vec<u16> = message.encode_utf16().chain([0]).collect();
    unsafe {
        MessageBoxW(null_mut(), msg.as_ptr(), w!("Clip 原型"), MB_ICONERROR);
    }
}

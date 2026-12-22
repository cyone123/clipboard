use crate::Command;
use async_channel::Sender;
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use std::{cell::OnceCell, ptr::null_mut};
use windows_sys::{
    Win32::{
        Foundation::*,
        System::{
            DataExchange::*, LibraryLoader::GetModuleHandleW, Threading::GetCurrentProcessId,
        },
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
            WM_DISPLAYCHANGE
            | WM_SETTINGCHANGE
            | WM_THEMECHANGED
            | WM_DWMCOLORIZATIONCOLORCHANGED => send(Command::Appearance),
            WM_CLIPBOARDUPDATE => send(Command::Capture(GetClipboardSequenceNumber())),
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
    listening: bool,
}
impl Tray {
    pub fn new(tx: Sender<Command>, listen: bool) -> std::io::Result<Self> {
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
            let modifiers = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
            let hotkey = RegisterHotKey(hwnd, 1, modifiers, b'B' as u32) != 0
                || (!listen && {
                    eprintln!("Ctrl+Alt+B in use, testing with Ctrl+Alt+Shift+B");
                    RegisterHotKey(hwnd, 1, modifiers | MOD_SHIFT, b'B' as u32) != 0
                });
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
            let tray = Self {
                data,
                hotkey,
                listening: listen,
            };
            if listen && AddClipboardFormatListener(hwnd) == 0 {
                return Err(std::io::Error::last_os_error());
            }
            if tray.data.hIcon.is_null() || Shell_NotifyIconW(NIM_ADD, &tray.data) == 0 {
                return Err(std::io::Error::last_os_error());
            }
            Ok(tray)
        }
    }
}

impl Tray {
    pub fn invite(&self) {
        let mut data = self.data;
        data.uFlags = NIF_INFO;
        data.dwInfoFlags = NIIF_INFO;
        for (c, n) in data
            .szInfoTitle
            .iter_mut()
            .zip("Clip · 文件传输".encode_utf16())
        {
            *c = n;
        }
        for (c, n) in data
            .szInfo
            .iter_mut()
            .zip("收到新的文件邀请，请打开右下角的文件传输查看。".encode_utf16())
        {
            *c = n;
        }
        unsafe {
            Shell_NotifyIconW(NIM_MODIFY, &data);
        }
    }
    pub fn owner(&self) -> HWND {
        self.data.hWnd
    }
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
            if self.listening {
                RemoveClipboardFormatListener(self.data.hWnd);
            }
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

pub fn visible(window: &mut gpui_kit::Window, show: bool, cx: &mut gpui_kit::App) {
    let panel = hwnd(window);
    unsafe {
        let flags = SWP_NOMOVE | SWP_NOSIZE;
        if show {
            crate::placement::constrain(panel, None);
            // SetWindowPos delivers WM_SIZE synchronously while GPUI already
            // borrows this window. Read back the final client size before drawing.
            window.bounds_changed(cx);
            SetWindowPos(panel, HWND_TOPMOST, 0, 0, 0, 0, flags | SWP_SHOWWINDOW);
            SetForegroundWindow(panel);
        } else {
            ShowWindow(panel, SW_HIDE);
            SetWindowPos(panel, HWND_NOTOPMOST, 0, 0, 0, 0, flags | SWP_NOACTIVATE);
        }
    }
}

pub fn foreground(window: &gpui_kit::Window) -> bool {
    unsafe { GetForegroundWindow() == hwnd(window) }
}

pub fn app_active() -> bool {
    unsafe {
        let mut pid = 0;
        GetWindowThreadProcessId(GetForegroundWindow(), &mut pid);
        pid == GetCurrentProcessId()
    }
}

pub fn error(message: &str) {
    let msg: Vec<u16> = message.encode_utf16().chain([0]).collect();
    unsafe {
        MessageBoxW(null_mut(), msg.as_ptr(), w!("Clip 原型"), MB_ICONERROR);
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Target {
    window: usize,
    pid: u32,
}

impl Target {
    fn external(hwnd: HWND) -> Option<Self> {
        unsafe {
            let mut pid = 0;
            if hwnd.is_null()
                || GetWindowThreadProcessId(hwnd, &mut pid) == 0
                || pid == GetCurrentProcessId()
                || IsWindowVisible(hwnd) == 0
                || hwnd == GetShellWindow()
            {
                return None;
            }
            let mut class = [0u16; 64];
            let n = GetClassNameW(hwnd, class.as_mut_ptr(), 64);
            if matches!(
                String::from_utf16_lossy(&class[..n as usize]).as_str(),
                "Shell_TrayWnd"
                    | "Shell_SecondaryTrayWnd"
                    | "NotifyIconOverflowWindow"
                    | "Progman"
                    | "WorkerW"
            ) {
                return None;
            }
            Some(Self {
                window: hwnd as usize,
                pid,
            })
        }
    }

    pub fn foreground() -> Option<Self> {
        Self::external(unsafe { GetForegroundWindow() })
    }

    pub fn activate(self) -> bool {
        let hwnd = self.window as HWND;
        if !Self::external(hwnd).is_some_and(|target| target.pid == self.pid) {
            return false;
        }
        unsafe { SetForegroundWindow(hwnd) != 0 || GetForegroundWindow() == hwnd }
    }

    pub fn paste(self) -> bool {
        if Self::foreground() != Some(self) {
            return false;
        }
        let held: Vec<_> = MODIFIERS
            .into_iter()
            .filter(|vk| unsafe { GetAsyncKeyState(*vk as i32) < 0 })
            .collect();
        let events = paste_keys(&held, false);
        // Recheck after sampling modifiers, immediately before injecting.
        if Self::foreground() != Some(self) {
            return false;
        }
        unsafe {
            let sent = SendInput(
                events.len() as u32,
                events.as_ptr(),
                size_of::<INPUT>() as i32,
            ) as usize;
            if sent > 0 && sent < events.len() {
                let recovery = paste_keys(&held, true);
                SendInput(
                    recovery.len() as u32,
                    recovery.as_ptr(),
                    size_of::<INPUT>() as i32,
                );
            }
            sent == events.len()
        }
    }
}

// Match PasteInput.cs: release Alt before Ctrl, then restore in reverse order.
const MODIFIERS: [u16; 8] = [
    VK_LMENU,
    VK_RMENU,
    VK_LSHIFT,
    VK_RSHIFT,
    VK_LWIN,
    VK_RWIN,
    VK_LCONTROL,
    VK_RCONTROL,
];

fn paste_keys(held: &[u16], recover: bool) -> Vec<INPUT> {
    let key = |vk, flags| INPUT {
        r#type: INPUT_KEYBOARD,
        Anonymous: INPUT_0 {
            ki: KEYBDINPUT {
                wVk: vk,
                dwFlags: flags
                    | if matches!(vk, VK_RMENU | VK_RCONTROL | VK_LWIN | VK_RWIN) {
                        KEYEVENTF_EXTENDEDKEY
                    } else {
                        0
                    },
                ..Default::default()
            },
        },
    };
    let mut events = Vec::with_capacity(4 + held.len() * 2);
    if recover {
        events.push(key(b'V' as u16, KEYEVENTF_KEYUP));
        events.extend(MODIFIERS.map(|vk| key(vk, KEYEVENTF_KEYUP)));
    } else {
        events.extend(held.iter().map(|&vk| key(vk, KEYEVENTF_KEYUP)));
        events.extend([
            key(VK_LCONTROL, 0),
            key(b'V' as u16, 0),
            key(b'V' as u16, KEYEVENTF_KEYUP),
            key(VK_LCONTROL, KEYEVENTF_KEYUP),
        ]);
    }
    events.extend(held.iter().rev().map(|&vk| key(vk, 0)));
    events
}

pub fn watch_activation(window: &gpui_kit::Window) {
    unsafe extern "system" fn proc(
        hwnd: HWND,
        msg: u32,
        wp: WPARAM,
        lp: LPARAM,
        id: usize,
        _: usize,
    ) -> LRESULT {
        unsafe {
            if msg == WM_EXITSIZEMOVE && IsZoomed(hwnd) == 0 && IsIconic(hwnd) == 0 {
                crate::placement::constrain(hwnd, None);
                if let Some(p) = crate::placement::Placement::current(hwnd) {
                    send(Command::Placement(p));
                }
            }
            if msg == WM_ACTIVATEAPP && wp == 0 {
                send(Command::Deactivated);
            }
            if msg == WM_NCDESTROY {
                RemoveWindowSubclass(hwnd, Some(proc), id);
            }
            DefSubclassProc(hwnd, msg, wp, lp)
        }
    }
    unsafe {
        SetWindowSubclass(hwnd(window), Some(proc), 1, 0);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn paste_restores_held_modifiers() {
        let held = [VK_RMENU, VK_LCONTROL];
        let events = paste_keys(&held, false);
        let keys: Vec<_> = events
            .iter()
            .map(|e| unsafe { (e.Anonymous.ki.wVk, e.Anonymous.ki.dwFlags) })
            .collect();
        assert_eq!(
            keys,
            [
                (VK_RMENU, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP),
                (VK_LCONTROL, KEYEVENTF_KEYUP),
                (VK_LCONTROL, 0),
                (86, 0),
                (86, KEYEVENTF_KEYUP),
                (VK_LCONTROL, KEYEVENTF_KEYUP),
                (VK_LCONTROL, 0),
                (VK_RMENU, KEYEVENTF_EXTENDEDKEY)
            ]
        );
        assert_eq!(paste_keys(&[], false).len(), 4);
        assert_eq!(
            paste_keys(&held, true).len(),
            1 + MODIFIERS.len() + held.len()
        );
    }
}

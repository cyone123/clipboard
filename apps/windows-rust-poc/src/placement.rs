use crate::Store;
use rusqlite::params;
use std::ptr::null_mut;
use windows_sys::Win32::{
    Foundation::{HWND, RECT},
    Graphics::Gdi::{GetMonitorInfoW, MONITOR_DEFAULTTONEAREST, MONITORINFO, MonitorFromRect},
    UI::{HiDpi::GetDpiForWindow, WindowsAndMessaging::*},
};

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Placement {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}
impl Placement {
    pub fn save(self, store: &Store) -> rusqlite::Result<()> {
        store.db.execute("INSERT OR REPLACE INTO preferences VALUES('panel_x',?),('panel_y',?),('panel_width',?),('panel_height',?)",
            params![self.x,self.y,self.width,self.height])?;
        Ok(())
    }
    pub fn load(store: &Store) -> Option<Self> {
        let get = |key: &str| {
            store
                .db
                .query_row("SELECT enabled FROM preferences WHERE name=?", [key], |r| {
                    r.get::<_, i32>(0)
                })
                .ok()
        };
        Some(Self {
            x: get("panel_x")?,
            y: get("panel_y")?,
            width: get("panel_width")?,
            height: get("panel_height")?,
        })
    }
    pub fn current(hwnd: HWND) -> Option<Self> {
        let mut rect = RECT::default();
        (unsafe { GetWindowRect(hwnd, &mut rect) } != 0).then(|| Self {
            x: rect.left,
            y: rect.top,
            width: rect.right - rect.left,
            height: rect.bottom - rect.top,
        })
    }
    fn work(self) -> Option<RECT> {
        let rect = RECT {
            left: self.x,
            top: self.y,
            right: self.x + self.width,
            bottom: self.y + self.height,
        };
        let mut info = MONITORINFO {
            cbSize: size_of::<MONITORINFO>() as u32,
            ..Default::default()
        };
        (unsafe { GetMonitorInfoW(MonitorFromRect(&rect, MONITOR_DEFAULTTONEAREST), &mut info) }
            != 0)
            .then_some(info.rcWork)
    }
    fn fit(self, area: RECT, dpi: i32) -> Self {
        let width = self.width.max(464 * dpi / 96).min(area.right - area.left);
        let height = self.height.max(520 * dpi / 96).min(area.bottom - area.top);
        Self {
            x: self.x.clamp(area.left, area.right - width),
            y: self.y.clamp(area.top, area.bottom - height),
            width,
            height,
        }
    }
}
pub fn constrain(hwnd: HWND, saved: Option<Placement>) {
    unsafe {
        if IsIconic(hwnd) != 0 || IsZoomed(hwnd) != 0 {
            return;
        }
        let Some(current) = Placement::current(hwnd) else {
            return;
        };
        let desired = saved.unwrap_or(current);
        let Some(work) = desired.work() else { return };
        let p = desired.fit(work, GetDpiForWindow(hwnd) as i32);
        if current != p {
            SetWindowPos(
                hwnd,
                null_mut(),
                p.x,
                p.y,
                p.width,
                p.height,
                SWP_NOACTIVATE | SWP_NOZORDER,
            );
        }
    }
}
pub fn install(hwnd: HWND, store: &Store) {
    // GPUI PopUp keeps the tool window style but omits the native resizing frame.
    unsafe {
        let style = GetWindowLongW(hwnd, GWL_STYLE);
        SetWindowLongW(hwnd, GWL_STYLE, style | WS_THICKFRAME as i32);
        SetWindowPos(
            hwnd,
            null_mut(),
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER | SWP_FRAMECHANGED,
        );
    }
    constrain(hwnd, Placement::load(store));
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn disconnected_display_and_high_dpi() -> rusqlite::Result<()> {
        let store = Store::open(std::path::Path::new(":memory:"))?;
        let saved = Placement {
            x: -1600,
            y: 700,
            width: 800,
            height: 800,
        };
        saved.save(&store)?;
        assert_eq!(Placement::load(&store), Some(saved));
        let area = RECT {
            left: 0,
            top: 0,
            right: 1280,
            bottom: 680,
        };
        assert_eq!(
            saved.fit(area, 192),
            Placement {
                x: 0,
                y: 0,
                width: 928,
                height: 680
            }
        );
        let left = RECT {
            left: -1920,
            top: 30,
            right: 0,
            bottom: 1080,
        };
        assert_eq!(
            saved.fit(left, 96),
            Placement {
                x: -1600,
                y: 280,
                ..saved
            }
        );
        Ok(())
    }
}

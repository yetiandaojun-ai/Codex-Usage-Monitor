//! The hidden controller owns the notification icon for the whole session.
use crate::ui::Action;
use windows::{
    Win32::{
        Foundation::{HWND, LPARAM, POINT, WPARAM},
        UI::{Shell::*, WindowsAndMessaging::*},
    },
    core::{Result, w},
};

pub const NOTIFY: u32 = WM_APP + 42;
const SELECT_KEY: u32 = NIN_SELECT | NINF_KEY;

// A 32-bit, bottom-up icon DIB, including the one-bit AND mask. Render the
// same teal trend line at startup without installing or loading an .ico.
fn trend_icon() -> Result<HICON> {
    const SIDE: usize = 32;
    const MASK: usize = 40 + SIDE * SIDE * 4;
    let mut dib = [0u8; MASK + SIDE * SIDE / 8];
    dib[0] = 40; // BITMAPINFOHEADER
    dib[4] = SIDE as u8;
    dib[8] = (2 * SIDE) as u8; // XOR + AND
    dib[12] = 1;
    dib[14] = 32;
    for y in 0..SIDE {
        for x in 0..SIDE {
            let index = (SIDE - 1 - y) * SIDE + x;
            let dx = (x as i32 - (x as i32).clamp(8, 23)).abs();
            let dy = (y as i32 - (y as i32).clamp(8, 23)).abs();
            if dx * dx + dy * dy > 64 {
                dib[MASK + index / 8] |= 128 >> (x % 8);
                continue;
            }
            let line = match x {
                5..=13 => 27 - x,
                14..=17 => x + 1,
                18..=26 => 35 - x,
                _ => SIDE * 2,
            };
            let pixel = if y.abs_diff(line) <= 2 {
                [255, 255, 255, 255]
            } else {
                [0x76, 0x7f, 0x10, 255]
            };
            let offset = 40 + index * 4;
            dib[offset..offset + 4].copy_from_slice(&pixel);
        }
    }
    unsafe { CreateIconFromResourceEx(&dib, true, 0x0003_0000, 32, 32, LR_DEFAULTCOLOR) }
}

pub struct Tray {
    data: NOTIFYICONDATAW,
    offscreen: bool,
}

impl Tray {
    pub fn new(hwnd: HWND, offscreen: bool) -> Result<Self> {
        let mut data = NOTIFYICONDATAW {
            cbSize: size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: hwnd,
            uID: 1,
            uFlags: NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
            uCallbackMessage: NOTIFY,
            hIcon: trend_icon()?,
            Anonymous: NOTIFYICONDATAW_0 {
                uVersion: NOTIFYICON_VERSION_4,
            },
            ..Default::default()
        };
        for (dest, src) in data.szTip.iter_mut().zip("Codex 用量助手".encode_utf16()) {
            *dest = src;
        }
        let tray = Self { data, offscreen };
        tray.install()?;
        Ok(tray)
    }

    pub fn install(&self) -> Result<()> {
        if !self.offscreen {
            unsafe {
                // A taskbar refresh can leave the previous icon registered.
                if !Shell_NotifyIconW(NIM_ADD, &self.data).as_bool() {
                    Shell_NotifyIconW(NIM_MODIFY, &self.data).ok()?;
                }
                let _ = Shell_NotifyIconW(NIM_SETVERSION, &self.data);
            }
        }
        Ok(())
    }

    pub fn icon(&self) -> HICON {
        self.data.hIcon
    }
}

impl Drop for Tray {
    fn drop(&mut self) {
        unsafe {
            if !self.offscreen {
                let _ = Shell_NotifyIconW(NIM_DELETE, &self.data);
            }
            let _ = DestroyIcon(self.data.hIcon);
        }
    }
}

pub fn notify(owner: HWND, w: WPARAM, l: LPARAM, mini: bool) -> Option<Action> {
    // Version 4 packs the icon ID into HIWORD and the screen point in wParam.
    // Fall back to mouse-up events if Explorer rejected NIM_SETVERSION.
    let legacy = l.0 >> 16 == 0;
    match l.0 as u32 & 0xffff {
        NIN_SELECT | SELECT_KEY => Some(Action::Show),
        WM_LBUTTONUP if legacy => Some(Action::Show),
        WM_CONTEXTMENU => popup(
            owner,
            mini,
            Some(POINT {
                x: w.0 as i16 as i32,
                y: (w.0 >> 16) as i16 as i32,
            }),
        )
        .ok()
        .flatten(),
        WM_RBUTTONUP if legacy => popup(owner, mini, None).ok().flatten(),
        _ => None,
    }
}

pub fn popup(owner: HWND, mini: bool, pos: Option<POINT>) -> Result<Option<Action>> {
    const MAIN: usize = 1;
    const REFRESH: usize = 2;
    const MINI: usize = 3;
    const QUIT: usize = 4;
    unsafe {
        let mut p = pos.unwrap_or_default();
        if pos.is_none() || (p.x == -1 && p.y == -1) {
            GetCursorPos(&mut p)?;
        }
        let menu = CreatePopupMenu()?;
        let result = (|| {
            AppendMenuW(menu, MF_STRING, MAIN, w!("打开主窗口"))?;
            AppendMenuW(menu, MF_STRING, REFRESH, w!("刷新用量\tF5"))?;
            AppendMenuW(
                menu,
                MF_STRING,
                MINI,
                if mini {
                    w!("关闭悬浮窗")
                } else {
                    w!("显示悬浮窗")
                },
            )?;
            AppendMenuW(menu, MF_SEPARATOR, 0, None)?;
            AppendMenuW(menu, MF_STRING, QUIT, w!("退出"))?;
            let _ = SetForegroundWindow(owner);
            let id = TrackPopupMenu(
                menu,
                TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                p.x,
                p.y,
                None,
                owner,
                None,
            )
            .0 as usize;
            let _ = PostMessageW(Some(owner), WM_NULL, WPARAM(0), LPARAM(0));
            Ok(match id {
                MAIN => Some(Action::Show),
                REFRESH => Some(Action::Refresh),
                MINI if mini => Some(Action::Tray),
                MINI => Some(Action::Mini),
                QUIT => Some(Action::Quit),
                _ => None,
            })
        })();
        let _ = DestroyMenu(menu);
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn icon_resource_creates_a_native_handle() -> Result<()> {
        let icon = trend_icon()?;
        unsafe { DestroyIcon(icon) }
    }

    #[test]
    fn tray_activates_once_for_mouse_and_keyboard() {
        let id = 1isize << 16;
        let event = |l| notify(HWND::default(), WPARAM(0), LPARAM(l), false);
        assert_eq!(event(id | WM_LBUTTONUP as isize), None);
        assert_eq!(event(id | NIN_SELECT as isize), Some(Action::Show));
        assert_eq!(event(id | SELECT_KEY as isize), Some(Action::Show));
        assert_eq!(event(WM_LBUTTONUP as isize), Some(Action::Show));
    }
}

//! The controller survives tray mode. Only the visible window has a model,
//! input state and Direct2D target. Win32 callbacks queue application actions.
use crate::{
    access,
    canvas::Canvas,
    tray::{self, Tray},
    ui::{self, Action, Hit, Kind, Model, Page},
};
use std::{
    cell::{Cell, RefCell},
    collections::VecDeque,
    fs::OpenOptions,
    hash::{Hash, Hasher},
    os::windows::{fs::OpenOptionsExt, io::AsRawHandle},
    path::Path,
    sync::Arc,
};
use windows::{
    Win32::{
        Foundation::*,
        Graphics::{Dwm::*, Gdi::*},
        Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_ID_INFO, FileIdInfo, GetFileInformationByHandleEx,
        },
        System::{LibraryLoader::GetModuleHandleW, Threading::CreateMutexW},
        UI::{Controls::MARGINS, HiDpi::*, Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
    core::{Error, HSTRING, PCWSTR, Result, w},
};

const CONTROLLER: PCWSTR = w!("CodexUsage4.Phase3.Controller");
const BATCH_CONTROLLER: PCWSTR = w!("CodexUsage4.Phase3.BatchController");
const CLIENT: PCWSTR = w!("CodexUsage4.Phase3.Client");
const TITLE: PCWSTR = w!("Codex 用量助手");
const MOUSE_LEAVE: u32 = 0x02a3;
const RESTORE: u32 = WM_APP + 11;
pub const WORK: u32 = WM_APP + 12;
const FIT_WORK_AREA: u32 = WM_APP + 13;

pub enum Event {
    Start,
    Work,
    Btn(Action),
    Focus(ui::ControlId),
    Reinstall,
}

#[derive(Default)]
struct Surface {
    kind: Kind,
    model: Model,
    last_hit: Cell<Option<(POINT, Hit)>>,
    hover: Option<Action>,
    pressed: Option<Action>,
    wheel: i32,
    canvas: Option<Canvas>,
    failed: Option<Error>,
    painted_at: i64,
    moving: bool,
    fit_pending: bool,
}

thread_local! {
    static EVENTS: RefCell<VecDeque<Event>> = const { RefCell::new(VecDeque::new()) };
    static OFFSCREEN: Cell<bool> = const { Cell::new(false) };
    static TASKBAR_CREATED: Cell<u32> = const { Cell::new(0) };
    static SURFACE: RefCell<Surface> = RefCell::default();
}

pub fn take_event() -> Option<Event> {
    EVENTS.with_borrow_mut(|q| q.pop_front())
}
fn emit(event: Event) {
    EVENTS.with_borrow_mut(|q| q.push_back(event));
    // A synchronous close or Explorer broadcast can be dispatched *inside*
    // GetMessageW. Wake the outer pump so it also drains those events.
    unsafe {
        if InSendMessage().as_bool() {
            let _ = PostMessageW(None, WM_NULL, WPARAM(0), LPARAM(0));
        }
    }
}
fn mini() -> bool {
    SURFACE.with_borrow(|s| s.kind == Kind::Mini)
}

pub struct Instance(HANDLE);
impl Drop for Instance {
    fn drop(&mut self) {
        unsafe {
            let _ = CloseHandle(self.0);
        }
    }
}

// Junctions, mapped drives and short names can all refer to the same directory.
// Prefer the volume and file ID. Some filesystems only support normalized paths.
fn instance_name(dir: &Path) -> Result<HSTRING> {
    let dir = dir.canonicalize()?;
    let file = OpenOptions::new()
        .access_mode(0)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS.0)
        .open(&dir)?;
    let mut id = FILE_ID_INFO::default();
    let identified = unsafe {
        GetFileInformationByHandleEx(
            HANDLE(file.as_raw_handle()),
            FileIdInfo,
            (&mut id as *mut FILE_ID_INFO).cast(),
            size_of::<FILE_ID_INFO>() as u32,
        )
    };
    if identified.is_ok() && id.FileId.Identifier != [0; 16] {
        return Ok(HSTRING::from(format!(
            "Local\\CodexUsage4.Phase3.{:016x}.{:032x}",
            id.VolumeSerialNumber,
            u128::from_le_bytes(id.FileId.Identifier)
        )));
    }
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    dir.hash(&mut hasher);
    Ok(HSTRING::from(format!(
        "Local\\CodexUsage4.Phase3.{:016x}",
        hasher.finish()
    )))
}

pub fn instance(dir: &Path, batch: bool) -> Result<Option<(Instance, HSTRING)>> {
    let name = instance_name(dir)?;
    unsafe {
        let guard = Instance(CreateMutexW(None, false, &name)?);
        if GetLastError() == ERROR_ALREADY_EXISTS {
            // A batch collision cannot have produced this run's promised files.
            // Never wake an interactive client or report a successful handoff.
            if batch {
                return Err(Error::new(E_FAIL, "该统计目录正在使用，本次任务未执行。"));
            }
            // Boot can overlap a second launch. Wait for the controller, even
            // if the first instance has no visible client or tray icon yet.
            for _ in 0..100 {
                if FindWindowW(BATCH_CONTROLLER, &name).is_ok() {
                    return Err(Error::new(
                        E_FAIL,
                        "该统计目录正在执行批处理，请稍后再打开。",
                    ));
                }
                if let Ok(hwnd) = FindWindowW(CONTROLLER, &name) {
                    let mut pid = 0;
                    GetWindowThreadProcessId(hwnd, Some(&mut pid));
                    let _ = AllowSetForegroundWindow(pid);
                    PostMessageW(Some(hwnd), RESTORE, WPARAM(0), LPARAM(0))?;
                    return Ok(None);
                }
                std::thread::sleep(std::time::Duration::from_millis(20));
            }
            return Err(Error::new(E_FAIL, "另一实例尚未完成初始化。"));
        }
        Ok(Some((guard, name)))
    }
}

pub fn controller(name: &HSTRING, offscreen: bool) -> Result<HWND> {
    OFFSCREEN.set(offscreen);
    let class = if offscreen {
        BATCH_CONTROLLER
    } else {
        CONTROLLER
    };
    unsafe {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let instance = HINSTANCE(GetModuleHandleW(None)?.0);
        for (class, proc) in [(class, control_proc as _), (CLIENT, client_proc as _)] {
            let wc = WNDCLASSEXW {
                cbSize: size_of::<WNDCLASSEXW>() as u32,
                hInstance: instance,
                hCursor: LoadCursorW(None, IDC_ARROW)?,
                lpszClassName: class,
                lpfnWndProc: Some(proc),
                style: CS_DBLCLKS,
                ..Default::default()
            };
            if RegisterClassExW(&wc) == 0 {
                return Err(Error::from_thread());
            }
        }
        TASKBAR_CREATED.set(RegisterWindowMessageW(w!("TaskbarCreated")));
        let h = CreateWindowExW(
            WS_EX_TOOLWINDOW,
            class,
            name,
            WS_POPUP,
            0,
            0,
            0,
            0,
            None,
            None,
            Some(instance),
            None,
        )?;
        PostMessageW(Some(h), WM_APP, WPARAM(0), LPARAM(0))?;
        Ok(h)
    }
}

unsafe extern "system" fn control_proc(h: HWND, m: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    match m {
        WM_APP => emit(Event::Start),
        WORK => emit(Event::Work),
        RESTORE if !OFFSCREEN.get() => emit(Event::Btn(Action::Show)),
        WM_CLOSE => emit(Event::Btn(Action::Quit)),
        tray::NOTIFY if !OFFSCREEN.get() => {
            if let Some(action) = tray::notify(h, w, l, mini()) {
                emit(Event::Btn(action));
            }
        }
        _ if m != 0 && m == TASKBAR_CREATED.get() && !OFFSCREEN.get() => emit(Event::Reinstall),
        _ => return unsafe { DefWindowProcW(h, m, w, l) },
    }
    LRESULT(0)
}

struct Controller(HWND);
impl Drop for Controller {
    fn drop(&mut self) {
        unsafe {
            let _ = DestroyWindow(self.0);
        }
    }
}

pub struct Host {
    // Field drop order keeps the hidden HWND alive through NIM_DELETE.
    tray: Tray,
    _controller: Controller,
    active: Option<(HWND, Kind)>,
    main_place: Option<Placement>,
    mini_place: Option<Placement>,
}

// Data and live readings are immutable snapshots. Compare their identities
// without walking the full local history on each UI event.
fn same_model(a: &Model, b: &Model) -> bool {
    Arc::ptr_eq(&a.data, &b.data)
        && a.sessions.as_ref().map(Arc::as_ptr) == b.sessions.as_ref().map(Arc::as_ptr)
        && a.session_error == b.session_error
        && a.focus == b.focus
        && a.dark == b.dark
        && a.compact == b.compact
        && a.close_tray == b.close_tray
        && a.interval == b.interval
        && a.can_connect == b.can_connect
        && a.span == b.span
        && a.metric == b.metric
        && a.limit == b.limit
        && a.location == b.location
        && a.past == b.past
        && a.future == b.future
        && a.online.epoch == b.online.epoch
        && a.online.enabled == b.online.enabled
        && a.online.busy == b.online.busy
        && a.online.fault == b.online.fault
        && a.online.live.as_ref().map(Arc::as_ptr) == b.online.live.as_ref().map(Arc::as_ptr)
}

fn clock_changed(model: &Model, kind: Kind, then: i64, now: i64) -> bool {
    let day = |s: i64| (s + 8 * 3600).div_euclid(86400);
    if day(then) != day(now) || now < then {
        return true;
    }
    then != now
        && (kind == Kind::Mini
            || matches!(
                model.location.page,
                Page::Overview | Page::Forecast | Page::Status
            ))
        && (model.online.live.is_some()
            || !model.data.projections.is_empty()
            || model
                .data
                .snapshot
                .as_ref()
                .is_some_and(|s| !s.last_observed.is_empty()))
}

impl Host {
    pub fn new(hwnd: HWND) -> Result<Self> {
        let controller = Controller(hwnd);
        Ok(Self {
            tray: Tray::new(hwnd, OFFSCREEN.get())?,
            _controller: controller,
            active: None,
            main_place: None,
            mini_place: None,
        })
    }

    pub fn kind(&self) -> Option<Kind> {
        self.active.map(|(_, kind)| kind)
    }

    pub fn size(&self) -> (f32, f32) {
        if let Some((h, _)) = self.active
            && let Ok(area) = Bounds::get(h)
        {
            return (area.dip(area.width), area.dip(area.height));
        }
        (0., 0.)
    }

    pub fn reinstall(&self) -> Result<()> {
        self.tray.install()
    }

    fn placement(&mut self, kind: Kind) -> &mut Option<Placement> {
        match kind {
            Kind::Main => &mut self.main_place,
            Kind::Mini => &mut self.mini_place,
        }
    }

    pub fn hide(&mut self) -> Result<()> {
        if let Some((h, kind)) = self.active {
            unsafe {
                if !OFFSCREEN.get()
                    && let Ok(place) = Placement::capture(h, kind)
                {
                    *self.placement(kind) = Some(place);
                }
                DestroyWindow(h)?;
            }
            self.active = None;
            SURFACE.with_borrow_mut(|s| *s = Surface::default());
        }
        Ok(())
    }

    pub fn open(&mut self, kind: Kind, model: &Model) -> Result<()> {
        if let Some((h, current)) = self.active
            && current == kind
        {
            unsafe {
                if IsIconic(h).as_bool() && !OFFSCREEN.get() {
                    let _ = ShowWindow(h, SW_RESTORE);
                }
                if !OFFSCREEN.get() {
                    let _ = SetForegroundWindow(h);
                }
            }
            return self.update(model);
        }
        self.hide()?;
        let saved = *self.placement(kind);
        SURFACE.with_borrow_mut(|s| {
            s.kind = kind;
            s.model = model.clone();
        });
        let h = create_client(kind, saved, self.tray.icon(), model.dark)?;
        self.active = Some((h, kind));
        redraw(h)
    }

    pub fn update(&self, model: &Model) -> Result<()> {
        self.refresh(model, false)
    }

    pub fn tick(&self, model: &Model) -> Result<()> {
        self.refresh(model, true)
    }

    fn refresh(&self, model: &Model, tick: bool) -> Result<()> {
        if let Some((h, _)) = self.active {
            let Some(dark_changed) = SURFACE.with_borrow_mut(|s| {
                let changed = s.model.dark != model.dark;
                if !same_model(&s.model, model) {
                    s.model.clone_from(model);
                } else if s.failed.is_none()
                    && !(tick
                        && clock_changed(
                            model,
                            s.kind,
                            s.painted_at,
                            chrono::Utc::now().timestamp(),
                        ))
                {
                    return None;
                }
                s.last_hit.set(None);
                Some(changed)
            }) else {
                return Ok(());
            };
            if dark_changed {
                dark_frame(h, model.dark);
            }
            refresh_hover(h);
            redraw(h)?;
            refresh_access(h);
        }
        Ok(())
    }

    pub fn control(&self, action: Action) -> Result<()> {
        if let Some((h, Kind::Main)) = self.active
            && !OFFSCREEN.get()
        {
            unsafe {
                let cmd = match action {
                    Action::Minimize => SW_MINIMIZE,
                    Action::Maximize if IsZoomed(h).as_bool() => SW_RESTORE,
                    Action::Maximize => SW_MAXIMIZE,
                    _ => return Ok(()),
                };
                let _ = ShowWindow(h, cmd);
            }
        }
        Ok(())
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        let _ = self.hide();
    }
}

fn px(dips: i32, dpi: u32) -> i32 {
    (dips * dpi as i32 + 48) / 96
}

fn minimum(kind: Kind) -> (i32, i32) {
    match kind {
        Kind::Main => (860, 640),
        Kind::Mini => (300, 138),
    }
}

fn track_size(kind: Kind, dpi: u32, work: RECT) -> POINT {
    let (w, h) = minimum(kind);
    POINT {
        x: px(w, dpi).min(work.right - work.left),
        y: px(h, dpi).min(work.bottom - work.top),
    }
}

fn monitor_info(monitor: HMONITOR) -> Result<MONITORINFO> {
    let mut mi = MONITORINFO {
        cbSize: size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    unsafe { GetMonitorInfoW(monitor, &mut mi).ok()? };
    if mi.rcWork.left >= mi.rcWork.right || mi.rcWork.top >= mi.rcWork.bottom {
        return Err(Error::new(E_FAIL, "显示器工作区无效。"));
    }
    Ok(mi)
}

#[derive(Clone, Copy)]
struct Placement {
    normal: RECT,
    dpi: u32,
    maximized: bool,
}

impl Placement {
    fn capture(h: HWND, kind: Kind) -> Result<Self> {
        unsafe {
            let mut place = WINDOWPLACEMENT {
                length: size_of::<WINDOWPLACEMENT>() as u32,
                ..Default::default()
            };
            GetWindowPlacement(h, &mut place)?;
            let minimized = IsIconic(h).as_bool();
            let maximized = IsZoomed(h).as_bool()
                || (minimized && place.flags.contains(WPF_RESTORETOMAXIMIZED));
            let mut normal = place.rcNormalPosition;
            if !minimized && !maximized {
                GetWindowRect(h, &mut normal)?;
            } else if kind == Kind::Main {
                // WINDOWPLACEMENT uses workspace coordinates except for tool
                // windows. CreateWindowEx and MonitorFromRect use screen pixels.
                let mi = monitor_info(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST))?;
                let _ = OffsetRect(
                    &mut normal,
                    mi.rcWork.left - mi.rcMonitor.left,
                    mi.rcWork.top - mi.rcMonitor.top,
                );
            }
            Ok(Self {
                normal,
                dpi: GetDpiForWindow(h).max(1),
                maximized,
            })
        }
    }
}

// All placement calculations use signed screen coordinates. Keep the original
// DIP size if a saved monitor's DPI changed, then fit within the new workspace.
fn fit(kind: Kind, dpi: u32, work: RECT, saved: Option<Placement>) -> RECT {
    let w = work.right - work.left;
    let h = work.bottom - work.top;
    let min = track_size(kind, dpi, work);
    let (width, height) = if kind == Kind::Mini {
        (min.x, min.y)
    } else if let Some(p) = saved {
        let scale = |n: i32| (f64::from(n) * f64::from(dpi) / f64::from(p.dpi)).round() as i32;
        (
            scale(p.normal.right - p.normal.left).clamp(min.x, w),
            scale(p.normal.bottom - p.normal.top).clamp(min.y, h),
        )
    } else {
        (px(1120, dpi).min(w), px(760, dpi).min(h))
    };
    let (x, y) = if let Some(p) = saved {
        (p.normal.left, p.normal.top)
    } else if kind == Kind::Main {
        (work.left + (w - width) / 2, work.top + (h - height) / 2)
    } else {
        (
            work.right - width - px(24, dpi),
            work.bottom - height - px(24, dpi),
        )
    };
    let left = x.clamp(work.left, work.right - width);
    let top = y.clamp(work.top, work.bottom - height);
    RECT {
        left,
        top,
        right: left + width,
        bottom: top + height,
    }
}

fn fit_window(h: HWND, suggested: Option<(RECT, u32)>) {
    if OFFSCREEN.get() || unsafe { IsIconic(h).as_bool() } {
        return;
    }
    unsafe {
        let mut current = RECT::default();
        if GetWindowRect(h, &mut current).is_err() {
            return;
        }
        let (normal, dpi) = suggested.unwrap_or_else(|| (current, GetDpiForWindow(h).max(1)));
        let Ok(mi) = monitor_info(MonitorFromRect(&normal, MONITOR_DEFAULTTONEAREST)) else {
            return;
        };
        let kind = SURFACE.with_borrow(|s| s.kind);
        let dest = if kind == Kind::Main && IsZoomed(h).as_bool() {
            mi.rcWork
        } else {
            fit(
                kind,
                dpi,
                mi.rcWork,
                Some(Placement {
                    normal,
                    dpi,
                    maximized: false,
                }),
            )
        };
        if dest != current {
            let _ = SetWindowPos(
                h,
                None,
                dest.left,
                dest.top,
                dest.right - dest.left,
                dest.bottom - dest.top,
                SWP_NOZORDER | SWP_NOACTIVATE,
            );
        }
    }
}

fn dark_frame(h: HWND, dark: bool) {
    let enabled = i32::from(dark);
    unsafe {
        let _ = DwmSetWindowAttribute(
            h,
            DWMWA_USE_IMMERSIVE_DARK_MODE,
            (&enabled as *const i32).cast(),
            size_of_val(&enabled) as u32,
        );
    }
}

fn create_client(kind: Kind, saved: Option<Placement>, icon: HICON, dark: bool) -> Result<HWND> {
    let test = OFFSCREEN.get();
    let main = kind == Kind::Main;
    let style = if main {
        WS_OVERLAPPEDWINDOW
    } else {
        WS_POPUP | WS_THICKFRAME
    };
    let ex = if test {
        WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
    } else if main {
        WS_EX_APPWINDOW
    } else {
        WS_EX_TOOLWINDOW | WS_EX_TOPMOST
    };
    unsafe {
        let monitor = if let Some(p) = saved {
            MonitorFromRect(&p.normal, MONITOR_DEFAULTTONEAREST)
        } else {
            MonitorFromPoint(POINT::default(), MONITOR_DEFAULTTOPRIMARY)
        };
        let work = monitor_info(monitor)?.rcWork;
        let (mut dpi, mut y_dpi) = (0, 0);
        if GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut dpi, &mut y_dpi).is_err() || dpi == 0 {
            dpi = GetDpiForSystem();
        }
        // WM_NCCALCSIZE gives all pixels to the client, including the title bar.
        let r = fit(kind, dpi, work, saved);
        let (x, y) = if test {
            (-12000, -12000)
        } else {
            (r.left, r.top)
        };
        let h = CreateWindowExW(
            ex,
            CLIENT,
            TITLE,
            style,
            x,
            y,
            r.right - r.left,
            r.bottom - r.top,
            None,
            None,
            Some(HINSTANCE(GetModuleHandleW(None)?.0)),
            None,
        )?;
        for key in [ICON_BIG, ICON_SMALL] {
            SendMessageW(
                h,
                WM_SETICON,
                Some(WPARAM(key as usize)),
                Some(LPARAM(icon.0 as isize)),
            );
        }
        dark_frame(h, dark);
        let pref = DWMWCP_ROUND;
        let _ = DwmSetWindowAttribute(
            h,
            DWMWA_WINDOW_CORNER_PREFERENCE,
            (&pref as *const DWM_WINDOW_CORNER_PREFERENCE).cast(),
            size_of_val(&pref) as u32,
        );
        let _ = DwmExtendFrameIntoClientArea(
            h,
            &MARGINS {
                cyTopHeight: 1,
                ..Default::default()
            },
        );
        if test {
            let _ = ShowWindow(h, SW_SHOWNOACTIVATE);
        } else {
            fit_window(h, None);
            let maximized = main && saved.is_some_and(|p| p.maximized);
            let _ = ShowWindow(h, if maximized { SW_SHOWMAXIMIZED } else { SW_SHOW });
            let _ = SetForegroundWindow(h);
        }
        Ok(h)
    }
}

fn redraw(h: HWND) -> Result<()> {
    unsafe {
        if IsIconic(h).as_bool() {
            return Ok(());
        }
        let _ = InvalidateRect(Some(h), None, false);
        UpdateWindow(h).ok()?;
    }
    SURFACE.with_borrow_mut(|s| s.failed.take().map_or(Ok(()), Err))
}

#[derive(Clone, Copy)]
struct Bounds {
    width: i32,
    height: i32,
    scale: f32,
}

impl Bounds {
    fn new(kind: Kind, width: i32, height: i32, dpi: u32) -> Self {
        // One uniform scale for drawing, hit testing, focus and accessibility.
        // On a short work area retain the entire layout, including the bottom
        // row. On a normal display use the monitor's native scaling.
        let (min_w, min_h) = minimum(kind);
        let mut scale = dpi.max(1) as f32 / 96.;
        for (pixels, min) in [(width, min_w), (height, min_h)] {
            if pixels > 0 {
                scale = scale.min(pixels as f32 / min as f32);
                if pixels as f32 / scale < min as f32 {
                    scale = scale.next_down();
                }
            }
        }
        Self {
            width,
            height,
            scale,
        }
    }

    fn get(h: HWND) -> Result<Self> {
        unsafe {
            let mut rect = RECT::default();
            GetClientRect(h, &mut rect)?;
            let kind = SURFACE.with_borrow(|s| s.kind);
            Ok(Self::new(kind, rect.right, rect.bottom, GetDpiForWindow(h)))
        }
    }
    fn dip(self, pixels: i32) -> f32 {
        pixels as f32 / self.scale
    }
    fn hit(self, p: POINT) -> Hit {
        if !(0..self.width).contains(&p.x) || !(0..self.height).contains(&p.y) {
            return Hit::Blank;
        }
        // WM_NCHITTEST, WM_SETCURSOR and WM_MOUSEMOVE often refer to the
        // same pixel. Layout is shared with painting, so evaluate it once.
        SURFACE.with_borrow(|s| {
            if let Some((last, hit)) = s.last_hit.get()
                && last == p
            {
                return hit;
            }
            let hit = ui::hit(
                &s.model,
                s.kind,
                self.dip(self.width),
                self.dip(self.height),
                self.dip(p.x),
                self.dip(p.y),
            );
            s.last_hit.set(Some((p, hit)));
            hit
        })
    }
}

fn sync_access(h: HWND) {
    let Ok(area) = Bounds::get(h) else {
        return;
    };
    if area.width <= 0 || area.height <= 0 {
        return;
    }
    let (model, kind) = SURFACE.with_borrow(|s| (s.model.clone(), s.kind));
    access::update(
        h,
        &model,
        kind,
        area.dip(area.width),
        area.dip(area.height),
        area.scale,
        unsafe { IsZoomed(h).as_bool() },
    );
}

fn refresh_access(h: HWND) {
    if access::active(h) {
        sync_access(h);
    }
}

fn paint(h: HWND) -> Result<()> {
    let area = Bounds::get(h)?;
    if area.width <= 0 || area.height <= 0 {
        return Ok(());
    }
    let canvas = match SURFACE.with_borrow_mut(|s| s.canvas.take()) {
        Some(target) => {
            target.set_dpi(area.scale * 96.);
            target
        }
        None => Canvas::new(h, area.width as u32, area.height as u32, area.scale * 96.)?,
    };
    let zoomed = unsafe { IsZoomed(h).as_bool() };
    SURFACE.with_borrow(|s| {
        ui::paint(
            &canvas,
            &s.model,
            s.kind,
            area.dip(area.width),
            area.dip(area.height),
            s.hover,
            s.pressed,
            zoomed,
        )
    })?;
    SURFACE.with_borrow_mut(|s| {
        s.canvas = Some(canvas);
        s.painted_at = chrono::Utc::now().timestamp();
    });
    Ok(())
}

fn size_limits(h: HWND, info: &mut MINMAXINFO) {
    unsafe {
        let monitor = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
        if let Ok(mi) = monitor_info(monitor) {
            apply_limits(
                info,
                SURFACE.with_borrow(|s| s.kind),
                GetDpiForWindow(h).max(1),
                mi,
            );
        }
    }
}

fn apply_limits(info: &mut MINMAXINFO, kind: Kind, dpi: u32, mi: MONITORINFO) {
    let r = mi.rcWork;
    info.ptMinTrackSize = track_size(kind, dpi, r);
    if kind == Kind::Mini {
        info.ptMaxTrackSize = info.ptMinTrackSize;
        info.ptMaxSize = info.ptMinTrackSize;
        return;
    }
    // The custom title bar uses even the pixels normally reserved for resize
    // borders. Maximize to the work area, relative to this monitor's origin.
    info.ptMaxPosition = POINT {
        x: r.left - mi.rcMonitor.left,
        y: r.top - mi.rcMonitor.top,
    };
    info.ptMaxSize = POINT {
        x: r.right - r.left,
        y: r.bottom - r.top,
    };
}

fn point(l: LPARAM) -> POINT {
    POINT {
        x: l.0 as i16 as i32,
        y: (l.0 >> 16) as i16 as i32,
    }
}

fn resize_hit(area: Bounds, p: POINT) -> Option<u32> {
    let border = (6. * area.scale).round().max(1.) as i32;
    let left = p.x < border;
    let right = p.x >= area.width - border;
    let top = p.y < border;
    let bottom = p.y >= area.height - border;
    Some(match (left, right, top, bottom) {
        (true, _, true, _) => HTTOPLEFT,
        (_, true, true, _) => HTTOPRIGHT,
        (true, _, _, true) => HTBOTTOMLEFT,
        (_, true, _, true) => HTBOTTOMRIGHT,
        (true, _, _, _) => HTLEFT,
        (_, true, _, _) => HTRIGHT,
        (_, _, true, _) => HTTOP,
        (_, _, _, true) => HTBOTTOM,
        _ => return None,
    })
}

fn nonclient_hit(h: HWND, mut p: POINT) -> u32 {
    let Ok(area) = Bounds::get(h) else {
        return HTCLIENT;
    };
    unsafe {
        let _ = ScreenToClient(h, &mut p);
        if !mini()
            && !IsZoomed(h).as_bool()
            && let Some(edge) = resize_hit(area, p)
        {
            return edge;
        }
    }
    match area.hit(p) {
        Hit::Drag => HTCAPTION,
        Hit::Blank if mini() => HTCAPTION,
        _ => HTCLIENT,
    }
}

fn button(h: HWND, p: POINT) -> Option<Action> {
    match Bounds::get(h).ok()?.hit(p) {
        Hit::Button(action) => Some(action),
        _ => None,
    }
}

fn cursor_button(h: HWND) -> Option<Action> {
    let mut p = POINT::default();
    unsafe {
        GetCursorPos(&mut p).ok()?;
        ScreenToClient(h, &mut p).ok().ok()?;
    }
    button(h, p)
}

fn update_hover(h: HWND, now: Option<Action>) {
    let old = SURFACE.with_borrow_mut(|s| std::mem::replace(&mut s.hover, now));
    if old == now {
        return;
    }
    unsafe {
        if old.is_none() && now.is_some() {
            let _ = TrackMouseEvent(&mut TRACKMOUSEEVENT {
                cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
                dwFlags: TME_LEAVE,
                hwndTrack: h,
                ..Default::default()
            });
        }
        let _ = InvalidateRect(Some(h), None, false);
    }
}

fn refresh_hover(h: HWND) {
    if !OFFSCREEN.get() && SURFACE.with_borrow(|s| s.hover.is_some()) {
        update_hover(h, cursor_button(h));
    }
}

fn wheel(delta: i32) {
    // Precision touchpads send partial notches. Accumulate instead of rounding
    // each tiny event to a whole line or ignoring it.
    let notches = SURFACE.with_borrow_mut(|s| {
        s.wheel += delta;
        let steps = s.wheel / WHEEL_DELTA as i32;
        s.wheel %= WHEEL_DELTA as i32;
        steps
    });
    if notches != 0 {
        emit(Event::Btn(Action::Scroll(notches)));
    }
}

unsafe extern "system" fn client_proc(h: HWND, m: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    unsafe {
        match m {
            WM_CLOSE => emit(Event::Btn(Action::Close)),
            WM_GETOBJECT if !OFFSCREEN.get() => {
                return access::get_object(h, w, l, || sync_access(h))
                    .unwrap_or_else(|| DefWindowProcW(h, m, w, l));
            }
            WM_NCDESTROY => {
                access::destroy(h);
                return DefWindowProcW(h, m, w, l);
            }
            WM_SETFOCUS | WM_KILLFOCUS if !OFFSCREEN.get() => {
                if m == WM_SETFOCUS && !access::active(h) {
                    access::notify_focus(h);
                } else {
                    refresh_access(h);
                }
                return DefWindowProcW(h, m, w, l);
            }
            access::COMMAND if !OFFSCREEN.get() => {
                if let Some((id, action, invoke)) = access::command(h, w, l) {
                    if invoke {
                        emit(Event::Btn(action));
                    } else {
                        let _ = SetFocus(Some(h));
                        if GetFocus() == h {
                            emit(Event::Focus(id));
                        }
                    }
                }
            }
            WM_NCCALCSIZE => return LRESULT(0),
            WM_NCACTIVATE => return DefWindowProcW(h, m, w, LPARAM(-1)),
            WM_GETMINMAXINFO => size_limits(h, &mut *(l.0 as *mut MINMAXINFO)),
            WM_NCHITTEST => return LRESULT(nonclient_hit(h, point(l)) as isize),
            WM_NCLBUTTONDBLCLK if mini() && w.0 == HTCAPTION as usize => {
                emit(Event::Btn(Action::Show));
            }
            WM_ERASEBKGND => return LRESULT(1),
            WM_PAINT => {
                let mut ps = PAINTSTRUCT::default();
                let _ = BeginPaint(h, &mut ps);
                if !IsIconic(h).as_bool() {
                    // A failed EndDraw discards its target. Retry once with a
                    // fresh target, including after a graphics device reset.
                    let failed = paint(h).or_else(|_| paint(h)).err();
                    SURFACE.with_borrow_mut(|s| s.failed = failed);
                }
                let _ = EndPaint(h, &ps);
            }
            WM_SIZE => {
                let canvas = SURFACE.with_borrow_mut(|s| {
                    s.last_hit.set(None);
                    s.canvas.take()
                });
                // Preserve the font cache during live resizing. Minimize,
                // DPI changes and device loss release the whole target.
                let width = l.0 as u16 as u32;
                let height = (l.0 >> 16) as u16 as u32;
                if w.0 as u32 != SIZE_MINIMIZED
                    && width > 0
                    && height > 0
                    && let Some(target) = canvas
                    && target.resize(width, height).is_ok()
                {
                    SURFACE.with_borrow_mut(|s| s.canvas = Some(target));
                }
                refresh_hover(h);
                refresh_access(h);
                let _ = InvalidateRect(Some(h), None, false);
            }
            WM_DPICHANGED => {
                let r = *(l.0 as *const RECT);
                let dpi = (w.0 as u16 as u32).max(1);
                SURFACE.with_borrow_mut(|s| {
                    s.canvas = None;
                    s.last_hit.set(None);
                });
                fit_window(h, Some((r, dpi)));
                refresh_hover(h);
                refresh_access(h);
                let _ = InvalidateRect(Some(h), None, false);
            }
            WM_ENTERSIZEMOVE => {
                SURFACE.with_borrow_mut(|s| s.moving = true);
                return DefWindowProcW(h, m, w, l);
            }
            // A keyboard move to another monitor of the same DPI or a
            // restore from minimized need not send WM_DPICHANGED. Wait for
            // WM_SIZE to finish and never fight an active drag.
            WM_MOVE | WM_EXITSIZEMOVE if !OFFSCREEN.get() => {
                if m == WM_EXITSIZEMOVE {
                    SURFACE.with_borrow_mut(|s| s.moving = false);
                }
                if !SURFACE.with_borrow(|s| s.moving || s.fit_pending)
                    && IsWindowVisible(h).as_bool()
                    && !IsIconic(h).as_bool()
                    && PostMessageW(Some(h), FIT_WORK_AREA, WPARAM(0), LPARAM(0)).is_ok()
                {
                    SURFACE.with_borrow_mut(|s| s.fit_pending = true);
                }
                return DefWindowProcW(h, m, w, l);
            }
            FIT_WORK_AREA => {
                if !SURFACE.with_borrow(|s| s.moving) {
                    fit_window(h, None);
                }
                SURFACE.with_borrow_mut(|s| s.fit_pending = false);
            }
            WM_DISPLAYCHANGE | WM_SETTINGCHANGE
                if m != WM_SETTINGCHANGE || w.0 == SPI_SETWORKAREA.0 as usize =>
            {
                fit_window(h, None);
                return DefWindowProcW(h, m, w, l);
            }
            WM_KEYDOWN => emit(Event::Btn(Action::Key(w.0 as u32))),
            WM_MOUSEWHEEL => wheel((w.0 >> 16) as i16 as i32),
            WM_SETCURSOR if l.0 as u16 as u32 == HTCLIENT => {
                let cursor = if cursor_button(h).is_some() {
                    IDC_HAND
                } else {
                    IDC_ARROW
                };
                if let Ok(cursor) = LoadCursorW(None, cursor) {
                    let _ = SetCursor(Some(cursor));
                    return LRESULT(1);
                }
            }
            WM_MOUSEMOVE => update_hover(h, button(h, point(l))),
            MOUSE_LEAVE => update_hover(h, None),
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
                let action = button(h, point(l));
                if action.is_some() {
                    update_hover(h, action);
                    let _ = SetCapture(h);
                    SURFACE.with_borrow_mut(|s| s.pressed = action);
                    let _ = InvalidateRect(Some(h), None, false);
                }
            }
            WM_LBUTTONUP => {
                let pressed = SURFACE.with_borrow_mut(|s| s.pressed.take());
                if let Some(action) = pressed {
                    let current = button(h, point(l));
                    if GetCapture() == h {
                        let _ = ReleaseCapture();
                    }
                    update_hover(h, current);
                    let _ = InvalidateRect(Some(h), None, false);
                    if Some(action) == current {
                        emit(Event::Btn(action));
                    }
                }
            }
            WM_CAPTURECHANGED => {
                if SURFACE.with_borrow_mut(|s| s.pressed.take()).is_some() {
                    let _ = InvalidateRect(Some(h), None, false);
                }
            }
            WM_CONTEXTMENU if !OFFSCREEN.get() => {
                if let Ok(Some(action)) = tray::popup(h, mini(), Some(point(l))) {
                    emit(Event::Btn(action));
                }
            }
            _ => return DefWindowProcW(h, m, w, l),
        }
        LRESULT(0)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn batch_conflicts_with_interactive_or_batch_for_same_directory() -> Result<()> {
        let folder = tempfile::tempdir()?;
        let subdir = folder.path().join("nested");
        std::fs::create_dir(&subdir)?;
        let alias = subdir.join("..");
        for batch in [false, true] {
            let held = instance(folder.path(), batch)?.expect("first launch");
            assert_eq!(held.1, instance_name(&alias)?);
            assert!(instance(&alias, true).is_err());
            assert!(instance(&subdir, true)?.is_some());
            drop(held);
        }
        assert!(instance(folder.path(), true)?.is_some());
        Ok(())
    }

    #[test]
    fn work_area_limits_minimum_and_maximization() {
        // A 1366x768 secondary monitor, left of and above the primary,
        // reserving a top taskbar. 640 DIPs at 125% would require 800 px.
        let mi = MONITORINFO {
            rcMonitor: RECT {
                left: -1366,
                top: -300,
                right: 0,
                bottom: 468,
            },
            rcWork: RECT {
                left: -1366,
                top: -252,
                right: 0,
                bottom: 468,
            },
            ..Default::default()
        };
        let mut info = MINMAXINFO::default();
        apply_limits(&mut info, Kind::Main, 120, mi);
        assert_eq!(info.ptMinTrackSize, POINT { x: 1075, y: 720 });
        assert_eq!(info.ptMaxPosition, POINT { x: 0, y: 48 });
        assert_eq!(info.ptMaxSize, POINT { x: 1366, y: 720 });
        assert_eq!(fit(Kind::Main, 120, mi.rcWork, None), mi.rcWork);
        apply_limits(&mut info, Kind::Mini, 144, mi);
        assert_eq!(info.ptMinTrackSize, POINT { x: 450, y: 207 });
        assert_eq!(info.ptMaxTrackSize, info.ptMinTrackSize);
    }

    #[test]
    fn restored_window_rescales_then_clamps_after_a_monitor_disappears() {
        let work = RECT {
            left: 40,
            top: 0,
            right: 1960,
            bottom: 1000,
        };
        let placement = Placement {
            normal: RECT {
                left: -1400,
                top: 800,
                right: -440,
                bottom: 1520,
            },
            dpi: 96,
            maximized: true,
        };
        assert_eq!(
            fit(Kind::Main, 120, work, Some(placement)),
            RECT {
                left: 40,
                top: 100,
                right: 1240,
                bottom: 1000,
            }
        );
        assert_eq!(
            fit(Kind::Mini, 192, work, Some(placement)),
            RECT {
                left: 40,
                top: 724,
                right: 640,
                bottom: 1000,
            }
        );
    }

    #[test]
    fn scaled_hit_focus_and_accessible_bounds_agree_on_small_screens() {
        for (width, height, dpi) in [
            (1366, 720, 120),
            (1024, 700, 192),
            (800, 555, 144),
            (600, 900, 144),
        ] {
            let area = Bounds::new(Kind::Main, width, height, dpi);
            let (w, h) = (area.dip(width), area.dip(height));
            assert!(w >= 860. && h >= 640.);
            assert!(area.scale <= dpi as f32 / 96.);
            assert!((w * area.scale - width as f32).abs() < 0.001);
            assert!((h * area.scale - height as f32).abs() < 0.001);
            let mut m = Model::default();
            let (controls, _) = ui::accessibility(&m, Kind::Main, w, h, false);
            let close = controls.iter().find(|c| c.action == Action::Close).unwrap();
            let r = close.rect;
            let pixel = POINT {
                x: ((r.left + r.right) * 0.5 * area.scale).round() as i32,
                y: ((r.top + r.bottom) * 0.5 * area.scale).round() as i32,
            };
            assert_eq!(area.hit(pixel), Hit::Button(Action::Close));
            m.focus = Some(close.id);
            assert_eq!(
                ui::validate_focus(&mut m, Kind::Main, w, h),
                Some(Action::Close)
            );
        }
    }

    #[test]
    fn skip_duplicate_updates_and_static_ticks_but_keep_date_rollover() {
        let m = Model::default();
        let mut other = m.clone();
        assert!(same_model(&m, &other));
        assert!(!clock_changed(&m, Kind::Main, 0, 10));
        assert!(clock_changed(&m, Kind::Main, 57599, 57600));
        other.online.busy = true;
        assert!(!same_model(&m, &other));
        other.online.busy = false;
        Arc::make_mut(&mut other.data).busy = true;
        assert!(!same_model(&m, &other));
    }

    #[test]
    fn resize_edges_follow_monitor_dpi() {
        for dpi in [96, 120, 144, 192] {
            let area = Bounds::new(Kind::Main, px(1120, dpi), px(760, dpi), dpi);
            assert_eq!(area.dip(area.width), 1120.);
            let edge = px(6, dpi);
            assert_eq!(resize_hit(area, POINT { x: edge, y: edge }), None);
            assert_eq!(
                resize_hit(
                    area,
                    POINT {
                        x: edge - 1,
                        y: edge
                    }
                ),
                Some(HTLEFT)
            );
            assert_eq!(
                resize_hit(
                    area,
                    POINT {
                        x: area.width - 1,
                        y: 0
                    }
                ),
                Some(HTTOPRIGHT)
            );
            assert_eq!(
                resize_hit(
                    area,
                    POINT {
                        x: 0,
                        y: area.height - 1
                    }
                ),
                Some(HTBOTTOMLEFT)
            );
        }
    }

    #[test]
    fn mouse_coordinates_can_be_negative_on_secondary_monitors() {
        let screen = LPARAM(((-500isize) << 16) | (-1920i16 as u16 as isize));
        assert_eq!(point(screen), POINT { x: -1920, y: -500 });
    }

    #[test]
    fn precision_wheel_combines_partial_steps_and_reverses() {
        wheel(90);
        assert!(take_event().is_none());
        wheel(60);
        assert!(matches!(take_event(), Some(Event::Btn(Action::Scroll(1)))));
        wheel(-30);
        assert!(take_event().is_none());
        wheel(-240);
        assert!(matches!(take_event(), Some(Event::Btn(Action::Scroll(-2)))));
        assert!(take_event().is_none());
    }
}

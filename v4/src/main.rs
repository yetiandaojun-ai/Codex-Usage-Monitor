#![windows_subsystem = "windows"]
mod access;
mod canvas;
mod icons;
mod online;
mod quota;
#[cfg(test)]
mod scenarios;
mod session_worker;
mod transport;
mod trusted;
use online::Online;
mod tray;
mod ui;
mod window;
mod worker;
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use std::{
    env, fs,
    path::{Path, PathBuf},
    process::ExitCode,
    sync::Arc,
    time::Instant,
};
use ui::{Action as A, Kind, Model, Page};
use window::{Event, Host};
use windows::{
    Win32::{
        System::Com::*,
        UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
    core::{HSTRING, w},
};
use worker::Worker;

#[derive(Serialize, Deserialize, PartialEq, Eq)]
struct Prefs {
    dark: bool,
    compact: bool,
    close_tray: bool,
    interval: u64,
    #[serde(default)]
    online: bool,
}
impl From<&Model> for Prefs {
    fn from(m: &Model) -> Self {
        Self {
            dark: m.dark,
            compact: m.compact,
            close_tray: m.close_tray,
            interval: m.interval,
            online: m.online.enabled,
        }
    }
}
fn model(settings: &Path) -> Model {
    let mut m = Model::default();
    if let Some(p) = fs::read(settings)
        .ok()
        .and_then(|v| serde_json::from_slice::<Prefs>(&v).ok())
    {
        m.dark = p.dark;
        m.online.enabled = p.online;
        m.compact = p.compact;
        m.close_tray = p.close_tray;
        if matches!(p.interval, 0 | 3 | 10 | 30) {
            m.interval = p.interval;
        }
    }
    m
}
fn save(settings: &Path, p: &Prefs) -> Result<()> {
    let tmp = settings.with_extension("tmp");
    fs::write(&tmp, serde_json::to_vec(p)?)?;
    fs::rename(&tmp, settings)?;
    Ok(())
}
fn message(text: &str, style: MESSAGEBOX_STYLE) -> MESSAGEBOX_RESULT {
    unsafe { MessageBoxW(None, &HSTRING::from(text), w!("Codex 用量助手"), style) }
}
fn current_focus(m: &mut Model, host: &Host) -> Option<A> {
    let Some(k) = host.kind() else {
        m.focus = None;
        return None;
    };
    let (w, h) = host.size();
    ui::validate_focus(m, k, w, h)
}
fn hotkey(m: &mut Model, host: &Host, key: u32) -> Option<A> {
    let kind = host.kind()?;
    match key {
        0x09 => {
            let (w, h) = host.size();
            m.focus = ui::focus(m, kind, w, h, unsafe { GetKeyState(VK_SHIFT.0 as i32) } < 0);
            None
        }
        13 | 32 => current_focus(m, host),
        116 => Some(A::Refresh),
        27 if kind == Kind::Mini => Some(A::Show),
        27 if m.focus.is_some() => {
            m.focus = None;
            None
        }
        27 | 8 => Some(A::Back),
        37 => Some(A::Back),
        39 => Some(A::Forward),
        38 => Some(A::Scroll(1)),
        40 => Some(A::Scroll(-1)),
        0x31..=0x34 if unsafe { GetKeyState(VK_CONTROL.0 as i32) } < 0 => Some(A::Page(
            [Page::Overview, Page::Records, Page::Cost, Page::Periods][key as usize - 0x31],
        )),
        _ => None,
    }
}
fn action(
    mut a: A,
    m: &mut Model,
    host: &mut Host,
    worker: &Worker,
    online: &Online,
    settings: &Path,
) -> Result<bool> {
    let keyboard = matches!(a, A::Key(_));
    if let A::Key(k) = a {
        if let Some(next) = hotkey(m, host, k) {
            a = next;
        } else {
            host.update(m)?;
            return Ok(true);
        }
    }
    if !keyboard || matches!(a, A::Page(_) | A::Back | A::Forward | A::Show | A::Mini) {
        m.focus = None;
    }
    let was = Prefs::from(&*m);
    if matches!(a, A::Mini | A::Show) {
        if host.kind().is_none() {
            if m.interval > 0 {
                worker.refresh(false);
            }
            worker.interval(m.interval);
        }
        online.visible(true);
        sync_online(m, worker, online);
    }
    m.clamp_rows(host.size().1);
    match a {
        A::Quit => return Ok(false),
        A::Close if host.kind() == Some(Kind::Mini) || m.close_tray => host.hide()?,
        A::Close => return Ok(false),
        A::Mini => host.open(Kind::Mini, m)?,
        A::Show => host.open(Kind::Main, m)?,
        A::Tray => host.hide()?,
        A::Minimize | A::Maximize => host.control(a)?,
        A::Refresh => {
            worker.refresh(false);
            online.refresh();
        }
        A::CheckQuota => online.refresh(),
        A::OnlineToggle if m.can_connect => {
            online.enable(!m.online.enabled);
            sync_online(m, worker, online);
        }
        A::Deep => {
            if !m.data.busy
                && message(
                    "从头读取全部 Codex 日志？\n\n重算可能耗时一分钟以上。已从磁盘移除的日志所独有的记录将从统计中撤回。原始日志不受影响。",
                    MB_YESNO | MB_DEFBUTTON2 | MB_ICONQUESTION,
                ) == IDYES
            {
                worker.refresh(true);
            }
        }
        _ => m.action(a),
    }
    if host.kind().is_none() {
        online.visible(false);
        if m.interval > 0 {
            worker.interval(m.interval.max(30));
        }
    }
    m.clamp_rows(host.size().1);
    let pref = Prefs::from(&*m);
    if pref != was {
        if pref.interval != was.interval {
            worker.interval(pref.interval);
        }
        if save(settings, &pref).is_err() {
            message(
                "本次设置已应用，无法保存到本地目录。",
                MB_OK | MB_ICONWARNING,
            );
        }
    }
    current_focus(m, host);
    host.update(m)?;
    Ok(true)
}

fn sync_online(m: &mut Model, worker: &Worker, online: &Online) {
    if let Some(state) = online.latest() {
        if state.epoch != m.online.epoch {
            if m.online.live.as_ref().map(|l| &l.owner) != state.live.as_ref().map(|l| &l.owner) {
                m.limit = usize::MAX;
            }
            worker.quota(state.epoch, state.live.clone());
        }
        m.online = state;
    }
}

fn run(
    home: PathBuf,
    root: PathBuf,
    preview: Option<PathBuf>,
    can_connect: bool,
    check_live: bool,
) -> Result<()> {
    let started = Instant::now();
    let test = preview.is_some();
    let timing_only = check_live || env::args_os().any(|a| a == "--measure");
    let id = codex_meter::Engine::profile_id(&home)?;
    let dir = root.join(id);
    fs::create_dir_all(&dir)?;
    ensure!(
        !dir.canonicalize()?.starts_with(home.canonicalize()?),
        "统计目录应与源目录隔离"
    );
    let dir = dir.canonicalize()?;
    let db = dir.join("usage.sqlite");
    let settings = dir.join("settings.json");
    let mut m = if test {
        Model::default()
    } else {
        model(&settings)
    };
    m.can_connect = can_connect;
    m.online.enabled = check_live || (!test && can_connect && m.online.enabled);
    m.online.busy = m.online.enabled;
    let Some((_instance, name)) = window::instance(&dir, test)? else {
        return Ok(());
    };
    let hwnd = window::controller(&name, test)?;
    let mut host = Host::new(hwnd)?;
    Arc::make_mut(&mut m.data).busy = true;
    let mut session_service = SessionService::default();
    let mut worker = Worker::start(home.clone(), db.clone(), hwnd.0 as isize, m.interval)?;
    let mut online = Online::start(home.clone(), hwnd.0 as isize, m.online.enabled)?;
    let mut tick = chrono::Utc::now().timestamp_millis();
    let mut produced = !test;
    let mut first = 0;
    let mut saved = None;
    let mut clock = Instant::now();
    let mut confirmed = None;
    unsafe {
        SetTimer(Some(hwnd), 87, 1000, None);
    }
    'outer: loop {
        let mut msg = MSG::default();
        let got = unsafe { GetMessageW(&mut msg, None, 0, 0) }.0;
        ensure!(got != -1, "无法获取窗口消息");
        if got == 0 {
            break;
        }
        unsafe {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if msg.message == WM_TIMER && msg.wParam.0 == 87 {
            if test && started.elapsed().as_secs() > 140 {
                anyhow::bail!("启动测试超时");
            }
            let wall = chrono::Utc::now().timestamp_millis();
            if wall < tick || wall - tick > 30_000 {
                online.invalidate();
                sync_online(&mut m, &worker, &online);
                if m.interval > 0 && host.kind().is_some() {
                    worker.refresh(false);
                }
                current_focus(&mut m, &host);
                host.update(&m)?;
            }
            tick = wall;
            if session_service.retry.is_some_and(|t| t <= Instant::now()) {
                session_service.poll(&mut m, &host, &home, &db, hwnd.0 as isize);
                host.update(&m)?;
            }
            if clock.elapsed().as_secs() >= 10 {
                current_focus(&mut m, &host);
                host.tick(&m)?;
                clock = Instant::now();
            }
        }
        while let Some(event) = window::take_event() {
            match event {
                Event::Start => {
                    host.open(Kind::Main, &m)?;
                    first = started.elapsed().as_millis();
                }
                Event::Reinstall => host.reinstall()?,
                Event::Work => {
                    sync_online(&mut m, &worker, &online);
                    if let Some(d) = worker.latest() {
                        m.data = d;
                    }
                    session_service.poll(&mut m, &host, &home, &db, hwnd.0 as isize);
                    if confirmed.is_none() && m.online.live.is_some() {
                        confirmed = Some(started.elapsed().as_millis());
                    }
                    if m.online.live.as_ref().is_some_and(|q| q.changed(&m.data)) {
                        online.invalidate();
                        sync_online(&mut m, &worker, &online);
                    }
                    current_focus(&mut m, &host);
                    host.update(&m)?;
                    if m.data.snapshot.is_some() || m.data.error.is_some() {
                        if m.data.snapshot.is_some() && saved.is_none() {
                            saved = Some(started.elapsed().as_millis());
                        }
                        if let Some(folder) = preview.as_ref()
                            && !m.data.busy
                            && (!check_live
                                || m.online.fault.is_some()
                                || m.online.live.is_some() && m.data.generation == m.online.epoch)
                        {
                            ensure!(
                                m.data.error.is_none(),
                                "测试数据读取失败 {:?}",
                                m.data.error
                            );
                            let fresh = started.elapsed().as_millis();
                            worker.stop();
                            online.stop();
                            if check_live {
                                fs::create_dir_all(folder)?;
                                let live = m.online.live.as_ref().ok_or_else(|| {
                                    anyhow::anyhow!("在线核验失败 {:?}", m.online.fault)
                                })?;
                                let result=m.data.projections.iter().map(|v|serde_json::json!({
                                   "minutes":v.official.minutes, "official_used":v.official.used,"effective_used":v.effective.used,
                                   "remaining_tokens":v.forecast.remaining,"exhaust_ms":v.forecast.exhaust_ms,
                                   "calls":v.forecast.basis.as_ref().map(|b|b.calls),"points":v.forecast.basis.as_ref().map(|b|b.points),
                                   "tokens_reason":v.forecast.tokens_reason,"pace_reason":v.forecast.pace_reason,
                                   "inferred":v.inferred})).collect::<Vec<_>>();
                                fs::write(
                                    folder.join("outcome.json"),
                                    serde_json::to_vec_pretty(&serde_json::json!({
                                    "windows":live.limits.len(),"identified":live.identified,"restricted":live.restricted,
                                    "error":m.data.prediction_error,"prediction":result}))?,
                                )?;
                            }
                            if !timing_only {
                                let snap = m.data.snapshot.as_ref().context("缺少快照")?;
                                m.sessions = Some(Arc::new(codex_meter::sessions::read(
                                    &home,
                                    &db,
                                    &snap.profile,
                                    snap.revision,
                                    &std::sync::atomic::AtomicBool::new(false),
                                )?));
                                render(folder, &mut host, &mut m)?;
                            } else {
                                fs::create_dir_all(folder)?;
                                host.open(Kind::Mini, &m)?;
                                host.hide()?;
                                host.open(Kind::Main, &m)?;
                            }
                            fs::write(
                                folder.join("timing.json"),
                                serde_json::to_vec(
                                    &serde_json::json!({"first_paint_ms":first,"first_data_ms":saved,"ready_ms":fresh,"confirmed_ms":confirmed.unwrap_or_default()}),
                                )?,
                            )?;
                            produced = true;
                            break 'outer;
                        }
                    }
                }
                Event::Focus(id) => {
                    m.focus = Some(id);
                    current_focus(&mut m, &host);
                    host.update(&m)?;
                }
                Event::Btn(a) => {
                    if matches!(a, A::SessionRetry) {
                        session_service.reset(&mut m);
                    }
                    if !action(a, &mut m, &mut host, &worker, &online, &settings)? {
                        break 'outer;
                    }
                    session_service.poll(&mut m, &host, &home, &db, hwnd.0 as isize);
                    host.update(&m)?;
                }
            }
        }
    }
    session_service.reset(&mut m);
    host.hide()?;
    online.stop();
    worker.stop();
    ensure!(produced, "批处理提前结束，未生成本次结果");
    Ok(())
}
fn render(dir: &Path, host: &mut Host, m: &mut Model) -> Result<()> {
    fs::create_dir_all(dir)?;
    for (filename, page, kind, w, h, dark, dpi) in [
        ("overview", Page::Overview, Kind::Main, 1120, 760, true, 96),
        ("light", Page::Overview, Kind::Main, 1120, 760, false, 96),
        ("compact", Page::Overview, Kind::Main, 920, 675, true, 96),
        ("narrow", Page::Overview, Kind::Main, 860, 640, true, 96),
        ("high-dpi", Page::Overview, Kind::Main, 950, 665, false, 144),
        ("forecast", Page::Forecast, Kind::Main, 1120, 760, true, 96),
        ("sessions", Page::Sessions, Kind::Main, 1120, 760, true, 96),
        (
            "session-detail",
            Page::Sessions,
            Kind::Main,
            960,
            650,
            false,
            96,
        ),
        ("records", Page::Records, Kind::Main, 1100, 750, true, 96),
        ("cost", Page::Cost, Kind::Main, 1050, 690, false, 96),
        ("periods", Page::Periods, Kind::Main, 960, 650, true, 96),
        ("detail", Page::Detail, Kind::Main, 970, 660, true, 96),
        ("settings", Page::Settings, Kind::Main, 960, 640, false, 96),
        ("status", Page::Status, Kind::Main, 860, 640, true, 96),
        ("mini", Page::Overview, Kind::Mini, 300, 138, true, 96),
        (
            "mini-light",
            Page::Overview,
            Kind::Mini,
            300,
            138,
            false,
            96,
        ),
    ] {
        m.dark = dark;
        m.compact = filename == "compact";
        m.span = if m.compact { 30 } else { 7 };
        m.action(A::Page(page));
        if filename == "session-detail"
            && let Some(id) = m
                .sessions
                .as_ref()
                .and_then(|r| r.grouped.first())
                .map(|r| r.id)
        {
            m.action(A::Thread(id));
        }
        host.open(kind, m)?;
        canvas::save_png(
            &dir.join(format!("{filename}.png")),
            w * dpi / 96,
            h * dpi / 96,
            dpi as f32,
            |c| {
                ui::paint(
                    c,
                    m,
                    kind,
                    w as f32,
                    h as f32,
                    if m.compact {
                        Some(A::HoverBar(26))
                    } else {
                        None
                    },
                    None,
                    false,
                )
            },
        )?;
    }
    host.hide()?;
    host.open(Kind::Main, m)?;
    Ok(())
}
fn execute() -> Result<()> {
    let mut args = env::args_os().skip(1);
    let mut preview = None;
    let mut check_live = false;
    let mut home = None;
    let mut root = None;
    while let Some(flag) = args.next() {
        let path = PathBuf::from(args.next().context("缺少目录")?);
        match flag.to_str() {
            Some("--home") => home = Some(path),
            Some("--data") => root = Some(path),
            Some("--preview" | "--measure" | "--live-check") => {
                ensure!(preview.is_none(), "不可组合多个测量模式");
                check_live = flag == "--live-check";
                preview = Some(path);
            }
            _ => anyhow::bail!("未知参数"),
        }
    }

    let can_connect =
        home.is_none() && (!env::args_os().any(|s| s == "--preview" || s == "--measure"));
    ensure!(
        !check_live || can_connect,
        "仅允许默认 Codex 档案执行在线核验"
    );
    ensure!(
        check_live || preview.is_none() || home.is_some() && root.is_some(),
        "预览必须指定测试数据目录"
    );
    if let Some(p) = preview.as_ref() {
        ensure!(
            !p.join("timing.json").try_exists()?
                && (!check_live || !p.join("outcome.json").try_exists()?),
            "测量输出目录已有旧结果，请选择新的目录"
        );
    }
    let home = home
        .or_else(|| {
            env::var_os("CODEX_HOME")
                .filter(|s| !s.is_empty())
                .map(PathBuf::from)
        })
        .or_else(|| env::var_os("USERPROFILE").map(|s| PathBuf::from(s).join(".codex")))
        .context("找不到 Codex 目录")?;
    let root = root.unwrap_or(
        env::current_exe()?
            .parent()
            .context("程序目录无效")?
            .join("data"),
    );
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
    }
    let res = run(home, root, preview, can_connect, check_live);
    unsafe { CoUninitialize() };
    res
}
fn main() -> ExitCode {
    if let Err(e) = execute() {
        if !env::args_os().any(|s| s == "--preview" || s == "--measure" || s == "--live-check") {
            message(&format!("无法打开用量助手。\n{e:#}"), MB_OK | MB_ICONERROR);
        } else {
            eprintln!("{e:#}");
        }
        ExitCode::FAILURE
    } else {
        ExitCode::SUCCESS
    }
}

#[derive(Default)]
struct SessionService {
    reader: Option<session_worker::SessionWorker>,
    retry: Option<Instant>,
    failed: bool,
}
impl SessionService {
    fn reset(&mut self, m: &mut Model) {
        if let Some(r) = self.reader.as_ref() {
            r.clear();
        }
        self.retry = None;
        self.failed = false;
        m.sessions = None;
        m.session_error = false;
    }
    fn poll(&mut self, m: &mut Model, host: &Host, home: &Path, db: &Path, hwnd: isize) {
        if m.location.page != Page::Sessions || host.kind() != Some(Kind::Main) {
            if self.reader.is_some() {
                self.reset(m);
            }
            return;
        }
        let Some(snap) = m.data.snapshot.as_ref() else {
            return;
        };
        let rev = snap.revision;
        let profile = &snap.profile;
        if self.reader.is_none() {
            match session_worker::SessionWorker::start(home.to_owned(), db.to_owned(), hwnd) {
                Ok(w) => self.reader = Some(w),
                Err(_) => {
                    m.session_error = true;
                    return;
                }
            }
        }
        let Some(r) = &self.reader else { return };
        if let Some(update) = r.latest()
            && update.revision == rev
            && update.profile == *profile
        {
            match update.result {
                Ok(report) => {
                    m.sessions = Some(report);
                    m.session_error = false;
                    self.retry = None;
                    self.failed = false;
                    m.clamp_rows(host.size().1);
                    current_focus(m, host);
                    return;
                }
                Err(_) => {
                    m.session_error = true;
                    self.failed = true;
                    self.retry = Some(Instant::now() + std::time::Duration::from_secs(3));
                }
            }
        }
        if self.failed && self.retry.is_some_and(|d| d > Instant::now()) {
            return;
        }
        self.retry = None;
        if m.sessions.as_ref().is_none_or(|v| v.revision != rev) {
            r.request(profile, rev);
        }
    }
}

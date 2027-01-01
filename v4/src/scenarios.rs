//! The mock online reader is compiled into the test binary only.
use super::*;
use chrono::Utc;
use codex_meter::{Engine, model::key};
use serde_json::json;

#[test]
#[ignore = "requires generated qa/fixture. No network or account access."]
fn preview_online() -> Result<()> {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    let home = base.join("qa/fixture");
    let profile = tempfile::tempdir()?;
    let mut e = Engine::open(&home, &profile.path().join("demo.sqlite"))?;
    let s = e.refresh(false)?;
    let q = &s.last_observed[0];
    let now = Utc::now().timestamp_millis();
    let reply = json!({"accountHash":key("test-user"),"planType":"pro","rateLimits":{"limitId":"codex","planType":"pro","primary":{"usedPercent":46,"windowDurationMins":10080,"resetsAt":q.reset}}});
    let live = quota::parse(&reply, now).unwrap();
    let projections = e.projections(s.revision, &live.limits, now)?;
    assert!(projections[0].forecast.remaining.is_some());
    assert!(
        projections[0].forecast.exhaust_ms.is_some(),
        "{}",
        projections[0].forecast.pace_reason
    );
    let mut m = Model {
        can_connect: true,
        sessions: Some(Arc::new(codex_meter::sessions::read(
            &home,
            &profile.path().join("demo.sqlite"),
            &s.profile,
            s.revision,
            &std::sync::atomic::AtomicBool::new(false),
        )?)),
        online: online::State {
            enabled: true,
            live: Some(Arc::new(live)),
            epoch: 2,
            ..Default::default()
        },
        data: Arc::new(worker::Data {
            days: e.days()?.into(),
            months: e.months()?.into(),
            periods: e.periods()?.into(),
            snapshot: Some(s),
            projections,
            generation: 2,
            ..Default::default()
        }),
        ..Default::default()
    };
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
    }
    let directory = base.join("previews/beta");
    {
        let controller = window::controller(&HSTRING::from("Usage Preview Synthetic"), true)?;
        let mut host = Host::new(controller)?;
        render(&directory, &mut host, &mut m)?;
        m.dark = true;
        m.compact = false;
        m.span = 7;
        let save = |name: &str, m: &Model| {
            canvas::save_png(&directory.join(name), 960, 650, 96., |c| {
                ui::paint(c, m, Kind::Main, 960., 650., None, None, false)
            })
        };
        let mut dual = reply.clone();
        dual["rateLimits"]["secondary"] =
            json!({"usedPercent":100,"windowDurationMins":300,"resetsAt":now/1000+2700});
        m.online.live = Some(Arc::new(quota::parse(&dual, now).unwrap()));
        save("dual.png", &m)?;
        let mut view = m.clone();
        view.action(A::Page(Page::Sessions));
        view.online = Default::default();
        view.dark = false;
        let mut session_service = SessionService::default();
        view.sessions = None;
        let localdb = profile.path().join("demo.sqlite");
        session_service.poll(&mut view, &host, &home, &localdb, 0);
        let start = Instant::now();
        while view.sessions.is_none() {
            ensure!(start.elapsed().as_secs() < 10, "会话后台读取超时");
            std::thread::sleep(std::time::Duration::from_millis(12));
            session_service.poll(&mut view, &host, &home, &localdb, 0);
        }
        view.action(A::SortSessions(true));
        save("sessions-light.png", &view)?;
        let instance = view
            .sessions
            .as_ref()
            .unwrap()
            .at(true, 10080, true, 0)
            .unwrap();
        let opened = instance.id;
        let action = ui::hit(&view, Kind::Main, 960., 650., 367., 237.);
        assert_eq!(action, ui::Hit::Button(A::Thread(opened)));
        view.action(A::Thread(opened));
        assert_eq!(view.location.thread, Some(opened));
        view.action(A::Back);
        assert_eq!(view.location.thread, None);
        assert!(view.location.by_quota);
        view.action(A::Page(Page::Overview));
        session_service.poll(&mut view, &host, &home, &localdb, 0);
        assert!(view.sessions.is_none());
        m.action(A::SelectLimit(10080));
        canvas::save_png(&directory.join("mini-blocked.png"), 300, 138, 96., |c| {
            ui::paint(c, &m, Kind::Mini, 300., 138., None, None, false)
        })?;
        m.limit = usize::MAX;
        // A button that disappears after the account check must not be
        // activated a second time by Enter or Space. No live call is needed.
        let mut offline = m.clone();
        offline.online = online::State::default();
        let (w, h) = host.size();
        let toggle = ui::accessibility(&offline, Kind::Main, w, h, false)
            .0
            .into_iter()
            .find(|c| c.action == A::OnlineToggle)
            .unwrap();
        offline.focus = Some(toggle.id);
        assert_eq!(hotkey(&mut offline, &host, 13), Some(A::OnlineToggle));
        offline.online = m.online.clone();
        for vk in [13, 32] {
            offline.focus = Some(toggle.id);
            assert_eq!(hotkey(&mut offline, &host, vk), None);
            assert!(offline.focus.is_none());
        }
        let mut partial = dual.clone();
        partial["rateLimits"]["secondary"]["resetsAt"] = json!(null);
        offline.online.live = Some(Arc::new(quota::parse(&partial, now).unwrap()));
        save("partial.png", &offline)?;
        let mut price = m.clone();
        let mut row = price.data.days[0].clone();
        row.totals.unpriced = row.totals.calls;
        row.totals.nano_usd = 0;
        Arc::make_mut(&mut price.data).days = vec![row].into();
        price.metric = 2;
        canvas::save_png(&directory.join("missing-price.png"), 960, 650, 96., |c| {
            ui::paint(
                c,
                &price,
                Kind::Main,
                960.,
                650.,
                Some(A::HoverBar(6)),
                None,
                false,
            )
        })?;
        m.online.live = None;
        m.online.fault = Some(transport::Fault::LoggedOut);
        m.online.epoch += 1;
        save("signed-out.png", &m)?;
    }
    unsafe {
        CoUninitialize();
    }
    Ok(())
}

/// Opt-in soak fixture. Always offline, test-only, with its own ephemeral ledger.
/// The coordinating script samples the test process, never the real desktop.
#[test]
#[ignore = "run via qa/idle.py with generated local fixtures"]
fn window_idle() -> Result<()> {
    let mode = env::var("USAGE_BENCH_MODE")?;
    ensure!(
        matches!(mode.as_str(), "main" | "mini" | "tray" | "cycles"),
        "unknown fixture"
    );
    let d = tempfile::tempdir()?;
    let home = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("qa/fixture");
    let db = d.path().join("demo.sqlite");
    let mut worker = Worker::start(home, db, 0, 3)?;
    let deadline = Instant::now() + std::time::Duration::from_secs(120);
    let data = loop {
        ensure!(Instant::now() < deadline, "fixture failed to initialize");
        if let Some(data) = worker.latest()
            && !data.busy
        {
            ensure!(
                data.error.is_none() && data.snapshot.is_some(),
                "sample read failed"
            );
            break data;
        }
        std::thread::sleep(std::time::Duration::from_millis(10));
    };
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
    }
    {
        let controller = window::controller(
            &HSTRING::from(format!("Beta2.offline.{}.{}", mode, std::process::id())),
            true,
        )?;
        let mut host = Host::new(controller)?;
        let mut m = Model {
            data,
            ..Default::default()
        };
        host.open(Kind::Main, &m)?;
        if mode == "mini" {
            host.open(Kind::Mini, &m)?;
        }
        if mode == "tray" {
            host.hide()?;
            worker.interval(30);
        }
        println!("MEASURE_BEGIN");
        std::io::Write::flush(&mut std::io::stdout())?;
        let mut tick = Instant::now();
        let mut changes = 0;
        let mut loops = 0;
        let pump = || -> Result<()> {
            let mut msg = MSG::default();
            while unsafe { PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE) }.as_bool() {
                unsafe {
                    let _ = TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }
            }
            while window::take_event().is_some() {}
            Ok(())
        };
        let began = Instant::now();
        if mode == "cycles" {
            for i in 0..9600 {
                if i % 100 == 0 {
                    host.hide()?;
                    host.open(Kind::Mini, &m)?;
                    host.open(Kind::Main, &m)?;
                }
                if i % 20 == 0 {
                    m.action(A::Page(
                        [
                            Page::Overview,
                            Page::Settings,
                            Page::Records,
                            Page::Cost,
                            Page::Periods,
                            Page::Forecast,
                        ][i / 20 % 6],
                    ));
                    host.update(&m)?;
                }
                pump()?;
                host.tick(&m)?;
                loops += 1;
            }
        } else {
            while began.elapsed().as_secs() < 122 {
                pump()?;
                if let Some(data) = worker.latest() {
                    m.data = data;
                    host.update(&m)?;
                    changes += 1;
                }
                if tick.elapsed().as_secs() >= 10 {
                    host.tick(&m)?;
                    tick = Instant::now();
                }
                std::thread::sleep(std::time::Duration::from_millis(95));
                loops += 1;
            }
        }
        println!("MEASURE_END changes={changes} ticks={loops}");
        host.hide()?;
        worker.stop();
    }
    unsafe {
        CoUninitialize();
    }
    Ok(())
}

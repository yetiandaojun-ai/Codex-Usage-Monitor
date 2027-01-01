//! One writer owns the index. A second, read-only connection estimates usage
//! on an exact committed revision. No file access runs under the UI mailbox lock.
use crate::quota::Live;
use anyhow::{Context, Result};
use codex_meter::{
    Engine, Snapshot,
    projection::Projection,
    report::{Day, Group},
};
use std::{
    io::ErrorKind,
    path::{Path, PathBuf},
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use windows::Win32::{
    Foundation::{HWND, LPARAM, WPARAM},
    UI::WindowsAndMessaging::PostMessageW,
};

mod prediction;
use prediction::{Task, now_ms};

#[derive(Clone, Default)]
pub struct Data {
    pub projections: Vec<Projection>,
    pub prediction_error: bool,
    /// Online epoch whose projections have settled (including pauses).
    pub generation: u64,
    pub snapshot: Option<Snapshot>,
    // Progress, online results and unchanged scans all share these arrays.
    pub days: Arc<[Day]>,
    pub months: Arc<[Day]>,
    pub periods: Arc<[Group]>,
    pub accounts: Arc<[Group]>,
    pub cached: bool,
    pub busy: bool,
    pub progress: Option<(usize, usize)>,
    pub error: Option<String>,
}

impl Data {
    fn read(engine: &Engine, snapshot: Snapshot) -> Result<Self> {
        let days = engine.days()?.into();
        let months = engine.months()?.into();
        let periods = engine.periods()?.into();
        let accounts = engine.accounts()?.into();
        // A different process could have committed between the separate reads.
        anyhow::ensure!(
            engine.cached()?.is_some_and(|s| {
                s.revision == snapshot.revision && s.profile == snapshot.profile
            }),
            "读取时统计版本已更新"
        );
        Ok(Self {
            snapshot: Some(snapshot),
            days,
            months,
            periods,
            accounts,
            ..Self::default()
        })
    }

    fn same_revision(&self, next: &Snapshot) -> bool {
        self.snapshot
            .as_ref()
            .is_some_and(|s| s.profile == next.profile && s.revision == next.revision)
    }

    fn can_reuse_groups(&self, next: &Snapshot) -> bool {
        next.method == "incremental"
            && next.removed_files == 0
            && next.refreshed_ids == 0
            && self.snapshot.as_ref().is_some_and(|prev| {
                (prev.revision == next.revision
                    || prev.revision.checked_add(1) == Some(next.revision))
                    && prev.profile == next.profile
                    && prev.totals == next.totals
                    && prev.rate_version == next.rate_version
            })
    }
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Job {
    Automatic,
    Manual,
    Full,
}

#[derive(Default)]
struct Schedule {
    interval: Duration,
    pending: Option<Job>,
    active: Option<Job>,
}

impl Schedule {
    fn request(&mut self, job: Job) {
        // At most one follow-up. A confirmed rebuild supersedes any scan.
        if self.active < Some(job) {
            self.pending = self.pending.max(Some(job));
        }
    }
}

enum Work {
    Scan(Job),
    Predict(Task),
}

#[derive(Default)]
struct State {
    data: Arc<Data>,
    dirty: bool,
    posted: bool,
    schedule: Schedule,
    prediction: prediction::Queue,
}

struct Shared {
    hwnd: isize,
    state: Mutex<State>,
    writer: Condvar,
    reader: Condvar,
    stopping: AtomicBool,
}

impl Shared {
    fn publish(&self, state: &mut State) {
        if self.stopping.load(Ordering::Acquire) {
            return;
        }
        state.dirty = true;
        if !state.posted && self.hwnd != 0 {
            // SAFETY: asynchronous notification with no borrowed payload.
            // A stale/destroyed HWND causes PostMessageW to fail.
            state.posted = unsafe {
                PostMessageW(
                    Some(HWND(self.hwnd as *mut _)),
                    crate::window::WORK,
                    WPARAM(0),
                    LPARAM(0),
                )
            }
            .is_ok();
        }
    }

    fn next(&self, finished: Instant) -> Option<Work> {
        let mut state = self.state.lock().unwrap();
        while !self.stopping.load(Ordering::Acquire) {
            let scan = &mut state.schedule;
            let delay = (!scan.interval.is_zero())
                .then(|| scan.interval.saturating_sub(finished.elapsed()));
            if let Some(job) = scan
                .pending
                .take()
                .or_else(|| (delay == Some(Duration::ZERO)).then_some(Job::Automatic))
            {
                scan.active = Some(job);
                return Some(Work::Scan(job));
            }
            let retry = state
                .prediction
                .due
                .map(|t| t.saturating_duration_since(Instant::now()));
            if retry == Some(Duration::ZERO) {
                let State {
                    data, prediction, ..
                } = &mut *state;
                if let Some(task) = prediction.take(data, now_ms()) {
                    return Some(Work::Predict(task));
                }
                self.publish(&mut state);
                continue;
            }
            // Prediction work never resets or starts the local scan timer.
            state = match delay.into_iter().chain(retry).min() {
                Some(d) => self.writer.wait_timeout(state, d).unwrap().0,
                None => self.writer.wait(state).unwrap(),
            };
        }
        None
    }
}

pub struct Worker {
    shared: Arc<Shared>,
    thread: Option<JoinHandle<()>>,
    reader: Option<JoinHandle<()>>,
}

impl Worker {
    pub fn start(home: PathBuf, db: PathBuf, hwnd: isize, interval: u64) -> Result<Self> {
        Self::spawn(home, db, hwnd, interval, prediction::read)
    }

    fn spawn(
        home: PathBuf,
        db: PathBuf,
        hwnd: isize,
        interval: u64,
        read: impl FnMut(&Path, &Task) -> Result<Vec<Projection>> + Send + 'static,
    ) -> Result<Self> {
        anyhow::ensure!(db.is_absolute(), "统计数据库必须使用绝对路径");
        let shared = Arc::new(Shared {
            hwnd,
            state: Mutex::new(State {
                data: Arc::new(Data {
                    busy: true,
                    ..Data::default()
                }),
                schedule: Schedule {
                    interval: Duration::from_secs(interval),
                    pending: Some(Job::Automatic),
                    active: None,
                },
                ..State::default()
            }),
            writer: Condvar::new(),
            reader: Condvar::new(),
            stopping: AtomicBool::new(false),
        });
        let mut worker = Self {
            shared,
            thread: None,
            reader: None,
        };
        // Drop also stops the waiting reader if starting the writer fails.
        let shared = Arc::clone(&worker.shared);
        let path = db.clone();
        worker.reader = Some(
            thread::Builder::new()
                .name("usage-prediction".into())
                .spawn(move || prediction::run(&shared, &path, read))
                .context("无法启动用量预测线程")?,
        );
        let shared = Arc::clone(&worker.shared);
        worker.thread = Some(
            thread::Builder::new()
                .name("usage-index".into())
                .spawn(move || run(&shared, &home, &db))
                .context("无法启动本机统计线程")?,
        );
        Ok(worker)
    }

    /// The UI confirms a full rebuild before passing deep=true.
    pub fn refresh(&self, deep: bool) {
        let mut state = self.shared.state.lock().unwrap();
        state
            .schedule
            .request(if deep { Job::Full } else { Job::Manual });
        self.shared.writer.notify_one();
    }

    pub fn interval(&self, seconds: u64) {
        self.shared.state.lock().unwrap().schedule.interval = Duration::from_secs(seconds);
        self.shared.writer.notify_one();
    }

    pub fn quota(&self, epoch: u64, live: Option<Arc<Live>>) {
        let mut state = self.shared.state.lock().unwrap();
        let State {
            data, prediction, ..
        } = &mut *state;
        if prediction.update(data, epoch, live) {
            self.shared.publish(&mut state);
            self.shared.writer.notify_one();
        }
    }

    pub fn latest(&self) -> Option<Arc<Data>> {
        let mut state = self.shared.state.lock().unwrap();
        state.posted = false;
        std::mem::take(&mut state.dirty).then(|| Arc::clone(&state.data))
    }

    pub fn stop(&mut self) {
        {
            let mut state = self.shared.state.lock().unwrap();
            self.shared.stopping.store(true, Ordering::Release);
            state.prediction.cancel();
            self.shared.writer.notify_one();
            self.shared.reader.notify_one();
        }
        for thread in [self.thread.take(), self.reader.take()]
            .into_iter()
            .flatten()
        {
            let _ = thread.join();
        }
    }
}

impl Drop for Worker {
    fn drop(&mut self) {
        self.stop();
    }
}

fn run(shared: &Shared, home: &Path, db: &Path) {
    let mut engine = None;
    let mut recorded = None;
    let mut finished = Instant::now();
    while let Some(work) = shared.next(finished) {
        let job = match work {
            Work::Scan(job) => job,
            Work::Predict(task) => {
                prediction::submit(shared, engine.as_mut(), &mut recorded, task);
                continue;
            }
        };
        let result = refresh(shared, home, db, &mut engine, job);
        if shared.stopping.load(Ordering::Acquire) {
            break;
        }
        if result.is_err() {
            engine = None;
            recorded = None;
        }
        let mut state = shared.state.lock().unwrap();
        let State {
            data,
            prediction,
            schedule,
            ..
        } = &mut *state;
        let view = Arc::make_mut(data);
        let replace = match result {
            Ok(Scan::Report(report)) => {
                *view = report;
                true
            }
            Ok(Scan::Reuse(snapshot)) => {
                // Merge into the current view. The reader may have finished
                // since this scan started.
                let changed = !view.same_revision(&snapshot);
                view.snapshot = Some(snapshot);
                view.cached = false;
                view.error = None;
                changed
            }
            Err(reason) => {
                view.cached = view.snapshot.is_some();
                view.error = Some(reason);
                true
            }
        };
        view.busy = false;
        view.progress = None;
        prediction.plan(view, replace, now_ms());
        finished = Instant::now();
        schedule.active = None;
        // The writer only records online evidence on a later work item.
        shared.publish(&mut state);
    }
}

enum Scan {
    Report(Data),
    Reuse(Snapshot),
}

fn refresh(
    shared: &Shared,
    home: &Path,
    db: &Path,
    engine: &mut Option<Engine>,
    job: Job,
) -> Result<Scan, String> {
    let initial = {
        let mut state = shared.state.lock().unwrap();
        let initial = state.data.snapshot.is_none();
        if job != Job::Automatic || initial {
            Arc::make_mut(&mut state.data).busy = true;
            shared.publish(&mut state);
        }
        initial
    };
    if engine.is_none() {
        *engine = Some(Engine::open(home, db).map_err(|e| reason(&e, "无法打开本机统计档案"))?);
    }
    let engine = engine.as_mut().unwrap();
    // A damaged cached report must not prevent a requested rebuild.
    if initial
        && let Ok(Some(snapshot)) = engine.cached()
        && let Ok(mut saved) = Data::read(engine, snapshot)
    {
        saved.busy = true;
        saved.cached = true;
        let mut state = shared.state.lock().unwrap();
        state.data = Arc::new(saved);
        shared.publish(&mut state);
    }
    if shared.stopping.load(Ordering::Acquire) {
        return Err(String::new());
    }
    let mut sent = Instant::now();
    let progress = |done, total| {
        if shared.stopping.load(Ordering::Acquire) {
            return false;
        }
        if total > 0 && sent.elapsed() >= Duration::from_millis(150) {
            let mut state = shared.state.lock().unwrap();
            if state.data.progress != Some((done, total)) {
                let view = Arc::make_mut(&mut state.data);
                view.busy = true;
                view.progress = Some((done, total));
                shared.publish(&mut state);
            }
            sent = Instant::now();
        }
        true
    };
    let next = match job {
        Job::Automatic => engine.refresh_auto_cancellable(progress),
        Job::Manual | Job::Full => engine.refresh_cancellable(job == Job::Full, progress),
    }
    .map_err(|e| reason(&e, "核对本机用量失败，请重试"))?;
    if shared.stopping.load(Ordering::Acquire) {
        return Err(String::new());
    }
    if shared.state.lock().unwrap().data.can_reuse_groups(&next) {
        Ok(Scan::Reuse(next))
    } else {
        Data::read(engine, next)
            .map(Scan::Report)
            .map_err(|e| reason(&e, "读取统计汇总失败，请重试"))
    }
}

// Never pass through arbitrary OS, database, JSON or log errors: their
// messages can contain private paths or fragments of a malformed record.
fn reason(error: &anyhow::Error, fallback: &str) -> String {
    for cause in error.chain() {
        match cause.to_string().as_str() {
            "无法访问 Codex 数据目录" | "无效的数据目录" => {
                return "无法访问 Codex 数据目录".into();
            }
            "数据档案必须放在 Codex 目录之外" | "数据库路径不安全" => {
                return "统计档案位置不可用".into();
            }
            "数据目录与档案不匹配，已拒绝混用" => {
                return "统计档案对应其他数据目录".into();
            }
            "数据库格式不兼容，请另选空目录" => return "统计档案版本不兼容".into(),
            "本档案已有写入任务，稍后再试" | "database is locked" => {
                return "统计档案正在使用中，请稍后重试".into();
            }
            "无法完成日志盘点，已保留原结果" => {
                return "无法读取会话目录，请检查访问权限".into();
            }
            "归档目录不可用，保留上次统计" => return "无法读取归档目录".into(),
            "读取时统计版本已更新" => return "统计已更新，请重新刷新".into(),
            "database or disk is full" => return "存储空间不足，无法更新统计".into(),
            "database disk image is malformed" => return "统计数据库损坏".into(),
            v if v.ends_with("读取失败，未发布部分统计") => {
                return "部分日志读取失败，请稍后重试".into();
            }
            _ => {}
        }
    }
    if let Some(io) = error.downcast_ref::<std::io::Error>() {
        match io.kind() {
            ErrorKind::PermissionDenied => return "无法访问统计文件，请检查权限".into(),
            ErrorKind::NotFound => return "统计所需文件未找到，请重试".into(),
            ErrorKind::StorageFull => return "存储空间不足，无法更新统计".into(),
            _ => {}
        }
    }
    if error.is::<serde_json::Error>() {
        return "统计索引格式异常，请尝试完整重算".into();
    }
    fallback.into()
}

#[cfg(test)]
mod tests {
    use super::*;
    use codex_meter::model::{Limit, key};
    use std::{fs, sync::mpsc};

    fn settled(worker: &Worker) -> Result<Arc<Data>> {
        wait_for(worker, |_| true)
    }

    fn wait_for(worker: &Worker, ready: impl Fn(&Data) -> bool) -> Result<Arc<Data>> {
        let start = Instant::now();
        while start.elapsed() < Duration::from_secs(10) {
            if let Some(view) = worker.latest()
                && !view.busy
                && ready(&view)
            {
                return Ok(view);
            }
            thread::sleep(Duration::from_millis(1));
        }
        anyhow::bail!("后台统计未完成")
    }

    fn fixture() -> Result<(tempfile::TempDir, PathBuf, PathBuf)> {
        let dir = tempfile::tempdir()?;
        let home = dir.path().join("synthetic");
        fs::create_dir_all(home.join("sessions"))?;
        let db = dir.path().join("usage.sqlite");
        Ok((dir, home, db))
    }

    fn add_request(home: &Path, id: usize) -> Result<()> {
        let row = serde_json::json!({
            "type": "token_usage_record",
            "timestamp": chrono::Utc::now().to_rfc3339(),
            "payload": {
                "model": "gpt-6.3-astra",
                "response_id": format!("sample-{id}"),
                "usage": {"input_tokens": 30, "output_tokens": 4}
            }
        });
        fs::write(
            home.join(format!("sessions/{id}.jsonl")),
            format!("{row}\n"),
        )?;
        Ok(())
    }

    pub(super) fn online(account: &str) -> Arc<Live> {
        let ts = now_ms();
        let owner = key(account);
        Arc::new(Live {
            ts,
            limits: vec![Limit {
                account: owner.clone(),
                ts,
                plan: "pro".into(),
                minutes: 10080,
                reset: ts / 1000 + 85_000,
                used: 60.0,
            }],
            owner,
            restricted: false,
            partial: false,
            identified: true,
        })
    }

    #[test]
    fn manual_quota_updates_and_failures_only_use_committed_data() -> Result<()> {
        let (_dir, home, db) = fixture()?;
        let mut worker = Worker::start(home.clone(), db, 0, 0)?;
        let first = settled(&worker)?;
        add_request(&home, 1)?;
        worker.quota(1, None);
        let failed = settled(&worker)?;
        assert_eq!(failed.generation, 1);
        assert_eq!(failed.snapshot.as_ref().unwrap().totals.calls, 0);
        worker.quota(2, Some(online("one")));
        let checked = wait_for(&worker, |v| v.generation == 2)?;
        assert_eq!(checked.projections.len(), 1);
        let before = first.snapshot.as_ref().unwrap();
        let after = checked.snapshot.as_ref().unwrap();
        assert_eq!(after.totals.calls, 0);
        assert_eq!(after.revision, before.revision);
        assert_eq!(after.started_ms, before.started_ms);
        assert!(Arc::ptr_eq(&first.days, &checked.days));
        let mut partial = online("one");
        Arc::make_mut(&mut partial).partial = true;
        worker.quota(3, Some(partial));
        let paused = settled(&worker)?;
        assert!(paused.projections.is_empty() && paused.generation == 3);
        worker.refresh(false);
        let manual = settled(&worker)?;
        assert_eq!(manual.snapshot.as_ref().unwrap().totals.calls, 1);
        worker.stop();
        Ok(())
    }

    #[test]
    fn delayed_reader_cannot_block_scans_or_overwrite_new_results() -> Result<()> {
        let (_dir, home, db) = fixture()?;
        let (started, observed) = mpsc::channel();
        let (release, wait) = mpsc::channel();
        let mut first = true;
        let mut worker = Worker::spawn(home.clone(), db, 0, 0, move |db, task| {
            let views = prediction::read(db, task)?;
            started.send(views[0].official.account.clone())?;
            if first {
                first = false;
                // Deliberately ignore cancellation to deliver a genuine late
                // success. The newer revision must still win.
                thread::sleep(Duration::from_secs(2));
            } else {
                wait.recv_timeout(Duration::from_secs(5))?;
            }
            Ok(views)
        })?;
        let initial = settled(&worker)?;
        let old = online("old");
        worker.quota(1, Some(Arc::clone(&old)));
        assert_eq!(observed.recv_timeout(Duration::from_secs(5))?, old.owner);
        let start = Instant::now();
        for calls in 1..=2 {
            add_request(&home, calls)?;
            worker.refresh(false);
            let local = wait_for(&worker, |v| {
                v.snapshot.as_ref().unwrap().totals.calls == calls as i64
            })?;
            assert!(local.projections.is_empty());
            assert_eq!(
                local.snapshot.as_ref().unwrap().revision,
                initial.snapshot.as_ref().unwrap().revision + calls as u64
            );
            println!(
                "WORKER blocked_reader_ms=2000 calls={calls} elapsed_us={}",
                start.elapsed().as_micros()
            );
        }
        assert!(start.elapsed() < Duration::from_secs(1));
        let new = online("new");
        worker.quota(2, Some(Arc::clone(&new)));
        worker.quota(1, Some(old));
        assert_eq!(observed.recv_timeout(Duration::from_secs(5))?, new.owner);
        // The delayed reader has returned, the current one is still held.
        assert!(worker.latest().is_none_or(|v| v.projections.is_empty()));
        release.send(())?;
        let projected = wait_for(&worker, |v| v.generation == 2)?;
        assert_eq!(projected.projections[0].official, new.limits[0]);
        assert_eq!(projected.snapshot.as_ref().unwrap().totals.calls, 2);
        worker.refresh(false);
        let same = settled(&worker)?;
        assert_eq!(
            same.projections[0].calculated,
            projected.projections[0].calculated
        );
        assert!(Arc::ptr_eq(&same.days, &projected.days));
        assert!(Arc::ptr_eq(&same.months, &projected.months));
        assert!(Arc::ptr_eq(&same.periods, &projected.periods));
        assert!(Arc::ptr_eq(&same.accounts, &projected.accounts));
        worker.stop();
        Ok(())
    }

    #[test]
    fn reader_failure_retries_without_scanning() -> Result<()> {
        let (_dir, home, db) = fixture()?;
        let mut fail = true;
        let mut worker = Worker::spawn(home.clone(), db, 0, 0, move |db, task| {
            if std::mem::take(&mut fail) {
                anyhow::bail!("synthetic read error");
            }
            prediction::read(db, task)
        })?;
        settled(&worker)?;
        add_request(&home, 1)?;
        worker.quota(1, Some(online("test")));
        let failed = wait_for(&worker, |v| v.prediction_error)?;
        assert!(failed.error.is_none() && failed.projections.is_empty());
        let retried = wait_for(&worker, |v| !v.projections.is_empty())?;
        assert!(!retried.prediction_error);
        assert_eq!(retried.snapshot.as_ref().unwrap().totals.calls, 0);
        worker.stop();
        Ok(())
    }

    #[test]
    fn shutdown_cancels_and_joins_the_reader() -> Result<()> {
        let (_dir, home, db) = fixture()?;
        let (started, observed) = mpsc::channel();
        let mut worker = Worker::spawn(home, db, 0, 0, move |_, task| {
            started.send(())?;
            let start = Instant::now();
            while !task.cancel.load(Ordering::Acquire) && start.elapsed() < Duration::from_secs(3) {
                thread::sleep(Duration::from_millis(5));
            }
            anyhow::bail!("cancelled");
        })?;
        settled(&worker)?;
        worker.quota(1, Some(online("test")));
        observed.recv_timeout(Duration::from_secs(5))?;
        let start = Instant::now();
        worker.stop();
        assert!(start.elapsed() < Duration::from_secs(1));
        assert!(worker.reader.is_none() && worker.thread.is_none());
        Ok(())
    }

    #[test]
    #[ignore = "builds 80,000 synthetic requests in 1,661 local logs"]
    fn weekly_worker_benchmark() -> Result<()> {
        use std::io::{BufWriter, Write};
        let (_dir, home, db) = fixture()?;
        let logs = home.join("sessions");
        let now = now_ms();
        let reset = now / 1000 + 85_000;
        let row = |id: usize, ts: i64| {
            let stamp = chrono::DateTime::from_timestamp_millis(ts)
                .unwrap()
                .to_rfc3339();
            format!(
                concat!(
                    r#"{{"timestamp":"{stamp}","type":"token_usage_record","payload":{{"response_id":"r{id}","model":"gpt-6.3-astra","usage":{{"input_tokens":10000,"output_tokens":100,"cached_input_tokens":9000}}}}}}"#,
                    "\n",
                    r#"{{"timestamp":"{stamp}","type":"event_msg","payload":{{"type":"token_count","rate_limits":{{"limit_id":"codex","plan_type":"pro","primary":{{"window_minutes":10080,"resets_at":{reset},"used_percent":{used}}}}}}}}}"#,
                    "\n"
                ),
                stamp = stamp,
                id = id,
                reset = reset,
                used = 20 + id / 2000
            )
        };
        for file in 0..1661 {
            let mut out = BufWriter::new(fs::File::create(logs.join(format!("s{file}.jsonl")))?);
            for i in (file..80_000).step_by(1661) {
                out.write_all(row(i, now - 8_000_000 + 100 * i as i64).as_bytes())?;
            }
            out.flush()?;
        }
        let indexed = Engine::open(&home, &db)?.refresh(false)?;
        assert_eq!(indexed.totals.calls, 80_000);
        let mut worker = Worker::start(home, db, 0, 0)?;
        settled(&worker)?;
        let append = |id| -> Result<()> {
            fs::OpenOptions::new()
                .append(true)
                .open(logs.join("s0.jsonl"))?
                .write_all(row(id, now_ms() - 4).as_bytes())?;
            Ok(())
        };
        append(80_000)?;
        let start = Instant::now();
        worker.refresh(false);
        let local = settled(&worker)?;
        assert_eq!(local.snapshot.as_ref().unwrap().totals.calls, 80_001);
        assert!(local.projections.is_empty());
        println!(
            "WORKER local-only files=1661 calls=80001 local_us={}",
            start.elapsed().as_micros()
        );
        let mut reading = online("review");
        Arc::make_mut(&mut reading).limits[0].reset = reset;
        let start = Instant::now();
        worker.quota(1, Some(reading));
        let ready = wait_for(&worker, |v| v.generation == 1)?;
        assert_eq!(ready.projections.len(), 1);
        assert_eq!(
            ready.snapshot.as_ref().unwrap().started_ms,
            local.snapshot.as_ref().unwrap().started_ms
        );
        println!(
            "WORKER quota-only files=1661 calls=80001 projected_us={}",
            start.elapsed().as_micros()
        );
        for id in 80_001..80_004 {
            append(id)?;
            let start = Instant::now();
            worker.refresh(false);
            let local = wait_for(&worker, |v| {
                v.snapshot
                    .as_ref()
                    .is_some_and(|s| s.totals.calls == (id + 1) as i64)
            })?;
            let local_us = start.elapsed().as_micros();
            let final_view = if local.generation == 1 {
                local
            } else {
                wait_for(&worker, |v| v.generation == 1)?
            };
            assert_eq!(final_view.projections.len(), 1);
            println!(
                "WORKER with-projection files=1661 calls={} local_us={local_us} projected_us={}",
                id + 1,
                start.elapsed().as_micros()
            );
            if id == 80_001 {
                let start = Instant::now();
                worker.refresh(false);
                let idle = settled(&worker)?;
                assert!(Arc::ptr_eq(&idle.days, &final_view.days));
                assert_eq!(
                    idle.projections[0].calculated,
                    final_view.projections[0].calculated
                );
                println!(
                    "WORKER unchanged files=1661 calls=80002 local_us={}",
                    start.elapsed().as_micros()
                );
            }
        }
        // Drive the exact automatic scan path without adding timer sleeps to
        // the benchmark. Keep one UI snapshot alive through all idle passes.
        let automatic = || {
            worker
                .shared
                .state
                .lock()
                .unwrap()
                .schedule
                .request(Job::Automatic);
            worker.shared.writer.notify_one();
        };
        append(80_004)?;
        let start = Instant::now();
        automatic();
        let local = settled(&worker)?;
        let local_us = start.elapsed().as_micros();
        assert_eq!(local.snapshot.as_ref().unwrap().totals.calls, 80_005);
        let ready = if local.generation == 1 {
            local
        } else {
            wait_for(&worker, |v| v.generation == 1)?
        };
        assert_eq!(ready.projections.len(), 1);
        println!(
            "WORKER auto-append files=1661 calls=80005 local_us={local_us} projected_us={}",
            start.elapsed().as_micros()
        );
        let start = Instant::now();
        for _ in 0..100 {
            automatic();
            let idle = settled(&worker)?;
            assert!(Arc::ptr_eq(&idle.days, &ready.days));
            assert!(Arc::ptr_eq(&idle.months, &ready.months));
            assert!(Arc::ptr_eq(&idle.periods, &ready.periods));
            assert!(Arc::ptr_eq(&idle.accounts, &ready.accounts));
            assert_eq!(
                idle.projections[0].calculated,
                ready.projections[0].calculated
            );
        }
        println!(
            "WORKER auto-idle files=1661 cycles=100 shared_groups=true average_us={}",
            start.elapsed().as_micros() / 100
        );
        worker.stop();
        Ok(())
    }

    #[test]
    fn requests_are_bounded_and_prioritized() {
        let mut queue = Schedule {
            interval: Duration::ZERO,
            pending: None,
            active: Some(Job::Automatic),
        };
        queue.request(Job::Manual);
        assert!(queue.pending == Some(Job::Manual));
        for _ in 0..100 {
            queue.request(Job::Full);
            queue.request(Job::Manual);
        }
        assert!(queue.pending == Some(Job::Full));
        queue.active = queue.pending.take();
        queue.request(Job::Full);
        queue.request(Job::Manual);
        assert!(queue.pending.is_none());
    }

    #[test]
    fn cache_is_complete_when_verification_fails_and_retry_replaces_it() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let home = dir.path().join("合成数据");
        let sessions = home.join("sessions");
        let db = dir.path().join("usage.sqlite");
        fs::create_dir_all(&sessions)?;
        let sample = concat!(
            r#"{"timestamp":"2026-12-24T00:00:00.005Z","type":"token_usage_record","payload":{"model":"gpt-6.3-astra","response_id":"synthetic","usage":{"input_tokens":91,"output_tokens":5,"cached_input_tokens":1}}}"#,
            "\n",
            r#"{"timestamp":"2026-12-24T00:00:00.010Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","account_id":"sample","plan_type":"pro","primary":{"window_minutes":10080,"used_percent":41,"resets_at":1798416000}}}}"#,
            "\n"
        );
        fs::write(sessions.join("one.jsonl"), sample)?;
        let saved = Engine::open(&home, &db)?.refresh(false)?;
        let broken = sessions.join("private-name.jsonl.zst");
        fs::write(&broken, b"bad archive")?;
        let mut worker = Worker::start(home.clone(), db.clone(), 0, 0)?;
        let old = settled(&worker)?;
        assert!(old.cached && old.error.is_some());
        assert!(!old.error.as_ref().unwrap().contains("private-name"));
        assert_eq!(old.snapshot.as_ref().unwrap().revision, saved.revision);
        assert_eq!(old.days[0].day, "2026-12-24");
        assert_eq!(old.months[0].day, "2026-12");
        assert_eq!(old.periods[0].totals.tokens, 96);
        assert_eq!(old.accounts[0].totals.calls, 1);
        assert!(worker.latest().is_none());

        fs::remove_file(broken)?;
        worker.refresh(false);
        let fresh = settled(&worker)?;
        assert!(!fresh.cached && fresh.error.is_none());
        assert_eq!(fresh.days, old.days);
        assert_eq!(fresh.snapshot.as_ref().unwrap().revision, saved.revision);
        assert!(Arc::ptr_eq(&fresh.days, &old.days));
        fs::write(
            sessions.join("second.jsonl"),
            sample.replace("synthetic", "second"),
        )?;
        worker.refresh(true);
        let full = settled(&worker)?;
        assert_eq!(full.snapshot.as_ref().unwrap().method, "full");
        assert_eq!(full.months[0].totals.calls, 2);
        assert_eq!(old.months[0].totals.calls, 1);
        worker.stop();
        worker.stop();
        assert_eq!(Engine::open(&home, &db)?.check()?.totals.calls, 2);
        Ok(())
    }

    #[test]
    fn retries_an_open_failure_and_resumes_the_timer() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let home = dir.path().join("missing");
        let db = dir.path().join("usage.sqlite");
        let mut worker = Worker::start(home.clone(), db, 0, 0)?;
        let first = settled(&worker)?;
        assert!(first.snapshot.is_none() && first.error.is_some());
        fs::create_dir_all(home.join("sessions"))?;
        worker.refresh(false);
        let next = settled(&worker)?;
        assert_eq!(next.snapshot.as_ref().unwrap().revision, 1);
        worker.interval(1);
        let timed = settled(&worker)?;
        worker.interval(0);
        assert_eq!(timed.snapshot.as_ref().unwrap().revision, 1);
        assert!(Arc::ptr_eq(&next.days, &timed.days));
        assert!(
            timed.snapshot.as_ref().unwrap().started_ms
                > next.snapshot.as_ref().unwrap().started_ms
        );
        worker.stop();
        Ok(())
    }
}

//! One on-demand reader. The UI owns the retry delay and the lifetime of
//! the page. No timer, database connection or scan runs while it is idle.
use anyhow::Context;
use codex_meter::sessions::{self, Report};
use std::{
    path::PathBuf,
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    thread::{self, JoinHandle},
};
use windows::Win32::{
    Foundation::{HWND, LPARAM, WPARAM},
    UI::WindowsAndMessaging::PostMessageW,
};

pub struct Update {
    pub revision: u64,
    pub profile: String,
    pub result: Result<Arc<Report>, String>,
}

struct Request {
    profile: String,
    revision: u64,
    cancel: AtomicBool,
}

#[derive(Default)]
struct State {
    // Keep the key even after delivery so unchanged snapshots cost no reads.
    current: Option<Arc<Request>>,
    pending: bool,
    update: Option<Update>,
    posted: bool,
    stopping: bool,
}

impl State {
    fn revoke(&mut self) {
        if let Some(old) = self.current.take() {
            old.cancel.store(true, Ordering::Release);
        }
        self.pending = false;
        self.update = None;
    }
}

#[derive(Default)]
struct Shared {
    state: Mutex<State>,
    wake: Condvar,
}

impl Shared {
    fn run(&self, hwnd: isize, mut read: impl FnMut(&Request) -> anyhow::Result<Report>) {
        loop {
            let request = {
                let mut state = self
                    .wake
                    .wait_while(self.state.lock().unwrap(), |s| !s.pending && !s.stopping)
                    .unwrap();
                if state.stopping {
                    return;
                }
                state.pending = false;
                Arc::clone(state.current.as_ref().unwrap())
            };
            let result = read(&request)
                .map(Arc::new)
                .map_err(|_| "暂时无法读取会话统计，请稍后重试".to_owned());
            let mut state = self.state.lock().unwrap();
            // Revoke and delivery share this lock. Even an A -> B -> A switch
            // permanently invalidates the original A, including late success.
            if request.cancel.load(Ordering::Acquire) {
                continue;
            }
            state.update = Some(Update {
                revision: request.revision,
                profile: request.profile.clone(),
                result,
            });
            if !state.posted && hwnd != 0 {
                // SAFETY: asynchronous wakeup only. No pointers or report data
                // are sent to the window.
                state.posted = unsafe {
                    PostMessageW(
                        Some(HWND(hwnd as *mut _)),
                        crate::window::WORK,
                        WPARAM(0),
                        LPARAM(0),
                    )
                }
                .is_ok();
            }
        }
    }
}

pub struct SessionWorker {
    shared: Arc<Shared>,
    thread: Option<JoinHandle<()>>,
}

impl SessionWorker {
    pub fn start(home: PathBuf, db: PathBuf, hwnd: isize) -> anyhow::Result<Self> {
        Self::spawn(hwnd, move |r| {
            sessions::read(&home, &db, &r.profile, r.revision, &r.cancel)
        })
    }

    fn spawn(
        hwnd: isize,
        read: impl FnMut(&Request) -> anyhow::Result<Report> + Send + 'static,
    ) -> anyhow::Result<Self> {
        let shared = Arc::new(Shared::default());
        let worker = Arc::clone(&shared);
        let thread = thread::Builder::new()
            .name("usage-sessions".into())
            .spawn(move || worker.run(hwnd, read))
            .context("无法启动会话统计线程")?;
        Ok(Self {
            shared,
            thread: Some(thread),
        })
    }

    pub fn request(&self, profile: &str, revision: u64) {
        let mut state = self.shared.state.lock().unwrap();
        if state.stopping
            || state
                .current
                .as_ref()
                .is_some_and(|r| r.revision == revision && r.profile == profile)
        {
            return;
        }
        state.revoke();
        state.current = Some(Arc::new(Request {
            profile: profile.to_owned(),
            revision,
            cancel: AtomicBool::new(false),
        }));
        state.pending = true;
        self.shared.wake.notify_one();
    }

    pub fn clear(&self) {
        let mut state = self.shared.state.lock().unwrap();
        state.revoke();
        // A wakeup may have been ignored while the page was hidden.
        state.posted = false;
    }

    pub fn latest(&self) -> Option<Update> {
        let mut state = self.shared.state.lock().unwrap();
        state.posted = false;
        let update = state.update.take()?;
        if update.result.is_err() {
            // Allow a retry only after the UI has consumed this failure.
            state.current = None;
        }
        Some(update)
    }

    pub fn stop(&mut self) {
        if let Some(thread) = self.thread.take() {
            {
                let mut state = self.shared.state.lock().unwrap();
                state.stopping = true;
                state.revoke();
                self.shared.wake.notify_one();
            }
            let _ = thread.join();
        }
    }
}

impl Drop for SessionWorker {
    fn drop(&mut self) {
        self.stop();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        sync::mpsc,
        time::{Duration, Instant},
    };

    const WAIT: Duration = Duration::from_secs(5);

    fn receive(worker: &SessionWorker) -> Update {
        let start = Instant::now();
        loop {
            if let Some(update) = worker.latest() {
                return update;
            }
            assert!(start.elapsed() < WAIT, "no session update");
            thread::sleep(Duration::from_millis(1));
        }
    }

    #[test]
    fn only_the_last_request_survives_switches_and_reentry() -> anyhow::Result<()> {
        let (started, seen) = mpsc::channel();
        let (release, gate) = mpsc::channel();
        let worker = SessionWorker::spawn(0, move |r| {
            started.send((r.profile.clone(), r.revision))?;
            gate.recv_timeout(WAIT)?;
            // Ignore cancellation to force a late success.
            Ok(Report::default())
        })?;
        worker.request("a", 1);
        assert_eq!(seen.recv_timeout(WAIT)?, ("a".into(), 1));
        for revision in 2..=100 {
            worker.request("a", revision);
        }
        worker.request("b", 100);
        release.send(())?;
        assert_eq!(seen.recv_timeout(WAIT)?, ("b".into(), 100));
        assert!(worker.latest().is_none());

        worker.request("c", 101);
        worker.clear();
        worker.request("b", 100);
        release.send(())?;
        assert_eq!(seen.recv_timeout(WAIT)?, ("b".into(), 100));
        assert!(worker.latest().is_none());
        release.send(())?;
        let update = receive(&worker);
        assert_eq!((update.profile.as_str(), update.revision), ("b", 100));
        assert!(update.result.is_ok());
        assert!(worker.latest().is_none());
        Ok(())
    }

    #[test]
    fn deduplicates_reads_but_allows_retry_after_sanitized_failure() -> anyhow::Result<()> {
        let (started, seen) = mpsc::channel();
        let mut first = true;
        let worker = SessionWorker::spawn(0, move |_| {
            started.send(())?;
            if std::mem::take(&mut first) {
                anyhow::bail!(r"synthetic C:\private\fixture");
            }
            Ok(Report::default())
        })?;
        assert!(seen.recv_timeout(Duration::from_millis(50)).is_err());
        for _ in 0..100 {
            worker.request("test", 1);
        }
        seen.recv_timeout(WAIT)?;
        assert!(
            receive(&worker)
                .result
                .is_err_and(|e| !e.contains("private"))
        );
        worker.request("test", 1);
        seen.recv_timeout(WAIT)?;
        assert!(receive(&worker).result.is_ok());
        worker.request("test", 1);
        assert!(seen.recv_timeout(Duration::from_millis(50)).is_err());
        assert!(worker.latest().is_none());
        Ok(())
    }

    #[test]
    fn clear_and_shutdown_cancel_active_reads_and_discard_pending_work() -> anyhow::Result<()> {
        let (events, seen) = mpsc::channel();
        let mut worker = SessionWorker::spawn(0, move |r| {
            events.send((r.revision, false))?;
            let start = Instant::now();
            while !r.cancel.load(Ordering::Acquire) {
                anyhow::ensure!(start.elapsed() < WAIT, "no cancellation");
                thread::sleep(Duration::from_millis(1));
            }
            events.send((r.revision, true))?;
            Ok(Report::default())
        })?;
        worker.request("a", 1);
        assert_eq!(seen.recv_timeout(WAIT)?, (1, false));
        worker.clear();
        assert_eq!(seen.recv_timeout(WAIT)?, (1, true));
        worker.request("a", 2);
        assert_eq!(seen.recv_timeout(WAIT)?, (2, false));
        worker.stop();
        worker.stop();
        assert_eq!(seen.try_recv()?, (2, true));
        assert!(worker.latest().is_none());
        Ok(())
    }
}

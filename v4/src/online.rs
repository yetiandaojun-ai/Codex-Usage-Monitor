//! One cancellable quota request at a time. The UI reads a single, replaceable
//! snapshot. No lookup, process I/O or parsing takes place under its lock.
use crate::{quota::Live, transport::Fault};
use anyhow::Context;
use std::{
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

const TIMEOUT: Duration = Duration::from_secs(12);
const INTERVAL: Duration = Duration::from_secs(180);
const MANUAL_GAP: Duration = Duration::from_secs(3);
const INVALIDATE_GAP: Duration = Duration::from_secs(30);

#[derive(Clone, Default)]
pub struct State {
    pub enabled: bool,
    pub busy: bool,
    pub live: Option<Arc<Live>>,
    pub fault: Option<Fault>,
    pub epoch: u64,
}

fn query(home: &Path, cancel: &AtomicBool) -> Result<Live, Fault> {
    if cancel.load(Ordering::Acquire) {
        return Err(Fault::Cancelled);
    }
    let exe = crate::trusted::official_cli().map_err(|_| Fault::Missing)?;
    if cancel.load(Ordering::Acquire) {
        return Err(Fault::Cancelled);
    }
    let value = crate::transport::query(&exe, home, cancel, TIMEOUT)?;
    crate::quota::parse(&value, chrono::Utc::now().timestamp_millis())
}

fn next_check(live: &Live) -> Duration {
    // Resets are Unix seconds. Wait one extra second across the boundary.
    live.limits
        .iter()
        .filter_map(|limit| limit.reset.checked_mul(1000)?.checked_sub(live.ts))
        .filter(|&ms| ms > 0)
        .map(|ms| Duration::from_millis(ms as u64) + Duration::from_secs(1))
        .fold(INTERVAL, Duration::min)
}

struct Schedule {
    state: State,
    visible: bool,
    due: Instant,
    // Only a queued explicit request may bypass visibility and the timer.
    // State::busy is reserved for a request actually in flight.
    manual_pending: bool,
    manual_after: Instant,
    invalidate_after: Instant,
    failures: u8,
    cancel: Arc<AtomicBool>,
    stopping: bool,
    dirty: bool,
    posted: bool,
}

impl Schedule {
    fn new(enabled: bool, now: Instant) -> Self {
        Self {
            visible: true,
            state: State {
                enabled,
                ..State::default()
            },
            due: now,
            manual_pending: false,
            manual_after: now,
            invalidate_after: now,
            failures: 0,
            cancel: Arc::default(),
            stopping: false,
            dirty: false,
            posted: false,
        }
    }

    // Never reset an old flag to false. A request still unwinding after a
    // disable/enable pair must see its original cancellation permanently.
    fn revoke(&mut self, enabled: bool, due: Instant) {
        self.cancel.store(true, Ordering::Release);
        self.cancel = Arc::default();
        self.state = State {
            enabled,
            epoch: self.state.epoch.wrapping_add(1),
            ..State::default()
        };
        self.due = due;
    }

    fn enable(&mut self, enabled: bool, now: Instant) -> bool {
        if self.state.enabled == enabled {
            return false;
        }
        self.revoke(enabled, now);
        self.manual_pending = false;
        self.failures = 0;
        self.manual_after = now;
        self.invalidate_after = now;
        true
    }

    fn invalidate(&mut self, now: Instant) -> bool {
        if !self.state.enabled || (self.state.live.is_none() && now < self.invalidate_after) {
            return false;
        }
        // A repeated mismatch still withdraws a newly visible balance at
        // once. Coalesce the checks, even if the same log keeps arriving.
        self.revoke(true, now.max(self.invalidate_after));
        self.invalidate_after = self.due + INVALIDATE_GAP;
        true
    }

    fn refresh(&mut self, now: Instant) -> bool {
        if !self.state.enabled || self.state.busy || self.manual_pending || now < self.manual_after
        {
            return false;
        }
        self.manual_after = now + MANUAL_GAP;
        self.manual_pending = true;
        true
    }

    fn delay(&self, now: Instant) -> Option<Duration> {
        if !self.state.enabled {
            None
        } else if self.manual_pending {
            Some(Duration::ZERO)
        } else {
            self.visible
                .then(|| self.due.saturating_duration_since(now))
        }
    }

    fn begin(&mut self) {
        self.manual_pending = false;
        self.state.busy = true;
        self.state.fault = None;
    }

    fn finish(&mut self, result: Result<Live, Fault>, now: Instant) {
        self.state.busy = false;
        self.state.epoch = self.state.epoch.wrapping_add(1);
        match result {
            Ok(live) => {
                self.failures = 0;
                self.due = now + next_check(&live);
                self.state.live = Some(Arc::new(live));
                self.state.fault = None;
            }
            Err(fault) => {
                let seconds = (30_u64 << self.failures.min(5)).min(900);
                self.failures = self.failures.saturating_add(1);
                self.due = now + Duration::from_secs(seconds);
                self.state.live = None;
                self.state.fault = Some(fault);
            }
        }
    }
}

struct Shared {
    hwnd: isize,
    schedule: Mutex<Schedule>,
    wake: Condvar,
}

impl Shared {
    fn publish(&self, schedule: &mut Schedule) {
        schedule.dirty = true;
        if !schedule.posted && self.hwnd != 0 {
            // SAFETY: asynchronous wakeup only, without pointers or data.
            schedule.posted = unsafe {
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

    fn run(&self, mut fetch: impl FnMut(&AtomicBool) -> Result<Live, Fault>) {
        let mut schedule = self.schedule.lock().unwrap();
        while !schedule.stopping {
            let Some(delay) = schedule.delay(Instant::now()) else {
                schedule = self.wake.wait(schedule).unwrap();
                continue;
            };
            if !delay.is_zero() {
                schedule = self.wake.wait_timeout(schedule, delay).unwrap().0;
                continue;
            }
            // Claim the request under the same lock as hide and refresh.
            schedule.begin();
            self.publish(&mut schedule);
            let cancel = Arc::clone(&schedule.cancel);
            drop(schedule);
            let result = fetch(&cancel);
            schedule = self.schedule.lock().unwrap();
            // Commit and revoke are serialized under this same lock. A late
            // success can neither overwrite the mailbox nor reset the timer.
            if !cancel.load(Ordering::Acquire) {
                schedule.finish(result, Instant::now());
                self.publish(&mut schedule);
            }
        }
    }
}

pub struct Online {
    shared: Arc<Shared>,
    thread: Option<JoinHandle<()>>,
}

impl Online {
    pub fn start(home: PathBuf, hwnd: isize, enabled: bool) -> anyhow::Result<Self> {
        Self::spawn(hwnd, enabled, move |cancel| query(&home, cancel))
    }

    fn spawn(
        hwnd: isize,
        enabled: bool,
        fetch: impl FnMut(&AtomicBool) -> Result<Live, Fault> + Send + 'static,
    ) -> anyhow::Result<Self> {
        let shared = Arc::new(Shared {
            hwnd,
            schedule: Mutex::new(Schedule::new(enabled, Instant::now())),
            wake: Condvar::new(),
        });
        let worker = Arc::clone(&shared);
        let thread = thread::Builder::new()
            .name("usage-quota".into())
            .spawn(move || worker.run(fetch))
            .context("无法启动在线额度查询线程")?;
        Ok(Self {
            shared,
            thread: Some(thread),
        })
    }

    fn change(&self, action: impl FnOnce(&mut Schedule, Instant) -> bool) {
        let mut schedule = self.shared.schedule.lock().unwrap();
        if !schedule.stopping && action(&mut schedule, Instant::now()) {
            self.shared.publish(&mut schedule);
            self.shared.wake.notify_one();
        }
    }

    pub fn enable(&self, enabled: bool) {
        self.change(|schedule, now| schedule.enable(enabled, now));
    }
    /// Do not spawn periodic CLI processes while only the tray icon is present.
    /// Explicit tray-menu requests still run. A due balance is withdrawn on restore.
    pub fn visible(&self, visible: bool) {
        self.change(|s, now| {
            if s.visible == visible {
                return false;
            }
            s.visible = visible;
            if visible && s.state.enabled && !s.state.busy && s.due <= now && s.state.live.is_some()
            {
                s.revoke(true, now);
            }
            true
        });
    }

    pub fn refresh(&self) {
        self.change(Schedule::refresh);
    }

    pub fn invalidate(&self) {
        self.change(Schedule::invalidate);
    }

    pub fn latest(&self) -> Option<State> {
        let mut schedule = self.shared.schedule.lock().unwrap();
        schedule.posted = false;
        std::mem::take(&mut schedule.dirty).then(|| schedule.state.clone())
    }

    pub fn stop(&mut self) {
        if let Some(thread) = self.thread.take() {
            {
                let mut schedule = self.shared.schedule.lock().unwrap();
                schedule.stopping = true;
                schedule.cancel.store(true, Ordering::Release);
                schedule.state = State::default();
                schedule.dirty = false;
                self.shared.wake.notify_one();
            }
            let _ = thread.join();
        }
    }
}

impl Drop for Online {
    fn drop(&mut self) {
        self.stop();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc;

    const WAIT: Duration = Duration::from_secs(5);
    #[test]
    fn hidden_suspends_due_timer_but_tray_refresh_still_runs() {
        let (tx, rx) = mpsc::channel();
        let mut online = Online::spawn(0, false, move |_| {
            let _ = tx.send(());
            Ok(sample())
        })
        .unwrap();
        online.visible(false);
        {
            let mut s = online.shared.schedule.lock().unwrap();
            s.state.enabled = true;
            s.state.busy = false;
            s.due = Instant::now();
            online.shared.wake.notify_one();
        }
        assert!(rx.recv_timeout(Duration::from_millis(100)).is_err());
        online.refresh();
        rx.recv_timeout(WAIT).unwrap();
        online.stop();
    }

    fn sample() -> Live {
        let reply = serde_json::json!({
            "accountHash": "0123456789abcdef0123456789abcdef",
            "planType": "plus",
            "rateLimits": {
                "limitId": "codex",
                "primary": {"usedPercent": 20, "windowDurationMins": 300, "resetsAt": 1800000400},
                "secondary": {"usedPercent": 45, "windowDurationMins": 10080, "resetsAt": 1800000010}
            }
        });
        crate::quota::parse(&reply, 1_800_000_000_500).unwrap()
    }

    #[test]
    fn schedule_from_completion_and_nearest_future_reset() {
        let start = Instant::now();
        let mut s = Schedule::new(true, start);
        assert_eq!(s.due, start);
        let finished = start + TIMEOUT;
        let mut live = sample();
        s.finish(Ok(live.clone()), finished);
        assert_eq!(s.due, finished + Duration::from_millis(10_500));
        live.ts += 10_000;
        s.finish(Ok(live), finished);
        assert_eq!(s.due, finished + Duration::from_secs(180));
    }

    #[test]
    fn failures_clear_the_previous_identity_and_back_off_until_success() {
        let now = Instant::now();
        let mut s = Schedule::new(true, now);
        for fault in [
            Fault::Missing,
            Fault::LoggedOut,
            Fault::AccountChanged,
            Fault::QuotaChanged,
            Fault::Offline,
            Fault::Timeout,
            Fault::Protocol,
        ] {
            s.finish(Ok(sample()), now);
            s.begin();
            assert!(s.state.busy && s.state.live.is_some());
            for seconds in [30, 60, 120, 240, 480, 900, 900] {
                let finished = s.due;
                s.finish(Err(fault), finished);
                assert!(!s.state.busy && s.state.live.is_none());
                assert_eq!(s.state.fault, Some(fault));
                assert_eq!(s.due - finished, Duration::from_secs(seconds));
            }
        }
    }

    #[test]
    fn repeated_refreshes_and_mismatches_do_not_queue_processes() {
        let now = Instant::now();
        let mut s = Schedule::new(true, now);
        s.finish(Ok(sample()), now);
        assert!(s.refresh(now));
        assert!(!s.refresh(now + MANUAL_GAP));
        s.begin();
        assert!(!s.refresh(now + MANUAL_GAP));
        s.finish(Ok(sample()), now);
        assert!(!s.refresh(now));
        let old = Arc::clone(&s.cancel);
        assert!(s.invalidate(now));
        assert!(old.load(Ordering::Acquire));
        assert!(s.state.live.is_none() && !s.state.busy);
        assert_eq!(s.due, now);
        for _ in 0..100 {
            assert!(!s.invalidate(now));
            assert!(!s.refresh(now));
        }
        s.finish(Ok(sample()), now);
        assert!(s.invalidate(now));
        assert!(s.state.live.is_none());
        assert_eq!(s.due, now + INVALIDATE_GAP);
        assert!(!s.invalidate(now));
    }

    #[test]
    fn delayed_recheck_pauses_in_tray_and_resumes_once() {
        let (tx, rx) = mpsc::channel();
        let mut online = Online::spawn(0, false, move |_| {
            tx.send(()).unwrap();
            Ok(sample())
        })
        .unwrap();
        {
            let mut s = online.shared.schedule.lock().unwrap();
            let now = Instant::now();
            s.state.enabled = true;
            s.finish(Ok(sample()), now);
            s.invalidate_after = now + Duration::from_millis(150);
            assert!(s.invalidate(now));
            assert_eq!(s.delay(now), Some(Duration::from_millis(150)));
            assert!(s.state.live.is_none() && !s.state.busy);
        }
        online.visible(false);
        assert!(rx.recv_timeout(Duration::from_millis(250)).is_err());
        online.visible(true);
        rx.recv_timeout(WAIT).unwrap();
        online.stop();
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn tray_refresh_overrides_delayed_recheck_once_and_disable_cancels_queue() {
        let now = Instant::now();
        let mut s = Schedule::new(true, now);
        s.finish(Ok(sample()), now);
        s.invalidate_after = now + INVALIDATE_GAP;
        assert!(s.invalidate(now));
        s.visible = false;
        assert_eq!(s.delay(now + INTERVAL), None);
        assert!(s.refresh(now));
        assert_eq!(s.delay(now), Some(Duration::ZERO));
        assert!(!s.refresh(now + MANUAL_GAP));
        s.begin();
        assert!(s.state.busy && !s.manual_pending);
        assert!(!s.refresh(now + MANUAL_GAP));
        s.finish(Err(Fault::QuotaChanged), now);
        assert_eq!(s.delay(now + INTERVAL), None);
        assert!(s.refresh(now + MANUAL_GAP));
        assert!(s.enable(false, now + MANUAL_GAP));
        assert!(s.enable(true, now + MANUAL_GAP));
        assert_eq!(s.delay(now + INTERVAL), None);
    }

    #[test]
    fn disable_then_enable_rejects_late_success_and_stop_joins() {
        // First mock call deliberately succeeds *after* revocation. The
        // second blocks until shutdown. Neither can leak a stale reading.
        let (entered, calls) = mpsc::channel();
        let (release, hold) = mpsc::channel();
        let (observed, cancelled) = mpsc::channel();
        let mut first = true;
        let mut online = Online::spawn(0, false, move |cancel| {
            entered.send(()).unwrap();
            if first {
                first = false;
                hold.recv_timeout(WAIT).unwrap();
            } else {
                let start = Instant::now();
                while !cancel.load(Ordering::Acquire) && start.elapsed() < WAIT {
                    thread::sleep(Duration::from_millis(1));
                }
            }
            observed.send(cancel.load(Ordering::Acquire)).unwrap();
            Ok(sample())
        })
        .unwrap();
        online.refresh();
        online.invalidate();
        assert!(online.latest().is_none());
        online.enable(true);
        calls.recv_timeout(WAIT).unwrap();
        let initial = online.latest().unwrap();
        assert!(initial.enabled && initial.busy);
        online.enable(false);
        let off = online.latest().unwrap();
        assert!(!off.enabled && !off.busy && off.live.is_none());
        assert_eq!(off.epoch, initial.epoch + 1);
        online.enable(true);
        release.send(()).unwrap();
        calls.recv_timeout(WAIT).unwrap();
        assert!(cancelled.recv_timeout(WAIT).unwrap());
        let next = online.latest().unwrap();
        assert!(next.busy && next.live.is_none() && next.fault.is_none());
        assert_eq!(next.epoch, off.epoch + 1);
        assert!(online.latest().is_none());
        online.stop();
        assert!(cancelled.try_recv().unwrap());
        assert!(online.latest().is_none());
        online.stop();
    }
}

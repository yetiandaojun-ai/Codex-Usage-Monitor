//! Only the writer persists online readings. The reader has one replaceable
//! slot, and each task has its own permanent cancellation flag.
use super::*;
use codex_meter::{model::Limit, projection::Reader};

const FRESH_MS: i64 = 30_000;
const RETRY: Duration = Duration::from_secs(5);

pub(super) fn now_ms() -> i64 {
    chrono::Utc::now().timestamp_millis()
}

pub(super) struct Task {
    epoch: u64,
    profile: String,
    revision: u64,
    limits: Vec<Limit>,
    constraints: Vec<Limit>,
    at: i64,
    pub(super) cancel: Arc<AtomicBool>,
}

#[derive(Default)]
pub(super) struct Queue {
    epoch: u64,
    live: Option<Arc<Live>>,
    pub(super) due: Option<Instant>,
    active: Option<Arc<AtomicBool>>,
    pending: Option<Task>,
}

fn current(live: &Live, now: i64) -> impl Iterator<Item = &Limit> {
    live.limits.iter().filter(move |w| w.reset * 1000 > now)
}

impl Queue {
    pub(super) fn cancel(&mut self) {
        if let Some(cancel) = self.active.take() {
            cancel.store(true, Ordering::Release);
        }
        self.pending = None;
        self.due = None;
    }

    pub(super) fn update(
        &mut self,
        data: &mut Arc<Data>,
        epoch: u64,
        live: Option<Arc<Live>>,
    ) -> bool {
        // Online uses a wrapping counter. Duplicate or delayed notifications
        // cannot resurrect a revoked account.
        if epoch.wrapping_sub(self.epoch) as i64 <= 0 {
            return false;
        }
        self.epoch = epoch;
        self.live = live;
        self.plan(Arc::make_mut(data), true, now_ms());
        true
    }

    fn eligible(&self, data: &Data, now: i64) -> Option<&Live> {
        let snapshot = data.snapshot.as_ref()?;
        // The core resolves meter ambiguity per window. A disputed short
        // window alone must not invalidate an independent weekly forecast.
        self.live.as_deref().filter(|l| {
            !data.cached
                && data.error.is_none()
                && !snapshot.clock_regressed
                && snapshot.committed_ms <= now
                && !l.partial
                && !l.restricted
                && l.identified
                && l.valid(now)
                && !l.changed(data)
                && l.limits
                    .iter()
                    .all(|q| q.account == l.owner && q.ts == l.ts)
        })
    }

    pub(super) fn plan(&mut self, view: &mut Data, replaced: bool, now: i64) {
        let eligible = self.eligible(view, now).is_some();
        if replaced || !eligible {
            self.cancel();
            view.projections.clear();
            view.prediction_error = false;
            view.generation = self.epoch;
        }
        if !eligible || self.active.is_some() || self.due.is_some() {
            return;
        }
        // On an unchanged revision retain a valid forecast during its
        // time-based refresh. A new revision or quota never inherits it.
        let live = self.live.as_deref().unwrap();
        if !view.projections.is_empty()
            && view.generation == self.epoch
            && current(live, now).eq(view.projections.iter().map(|p| &p.official))
            && view.projections.iter().all(|p| p.calculated <= now)
        {
            if view
                .projections
                .iter()
                .all(|p| now - p.calculated < FRESH_MS)
            {
                return;
            }
        } else {
            view.projections.clear();
            view.generation = self.epoch.wrapping_sub(1);
        }
        self.due = Some(Instant::now());
    }

    pub(super) fn take(&mut self, data: &mut Arc<Data>, now: i64) -> Option<Task> {
        self.due = None;
        let Some(live) = self.eligible(data, now) else {
            self.plan(Arc::make_mut(data), true, now);
            return None;
        };
        let snapshot = data.snapshot.as_ref()?;
        let task = Task {
            epoch: self.epoch,
            revision: snapshot.revision,
            profile: snapshot.profile.clone(),
            limits: current(live, now).cloned().collect(),
            // Even a just-expired companion remains evidence against
            // attributing an incompatible anonymous weekly observation.
            constraints: live.limits.clone(),
            at: now,
            cancel: Arc::default(),
        };
        self.active = Some(Arc::clone(&task.cancel));
        Some(task)
    }

    fn matches(&self, task: &Task, data: &Data, now: i64) -> bool {
        task.epoch == self.epoch
            && (0..FRESH_MS).contains(&(now - task.at))
            && data
                .snapshot
                .as_ref()
                .is_some_and(|s| s.revision == task.revision && s.profile == task.profile)
            && self
                .eligible(data, now)
                .is_some_and(|l| current(l, now).eq(&task.limits))
    }
}

// Runs on the sole writer, after the committed report has been published.
pub(super) fn submit(
    shared: &Shared,
    engine: Option<&mut Engine>,
    recorded: &mut Option<u64>,
    task: Task,
) {
    if task.cancel.load(Ordering::Acquire) {
        return;
    }
    if *recorded != Some(task.epoch) {
        let result = engine
            .context("本机统计尚未就绪")
            .and_then(|e| e.record_quota(task.revision, &task.limits, task.at));
        if let Err(e) = result {
            finish(shared, &task, Err(e));
            return;
        }
        *recorded = Some(task.epoch);
    }
    let mut state = shared.state.lock().unwrap();
    if !task.cancel.load(Ordering::Acquire) {
        state.prediction.pending = Some(task);
        shared.reader.notify_one();
    }
}

pub(super) fn read(db: &Path, task: &Task) -> Result<Vec<Projection>> {
    let mut views = Reader::open(db, &task.profile)?.projections_cancellable(
        task.revision,
        &task.constraints,
        task.at,
        Arc::clone(&task.cancel),
    )?;
    views.retain(|v| v.official.reset * 1000 > task.at);
    Ok(views)
}

pub(super) fn run(
    shared: &Shared,
    db: &Path,
    mut read: impl FnMut(&Path, &Task) -> Result<Vec<Projection>>,
) {
    let mut state = shared.state.lock().unwrap();
    while !shared.stopping.load(Ordering::Acquire) {
        let Some(task) = state.prediction.pending.take() else {
            state = shared.reader.wait(state).unwrap();
            continue;
        };
        drop(state);
        let result = read(db, &task);
        finish(shared, &task, result);
        state = shared.state.lock().unwrap();
    }
}

fn finish(shared: &Shared, task: &Task, result: Result<Vec<Projection>>) {
    let mut state = shared.state.lock().unwrap();
    if task.cancel.load(Ordering::Acquire) {
        return;
    }
    let State {
        prediction, data, ..
    } = &mut *state;
    prediction.active = None;
    let now = now_ms();
    let view = Arc::make_mut(data);
    if !prediction.matches(task, view, now) {
        prediction.plan(view, true, now);
    } else {
        view.generation = task.epoch;
        match result {
            Ok(views)
                if views.iter().map(|p| &p.official).eq(&task.limits)
                    && views.iter().all(|p| p.calculated == task.at) =>
            {
                view.projections = views;
                view.prediction_error = false;
            }
            _ => {
                view.projections.clear();
                view.prediction_error = true;
                prediction.due = Some(Instant::now() + RETRY);
            }
        }
    }
    shared.publish(&mut state);
    if state.prediction.due.is_some() {
        shared.writer.notify_one();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reply_requires_the_same_revision_account_and_unexpired_windows() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let home = dir.path().join("synthetic");
        std::fs::create_dir_all(home.join("sessions"))?;
        let snapshot = Engine::open(&home, &dir.path().join("usage.sqlite"))?.refresh(false)?;
        let ts = snapshot.committed_ms;
        let mut data = Arc::new(Data {
            snapshot: Some(snapshot),
            ..Data::default()
        });
        let mut live = super::super::tests::online("test");
        let q = Arc::make_mut(&mut live);
        q.ts = ts;
        q.limits[0].ts = ts;
        q.limits.push(Limit {
            minutes: 300,
            reset: ts / 1000 + 10,
            ..q.limits[0].clone()
        });
        let mut queue = Queue {
            live: Some(live),
            epoch: 1,
            ..Queue::default()
        };
        let task = queue.take(&mut data, ts + 1).unwrap();
        assert!(queue.matches(&task, &data, ts + 2));
        assert!(!queue.matches(&task, &data, ts)); // clock rolled back
        assert!(!queue.matches(&task, &data, ts + 10_000)); // short reset
        queue.cancel();
        let task = queue.take(&mut data, ts + 10_000).unwrap();
        assert_eq!(task.limits.len(), 1);
        assert_eq!(task.constraints.len(), 2);
        assert_eq!(task.limits[0].minutes, 10080);
        assert!(queue.matches(&task, &data, task.at));
        assert!(!queue.matches(&task, &data, task.at + FRESH_MS));
        let mut changed = (*data).clone();
        changed.snapshot.as_mut().unwrap().revision += 1;
        assert!(!queue.matches(&task, &changed, task.at));
        Arc::make_mut(queue.live.as_mut().unwrap()).owner = "another".into();
        assert!(!queue.matches(&task, &data, task.at));
        Ok(())
    }
}

//! Transactional, per-window projections over committed, deduplicated evidence.
//! A matching anonymous reset is usable for a local *estimate*, never for
//! permanently attributing a request or including it in an account bill.
use crate::{
    Engine, Snapshot,
    model::Limit,
    predict::{Forecast, Sample, predict},
    store,
};
use anyhow::{Result, ensure};
use rusqlite::{Connection, TransactionBehavior, params};
use std::collections::BTreeMap;

#[derive(Debug, Clone)]
pub struct Projection {
    pub official: Limit,
    pub effective: Limit,
    pub forecast: Forecast,
    pub inferred: bool,
    pub calculated: i64,
}
impl Projection {
    fn paused(q: &Limit, now: i64, reason: &str) -> Self {
        Self {
            official: q.clone(),
            effective: q.clone(),
            calculated: now,
            inferred: false,
            forecast: Forecast {
                tokens_reason: reason.into(),
                pace_reason: reason.into(),
                ..Default::default()
            },
        }
    }
}
const MAX_ROWS: usize = 8192;
const DRIFT: i64 = 30;
use rusqlite::OpenFlags;
use std::path::Path;
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

fn validate(limits: &[Limit], now: i64) -> Result<()> {
    ensure!(!limits.is_empty() && limits.len() <= 2, "窗口数量不符");
    let first = &limits[0];
    for q in limits {
        ensure!(
            q.ts == first.ts
                && q.ts > 0
                && q.ts <= now
                && now - q.ts < 600_000
                && q.account == first.account
                && !q.account.is_empty()
                && q.plan == first.plan
                && !q.plan.is_empty()
                && (1..=527040).contains(&q.minutes)
                && (1_000_000_000..=20_000_000_000).contains(&q.reset)
                && (0.0..=100.0).contains(&q.used)
                && q.ts >= (q.reset - q.minutes * 60 - 30) * 1000
                && q.ts < q.reset * 1000,
            "无效在线证据"
        );
    }
    ensure!(
        limits.len() == 1 || limits[0].minutes != limits[1].minutes,
        "重复窗口"
    );
    Ok(())
}
fn check_snapshot(db: &Connection, revision: u64) -> Result<Snapshot> {
    let s: Snapshot = serde_json::from_str(
        &store::meta(db, "snapshot")?.ok_or_else(|| anyhow::anyhow!("本机扫描未提交"))?,
    )?;
    ensure!(
        s.revision == revision && store::meta(db, "replay")?.as_deref() != Some("1"),
        "统计版本已更新"
    );
    Ok(s)
}
impl Engine {
    /// Only the ledger's writer may register an online observation. A duplicate
    /// timestamp never overwrites its predecessor. Readers verify the exact row.
    pub fn record_quota(&mut self, revision: u64, limits: &[Limit], now: i64) -> Result<()> {
        validate(limits, now)?;
        let tx = self
            .db
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        if check_snapshot(&tx, revision)?.clock_regressed {
            return Ok(());
        }
        let mut changed = false;
        for q in limits {
            if q.reset * 1000 <= now {
                continue;
            }
            let newer:bool=tx.query_row("SELECT EXISTS(SELECT 1 FROM verified_quota WHERE account=? AND minutes=? AND ts>?)",params![q.account,q.minutes,q.ts],|r|r.get(0))?;
            if newer {
                continue;
            }
            changed |= tx.execute(
                "INSERT OR IGNORE INTO verified_quota VALUES(?,?,?,?,?,?)",
                params![q.account, q.plan, q.minutes, q.reset, q.ts, q.used],
            )? > 0;
        }
        if changed {
            tx.execute(
                "DELETE FROM verified_quota WHERE reset<?",
                [now / 1000 - 86400],
            )?;
        }
        tx.commit()?;
        Ok(())
    }
    /// Synchronous replay for offline verification. The GUI uses Reader below.
    pub fn projections(
        &mut self,
        revision: u64,
        limits: &[Limit],
        now: i64,
    ) -> Result<Vec<Projection>> {
        self.record_quota(revision, limits, now)?;
        calculate(&self.db, revision, limits, now, &AtomicBool::new(false))
    }
}

/// Dedicated WAL reader. No writer transaction is held during forecasting.
pub struct Reader {
    db: Connection,
}
impl Reader {
    pub fn open(path: &Path, profile: &str) -> Result<Self> {
        let db = Connection::open_with_flags(
            path,
            OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NO_MUTEX,
        )?;
        db.busy_timeout(std::time::Duration::from_millis(250))?;
        db.execute_batch("PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA cache_size=-1536; PRAGMA mmap_size=0;")?;
        ensure!(
            store::meta(&db, "profile")?.as_deref() == Some(profile),
            "数据目录与预测档案不匹配"
        );
        Ok(Self { db })
    }
    pub fn projections(
        &mut self,
        revision: u64,
        limits: &[Limit],
        now: i64,
    ) -> Result<Vec<Projection>> {
        calculate(&self.db, revision, limits, now, &AtomicBool::new(false))
    }
    pub fn projections_cancellable(
        &mut self,
        revision: u64,
        limits: &[Limit],
        now: i64,
        cancel: Arc<AtomicBool>,
    ) -> Result<Vec<Projection>> {
        calculate(&self.db, revision, limits, now, &cancel)
    }
}
fn calculate(
    db: &Connection,
    revision: u64,
    limits: &[Limit],
    now: i64,
    cancel: &AtomicBool,
) -> Result<Vec<Projection>> {
    validate(limits, now)?;
    ensure!(!cancel.load(Ordering::Acquire), "已取消");
    let tx = db.unchecked_transaction()?;
    let snap = check_snapshot(&tx, revision)?;
    let barrier = store::meta(&tx, "forecast_barrier")?
        .and_then(|s| s.parse::<i64>().ok())
        .unwrap_or(0);
    let mut output = Vec::with_capacity(limits.len());
    for q in limits {
        let reason = if snap.clock_regressed || q.ts <= barrier {
            Some("时钟回拨后等待新样本")
        } else if q.reset * 1000 <= now {
            Some("额度已过期，等待核对")
        } else {
            None
        };
        output.push(if let Some(reason) = reason {
            Projection::paused(q, now, reason)
        } else {
            project(&tx, q, limits, now, barrier, cancel)?
        });
    }
    tx.commit()?;
    Ok(output)
}

#[derive(Clone, Copy)]
struct Event {
    request: i64,
    stamp: i64,
    tokens: i64,
    used: f64,
    inferred: bool,
    contested: bool,
}
#[derive(Default)]
struct Observation {
    official: Option<f64>,
    local: Option<f64>,
    conflict: bool,
}
impl Observation {
    fn add(&mut self, value: f64) {
        self.conflict |= self.local.is_some_and(|other| other != value);
        self.local = Some(value);
    }
}
// A separate owner check cannot be starved by a large volume of anonymous
// mirrors. Seek to either side of the current owner, not through all its rows.
fn competing_owner(
    db: &Connection,
    q: &Limit,
    begin: i64,
    stop: i64,
    cancel: &AtomicBool,
) -> Result<bool> {
    for (table, idx, field, time) in [
        ("observations", "observed_owner", "account", "ts"),
        ("quota_evidence", "evidence_by_owner", "owner", "request_ts"),
    ] {
        let sql = format!(
            "SELECT EXISTS(SELECT 1 FROM {table} INDEXED BY {idx} WHERE plan=?1 AND minutes=?2 AND reset=?3 AND {field}<>'' AND {field}>'' AND {field}<?4 AND {time} BETWEEN ?5 AND ?6) OR EXISTS(SELECT 1 FROM {table} INDEXED BY {idx} WHERE plan=?1 AND minutes=?2 AND reset=?3 AND {field}<>'' AND {field}>?4 AND {time} BETWEEN ?5 AND ?6)"
        );
        let mut stmt = db.prepare_cached(&sql)?;
        for reset in q.reset - DRIFT..=q.reset + DRIFT {
            ensure!(!cancel.load(Ordering::Acquire), "已取消");
            if stmt.query_row(
                params![q.plan, q.minutes, reset, q.account, begin, stop],
                |r| r.get::<_, bool>(0),
            )? {
                return Ok(true);
            }
        }
    }
    Ok(false)
}

fn project(
    db: &Connection,
    q: &Limit,
    limits: &[Limit],
    now: i64,
    barrier: i64,
    cancel: &AtomicBool,
) -> Result<Projection> {
    let begin = ((q.reset - q.minutes * 60) * 1000).max(barrier.saturating_add(1));
    let stop = now.min(q.reset * 1000 - 1);
    let lo = q.reset - DRIFT;
    let hi = q.reset + DRIFT;
    let paused = |why: &str| Ok(Projection::paused(q, now, why));
    // Do not filter by the possibly rolled-back wall clock before this check.
    let newer: bool = db.query_row(
        "SELECT EXISTS(SELECT 1 FROM verified_quota WHERE account=? AND minutes=? AND ts>?)",
        params![q.account, q.minutes, q.ts],
        |r| r.get(0),
    )?;
    if newer {
        return paused("已有更新的在线读数");
    }
    let agreed:bool=db.query_row("SELECT EXISTS(SELECT 1 FROM verified_quota WHERE account=? AND minutes=? AND ts=? AND plan=? AND reset=? AND used=?)",params![q.account,q.minutes,q.ts,q.plan,q.reset,q.used],|r|r.get(0))?;
    if !agreed {
        return paused("同一时刻在线读数冲突");
    }
    if competing_owner(db, q, begin, stop, cancel)? {
        return paused("窗口内存在不同账号的记录");
    }
    // A disputed copy can be indexed just outside the tolerance band on
    // its lower end, while its other endpoint contradicts the selected window.
    let overlap: bool = db.query_row(
        "SELECT EXISTS(SELECT 1 FROM quota_evidence
        WHERE plan=? AND minutes=? AND contested=1 AND reset<>last_reset AND reset<?
          AND last_reset BETWEEN ? AND ? AND request_ts BETWEEN ? AND ?)",
        params![q.plan, q.minutes, lo, lo, hi, begin, stop],
        |r| r.get(0),
    )?;
    if overlap {
        return paused("同一请求存在不同重置时间");
    }
    let mut meters = BTreeMap::<i64, Observation>::new();
    let mut anchors=db.prepare_cached("SELECT ts,used,account FROM verified_quota WHERE minutes=? AND reset BETWEEN ? AND ? AND plan=? AND ts BETWEEN ? AND ? ORDER BY ts DESC")?;
    let mut rows = anchors.query(params![q.minutes, lo, hi, q.plan, begin, stop])?;
    while let Some(r) = rows.next()? {
        if r.get_ref(2)?.as_str()? != q.account {
            return paused("多个账号的周期重合");
        }
        if meters.len() < MAX_ROWS {
            meters.entry(r.get(0)?).or_default().official = Some(r.get(1)?);
        }
    }
    // Equality prefix + backwards index walk on each exact reset. No raw copies,
    // JSON comparisons, full-cycle sorts, or unbounded result materialization.
    let mut scan=db.prepare_cached("SELECT request_ts,stamp,tokens,used,owner='',last_reset,contested,peer_minutes,peer_reset,peer_last,peer_contested FROM quota_evidence
 WHERE plan=?1 AND minutes=?2 AND reset=?3 AND request_ts BETWEEN ?4 AND ?5
 ORDER BY request_ts DESC,rid DESC LIMIT ?6")?;
    let mut events = Vec::<Event>::with_capacity(256);
    let last_conflict: Option<i64> = db.query_row(
        "SELECT max(c.ts) FROM meter_conflicts AS c
        WHERE c.minutes=?1 AND c.ts BETWEEN ?2 AND ?3 AND c.min_reset<=?4 AND c.max_reset>=?5
        AND EXISTS (SELECT 1 FROM observations AS o INDEXED BY recent_readings
         WHERE o.ts=c.ts AND o.minutes=c.minutes AND o.plan=?6 AND o.reset BETWEEN ?5 AND ?4
         GROUP BY o.ts HAVING min(o.used)<>max(o.used) OR max(o.reset)-min(o.reset)>30)",
        params![q.minutes, begin, stop, hi, lo, q.plan],
        |r| r.get(0),
    )?;
    if last_conflict.is_some_and(|t| t >= q.ts) {
        return paused("同一时刻额度读数冲突");
    }
    let mut floor = last_conflict.map_or(begin, |ts| ts + 1);
    for reset in lo..=hi {
        if floor > stop {
            break;
        }
        let mut rows = scan.query(params![q.plan, q.minutes, reset, floor, stop, MAX_ROWS + 1])?;
        let previous = events.len();
        while let Some(r) = rows.next()? {
            if events.len().is_multiple_of(128) {
                ensure!(!cancel.load(Ordering::Acquire), "已取消");
            }
            let request: i64 = r.get(0)?;
            let stamp: i64 = r.get(1)?;
            let inferred: bool = r.get(4)?;
            let last: i64 = r.get(5)?;
            let mut contested = r.get::<_, bool>(6)?
                || last > hi
                || request < (last - q.minutes * 60) * 1000
                || request >= reset * 1000;
            if inferred {
                let peer: i64 = r.get(7)?;
                let peer_min: i64 = r.get(8)?;
                let peer_max: i64 = r.get(9)?;
                contested |= r.get::<_, bool>(10)?
                    || limits.iter().any(|other| {
                        other.minutes == peer
                            && (peer_min < other.reset - DRIFT || peer_max > other.reset + DRIFT)
                    });
            }
            if stamp < begin || stamp > stop {
                continue;
            }
            events.push(Event {
                request,
                stamp,
                tokens: r.get(2)?,
                used: r.get(3)?,
                inferred,
                contested,
            });
        }
        if events.len() > MAX_ROWS {
            if previous != 0 {
                events.sort_unstable_by_key(|e| std::cmp::Reverse(e.request));
            }
            // Never include part of a tied millisecond or a meter belonging to
            // a clipped request. Local request-to-meter delay is bounded by 180s.
            floor = floor.max(events[MAX_ROWS].request + 180001);
            events.retain(|e| e.request >= floor);
        }
    }
    if floor > q.ts {
        return paused("等待新的在线样本");
    }
    events.sort_unstable_by_key(|e| e.request);
    let mut inferred = false;
    for e in &events {
        if e.contested {
            if e.stamp >= q.ts {
                return paused("当前窗口证据不一致");
            }
            floor = floor.max(e.stamp + 1);
            continue;
        }
        inferred |= e.inferred;
        meters.entry(e.stamp).or_default().add(e.used);
    }
    // The time of a reading and the time of its request are separate axes.
    // Only requests completed by an anchor contribute to its cumulative total.
    let mut series = Vec::with_capacity(meters.len());
    let mut at = 0;
    let (mut calls, mut tokens) = (0i64, 0i64);
    let mut effective = q.clone();
    let mut peak = q.used;
    for (&ts, obs) in meters.range(floor..) {
        if at % 256 == 0 {
            ensure!(!cancel.load(Ordering::Acquire), "已取消");
        }
        while at < events.len() && events[at].request <= ts {
            let e = events[at];
            at += 1;
            if !e.contested && e.request >= floor {
                calls += 1;
                tokens = tokens
                    .checked_add(e.tokens)
                    .ok_or_else(|| anyhow::anyhow!("计数超限"))?;
            }
        }
        if obs.conflict {
            if ts >= q.ts {
                return paused("同一时刻额度读数冲突");
            }
            series.clear();
            continue;
        }
        let Some(used) = obs.official.or(obs.local) else {
            continue;
        };
        if ts > q.ts {
            if peak - used > 1.000000001 {
                return paused("额度回落，等待在线核对");
            }
            peak = peak.max(used);
            // Keep the raw (stamp, percent, cumulative counts) tuple intact.
            // Never transplant an older peak onto a later timestamp.
            if used >= effective.used {
                effective.ts = ts;
                effective.used = used;
            }
        }
        series.push(Sample {
            ts,
            used,
            calls,
            tokens,
        });
    }
    if series
        .last()
        .is_some_and(|s| s.ts > q.ts && s.used != effective.used)
    {
        return paused("最新读数回落，等待在线核对");
    }
    let forecast = predict(&series, effective.used, q.reset, now);
    Ok(Projection {
        official: q.clone(),
        effective,
        forecast,
        inferred,
        calculated: now,
    })
}

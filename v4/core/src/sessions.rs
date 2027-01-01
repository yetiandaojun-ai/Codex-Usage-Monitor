//! Session quota is an attribution of observed, rounded changes in a shared
//! window. It must never be written back as an account reading or a bill.
use crate::{
    report::Totals,
    session_names::{self, Meta},
    store,
};
use anyhow::{Context, Result, ensure};
use rusqlite::{Connection, OpenFlags};
use std::{
    collections::{BTreeMap, HashMap, HashSet},
    path::Path,
    sync::atomic::{AtomicBool, Ordering},
};

#[derive(Clone, Default, Debug)]
pub struct Share {
    pub points: f64,
    pub covered: i64,
    pub by_tokens: bool,
    pub anonymous: bool,
}
impl Share {
    fn merge(&mut self, other: &Self) {
        self.points += other.points;
        self.covered += other.covered;
        self.by_tokens |= other.by_tokens;
        self.anonymous |= other.anonymous;
    }
}
#[derive(Clone, Default, Debug, Eq, PartialEq, Ord, PartialOrd)]
pub struct Cycle {
    pub minutes: i64,
    pub reset: i64,
    pub plan: String,
    owner: String,
}

#[derive(Clone, Default, Debug)]
pub struct Row {
    pub id: u128,
    pub name: String,
    pub child: bool,
    pub children: usize,
    pub first: i64,
    pub last: i64,
    pub totals: Totals,
    pub cycles: BTreeMap<Cycle, Share>,
}
impl Row {
    pub fn share(&self, minutes: i64) -> Share {
        let mut value = Share::default();
        for (key, share) in &self.cycles {
            if key.minutes == minutes {
                value.merge(share);
            }
        }
        value
    }
    pub fn count(&self, minutes: i64) -> usize {
        self.cycles.keys().filter(|k| k.minutes == minutes).count()
    }
    fn add(&mut self, other: &Row) -> Result<()> {
        if self.totals.calls == 0 {
            self.first = other.first;
            self.last = other.last;
        }
        self.first = self.first.min(other.first);
        self.last = self.last.max(other.last);
        self.totals.add(&other.totals)?;
        if self.id != other.id {
            self.children += 1;
        }
        for (cycle, share) in &other.cycles {
            self.cycles.entry(cycle.clone()).or_default().merge(share);
        }
        Ok(())
    }
}
#[derive(Debug, Default)]
pub struct Report {
    pub grouped: Vec<Row>,
    pub separate: Vec<Row>,
    pub revision: u64,
    pub durations: Vec<i64>,
    ranks: HashMap<(bool, i64), Vec<usize>>,
}
impl Report {
    pub fn at(&self, grouped: bool, minutes: i64, ranked: bool, i: usize) -> Option<&Row> {
        let idx = if ranked {
            self.ranks
                .get(&(grouped, minutes))
                .and_then(|v| v.get(i))
                .copied()
                .unwrap_or(i)
        } else {
            i
        };
        self.rows(grouped).get(idx)
    }

    pub fn rows(&self, grouped: bool) -> &[Row] {
        if grouped {
            &self.grouped
        } else {
            &self.separate
        }
    }
}
fn numeric(s: &str) -> Result<u128> {
    if s.is_empty() {
        return Ok(0);
    }
    u128::from_str_radix(s, 16).context("会话摘要格式错误")
}
fn title(id: u128, labels: &HashMap<u128, Meta>) -> Row {
    let meta = labels.get(&id);
    let child = meta.is_some_and(|x| x.child || !x.parent.is_empty());
    let name = meta
        .filter(|m| !m.title.is_empty())
        .map(|m| m.title.clone())
        .unwrap_or_else(|| {
            if id == 0 {
                "未识别会话".to_owned()
            } else {
                format!(
                    "{} · {}",
                    if child { "子代理" } else { "会话" },
                    &format!("{id:032x}")[..8]
                )
            }
        });
    Row {
        id,
        name,
        child,
        ..Default::default()
    }
}
fn root_of(id: u128, labels: &HashMap<u128, Meta>) -> u128 {
    let mut cur = id;
    let mut seen = HashSet::new();
    while let Some(meta) = labels.get(&cur) {
        if meta.parent.is_empty() {
            break;
        }
        if !seen.insert(cur) || seen.len() > 64 {
            return id;
        }
        let Ok(next) = numeric(&meta.parent) else {
            return id;
        };
        if next == 0 {
            return id;
        }
        cur = next;
    }
    cur
}
#[derive(Clone, Copy)]
struct Charge {
    idx: usize,
    cost: Option<i64>,
    ts: i64,
    windows: [i64; 2],
}
#[derive(Clone, Copy)]
struct Event {
    idx: usize,
    req: i64,
    ts: i64,
    used: f64,
    cost: Option<i64>,
    tokens: i64,
    invalid: bool,
    anonymous: bool,
}
#[derive(Default)]
struct Meter {
    used: f64,
    bad: bool,
}

// Estimate only completed positive steps. Flat observations stay in the same
// interval. A correction, conflicting reading or long idle gap starts a new
// baseline. Earlier requests cannot cross it even if their meter arrived late.
fn distribute(
    out: &mut [Row],
    key: &Cycle,
    events: &mut [Event],
    gaps: &[i64],
    cancel: &AtomicBool,
) -> Result<()> {
    let mut meters = BTreeMap::new();
    for e in events.iter() {
        let meter = meters.entry(e.ts).or_insert(Meter {
            used: e.used,
            bad: false,
        });
        meter.bad |= e.invalid || e.used != meter.used;
    }
    events.sort_unstable_by_key(|r| r.req);
    let mut anchor: Option<(i64, f64)> = None;
    let (mut previous, mut peak, mut cursor) = (0, 0f64, 0usize);
    for (ts, m) in meters {
        ensure!(!cancel.load(Ordering::Relaxed), "已取消");
        if m.bad {
            anchor = None;
            continue;
        }
        let dropped = m.used < peak;
        if anchor.is_none() || ts - previous > 600_000 || dropped {
            if ts - previous > 600_000 || anchor.is_none() || peak - m.used > 1.0 {
                peak = m.used;
            }
            anchor = Some((ts, peak));
            previous = ts;
            continue;
        }
        previous = ts;
        let (start, used) = anchor.unwrap();
        if m.used <= used {
            continue;
        }
        let change = m.used - used;
        anchor = Some((ts, m.used));
        peak = m.used;
        // Unpaired local requests in this interval leave the split unknowable.
        let gap = gaps.partition_point(|&t| t <= start);
        if gaps.get(gap).is_some_and(|&t| t <= ts) {
            continue;
        }
        while cursor < events.len() && events[cursor].req <= start {
            cursor += 1;
        }
        let from = cursor;
        while cursor < events.len() && events[cursor].req <= ts {
            cursor += 1;
        }
        let segment = &events[from..cursor];
        if segment.is_empty() || segment.iter().any(|e| e.invalid) {
            continue;
        }
        let usd = segment
            .iter()
            .try_fold(0i128, |t, e| e.cost.map(|v| t + i128::from(v)));
        let by_tokens = usd.is_none_or(|v| v == 0);
        let weight = |e: &Event| {
            if by_tokens {
                e.tokens
            } else {
                e.cost.unwrap_or(0)
            }
        };
        let total = segment.iter().map(|e| i128::from(weight(e))).sum::<i128>();
        if total <= 0 {
            continue;
        }
        for e in segment {
            let share = out[e.idx].cycles.entry(key.clone()).or_default();
            share.covered += 1;
            share.by_tokens |= by_tokens;
            share.anonymous |= e.anonymous;
            share.points += change * (weight(e) as f64 / total as f64);
        }
    }
    Ok(())
}

#[derive(Default)]
struct Pool {
    owners: HashMap<String, Vec<Event>>,
}
impl Pool {
    fn flush(self, key: Cycle, rows: &mut [Row], gaps: &[i64], cancel: &AtomicBool) -> Result<()> {
        let mut channels = self.owners;
        let mut unknown = channels.remove("").unwrap_or_default();
        // Unknown identities may only share an unambiguous cycle. Never fold a
        // third person's requests into two competing owners' totals.
        if channels.is_empty() {
            return distribute(rows, &key, &mut unknown, gaps, cancel);
        }
        if channels.len() == 1 {
            channels.values_mut().next().unwrap().append(&mut unknown);
        }
        let mut gaps_with_unknown = vec![];
        if !unknown.is_empty() {
            gaps_with_unknown.extend_from_slice(gaps);
            gaps_with_unknown.extend(unknown.iter().map(|e| e.req));
            gaps_with_unknown.sort_unstable();
        }
        for (owner, mut events) in channels {
            let ch = Cycle {
                owner,
                ..key.clone()
            };
            distribute(
                rows,
                &ch,
                &mut events,
                if gaps_with_unknown.is_empty() {
                    gaps
                } else {
                    &gaps_with_unknown
                },
                cancel,
            )?;
        }
        Ok(())
    }
}

pub fn read(
    home: &Path,
    db: &Path,
    profile: &str,
    revision: u64,
    cancel: &AtomicBool,
) -> Result<Report> {
    ensure!(!cancel.load(Ordering::Acquire), "已取消");
    let db = Connection::open_with_flags(
        db,
        OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NO_MUTEX,
    )?;
    db.busy_timeout(std::time::Duration::from_millis(500))?;
    db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA cache_size=-1536; PRAGMA mmap_size=0;")?;
    let meta = session_names::load(home)
        .into_iter()
        .filter_map(|(k, m)| numeric(&k).ok().map(|id| (id, m)))
        .collect::<HashMap<_, _>>();
    let tx = db.unchecked_transaction()?;
    ensure!(
        store::meta(&tx, "profile")?.as_deref() == Some(profile),
        "会话档案变更"
    );
    let snap: crate::Snapshot =
        serde_json::from_str(&store::meta(&tx, "snapshot")?.context("未建立索引")?)?;
    ensure!(
        snap.revision == revision && snap.profile == profile,
        "用量已更新"
    );
    let mut rows = Vec::<Row>::new();
    let mut index = HashMap::new();
    let mut charges = HashMap::with_capacity((snap.totals.calls as usize).min(300_000));
    let mut gaps = vec![];
    {
        let mut query=tx.prepare("SELECT rid,session,ts,inp,cache,writes,outp,reasoning,cost,disputed,time_conflict,owner_conflict FROM entries NOT INDEXED ORDER BY rid")?;
        let mut iter = query.query([])?;
        while let Some(r) = iter.next()? {
            ensure!(!cancel.load(Ordering::Relaxed), "已取消");
            let ts = r.get::<_, i64>(2)?;
            if r.get::<_, bool>(9)? {
                gaps.push(ts);
                continue;
            }
            let session = numeric(r.get_ref(1)?.as_str()?)?;
            let idx = *index.entry(session).or_insert_with(|| {
                rows.push(title(session, &meta));
                rows.len() - 1
            });
            let row = &mut rows[idx];
            if row.totals.calls == 0 {
                row.first = ts;
                row.last = ts;
            }
            row.first = row.first.min(ts);
            row.last = row.last.max(ts);
            let cost = r.get::<_, Option<i64>>(8)?;
            let t = &mut row.totals;
            t.calls += 1;
            t.input += r.get::<_, i64>(3)?;
            t.cache += r.get::<_, i64>(4)?;
            t.write += r.get::<_, i64>(5)?;
            t.output += r.get::<_, i64>(6)?;
            t.reasoning += r.get::<_, i64>(7)?;
            t.tokens = t.input + t.output;
            t.net = t.tokens - t.cache;
            t.uncached = t.input - t.cache;
            if let Some(amount) = cost {
                t.nano_usd += amount;
            } else {
                t.unpriced += 1;
            }
            if session == 0 || r.get::<_, bool>(10)? || r.get::<_, bool>(11)? {
                gaps.push(ts);
                continue;
            }
            let rid = numeric(r.get_ref(0)?.as_str()?)?;
            charges.insert(
                rid,
                Charge {
                    idx,
                    cost,
                    ts,
                    windows: [0, 0],
                },
            );
        }
    }
    // Two sequential walks of the already indexed ledger, never a per-row SQL
    // join or scan of private session files. Nothing is written to SQLite here.
    let mut pools = BTreeMap::<Cycle, Pool>::new();
    let mut durations = Vec::new();
    {
        let mut query=tx.prepare("SELECT rid,minutes,plan,reset,last_reset,request_ts,stamp,used,owner,tokens,contested,peer_contested FROM quota_evidence NOT INDEXED ORDER BY plan,minutes,reset,request_ts,rid")?;
        let mut it = query.query([])?;
        let mut prev: Option<Cycle> = None;
        while let Some(r) = it.next()? {
            ensure!(!cancel.load(Ordering::Relaxed), "已取消");
            let Some(rec) = charges.get_mut(&numeric(r.get_ref(0)?.as_str()?)?) else {
                continue;
            };
            let minutes = r.get::<_, i64>(1)?;
            let plan = r.get_ref(2)?.as_str()?;
            let reset = r.get::<_, i64>(3)?;
            let last = r.get::<_, i64>(4)?;
            let req = r.get::<_, i64>(5)?;
            let ts = r.get::<_, i64>(6)?;
            let owner = r.get_ref(8)?.as_str()?;
            if !durations.contains(&minutes) {
                durations.push(minutes);
            }
            if prev.as_ref().is_none_or(|k| {
                k.plan != plan
                    || k.minutes != minutes
                    || reset - k.reset > 30
                    || req >= k.reset * 1000
            }) {
                prev = Some(Cycle {
                    minutes,
                    plan: plan.to_string(),
                    reset,
                    owner: String::new(),
                });
            }
            let key = prev.as_ref().unwrap();
            let invalid = r.get::<_, bool>(10)?
                || (owner.is_empty() && r.get::<_, bool>(11)?)
                || plan.is_empty()
                || req != rec.ts
                || req < (last - minutes * 60) * 1000
                || ts < req
                || ts >= key.reset * 1000
                || last - key.reset > 30;
            rec.windows[usize::from(rec.windows[0] != 0)] = minutes;
            let pool = pools.entry(key.clone()).or_default();
            if !pool.owners.contains_key(owner) {
                pool.owners.insert(owner.to_string(), vec![]);
            }
            pool.owners.get_mut(owner).unwrap().push(Event {
                idx: rec.idx,
                req,
                ts,
                cost: rec.cost,
                tokens: r.get(9)?,
                used: r.get(7)?,
                invalid,
                anonymous: owner.is_empty(),
            });
        }
    }
    // Evidence for one constraint does not cover a missing companion.
    // Keep holes by duration rather than donating an unmetered completion
    // to another session in the observed interval.
    durations.sort_by_key(|n| (*n != 10080, *n != 300, std::cmp::Reverse(*n)));
    let mut holes = HashMap::new();
    for &minutes in durations.iter().take(3) {
        let mut skipped = gaps.clone();
        skipped.extend(
            charges
                .values()
                .filter(|c| !c.windows.contains(&minutes))
                .map(|c| c.ts),
        );
        skipped.sort_unstable();
        holes.insert(minutes, skipped);
    }
    drop(charges);
    let mut conflicts = HashMap::<(i64, i64), (i64, i64)>::new();
    {
        let mut q = tx.prepare("SELECT ts,minutes,min_reset,max_reset FROM meter_conflicts")?;
        let mut it = q.query([])?;
        while let Some(r) = it.next()? {
            ensure!(!cancel.load(Ordering::Relaxed), "已取消");
            conflicts.insert((r.get(0)?, r.get(1)?), (r.get(2)?, r.get(3)?));
        }
    }
    tx.commit()?;
    for (key, mut pool) in pools {
        let Some(skipped) = holes.get(&key.minutes) else {
            continue;
        };
        ensure!(!cancel.load(Ordering::Relaxed), "已取消");
        if !conflicts.is_empty() {
            for events in pool.owners.values_mut() {
                for e in events.iter_mut() {
                    if let Some(&(lo, hi)) = conflicts.get(&(e.ts, key.minutes))
                        && key.reset + 30 >= lo
                        && key.reset <= hi + 30
                    {
                        e.invalid = true;
                    }
                }
            }
        }
        pool.flush(key, &mut rows, skipped, cancel)?;
    }
    let mut grouped = HashMap::new();
    for row in &rows {
        let root = root_of(row.id, &meta);
        let entry = grouped.entry(root).or_insert_with(|| title(root, &meta));
        entry.add(row)?;
    }
    let mut grouped: Vec<Row> = grouped.into_values().collect();
    for arr in [&mut rows, &mut grouped] {
        arr.sort_by_key(|r| (std::cmp::Reverse(r.last), r.id));
        ensure!(
            arr.iter().map(|r| r.totals.tokens).sum::<i64>() == snap.totals.tokens
                && arr.iter().map(|r| r.totals.nano_usd).sum::<i64>() == snap.totals.nano_usd,
            "会话合计未对齐"
        );
    }
    let mut ranks = HashMap::new();
    for (merged, set) in [(false, &rows), (true, &grouped)] {
        for &minutes in durations.iter().take(3) {
            let scores = set
                .iter()
                .map(|r| r.share(minutes).points)
                .collect::<Vec<_>>();
            let mut order = (0..set.len()).collect::<Vec<_>>();
            order.sort_by(|&a, &b| scores[b].total_cmp(&scores[a]));
            ranks.insert((merged, minutes), order);
        }
    }
    Ok(Report {
        ranks,
        separate: rows,
        grouped,
        revision,
        durations,
    })
}

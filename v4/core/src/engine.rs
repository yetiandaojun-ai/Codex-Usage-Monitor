use crate::{
    collect, files,
    model::key,
    pricing::Pricing,
    report::{self, Snapshot},
    store,
};
use anyhow::{Context, Result, ensure};
use chrono::Utc;
use rusqlite::{Connection, OptionalExtension, TransactionBehavior};
use std::{
    collections::{HashMap, HashSet},
    fs::{self, File},
    path::{Path, PathBuf},
};

pub struct Engine {
    home: PathBuf,
    database: PathBuf,
    profile: String,
    pub(crate) db: Connection,
    pricing: Pricing,
    inventory: Option<Inventory>,
    checked_ms: i64,
}

struct Inventory {
    version: i64,
    files: HashMap<String, collect::Prior>,
    audit: Audit,
    idle: u8,
}

#[derive(Default)]
struct Audit {
    cursor: (i64, i64),
    // Freeze the last source at the start of a pass, and the last part
    // of each source on entry. Neither arrivals nor appends can starve
    // the next file, even when the scanner is restarted between reads.
    limit: (i64, i64),
    rotate: usize,
    probe: usize,
}

struct Block {
    src: i64,
    part: u64,
    digest: Vec<u8>,
}
impl Audit {
    fn load(db: &Connection) -> Result<Self> {
        let pair = |key| -> Result<_> {
            Ok(store::meta(db, key)?
                .and_then(|s| serde_json::from_str(&s).ok())
                .unwrap_or_default())
        };
        Ok(Self {
            cursor: pair("audit_cursor")?,
            limit: pair("audit_limit")?,
            rotate: store::meta(db, "rotate")?
                .and_then(|s| s.parse().ok())
                .unwrap_or(0),
            probe: store::meta(db, "probe")?
                .and_then(|s| s.parse().ok())
                .unwrap_or(0),
        })
    }
    fn save(&self, db: &Connection) -> Result<()> {
        store::set(db, "audit_cursor", &serde_json::to_string(&self.cursor)?)?;
        store::set(db, "audit_limit", &serde_json::to_string(&self.limit)?)?;
        store::set(db, "rotate", &self.rotate.to_string())?;
        store::set(db, "probe", &self.probe.to_string())
    }
    fn next(&mut self, db: &Connection) -> Result<Option<Block>> {
        let row = |r: &rusqlite::Row<'_>| {
            Ok(Block {
                src: r.get(0)?,
                part: r.get(1)?,
                digest: r.get(2)?,
            })
        };
        if self.cursor.1 < self.limit.1 {
            let within = db
                .prepare_cached("SELECT src,part,digest FROM blocks WHERE src=? AND part=?")?
                .query_row((self.cursor.0, self.cursor.1 + 1), row)
                .optional()?;
            if within.is_some() {
                self.cursor.1 += 1;
                return Ok(within);
            }
        }
        let mut next = db.prepare_cached(
            "SELECT src,part,digest FROM blocks WHERE src>? AND src<=? ORDER BY src,part LIMIT 1",
        )?;
        let mut block = next
            .query_row((self.cursor.0, self.limit.0), row)
            .optional()?;
        if block.is_none() {
            self.limit.0 =
                db.query_row("SELECT ifnull(max(src),0) FROM blocks", [], |r| r.get(0))?;
            block = next.query_row((0, self.limit.0), row).optional()?;
        }
        if let Some(b) = &block {
            self.cursor = (b.src, b.part.try_into()?);
            self.limit.1 = db
                .prepare_cached("SELECT max(part) FROM blocks WHERE src=?")?
                .query_row([b.src], |r| r.get(0))?;
        } else {
            self.cursor = (0, 0);
            self.limit = (0, 0);
        }
        Ok(block)
    }
}

const HANDLE_BUDGET: usize = 64;

// Directory entries can lag open writers on Windows. Check the newest logs
// plus a rotating window of ordinary logs, independent of content checks.
fn auto_probes(sources: &[files::Source], next: &mut usize) -> Vec<bool> {
    const ACTIVE: usize = 8;
    let mut order: Vec<_> = (0..sources.len())
        .filter(|&i| !sources[i].archive && !sources[i].compressed)
        .collect();
    let mut selected = vec![false; sources.len()];
    if order.len() > HANDLE_BUDGET {
        let first = *next % order.len();
        for offset in 0..HANDLE_BUDGET {
            selected[order[(first + offset) % order.len()]] = true;
        }
        *next = (first + HANDLE_BUDGET) % order.len();
        order.select_nth_unstable_by_key(ACTIVE, |&i| std::cmp::Reverse(sources[i].stamp.modified));
        order.truncate(ACTIVE);
    } else {
        *next = 0;
    }
    for i in order {
        selected[i] = true;
    }
    selected
}

fn confirm_stamp(source: &mut files::Source) -> Result<()> {
    files::refresh_stamp(source)
        .with_context(|| format!("来源 {} 读取失败，未发布部分统计", &source.id[..10]))
}

// Only the metadata stage of a large manual scan runs in parallel. Threads
// own disjoint slices, never touch SQLite, and join before any ledger writes.
fn confirm_batch(batch: &mut [files::Source]) -> Result<()> {
    let width = batch.len().div_ceil(4);
    let (local, rest) = batch.split_at_mut(width);
    std::thread::scope(|scope| {
        let mut workers = Vec::with_capacity(3);
        for part in rest.chunks_mut(width) {
            workers.push(
                std::thread::Builder::new()
                    .spawn_scoped(scope, move || part.iter_mut().try_for_each(confirm_stamp))?,
            );
        }
        local.iter_mut().try_for_each(confirm_stamp)?;
        for worker in workers {
            worker
                .join()
                .map_err(|_| anyhow::anyhow!("日志盘点线程意外退出"))??;
        }
        Ok(())
    })
}

fn canonical_home(home: &Path) -> Result<(PathBuf, String)> {
    let home = home.canonicalize().context("无法访问 Codex 数据目录")?;
    ensure!(home.is_dir(), "无效的数据目录");
    let path = home.to_str().context("无法识别目录名")?;
    let profile = key(path);
    Ok((home, profile))
}
fn outside(home: &Path, path: &Path) -> Result<PathBuf> {
    let parent = path.parent().context("数据库路径无效")?;
    let name = path.file_name().context("数据库文件名无效")?;
    let parent = if parent.as_os_str().is_empty() {
        Path::new(".")
    } else {
        parent
    };
    let mut ancestor = parent;
    while !ancestor.as_os_str().is_empty() && !ancestor.try_exists()? {
        ancestor = ancestor.parent().context("数据库目录无效")?;
    }
    if !ancestor.as_os_str().is_empty() {
        ensure!(
            !ancestor.canonicalize()?.starts_with(home),
            "数据档案必须放在 Codex 目录之外"
        );
    }
    fs::create_dir_all(parent)?;
    let parent = parent.canonicalize()?;
    ensure!(!parent.starts_with(home), "数据档案必须放在 Codex 目录之外");
    let dest = parent.join(name);
    if dest.try_exists()? {
        ensure!(
            dest.canonicalize()? == dest && dest.is_file(),
            "数据库路径不安全"
        );
    }
    Ok(dest)
}
fn cached(db: &Connection) -> Result<Option<Snapshot>> {
    Ok(store::meta(db, "snapshot")?
        .map(|s| serde_json::from_str(&s))
        .transpose()?)
}
impl Engine {
    pub fn profile_id(home: &Path) -> Result<String> {
        Ok(canonical_home(home)?.1)
    }
    pub fn open(home: &Path, db: &Path) -> Result<Self> {
        let (home, profile) = canonical_home(home)?;
        let database = outside(&home, db)?;
        let db = store::connect(&database, &profile)?;
        Ok(Self {
            home,
            database,
            profile,
            db,
            pricing: Pricing::bundled()?,
            inventory: None,
            checked_ms: 0,
        })
    }
    pub fn cached(&self) -> Result<Option<Snapshot>> {
        cached(&self.db)
    }
    pub fn days(&self) -> Result<Vec<report::Day>> {
        self.ready()?;
        report::days(&self.db)
    }
    pub fn months(&self) -> Result<Vec<report::Day>> {
        self.ready()?;
        report::months(&self.db)
    }
    fn ready(&self) -> Result<()> {
        ensure!(self.cached()?.is_some(), "索引尚未就绪");
        Ok(())
    }
    pub fn periods(&self) -> Result<Vec<report::Group>> {
        self.ready()?;
        let tx = self.db.unchecked_transaction()?;
        let periods = report::periods(&tx)?;
        tx.commit()?;
        Ok(periods)
    }
    pub fn accounts(&self) -> Result<Vec<report::Group>> {
        self.ready()?;
        report::grouped(&self.db, "account")
    }
    pub fn check(&self) -> Result<Snapshot> {
        let tx = self.db.unchecked_transaction()?;
        let s = cached(&tx)?.context("还没有已提交的数据")?;
        report::check(&tx, &s.totals)?;
        tx.commit()?;
        Ok(s)
    }
    pub fn backup(&self, dest: &Path) -> Result<()> {
        let dest = outside(&self.home, dest)?;
        File::create_new(&dest).context("备份文件已存在或无法创建，请使用新文件名")?;
        self.db.backup("main", &dest, None)?;
        let clone = Connection::open_with_flags(dest, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)?;
        let s = cached(&clone)?.context("备份中无完整数据")?;
        report::check(&clone, &s.totals)
    }
    pub fn refresh(&mut self, deep: bool) -> Result<Snapshot> {
        self.refresh_progress(deep, |_, _| {})
    }
    pub fn refresh_progress(
        &mut self,
        deep: bool,
        mut progress: impl FnMut(usize, usize),
    ) -> Result<Snapshot> {
        self.refresh_cancellable(deep, |i, n| {
            progress(i, n);
            true
        })
    }
    pub fn refresh_cancellable(
        &mut self,
        deep: bool,
        progress: impl FnMut(usize, usize) -> bool,
    ) -> Result<Snapshot> {
        self.scan(deep, false, progress)
    }
    pub fn refresh_auto_cancellable(
        &mut self,
        progress: impl FnMut(usize, usize) -> bool,
    ) -> Result<Snapshot> {
        self.scan(false, true, progress)
    }
    fn scan(
        &mut self,
        deep: bool,
        automatic: bool,
        mut progress: impl FnMut(usize, usize) -> bool,
    ) -> Result<Snapshot> {
        let mut lock = self.database.as_os_str().to_owned();
        lock.push(".writer");
        let _writer = File::options()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(lock)?;
        _writer.try_lock().context("本档案已有写入任务，稍后再试")?;
        let started_ms = Utc::now().timestamp_millis();
        let deep = deep || store::meta(&self.db, "replay")?.as_deref() == Some("1");
        let snapshot = store::meta(&self.db, "snapshot")?;
        let published = snapshot.is_some();
        let before: Option<Snapshot> =
            match snapshot.as_deref().map(serde_json::from_str).transpose() {
                Err(_) if deep => None,
                v => v?,
            };
        let initial = !published;
        let full = initial
            || deep
            || before
                .as_ref()
                .is_some_and(|s| s.rate_version != self.pricing.version());
        let version = self.db.query_row("PRAGMA data_version", [], |r| r.get(0))?;
        let cached = self
            .inventory
            .take()
            .filter(|v| v.version == version && !deep);
        let reopened = cached.is_none();
        let mut inventory = match cached {
            Some(v) => v,
            None => Inventory {
                version,
                files: if deep {
                    HashMap::new()
                } else {
                    collect::inventory(&self.db)?
                },
                audit: if initial || deep {
                    Audit::default()
                } else {
                    Audit::load(&self.db)?
                },
                idle: 0,
            },
        };
        let history = &mut inventory.files;
        let mut sources = files::discover(&self.home).context("无法完成日志盘点，已保留原结果")?;
        // Unpublished checkpoints may be discarded or resumed. A published
        // archive, even if the snapshot JSON is damaged, must be protected.
        if published
            && (history.values().any(|v| v.archived)
                || (deep
                    && self.db.query_row(
                        "SELECT EXISTS(SELECT 1 FROM sources WHERE archived=1)",
                        [],
                        |r| r.get::<_, bool>(0),
                    )?))
        {
            ensure!(
                self.home.join("archived_sessions").is_dir(),
                "归档目录不可用，保留上次统计"
            );
        }
        if initial || deep {
            sources.sort_by_key(|s| (s.compressed, std::cmp::Reverse(s.stamp.len)));
        }
        let count = sources.len();
        let audit = &mut inventory.audit;
        let rotate = audit.rotate % count.max(1);
        let probe_all = !automatic || initial || deep || count <= HANDLE_BUDGET;
        let probes = (!probe_all).then(|| auto_probes(&sources, &mut audit.probe));
        let prechecked = !automatic && !initial && !deep && count >= 256;
        if prechecked {
            for batch in sources.chunks_mut(2048) {
                ensure!(progress(0, count), "已取消");
                confirm_batch(batch)?;
            }
        }
        let mut tx = self
            .db
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        let mut coverage = report::Coverage::default();
        let (mut bytes, mut tail_read, mut audit_bytes) = (0u64, 0u64, 0u64);
        let (mut changed, mut removed, mut checks) = (0u64, 0u64, 0u64);
        let mut batch = 0;
        let mut last = 0;
        let mut complete_read = initial || deep;
        if deep {
            tx.execute_batch("DELETE FROM blocks; DELETE FROM observations; DELETE FROM copies; DELETE FROM sources;")?;
        }
        let starting = audit.cursor == (0, 0);
        let block = if deep || initial {
            None
        } else {
            audit.next(&tx)?
        };
        for (i, s) in sources.iter_mut().enumerate() {
            ensure!(progress(i, count), "已取消");
            let old = history.get(&s.id);
            let guard = initial || (i + count - rotate) % count < 4;
            let selected = block
                .as_ref()
                .filter(|b| old.is_some_and(|v| v.src == b.src));
            if !prechecked
                && (probe_all
                    || guard
                    || selected.is_some()
                    || probes.as_ref().is_some_and(|selected| selected[i])
                    || old.is_none_or(|v| v.stamp != s.stamp || v.cursor.position.partial))
            {
                confirm_stamp(s)?;
            }
            let mut replay = false;
            if let Some(v) = old {
                if let Some(b) = selected
                    && v.stamp.len <= s.stamp.len
                {
                    // Compare exactly the bytes covered by the saved digest.
                    // If the current tail has grown, the new bytes are not
                    // yet part of the old block and must not mask a rewrite.
                    let mut saved = s.clone();
                    saved.stamp.len = v.stamp.len;
                    audit_bytes = v
                        .stamp
                        .len
                        .saturating_sub(b.part.saturating_mul(files::AUDIT_BLOCK))
                        .min(files::AUDIT_BLOCK);
                    replay = !files::check_block(&saved, b.part, &b.digest)?;
                }
                if !replay && v.stamp == s.stamp {
                    if guard {
                        checks += 1;
                        replay = !files::check_guard(s, &v.cursor.position)?;
                    }
                    if !replay {
                        coverage.count(s, &v.cursor);
                        complete_read = false;
                        continue;
                    }
                }
            }
            let old = history.remove(&s.id);
            let (src, cur, n) = collect::process(&tx, s, old, !full, replay, || progress(i, count))
                .with_context(|| format!("来源 {} 读取失败，未发布部分统计", &s.id[..10]))?;
            coverage.count(s, &cur);
            tail_read += cur.position.tail_read;
            complete_read &= n == s.stamp.len;
            history.insert(
                s.id.clone(),
                collect::Prior {
                    src,
                    stamp: s.stamp,
                    cursor: cur,
                    archived: s.archive,
                },
            );
            bytes += n;
            changed += 1;
            batch += n;
            // Checkpoint only an unpublished first import. Existing snapshots change
            // atomically, even when a deep replay takes several minutes.
            if initial && !deep && (batch >= 256 * 1024 * 1024 || changed - last >= 64) {
                tx.commit()?;
                tx = self
                    .db
                    .transaction_with_behavior(TransactionBehavior::Immediate)?;
                batch = 0;
                last = changed;
            }
        }
        // Keep the same inventory map on idle scans. Only build a second
        // set of names when a file has actually disappeared.
        if history.len() != count {
            let present: HashSet<_> = sources.iter().map(|s| s.id.as_str()).collect();
            ensure!(present.len() == count, "来源编号重复");
            for (_, v) in history.extract_if(|id, _| !present.contains(id.as_str())) {
                ensure!(progress(count, count), "已取消");
                store::withdraw(&tx, v.src, !full)?;
                removed += 1;
            }
        }
        let dirty = full || changed != 0 || removed != 0;
        let refreshed = if dirty {
            store::materialize(&tx, &self.pricing, full, || progress(count, count))?
        } else {
            0
        };
        let (totals, (last_observed, ambiguous_meter)) = match &before {
            Some(s) if !dirty && !reopened => {
                ensure!(coverage == s.coverage, "来源与已提交摘要不一致");
                (
                    s.totals.clone(),
                    (s.last_observed.clone(), s.ambiguous_meter),
                )
            }
            _ => (report::totals(&tx)?, report::last_observed(&tx)?),
        };
        ensure!(
            totals.calls + totals.disputed + totals.mirrors == i64::try_from(coverage.requests)?,
            "副本与计量不一致，已撤销本次写入"
        );
        let committed_ms = Utc::now().timestamp_millis();
        let high = store::meta(&tx, "time_max")?
            .and_then(|s| s.parse().ok())
            .unwrap_or(0i64)
            .max(self.checked_ms);
        let clock_regressed = started_ms < high || committed_ms < started_ms;
        let publish = dirty
            || before.as_ref().is_none_or(|s| {
                s.clock_regressed != clock_regressed
                    || s.coverage != coverage
                    || s.totals != totals
                    || s.last_observed != last_observed
                    || s.ambiguous_meter != ambiguous_meter
            });
        let s = Snapshot {
            revision: before
                .as_ref()
                .map_or(1, |s| s.revision + u64::from(publish)),
            started_ms,
            committed_ms,
            last_full_ms: if complete_read {
                started_ms
            } else {
                before.as_ref().map_or(0, |s| s.last_full_ms)
            },
            method: if deep {
                "full"
            } else if initial {
                "initial"
            } else {
                "incremental"
            }
            .into(),
            profile: self.profile.clone(),
            rate_version: self.pricing.version().to_string(),
            coverage,
            totals,
            changed_files: changed,
            removed_files: removed,
            refreshed_ids: refreshed,
            read_bytes: bytes,
            tail_read,
            guard_checks: checks,
            last_observed,
            ambiguous_meter,
            audit_bytes,
            clock_regressed,
        };
        audit.rotate = (rotate + 4) % count.max(1);
        let high = committed_ms.max(high).max(started_ms);
        // The return value describes this scan. An idle scan need not
        // rewrite the ledger or invalidate a projection for the same data.
        // Checkpoint the first audit on every fresh connection for progress
        // across short sessions, then batch subsequent idle checkpoints.
        if publish
            || reopened
            || (starting && block.is_some())
            || inventory.idle >= 31
            || committed_ms < started_ms
        {
            store::set(&tx, "snapshot", &serde_json::to_string(&s)?)?;
            if s.clock_regressed {
                store::set(&tx, "forecast_barrier", &high.to_string())?;
            }
            if deep {
                store::set(&tx, "replay", "0")?;
            }
            store::set(&tx, "time_max", &high.to_string())?;
            audit.save(&tx)?;
            inventory.idle = 0;
        } else {
            inventory.idle += 1;
        }
        ensure!(progress(count, count), "已取消");
        tx.commit()?;
        self.checked_ms = high;
        self.inventory = Some(inventory);
        Ok(s)
    }
}

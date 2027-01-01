//! The observable ledger and its derived indexes always share a single commit.
use crate::{
    model::{Limit, Usage},
    pricing::Pricing,
    resolve::Resolver,
};
use anyhow::{Context, Result, ensure};
use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};
use std::{path::Path, time::Duration};
pub fn meta(db: &Connection, key: &str) -> Result<Option<String>> {
    Ok(db
        .query_row("SELECT v FROM meta WHERE k=?", [key], |r| r.get(0))
        .optional()?)
}
pub fn set(db: &Connection, key: &str, value: &str) -> Result<()> {
    db.execute("INSERT OR REPLACE INTO meta VALUES(?,?)", (key, value))?;
    Ok(())
}

pub fn connect(path: &Path, profile: &str) -> Result<Connection> {
    let mut c = Connection::open(path).context("无法打开独立数据库")?;
    c.busy_timeout(Duration::from_millis(1200))?;
    c.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA temp_store=FILE; PRAGMA cache_size=-4096; PRAGMA mmap_size=0;")?;
    {
        let tx = c.transaction_with_behavior(TransactionBehavior::Deferred)?;
        let id: i64 = tx.query_row("PRAGMA application_id", [], |r| r.get(0))?;
        let ver: i64 = tx.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        if id == 0
            && ver == 0
            && !tx.query_row("SELECT EXISTS(SELECT 1 FROM sqlite_schema)", [], |r| {
                r.get::<_, bool>(0)
            })?
        {
            tx.execute_batch(include_str!("schema.sql"))?;
            set(&tx, "profile", profile)?;
        } else {
            ensure!(
                id == 1129137202 && (1..=4).contains(&ver),
                "数据库格式不兼容，请另选空目录"
            );
            ensure!(
                meta(&tx, "profile")?.as_deref() == Some(profile),
                "数据目录与档案不匹配，已拒绝混用"
            );
        }
        if ver < 2 {
            tx.execute_batch("CREATE TABLE blocks(src INTEGER NOT NULL,part INTEGER NOT NULL,digest BLOB NOT NULL CHECK(length(digest)=32),PRIMARY KEY(src,part)) WITHOUT ROWID,STRICT;
                PRAGMA user_version=2;")?;
            if ver == 1 {
                set(&tx, "replay", "1")?;
            }
        }
        if ver < 3 {
            tx.execute_batch(include_str!("forecast.sql"))?;
            // Beta 1 silently defaulted absent counter details. Re-read
            // the original fields before using that cache for predictions.
            if ver != 0 {
                set(&tx, "replay", "1")?;
            }
        }
        if ver < 4 {
            tx.execute_batch("CREATE TABLE meter_conflicts(ts INTEGER NOT NULL,minutes INTEGER NOT NULL,min_reset INTEGER NOT NULL,max_reset INTEGER NOT NULL,PRIMARY KEY(ts,minutes)) WITHOUT ROWID,STRICT;
            PRAGMA user_version=4;")?;
            if ver == 3 {
                rebuild_conflicts(&tx, true)?;
            }
        }
        tx.commit()?;
    }
    let journal: String = c.query_row("PRAGMA journal_mode=WAL", [], |r| r.get(0))?;
    ensure!(journal.eq_ignore_ascii_case("wal"), "当前目录不支持 WAL");
    c.execute_batch("PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=1024; PRAGMA journal_size_limit=8388608;
 CREATE TEMP TABLE dirty(rid TEXT PRIMARY KEY) WITHOUT ROWID; CREATE TEMP TABLE meter_changes(ts INTEGER PRIMARY KEY);")?;
    c.set_prepared_statement_cache_capacity(32);
    Ok(c)
}

pub fn withdraw(db: &Connection, source: i64, incremental: bool) -> Result<()> {
    if incremental {
        db.execute(
            "INSERT OR IGNORE INTO meter_changes SELECT ts FROM observations WHERE src=?",
            [source],
        )?;
        db.execute(
            "INSERT OR IGNORE INTO dirty SELECT rid FROM copies WHERE src=?",
            [source],
        )?;
    }
    for sql in [
        "DELETE FROM blocks WHERE src=?",
        "DELETE FROM copies WHERE src=?",
        "DELETE FROM observations WHERE src=?",
        "DELETE FROM sources WHERE src=?",
    ] {
        db.execute(sql, [source])?;
    }
    Ok(())
}

const UPSERT:&str="INSERT INTO buckets VALUES(?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13,?14,?15,?16,?17)
 ON CONFLICT(kind,name) DO UPDATE SET calls=calls+?3,inp=inp+?4,cache=cache+?5,
 writes=writes+?6,outp=outp+?7,reasoning=reasoning+?8,cost=cost+?9,unpriced=unpriced+?10,
 mirrors=mirrors+?11,disputed=disputed+?12,owner_conflict=owner_conflict+?13,price_conflict=price_conflict+?14,
 time_conflict=time_conflict+?15,unassigned=unassigned+?16,no_period=no_period+?17";

struct Entry {
    usage: Usage,
    period: String,
    cost: Option<i64>,
    copies: i64,
    rejected: bool,
    owner: bool,
    price: bool,
    time: bool,
}
impl Entry {
    fn get(r: &rusqlite::Row<'_>) -> rusqlite::Result<Self> {
        Ok(Self {
            usage: Usage {
                id: r.get(0)?,
                ts: r.get(1)?,
                session: r.get(2)?,
                creator: r.get(3)?,
                account: r.get(4)?,
                model: r.get(6)?,
                tier: r.get(7)?,
                input: r.get(9)?,
                cache: r.get(10)?,
                write: r.get(11)?,
                output: r.get(12)?,
                reasoning: r.get(13)?,
                ..Default::default()
            },
            period: r.get(5)?,
            cost: r.get(8)?,
            copies: r.get(14)?,
            rejected: r.get(15)?,
            owner: r.get(16)?,
            price: r.get(17)?,
            time: r.get(18)?,
        })
    }
    fn insert(&self, db: &Connection) -> Result<()> {
        let u = &self.usage;
        db.prepare_cached("INSERT INTO entries VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")?
            .execute(params![
                u.id,
                u.ts,
                u.session,
                u.creator,
                u.account,
                self.period,
                u.model,
                u.tier,
                self.cost,
                u.input,
                u.cache,
                u.write,
                u.output,
                u.reasoning,
                self.copies,
                self.rejected,
                self.owner,
                self.price,
                self.time
            ])?;
        self.contribute(db, 1)
    }
    fn contribute(&self, db: &Connection, k: i64) -> Result<()> {
        let u = &self.usage;
        let mut s = db.prepare_cached(UPSERT)?;
        let mut apply = |kind: &str, name: &str| -> Result<()> {
            s.execute(params![
                kind,
                name,
                k * i64::from(!self.rejected),
                k * u.input,
                k * u.cache,
                k * u.write,
                k * u.output,
                k * u.reasoning,
                k * self.cost.unwrap_or(0),
                k * i64::from(!self.rejected && self.cost.is_none()),
                k * (self.copies - 1),
                k * i64::from(self.rejected),
                k * i64::from(self.owner),
                k * i64::from(self.price),
                k * i64::from(self.time),
                k * i64::from(!self.rejected && u.account.is_empty()),
                k * i64::from(!self.rejected && self.period.is_empty())
            ])?;
            Ok(())
        };
        apply("all", "")?;
        if !self.rejected {
            apply("hour", &u.ts.div_euclid(3600000).to_string())?;
            if !self.period.is_empty() {
                apply("period", &self.period)?;
            }
            if !u.account.is_empty() {
                apply("account", &u.account)?;
            }
        }
        Ok(())
    }
}

fn resolve(
    db: &Connection,
    pricing: &Pricing,
    id: &str,
    mut data: rusqlite::Rows<'_>,
) -> Result<()> {
    let mut n = 0;
    let mut earliest = i64::MAX;
    let mut resolver = Resolver::new();
    while let Some(r) = data.next()? {
        let u: Usage = serde_json::from_slice(r.get_ref(0)?.as_str()?.as_bytes())?;
        ensure!(u.id == id, "来源编号不一致");
        let windows: Vec<Limit> = match r.get_ref(1)? {
            rusqlite::types::ValueRef::Null => vec![],
            v => serde_json::from_slice(v.as_str()?.as_bytes())?,
        };
        earliest = earliest.min(u.ts);
        resolver.push(u, windows);
        n += 1;
    }
    if n == 0 {
        return Ok(());
    }
    let v = resolver.finish();
    let rejected = v.usage.is_none();
    let u = v.usage.unwrap_or_else(|| Usage {
        id: id.to_owned(),
        ts: earliest,
        ..Default::default()
    });
    let (cost, price_conflict) = if rejected || v.price_conflict {
        (None, v.price_conflict)
    } else {
        pricing.quote_span(&u, v.latest_ts)
    };
    if !rejected && !v.time_conflict && u.input + u.output > 0 && !v.windows.is_empty() {
        let mut put =
            db.prepare_cached("INSERT INTO quota_evidence VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")?;
        for item in &v.windows {
            let w = &item.limit;
            let peer = v.windows.iter().find(|p| p.limit.minutes != w.minutes);
            put.execute(params![
                w.plan,
                w.minutes,
                w.reset,
                u.ts,
                u.id,
                w.ts,
                u.input + u.output,
                w.used,
                u.account,
                item.last_reset,
                v.owner_conflict || item.reset_conflict || item.reading_conflict,
                peer.map_or(0, |p| p.limit.minutes),
                peer.map_or(0, |p| p.limit.reset),
                peer.map_or(0, |p| p.last_reset),
                peer.is_some_and(|p| p.reset_conflict || p.reading_conflict)
            ])?;
        }
    }
    let period = v
        .window
        .filter(|_| !rejected && !v.owner_conflict)
        .map(|w| format!("{}|{}|{}|{}", w.plan, w.minutes, w.reset, u.account))
        .unwrap_or_default();
    Entry {
        usage: u,
        period,
        cost,
        copies: n,
        rejected,
        owner: v.owner_conflict,
        price: price_conflict,
        time: v.time_conflict,
    }
    .insert(db)
}

// An unpaired meter can contradict an otherwise valid completion. Preserve
// these boundaries independently of the response sample cap and its ordering.
fn rebuild_conflicts(db: &Connection, full: bool) -> Result<()> {
    let predicate = if full {
        ""
    } else {
        " WHERE ts IN (SELECT ts FROM meter_changes)"
    };
    db.execute(&format!("DELETE FROM meter_conflicts{predicate}"), [])?;
    db.execute(
        &format!(
            "INSERT INTO meter_conflicts
        SELECT ts,minutes,min(reset),max(reset) FROM observations {predicate}
        GROUP BY ts,minutes HAVING min(used)<>max(used) OR max(reset)-min(reset)>30
        OR min(plan)<>max(plan) OR min(account)<>max(account)"
        ),
        [],
    )?;
    Ok(())
}
pub fn materialize(
    db: &Connection,
    pricing: &Pricing,
    full: bool,
    mut active: impl FnMut() -> bool,
) -> Result<i64> {
    if full {
        db.execute_batch("DELETE FROM quota_evidence;DELETE FROM entries;DELETE FROM buckets;")?;
    }
    rebuild_conflicts(db, full)?;
    db.execute("DELETE FROM meter_changes", [])?;
    let mut changed = 0;
    let mut find = db.prepare_cached("SELECT request,meter FROM copies WHERE rid=?")?;
    let mut ids = db.prepare(if full {
        "SELECT DISTINCT rid FROM copies ORDER BY rid"
    } else {
        "SELECT rid FROM dirty ORDER BY rid"
    })?;
    let mut it = ids.query([])?;
    let mut old = db.prepare_cached("SELECT * FROM entries WHERE rid=?")?;
    let mut del = db.prepare_cached("DELETE FROM entries WHERE rid=?")?;
    let mut evict = db.prepare_cached("DELETE FROM quota_evidence WHERE rid=?")?;
    while let Some(row) = it.next()? {
        if changed % 256 == 0 {
            ensure!(active(), "已取消");
        }
        let id = row.get_ref(0)?.as_str()?;
        if !full && let Some(o) = old.query_row([id], Entry::get).optional()? {
            o.contribute(db, -1)?;
            evict.execute([id])?;
            del.execute([id])?;
        }
        resolve(db, pricing, id, find.query([id])?)?;
        changed += 1;
    }
    if changed != 0 {
        db.execute("DELETE FROM buckets WHERE calls=0 AND disputed=0", [])?;
    }
    db.execute("DELETE FROM dirty", [])?;
    Ok(changed)
}

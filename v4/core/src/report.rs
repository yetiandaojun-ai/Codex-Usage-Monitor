use crate::{collect::Cursor, files::Source, model::Limit};
use anyhow::{Result, ensure};
use rusqlite::{Connection, OptionalExtension};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct Totals {
    pub calls: i64,
    pub input: i64,
    pub cache: i64,
    pub write: i64,
    pub output: i64,
    pub reasoning: i64,
    pub nano_usd: i64,
    pub unpriced: i64,
    pub mirrors: i64,
    pub disputed: i64,
    pub owner_conflict: i64,
    pub price_conflict: i64,
    pub time_conflict: i64,
    pub unassigned: i64,
    pub no_period: i64,
    pub tokens: i64,
    pub net: i64,
    pub uncached: i64,
}
impl Totals {
    fn read(r: &rusqlite::Row<'_>) -> rusqlite::Result<Self> {
        let input: i64 = r.get(1)?;
        let output: i64 = r.get(4)?;
        let cache: i64 = r.get(2)?;
        let tokens = input
            .checked_add(output)
            .ok_or(rusqlite::Error::InvalidQuery)?;
        Ok(Self {
            calls: r.get(0)?,
            input,
            cache,
            write: r.get(3)?,
            output,
            reasoning: r.get(5)?,
            nano_usd: r.get(6)?,
            unpriced: r.get(7)?,
            mirrors: r.get(8)?,
            disputed: r.get(9)?,
            owner_conflict: r.get(10)?,
            price_conflict: r.get(11)?,
            time_conflict: r.get(12)?,
            unassigned: r.get(13)?,
            no_period: r.get(14)?,
            tokens,
            net: tokens - cache,
            uncached: input - cache,
        })
    }
}
pub fn totals(db: &Connection) -> Result<Totals> {
    Ok(db.query_row("SELECT calls,inp,cache,writes,outp,reasoning,cost,unpriced,mirrors,disputed,owner_conflict,price_conflict,time_conflict,unassigned,no_period FROM buckets WHERE kind='all'",[],Totals::read).optional()?.unwrap_or_default())
}
pub fn check(db: &Connection, expected: &Totals) -> Result<()> {
    let ok: String = db.query_row("PRAGMA integrity_check", [], |r| r.get(0))?;
    ensure!(ok == "ok", "SQLite 完整性检查失败");
    let sum = db
        .query_row(
            "SELECT sum(1-disputed),sum(inp),sum(cache),sum(writes),sum(outp),sum(reasoning),
 sum(ifnull(cost,0)),sum(cost IS NULL AND NOT disputed),sum(copies-1),sum(disputed),
 sum(owner_conflict),sum(price_conflict),sum(time_conflict),
 sum(account='' AND NOT disputed),sum(period='' AND NOT disputed)
 FROM entries HAVING count(*)>0",
            [],
            Totals::read,
        )
        .optional()?
        .unwrap_or_default();
    ensure!(sum == *expected && totals(db)? == sum, "有效请求与摘要不符");
    let raw: i64 = db.query_row("SELECT count(*) FROM copies", [], |r| r.get(0))?;
    ensure!(raw == sum.calls + sum.disputed + sum.mirrors, "副本数不符");
    let inventory = crate::collect::inventory(db)?;
    let mut parts = db.prepare(
        "SELECT count(*),ifnull(max(part),-1),ifnull(min(part),0) FROM blocks WHERE src=?",
    )?;
    let mut requests = 0;
    for v in inventory.values() {
        let count = v.stamp.len.div_ceil(crate::files::AUDIT_BLOCK) as i64;
        let actual = parts.query_row([v.src], |r| {
            Ok((
                r.get::<_, i64>(0)?,
                r.get::<_, i64>(1)?,
                r.get::<_, i64>(2)?,
            ))
        })?;
        ensure!(
            actual == (count, count - 1, 0),
            "文件块索引不完整，请完整重读"
        );
        requests += v.cursor.requests;
    }
    ensure!(requests == raw as u64, "游标与请求数不一致");
    for (kind, key) in [
        (
            "hour",
            "CAST(ts/3600000 AS INTEGER) - (ts<0 AND ts%3600000<>0)",
        ),
        ("period", "period"),
        ("account", "account"),
    ] {
        let sql=format!("WITH actual AS (SELECT CAST(({key}) AS TEXT) AS k,count(*) AS n,sum(inp) AS i,sum(cache) AS c,sum(writes) AS w,sum(outp) AS o,sum(reasoning) AS r,sum(ifnull(cost,0)) AS p,sum(cost IS NULL) AS u FROM entries WHERE NOT disputed AND CAST(({key}) AS TEXT)<>'' GROUP BY k),
   stored AS (SELECT name,calls,inp,cache,writes,outp,reasoning,cost,unpriced FROM buckets WHERE kind=?)
   SELECT EXISTS(SELECT * FROM actual EXCEPT SELECT * FROM stored) OR EXISTS(SELECT * FROM stored EXCEPT SELECT * FROM actual)");
        ensure!(
            !db.query_row(&sql, [kind], |r| r.get::<_, bool>(0))?,
            "分组未通过核验 {kind}"
        );
    }
    Ok(())
}

#[derive(Default, Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Coverage {
    pub files: u64,
    pub compressed: u64,
    pub archived: u64,
    pub source_bytes: u64,
    pub requests: u64,
    pub meters: u64,
    pub readings: u64,
    pub invalid: u64,
    pub missing_id: u64,
    pub bad_meter: u64,
    pub partial_files: u64,
    pub oversized: u64,
    pub meter_only_files: u64,
}
impl Coverage {
    pub fn count(&mut self, f: &Source, c: &Cursor) {
        self.files += 1;
        self.compressed += u64::from(f.compressed);
        self.archived += u64::from(f.archive);
        self.source_bytes += f.stamp.len;
        self.requests += c.requests;
        self.meters += c.meters;
        self.readings += c.samples;
        self.invalid += c.invalid;
        self.missing_id += c.missing_id;
        self.bad_meter += c.bad_meter;
        self.partial_files += u64::from(c.position.partial);
        self.oversized += c.oversized;
        self.meter_only_files += u64::from(c.meters > 0 && c.requests == 0);
    }
}
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Snapshot {
    pub revision: u64,
    pub started_ms: i64,
    pub committed_ms: i64,
    pub last_full_ms: i64,
    pub method: String,
    pub profile: String,
    pub rate_version: String,
    pub coverage: Coverage,
    pub totals: Totals,
    pub changed_files: u64,
    pub removed_files: u64,
    pub refreshed_ids: i64,
    pub read_bytes: u64,
    pub guard_checks: u64,
    pub last_observed: Vec<Limit>,
    #[serde(default)]
    pub ambiguous_meter: bool,
    #[serde(default)]
    pub audit_bytes: u64,
    #[serde(default)]
    pub tail_read: u64,
    pub clock_regressed: bool,
}
pub fn last_observed(db: &Connection) -> Result<(Vec<Limit>, bool)> {
    // Group every reading in the newest millisecond, including repeated
    // observations in a single file. No slot may win by insertion order.
    let mut stmt = db.prepare_cached(
        "SELECT ts,plan,minutes,reset,used,account FROM observations
        WHERE ts=(SELECT max(ts) FROM observations)",
    )?;
    let mut rows = stmt.query([])?;
    let mut slots: Vec<Limit> = Vec::with_capacity(2);
    let mut bad = [false; 2];
    let mut upper = [0_i64; 2];
    while let Some(r) = rows.next()? {
        let item = Limit {
            ts: r.get(0)?,
            plan: r.get(1)?,
            minutes: r.get(2)?,
            reset: r.get(3)?,
            used: r.get(4)?,
            account: r.get(5)?,
        };
        if slots
            .iter()
            .any(|w| w.account != item.account || w.plan != item.plan)
        {
            return Ok((vec![], true));
        }
        if let Some(i) = slots.iter().position(|w| w.minutes == item.minutes) {
            upper[i] = upper[i].max(item.reset);
            slots[i].reset = slots[i].reset.min(item.reset);
            bad[i] |= slots[i].used != item.used || upper[i] - slots[i].reset > 30;
        } else if slots.len() < 2 {
            upper[slots.len()] = item.reset;
            slots.push(item);
        } else {
            return Ok((vec![], true));
        }
    }
    let mut out = slots
        .into_iter()
        .zip(bad)
        .filter_map(|(w, b)| (!b).then_some(w))
        .collect::<Vec<_>>();
    out.sort_by_key(|w| (w.minutes != 10080, std::cmp::Reverse(w.minutes)));
    Ok((out, bad.contains(&true)))
}
#[derive(Clone, Serialize, Debug, PartialEq, Eq)]
pub struct Day {
    pub day: String,
    pub totals: Totals,
}
pub fn days(db: &Connection) -> Result<Vec<Day>> {
    calendar(db, "%Y-%m-%d")
}
pub fn months(db: &Connection) -> Result<Vec<Day>> {
    calendar(db, "%Y-%m")
}
fn calendar(db: &Connection, pattern: &str) -> Result<Vec<Day>> {
    let mut stmt=db.prepare("SELECT sum(calls),sum(inp),sum(cache),sum(writes),sum(outp),sum(reasoning),sum(cost),sum(unpriced),sum(mirrors),sum(disputed),sum(owner_conflict),sum(price_conflict),sum(time_conflict),sum(unassigned),sum(no_period),strftime(?,CAST(name AS INTEGER)*3600,'unixepoch','+8 hours') AS day FROM buckets WHERE kind='hour' GROUP BY day ORDER BY day DESC")?;
    Ok(stmt
        .query_map([pattern], |r| {
            Ok(Day {
                day: r.get(15)?,
                totals: Totals::read(r)?,
            })
        })?
        .collect::<rusqlite::Result<Vec<_>>>()?)
}
#[derive(Clone, Serialize, Debug, PartialEq, Eq)]
pub struct Group {
    pub key: String,
    pub totals: Totals,
    pub raw_windows: usize,
}
pub fn grouped(db: &Connection, kind: &str) -> Result<Vec<Group>> {
    let mut stmt=db.prepare("SELECT calls,inp,cache,writes,outp,reasoning,cost,unpriced,mirrors,disputed,owner_conflict,price_conflict,time_conflict,unassigned,no_period,name FROM buckets WHERE kind=? ORDER BY calls DESC,name")?;
    Ok(stmt
        .query_map([kind], |r| {
            Ok(Group {
                key: r.get(15)?,
                totals: Totals::read(r)?,
                raw_windows: usize::from(kind == "period"),
            })
        })?
        .collect::<rusqlite::Result<Vec<_>>>()?)
}

impl Totals {
    pub(crate) fn add(&mut self, other: &Self) -> Result<()> {
        macro_rules! fields {($($f:ident),*)=>{$(
       self.$f=self.$f.checked_add(other.$f).ok_or_else(||anyhow::anyhow!("周期汇总溢出"))?;
    )*};}
        fields!(
            calls,
            input,
            cache,
            write,
            output,
            reasoning,
            nano_usd,
            unpriced,
            mirrors,
            disputed,
            owner_conflict,
            price_conflict,
            time_conflict,
            unassigned,
            no_period,
            tokens,
            net,
            uncached
        );
        Ok(())
    }
}
/// Keep exact raw windows in the database. Derive groups when requested,
/// anchored at their earliest reset. Do not chain a sequence of small drifts.
/// Anonymous groups are local plan buckets and never identify an account.
pub fn periods(db: &Connection) -> Result<Vec<Group>> {
    let rows = grouped(db, "period")?;
    let mut ranges = Vec::with_capacity(rows.len());
    for g in rows {
        let fields = g.key.split('|').collect::<Vec<_>>();
        ensure!(fields.len() == 4, "额度窗口格式损坏");
        let reset = fields[2].parse::<i64>()?;
        ranges.push((
            (
                fields[0].to_owned(),
                fields[1].to_owned(),
                fields[3].to_owned(),
            ),
            reset,
            g,
        ));
    }
    ranges.sort_unstable_by(|a, b| (&a.0, a.1).cmp(&(&b.0, b.1)));
    let mut end = db.prepare("SELECT max(ts) FROM entries WHERE period=?")?;
    let mut merged: Vec<(_, i64, Group)> = Vec::new();
    for (scope, reset, g) in ranges {
        if let Some((prior, anchor, total)) = merged.last_mut()
            && scope == *prior
            && reset - *anchor <= 30
            && end.query_row([&g.key], |r| r.get::<_, i64>(0))? < *anchor * 1000
        {
            total.totals.add(&g.totals)?;
            total.raw_windows += 1;
            continue;
        }
        merged.push((scope, reset, g));
    }
    merged.sort_by_key(|a| std::cmp::Reverse(a.1));
    Ok(merged.into_iter().map(|(_, _, g)| g).collect())
}

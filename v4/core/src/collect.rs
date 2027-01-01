use crate::{
    files::{self, Position, Source, Stamp},
    model::{CONFLICT_ACCOUNT, Context as ParseContext, Event},
    parser, store,
};
use anyhow::{Context, Result, ensure};
use rusqlite::{Connection, params};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;

#[derive(Default, Serialize, Deserialize)]
pub struct Cursor {
    pub position: Position,
    ctx: ParseContext,
    pending: Option<u64>,
    pub requests: u64,
    pub missing_id: u64,
    pub invalid: u64,
    pub oversized: u64,
    pub meters: u64,
    pub bad_meter: u64,
    pub samples: u64,
}
pub struct Prior {
    pub src: i64,
    pub stamp: Stamp,
    pub cursor: Cursor,
    pub archived: bool,
}
pub fn inventory(db: &Connection) -> Result<HashMap<String, Prior>> {
    let mut sources = HashMap::new();
    let mut stmt = db.prepare("SELECT src,name,stamp,cursor,archived FROM sources")?;
    let mut rows = stmt.query([])?;
    while let Some(row) = rows.next()? {
        let stamp = serde_json::from_str(row.get_ref(2)?.as_str()?)?;
        let cursor = serde_json::from_str(row.get_ref(3)?.as_str()?)?;
        sources.insert(
            row.get(1)?,
            Prior {
                src: row.get(0)?,
                stamp,
                cursor,
                archived: row.get(4)?,
            },
        );
    }
    Ok(sources)
}

struct Writer<'a> {
    src: i64,
    cursor: Cursor,
    copy: rusqlite::CachedStatement<'a>,
    mark_meter: rusqlite::CachedStatement<'a>,
    observe: rusqlite::CachedStatement<'a>,
    assign: rusqlite::CachedStatement<'a>,
    mark: rusqlite::CachedStatement<'a>,
    mark_pending: rusqlite::CachedStatement<'a>,
    incremental: bool,
}
impl<'a> Writer<'a> {
    fn new(db: &'a Connection, src: i64, cursor: Cursor, incremental: bool) -> Result<Self> {
        Ok(Self {
            src,
            cursor,
            incremental,
            copy: db
                .prepare_cached("INSERT INTO copies(src,pos,rid,ts,request) VALUES(?,?,?,?,?)")?,
            mark_meter: db.prepare_cached("INSERT OR IGNORE INTO meter_changes VALUES(?)")?,
            observe: db.prepare_cached("INSERT INTO observations VALUES(?,?,?,?,?,?,?,?,?)")?,
            assign: db.prepare_cached(
                "UPDATE copies SET meter=? WHERE src=? AND pos=? AND ts BETWEEN ? AND ?",
            )?,
            mark: db.prepare_cached("INSERT OR IGNORE INTO dirty VALUES(?)")?,
            mark_pending: db.prepare_cached(
                "INSERT OR IGNORE INTO dirty SELECT rid FROM copies WHERE src=? AND pos=?",
            )?,
        })
    }
    fn line(&mut self, pos: u64, line: &[u8], oversize: bool) -> Result<()> {
        let c = &mut self.cursor;
        if oversize {
            if !parser::ignorable_prefix(line) {
                c.oversized += 1;
                c.pending = None;
                c.ctx = ParseContext {
                    model: "unknown".into(),
                    tier: "unknown".into(),
                    ..Default::default()
                };
            }
            return Ok(());
        }
        match parser::parse(line, &mut c.ctx) {
            Event::Skip => {}
            Event::Boundary => {
                c.pending = None;
            }
            Event::Usage(u) => {
                self.copy.execute(params![
                    self.src,
                    pos,
                    u.id,
                    u.ts,
                    serde_json::to_string(&u)?
                ])?;
                if self.incremental {
                    self.mark.execute([&u.id])?;
                }
                // Only the immediately preceding completion may own a meter.
                // An intervening completion may have used a different account.
                c.pending = Some(pos);
                c.requests += 1;
            }
            Event::Invalid => {
                c.invalid += 1;
                c.pending = None;
            }
            Event::MissingId => {
                c.missing_id += 1;
                c.pending = None;
            }
            Event::InvalidMeter => {
                c.bad_meter += 1;
                c.pending = None;
            }
            Event::Meter(windows) => {
                c.meters += 1;
                if windows.iter().any(|w| w.account == CONFLICT_ACCOUNT) {
                    // Keep the contradictory evidence for deduplication, but
                    // neither account can claim the reading as an observation.
                    c.bad_meter += 1;
                } else {
                    if self.incremental
                        && let Some(w) = windows.first()
                    {
                        self.mark_meter.execute([w.ts])?;
                    }
                    for (slot, w) in windows.iter().enumerate() {
                        self.observe.execute(params![
                            self.src, pos, slot, w.ts, w.plan, w.minutes, w.reset, w.used,
                            w.account
                        ])?;
                        c.samples += 1;
                    }
                }
                // The next meter is a hard boundary even if it does not carry quota.
                // The pending offset survives a restart between a request and its meter.
                if let (Some(start), Some(w)) = (c.pending.take(), windows.first()) {
                    // A reading which predates its request is historical only.
                    let assigned = self.assign.execute(params![
                        serde_json::to_string(&windows)?,
                        self.src,
                        start,
                        w.ts.saturating_sub(180_000),
                        w.ts
                    ])?;
                    if assigned != 0 && self.incremental && start < c.position.offset {
                        self.mark_pending.execute(params![self.src, start])?;
                    }
                }
            }
        }
        Ok(())
    }
}
pub fn process(
    db: &Connection,
    file: &Source,
    old: Option<Prior>,
    incremental: bool,
    force_replay: bool,
    mut active: impl FnMut() -> bool,
) -> Result<(i64, Cursor, u64)> {
    let previous = old.as_ref().map(|v| v.src);
    if let Some(v) = old {
        if !force_replay && !file.compressed && file.stamp.len > v.stamp.len {
            let pos = v.cursor.position.clone();
            let mut writer = Writer::new(db, v.src, v.cursor, incremental)?;
            if let Some(next) = files::read_audited_cancellable(
                file,
                Some(&pos),
                |p, l, o| writer.line(p, l, o),
                |idx, h| block(db, v.src, idx, h),
                &mut active,
            )? {
                writer.cursor.position = next;
                save(db, file, v.src, &writer.cursor)?;
                return Ok((v.src, writer.cursor, file.stamp.len - v.stamp.len));
            }
        }
        store::withdraw(db, v.src, incremental)?;
    }
    db.execute(
        "INSERT INTO sources(src,name,archived,stamp,cursor) VALUES(?,?,?,'','')",
        params![previous, file.id, file.archive],
    )?;
    let src = db.last_insert_rowid();
    let mut writer = Writer::new(db, src, Cursor::default(), incremental)?;
    writer.cursor.position = files::read_audited_cancellable(
        file,
        None,
        |p, l, o| writer.line(p, l, o),
        |idx, h| block(db, src, idx, h),
        active,
    )?
    .context("完整重读失败")?;
    save(db, file, src, &writer.cursor)?;
    Ok((src, writer.cursor, file.stamp.len))
}
fn block(db: &Connection, src: i64, idx: u64, hash: &[u8]) -> Result<()> {
    db.prepare_cached("INSERT OR REPLACE INTO blocks VALUES(?,?,?)")?
        .execute(params![src, idx, hash])?;
    Ok(())
}
fn save(db: &Connection, file: &Source, src: i64, c: &Cursor) -> Result<()> {
    ensure!(
        db.execute(
            "UPDATE sources SET stamp=?,cursor=? WHERE src=?",
            params![
                serde_json::to_string(&file.stamp)?,
                serde_json::to_string(c)?,
                src
            ]
        )? == 1,
        "来源丢失"
    );
    Ok(())
}

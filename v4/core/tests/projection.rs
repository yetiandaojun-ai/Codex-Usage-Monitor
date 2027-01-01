//! Synthetic JSONL through the public ledger and projection APIs. All times
//! except resets are milliseconds. The online readings are test inputs.
use anyhow::Result;
use chrono::DateTime;
use codex_meter::{
    Engine,
    model::{Limit, key},
    predict::Basis,
    projection::Projection,
};
use rusqlite::Connection;
use serde_json::json;
use std::{
    fs::{self, OpenOptions},
    io::Write,
    path::PathBuf,
};
use tempfile::TempDir;

const START: i64 = 1_800_000_000_000;
const STEP: i64 = 45_000;
const END: i64 = START + 8 * STEP;

struct Case(TempDir);

impl Case {
    fn new() -> Result<Self> {
        let case = Self(tempfile::tempdir()?);
        fs::create_dir_all(case.0.path().join("home/sessions"))?;
        Ok(case)
    }
    fn log(&self, name: &str) -> PathBuf {
        self.0
            .path()
            .join("home/sessions")
            .join(format!("{name}.jsonl"))
    }
    fn db(&self) -> PathBuf {
        self.0.path().join("ledger.sqlite")
    }
    fn open(&self) -> Result<Engine> {
        Engine::open(&self.0.path().join("home"), &self.db())
    }
}

#[derive(Clone, Copy)]
struct Series {
    account: &'static str,
    short: i64,
    week: i64,
    tokens: i64,
}

const A: Series = Series {
    account: "A",
    short: START / 1000 + 3_600,
    week: START / 1000 + 86_400,
    tokens: 100,
};

impl Series {
    fn limits(self, i: i64) -> [Limit; 2] {
        let window = |minutes, reset, used| Limit {
            ts: START + i * STEP,
            account: key(self.account),
            plan: "pro".into(),
            minutes,
            reset,
            used,
        };
        [
            window(300, self.short, 20.0 + i as f64),
            window(10080, self.week, 40.0 + i as f64 / 2.0),
        ]
    }
    fn request(self, i: i64) -> String {
        // The request is in the preceding second, just before its meter.
        let ts = DateTime::from_timestamp_millis(START + i * STEP - 5).unwrap();
        format!(
            "{}\n",
            json!({
                "type": "token_usage_record", "timestamp": ts.to_rfc3339(),
                "payload": {"response_id": format!("{}-{i}", self.account),
                    "model": "gpt-6.3-astra", "usage": {"input_tokens": self.tokens - 10,
                        "cached_input_tokens": 30, "output_tokens": 10, "reasoning_output_tokens": 5}}
            })
        )
    }
    fn meter(self, i: i64) -> String {
        let [short, week] = self.limits(i);
        let ts = DateTime::from_timestamp_millis(short.ts).unwrap();
        let slot = |w: Limit| {
            json!({
                "window_minutes": w.minutes, "resets_at": w.reset, "used_percent": w.used
            })
        };
        format!(
            "{}\n",
            json!({
                "type": "event_msg", "timestamp": ts.to_rfc3339(),
                "payload": {"type": "token_count", "rate_limits": {
                    "limit_id": "codex", "plan_type": "PRO", "account_id": self.account,
                    "primary": slot(week), "secondary": slot(short)
                }}
            })
        )
    }
    fn records(self, indices: impl Iterator<Item = i64>) -> String {
        indices.map(|i| self.request(i) + &self.meter(i)).collect()
    }
}

// The first reading already includes request 0. During the next six minutes,
// 800 tokens move 20 -> 28 and 40 -> 44. 72/8 = 9 and 56/4 = 14 spans remain.
fn assert_estimates(p: &[Projection], series: Series, tokens: i64) {
    assert_eq!(p.len(), 2);
    for (i, points, spans) in [(0, 8.0, 9), (1, 4.0, 14)] {
        assert_eq!(p[i].effective, series.limits(8)[i]);
        let f = &p[i].forecast;
        let basis = Basis {
            start: START,
            end: END,
            calls: 8,
            tokens,
            points,
        };
        assert_eq!(f.basis.as_ref(), Some(&basis));
        assert_eq!(f.pace_basis.as_ref(), Some(&basis));
        assert_eq!(f.remaining, Some(tokens * spans));
        assert_eq!(f.exhaust_ms, Some(END + 360_000 * spans));
    }
}

fn assert_paused(p: &Projection) {
    assert_eq!(p.effective, p.official);
    assert_eq!((p.forecast.remaining, p.forecast.exhaust_ms), (None, None));
    assert!(!p.forecast.tokens_reason.is_empty() && !p.forecast.pace_reason.is_empty());
}

#[test]
fn reset_tolerance_does_not_extend_the_short_window_before_its_start() -> Result<()> {
    let c = Case::new()?;
    // The first request is 5 ms before the local 5h cycle starts. Its meter is
    // exactly on the boundary. A 1s online reset offset must not admit it.
    let local = Series {
        short: START / 1000 + 300 * 60,
        ..A
    };
    let online = Series {
        short: local.short - 1,
        ..local
    };
    fs::write(c.log("a"), local.records(0..=8))?;
    let mut e = c.open()?;
    let rev = e.refresh(false)?.revision;
    let p = e.projections(rev, &online.limits(8), END)?;
    let short = p[0].forecast.basis.as_ref().unwrap();
    assert_eq!(
        (short.start, short.calls, short.tokens),
        (START + STEP, 7, 700)
    );
    assert_eq!(p[0].forecast.remaining, None);
    assert_eq!(p[1].forecast.remaining, Some(11_200));
    Ok(())
}

#[test]
fn duplicate_online_readings_must_agree_and_mixed_accounts_are_invalid() -> Result<()> {
    let c = Case::new()?;
    fs::write(c.log("a"), A.records(0..=8))?;
    let mut e = c.open()?;
    let rev = e.refresh(false)?.revision;
    let online = A.limits(8);
    let mut mixed = online.clone();
    mixed[1].account = key("B");
    assert!(e.projections(rev, &mixed, END).is_err());
    assert_estimates(&e.projections(rev, &online, END)?, A, 800);
    let mut change = online.clone();
    change[0].used += 0.5;
    change[1].reset += 1;
    for p in e.projections(rev, &change, END)? {
        assert_paused(&p);
    }
    // The contradiction must not replace either stored reading.
    assert_estimates(&e.projections(rev, &online, END)?, A, 800);
    Ok(())
}

#[test]
fn distinct_responses_at_one_timestamp_count_once_each() -> Result<()> {
    let c = Case::new()?;
    let extra = A.request(4).replace("\"A-4\"", "\"other-id\"") + &A.meter(4);
    fs::write(c.log("a"), A.records(0..=8) + &extra)?;
    fs::write(c.log("mirror"), extra)?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    assert_eq!((s.totals.calls, s.totals.mirrors), (10, 1));
    let p = e.projections(s.revision, &A.limits(8), END)?;
    for (i, remaining) in [(0, 8_100), (1, 12_600)] {
        let f = &p[i].forecast;
        let basis = f.basis.as_ref().unwrap();
        assert_eq!((basis.calls, basis.tokens), (9, 900));
        assert_eq!(f.remaining, Some(remaining));
    }
    Ok(())
}

#[test]
fn same_plan_distinct_resets_and_same_second_mirrors() -> Result<()> {
    let c = Case::new()?;
    let b = Series {
        account: "B",
        short: A.short + 31,
        week: A.week - 31,
        tokens: 200,
    };
    fs::write(c.log("a"), A.records(0..=8))?;
    fs::write(c.log("mirror"), A.records(0..=8))?;
    fs::write(c.log("b"), b.records(0..=8))?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    assert_eq!((s.totals.calls, s.totals.mirrors), (18, 9));
    let accounts = e.accounts()?;
    for series in [A, b] {
        let id = key(series.account);
        let group = accounts.iter().find(|a| a.key == id).unwrap();
        assert_eq!(group.totals.tokens, 9 * series.tokens);
        let p = e.projections(s.revision, &series.limits(8), END)?;
        assert_estimates(&p, series, 8 * series.tokens);
        assert!(p.iter().all(|x| !x.inferred));
    }
    // B now overlaps A's weekly reset only. Do not lose the independent 5h result.
    fs::write(
        c.log("b"),
        Series {
            week: A.week + 30,
            ..b
        }
        .records(0..=8),
    )?;
    let revision = e.refresh(false)?.revision;
    let p = e.projections(revision, &A.limits(8), END)?;
    assert_eq!(p[0].forecast.remaining, Some(7_200));
    assert_paused(&p[1]);
    Ok(())
}

#[test]
fn anonymous_matches_are_provisional_and_shared_online_anchors_stop_estimates() -> Result<()> {
    let c = Case::new()?;
    let anonymous = Series { account: "", ..A };
    fs::write(c.log("local"), anonymous.records(0..=8))?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    assert_eq!(s.totals.unassigned, 9);
    let p = e.projections(s.revision, &A.limits(8), END)?;
    assert_estimates(&p, A, 800);
    assert!(p.iter().all(|x| x.inferred));
    let b = Series { account: "B", ..A };
    for series in [b, A] {
        let p = e.projections(s.revision, &series.limits(8), END)?;
        for x in &p {
            assert_paused(x);
        }
    }
    drop(e);
    let mut e = c.open()?;
    let replay = e.refresh(true)?;
    for x in e.projections(replay.revision, &A.limits(8), END)? {
        assert_paused(&x);
    }
    assert!(e.accounts()?.is_empty());
    assert_eq!(e.check()?.totals, s.totals);
    Ok(())
}

#[test]
fn late_meter_after_restart_cannot_attach_across_files_or_stale_revisions() -> Result<()> {
    let c = Case::new()?;
    fs::write(c.log("a"), A.records(0..=7) + &A.request(8))?;
    fs::write(c.log("unrelated"), A.meter(8))?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    let online = A.limits(7);
    for p in e.projections(s.revision, &online, END)? {
        assert_eq!(p.effective.ts, END - STEP);
        assert_eq!(p.forecast.basis.unwrap().calls, 7);
        assert_eq!(p.forecast.remaining, None);
    }
    drop(e);
    OpenOptions::new()
        .append(true)
        .open(c.log("a"))?
        .write_all(A.meter(8).as_bytes())?;
    let mut e = c.open()?;
    let updated = e.refresh(false)?;
    let b = Series { account: "B", ..A };
    assert!(e.projections(s.revision, &b.limits(8), END).is_err());
    let p = e.projections(updated.revision, &online, END)?;
    assert_estimates(&p, A, 800);
    for i in 0..2 {
        assert_eq!(p[i].official, online[i]);
    }
    let replay = e.refresh(true)?;
    assert_estimates(&e.projections(replay.revision, &online, END)?, A, 800);
    Ok(())
}

#[test]
fn conflicts_withdrawals_and_replacements_recompute_both_windows() -> Result<()> {
    let c = Case::new()?;
    fs::write(c.log("base"), A.records(0..=7))?;
    fs::write(c.log("last"), A.records(8..=8))?;
    let mut e = c.open()?;
    let online = A.limits(8);
    let s = e.refresh(false)?;
    assert_estimates(&e.projections(s.revision, &online, END)?, A, 800);
    let replacement = Series { tokens: 250, ..A };
    fs::write(c.log("correction"), replacement.records(8..=8))?;
    let s = e.refresh(false)?;
    assert_eq!(s.totals.disputed, 1);
    for p in e.projections(s.revision, &online, END)? {
        assert_eq!(p.forecast.remaining, None);
        assert_eq!(p.forecast.basis.unwrap().tokens, 700);
    }
    fs::remove_file(c.log("last"))?;
    let s = e.refresh(false)?;
    assert_eq!(s.totals.disputed, 0);
    assert_estimates(&e.projections(s.revision, &online, END)?, A, 950);
    fs::remove_file(c.log("correction"))?;
    let s = e.refresh(false)?;
    for p in e.projections(s.revision, &online, END)? {
        assert_eq!(p.forecast.remaining, None);
        assert_eq!(p.forecast.basis.unwrap().calls, 7);
    }
    Ok(())
}

#[test]
fn stale_future_expired_and_superseded_online_readings() -> Result<()> {
    let c = Case::new()?;
    let series = Series {
        short: END / 1000 + 1,
        ..A
    };
    fs::write(c.log("a"), series.records(0..=8))?;
    let mut e = c.open()?;
    let rev = e.refresh(false)?.revision;
    let online = series.limits(8);
    assert!(e.projections(rev, &online, END - 1).is_err());
    assert!(e.projections(rev, &online, END + 600_000).is_err());
    assert_estimates(&e.projections(rev, &online, END)?, series, 800);
    for p in e.projections(rev, &series.limits(7), END)? {
        assert_paused(&p);
    }
    let p = e.projections(rev, &online, END + 1000)?;
    assert_paused(&p[0]);
    assert_eq!(p[1].forecast.remaining, Some(11_200));
    assert_eq!(p[1].forecast.exhaust_ms, Some(END + 5_040_000));
    Ok(())
}

#[test]
fn clock_rollback_barrier_survives_restart_and_full_replay() -> Result<()> {
    let c = Case::new()?;
    fs::write(c.log("a"), A.records(0..=8))?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    assert_estimates(&e.projections(s.revision, &A.limits(8), END)?, A, 800);
    // Change only the synthetic ledger's clock watermark, never the host clock.
    let db = Connection::open(c.db())?;
    db.execute("UPDATE meta SET v='9999999999999' WHERE k='time_max'", [])?;
    let s = e.refresh(false)?;
    assert!(s.clock_regressed);
    for p in e.projections(s.revision, &A.limits(8), END)? {
        assert_paused(&p);
    }
    drop(e);
    db.execute("UPDATE meta SET v='0' WHERE k='time_max'", [])?;
    let mut e = c.open()?;
    let s = e.refresh(true)?;
    assert!(!s.clock_regressed);
    for p in e.projections(s.revision, &A.limits(8), END)? {
        assert_paused(&p);
    }
    Ok(())
}

//! Synthetic completions and meters through the ledger and session reader.
//! All offsets and resets here use seconds. Each request precedes its meter by 5 ms.
use anyhow::Result;
use chrono::DateTime;
use codex_meter::{
    Engine, Snapshot,
    model::key,
    sessions::{self, Report, Row},
};
use rusqlite::Connection;
use serde_json::json;
use std::{fs, path::PathBuf, sync::atomic::AtomicBool};
use tempfile::TempDir;

const START: i64 = 1_800_000_000;
const WEEK: i64 = 10_080;
const SHORT: i64 = 300;

struct Case(TempDir);

impl Case {
    fn new() -> Result<Self> {
        let c = Self(tempfile::tempdir()?);
        fs::create_dir_all(c.home().join("sessions"))?;
        Ok(c)
    }
    fn home(&self) -> PathBuf {
        self.0.path().join("home")
    }
    fn log(&self, name: &str) -> PathBuf {
        self.home().join("sessions").join(format!("{name}.jsonl"))
    }
    fn db(&self) -> PathBuf {
        self.0.path().join("ledger.sqlite")
    }
    fn open(&self) -> Result<Engine> {
        Engine::open(&self.home(), &self.db())
    }
    fn read(&self, s: &Snapshot) -> Result<Report> {
        let report = sessions::read(
            &self.home(),
            &self.db(),
            &s.profile,
            s.revision,
            &AtomicBool::new(false),
        )?;
        assert_eq!(report.revision, s.revision);
        for rows in [&report.grouped, &report.separate] {
            assert_eq!(
                rows.iter().map(|r| r.totals.calls).sum::<i64>(),
                s.totals.calls
            );
            assert_eq!(
                rows.iter().map(|r| r.totals.tokens).sum::<i64>(),
                s.totals.tokens
            );
            assert_eq!(
                rows.iter().map(|r| r.totals.nano_usd).sum::<i64>(),
                s.totals.nano_usd
            );
            assert_eq!(
                rows.iter().map(|r| r.totals.unpriced).sum::<i64>(),
                s.totals.unpriced
            );
        }
        Ok(report)
    }
    fn scan(&self) -> Result<Report> {
        self.read(&self.open()?.refresh(false)?)
    }
}

#[derive(Clone, Copy)]
struct Sample {
    account: &'static str,
    model: &'static str,
    units: i64,
    week_end: i64,
    short_end: i64,
}

const A: Sample = Sample {
    account: "owner-A",
    model: "gpt-6.2-sol",
    units: 1,
    week_end: START + 86_400,
    short_end: START + 3_600,
};
const EXPENSIVE: Sample = Sample {
    model: "gpt-6.3-astra",
    ..A
};

impl Sample {
    fn request(self, thread: &str, sec: i64) -> String {
        let ts = DateTime::from_timestamp_millis((START + sec) * 1000 - 5).unwrap();
        let n = self.units;
        format!(
            "{}\n",
            json!({
                "type":"token_usage_record","timestamp":ts.to_rfc3339(),
                "payload":{"thread_id":thread,"response_id":format!("{thread}-{sec}"),
                    "model":self.model,"usage":{"input_tokens":90*n,"cached_input_tokens":30*n,
                    "cache_write_input_tokens":10*n,"output_tokens":10*n,"reasoning_output_tokens":5*n}}
            })
        )
    }
    fn meter(self, sec: i64, week: i64, short: i64) -> String {
        let ts = DateTime::from_timestamp(START + sec, 0).unwrap();
        format!(
            "{}\n",
            json!({
                "type":"event_msg","timestamp":ts.to_rfc3339(),
                "payload":{"type":"token_count","rate_limits":{
                    "limit_id":"codex","plan_type":"PRO","account_id":self.account,
                    "primary":{"window_minutes":WEEK,"resets_at":self.week_end,"used_percent":week},
                    "secondary":{"window_minutes":SHORT,"resets_at":self.short_end,"used_percent":short}
                }}
            })
        )
    }
    fn pair(self, thread: &str, sec: i64, week: i64, short: i64) -> String {
        self.request(thread, sec) + &self.meter(sec, week, short)
    }
}

fn row<'a>(rows: &'a [Row], thread: &str) -> &'a Row {
    let id = u128::from_str_radix(&key(thread), 16).unwrap();
    rows.iter()
        .find(|r| r.id == id)
        .unwrap_or_else(|| panic!("missing {thread}: {rows:?}"))
}

#[track_caller]
fn check(r: &Row, minutes: i64, points: f64, covered: i64) {
    let s = r.share(minutes);
    assert_eq!(s.covered, covered, "{} ({minutes} min)", r.name);
    assert!(
        (s.points - points).abs() < 1e-10,
        "{} ({minutes} min): {s:?}, expected {points}",
        r.name
    );
    if covered == 0 {
        assert_eq!(r.count(minutes), 0);
    }
}

#[test]
fn concurrent_flat_then_rising_readings_use_api_value_once_per_response() -> Result<()> {
    let c = Case::new()?;
    fs::write(
        c.log("alpha"),
        A.pair("alpha", 0, 10, 40) + &A.pair("alpha", 20, 10, 41),
    )?;
    let b = EXPENSIVE.pair("beta", 40, 11, 41);
    fs::write(c.log("beta"), &b)?;
    fs::write(c.log("mirror"), b)?;
    let s = c.open()?.refresh(false)?;
    assert_eq!((s.totals.calls, s.totals.mirrors), (3, 1));
    let p = c.read(&s)?;
    assert_eq!(p.durations, [WEEK, SHORT]);
    assert_eq!(p.separate.len(), 2);
    let a = row(&p.separate, "alpha");
    let b = row(&p.separate, "beta");
    // 50*2000 + 30*100 + 10*2500 + 10*10000 = 228000 nanodollars.
    // Astra costs four times as much for the same 100 tokens. The initial
    // completion is in the baseline, so it must not enter either denominator.
    assert_eq!((a.totals.tokens, a.totals.nano_usd), (200, 456_000));
    assert_eq!((b.totals.tokens, b.totals.nano_usd), (100, 912_000));
    assert_eq!(
        (a.totals.input, a.totals.cache, a.totals.write),
        (180, 60, 20)
    );
    assert_eq!(
        (
            a.totals.output,
            a.totals.reasoning,
            a.totals.net,
            a.totals.uncached
        ),
        (20, 10, 140, 120)
    );
    check(a, WEEK, 0.2, 1);
    check(b, WEEK, 0.8, 1);
    assert!(!a.share(WEEK).by_tokens && !b.share(WEEK).by_tokens);
    assert!(!a.share(WEEK).anonymous && !b.share(WEEK).anonymous);
    check(a, SHORT, 1.0, 1);
    check(b, SHORT, 0.0, 0);
    Ok(())
}

#[test]
fn one_missing_price_switches_the_whole_interval_to_tokens() -> Result<()> {
    let c = Case::new()?;
    let local = Sample { account: "", ..A };
    let unpriced = Sample {
        model: "no-rate",
        units: 3,
        ..local
    };
    fs::write(
        c.log("a"),
        local.pair("a", 0, 10, 40) + &local.pair("a", 10, 10, 41),
    )?;
    fs::write(c.log("b"), unpriced.pair("b", 20, 11, 41))?;
    let p = c.scan()?;
    let a = row(&p.separate, "a");
    let b = row(&p.separate, "b");
    assert_eq!(
        (b.totals.tokens, b.totals.unpriced, b.totals.nano_usd),
        (300, 1, 0)
    );
    check(a, WEEK, 0.25, 1);
    check(b, WEEK, 0.75, 1);
    for r in [a, b] {
        assert!(r.share(WEEK).anonymous && r.share(WEEK).by_tokens);
    }
    check(a, SHORT, 1.0, 1);
    assert!(!a.share(SHORT).by_tokens);
    Ok(())
}

#[test]
fn weekly_and_five_hour_resets_split_only_their_own_cycles() -> Result<()> {
    let c = Case::new()?;
    let old = Sample {
        week_end: START + 15,
        short_end: START + 35,
        ..A
    };
    let next = Sample {
        week_end: old.week_end + WEEK * 60,
        ..old
    };
    let both = Sample {
        short_end: old.short_end + SHORT * 60,
        ..next
    };
    fs::write(
        c.log("s"),
        old.pair("s", 0, 5, 10)
            + &old.pair("s", 10, 7, 10)
            + &next.pair("s", 20, 30, 11)
            + &next.pair("s", 30, 31, 12)
            + &both.pair("s", 40, 32, 50)
            + &both.pair("s", 50, 32, 53),
    )?;
    let p = c.scan()?;
    let r = row(&p.separate, "s");
    assert_eq!((r.count(WEEK), r.count(SHORT)), (2, 2));
    // Weekly 5->7, 30->32. Short 10->12 (including a flat sample), 50->53.
    check(r, WEEK, 4.0, 3);
    check(r, SHORT, 5.0, 4);
    for (k, v) in &r.cycles {
        let expected = match k.reset {
            x if x == old.week_end => (WEEK, 2.0, 1),
            x if x == next.week_end => (WEEK, 2.0, 2),
            x if x == old.short_end => (SHORT, 2.0, 3),
            x if x == both.short_end => (SHORT, 3.0, 1),
            _ => panic!("unexpected reset {k:?}"),
        };
        assert_eq!((k.minutes, v.points, v.covered), expected);
    }
    Ok(())
}

#[test]
fn long_idle_gap_discards_pending_flat_requests_but_keeps_later_steps() -> Result<()> {
    let c = Case::new()?;
    fs::write(
        c.log("early"),
        A.pair("early", 0, 10, 10) + &A.pair("early", 20, 10, 10),
    )?;
    fs::write(
        c.log("late"),
        A.pair("late", 621, 50, 40) + &A.pair("late", 630, 52, 40) + &A.pair("late", 1230, 53, 41),
    )?;
    let p = c.scan()?;
    let early = row(&p.separate, "early");
    let late = row(&p.separate, "late");
    assert!(early.cycles.is_empty());
    assert_eq!(early.totals.tokens, 200);
    // 601 seconds is a break. Exactly 600 seconds is still continuous.
    check(late, WEEK, 3.0, 2);
    check(late, SHORT, 1.0, 2);
    Ok(())
}

#[test]
fn one_session_can_switch_accounts_even_with_identical_plans_and_resets() -> Result<()> {
    let c = Case::new()?;
    let b = Sample {
        account: "owner-B",
        ..A
    };
    fs::write(
        c.log("s"),
        A.pair("s", 0, 5, 30)
            + &b.pair("s", 10, 80, 15)
            + &A.pair("s", 20, 6, 32)
            + &b.pair("s", 30, 83, 16),
    )?;
    let p = c.scan()?;
    let r = row(&p.separate, "s");
    assert_eq!((r.count(WEEK), r.count(SHORT)), (2, 2));
    check(r, WEEK, 4.0, 2);
    check(r, SHORT, 3.0, 2);

    // An intervening anonymous completion cannot be assigned to either owner.
    let unknown = Sample { account: "", ..A };
    fs::write(c.log("unknown"), unknown.pair("unknown", 15, 81, 16))?;
    let p = c.scan()?;
    assert_eq!(p.separate.len(), 2);
    assert!(p.separate.iter().all(|r| r.cycles.is_empty()));
    Ok(())
}

#[test]
fn meter_correction_does_not_bill_the_rebound_twice() -> Result<()> {
    let c = Case::new()?;
    // A one-point rounding dip and recovery add no quota. A larger correction
    // starts a fresh baseline at 2. The next point is attributable again.
    let records: String = [10, 11, 10, 11, 12, 2, 3]
        .into_iter()
        .enumerate()
        .map(|(i, used)| A.pair("s", i as i64 * 10, used, 20))
        .collect();
    fs::write(c.log("s"), records)?;
    let p = c.scan()?;
    let r = row(&p.separate, "s");
    assert_eq!(r.totals.calls, 7);
    check(r, WEEK, 3.0, 4);
    check(r, SHORT, 0.0, 0);
    Ok(())
}

#[test]
fn unmetered_usage_remains_visible_and_breaks_only_the_affected_step() -> Result<()> {
    let c = Case::new()?;
    fs::write(c.log("bare"), A.request("bare", 10) + &A.request("", 15))?;
    let p = c.scan()?;
    assert!(p.durations.is_empty());
    assert_eq!(p.separate.len(), 2);
    for r in &p.separate {
        assert_eq!(
            (r.totals.calls, r.totals.tokens, r.totals.nano_usd),
            (1, 100, 228_000)
        );
        assert!(r.cycles.is_empty());
        check(r, WEEK, 0.0, 0);
    }
    assert!(p.separate.iter().any(|r| r.id == 0));
    fs::write(
        c.log("s"),
        A.pair("s", 0, 10, 5) + &A.pair("s", 20, 14, 6) + &A.pair("s", 30, 15, 8),
    )?;
    let p = c.scan()?;
    let r = row(&p.separate, "s");
    check(r, WEEK, 1.0, 1);
    check(r, SHORT, 2.0, 1);
    check(row(&p.separate, "bare"), WEEK, 0.0, 0);
    Ok(())
}

#[test]
fn grouped_totals_follow_spawn_edges_and_current_local_titles() -> Result<()> {
    let c = Case::new()?;
    let state = c.home().join("state_5.sqlite");
    Connection::open(&state)?.execute_batch("
        CREATE TABLE threads(id, title, agent_nickname, agent_path, forked_from_id);
        INSERT INTO threads VALUES ('main','原始标题',NULL,'/root',NULL),
            ('child','auto','助手','/root/a',NULL),
            ('leaf',NULL,NULL,'/root/a/b',NULL),
            ('fork','分支',NULL,'/root','main');
        CREATE TABLE thread_spawn_edges(parent_thread_id, child_thread_id, status);
        INSERT INTO thread_spawn_edges VALUES ('main','child','completed'),('child','leaf','running');
    ")?;
    let state_before = fs::read(&state)?;
    let index = c.home().join("session_index.jsonl");
    fs::write(
        &index,
        json!({"id":"main","thread_name":"  会话\n标题  "}).to_string(),
    )?;
    fs::write(
        c.log("threads"),
        A.pair("main", 0, 10, 5)
            + &A.pair("child", 10, 10, 6)
            + &EXPENSIVE.pair("leaf", 20, 11, 7)
            + &A.pair("fork", 30, 13, 8),
    )?;
    let s = c.open()?.refresh(false)?;
    let p = c.read(&s)?;
    assert_eq!((p.grouped.len(), p.separate.len()), (2, 4));
    let root = row(&p.grouped, "main");
    assert_eq!(root.name, "会话 标题");
    assert_eq!(
        (
            root.children,
            root.totals.calls,
            root.totals.tokens,
            root.totals.nano_usd
        ),
        (2, 3, 300, 1_368_000)
    );
    assert_eq!(
        (root.first, root.last),
        (START * 1000 - 5, (START + 20) * 1000 - 5)
    );
    assert!(!root.child);
    check(root, WEEK, 1.0, 2);
    check(root, SHORT, 2.0, 2);
    check(row(&p.grouped, "fork"), WEEK, 2.0, 1);
    let child = row(&p.separate, "child");
    let leaf = row(&p.separate, "leaf");
    assert!(child.child && leaf.child);
    assert_eq!((child.name.as_str(), leaf.name.as_str()), ("助手", "b"));
    check(child, WEEK, 0.2, 1);
    check(leaf, WEEK, 0.8, 1);
    check(row(&p.separate, "main"), WEEK, 0.0, 0);

    // Renaming a thread updates the next read without a ledger rebuild.
    fs::write(
        index,
        json!({"id":"main","thread_name":"新名字"}).to_string(),
    )?;
    assert_eq!(row(&c.read(&s)?.grouped, "main").name, "新名字");
    assert_eq!(fs::read(state)?, state_before);
    Ok(())
}

#[test]
fn late_insert_dispute_and_withdrawal_recompute_a_previous_split() -> Result<()> {
    let c = Case::new()?;
    fs::write(
        c.log("a"),
        A.pair("a", 0, 10, 10) + &A.pair("a", 20, 11, 11),
    )?;
    let mut e = c.open()?;
    let old = e.refresh(false)?;
    check(row(&c.read(&old)?.separate, "a"), WEEK, 1.0, 1);
    fs::write(c.log("b"), EXPENSIVE.pair("b", 10, 10, 10))?;
    let inserted = e.refresh(false)?;
    assert!(c.read(&old).is_err());
    let split = |s: &Snapshot| -> Result<()> {
        let p = c.read(s)?;
        check(row(&p.separate, "a"), WEEK, 0.2, 1);
        check(row(&p.separate, "b"), WEEK, 0.8, 1);
        Ok(())
    };
    split(&inserted)?;
    let conflict = Sample {
        units: 2,
        ..EXPENSIVE
    };
    fs::write(c.log("conflict"), conflict.pair("b", 10, 10, 10))?;
    let disputed = e.refresh(false)?;
    assert_eq!((disputed.totals.disputed, disputed.totals.calls), (1, 2));
    let p = c.read(&disputed)?;
    assert_eq!(p.separate.len(), 1);
    check(row(&p.separate, "a"), WEEK, 0.0, 0);
    fs::remove_file(c.log("conflict"))?;
    split(&e.refresh(false)?)?;
    drop(e);
    let mut e = c.open()?;
    split(&e.refresh(true)?)?;
    fs::remove_file(c.log("b"))?;
    let restored = e.refresh(false)?;
    assert_eq!(restored.totals, old.totals);
    let p = c.read(&restored)?;
    assert_eq!(p.separate.len(), 1);
    check(row(&p.separate, "a"), WEEK, 1.0, 1);
    Ok(())
}

#[test]
fn simultaneous_completions_share_one_step_and_conflicts_are_window_local() -> Result<()> {
    let c = Case::new()?;
    fs::write(
        c.log("a"),
        A.pair("a", 0, 10, 10) + &A.pair("a", 10, 11, 12),
    )?;
    fs::write(c.log("b"), A.pair("b", 10, 11, 12))?;
    let mut e = c.open()?;
    for conflict in [false, true, false] {
        if conflict {
            // An unpaired, same-millisecond meter disputes the short reading only.
            fs::write(c.log("conflict"), A.meter(10, 11, 13))?;
        } else if c.log("conflict").exists() {
            fs::remove_file(c.log("conflict"))?;
        }
        let p = c.read(&e.refresh(false)?)?;
        assert_eq!(p.separate.len(), 2);
        for r in &p.separate {
            check(r, WEEK, 0.5, 1);
            if conflict {
                check(r, SHORT, 0.0, 0);
            } else {
                check(r, SHORT, 1.0, 1);
            }
        }
    }
    Ok(())
}

#[test]
fn a_missing_week_does_not_transfer_its_share_to_the_next_session() -> Result<()> {
    let c = Case::new()?;
    let mut only_short: serde_json::Value = serde_json::from_str(&A.meter(10, 10, 6))?;
    only_short["payload"]["rate_limits"]["primary"] = serde_json::Value::Null;
    let recorded = A.pair("first", 0, 10, 5)
        + &A.request("only-short", 10)
        + &format!("{only_short}\n")
        + &A.pair("last", 20, 11, 7);
    fs::write(c.log("mix"), recorded)?;
    let report = c.scan()?;
    check(row(&report.separate, "last"), WEEK, 0.0, 0);
    check(row(&report.separate, "last"), SHORT, 1.0, 1);
    check(row(&report.separate, "only-short"), SHORT, 1.0, 1);
    Ok(())
}

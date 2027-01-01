//! Beta 2 regressions B04-B09 and R02. Only synthetic logs, online readings
//! and a temporary ledger are used. Reset times are in seconds, all others in ms.
use anyhow::Result;
use chrono::DateTime;
use codex_meter::{
    Engine,
    model::{Limit, key},
    predict::Basis,
    projection::Projection,
};
use serde_json::json;
use std::fs;
use tempfile::TempDir;

const START: i64 = 1_800_000_000_000;
const STEP: i64 = 45_000;
const END: i64 = START + 8 * STEP;
const SHORT_RESET: i64 = START / 1000 + 3600;
const WEEK_RESET: i64 = START / 1000 + 86400;

struct Case(TempDir);

impl Case {
    fn new() -> Result<Self> {
        let case = Self(tempfile::tempdir()?);
        fs::create_dir_all(case.0.path().join("home/sessions"))?;
        Ok(case)
    }
    fn log(&self, name: &str, contents: &str) -> Result<()> {
        let dir = self.0.path().join("home/sessions");
        fs::write(dir.join(format!("{name}.jsonl")), contents)?;
        Ok(())
    }
    fn open(&self) -> Result<Engine> {
        let dir = self.0.path();
        Engine::open(&dir.join("home"), &dir.join("ledger.sqlite"))
    }
}

#[derive(Clone, Copy)]
struct Reading {
    id: i64,
    account: &'static str,
    ts: i64,
    short_reset: i64,
    short: f64,
    week: f64,
    tokens: i64,
}

fn reading(id: i64) -> Reading {
    Reading {
        id,
        account: "A",
        ts: START + id * STEP,
        short_reset: SHORT_RESET,
        short: 20.0 + id as f64,
        week: 40.0 + id as f64 / 2.0,
        tokens: 100,
    }
}

fn timestamp(ms: i64) -> String {
    DateTime::from_timestamp_millis(ms).unwrap().to_rfc3339()
}

impl Reading {
    fn online(self) -> [Limit; 2] {
        let slot = |minutes, reset, used| Limit {
            ts: self.ts,
            account: key(self.account),
            plan: "pro".into(),
            minutes,
            reset,
            used,
        };
        [
            slot(300, self.short_reset, self.short),
            slot(10080, WEEK_RESET, self.week),
        ]
    }
    fn request(self) -> String {
        // The matching meter follows the request by 5 ms, even across an anchor.
        let request = json!({
            "type": "token_usage_record", "timestamp": timestamp(self.ts - 5),
            "payload": {
                "response_id": format!("{}-{}", self.account, self.id),
                "model": "gpt-6.3-astra",
                "usage": {"input_tokens": self.tokens - 10, "cached_input_tokens": 30,
                    "output_tokens": 10, "reasoning_output_tokens": 5}
            }
        });
        format!("{request}\n")
    }
    fn meter(self, short_first: bool) -> String {
        let slot = |minutes: i64, reset: i64, used: f64| json!({"window_minutes": minutes, "resets_at": reset, "used_percent": used});
        let short = slot(300, self.short_reset, self.short);
        let week = slot(10080, WEEK_RESET, self.week);
        let (primary, secondary) = if short_first {
            (short, week)
        } else {
            (week, short)
        };
        let meter = json!({
            "type": "event_msg", "timestamp": timestamp(self.ts),
            "payload": {"type": "token_count", "rate_limits": {
                "limit_id": "codex", "plan_type": "PRO", "account_id": self.account,
                "primary": primary, "secondary": secondary
            }}
        });
        format!("{meter}\n")
    }
    fn pair(self) -> String {
        self.request() + &self.meter(false)
    }
}

fn through(last: i64) -> String {
    (0..=last).map(|i| reading(i).pair()).collect()
}

fn paused(p: &Projection, online: &Limit) {
    assert_eq!(&p.official, online);
    assert_eq!(&p.effective, online);
    assert_eq!((p.forecast.remaining, p.forecast.exhaust_ms), (None, None));
    assert!(!p.forecast.tokens_reason.is_empty() && !p.forecast.pace_reason.is_empty());
}

#[test]
fn b04_mirroring_4097_requests_keeps_the_whole_forecast() -> Result<()> {
    let c = Case::new()?;
    // Keep both windows valid throughout. The second half uses twice as many
    // tokens per point, so truncating the first half changes the estimate.
    let mut base = String::new();
    for i in 0..=4096 {
        let fraction = i as f64 / 4096.0;
        base += &Reading {
            ts: START + i * (END - START) / 4096,
            short: 20.0 + 8.0 * fraction,
            week: 40.0 + 4.0 * fraction,
            tokens: if i <= 2048 { 100 } else { 200 },
            ..reading(i)
        }
        .pair();
    }
    let online = reading(8).online();
    let mut e = c.open()?;
    for (name, mirrors) in [("base", 0), ("mirror", 4097)] {
        c.log(name, &base)?;
        let s = e.refresh(false)?;
        assert_eq!(
            (s.totals.calls, s.totals.tokens, s.totals.mirrors),
            (4097, 614_500, mirrors)
        );
        let p = e.projections(s.revision, &online, END)?;
        for (index, points, factor) in [(0, 8.0, 9), (1, 4.0, 14)] {
            let f = &p[index].forecast;
            let basis = Basis {
                start: START,
                end: END,
                calls: 4096,
                tokens: 614_400,
                points,
            };
            assert_eq!(p[index].effective, online[index]);
            assert_eq!(f.basis.as_ref(), Some(&basis));
            assert_eq!(f.pace_basis.as_ref(), Some(&basis));
            assert_eq!(f.remaining, Some(614_400 * factor));
            assert_eq!(f.exhaust_ms, Some(END + (END - START) * factor));
        }
    }
    Ok(())
}

#[test]
fn b04_copies_cannot_hide_another_account_from_anonymous_matching() -> Result<()> {
    let c = Case::new()?;
    let other = Reading {
        account: "B",
        ..reading(0)
    };
    let anon = Reading {
        account: "",
        short: 98.0,
        week: 98.0,
        ..reading(8)
    };
    let online = reading(7).online();
    let mut e = c.open()?;
    for repeat in [1, 8192] {
        let rows = other.pair() + &reading(1).pair().repeat(repeat) + &anon.pair();
        c.log("all", &rows)?;
        let s = e.refresh(false)?;
        assert_eq!((s.totals.calls, s.totals.mirrors), (3, repeat as i64 - 1));
        let p = e.projections(s.revision, &online, END)?;
        for i in 0..2 {
            paused(&p[i], &online[i]);
            assert!(!p[i].inferred);
        }
    }
    Ok(())
}

#[test]
fn b05_pre_anchor_completion_cannot_supply_the_eighth_request() -> Result<()> {
    let c = Case::new()?;
    // Request 0 at -5 ms, online anchor at -1 ms, paired meter at 0 ms.
    let [mut q, _] = reading(0).online();
    q.ts -= 1;
    let mut e = c.open()?;
    for last in [7, 8] {
        c.log("sample", &through(last))?;
        let s = e.refresh(false)?;
        assert_eq!(s.totals.calls, last + 1);
        let p = e.projections(s.revision, std::slice::from_ref(&q), reading(last).ts)?;
        let f = &p[0].forecast;
        if last == 7 {
            assert_eq!(f.remaining, None);
            assert!(!f.tokens_reason.is_empty());
        } else {
            assert_eq!(f.remaining, Some(7200));
        }
        for b in f.basis.iter().chain(&f.pace_basis) {
            assert_eq!((b.calls, b.tokens), (last, last * 100));
        }
    }
    Ok(())
}

#[test]
fn b06_endpoint_correction_cannot_combine_an_earlier_peak_with_later_tokens() -> Result<()> {
    let c = Case::new()?;
    let mut samples = vec![reading(0)];
    for i in 1..=7 {
        samples.push(Reading {
            ts: START + i * 17_000,
            short: 20.0 + (i * 3 / 7) as f64,
            ..reading(i)
        });
    }
    samples.push(Reading {
        ts: START + 300_000,
        short: 22.0,
        ..reading(8)
    });
    let rows: String = samples[1..].iter().map(|r| r.pair()).collect();
    c.log("sample", &rows)?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    let [q, _] = reading(0).online();
    let p = e.projections(s.revision, &[q], START + 300_000)?;
    let f = &p[0].forecast;
    // 23% at 119 s has seven requests. 22% at 300 s moved only two points.
    assert_eq!(f.remaining, None);
    let observed = |ts| samples.iter().find(|r| r.ts == ts).unwrap();
    assert_eq!(p[0].effective.used, observed(p[0].effective.ts).short);
    for b in f.basis.iter().chain(&f.pace_basis) {
        let (start, end) = (observed(b.start), observed(b.end));
        assert_eq!(b.points, end.short - start.short);
        assert_eq!(
            (b.calls, b.tokens),
            (end.id - start.id, (end.id - start.id) * 100)
        );
    }
    Ok(())
}

#[test]
fn b07_simultaneous_conflicts_are_order_independent_and_window_specific() -> Result<()> {
    let anchor = Reading {
        short: 90.0,
        ..reading(0)
    }
    .online();
    let prefix: String = (1..=6)
        .map(|i| {
            Reading {
                short: 90.0 + i as f64,
                ts: START + i * 40_000,
                ..reading(i)
            }
            .pair()
        })
        .collect();
    // Two distinct completions. The weekly observations agree exactly.
    let first = Reading {
        ts: START + 300_000,
        short: 98.0,
        week: 44.0,
        ..reading(7)
    };
    for (last_used, skew, reverse, split) in [
        (98.0, 0, false, false), // control: both estimates are possible
        (10.0, 0, false, false),
        (10.0, 0, true, false),
        (10.0, 0, false, true),
        (10.0, 0, true, true),
        (10.0, 1, false, false),
    ] {
        let c = Case::new()?;
        let last = Reading {
            id: 8,
            ts: first.ts + skew,
            short: last_used,
            ..first
        };
        let (a, b) = if reverse {
            (last, first)
        } else {
            (first, last)
        };
        let mut rows = prefix.clone() + &a.pair();
        if split {
            c.log("b", &b.pair())?;
        } else {
            rows += &b.pair();
        }
        c.log("a", &rows)?;
        let mut e = c.open()?;
        let s = e.refresh(false)?;
        assert_eq!(s.totals.calls, 8);
        let p = e.projections(s.revision, &anchor, last.ts)?;
        if last_used == first.short {
            assert!(!s.ambiguous_meter);
            assert_eq!(p[0].forecast.remaining, Some(200));
            assert_eq!(p[0].effective.used, 98.0);
        } else {
            if skew == 0 {
                assert!(s.ambiguous_meter, "reverse={reverse} split={split}");
            }
            paused(&p[0], &anchor[0]);
        }
        assert_eq!(p[1].effective, last.online()[1]);
        assert_eq!(p[1].forecast.remaining, Some(11_200));
        assert_eq!(p[1].forecast.basis.as_ref().unwrap().calls, 8);
    }
    Ok(())
}

// The disputed eighth completion must be absent even if a seven-request
// history can still supply a valid pace. A full pause is also acceptable.
fn excludes_eighth(p: &Projection, online: &Limit) {
    assert_eq!(&p.official, online);
    assert_eq!(&p.effective, online);
    let f = &p.forecast;
    assert_eq!(f.remaining, None);
    assert!(!f.tokens_reason.is_empty());
    for b in f.basis.iter().chain(&f.pace_basis) {
        assert!(
            b.calls <= 7 && b.tokens <= 700 && b.end <= online.ts,
            "{b:?}"
        );
    }
    if f.exhaust_ms.is_some() {
        assert!(f.pace_basis.is_some());
    }
}

#[test]
fn b08_conflicting_mirrors_do_not_become_safe_after_an_unlinked_meter() -> Result<()> {
    let online = reading(7).online();
    let low = reading(8);
    let high = Reading { short: 98.0, ..low };
    for reverse in [false, true] {
        for short_first in [false, true] {
            let c = Case::new()?;
            let (a, b) = if reverse { (high, low) } else { (low, high) };
            c.log("a", &(through(7) + &a.pair()))?;
            c.log("b", &(b.request() + &b.meter(short_first)))?;
            let mut e = c.open()?;
            for settled in [false, true] {
                if settled {
                    let newer = Reading {
                        short: 98.0,
                        ..reading(9)
                    };
                    c.log("after", &newer.meter(false))?;
                }
                let s = e.refresh(false)?;
                assert_eq!((s.totals.calls, s.totals.mirrors), (9, 1));
                assert_eq!(s.ambiguous_meter, !settled);
                let now = if settled { END + STEP } else { END };
                let p = e.projections(s.revision, &online, now)?;
                excludes_eighth(&p[0], &online[0]);
            }
        }
    }
    Ok(())
}

#[test]
fn b09_matching_week_cannot_hide_conflicting_short_resets_for_one_response() -> Result<()> {
    let c = Case::new()?;
    c.log("base", &through(8))?;
    let mirror = Reading {
        short_reset: SHORT_RESET + 31,
        ..reading(8)
    };
    c.log("mirror", &mirror.pair())?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    assert_eq!((s.totals.calls, s.totals.mirrors), (9, 1));
    let online = reading(7).online();
    let p = e.projections(s.revision, &online, END)?;
    excludes_eighth(&p[0], &online[0]);
    Ok(())
}

#[test]
fn b09_anonymous_week_requires_a_compatible_short_window_in_either_order() -> Result<()> {
    let c = Case::new()?;
    let anon = Reading {
        account: "",
        short_reset: SHORT_RESET + 31,
        week: 98.0,
        ..reading(8)
    };
    c.log("anonymous", &anon.pair())?;
    c.log("newer", &reading(9).meter(false))?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    assert_eq!(s.totals.unassigned, 1);
    assert!(!s.ambiguous_meter);
    let mut online = reading(7).online();
    for week in [1, 0] {
        let p = e.projections(s.revision, &online, END + STEP)?;
        assert_eq!(p[week].official.used, 43.5);
        paused(&p[week], &online[week]);
        assert!(!p[week].inferred);
        online.reverse();
    }
    Ok(())
}

#[test]
fn r02_rewinding_now_without_refresh_cannot_revive_an_older_forecast() -> Result<()> {
    let c = Case::new()?;
    c.log("all", &through(9))?;
    let mut e = c.open()?;
    let rev = e.refresh(false)?.revision;
    let [mut newer, _] = reading(9).online();
    newer.used = 10.0;
    e.projections(rev, &[newer], END + STEP)?;
    let online = reading(8).online();
    // Only the argument to projections moves. No refresh or host clock change.
    for now in [END + STEP, END] {
        let p = e.projections(rev, &online, now)?;
        paused(&p[0], &online[0]);
    }
    drop(e);
    let p = c.open()?.projections(rev, &online, END)?;
    paused(&p[0], &online[0]);
    Ok(())
}

#[test]
fn unpaired_same_millisecond_can_veto_and_withdraw_without_rejecting_week() -> Result<()> {
    let c = Case::new()?;
    let anchor = reading(7).online();
    c.log("source", &through(8))?;
    let mut engine = c.open()?;
    let s = engine.refresh(false)?;
    assert_eq!(
        engine.projections(s.revision, &anchor, END)?[0]
            .forecast
            .remaining,
        Some(7200)
    );
    let extra = Reading {
        short: 98.,
        ..reading(8)
    };
    c.log("standalone", &extra.meter(false))?;
    for deep in [false, true] {
        let s = engine.refresh(deep)?;
        assert!(s.ambiguous_meter);
        assert_eq!(s.last_observed.len(), 1);
        assert_eq!(s.last_observed[0].minutes, 10080);
        let output = engine.projections(s.revision, &anchor, END)?;
        paused(&output[0], &anchor[0]);
        assert_eq!(output[1].forecast.remaining, Some(11200));
    }
    c.log("standalone", "\n")?;
    let s = engine.refresh(false)?;
    assert_eq!(
        engine.projections(s.revision, &anchor, END)?[0]
            .forecast
            .remaining,
        Some(7200)
    );
    Ok(())
}

#[test]
fn short_reset_passing_does_not_admit_conflicting_anonymous_week() -> Result<()> {
    let c = Case::new()?;
    let short_reset = END / 1000 + 1;
    let online = Reading {
        short_reset,
        ..reading(7)
    }
    .online();
    c.log(
        "a",
        &Reading {
            account: "",
            short_reset: short_reset + 31,
            week: 98.,
            ..reading(8)
        }
        .pair(),
    )?;
    let mut e = c.open()?;
    let s = e.refresh(false)?;
    for now in [END, END + 2000] {
        let result = e.projections(s.revision, &online, now)?;
        paused(&result[1], &online[1]);
    }
    Ok(())
}

//! Synthetic requests through the parser, mirror fold and committed ledger.
use anyhow::Result;
use codex_meter::{
    Engine,
    model::{Context, Event, Limit, Usage, key},
    parser::parse,
    pricing::Pricing,
    resolve::Resolver,
};
use serde_json::{Value, json};
use std::fs;
use tempfile::TempDir;

const TS: &str = "2026-01-01T00:00:00.123Z";
const RESET: i64 = 1_767_226_100;

fn request(id: &str, ts: &str, mut details: Value) -> Value {
    details["input_tokens"] = json!(90);
    details["output_tokens"] = json!(10);
    json!({"timestamp":ts, "type":"token_usage_record",
        "payload":{"response_id":id,"model":"gpt-6.3-astra","usage":details}})
}

fn ledger(events: &[Value]) -> Result<(TempDir, Engine)> {
    let dir = tempfile::tempdir()?;
    let home = dir.path().join("home");
    fs::create_dir_all(home.join("sessions"))?;
    let log: String = events.iter().map(|e| format!("{e}\n")).collect();
    fs::write(home.join("sessions/example.jsonl"), log)?;
    let db = Engine::open(&home, &dir.path().join("ledger.sqlite"))?;
    Ok((dir, db))
}

fn meter(outer: &str, inner: &str, a: f64, b: f64) -> Value {
    let slot = |used| json!({"window_minutes":300,"resets_at":RESET,"used_percent":used});
    json!({"timestamp":TS, "type":"event_msg","payload":{"type":"token_count",
        "account_id":outer,"rate_limits":{"account_id":inner,"plan_type":"Pro",
            "primary":slot(a), "secondary":slot(b)}}})
}

fn parsed(event: Value) -> Event {
    parse(event.to_string().as_bytes(), &mut Context::default())
}

#[test]
fn both_explicit_account_ids_must_agree() -> Result<()> {
    for (outer, inner) in [("A", "B"), ("B", "A"), ("A", "A")] {
        let (_dir, mut db) = ledger(&[request("r", TS, json!({})), meter(outer, inner, 20., 20.)])?;
        let snap = db.refresh(false)?;
        let groups = db.accounts()?;
        let online = Limit {
            ts: 1_767_225_600_122,
            plan: "pro".into(),
            minutes: 300,
            reset: RESET,
            account: key("A"),
            used: 15.,
        };
        let result = db.projections(snap.revision, std::slice::from_ref(&online), online.ts + 1)?;
        assert_eq!((snap.totals.calls, snap.totals.tokens), (1, 100));
        if outer != inner {
            assert_eq!((snap.totals.owner_conflict, snap.totals.unassigned), (1, 1));
            assert!(groups.is_empty() && db.periods()?.is_empty());
            assert!(snap.last_observed.is_empty());
            assert_eq!(snap.coverage.bad_meter, 1);
            assert_eq!(result[0].effective, online);
            assert!(!result[0].inferred);
        } else {
            assert_eq!(snap.totals.owner_conflict, 0);
            assert_eq!(groups[0].key, key("A"));
            assert_eq!(snap.last_observed.len(), 1);
            assert_eq!(result[0].effective.used, 20.);
        }
        assert_eq!(db.check()?.totals, snap.totals);
    }
    Ok(())
}

#[test]
fn missing_details_merge_in_either_order_but_explicit_zero_votes() -> Result<()> {
    for reversed in [false, true] {
        let mut events = vec![
            request(
                "ok",
                TS,
                json!({"cached_input_tokens":null,"cache_write_input_tokens":8}),
            ),
            request(
                "ok",
                TS,
                json!({"input_tokens_details":{"cached_tokens":30},
                                       "output_tokens_details":{"reasoning_tokens":6}}),
            ),
            request("ok", TS, json!({})),
        ];
        for detail in [
            "cached_input_tokens",
            "cache_write_input_tokens",
            "reasoning_output_tokens",
        ] {
            for n in [0, 1] {
                events.push(request(detail, TS, json!({(detail): n})));
            }
            events.push(request(detail, TS, json!({})));
        }
        // Each individual copy fits its input, but the combined detail does not.
        events.push(request(
            "overflow",
            TS,
            json!({"cache_write_input_tokens":61}),
        ));
        events.push(request("overflow", TS, json!({"cached_input_tokens":30})));
        if reversed {
            events.reverse();
        }
        let (_dir, mut db) = ledger(&events)?;
        let totals = db.refresh(false)?.totals;
        assert_eq!((totals.calls, totals.tokens, totals.disputed), (1, 100, 4));
        assert_eq!(
            (totals.cache, totals.write, totals.reasoning, totals.net),
            (30, 8, 6, 70)
        );
        assert_eq!(db.days()?[0].totals.tokens, 100);
        assert_eq!(db.check()?.totals, totals);
        assert_eq!(db.refresh(true)?.totals, totals);
    }
    Ok(())
}

#[test]
fn old_copy_json_and_a_known_zero_keep_their_values() -> Result<()> {
    let Event::Usage(mut usage) = parsed(request("known", TS, json!({"cached_input_tokens":0})))
    else {
        panic!()
    };
    let mut old = serde_json::to_value(&usage)?;
    old.as_object_mut().unwrap().remove("missing_details");
    usage.missing_details = 0;
    assert_eq!(serde_json::from_value::<Usage>(old)?, usage);
    Ok(())
}

#[test]
fn conflicting_timestamps_compare_actual_charges() -> Result<()> {
    let before = "2027-03-01T07:59:59.999Z";
    let after = "2027-03-01T08:00:00.000Z";
    let priced = |id, ts, tier| {
        json!({"type":"token_usage_record", "timestamp":ts,
        "payload":{"model":"gpt-6.2-astra","service_tier":tier,"response_id":id,
            "usage":{"input_tokens":100000,"output_tokens":0}}})
    };
    for times in [[before, after], [after, before]] {
        let events: Vec<_> = times
            .into_iter()
            .flat_map(|t| {
                [
                    priced("changed", t, "ultrafast"),
                    priced("same", t, "standard"),
                ]
            })
            .collect();
        let (_dir, mut db) = ledger(&events)?;
        let t = db.refresh(false)?.totals;
        assert_eq!((t.calls, t.tokens, t.time_conflict), (2, 200000, 2));
        assert_eq!(
            (t.price_conflict, t.unpriced, t.nano_usd),
            (1, 1, 800_000_000)
        );
        assert_eq!(db.check()?.totals, t);
    }
    let pricing = Pricing::bundled()?;
    let at = 1_803_888_000_000;
    let mut usage = Usage {
        model: "gpt-6.2-astra".into(),
        tier: "ultrafast".into(),
        ts: at - 2,
        ..Default::default()
    };
    assert_eq!(pricing.quote_span(&usage, at), (Some(0), false));
    usage.input = 1;
    assert_eq!(pricing.quote_span(&usage, at - 1), (Some(24000), false));
    assert_eq!(pricing.quote_span(&usage, at), (None, true));
    usage.model = "unknown".into();
    assert_eq!(pricing.quote_span(&usage, at), (None, false));
    Ok(())
}

#[test]
fn beijing_calendar_isolated_at_the_last_millisecond() -> Result<()> {
    let (_dir, mut db) = ledger(&[
        request("normal", TS, json!({})),
        request("good", "9999-12-31T15:59:59.999Z", json!({})),
        request("bad", "9999-12-31T16:00:00.000Z", json!({})),
        request("bad-zone", "9999-12-31T23:00:00.001+07:00", json!({})),
        request("first", "0000-01-01T00:00:00.000+08:00", json!({})),
        request("too-early", "0000-01-01T00:00:59.999+08:01", json!({})),
    ])?;
    let snap = db.refresh(false)?;
    assert_eq!((snap.totals.calls, snap.coverage.invalid), (3, 3));
    let days = db.days()?;
    let months = db.months()?;
    assert_eq!((days.len(), months.len()), (3, 3));
    assert_eq!(days[0].day, "9999-12-31");
    assert_eq!(months[0].day, "9999-12");
    assert_eq!(days[2].day, "0000-01-01");
    assert_eq!(months[2].day, "0000-01");
    assert_eq!(db.check()?.totals, snap.totals);
    Ok(())
}

#[test]
fn duplicate_slots_preserve_same_millisecond_disagreement() -> Result<()> {
    for (a, b) in [(20., 20.), (98., 10.), (10., 98.), (20., 20.001)] {
        let req = request("r", TS, json!({}));
        let reading = meter("A", "A", a, b);
        let (_dir, mut db) = ledger(&[req.clone(), reading.clone()])?;
        let snap = db.refresh(false)?;
        assert_eq!(snap.ambiguous_meter, a != b);
        let Event::Usage(u) = parsed(req) else {
            panic!()
        };
        let Event::Meter(rows) = parsed(reading) else {
            panic!()
        };
        let mut resolver = Resolver::new();
        resolver.push(u, rows);
        let v = resolver.finish();
        assert!(!v.owner_conflict);
        assert_eq!(v.windows.len(), 1);
        assert_eq!(v.windows[0].reading_conflict, a != b);
    }
    Ok(())
}

#[test]
fn two_durations_resolve_their_own_reset_and_reading_conflicts() {
    let Event::Usage(u) = parsed(request("r", TS, json!({}))) else {
        panic!()
    };
    let window = |minutes, shift, ms, used| Limit {
        minutes,
        reset: RESET + shift,
        ts: u.ts + ms,
        used,
        account: key("A"),
        plan: "pro".into(),
    };
    for (bad, good) in [(300, 10080), (10080, 300)] {
        for drift in [30, 31] {
            let mut copies = vec![
                vec![window(bad, 0, 1, 20.), window(good, 0, 2, 21.)],
                vec![window(good, 0, 1, 20.), window(bad, 15, 2, 21.)],
                vec![window(bad, drift, 2, 21.1)],
            ];
            for _ in 0..2 {
                copies.reverse();
                let mut resolver = Resolver::new();
                for slots in &copies {
                    resolver.push(u.clone(), slots.clone());
                }
                let v = resolver.finish();
                assert_eq!(v.windows.len(), 2);
                assert!(!v.owner_conflict);
                assert_eq!(v.usage.unwrap().account, key("A"));
                let peer = v.windows.iter().find(|w| w.limit.minutes == good).unwrap();
                assert!(!peer.reading_conflict && !peer.reset_conflict);
                assert_eq!((peer.limit.ts, peer.limit.used), (u.ts + 1, 20.));
                let slot = v.windows.iter().find(|w| w.limit.minutes == bad).unwrap();
                assert!(slot.reading_conflict);
                assert_eq!(slot.reset_conflict, drift > 30);
                assert_eq!((slot.limit.reset, slot.last_reset), (RESET, RESET + drift));
                if drift > 30 {
                    assert_eq!(v.window.unwrap().minutes, good);
                }
            }
        }
    }
}

#[test]
fn mirror_readings_detect_middle_ties_and_retreats_with_bounded_storage() {
    let Event::Usage(u) = parsed(request("r", TS, json!({}))) else {
        panic!()
    };
    let resolve = |observations: &[(i64, f64)]| {
        let mut resolver = Resolver::new();
        for &(ms, used) in observations {
            resolver.push(
                u.clone(),
                vec![Limit {
                    ts: u.ts + ms,
                    minutes: 300,
                    reset: RESET,
                    used,
                    ..Default::default()
                }],
            );
        }
        resolver.finish()
    };
    for (mut samples, conflict) in [
        (vec![(3, 22.), (1, 20.), (2, 21.), (2, 21.1)], true),
        (vec![(1, 20.), (2, 19.), (3, 21.)], false),
        (vec![(1, 20.), (2, 18.99), (3, 21.)], true),
        (vec![(1, 20.); 8193], false),
        ((1..=17).map(|ms| (ms, ms as f64)).collect(), true),
    ] {
        let verdict = resolve(&samples);
        samples.reverse();
        assert_eq!(verdict, resolve(&samples));
        let row = &verdict.windows[0];
        assert_eq!(row.reading_conflict, conflict);
        assert_eq!(row.limit.ts, u.ts + 1);
        assert!(!row.reset_conflict && !verdict.owner_conflict);
    }
}

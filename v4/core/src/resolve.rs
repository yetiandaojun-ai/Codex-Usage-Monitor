//! Fold the copies of one stable response ID, in any order. Storage owns the
//! original records. Only bounded summaries of the two meter slots survive.
use crate::model::{CONFLICT_ACCOUNT, Limit, Usage};
use std::mem::take;

#[derive(Debug, PartialEq)]
pub struct ResolvedWindow {
    /// Earliest reading and the lower end of the observed reset range.
    pub limit: Limit,
    pub last_reset: i64,
    pub reset_conflict: bool,
    pub reading_conflict: bool,
}

#[derive(Debug, Default, PartialEq)]
pub struct Verdict {
    pub usage: Option<Usage>,
    /// Canonical period for accounting. Forecasts must inspect windows instead.
    pub window: Option<Limit>,
    pub windows: Vec<ResolvedWindow>,
    pub latest_ts: i64,
    pub price_conflict: bool,
    pub owner_conflict: bool,
    pub time_conflict: bool,
}

#[derive(Default)]
pub struct Resolver {
    usage: Option<Usage>,
    session_ts: i64,
    latest_ts: i64,
    counts_conflict: bool,
    model_conflict: bool,
    tier_conflict: bool,
    creator_conflict: bool,
    owner_conflict: bool,
    windows: Windows,
}

// Fill a gap and report disagreement between known values. The caller latches
// disagreements so that a third copy can never vote away an earlier conflict.
fn disagrees(current: &mut String, incoming: String) -> bool {
    if current.is_empty() {
        *current = incoming;
        false
    } else {
        !incoming.is_empty() && *current != incoming
    }
}

fn merge_counts(current: &mut Usage, incoming: &Usage) -> bool {
    let mut conflict = current.input != incoming.input || current.output != incoming.output;
    for (flag, field, value) in [
        (Usage::CACHE_MISSING, &mut current.cache, incoming.cache),
        (Usage::WRITE_MISSING, &mut current.write, incoming.write),
        (
            Usage::REASONING_MISSING,
            &mut current.reasoning,
            incoming.reasoning,
        ),
    ] {
        if incoming.missing_details & flag != 0 {
            continue;
        }
        if current.missing_details & flag != 0 {
            *field = value;
            current.missing_details &= !flag;
        } else {
            conflict |= *field != value;
        }
    }
    // Two individually valid partial copies can over-allocate the input.
    conflict || i128::from(current.write) + i128::from(current.cache) > i128::from(current.input)
}

impl Resolver {
    pub fn new() -> Self {
        Self::default()
    }

    /// Supply only the snapshot associated with this copy by the collector.
    pub fn push(&mut self, mut u: Usage, observed: Vec<Limit>) {
        // Preserve absence until all copies have been checked. Pricing treats
        // an absent tier as standard only after resolution.
        match u.tier.as_str() {
            "auto" | "default" => u.tier = "standard".into(),
            "priority" => u.tier = "fast".into(),
            _ => {}
        }
        let ts = u.ts;
        let current = if let Some(current) = self.usage.as_mut() {
            debug_assert_eq!(current.id, u.id);
            self.counts_conflict |= merge_counts(current, &u);
            self.latest_ts = self.latest_ts.max(ts);
            current.ts = current.ts.min(ts);
            // The earliest nonempty session wins, then the smaller stable ID.
            // Missing session data on an earlier copy must not change this key.
            if !u.session.is_empty()
                && (current.session.is_empty()
                    || (ts, &u.session) < (self.session_ts, &current.session))
            {
                current.session = u.session;
                self.session_ts = ts;
            }
            self.model_conflict |= disagrees(&mut current.model, u.model);
            self.tier_conflict |= disagrees(&mut current.tier, u.tier);
            self.creator_conflict |= disagrees(&mut current.creator, u.creator);
            self.owner_conflict |= disagrees(&mut current.account, u.account);
            current
        } else {
            self.session_ts = ts;
            self.latest_ts = ts;
            self.usage.insert(u)
        };
        for mut w in observed {
            if !covers(&w, ts) {
                continue;
            }
            if w.account == CONFLICT_ACCOUNT {
                self.owner_conflict = true;
                continue;
            }
            // Every eligible slot can contradict ownership, even if a weekly
            // slot outranks it. Neither plan nor creator identifies a person.
            self.owner_conflict |= disagrees(&mut current.account, take(&mut w.account));
            self.owner_conflict |= disagrees(&mut self.windows.plan, take(&mut w.plan));
            self.windows.observe(w);
        }
    }

    pub fn finish(self) -> Verdict {
        let Some(mut u) = self.usage else {
            return Verdict::default();
        };
        let windows = self.windows.finish(u.ts);
        let preferred = windows.iter().position(|w| !w.reset_conflict);
        let owner_conflict = self.owner_conflict || (!windows.is_empty() && preferred.is_none());
        let mut result = Verdict {
            price_conflict: self.model_conflict || self.tier_conflict,
            latest_ts: self.latest_ts,
            time_conflict: self.latest_ts != u.ts,
            owner_conflict,
            ..Default::default()
        };
        if self.counts_conflict {
            return result;
        }
        if self.model_conflict {
            u.model = "unknown".into();
        }
        if self.tier_conflict {
            u.tier = "unknown".into();
        }
        if self.creator_conflict {
            u.creator.clear();
        }
        if owner_conflict {
            u.account.clear();
        }
        if !self.owner_conflict {
            result.windows = windows;
            for w in &mut result.windows {
                w.limit.account.clone_from(&u.account);
            }
            result.window = preferred.map(|i| result.windows[i].limit.clone());
        }
        result.usage = Some(u);
        result
    }
}

const WEEK: i64 = 7 * 24 * 60;
const RESET_DRIFT_SECONDS: u64 = 30;

// Boundaries are exact even for pre-epoch milliseconds. Use wider arithmetic
// to avoid wrapping if an out-of-range cached value reaches the resolver.
fn start_ms(w: &Limit) -> i128 {
    (i128::from(w.reset) - i128::from(w.minutes) * 60) * 1000
}

fn covers(w: &Limit, ts: i64) -> bool {
    w.minutes > 0
        && (0.0..=100.0).contains(&w.used)
        && (start_ms(w)..i128::from(w.reset) * 1000).contains(&i128::from(ts))
}

#[derive(Default)]
struct Windows {
    plan: String,
    slots: Vec<Slot>,
    ambiguous_companion: bool,
}

struct Slot {
    result: ResolvedWindow,
    other_readings: Vec<(i64, f64)>,
}

impl Slot {
    fn new(limit: Limit) -> Self {
        Self {
            result: ResolvedWindow {
                last_reset: limit.reset,
                limit,
                reset_conflict: false,
                reading_conflict: false,
            },
            other_readings: Vec::new(),
        }
    }

    fn observe(&mut self, w: Limit) {
        let result = &mut self.result;
        let first = &mut result.limit;
        first.reset = first.reset.min(w.reset);
        result.last_reset = result.last_reset.max(w.reset);

        // Usually all mirrors repeat exactly one timestamp. Keep a bounded
        // set of additional times to catch contradictions even in the middle
        // of an unordered stream. If the set fills, abstain from forecasting.
        const MAX_OTHER_TIMES: usize = 15;
        let mut seen = false;
        if !result.reading_conflict {
            for (ts, used) in
                std::iter::once((first.ts, first.used)).chain(self.other_readings.iter().copied())
            {
                if ts == w.ts {
                    seen = true;
                    result.reading_conflict |= used != w.used;
                } else if ts < w.ts {
                    result.reading_conflict |= w.used + 1.0 < used;
                } else {
                    result.reading_conflict |= used + 1.0 < w.used;
                }
            }
            if !seen {
                if self.other_readings.len() == MAX_OTHER_TIMES {
                    result.reading_conflict = true;
                } else if w.ts < first.ts {
                    self.other_readings.push((first.ts, first.used));
                } else {
                    self.other_readings.push((w.ts, w.used));
                }
            }
        }
        // Even disputed slots have a deterministic representative so they
        // can be indexed as contrary evidence without a file-order tie break.
        if (w.ts, w.used) < (first.ts, first.used) {
            first.ts = w.ts;
            first.used = w.used;
        }
    }
}

fn priority(w: &Limit) -> (bool, i64) {
    (w.minutes == WEEK, w.minutes)
}

impl Windows {
    fn observe(&mut self, w: Limit) {
        if let Some(slot) = self
            .slots
            .iter_mut()
            .find(|s| s.result.limit.minutes == w.minutes)
        {
            slot.observe(w);
            return;
        }
        // A snapshot has only two slots. If copies disagree even on which
        // durations exist, do not silently infer a companion from file order.
        if self.slots.len() == 2 {
            self.ambiguous_companion = true;
            if priority(&w) < priority(&self.slots[1].result.limit) {
                return;
            }
            self.slots.pop();
        }
        self.slots.push(Slot::new(w));
        self.slots
            .sort_unstable_by_key(|s| std::cmp::Reverse(priority(&s.result.limit)));
    }

    fn finish(self, earliest_ts: i64) -> Vec<ResolvedWindow> {
        self.slots
            .into_iter()
            .enumerate()
            .map(|(index, slot)| {
                let mut result = slot.result;
                let w = &mut result.limit;
                w.plan.clone_from(&self.plan);
                // Every candidate must cover the earliest request. Check the full
                // reset span per duration, never a chain of pairwise tolerances.
                let latest_start =
                    (i128::from(result.last_reset) - i128::from(w.minutes) * 60) * 1000;
                result.reset_conflict = latest_start > i128::from(earliest_ts)
                    || result.last_reset.abs_diff(w.reset) > RESET_DRIFT_SECONDS
                    || (index != 0 && self.ambiguous_companion);
                result
            })
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn counts(u: &Usage) -> [i64; 5] {
        [u.input, u.cache, u.write, u.output, u.reasoning]
    }

    const RESET: i64 = 1_800_000_000;
    const TS: i64 = (RESET - 1000) * 1000 + 456;
    type Evidence = (Usage, Vec<Limit>);

    fn usage() -> Usage {
        Usage {
            id: "r".into(),
            ts: TS,
            session: "s".into(),
            input: 80,
            cache: 15,
            write: 8,
            output: 22,
            reasoning: 7,
            ..Default::default()
        }
    }

    fn limit(minutes: i64) -> Limit {
        Limit {
            ts: TS + 1,
            plan: "plus".into(),
            reset: RESET,
            minutes,
            used: 32.0,
            ..Default::default()
        }
    }

    fn fold(copies: &[Evidence]) -> Verdict {
        let mut r = Resolver::new();
        for (u, windows) in copies {
            r.push(u.clone(), windows.clone());
        }
        r.finish()
    }

    // Exercise every arrival order of small groups. Include the complete
    // verdict so that disagreements hidden behind a flag also fail the test.
    fn invariant<const N: usize>(mut copies: [Evidence; N]) -> Verdict {
        fn check(v: &Verdict, copies: &mut [Evidence], first: usize) {
            if first == copies.len() {
                assert_eq!(&fold(copies), v);
            }
            for i in first..copies.len() {
                copies.swap(first, i);
                check(v, copies, first + 1);
                copies.swap(first, i);
            }
        }
        let result = fold(&copies);
        check(&result, &mut copies, 0);
        result
    }

    #[test]
    fn empty_and_identical_copies() {
        assert_eq!(Resolver::new().finish(), Verdict::default());
        let mut r = Resolver::new();
        for _ in 0..10_000 {
            r.push(usage(), vec![limit(WEEK)]);
        }
        assert_eq!(
            r.finish(),
            Verdict {
                usage: Some(usage()),
                window: Some(limit(WEEK)),
                latest_ts: TS,
                windows: vec![ResolvedWindow {
                    limit: limit(WEEK),
                    last_reset: RESET,
                    reading_conflict: false,
                    reset_conflict: false,
                }],
                ..Default::default()
            }
        );
    }

    #[test]
    fn any_count_disagreement_rejects_even_a_majority() {
        for index in 0..5 {
            let mut changed = usage();
            let fields = [
                &mut changed.input,
                &mut changed.cache,
                &mut changed.write,
                &mut changed.output,
                &mut changed.reasoning,
            ];
            *fields[index] += 1;
            let v = invariant([
                (usage(), vec![limit(WEEK)]),
                (changed, vec![]),
                (usage(), vec![]),
            ]);
            assert!(v.usage.is_none() && v.window.is_none());
        }
    }

    #[test]
    fn missing_fields_and_equivalent_tiers() {
        for (one, two, expected) in [
            ("", "priority", "fast"),
            ("priority", "fast", "fast"),
            ("default", "auto", "standard"),
            ("standard", "auto", "standard"),
            ("", "ultrafast", "ultrafast"),
            ("", "", ""),
        ] {
            let a = Usage {
                model: "m".into(),
                tier: one.into(),
                ..usage()
            };
            let b = Usage {
                tier: two.into(),
                creator: "c".into(),
                ..usage()
            };
            let v = invariant([(a, vec![]), (usage(), vec![]), (b, vec![])]);
            assert!(!v.price_conflict);
            let u = v.usage.unwrap();
            assert_eq!(u.model, "m");
            assert_eq!(u.tier, expected);
            assert_eq!(u.creator, "c");
            assert!(u.account.is_empty());
        }
    }

    #[test]
    fn price_only_conflicts_keep_counts_and_owner() {
        for (model, tier) in [("M", "fast"), ("m", "standard"), ("other", "ultrafast")] {
            let a = Usage {
                model: "m".into(),
                tier: "priority".into(),
                account: "a".into(),
                ..usage()
            };
            let b = Usage {
                model: model.into(),
                tier: tier.into(),
                ..usage()
            };
            let v = invariant([(a.clone(), vec![limit(WEEK)]), (b, vec![]), (a, vec![])]);
            assert!(v.price_conflict && !v.owner_conflict);
            let u = v.usage.unwrap();
            assert_eq!(counts(&u), counts(&usage()));
            assert_eq!(u.model, if model == "m" { "m" } else { "unknown" });
            assert_eq!(u.tier, if tier == "fast" { "fast" } else { "unknown" });
            assert_eq!(u.account, "a");
            assert_eq!(v.window.unwrap().account, "a");
        }
    }

    #[test]
    fn earliest_time_and_first_nonempty_session_are_independent() {
        let at = |offset, session: &str| {
            (
                Usage {
                    ts: TS + offset,
                    session: session.into(),
                    ..usage()
                },
                vec![],
            )
        };
        let v = invariant([at(-1, ""), at(0, "c"), at(1, "a"), at(0, "b")]);
        assert!(v.time_conflict && !v.owner_conflict && !v.price_conflict);
        let u = v.usage.unwrap();
        assert_eq!((u.ts, u.session.as_str()), (TS - 1, "b"));
    }

    #[test]
    fn creators_never_vote_on_ownership() {
        let a = Usage {
            creator: "a".into(),
            ..usage()
        };
        let b = Usage {
            creator: "b".into(),
            ..usage()
        };
        let v = invariant([(a.clone(), vec![limit(WEEK)]), (b, vec![]), (a, vec![])]);
        assert!(!v.owner_conflict);
        assert_eq!(v.usage.unwrap(), usage());
        assert_eq!(v.window.unwrap(), limit(WEEK));
    }

    #[test]
    fn all_valid_slots_vote_but_only_explicit_accounts_can_fill_gaps() {
        let short = Limit {
            account: "a".into(),
            ..limit(300)
        };
        let week = Limit {
            plan: String::new(),
            ..limit(WEEK)
        };
        let v = invariant([(usage(), vec![short]), (usage(), vec![week])]);
        assert!(!v.owner_conflict);
        assert_eq!(v.usage.unwrap().account, "a");
        assert_eq!(
            v.window.unwrap(),
            Limit {
                account: "a".into(),
                ..limit(WEEK)
            }
        );
        let direct = Usage {
            account: "b".into(),
            ..usage()
        };
        let v = fold(&[(direct.clone(), vec![])]);
        assert_eq!(v.usage, Some(direct));
        assert!(v.window.is_none());
    }

    #[test]
    fn account_or_plan_disagreement_keeps_only_local_usage() {
        let owner = |id: &str| Usage {
            account: id.into(),
            ..usage()
        };
        let meter = |id: &str| Limit {
            account: id.into(),
            ..limit(300)
        };
        for (a, b) in [
            ((owner("a"), vec![]), (owner("b"), vec![])),
            ((owner("a"), vec![meter("b")]), (usage(), vec![])),
            ((usage(), vec![meter("a")]), (usage(), vec![meter("b")])),
            (
                (
                    owner("a"),
                    vec![Limit {
                        plan: "pro".into(),
                        ..limit(300)
                    }],
                ),
                (usage(), vec![]),
            ),
        ] {
            let v = invariant([a, b, (usage(), vec![limit(WEEK)])]);
            assert_eq!(
                v,
                Verdict {
                    owner_conflict: true,
                    usage: Some(usage()),
                    latest_ts: TS,
                    ..Default::default()
                }
            );
        }
    }

    #[test]
    fn window_is_half_open_to_the_millisecond() {
        let start = (RESET - 300 * 60) * 1000;
        let end = RESET * 1000;
        for (ts, valid) in [
            (start - 1, false),
            (start, true),
            (end - 1, true),
            (end, false),
        ] {
            let w = Limit {
                account: "a".into(),
                ts: ts.clamp(start, end - 1),
                ..limit(300)
            };
            let v = fold(&[(Usage { ts, ..usage() }, vec![w])]);
            assert_eq!(v.window.is_some(), valid);
            assert_eq!(v.usage.unwrap().account, if valid { "a" } else { "" });
            assert!(!v.owner_conflict);
        }
    }

    #[test]
    fn late_copy_cannot_move_the_request_across_a_reset() {
        let start = (RESET - 300 * 60) * 1000;
        let meter = Limit {
            account: "a".into(),
            ts: start,
            ..limit(300)
        };
        let late = Usage {
            ts: start,
            ..usage()
        };
        let original = Usage {
            ts: start - 1,
            ..usage()
        };
        let v = invariant([(late, vec![meter]), (original.clone(), vec![])]);
        assert_eq!(v.usage, Some(original));
        assert!(v.time_conflict && v.owner_conflict && v.window.is_none());
    }

    #[test]
    fn a_different_timestamp_inside_the_window_preserves_ownership() {
        let meter = Limit {
            account: "a".into(),
            ..limit(WEEK)
        };
        let original = Usage {
            ts: TS - 1,
            ..usage()
        };
        let v = invariant([(usage(), vec![meter.clone()]), (original, vec![])]);
        assert!(v.time_conflict && !v.owner_conflict);
        assert_eq!(v.window, Some(meter));
        assert_eq!(v.usage.unwrap().account, "a");
    }

    #[test]
    fn prefer_week_otherwise_longest_and_ignore_expired_evidence() {
        let expired = Limit {
            reset: TS / 1000,
            account: "other".into(),
            plan: "other".into(),
            ..limit(WEEK)
        };
        let a = (usage(), vec![expired, limit(300)]);
        let b = (usage(), vec![limit(2 * WEEK)]);
        let short = invariant([a.clone(), b.clone()]);
        assert_eq!(short.window, Some(limit(2 * WEEK)));
        let v = invariant([a, b, (usage(), vec![limit(WEEK)])]);
        assert_eq!(v.window, Some(limit(WEEK)));
        assert!(v.usage.unwrap().account.is_empty());
        assert!(!v.owner_conflict);
    }

    #[test]
    fn drift_is_measured_across_the_full_span() {
        let copy = |seconds| {
            (
                usage(),
                vec![Limit {
                    reset: RESET + seconds,
                    ..limit(WEEK)
                }],
            )
        };
        for delta in [29, 30, 31, 40] {
            let v = invariant([copy(0), copy(20), copy(delta)]);
            assert_eq!(v.owner_conflict, delta > 30);
            assert_eq!(v.window, (delta <= 30).then(|| limit(WEEK)));
            assert_eq!(v.usage, Some(usage()));
        }
    }

    #[test]
    fn deterministic_period_preserves_reading_conflict() {
        let copy = |ts, used, reset| {
            (
                usage(),
                vec![Limit {
                    ts: TS + ts,
                    used,
                    reset: RESET + reset,
                    ..limit(WEEK)
                }],
            )
        };
        let v = invariant([
            copy(1, 90.0, 0),
            copy(3, 80.0, 1),
            copy(2, 10.0, 0),
            copy(2, 15.0, 0),
        ]);
        assert!(v.windows[0].reading_conflict);
        assert_eq!(v.windows[0].last_reset, RESET + 1);
        assert_eq!(
            v.window.unwrap(),
            Limit {
                used: 90.0,
                ..limit(WEEK)
            }
        );
    }

    #[test]
    fn invalid_readings_do_not_vote_or_overflow() {
        let malformed = vec![
            limit(0),
            limit(i64::MIN),
            Limit {
                reset: i64::MAX,
                ..limit(WEEK)
            },
            Limit {
                reset: i64::MIN,
                ..limit(WEEK)
            },
            Limit {
                used: f64::NAN,
                ..limit(WEEK)
            },
            Limit {
                used: 101.0,
                ..limit(WEEK)
            },
        ];
        let v = fold(&[(usage(), malformed)]);
        assert!(v.window.is_none() && !v.owner_conflict);
    }

    #[test]
    fn simultaneous_conflicts_stay_independently_visible() {
        let a = Usage {
            account: "a".into(),
            tier: "fast".into(),
            ..usage()
        };
        let b = Usage {
            account: "b".into(),
            tier: "standard".into(),
            ts: TS + 1,
            cache: 0,
            ..usage()
        };
        let v = invariant([(a, vec![limit(WEEK)]), (b, vec![])]);
        assert!(v.usage.is_none() && v.window.is_none());
        assert!(v.owner_conflict && v.time_conflict && v.price_conflict);
    }
}

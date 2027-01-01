//! Forecasts for one verified account, constraint and reset. Callers supply
//! chronological observations with cumulative, deduplicated request totals.
//! No clock, account lookup or implicit zero at the start of a cycle.

const FRESH_MS: i64 = 600_000;
const RECENT_MS: i64 = 900_000;

// Fixed-point percentage points. Keep the 1e-9 threshold tolerance separate
// from the actual estimate. Even i64::MAX * 100 * UNIT fits in i128.
const UNIT: i64 = 1_000_000_000_000;
const EPS: i64 = UNIT / 1_000_000_000;

fn units(percent: f64) -> i64 {
    (percent * UNIT as f64).round() as i64
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Sample {
    pub ts: i64,
    pub used: f64,
    pub tokens: i64,
    pub calls: i64,
}

impl Sample {
    fn valid(&self) -> bool {
        self.ts >= 0 && (0.0..=100.0).contains(&self.used) && valid_counts(self.tokens, self.calls)
    }
}

// Only positive-token requests count. Repeated readings with no intervening
// requests are legitimate, but an increase in just one counter is not.
fn valid_counts(tokens: i64, calls: i64) -> bool {
    (tokens == 0 && calls == 0) || (calls > 0 && tokens >= calls)
}

#[derive(Clone, Debug, PartialEq)]
pub struct Basis {
    pub start: i64,
    pub end: i64,
    pub calls: i64,
    pub tokens: i64,
    pub points: f64,
}

impl Basis {
    // Cumulative totals cover the anchor already, so subtract it even when
    // its rounded usage happens to read zero. Never borrow older requests.
    fn between(first: Sample, last: Sample) -> Self {
        Self {
            start: first.ts,
            end: last.ts,
            calls: last.calls - first.calls,
            tokens: last.tokens - first.tokens,
            points: (units(last.used) - units(first.used)) as f64 / UNIT as f64,
        }
    }

    fn remaining(&self, left: i64) -> Result<i64, &'static str> {
        if self.calls < 8 {
            return Err("有效请求不足 8 笔");
        }
        if self.end - self.start < 120_000 {
            return Err("可比读数跨度不足 2 分钟");
        }
        let delta = units(self.points);
        if delta + EPS < 3 * UNIT {
            return Err("已用额度增量不足 3 个百分点");
        }
        // Round once to nearest, ties to even. Avoid loss of integer token
        // precision in a float conversion and saturating casts on overflow.
        let num = i128::from(self.tokens) * i128::from(left);
        let den = i128::from(delta);
        let (q, r) = (num / den, num % den);
        let rounded = q + i128::from(2 * r > den || (2 * r == den && q % 2 == 1));
        if rounded == 0 {
            return Err("估算余量不足 1 Token");
        }
        i64::try_from(rounded).map_err(|_| "估算 Token 超出范围")
    }

    fn exhaust_ms(&self, left: i64, now_ms: i64) -> Result<i64, &'static str> {
        if self.calls == 0 {
            return Err("近 15 分钟内没有可比请求");
        }
        let span = self.end - self.start;
        if span < 300_000 {
            return Err("近 15 分钟内读数跨度不足 5 分钟");
        }
        let delta = units(self.points);
        if delta + EPS < UNIT {
            return Err("近期已用额度增量不足 1 个百分点");
        }
        // Project from the observation, never from the time of a UI refresh.
        let num = i128::from(span) * i128::from(left);
        let den = i128::from(delta);
        let end = i128::from(self.end) + (num + den - 1) / den;
        if end <= i128::from(now_ms) {
            return Err("已到预计用尽时间，等待新读数");
        }
        i64::try_from(end).map_err(|_| "预计时间超出范围")
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Forecast {
    pub remaining: Option<i64>,
    pub exhaust_ms: Option<i64>,
    pub tokens_reason: String,
    pub pace_reason: String,
    pub basis: Option<Basis>,
    pub pace_basis: Option<Basis>,
}

impl Forecast {
    fn paused(reason: &str) -> Self {
        Self {
            tokens_reason: reason.to_owned(),
            pace_reason: reason.to_owned(),
            ..Self::default()
        }
    }
}

/// Reset is in Unix seconds. All observations, basis times, now and the
/// projected depletion time (even if beyond reset) are in Unix milliseconds.
pub fn predict(points: &[Sample], current_used: f64, reset: i64, now_ms: i64) -> Forecast {
    let Some(&latest) = points.last() else {
        return Forecast::paused("等待同一周期的有效读数");
    };
    if !(0.0..=100.0).contains(&current_used) || !latest.valid() {
        return Forecast::paused("最新额度或累计用量无效");
    }
    if i128::from(reset) * 1000 <= i128::from(now_ms) {
        return Forecast::paused("额度周期已结束");
    }
    if latest.ts > now_ms || points.windows(2).any(|p| p[0].ts > p[1].ts) {
        return Forecast::paused("读数时间异常，等待重新核实");
    }
    if now_ms - latest.ts > FRESH_MS {
        return Forecast::paused("最新读数已超过 10 分钟");
    }
    let current = units(current_used);
    if (units(latest.used) - current).abs() > UNIT + EPS {
        return Forecast::paused("当前额度与末次读数不一致，重新取样");
    }
    if current_used == 100.0 {
        return Forecast::paused("当前额度已用尽");
    }
    let last = Sample {
        used: current_used,
        ..latest
    };
    let left = 100 * UNIT - current;
    if left == 0 {
        return Forecast::paused("剩余额度过小，等待新读数");
    }

    // Find both anchors in one linear scan with constant auxiliary memory.
    // Discard the entire preceding segment on corrections or counter breaks.
    let mut token_anchor = None;
    let mut pace_anchor = None;
    let mut previous: Option<Sample> = None;
    let mut high = 0;
    let mut restart = "";
    let mut clipped = false;
    for group in points.chunk_by(|a, b| a.ts == b.ts) {
        let mut sample = group[group.len() - 1];
        if !group.iter().all(Sample::valid) {
            if sample.ts == last.ts {
                return Forecast::paused("同一时刻的读数或累计用量无效");
            }
            previous = None;
            token_anchor = None;
            pace_anchor = None;
            high = 0;
            clipped = false;
            restart = "历史读数中断，";
            continue;
        }
        // Multiple observations at the same millisecond have no measurable
        // span. Retain the highest rounded reading and the final counters,
        // respecting the effective official value at the live endpoint.
        let mut peak = 0;
        let mut broken = false;
        for &p in group {
            if let Some(prev) = previous
                && !valid_counts(p.tokens - prev.tokens, p.calls - prev.calls)
            {
                // A counter restart can split a millisecond as well. A peak
                // from the old series must not seed the new series.
                broken = true;
                peak = 0;
            }
            previous = Some(p);
            peak = peak.max(units(p.used));
        }
        let used = if sample.ts == last.ts { current } else { peak };
        sample.used = used as f64 / UNIT as f64;
        let corrected = high.max(peak) - used > UNIT + EPS;
        if broken || corrected {
            token_anchor = None;
            pace_anchor = None;
            high = 0;
            clipped = false;
            if broken {
                restart = "累计用量中断，";
            } else {
                restart = "额度回落后重新取样，";
            }
        }
        high = high.max(used);
        if current - used <= 15 * UNIT + EPS {
            token_anchor.get_or_insert(sample);
        } else if token_anchor.is_none() {
            clipped = true;
        }
        if sample.ts >= now_ms - RECENT_MS {
            pace_anchor.get_or_insert(sample);
        }
    }

    let basis = Basis::between(token_anchor.unwrap_or(last), last);
    let pace_basis = Basis::between(pace_anchor.unwrap_or(last), last);
    let tokens = basis.remaining(left);
    let pace = pace_basis.exhaust_ms(left, now_ms);
    let tokens_reason = match tokens {
        Ok(_) if clipped => "按最近 15 个百分点内的有效请求估算".to_owned(),
        Ok(_) => "按本周期可比区间的有效请求估算".to_owned(),
        Err(reason) => format!("{restart}{reason}"),
    };
    let pace_reason = match pace {
        Ok(_) => "按近 15 分钟内的额度变化估算".to_owned(),
        Err(reason) => format!("{restart}{reason}"),
    };
    Forecast {
        remaining: tokens.ok(),
        exhaust_ms: pace.ok(),
        tokens_reason,
        pace_reason,
        basis: Some(basis),
        pace_basis: Some(pace_basis),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn p(ts: i64, used: f64, tokens: i64, calls: i64) -> Sample {
        Sample {
            ts,
            used,
            tokens,
            calls,
        }
    }

    fn at_end(samples: &[Sample]) -> Forecast {
        let end = samples.last().unwrap();
        predict(samples, end.used, 18_000, end.ts)
    }

    fn paused(f: Forecast) {
        assert_eq!((f.remaining, f.exhaust_ms), (None, None), "{f:?}");
        assert!(!f.tokens_reason.is_empty() && !f.pace_reason.is_empty());
    }

    #[test]
    fn token_thresholds_are_inclusive_and_independent() {
        let start = p(10, 10.1, 1000, 9);
        let end = p(120_010, 13.1, 4000, 17);
        let f = at_end(&[start, end]);
        assert_eq!(f.remaining, Some(86_900));
        assert_eq!(f.exhaust_ms, None);
        assert!(f.pace_reason.contains("5 分钟"));
        assert_eq!(
            f.basis.unwrap(),
            Basis {
                start: 10,
                end: 120_010,
                calls: 8,
                tokens: 3000,
                points: 3.0,
            }
        );
        for (sample, reason) in [
            (Sample { calls: 16, ..end }, "8 笔"),
            (
                Sample {
                    ts: end.ts - 1,
                    ..end
                },
                "2 分钟",
            ),
            (
                Sample {
                    used: 13.1 - 2e-9,
                    ..end
                },
                "3 个百分点",
            ),
        ] {
            let f = at_end(&[start, sample]);
            assert!(f.tokens_reason.contains(reason));
            assert_eq!(f.remaining, None);
        }
        let within = Sample {
            used: 13.1 - 1e-10,
            ..end
        };
        assert_eq!(at_end(&[start, within]).remaining, Some(86_900));
    }

    #[test]
    fn pace_only_needs_recent_activity_and_its_own_thresholds() {
        let start = p(0, 10.0, 0, 0);
        let end = p(300_000, 11.0, 500, 1);
        let f = at_end(&[start, end]);
        assert_eq!(f.remaining, None);
        assert_eq!(f.exhaust_ms, Some(27_000_000)); // beyond the 5h reset
        for (sample, reason) in [
            (p(299_999, 11.0, 500, 1), "5 分钟"),
            (p(300_000, 10.999999998, 500, 1), "1 个百分点"),
            (p(300_000, 11.0, 0, 0), "没有可比请求"),
        ] {
            let f = at_end(&[start, sample]);
            assert!(f.pace_reason.contains(reason));
            assert_eq!(f.exhaust_ms, None);
        }
    }

    #[test]
    fn latest_fifteen_points_and_fifteen_minutes_use_different_anchors() {
        let samples = [
            p(0, 4.0, 0, 0),
            p(60_000, 5.0, 90_000, 100),
            p(390_000, 20.0, 93_000, 108),
        ];
        let f = at_end(&samples);
        assert_eq!(f.remaining, Some(16_000));
        assert!(f.tokens_reason.contains("15 个百分点"));
        assert_eq!(f.basis.unwrap().start, 60_000);
        assert_eq!(f.pace_basis.unwrap().start, 0);
        assert_eq!(f.exhaust_ms, Some(2_340_000));
        // A single big jump can't be split by inventing a 15-point anchor.
        let f = at_end(&[samples[0], samples[2]]);
        assert_eq!(f.remaining, None);
        assert_eq!(f.exhaust_ms, Some(2_340_000));
    }

    #[test]
    fn recent_window_advances_without_expiring_longer_history() {
        let samples = [p(0, 10.0, 0, 0), p(900_000, 13.0, 3000, 8)];
        assert!(at_end(&samples).exhaust_ms.is_some());
        let f = predict(&samples, 13.0, 18_000, 900_001);
        assert_eq!(f.exhaust_ms, None);
        assert_eq!(f.remaining, Some(87_000));
        let f = at_end(&[samples[0], samples[1], p(2_000_000, 13.0, 3000, 8)]);
        assert_eq!(f.exhaust_ms, None);
        assert_eq!(f.remaining, Some(87_000));
    }

    #[test]
    fn countdown_uses_real_endpoint_rounds_up_and_stops_at_expiry() {
        let samples = [p(0, 95.0, 0, 0), p(300_001, 99.0, 4000, 8)];
        for now in [300_001, 300_100, 375_001] {
            let f = predict(&samples, 99.0, 1000, now);
            assert_eq!(f.exhaust_ms, Some(375_002));
        }
        let f = predict(&samples, 99.0, 1000, 375_002);
        assert_eq!(f.exhaust_ms, None);
        assert!(f.pace_reason.contains("等待新读数"));
        assert_eq!(f.remaining, Some(1000));
    }

    #[test]
    fn exact_duration_never_rounds_to_an_extra_millisecond() {
        let samples = [p(0, 80.8, 0, 0), p(367_000, 90.4, 9600, 9)];
        let f = at_end(&samples);
        assert_eq!(f.exhaust_ms, Some(734_000));
        assert_eq!(f.remaining, Some(9600));
    }

    #[test]
    fn one_point_wobble_is_tolerated_but_repeated_drops_compare_to_peak() {
        let samples = [
            p(0, 10.0, 0, 0),
            p(200_000, 14.0, 2500, 7),
            p(300_000, 13.0, 3000, 8),
            p(310_000, 12.99, 3000, 8),
            p(610_000, 15.99, 6000, 16),
        ];
        assert_eq!(at_end(&samples[..3]).remaining, Some(87_000));
        let f = at_end(&samples[..4]);
        assert!(f.tokens_reason.contains("回落"));
        paused(f);
        let f = at_end(&samples);
        assert_eq!(f.basis.unwrap().start, 310_000);
        assert_eq!(f.pace_basis.unwrap().start, 310_000);
        assert_eq!(f.remaining, Some(84_010));
    }

    #[test]
    fn effective_reading_controls_remaining_quota() {
        let samples = [p(0, 10.0, 0, 0), p(300_000, 14.0, 3000, 8)];
        let f = predict(&samples, 13.0, 18_000, 300_000);
        assert_eq!(f.remaining, Some(87_000));
        assert_eq!(f.exhaust_ms, Some(9_000_000));
        paused(predict(&samples, 12.99, 18_000, 300_000));
    }

    #[test]
    fn duplicate_timestamps_and_plateaus_do_not_manufacture_samples() {
        let samples = [
            p(0, 10.0, 0, 0),
            p(0, 11.0, 250, 1),
            p(0, 10.0, 250, 1),
            p(300_000, 14.0, 3250, 9),
            p(300_000, 14.0, 3250, 9),
        ];
        let f = at_end(&samples);
        assert_eq!(f.remaining, Some(86_000));
        assert_eq!(f.basis.as_ref().unwrap().calls, 8);
        assert_eq!(f, at_end(&[samples[1], samples[3]]));
        for ts in [0, 999] {
            paused(at_end(&[samples[0], p(ts, 14.0, 3250, 9)]));
        }
        paused(at_end(&[samples[0], p(300_000, 10.0, 3000, 8)]));
    }

    #[test]
    fn no_implicit_opening_balance_or_synthetic_request() {
        paused(predict(&[], 13.0, 18_000, 0));
        paused(at_end(&[p(300_000, 13.0, 3000, 8)]));
        let samples = [p(0, 0.0, 1000, 1), p(300_000, 3.0, 4000, 8)];
        assert_eq!(at_end(&samples).remaining, None);
        let f = at_end(&[
            samples[0],
            p(260_000, 2.0, 4000, 9),
            p(300_000, 3.0, 4000, 9),
        ]);
        assert_eq!(f.remaining, Some(97_000));
        assert_eq!(f.basis.unwrap().calls, 8);
    }

    #[test]
    fn invalid_history_can_recover_only_from_a_fresh_segment() {
        for bad in [
            p(10, -0.1, 1, 1),
            p(10, 101.0, 1, 1),
            p(10, f64::NAN, 1, 1),
            p(10, 1.0, -1, 0),
            p(10, 1.0, 0, -1),
            p(10, 1.0, 100, 0),
            p(10, 1.0, 0, 1),
            p(10, 1.0, 7, 8),
        ] {
            let samples = [
                p(0, 0.0, 0, 0),
                bad,
                p(300_000, 3.0, 3000, 8),
                p(600_000, 6.0, 6000, 16),
            ];
            paused(at_end(&samples[..2]));
            paused(at_end(&samples[..3]));
            assert_eq!(at_end(&samples), at_end(&samples[2..]));
        }
    }

    #[test]
    fn inconsistent_or_regressing_counters_cut_both_series() {
        for (tokens, calls) in [(500, 2), (1000, 1), (2000, 2), (1000, 3), (1001, 4)] {
            let samples = [
                p(0, 0.0, 0, 0),
                p(50_000, 1.0, 1000, 2),
                p(100_000, 2.0, tokens, calls),
                p(400_000, 5.0, tokens + 3000, calls + 8),
            ];
            let f = at_end(&samples[..3]);
            assert!(f.tokens_reason.contains("中断"));
            paused(f);
            assert_eq!(at_end(&samples), at_end(&samples[2..]));
        }
    }

    #[test]
    fn counter_restart_also_discards_a_same_millisecond_peak() {
        let samples = [
            p(0, 40.0, 4000, 10),
            p(1000, 50.0, 5000, 11),
            p(1000, 10.0, 0, 0),
            p(301_000, 13.0, 3000, 8),
        ];
        assert_eq!(at_end(&samples), at_end(&samples[2..]));
    }

    #[test]
    fn independent_integer_reference_across_both_thresholds() {
        // A fixed number of tokens per point makes the reference exact.
        for used in 1..=99_i64 {
            for delta in 1..=used.min(20) {
                let start = p(0, (used - delta) as f64, 0, 0);
                let end = p(300_000, used as f64, delta * 1000, 8);
                let f = at_end(&[start, end]);
                let token_reference = (3..=15).contains(&delta).then_some((100 - used) * 1000);
                assert_eq!(f.remaining, token_reference);
                let millis = f.exhaust_ms.unwrap() - end.ts;
                let target = (100 - used) * 300_000;
                assert!((millis - 1) * delta < target && target <= millis * delta);
            }
        }
    }

    #[test]
    fn future_stale_reset_and_unordered_readings_are_blocked() {
        let samples = [p(0, 10.0, 0, 0), p(300_000, 13.0, 3000, 8)];
        assert!(predict(&samples, 13.0, 901, 900_000).remaining.is_some());
        for (reset, now) in [(901, 900_001), (900, 900_000), (901, 299_999)] {
            paused(predict(&samples, 13.0, reset, now));
        }
        paused(at_end(&[samples[1], samples[0], samples[1]]));
        for used in [f64::NAN, f64::NEG_INFINITY, -1.0, f64::INFINITY, 100.01] {
            paused(predict(&samples, used, 901, 300_000));
        }
        paused(at_end(&[p(0, 96.0, 0, 0), p(300_000, 100.0, 4000, 8)]));
    }

    #[test]
    fn huge_counts_and_timestamps_do_not_wrap_or_saturate() {
        let f = at_end(&[p(0, 0.0, 0, 0), p(300_000, 3.0, i64::MAX, 8)]);
        assert_eq!(f.remaining, None);
        assert!(f.tokens_reason.contains("超出范围"));
        assert_eq!(f.exhaust_ms, Some(10_000_000));
        let ts = i64::MAX - 1;
        let f = predict(
            &[p(ts - 300_000, 94.0, 0, 0), p(ts, 97.0, i64::MAX, 8)],
            97.0,
            i64::MAX,
            ts,
        );
        assert_eq!(f.remaining, Some(i64::MAX));
        assert_eq!(f.exhaust_ms, None);
        assert!(f.pace_reason.contains("超出范围"));
    }

    #[test]
    fn token_conversion_rounds_once_without_false_depletion() {
        for (tokens, expected) in [
            (9, 4),
            (11, 6),
            (9_007_199_254_740_995, 4_503_599_627_370_498),
        ] {
            let f = at_end(&[p(0, 95.5, 0, 0), p(300_000, 98.5, tokens, 8)]);
            assert_eq!(f.remaining, Some(expected));
        }
        let f = at_end(&[p(0, 96.99, 0, 0), p(300_000, 99.99, 8, 8)]);
        assert_eq!(f.remaining, None);
        assert_ne!(f.exhaust_ms, None);
    }
}

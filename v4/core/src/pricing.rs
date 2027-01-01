//! Embedded 3.9.2 rate card. All amounts in a quote are integer nanodollars.
use crate::model::{Usage, key};
use anyhow::{Context, Result, ensure};
use chrono::DateTime;
use serde::Deserialize;
use serde_json::value::RawValue;
use std::collections::HashMap;

const BUNDLED: &str = include_str!("../rates.json");

pub struct Pricing {
    version: String,
    threshold: i64,
    models: HashMap<String, Price>,
}

// Each group of four covers ordinary input, cache reads, output and cache writes.
// The long-context group follows the short-context group.
type Rates = [i64; 8];
struct Price {
    standard: Rates,
    fast: Option<Rates>,
    ultrafast: Option<Rates>,
    change: Option<(i64, Rates)>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Card {
    date: String,
    usd_cny: Box<RawValue>,
    long_threshold: i64,
    models: HashMap<String, CardPrice>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct CardPrice {
    standard: [Box<RawValue>; 8],
    fast: Option<Box<RawValue>>,
    ultrafast: Option<Box<RawValue>>,
    ultrafast_change_at: Option<String>,
    ultrafast_after: Option<Box<RawValue>>,
}

// Read the JSON number directly. Reject excess precision instead of rounding it.
fn fixed(raw: &RawValue, places: usize) -> Result<i64> {
    let s = raw.get();
    let (whole, fraction) = s.split_once('.').unwrap_or((s, ""));
    let fraction = fraction.trim_end_matches('0');
    ensure!(
        whole.bytes().all(|b| b.is_ascii_digit())
            && fraction.bytes().all(|b| b.is_ascii_digit())
            && fraction.len() <= places,
        "invalid decimal in rate card"
    );
    Ok(format!("{whole}{fraction:0<places$}").parse()?)
}

impl CardPrice {
    fn compile(self) -> Result<Price> {
        let mut standard = [0; 8];
        for (rate, raw) in standard.iter_mut().zip(self.standard) {
            // 1 USD per million tokens = 1000 nanodollars per token.
            *rate = fixed(&raw, 3)?;
            ensure!(*rate <= 1_000_000_000, "invalid token price");
        }
        let scaled = |raw: Box<RawValue>| -> Result<Rates> {
            let factor = fixed(&raw, 3)?;
            ensure!((1..=100_000).contains(&factor), "invalid speed multiplier");
            let mut rates = standard;
            for rate in &mut rates {
                let product = *rate * factor;
                ensure!(product % 1000 == 0, "fractional nanodollar rate");
                *rate = product / 1000;
            }
            Ok(rates)
        };
        let fast = self.fast.map(scaled).transpose()?;
        let ultrafast = self.ultrafast.map(scaled).transpose()?;
        let change = match (self.ultrafast_change_at, self.ultrafast_after) {
            (None, None) => None,
            (Some(at), Some(after)) if ultrafast.is_some() => {
                let ts = DateTime::parse_from_rfc3339(&at)?.timestamp_millis();
                Some((ts, scaled(after)?))
            }
            _ => anyhow::bail!("incomplete ultrafast price change"),
        };
        Ok(Price {
            standard,
            fast,
            ultrafast,
            change,
        })
    }
}

impl Pricing {
    pub fn bundled() -> Result<Self> {
        Self::parse(BUNDLED)
    }

    fn parse(source: &str) -> Result<Self> {
        let card: Card = serde_json::from_str(source)?;
        ensure!(
            !card.date.trim().is_empty()
                && card.long_threshold > 0
                && !card.models.is_empty()
                && (1..=10_000_000).contains(&fixed(&card.usd_cny, 4)?),
            "invalid rate card"
        );
        let mut models = HashMap::with_capacity(card.models.len());
        for (model, raw) in card.models {
            ensure!(!model.trim().is_empty(), "empty rate card model");
            let price = raw
                .compile()
                .with_context(|| format!("invalid rates for {model}"))?;
            models.insert(model, price);
        }
        Ok(Self {
            version: format!("{}-{}", card.date, key(source)),
            threshold: card.long_threshold,
            models,
        })
    }

    pub fn version(&self) -> &str {
        &self.version
    }

    /// Missing rates and invalid or unrepresentable charges are never priced at zero.
    pub fn quote(&self, u: &Usage) -> Option<i64> {
        self.quote_at(u, u.ts)
    }

    /// Compare the actual charges after details, model and tier are resolved.
    /// Each compiled model has at most one time boundary, so the earliest and
    /// latest observed times cover every candidate price, including zero.
    pub fn quote_span(&self, u: &Usage, latest_ts: i64) -> (Option<i64>, bool) {
        let first = self.quote(u);
        if latest_ts != u.ts && first != self.quote_at(u, latest_ts) {
            (None, true)
        } else {
            (first, false)
        }
    }

    fn quote_at(&self, u: &Usage, ts: i64) -> Option<i64> {
        let price = self.models.get(&u.model)?;
        let rates = match u.tier.as_str() {
            "" | "default" | "auto" | "standard" => &price.standard,
            "priority" | "fast" => price.fast.as_ref()?,
            "ultrafast" => match &price.change {
                Some((at, after)) if ts >= *at => after,
                _ => price.ultrafast.as_ref()?,
            },
            _ => return None,
        };
        if u.cache < 0
            || u.write < 0
            || u.cache > u.input
            || u.write > u.input - u.cache
            || u.reasoning < 0
            || u.reasoning > u.output
        {
            return None;
        }
        // Input includes both cache categories. Output already includes reasoning.
        let i = if u.input > self.threshold { 4 } else { 0 };
        let plain = u.input - u.cache - u.write;
        let cost = i128::from(plain) * i128::from(rates[i])
            + i128::from(u.cache) * i128::from(rates[i + 1])
            + i128::from(u.output) * i128::from(rates[i + 2])
            + i128::from(u.write) * i128::from(rates[i + 3]);
        cost.try_into().ok()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn usage(model: &str, tier: &str) -> Usage {
        Usage {
            model: model.into(),
            tier: tier.into(),
            input: 1,
            ..Default::default()
        }
    }

    #[test]
    fn all_bundled_models_and_tiers() {
        let p = Pricing::bundled().unwrap();
        let expected = [
            ("gpt-6.3-astra", 8000, None),
            ("gpt-6.2-astra", 8000, Some(24000)),
            ("gpt-6.2-sol", 2000, Some(6000)),
            ("gpt-6.1-terra", 1000, None),
            ("gpt-6.1-sol", 2000, Some(12000)),
            ("gpt-6-astra", 10000, Some(60000)),
            ("gpt-6-sol", 2000, None),
            ("gpt-6-luna", 100, None),
            ("gpt-5.6-sol", 5000, None),
            ("gpt-5.6-terra", 2000, None),
            ("gpt-5.6-luna", 200, None),
        ];
        assert_eq!(p.models.len(), expected.len());
        for (model, base, ultra) in expected {
            for tier in ["", "auto", "default", "standard"] {
                assert_eq!(p.quote(&usage(model, tier)), Some(base));
            }
            for tier in ["fast", "priority"] {
                assert_eq!(p.quote(&usage(model, tier)), Some(base * 2));
            }
            assert_eq!(p.quote(&usage(model, "ultrafast")), ultra);
        }
    }

    #[test]
    fn caches_and_reasoning_are_not_double_charged() {
        let p = Pricing::bundled().unwrap();
        let mut u = usage("gpt-6-luna", "standard");
        u.input = 10;
        u.cache = 5;
        u.write = 3;
        u.output = 7;
        u.reasoning = 7;
        assert_eq!(p.quote(&u), Some(2 * 100 + 5 * 10 + 3 * 125 + 7 * 500));
        u.reasoning = 0;
        assert_eq!(p.quote(&u), Some(4125));
    }

    #[test]
    fn total_input_alone_selects_long_context() {
        let p = Pricing::bundled().unwrap();
        let mut u = usage("gpt-6.2-astra", "fast");
        u.input = 272_000;
        u.cache = 271_997;
        u.write = 2;
        u.output = 9;
        assert_eq!(
            p.quote(&u),
            Some(2 * (8000 + 271_997 * 400 + 2 * 10000 + 9 * 40000))
        );
        u.input += 1;
        assert_eq!(
            p.quote(&u),
            Some(2 * (2 * 16000 + 271_997 * 800 + 2 * 20000 + 9 * 60000))
        );
    }

    #[test]
    fn ultrafast_switches_at_request_time_in_utc_milliseconds() {
        let p = Pricing::bundled().unwrap();
        for (model, base) in [("gpt-6.2-astra", 8000), ("gpt-6.2-sol", 2000)] {
            let mut u = usage(model, "ultrafast");
            u.ts = 1_803_888_000_000 - 1;
            assert_eq!(p.quote(&u), Some(base * 3));
            u.ts += 1;
            assert_eq!(p.quote(&u), Some(base * 6));
            u.ts += 1;
            assert_eq!(p.quote(&u), Some(base * 6));
        }
    }

    #[test]
    fn missing_and_invalid_are_distinct_from_free() {
        let p = Pricing::bundled().unwrap();
        assert_eq!(p.quote(&usage("unknown", "standard")), None);
        assert_eq!(p.quote(&usage("gpt-6-luna", "unsupported")), None);
        let mut u = usage("gpt-6-luna", "");
        u.input = 0;
        assert_eq!(p.quote(&u), Some(0));
        u.cache = 1;
        assert_eq!(p.quote(&u), None);
        u.input = 1;
        u.write = 1;
        assert_eq!(p.quote(&u), None);
        u.write = 0;
        u.reasoning = 1;
        assert_eq!(p.quote(&u), None);
    }

    #[test]
    fn large_counts_preserve_single_tokens_and_detect_overflow() {
        let p = Pricing::bundled().unwrap();
        let mut u = usage("gpt-6-luna", "standard");
        u.input = (1_i64 << 53) + 1;
        assert_eq!(p.quote(&u), Some(1_801_439_850_948_198_600));
        u.input = i64::MAX;
        assert_eq!(p.quote(&u), None);
    }

    #[test]
    fn card_changes_invalidate_version_and_bad_prices_are_rejected() {
        let p = Pricing::bundled().unwrap();
        assert!(p.version().starts_with("2026-12-27-"));
        let updated = Pricing::parse(&BUNDLED.replace("0.125", "0.126")).unwrap();
        assert_ne!(p.version(), updated.version());
        for invalid in ["-1", "0.1250000000000000001", "1000001"] {
            assert!(Pricing::parse(&BUNDLED.replace("0.125", invalid)).is_err());
        }
        assert!(Pricing::parse(&BUNDLED.replace("UltrafastAfter", "Missing")).is_err());
    }
}

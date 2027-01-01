//! Parse one complete JSONL record. Borrow the wire fields only for this call.
use crate::model::{CONFLICT_ACCOUNT, Context, Event, Limit, Usage, key};
use chrono::{DateTime, Datelike};
use memchr::memchr2;
use serde::Deserialize;
use serde_json::value::RawValue;
use std::borrow::Cow;

type Field<'a> = Option<&'a RawValue>;

// The writer puts timestamp and type first. In this common layout we can skip
// MB-sized message bodies after checking only the direct discriminators. Never
// accept a billable record via this shortcut. Reordered or escaped keys fall
// through to serde, as do escaped string values.
fn plain_string(bytes: &[u8]) -> Option<(&[u8], &[u8])> {
    let i = memchr2(b'"', b'\\', &bytes[..bytes.len().min(96)])?;
    let value = &bytes[..i];
    (bytes[i] == b'"'
        && !value.is_empty()
        && value.iter().all(u8::is_ascii_graphic)
        && matches!(bytes.get(i + 1), Some(b',' | b'}')))
    .then_some((value, &bytes[i + 1..]))
}

fn unrelated(line: &[u8]) -> Option<bool> {
    let body = line.strip_prefix(b"{")?;
    let body = if let Some(rest) = body.strip_prefix(br#""timestamp":""#) {
        plain_string(rest)?.1.strip_prefix(b",")?
    } else {
        body
    };
    // Recent writers add a numeric sequence number at the root. Match only
    // the known envelope. Never search inside item content for a discriminator.
    let body = if let Some(seq) = body.strip_prefix(br#""ordinal":"#) {
        let end = memchr::memchr(b',', &seq[..seq.len().min(21)])?;
        if end == 0 || !seq[..end].iter().all(u8::is_ascii_digit) {
            return None;
        }
        &seq[end + 1..]
    } else {
        body
    };
    let (kind, tail) = plain_string(body.strip_prefix(br#""type":""#)?)?;
    match kind {
        b"event_msg" => {
            let (subtype, _) = plain_string(tail.strip_prefix(br#","payload":{"type":""#)?)?;
            Some(!matches!(
                subtype,
                b"token_count" | b"thread_settings_applied"
            ))
        }
        b"token_usage_record" | b"session_meta" | b"turn_context" => Some(false),
        _ => Some(true),
    }
}

/// True only after reading a complete, direct, non-accounting discriminator.
/// A short prefix or noncanonical key order must go through the full reader.
pub fn ignorable_prefix(prefix: &[u8]) -> bool {
    let bytes = prefix.strip_prefix(b"\xef\xbb\xbf").unwrap_or(prefix);
    unrelated(bytes.trim_ascii_start()) == Some(true)
}

#[derive(Deserialize)]
struct Envelope<'a> {
    #[serde(borrow, rename = "type")]
    kind: Cow<'a, str>,
    timestamp: Field<'a>,
    payload: Field<'a>,
}

#[derive(Deserialize)]
struct Payload<'a> {
    #[serde(borrow, rename = "type")]
    kind: Field<'a>,
    id: Field<'a>,
    thread_id: Field<'a>,
    account_id: Field<'a>,
    creator_account_id: Field<'a>,
    account_scoped: Field<'a>,
    parent_thread_id: Field<'a>,
    forked_from_id: Field<'a>,
    model: Field<'a>,
    service_tier: Field<'a>,
    thread_settings: Field<'a>,
    response_id: Field<'a>,
    usage: Field<'a>,
    rate_limits: Field<'a>,
}

// Derived struct deserializers also accept positional arrays. The log format
// requires named object fields at every level, including counter details.
fn object<'a, T: Deserialize<'a>>(raw: Field<'a>) -> Option<T> {
    let s = raw?.get();
    if !s.starts_with('{') {
        return None;
    }
    serde_json::from_str(s).ok()
}

fn text(raw: Field<'_>) -> Option<Cow<'_, str>> {
    let s = raw?.get();
    let inner = s.strip_prefix('"')?.strip_suffix('"')?;
    if inner.contains('\\') {
        serde_json::from_str(s).ok().map(Cow::Owned)
    } else {
        Some(Cow::Borrowed(inner))
    }
}

fn timestamp(raw: Field<'_>) -> Option<i64> {
    let ts = DateTime::parse_from_rfc3339(&text(raw)?)
        .ok()?
        .timestamp_millis();
    // Calendar buckets use SQLite strftime in UTC+8. A valid UTC year may
    // roll into year 10000 there and turn the entire grouped key into NULL.
    let local = DateTime::from_timestamp_millis(ts + 8 * 3_600_000)?;
    (0..=9999).contains(&local.year()).then_some(ts)
}

fn hashed_id(raw: Field<'_>) -> Option<String> {
    let id = text(raw)?;
    if id.is_empty() || id.chars().any(|c| c.is_control() || c.is_whitespace()) {
        return None;
    }
    Some(key(&id))
}

fn inherited_id(raw: Field<'_>, fallback: &str) -> String {
    if raw.is_some() {
        hashed_id(raw).unwrap_or_default()
    } else {
        fallback.to_owned()
    }
}

// Labels are the only plain text that can outlive this call. Preserve case
// for pricing. An invalid explicit override must not silently inherit a rate.
fn label(raw: Field<'_>, fallback: &str) -> String {
    if raw.is_none() {
        return fallback.to_owned();
    }
    match text(raw) {
        Some(s)
            if !s.is_empty()
                && s.len() <= 96
                && s.bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b)) =>
        {
            s.into_owned()
        }
        _ => "unknown".to_owned(),
    }
}

fn settings(p: &Payload<'_>, ctx: &mut Context) {
    ctx.model = label(p.model, &ctx.model);
    ctx.tier = label(p.service_tier, &ctx.tier);
    ctx.account = inherited_id(p.account_id, &ctx.account);
}

#[derive(Deserialize)]
struct Counters<'a> {
    input_tokens: i64,
    output_tokens: i64,
    cached_input_tokens: Option<i64>,
    cache_write_input_tokens: Option<i64>,
    reasoning_output_tokens: Option<i64>,
    total_tokens: Option<i64>,
    #[serde(borrow)]
    input_tokens_details: Field<'a>,
    output_tokens_details: Field<'a>,
}

#[derive(Deserialize)]
struct InputDetails {
    cached_tokens: Option<i64>,
}

#[derive(Deserialize)]
struct OutputDetails {
    reasoning_tokens: Option<i64>,
}

fn usage(p: Payload<'_>, ts: i64, ctx: &Context) -> Option<Event> {
    let u: Counters = object(p.usage)?;
    let input = u.input_tokens;
    let output = u.output_tokens;
    let total = input.checked_add(output)?;
    let cached = match u.input_tokens_details {
        None => None,
        field => object::<InputDetails>(field)?.cached_tokens,
    };
    let mut missing_details = 0;
    let mut detail = |flat: Option<i64>, nested: Option<i64>, flag: u8| match (flat, nested) {
        (Some(a), Some(b)) if a != b => None,
        (None, None) => {
            missing_details |= flag;
            Some(0)
        }
        _ => flat.or(nested),
    };
    let cache = detail(u.cached_input_tokens, cached, Usage::CACHE_MISSING)?;
    let write = detail(u.cache_write_input_tokens, None, Usage::WRITE_MISSING)?;
    let reasoned = match u.output_tokens_details {
        None => None,
        field => object::<OutputDetails>(field)?.reasoning_tokens,
    };
    let reasoning = detail(
        u.reasoning_output_tokens,
        reasoned,
        Usage::REASONING_MISSING,
    )?;
    if input < 0
        || output < 0
        || total > i64::from(i32::MAX)
        || u.total_tokens.unwrap_or(total) != total
        || !(0..=input).contains(&cache)
        || !(0..=input - cache).contains(&write)
        || !(0..=output).contains(&reasoning)
    {
        return None;
    }

    let Some(id) = hashed_id(p.response_id) else {
        return Some(Event::MissingId);
    };
    Some(Event::Usage(Usage {
        id,
        ts,
        input,
        output,
        cache,
        write,
        reasoning,
        missing_details,
        model: label(p.model, &ctx.model),
        tier: label(p.service_tier, &ctx.tier),
        account: inherited_id(p.account_id, &ctx.account),
        session: inherited_id(p.thread_id, &ctx.session),
        creator: ctx.creator.clone(),
    }))
}

#[derive(Deserialize)]
struct RateLimits<'a> {
    #[serde(borrow)]
    limit_id: Field<'a>,
    plan_type: Field<'a>,
    account_id: Field<'a>,
    primary: Field<'a>,
    secondary: Field<'a>,
}

#[derive(Deserialize)]
struct Window {
    resets_at: i64,
    window_minutes: i64,
    used_percent: f64,
}

fn meter(p: Payload<'_>, ts: i64, ctx: &Context) -> Option<Vec<Limit>> {
    if p.rate_limits.is_none() {
        return Some(vec![]);
    }
    let r: RateLimits = object(p.rate_limits)?;
    if r.limit_id.is_some() && !matches!(text(r.limit_id)?.as_ref(), "" | "codex") {
        return Some(vec![]);
    }
    let plan = match r.plan_type {
        None => String::new(),
        field => {
            let name = text(field)?;
            let name = name.trim();
            if name.len() > 64
                || !name
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"-_".contains(&b))
            {
                return None;
            }
            name.to_ascii_lowercase()
        }
    };
    let account = match (hashed_id(p.account_id), hashed_id(r.account_id)) {
        (Some(a), Some(b)) if a != b => CONFLICT_ACCOUNT.to_owned(),
        (Some(a), _) | (_, Some(a)) => a,
        (None, None) => inherited_id(r.account_id.or(p.account_id), &ctx.account),
    };
    let mut out: Vec<Limit> = Vec::with_capacity(2);
    for slot in [r.primary, r.secondary] {
        let Some(w) = object::<Window>(slot) else {
            continue;
        };
        let (reset, minutes, used) = (w.resets_at, w.window_minutes, w.used_percent);
        if !(1_000_000_000..=20_000_000_000).contains(&reset)
            || !(1..=366 * 24 * 60).contains(&minutes)
            || !(0.0..=100.0).contains(&used)
            || ts < (reset - minutes * 60 - 30) * 1000
            || ts >= reset * 1000
        {
            continue;
        }
        // Identical slots are redundant. Different percentages at the same
        // millisecond must reach both the latest-reading and request folds.
        if !out
            .iter()
            .any(|v| v.minutes == minutes && v.reset == reset && v.used == used)
        {
            out.push(Limit {
                ts,
                reset,
                minutes,
                used,
                plan: plan.clone(),
                account: account.clone(),
            });
        }
    }
    if out.is_empty() && (r.primary.is_some() || r.secondary.is_some()) {
        return None;
    }
    Some(out)
}

fn damaged(ctx: &mut Context) -> Event {
    // An unreadable discriminator could have changed session settings.
    ctx.model = "unknown".into();
    ctx.tier = "unknown".into();
    ctx.account.clear();
    Event::Invalid
}

pub fn parse(line: &[u8], ctx: &mut Context) -> Event {
    let line = line.strip_prefix(b"\xef\xbb\xbf").unwrap_or(line);
    if line.trim_ascii().is_empty() || unrelated(line) == Some(true) {
        return Event::Skip;
    }
    if !line.trim_ascii_start().starts_with(b"{") {
        return damaged(ctx);
    }
    let Ok(e) = serde_json::from_slice::<Envelope>(line) else {
        return damaged(ctx);
    };
    let p = object::<Payload>(e.payload);
    match e.kind.as_ref() {
        "session_meta" => {
            *ctx = Context::default();
            let Some(p) = p else { return damaged(ctx) };
            ctx.session = hashed_id(p.id).unwrap_or_default();
            ctx.account = hashed_id(p.account_id).unwrap_or_default();
            // A creator is not proof that a request used this account.
            if p.account_scoped.map(RawValue::get) == Some("true")
                && p.forked_from_id.is_none()
                && p.parent_thread_id.is_none()
            {
                ctx.creator = hashed_id(p.creator_account_id).unwrap_or_default();
            }
            Event::Boundary
        }
        "turn_context" => {
            let Some(p) = p else { return damaged(ctx) };
            settings(&p, ctx);
            Event::Boundary
        }
        "token_usage_record" => timestamp(e.timestamp)
            .and_then(|ts| usage(p?, ts, ctx))
            .unwrap_or(Event::Invalid),
        "event_msg" => {
            let Some(p) = p else { return damaged(ctx) };
            match text(p.kind).as_deref() {
                Some("thread_settings_applied") => {
                    let Some(s) = object::<Payload>(p.thread_settings) else {
                        return damaged(ctx);
                    };
                    settings(&s, ctx);
                    Event::Boundary
                }
                // The legacy info totals and deltas are deliberately not fields
                // of Payload. A token_count can only create a meter boundary.
                Some("token_count") => timestamp(e.timestamp)
                    .and_then(|ts| meter(p, ts, ctx))
                    .map(Event::Meter)
                    .unwrap_or(Event::InvalidMeter),
                Some(kind) if !kind.trim().is_empty() => Event::Skip,
                _ => damaged(ctx),
            }
        }
        kind if kind.trim().is_empty() => damaged(ctx),
        _ => Event::Skip,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const TS: i64 = 1_767_225_600_123;
    const COUNTS: &str = r#"{"input_tokens":12,"output_tokens":8}"#;
    const SHORT: &str = r#"{"resets_at":1767226100,"window_minutes":300,"used_percent":49.75}"#;
    const LONG: &str = r#"{"resets_at":1767236100,"window_minutes":10080,"used_percent":16}"#;

    fn request(ctx: &mut Context, fields: &str, counts: &str) -> Event {
        let line = format!(
            "\u{feff}{{\"timestamp\":\"2026-01-01T08:00:00.123456+08:00\",\"type\":\"token_usage_record\",\"payload\":{{{fields}\"usage\":{counts}}}}}\r"
        );
        parse(line.as_bytes(), ctx)
    }

    fn bill(counts: &str) -> Event {
        request(&mut Context::default(), r#""response_id":"r","#, counts)
    }

    fn snapshot(limits: &str) -> Event {
        let line = format!(
            r#"{{"timestamp":"2026-01-01T00:00:00.123Z","type":"event_msg","payload":{{"type":"token_count","info":{{"total_token_usage":{{"total_tokens":9000}}}},"rate_limits":{limits}}}}}"#
        );
        parse(line.as_bytes(), &mut Context::default())
    }

    #[test]
    fn prefix_filter_requires_a_complete_unrelated_discriminator() {
        for ignored in [
            r#"{"timestamp":"2026-01-01T00:00:00Z","type":"response_item","payload":"#,
            r#"{"type":"event_msg","payload":{"type":"agent_message","message":"#,
            "\u{feff}  {\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",",
        ] {
            assert!(ignorable_prefix(ignored.as_bytes()));
        }
        for candidate in [
            r#"{"timestamp":"2026-01-01T00:00:00Z","type":"token_usage_record","payload":{}"#,
            r#"{"type":"event_msg","payload":{"type":"token_count","info":{}"#,
            r#"{"type":"event_msg","payload":{"type":"thread_settings_applied","thread_settings":{}"#,
            r#"{"type":"turn_context","payload":{}"#,
            r#"{"type":"session_meta","payload":{}"#,
            r#"{"type":"event_msg","payload":{"type":"token_\u0063ount","info":{}"#,
            r#"{"payload":{"type":"response_item"},"type":"token_usage_record"}"#,
            r#"{"timestamp":"broken\"","type":"response_item","payload":"#,
        ] {
            for n in 0..=candidate.len() {
                assert!(
                    !ignorable_prefix(&candidate.as_bytes()[..n]),
                    "{candidate} at {n}"
                );
            }
        }
    }

    #[test]
    fn empty_and_malformed_lines_keep_accounting_boundaries_distinct() {
        let mut ctx = Context::default();
        assert_eq!(parse(b"\xef\xbb\xbf \t\r", &mut ctx), Event::Skip);
        for bad in [
            r#"{"type":"event_msg","payload":{"type":"token_count"}}"#,
            r#"{"type":"event_msg","timestamp":"bad","payload":{"type":"token_count"}}"#,
        ] {
            assert_eq!(parse(bad.as_bytes(), &mut ctx), Event::InvalidMeter);
        }
        for bad in [
            r#"{"type":"event_msg","payload":{"type":" "}}"#,
            r#"{"type":"token_usage_record","type":"response_item"}"#,
            r#"{"type":"token_usage_record","payload":false}"#,
            r#"{"type":"event_msg","payload":{"type":"thread_settings_applied"}}"#,
            r#"{"type":"session_meta","payload":["s"]}"#,
            r#"{"type":""}"#,
            r#"{"type":"#,
        ] {
            assert_eq!(parse(bad.as_bytes(), &mut ctx), Event::Invalid);
        }
        assert_eq!(parse(b"\xff", &mut ctx), Event::Invalid);
    }

    #[test]
    fn context_and_override_do_not_leak_message_fields() {
        let mut ctx = Context::default();
        for line in [
            r#"{"type":"session_meta","payload":{"id":"s","account_id":"a","account_scoped":true,"creator_account_id":"c","cwd":"PRIVATE","instructions":"PRIVATE"}}"#,
            r#"{"type":"turn_context","payload":{"model":"gpt-6.3-astra","service_tier":"default","text":"PRIVATE"}}"#,
            r#"{"type":"event_msg","payload":{"type":"thread_settings_applied","thread_settings":{"model":null,"service_tier":"priority"}}}"#,
        ] {
            assert_eq!(parse(line.as_bytes(), &mut ctx), Event::Boundary);
        }
        let saved = ctx.clone();
        let Event::Usage(row) = request(
            &mut ctx,
            r#""response_id":"r","thread_id":"s2","account_id":"a2","model":"gpt-6-sol","service_tier":null,"prompt":"PRIVATE","#,
            COUNTS,
        ) else {
            panic!()
        };
        assert_eq!(
            row,
            Usage {
                id: key("r"),
                ts: TS,
                model: "gpt-6-sol".into(),
                tier: "priority".into(),
                input: 12,
                output: 8,
                missing_details: Usage::CACHE_MISSING
                    | Usage::WRITE_MISSING
                    | Usage::REASONING_MISSING,
                session: key("s2"),
                account: key("a2"),
                creator: key("c"),
                ..Usage::default()
            }
        );
        assert_eq!(ctx, saved);
        let Event::Usage(row) = request(&mut ctx, r#""response_id":"r2","#, COUNTS) else {
            panic!()
        };
        assert_eq!(
            (row.session, row.account, row.model),
            (key("s"), key("a"), "gpt-6.3-astra".into())
        );
        assert!(!serde_json::to_string(&ctx).unwrap().contains("PRIVATE"));
    }

    #[test]
    fn creator_is_separate_and_never_inherited_from_a_fork_or_unscoped_session() {
        let mut ctx = Context::default();
        for (meta, expected) in [
            (r#""account_scoped":true"#, key("creator")),
            (r#""account_scoped":false"#, String::new()),
            (r#""account_scoped":"true""#, String::new()),
            (
                r#""account_scoped":true,"forked_from_id":"fork""#,
                String::new(),
            ),
            (
                r#""account_scoped":true,"parent_thread_id":"parent""#,
                String::new(),
            ),
        ] {
            let line = format!(
                r#"{{"type":"session_meta","payload":{{"creator_account_id":"creator",{meta}}}}}"#
            );
            assert_eq!(parse(line.as_bytes(), &mut ctx), Event::Boundary);
            assert_eq!(ctx.creator, expected);
            assert!(ctx.account.is_empty());
        }
    }

    #[test]
    fn labels_do_not_suppress_valid_usage_or_reuse_a_stale_rate() {
        let mut ctx = Context {
            model: "prior".into(),
            tier: "fast".into(),
            ..Context::default()
        };
        for fields in [
            r#""response_id":"r","model":true,"service_tier":"","#,
            r#""response_id":"r","model":"PRIVATE text","service_tier":{"foo":1},"#,
            r#""response_id":"r","model":"\ud800","service_tier":" ","#,
        ] {
            let Event::Usage(row) = request(&mut ctx, fields, COUNTS) else {
                panic!()
            };
            assert_eq!(
                (row.model.as_str(), row.tier.as_str()),
                ("unknown", "unknown")
            );
        }
        assert_eq!(
            parse(br#"{"type":"turn_context","payload":false}"#, &mut ctx),
            Event::Invalid
        );
        assert_eq!(
            (ctx.model.as_str(), ctx.tier.as_str()),
            ("unknown", "unknown")
        );
    }

    #[test]
    fn requires_a_direct_stable_response_id_and_root_timestamp() {
        for fields in [
            "",
            r#""id":"r","#,
            r#""response_id":null,"#,
            r#""response_id":"   ","#,
            r#""response_id":2,"#,
            r#""thread_id":"s","other":{"response_id":"r"},"#,
        ] {
            assert_eq!(
                request(&mut Context::default(), fields, COUNTS),
                Event::MissingId
            );
        }
        for stamp in ["null", "1767225600", r#""2026-01-01T00:00:00""#, r#""bad""#] {
            let line = format!(
                r#"{{"type":"token_usage_record","timestamp":{stamp},"payload":{{"timestamp":"2026-01-01T00:00:00Z","response_id":"r","usage":{COUNTS}}}}}"#
            );
            assert_eq!(
                parse(line.as_bytes(), &mut Context::default()),
                Event::Invalid
            );
        }
    }

    #[test]
    fn counters_include_read_write_reasoning_and_require_agreement() {
        let Event::Usage(row) = bill(
            r#"{
            "input_tokens":12,"output_tokens":8,"total_tokens":20,
            "cached_input_tokens":9,"input_tokens_details":{"cached_tokens":9},
            "cache_write_input_tokens":3,"output_tokens_details":{"reasoning_tokens":8}
        }"#,
        ) else {
            panic!()
        };
        assert_eq!(
            (row.input, row.cache, row.write, row.output, row.reasoning),
            (12, 9, 3, 8, 8)
        );
        let Event::Usage(row) = bill(
            r#"{"input_tokens":12,"output_tokens":8,"total_tokens":null,"cached_input_tokens":null,"input_tokens_details":null,"reasoning_output_tokens":4,"output_tokens_details":{"reasoning_tokens":null}}"#,
        ) else {
            panic!()
        };
        assert_eq!((row.cache, row.reasoning), (0, 4));
        for bad in [
            r#""cached_input_tokens":13"#,
            r#""cached_input_tokens":"1""#,
            r#""cached_input_tokens":-1"#,
            r#""cache_write_input_tokens":false"#,
            r#""cache_write_input_tokens":5,"cached_input_tokens":8"#,
            r#""input_tokens_details":[2]"#,
            r#""input_tokens_details":{"cached_tokens":1.0}"#,
            r#""cached_input_tokens":1,"input_tokens_details":{"cached_tokens":2}"#,
            r#""output_tokens_details":{"reasoning_tokens":-1}"#,
            r#""reasoning_output_tokens":1,"output_tokens_details":{"reasoning_tokens":0}"#,
            r#""reasoning_output_tokens":9"#,
            r#""total_tokens":19"#,
            r#""total_tokens":"20""#,
            r#""input_tokens":12"#,
        ] {
            let invalid = format!(r#"{{"input_tokens":12,"output_tokens":8,{bad}}}"#);
            assert_eq!(bill(&invalid), Event::Invalid, "{invalid}");
        }
        for bad in [
            r#"{"input_tokens":1.0,"output_tokens":1}"#,
            r#"{"input_tokens":1,"output_tokens":1e1}"#,
            r#"{"input_tokens":-1,"output_tokens":1}"#,
            r#"{"input_tokens":2147483647,"output_tokens":1}"#,
            r#"{"input_tokens":9223372036854775807,"output_tokens":1}"#,
            r#"{"input_tokens":18446744073709551616,"output_tokens":1}"#,
            r#"{"output_tokens":1}"#,
            r#"{"input_tokens":1}"#,
            r#"[1,2]"#,
            "null",
        ] {
            assert_eq!(bill(bad), Event::Invalid, "{bad}");
        }
    }

    #[test]
    fn unrelated_messages_with_nested_usage_never_count() {
        let nested = format!(
            r#"{{"type":"token_usage_record","timestamp":"2026-01-01T00:00:00Z","payload":{{"response_id":"r","usage":{COUNTS}}}}}"#
        );
        let mut ctx = Context::default();
        for line in [
            format!(
                r#"{{"timestamp":"2026-01-01T00:00:00Z","type":"response_item","payload":{nested}}}"#
            ),
            format!(
                r#"{{"type":"event_msg","payload":{{"type":"user_message","data":{nested}}}}}"#
            ),
            format!(
                r#"{{"payload":{{"data":{nested},"type":"agent_message"}},"type":"event_msg"}}"#
            ),
        ] {
            assert_eq!(parse(line.as_bytes(), &mut ctx), Event::Skip);
        }
        let line = format!(
            r#"{{"payload":{{"noise":"{}","usage":{COUNTS},"response_id":"r"}},"timestamp":"2026-01-01T00:00:00Z","t\u0079pe":"token_\u0075sage_record"}}"#,
            "x".repeat(1_100_000)
        );
        assert!(matches!(parse(line.as_bytes(), &mut ctx), Event::Usage(_)));
        for bad in [
            format!(r#"{{"nested":{nested}}}"#),
            format!("{nested} trailing"),
            format!("[{nested}]"),
        ] {
            assert_eq!(parse(bad.as_bytes(), &mut ctx), Event::Invalid);
        }
    }

    #[test]
    fn token_count_is_only_a_snapshot_and_never_usage() {
        for empty in [
            "null",
            "{}",
            r#"{"primary":null}"#,
            r#"{"limit_id":"other","primary":false}"#,
        ] {
            assert_eq!(snapshot(empty), Event::Meter(Vec::new()));
        }
        let Event::Meter(rows) = snapshot(&format!(
            r#"{{"limit_id":"codex","plan_type":" Pro ","account_id":"a","primary":{SHORT},"secondary":{LONG}}}"#
        )) else {
            panic!()
        };
        assert_eq!(rows.len(), 2);
        assert_eq!(
            rows[0],
            Limit {
                ts: TS,
                minutes: 300,
                reset: 1_767_226_100,
                used: 49.75,
                plan: "pro".into(),
                account: key("a")
            }
        );
        assert_eq!((rows[1].minutes, rows[1].used), (10080, 16.0));
        let larger = SHORT.replace("49.75", "60");
        let Event::Meter(rows) =
            snapshot(&format!(r#"{{"primary":{SHORT},"secondary":{larger}}}"#))
        else {
            panic!()
        };
        assert_eq!(rows.len(), 2);
        assert_eq!((rows[0].used, rows[1].used), (49.75, 60.0));
        let Event::Meter(rows) = snapshot(&format!(r#"{{"primary":{SHORT},"secondary":{SHORT}}}"#))
        else {
            panic!()
        };
        assert_eq!(rows.len(), 1);
        let Event::Meter(rows) = snapshot(&format!(r#"{{"primary":false,"secondary":{LONG}}}"#))
        else {
            panic!()
        };
        assert_eq!(rows[0].minutes, 10080);
    }

    #[test]
    fn windows_use_observation_time_and_bound_all_fields() {
        for bad in [
            SHORT.replace("1767226100", "1767225600"),
            SHORT.replace("1767226100", "1767243631"),
            SHORT.replace("300", "0"),
            SHORT.replace("300", "9223372036854775807"),
            SHORT.replace("49.75", "100.01"),
            SHORT.replace("49.75", "-1"),
            SHORT.replace("49.75", "\"50\""),
            SHORT.replace("49.75", "1e9999"),
            r#"[1767226100,300,10]"#.into(),
        ] {
            assert_eq!(
                snapshot(&format!(r#"{{"primary":{bad}}}"#)),
                Event::InvalidMeter,
                "{bad}"
            );
        }
        for bad in ["42", r#"{"plan_type":true}"#, r#"{"limit_id":1}"#] {
            assert_eq!(snapshot(bad), Event::InvalidMeter);
        }
        let early = SHORT.replace("1767226100", "1767243630");
        assert!(
            matches!(snapshot(&format!(r#"{{"primary":{early}}}"#)), Event::Meter(rows) if rows.len() == 1)
        );
    }
}

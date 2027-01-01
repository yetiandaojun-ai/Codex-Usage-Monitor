//! Only a sanitized app-server usage reply reaches this module.
use crate::transport::Fault;
use crate::worker::Data;
use codex_meter::model::{Limit, key};
use serde_json::Value;
const TTL: i64 = 600_000;
#[derive(Clone, Debug)]
pub struct Live {
    pub ts: i64,
    pub limits: Vec<Limit>,
    pub owner: String,
    pub restricted: bool,
    /// At least one supplied window lacks its duration or reset. Only
    /// complete windows may be displayed, without inferring availability.
    pub partial: bool,
    pub identified: bool,
}
impl Live {
    pub fn valid(&self, now: i64) -> bool {
        (0..TTL).contains(&(now - self.ts)) && self.limits.iter().any(|w| now < w.reset * 1000)
    }
    pub fn changed(&self, data: &Data) -> bool {
        let Some(s) = &data.snapshot else {
            return false;
        };
        if data.error.is_some() || data.cached || s.clock_regressed {
            return false;
        }
        // A newer observation of a different account, plan or reset invalidates
        // the display. It never claims the new account on its own.
        s.last_observed
            .iter()
            .filter(|q| q.ts > self.ts && q.ts <= s.committed_ms)
            .any(|q| {
                (!q.account.is_empty() && q.account != self.owner)
                    || (!q.plan.is_empty() && q.plan != self.limits[0].plan)
                    || self
                        .limits
                        .iter()
                        .find(|v| v.minutes == q.minutes)
                        .is_some_and(|v| (q.reset - v.reset).abs() > 30 || q.used + 1.0 < v.used)
            })
    }
}
fn label(x: &Value) -> Result<String, Fault> {
    if x.is_null() {
        return Ok(String::new());
    }
    let s = x
        .as_str()
        .ok_or(Fault::Protocol)?
        .trim()
        .to_ascii_lowercase();
    if s.len() > 64
        || !s
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"-_".contains(&b))
    {
        return Err(Fault::Protocol);
    }
    Ok(s)
}

fn restricted(snapshot: &Value) -> bool {
    snapshot["ordinaryUsageAllowed"] == false
        || snapshot["spendControlReached"] == true
        || !snapshot["rateLimitReachedType"].is_null()
}

fn nullable_int(v: &Value, range: std::ops::RangeInclusive<i64>) -> Result<Option<i64>, Fault> {
    if v.is_null() {
        return Ok(None);
    }
    let n = v
        .as_i64()
        .filter(|n| range.contains(n))
        .ok_or(Fault::Protocol)?;
    Ok(Some(n))
}

pub fn parse(v: &Value, now_ms: i64) -> Result<Live, Fault> {
    let id = v["accountHash"].as_str();
    let hash = id
        .or_else(|| v["fallbackHash"].as_str())
        .ok_or(Fault::Protocol)?;
    if hash.len() != 32 || !hash.bytes().all(|x| x.is_ascii_hexdigit()) {
        return Err(Fault::Protocol);
    }
    let owner = if id.is_some() {
        hash.to_owned()
    } else {
        key(&format!("fallback/{hash}"))
    };
    let bucket = match &v["rateLimitsByLimitId"] {
        Value::Object(map) => map.get("codex").ok_or(Fault::Protocol)?,
        Value::Null => &v["rateLimits"],
        _ => return Err(Fault::Protocol),
    };
    if !matches!(label(&bucket["limitId"])?.as_str(), "" | "codex") {
        return Err(Fault::Protocol);
    }
    let login = label(&v["planType"])?;
    let mut plan = label(&bucket["planType"])?;
    if plan.is_empty() {
        plan = login;
    } else if !login.is_empty() && login != plan {
        return Err(Fault::AccountChanged);
    }
    if plan.is_empty() {
        return Err(Fault::Protocol);
    }
    // The keyed view owns the windows. A missing or negative flag there
    // cannot clear an explicit restriction on the same legacy bucket.
    let legacy = &v["rateLimits"];
    let same_bucket = legacy["limitId"]
        .as_str()
        .is_some_and(|s| s.trim().eq_ignore_ascii_case("codex"));
    let restricted = v["ordinaryUsageAllowed"] == false
        || restricted(bucket)
        || (same_bucket && restricted(legacy));
    let mut limits: Vec<Limit> = Vec::new();
    let mut partial = false;
    for slot in ["primary", "secondary"] {
        let win = &bucket[slot];
        if win.is_null() {
            continue;
        }
        let used = win["usedPercent"].as_f64().ok_or(Fault::Protocol)?;
        if !(0.0..=100.0).contains(&used) {
            return Err(Fault::Protocol);
        }
        let (Some(minutes), Some(reset)) = (
            nullable_int(&win["windowDurationMins"], 1..=527040)?,
            nullable_int(&win["resetsAt"], 1_000_000_000..=20_000_000_000)?,
        ) else {
            partial = true;
            continue;
        };
        if now_ms >= reset * 1000 {
            continue;
        }
        if now_ms < (reset - minutes * 60 - 30) * 1000 {
            return Err(Fault::Protocol);
        }
        let q = Limit {
            ts: now_ms,
            plan: plan.clone(),
            minutes,
            reset,
            used,
            account: owner.clone(),
        };
        if let Some(w) = limits.iter().find(|w| w.minutes == minutes) {
            if w != &q {
                return Err(Fault::Protocol);
            }
        } else {
            limits.push(q);
        }
    }
    if limits.is_empty() {
        return Err(Fault::Protocol);
    }
    Ok(Live {
        ts: now_ms,
        limits,
        owner,
        restricted,
        partial,
        identified: id.is_some(),
    })
}
pub fn fault(f: Fault) -> &'static str {
    match f {
        Fault::Missing => "未找到受信任的 Codex 客户端",
        Fault::LoggedOut => "请先在 Codex 中登录 ChatGPT 账号",
        Fault::AccountChanged => "账号发生变化，等待重新核对",
        Fault::QuotaChanged => "额度发生变化，等待重新核对",
        Fault::Timeout => "在线查额超时，稍后重试",
        Fault::Offline => "无法连接额度服务，稍后重试",
        Fault::Protocol => "无法核实 Codex 额度窗口",
        Fault::Cancelled => "已停止查额",
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    const NOW: i64 = 1_800_000_000_000;
    fn payload() -> Value {
        json!({"accountHash":key("one"),"planType":"plus","rateLimits":{"limitId":"other"},"rateLimitsByLimitId":{"codex":{"limitId":"codex","planType":"plus","primary":{"usedPercent":98.5,"windowDurationMins":300,"resetsAt":1800001000},"secondary":{"usedPercent":42,"windowDurationMins":10080,"resetsAt":1800040000}}}})
    }
    #[test]
    fn chooses_exact_bucket_and_reading() {
        let q = parse(&payload(), NOW).unwrap();
        assert_eq!(q.limits.len(), 2);
        assert_eq!(q.limits[0].used, 98.5);
        assert!(q.valid(NOW));
        assert!(!q.valid(NOW + TTL));
        assert!(!q.valid(NOW - 1));
        let mut v = payload();
        v["rateLimitsByLimitId"] = json!({"other":{}});
        v["rateLimits"] = payload()["rateLimitsByLimitId"]["codex"].clone();
        assert!(parse(&v, NOW).is_err());
        v["rateLimitsByLimitId"] = Value::Null;
        assert_eq!(parse(&v, NOW).unwrap().limits.len(), 2);
    }
    #[test]
    fn missing_is_not_zero() {
        for val in [Value::Null, json!(-1), json!(100.1), json!("9")] {
            let mut v = payload();
            v["rateLimitsByLimitId"]["codex"]["primary"]["usedPercent"] = val;
            assert!(parse(&v, NOW).is_err());
        }
        let mut v = payload();
        v["planType"] = json!("pro");
        assert!(matches!(parse(&v, NOW), Err(Fault::AccountChanged)));
    }
    #[test]
    fn nullable_window_fields_preserve_the_other_window_without_implying_availability() {
        for (missing, complete, expected) in [
            ("primary", "secondary", 10080),
            ("secondary", "primary", 300),
        ] {
            for field in ["windowDurationMins", "resetsAt"] {
                let mut v = payload();
                let bucket = &mut v["rateLimitsByLimitId"]["codex"];
                bucket[missing][field] = Value::Null;
                bucket[missing]["usedPercent"] = json!(100);
                bucket[complete]["usedPercent"] = json!(0);
                let q = parse(&v, NOW).unwrap();
                assert!(q.partial && !q.restricted && q.valid(NOW));
                assert_eq!(q.limits.len(), 1);
                assert_eq!(q.limits[0].minutes, expected);
                assert_eq!(q.limits[0].used, 0.);
                v["rateLimitsByLimitId"]["codex"][complete] = Value::Null;
                assert!(matches!(parse(&v, NOW), Err(Fault::Protocol)));
            }
        }
        let mut v = payload();
        v["rateLimitsByLimitId"]["codex"]["secondary"] = Value::Null;
        assert!(!parse(&v, NOW).unwrap().partial);
        v["rateLimitsByLimitId"]["codex"]["secondary"] =
            json!({"usedPercent":0, "windowDurationMins":0, "resetsAt":null});
        assert!(matches!(parse(&v, NOW), Err(Fault::Protocol)));
    }
    #[test]
    fn explicit_restrictions_survive_mirrored_bucket_disagreement() {
        for (field, blocked, clear) in [
            ("spendControlReached", json!(true), json!(false)),
            ("ordinaryUsageAllowed", json!(false), json!(true)),
            (
                "rateLimitReachedType",
                json!("rate_limit_reached"),
                Value::Null,
            ),
        ] {
            let mut v = payload();
            v["rateLimits"][field] = blocked.clone();
            // A different bucket must have no effect on codex.
            assert!(!parse(&v, NOW).unwrap().restricted);
            v["rateLimits"]["limitId"] = json!("codex");
            assert!(parse(&v, NOW).unwrap().restricted);
            v["rateLimitsByLimitId"]["codex"][field] = clear.clone();
            assert!(parse(&v, NOW).unwrap().restricted);
            v["rateLimits"][field] = clear;
            v["rateLimitsByLimitId"]["codex"][field] = blocked;
            assert!(parse(&v, NOW).unwrap().restricted);
        }
    }
    #[test]
    fn expired_and_restricted() {
        let mut v = payload();
        v["ordinaryUsageAllowed"] = json!(false);
        let q = parse(&v, NOW + 1_000_000).unwrap();
        assert_eq!(q.limits.len(), 1);
        assert!(q.restricted);
        assert!(parse(&v, NOW + 40_000_000).is_err());
    }
}

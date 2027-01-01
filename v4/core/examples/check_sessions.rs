//! Local-only, opt-in ledger cross-check. Never print names, identities or private paths.
use anyhow::{Context, Result, ensure};
use codex_meter::{Engine, sessions};
use std::{env, path::PathBuf, sync::atomic::AtomicBool, time::Instant};
fn main() -> Result<()> {
    ensure!(
        env::args().nth(1).as_deref() == Some("--local"),
        "需要明确选择本机检查"
    );
    let home = env::var_os("CODEX_HOME")
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
        .unwrap_or(PathBuf::from(env::var_os("USERPROFILE").context("无目录")?).join(".codex"));
    let profile = Engine::profile_id(&home)?;
    let db = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .unwrap()
        .join("run/data")
        .join(&profile)
        .join("usage.sqlite");
    let c = rusqlite::Connection::open_with_flags(&db, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    let snapshot: codex_meter::Snapshot = serde_json::from_str(&c.query_row(
        "SELECT v FROM meta WHERE k='snapshot'",
        [],
        |r| r.get::<_, String>(0),
    )?)?;
    drop(c);
    for _ in 0..3 {
        let start = Instant::now();
        let v = sessions::read(
            &home,
            &db,
            &profile,
            snapshot.revision,
            &AtomicBool::new(false),
        )?;
        let agg = |grouped| {
            v.rows(grouped)
                .iter()
                .map(|r| r.share(10080).points)
                .sum::<f64>()
        };
        ensure!((agg(true) - agg(false)).abs() < 1e-7, "汇总差异");
        ensure!(
            v.grouped.iter().map(|r| r.totals.calls).sum::<i64>() == snapshot.totals.calls,
            "会话笔数不一致"
        );
        let matched = v
            .grouped
            .iter()
            .filter(|r| r.share(10080).covered > 0)
            .count();
        let named = v
            .grouped
            .iter()
            .filter(|r| !r.name.starts_with("会话 · ") && !r.name.starts_with("子代理 · "))
            .count();
        println!(
            "load_ms={} grouped={} individual={} named={} weekly={} covered_calls={} calls={} ok",
            start.elapsed().as_millis(),
            v.grouped.len(),
            v.separate.len(),
            named,
            matched,
            v.grouped
                .iter()
                .map(|r| r.share(10080).covered)
                .sum::<i64>(),
            snapshot.totals.calls
        );
    }
    Ok(())
}

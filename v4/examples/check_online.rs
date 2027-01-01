//! Explicit manual self-check. No account identifiers or verbatim RPC data are printed.
#![allow(dead_code)]
#[path = "../src/quota.rs"]
mod quota;
#[path = "../src/transport.rs"]
mod transport;
#[path = "../src/trusted.rs"]
mod trusted;
mod worker {
    pub struct Data {
        pub snapshot: Option<codex_meter::Snapshot>,
        pub error: Option<String>,
        pub cached: bool,
    }
}
use anyhow::{Context, Result, ensure};
use std::{
    env,
    path::PathBuf,
    sync::atomic::AtomicBool,
    time::{Duration, Instant},
};
fn main() -> Result<()> {
    ensure!(
        env::args().nth(1).as_deref() == Some("--online"),
        "requires explicit --online"
    );
    let home = env::var_os("CODEX_HOME")
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
        .unwrap_or(PathBuf::from(env::var_os("USERPROFILE").context("no home")?).join(".codex"));
    let start = Instant::now();
    let exe = trusted::official_cli()?;
    println!("trust_check_ms={}", start.elapsed().as_millis());
    let response = transport::query(
        &exe,
        &home,
        &AtomicBool::new(false),
        Duration::from_secs(12),
    )
    .map_err(|e| anyhow::anyhow!("{e:?}"))?;
    let live = quota::parse(&response, chrono::Utc::now().timestamp_millis())
        .map_err(|e| anyhow::anyhow!("{e:?}"))?;
    println!(
        "elapsed_ms={} identified={} restricted={}",
        start.elapsed().as_millis(),
        live.identified,
        live.restricted
    );
    for q in &live.limits {
        println!("minutes={} used={} reset={}", q.minutes, q.used, q.reset);
    }
    Ok(())
}

#![cfg(windows)]
//! Measure actual Release calls on synthetic data only. Single test thread.
use anyhow::Result;
use codex_meter::{
    Engine,
    model::{Limit, key},
};
use std::{
    fs::{self, File, OpenOptions},
    io::{BufWriter, Write},
    path::Path,
    time::Instant,
};
#[repr(C)]
#[derive(Default)]
struct Io {
    reads: u64,
    writes: u64,
    other: u64,
    read_bytes: u64,
    write_bytes: u64,
    other_bytes: u64,
}
#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetCurrentProcess() -> isize;
    fn GetProcessIoCounters(handle: isize, io: *mut Io) -> i32;
}
fn io_now() -> Io {
    let mut io = Io::default();
    unsafe {
        assert_ne!(GetProcessIoCounters(GetCurrentProcess(), &mut io), 0);
    }
    io
}
fn elapsed(t: Instant) -> u64 {
    t.elapsed().as_micros() as u64
}
fn stats(mut data: Vec<u64>) -> String {
    data.sort_unstable();
    let n = data.len();
    format!(
        "n={n}, median={}us, p95={}us, max={}us",
        (data[(n - 1) / 2] + data[n / 2]) / 2,
        data[(95 * n).div_ceil(100) - 1],
        data[n - 1]
    )
}
const START: i64 = 1_799_000_000_000;
const RESET: i64 = START / 1000 + 86400;
fn record(out: &mut impl Write, i: usize, ts: i64) -> Result<()> {
    let stamp = chrono::DateTime::from_timestamp_millis(ts)
        .unwrap()
        .to_rfc3339();
    writeln!(
        out,
        r#"{{"timestamp":"{stamp}","type":"token_usage_record","payload":{{"response_id":"r{i}","model":"gpt-6.3-astra","usage":{{"input_tokens":10000,"output_tokens":100,"cached_input_tokens":9000}}}}}}"#
    )?;
    let used = 20 + i / 2000;
    writeln!(
        out,
        r#"{{"timestamp":"{stamp}","type":"event_msg","payload":{{"type":"token_count","rate_limits":{{"limit_id":"codex","plan_type":"pro","primary":{{"window_minutes":10080,"resets_at":{RESET},"used_percent":{used}}}}}}}}}"#
    )?;
    Ok(())
}
fn seed(logs: &Path, files: usize, count: usize) -> Result<()> {
    for f in 0..files {
        let mut w = BufWriter::new(File::create(logs.join(format!("{f}.jsonl")))?);
        for id in (f..count).step_by(files) {
            record(&mut w, id, START + id as i64 * 100)?;
        }
        w.flush()?;
    }
    Ok(())
}
fn bench_proj(e: &mut Engine, rev: u64, count: usize) -> Result<()> {
    let now = START + 100 * count as i64;
    let q = Limit {
        ts: now,
        account: key("review"),
        plan: "pro".into(),
        used: 20. + (count / 2000) as f64,
        minutes: 10080,
        reset: RESET,
    };
    let mut v = vec![];
    for _ in 0..12 {
        let start = Instant::now();
        let p = e.projections(rev, std::slice::from_ref(&q), now)?;
        v.push(elapsed(start));
        assert_eq!(p.len(), 1);
    }
    println!("WEEKLY_PROJECTION count={count} {}", stats(v));
    Ok(())
}
#[test]
#[ignore = "Beta 1 comparison, run serially"]
fn per_path_cost() -> Result<()> {
    for count in [10000, 80000] {
        let tmp = tempfile::tempdir()?;
        let home = tmp.path().join("synthetic");
        let logs = home.join("sessions");
        fs::create_dir_all(&logs)?;
        seed(&logs, 1661, count)?;
        let mut e = Engine::open(&home, &tmp.path().join("profile.sqlite"))?;
        let cold = Instant::now();
        let s = e.refresh(false)?;
        println!("INDEX n={count} time={}ms", cold.elapsed().as_millis());
        assert_eq!(s.totals.calls, count as i64);
        bench_proj(&mut e, s.revision, count)?;
        if count < 80000 {
            continue;
        }
        let mut timings = [vec![], vec![], vec![], vec![]];
        let io = io_now();
        for _ in 0..100 {
            let start = Instant::now();
            let s = e.refresh(false)?;
            timings[0].push(elapsed(start));
            assert_eq!(s.changed_files, 0);
        }
        let after = io_now();
        println!(
            "EMPTY100 io_read={} io_write={} read_ops={} write_ops={}",
            after.read_bytes - io.read_bytes,
            after.write_bytes - io.write_bytes,
            after.reads - io.reads,
            after.writes - io.writes
        );
        let mut id = count;
        for i in 0..100 {
            let now = START + 8_000_000 + i * 1000;
            for (k, group) in [(1, &[100i64][..]), (2, &[350, 550][..]), (3, &[-320][..])] {
                for (j, delta) in group.iter().enumerate() {
                    let mut w = OpenOptions::new()
                        .append(true)
                        .open(logs.join(format!("{}.jsonl", 2 * k + j)))?;
                    record(&mut w, id, now + delta)?;
                    id += 1;
                }
                let t = Instant::now();
                let s = e.refresh(false)?;
                timings[k].push(elapsed(t));
                assert_eq!(s.totals.calls, id as i64);
                assert_eq!(s.totals.tokens, id as i64 * 10100);
            }
        }
        for (label, v) in ["empty", "one", "same_second_two", "previous_second"]
            .into_iter()
            .zip(timings)
        {
            println!("INCREMENTAL {label} {}", stats(v));
        }
        let s = e.check()?;
        assert_eq!(s.totals.calls, 80400);
        let start = Instant::now();
        let updated = e.refresh(true)?;
        println!(
            "REPLAY millis={} match={}",
            start.elapsed().as_millis(),
            updated.totals == s.totals
        );
        assert_eq!(updated.totals, s.totals);
    }
    Ok(())
}
#[test]
#[ignore = "Beta 1 comparison, run serially"]
fn amplification() -> Result<()> {
    let tmp = tempfile::tempdir()?;
    let home = tmp.path().join("s");
    let logs = home.join("sessions");
    fs::create_dir_all(&logs)?;
    let mut bytes = vec![b' '; 65536];
    bytes[65535] = 10;
    for i in 0..32 {
        let mut f = File::create(logs.join(format!("{i}.jsonl")))?;
        for _ in 0..63 {
            f.write_all(&bytes)?;
        }
        f.write_all(&bytes[1..])?;
    }
    let mut e = Engine::open(&home, &tmp.path().join("profile.sqlite"))?;
    e.refresh(false)?;
    for n in [1, 8, 32] {
        for i in 32 - n..32 {
            let mut f = OpenOptions::new()
                .append(true)
                .open(logs.join(format!("{i}.jsonl")))?;
            f.write_all(&bytes[65536 - 1024..])?;
        }
        let t = Instant::now();
        let before = io_now();
        let s = e.refresh(false)?;
        let after = io_now();
        println!(
            "FANOUT files={n} new={} audit={} os_logical_read={} read_ops={} elapsed={}us",
            s.read_bytes,
            s.audit_bytes,
            after.read_bytes - before.read_bytes,
            after.reads - before.reads,
            elapsed(t)
        );
    }
    Ok(())
}
#[test]
#[ignore = "Beta 1 comparison, run serially"]
fn compressed_exit_delay() -> Result<()> {
    let tmp = tempfile::tempdir()?;
    let home = tmp.path().join("h");
    let logs = home.join("sessions");
    fs::create_dir_all(&logs)?;
    let path = logs.join("data.jsonl.zst");
    let mut z = zstd::Encoder::new(File::create(&path)?, 1)?;
    for i in 0..35000 {
        record(&mut z, i, START + i as i64 * 100)?;
    }
    z.finish()?;
    let len = path.metadata()?.len();
    assert!(len < 4 * 1024 * 1024);
    let mut e = Engine::open(&home, &tmp.path().join("profile.sqlite"))?;
    let start = Instant::now();
    let mut visits = vec![];
    let err = e.refresh_cancellable(false, |_, _| {
        visits.push(elapsed(start));
        visits.len() < 2
    });
    println!(
        "ZSTD compressed_bytes={len} request_count=35000 cancel_points_us={visits:?} exit_us={}",
        elapsed(start)
    );
    assert!(err.is_err());
    assert!(e.cached()?.is_none());
    Ok(())
}

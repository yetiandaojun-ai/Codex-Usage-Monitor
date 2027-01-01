//! Synthetic regression cases. Every file lives inside an isolated TempDir.
use anyhow::Result;
use codex_meter::{Engine, Snapshot, files, model::key};
use rusqlite::Connection;
use serde_json::json;
use std::{
    fs::{self, File, OpenOptions},
    io::{Seek, SeekFrom, Write},
    path::{Path, PathBuf},
    time::{Duration, SystemTime},
};
use tempfile::TempDir;

struct Case(TempDir);

impl Case {
    fn new() -> Result<Self> {
        let c = Self(tempfile::tempdir()?);
        fs::create_dir_all(c.home().join("sessions"))?;
        Ok(c)
    }
    fn home(&self) -> PathBuf {
        self.0.path().join("source")
    }
    fn log(&self, name: &str) -> PathBuf {
        self.home().join("sessions").join(format!("{name}.jsonl"))
    }
    fn db(&self) -> PathBuf {
        self.0.path().join("ledger.sqlite")
    }
    fn open(&self) -> Result<Engine> {
        Engine::open(&self.home(), &self.db())
    }
    fn reader(&self) -> Result<Connection> {
        Ok(Connection::open_with_flags(
            self.db(),
            rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY,
        )?)
    }
    fn stage_failed_import(&self) -> Result<PathBuf> {
        let archive = self.home().join("archived_sessions");
        fs::create_dir(&archive)?;
        for i in 0..64 {
            fs::write(
                archive.join(format!("{i}.jsonl")),
                request(&format!("a{i}"), 100),
            )?;
        }
        fs::write(archive.join("bad.jsonl.zst"), b"bad frame")?;
        let mut e = self.open()?;
        assert!(e.refresh(false).is_err());
        assert!(e.cached()?.is_none());
        let checkpoints: i64 =
            self.reader()?
                .query_row("SELECT count(*) FROM sources", [], |r| r.get(0))?;
        assert_eq!(checkpoints, 64);
        Ok(archive)
    }
}

fn auto(e: &mut Engine) -> Result<Snapshot> {
    e.refresh_auto_cancellable(|_, _| true)
}

#[cfg(windows)]
fn io_bytes() -> (u64, u64) {
    use windows_sys::Win32::System::Threading::{
        GetCurrentProcess, GetProcessIoCounters, IO_COUNTERS,
    };
    let mut io = IO_COUNTERS::default();
    // SAFETY: the pseudo-handle belongs to this process and the destination
    // is an initialized, writable platform IO_COUNTERS value.
    assert_ne!(
        unsafe { GetProcessIoCounters(GetCurrentProcess(), &mut io) },
        0
    );
    (io.ReadTransferCount, io.WriteTransferCount)
}
fn request(id: &str, input: i64) -> String {
    format!(
        "{}\n",
        json!({
            "type":"token_usage_record", "timestamp":"2026-06-20T03:01:00Z",
            "payload":{"response_id":id, "model":"gpt-6.3-astra",
                "usage":{"input_tokens":input,"output_tokens":10}}
        })
    )
}
fn meter(timestamp: &str, account: &str) -> String {
    let reset = chrono::DateTime::parse_from_rfc3339("2026-06-20T04:00:00Z")
        .unwrap()
        .timestamp();
    format!(
        "{}\n",
        json!({
            "type":"event_msg", "timestamp":timestamp,
            "payload":{"type":"token_count","rate_limits":{
                "limit_id":"codex","plan_type":"pro","account_id":account,
                "primary":{"window_minutes":300,"used_percent":10,"resets_at":reset}
            }}
        })
    )
}
fn padding(n: usize) -> Vec<u8> {
    let mut v = br#"{"type":"response_item","payload":""#.to_vec();
    v.resize(n - 3, b'x');
    v.extend_from_slice(b"\"}\n");
    v
}
fn target(path: &Path) -> Result<()> {
    let mut bytes = padding(8192);
    bytes.extend_from_slice(request("a", 100).as_bytes());
    bytes.extend(padding(65536 - bytes.len()));
    fs::write(path, bytes)?;
    Ok(())
}
fn rewrite(path: &Path) -> Result<()> {
    let mut f = OpenOptions::new().write(true).open(path)?;
    let stamp = f.metadata()?.modified()?;
    f.seek(SeekFrom::Start(8192))?;
    f.write_all(request("a", 200).as_bytes())?;
    f.set_modified(stamp)?;
    Ok(())
}

#[test]
fn bounded_audit_with_arrivals_and_a_restart_on_every_scan() -> Result<()> {
    let c = Case::new()?;
    let path = c.log("target");
    target(&path)?;
    fs::write(c.log("second"), padding(128))?;
    let mut e = c.open()?;
    assert_eq!(auto(&mut e)?.totals.tokens, 110);
    assert_eq!(auto(&mut e)?.audit_bytes, 65536);
    drop(e);
    let before = files::discover(&c.home())?
        .into_iter()
        .find(|s| s.stamp.len == 65536)
        .unwrap()
        .stamp;
    rewrite(&path)?;
    assert!(
        files::discover(&c.home())?
            .iter()
            .any(|s| s.stamp == before)
    );
    for i in 0..6 {
        fs::write(c.log(&format!("new-{i}")), padding(128))?;
        let mut e = c.open()?;
        let s = auto(&mut e)?;
        assert_eq!(s.totals.tokens, if i == 0 { 110 } else { 210 });
        assert_eq!(e.check()?.totals, s.totals);
    }
    assert_eq!(c.open()?.refresh(true)?.totals.tokens, 210);
    Ok(())
}

#[test]
fn appending_a_whole_block_cannot_starve_a_later_source() -> Result<()> {
    let c = Case::new()?;
    let path = c.log("target");
    target(&path)?;
    let raw = padding(65536).repeat(files::AUDIT_BLOCK as usize / 65536);
    let growing = c.log("growing");
    fs::write(&growing, &raw)?;
    let mut e = c.open()?;
    assert_eq!(e.refresh(false)?.totals.tokens, 110);
    rewrite(&path)?;
    for i in 0..2 {
        OpenOptions::new()
            .append(true)
            .open(&growing)?
            .write_all(&raw)?;
        let s = auto(&mut e)?;
        assert_eq!(s.totals.tokens, if i == 0 { 110 } else { 210 });
    }
    assert_eq!(e.check()?.totals, e.refresh(true)?.totals);
    Ok(())
}

#[test]
fn checkpoint_can_be_withdrawn_but_a_published_archive_is_protected() -> Result<()> {
    for deep in [false, true] {
        let c = Case::new()?;
        let arch = c.stage_failed_import()?;
        fs::rename(&arch, c.0.path().join("quarantined"))?;
        fs::write(c.log("good"), request("good", 100))?;
        let mut e = c.open()?;
        let restored = e.refresh(deep)?;
        assert_eq!(restored.revision, 1);
        assert_eq!(
            (restored.coverage.files, restored.coverage.archived),
            (1, 0)
        );
        assert_eq!(restored.totals.tokens, 110);
        assert_eq!(e.check()?.totals, restored.totals);
        fs::create_dir(&arch)?;
        fs::write(arch.join("good.jsonl"), request("other", 200))?;
        let saved = auto(&mut e)?;
        assert_eq!(saved.totals.tokens, 320);
        drop(e);
        fs::rename(&arch, c.0.path().join("temporarily_missing"))?;
        let mut e = c.open()?;
        for deep in [false, true] {
            let err = e.refresh(deep).unwrap_err();
            assert!(err.to_string().contains("归档目录不可用"));
            assert_eq!(e.check()?.revision, saved.revision);
            assert_eq!(e.cached()?.unwrap().totals, saved.totals);
        }
    }
    Ok(())
}

#[test]
fn resuming_an_unpublished_checkpoint_does_not_claim_a_full_read() -> Result<()> {
    let c = Case::new()?;
    let arch = c.stage_failed_import()?;
    let new = request("end", 200);
    fs::write(
        arch.join("bad.jsonl.zst"),
        zstd::encode_all(new.as_bytes(), 1)?,
    )?;
    let mut e = c.open()?;
    let s = auto(&mut e)?;
    assert_eq!(s.coverage.files, 65);
    assert_eq!(s.changed_files, 1);
    assert_eq!(s.last_full_ms, 0);
    assert_eq!(s.totals.tokens, 64 * 110 + 210);
    let full = e.refresh(true)?;
    assert_eq!(full.totals, s.totals);
    assert_eq!(full.last_full_ms, full.started_ms);
    assert_eq!(full.read_bytes, full.coverage.source_bytes);
    Ok(())
}

#[test]
fn earlier_reading_stays_historical_across_restart_and_clears_the_pending_link() -> Result<()> {
    let c = Case::new()?;
    let path = c.log("x");
    fs::write(&path, request("x", 100))?;
    let first = c.open()?.refresh(false)?;
    assert_eq!(first.totals.unassigned, 1);
    let mut log = OpenOptions::new().append(true).open(&path)?;
    log.write_all(meter("2026-06-20T02:58:45Z", "B").as_bytes())?;
    let mut e = c.open()?;
    let old = auto(&mut e)?;
    assert_eq!(old.last_observed[0].account, key("B"));
    assert_eq!(old.totals, first.totals);
    assert_eq!(old.refreshed_ids, 0);
    assert!(e.accounts()?.is_empty() && e.periods()?.is_empty());
    log.write_all(meter("2026-06-20T03:01:05Z", "A").as_bytes())?;
    assert_eq!(e.refresh(false)?.totals.unassigned, 1);
    log.write_all(request("y", 200).as_bytes())?;
    log.write_all(meter("2026-06-20T03:01:00Z", "A").as_bytes())?;
    drop(log);
    let s = e.refresh(false)?;
    assert_eq!((s.totals.tokens, s.totals.unassigned), (320, 1));
    assert_eq!(e.accounts()?.len(), 1);
    assert_eq!(e.accounts()?[0].totals.tokens, 210);
    assert_eq!(e.check()?.totals, s.totals);
    assert_eq!(e.refresh(true)?.totals, s.totals);
    Ok(())
}

fn open_writer_fixture(count: usize, recent: bool) -> Result<(Case, Engine, File)> {
    let c = Case::new()?;
    let old = SystemTime::now() - Duration::from_secs(86400);
    for i in 0..count {
        let path = c.log(&format!("candidate-{i}"));
        let mut f = File::create(path)?;
        f.write_all(&padding(512))?;
        f.set_modified(old)?;
    }
    let selected = files::discover(&c.home())?.pop().unwrap().path;
    let mut f = File::create(&selected)?;
    f.write_all(request("a", 100).as_bytes())?;
    if !recent {
        f.set_modified(old - Duration::from_secs(86400))?;
    }
    drop(f);
    let mut e = c.open()?;
    assert_eq!(auto(&mut e)?.totals.tokens, 110);
    let mut writer = OpenOptions::new().append(true).open(&selected)?;
    writer.write_all(request("b", 200).as_bytes())?;
    Ok((c, e, writer))
}

#[test]
fn auto_checks_the_active_log_even_outside_the_guard_and_probe_rotation() -> Result<()> {
    let (_c, mut e, writer) = open_writer_fixture(128, true)?;
    let s = auto(&mut e)?;
    assert_eq!(s.totals.tokens, 320);
    assert_eq!(
        s.coverage.source_bytes,
        127 * 512 + writer.metadata()?.len()
    );
    assert_eq!(e.check()?.totals, s.totals);
    Ok(())
}

#[test]
fn auto_includes_old_open_writers_within_the_handle_budget_after_restart() -> Result<()> {
    for count in [64, 128] {
        let (c, mut e, writer) = open_writer_fixture(count, false)?;
        if count == 128 {
            auto(&mut e)?;
            drop(e);
            e = c.open()?;
        }
        let s = auto(&mut e)?;
        assert_eq!(s.totals.tokens, 320);
        assert_eq!(
            s.coverage.source_bytes,
            (count as u64 - 1) * 512 + writer.metadata()?.len()
        );
        assert_eq!(e.check()?.totals, s.totals);
    }
    Ok(())
}

#[cfg(windows)]
#[test]
fn manual_probe_failure_in_a_large_set_keeps_the_entire_previous_revision() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let (c, mut e, writer) = open_writer_fixture(260, false)?;
    let before = e.check()?;
    let logs = files::discover(&c.home())?;
    let locked = OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(&logs[190].path)?;
    assert!(e.refresh(false).is_err());
    assert_eq!(e.check()?.revision, before.revision);
    assert_eq!(e.cached()?.unwrap().totals.tokens, 110);
    drop(locked);
    let s = e.refresh(false)?;
    assert_eq!(s.totals.tokens, 320);
    assert_eq!(
        s.coverage.source_bytes,
        259 * 512 + writer.metadata()?.len()
    );
    assert_eq!(e.check()?.totals, s.totals);
    Ok(())
}

#[test]
fn staggered_small_appends_count_new_tail_and_audit_bytes_separately() -> Result<()> {
    let c = Case::new()?;
    let mut data = padding(65536).repeat(files::AUDIT_BLOCK as usize / 65536 - 1);
    data.extend(padding(65536 - 1));
    let files: Vec<_> = (0..32).map(|i| c.log(&i.to_string())).collect();
    for file in &files {
        fs::write(file, &data)?;
    }
    let mut e = c.open()?;
    let mut size = auto(&mut e)?.coverage.source_bytes;
    for n in [1, 8, 32] {
        for file in files.iter().rev().take(n) {
            OpenOptions::new()
                .append(true)
                .open(file)?
                .write_all(&padding(1024))?;
        }
        #[cfg(windows)]
        let start = io_bytes();
        let s = e.refresh(false)?;
        #[cfg(windows)]
        println!("process_read_bytes={}", io_bytes().0 - start.0);
        size += 1024 * n as u64;
        println!(
            "files={n} new={} old_tail={} audit={}",
            s.read_bytes, s.tail_read, s.audit_bytes
        );
        assert_eq!(s.coverage.source_bytes, size);
        assert_eq!(s.changed_files, n as u64);
        assert_eq!(s.read_bytes, 1024 * n as u64);
        assert!(s.audit_bytes <= files::AUDIT_BLOCK);
        assert!(s.tail_read > 0 && s.tail_read <= n as u64 * 65536);
    }
    assert_eq!(e.check()?.coverage.source_bytes, size);
    assert_eq!(e.refresh(true)?.coverage.source_bytes, size);
    Ok(())
}

#[test]
fn idle_scans_coalesce_writes_and_foreign_commits_invalidate_cached_sources() -> Result<()> {
    let c = Case::new()?;
    let path = c.log("x");
    fs::write(&path, request("x", 100))?;
    let mut e = c.open()?;
    let original = auto(&mut e)?;
    let inspector = c.reader()?;
    let version = || inspector.query_row("PRAGMA data_version", [], |r| r.get::<_, i64>(0));
    let mut last = version()?;
    let mut writes = 0;
    for i in 0..100 {
        let s = if i % 2 == 0 {
            auto(&mut e)?
        } else {
            e.refresh(false)?
        };
        assert_eq!((s.changed_files, s.read_bytes, s.refreshed_ids), (0, 0, 0));
        assert_eq!(s.revision, original.revision);
        assert_eq!(s.totals, original.totals);
        let next = version()?;
        writes += usize::from(next != last);
        last = next;
    }
    println!("idle_scans=100 commits={writes}");
    assert!((1..=4).contains(&writes));
    fs::write(c.log("y"), request("added", 200))?;
    let foreign = c.open()?.refresh(false)?;
    let updated = auto(&mut e)?;
    assert_eq!(foreign.totals.tokens, 320);
    assert_eq!(updated.changed_files, 0);
    assert_eq!(updated.revision, foreign.revision);
    assert_eq!(updated.totals, foreign.totals);
    fs::remove_file(&path)?;
    let removed = auto(&mut e)?;
    assert_eq!(removed.removed_files, 1);
    assert_eq!(removed.totals.tokens, 210);
    assert_eq!(e.check()?.totals, e.refresh(true)?.totals);
    Ok(())
}

//! Synthetic regressions for the Beta 1 file review. All logs and ledgers
//! live under an individual temporary directory for each case.
use anyhow::{Context, Result};
use codex_meter::{Engine, files};
use sha2::{Digest, Sha256};
use std::{
    fs::{self, OpenOptions},
    io::{Seek, SeekFrom, Write},
    path::{Path, PathBuf},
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
        self.0.path().join("home")
    }
    fn log(&self, name: &str) -> PathBuf {
        self.home().join("sessions").join(format!("{name}.jsonl"))
    }
    fn open(&self) -> Result<Engine> {
        Engine::open(&self.home(), &self.0.path().join("ledger.sqlite"))
    }
    fn source(&self) -> Result<files::Source> {
        let mut source = files::discover(&self.home())?.pop().context("no source")?;
        files::refresh_stamp(&mut source)?;
        Ok(source)
    }
}

fn row(id: &str, input: i64) -> String {
    format!(
        "{}\n",
        serde_json::json!({
            "type": "token_usage_record", "timestamp": "2026-06-20T03:01:00Z",
            "payload": {"response_id": id,"model":"gpt-6.3-astra",
                "usage":{"input_tokens":input,"output_tokens":10}}
        })
    )
}

#[test]
fn open_writer_is_visible_to_full_and_manual_refresh() -> Result<()> {
    let c = Case::new()?;
    let a = c.log("active");
    fs::write(&a, row("a", 100))?;
    let mut engine = c.open()?;
    assert_eq!(engine.refresh(false)?.totals.tokens, 110);
    let mut writer = OpenOptions::new().append(true).open(&a)?;
    writer.write_all(row("b", 200).as_bytes())?;
    let full = engine.refresh(true)?;
    assert_eq!(full.totals.tokens, 320);
    assert_eq!(full.coverage.source_bytes, writer.metadata()?.len());
    assert_eq!(full.last_full_ms, full.started_ms);
    writer.write_all(row("c", 300).as_bytes())?;
    let next = engine.refresh(false)?;
    assert_eq!(next.totals.tokens, 630);
    assert_eq!(next.coverage.source_bytes, writer.metadata()?.len());
    drop(writer);
    assert_eq!(engine.refresh(false)?.totals.tokens, 630);
    Ok(())
}

#[test]
fn manual_refresh_is_independent_of_guard_rotation() -> Result<()> {
    let c = Case::new()?;
    for i in 0..64 {
        let path = c.log(&format!("candidate-{i}"));
        fs::write(&path, b"{}\n")?;
        OpenOptions::new()
            .write(true)
            .open(&path)?
            .set_modified(std::time::UNIX_EPOCH + std::time::Duration::from_secs(1_500_000_000))?;
    }
    let a = c.source()?.path;
    fs::write(&a, row("a", 100))?;
    let mut engine = c.open()?;
    assert_eq!(engine.refresh(false)?.totals.tokens, 110);
    let mut writer = OpenOptions::new().append(true).open(&a)?;
    writer.write_all(row("b", 200).as_bytes())?;
    assert_eq!(engine.refresh(false)?.totals.tokens, 320);
    writer.write_all(row("c", 300).as_bytes())?;
    assert_eq!(
        engine.refresh_auto_cancellable(|_, _| true)?.totals.tokens,
        630
    );
    drop(writer);
    assert_eq!(engine.check()?.totals.tokens, 630);
    Ok(())
}

fn fill_to(v: &mut Vec<u8>, end: usize, partial: bool) {
    let header = br#"{"type":"response_item","payload":{"text":""#;
    while v.len() < end {
        let next = if end - v.len() > 512 * 1024 {
            v.len() + 256 * 1024
        } else {
            end
        };
        let lf = next != end || !partial;
        v.extend_from_slice(header);
        v.resize(next - 3 - usize::from(lf), b'x');
        v.extend_from_slice(b"\"}}");
        if lf {
            v.push(b'\n');
        }
    }
}

fn target() -> Vec<u8> {
    let n = files::AUDIT_BLOCK as usize;
    let mut v = vec![];
    fill_to(&mut v, 8192, false);
    v.extend(row("a", 100).as_bytes());
    fill_to(&mut v, n - 32768, false);
    fill_to(&mut v, n + 8192, true);
    v
}

fn edit_and_append(path: &Path) -> Result<()> {
    let mut file = OpenOptions::new().write(true).open(path)?;
    assert_eq!(row("a", 100).len(), row("a", 200).len());
    file.seek(SeekFrom::Start(8192))?;
    file.write_all(row("a", 200).as_bytes())?;
    file.seek(SeekFrom::End(0))?;
    file.write_all(b"\n")?;
    Ok(())
}

#[test]
fn cross_block_partial_rejects_mixed_versions_before_emitting_anything() -> Result<()> {
    let c = Case::new()?;
    let path = c.log("target");
    fs::write(&path, target())?;
    let mut parsed_old = false;
    let position = files::read_audited(
        &c.source()?,
        None,
        |offset, data, _| {
            if offset == 8192 {
                assert_eq!(data, row("a", 100).trim_end().as_bytes());
                parsed_old = true;
            }
            Ok(())
        },
        |i, _| {
            if i == 0 {
                edit_and_append(&path)?;
            }
            Ok(())
        },
    )?
    .unwrap();
    assert!(parsed_old && position.partial);
    let old = serde_json::from_slice(&serde_json::to_vec(&position)?)?;
    let changed = c.source()?;
    assert!(files::check_guard(&changed, &old)?);
    assert!(
        files::read_audited(&changed, Some(&old), |_, _, _| panic!(), |_, _| panic!())?.is_none()
    );
    Ok(())
}

#[test]
fn cross_block_partial_converges_on_first_refresh_after_restart() -> Result<()> {
    let c = Case::new()?;
    let a = c.log("target");
    let mut padding = vec![];
    fill_to(&mut padding, files::AUDIT_BLOCK as usize + 32768, false);
    fs::write(c.log("larger"), padding)?;
    fs::write(&a, target())?;
    let mut engine = c.open()?;
    let mut visits = 0;
    let first = engine.refresh_progress(false, |i, total| {
        if (i, total) == (1, 2) {
            visits += 1;
            // The second callback is at completion of the first 4 MiB block.
            if visits == 2 {
                edit_and_append(&a).unwrap();
            }
        }
    })?;
    assert!(visits >= 2);
    assert_eq!(first.totals.tokens, 110);
    drop(engine);
    let mut engine = c.open()?;
    for _ in 0..9 {
        assert_eq!(engine.refresh(false)?.totals.tokens, 210);
    }
    assert_eq!(engine.check()?.totals.tokens, 210);
    assert_eq!(engine.refresh(true)?.totals.tokens, 210);
    Ok(())
}

#[test]
fn small_appends_verify_bounded_tails_and_keep_exact_full_block_digests() -> Result<()> {
    let c = Case::new()?;
    let a = c.log("growing");
    let mut bytes = vec![];
    fill_to(
        &mut bytes,
        files::AUDIT_BLOCK as usize - 30 * 1024 - 13,
        false,
    );
    fs::write(&a, &bytes)?;
    let mut previous = files::read(&c.source()?, None, |_, _| Ok(()))?.unwrap();
    let mut digests = std::collections::BTreeMap::new();
    let mut checked = 0;
    let mut writer = OpenOptions::new().append(true).open(&a)?;
    let mut part = vec![];
    fill_to(&mut part, 1024, false);
    for _ in 0..32 {
        writer.write_all(&part)?;
        let old = serde_json::from_slice(&serde_json::to_vec(&previous)?)?;
        let mut rows = 0;
        previous = files::read_audited(
            &c.source()?,
            Some(&old),
            |offset, data, oversized| {
                assert!(!oversized);
                assert_eq!(offset, bytes.len() as u64);
                assert_eq!(data, &part[..1023]);
                rows += 1;
                Ok(())
            },
            |index, digest| {
                digests.insert(index, digest.to_vec());
                Ok(())
            },
        )?
        .context("append unexpectedly requested replay")?;
        assert_eq!(rows, 1);
        assert!(previous.tail_read < 64 * 1024);
        checked += previous.tail_read;
        bytes.extend_from_slice(&part);
    }
    assert!(checked < 2 * 1024 * 1024);
    let source = c.source()?;
    for (i, block) in bytes.chunks(files::AUDIT_BLOCK as usize).enumerate() {
        let digest = &digests[&(i as u64)];
        assert_eq!(&digest[..], &Sha256::digest(block)[..]);
        assert!(files::check_block(&source, i as u64, digest)?);
    }
    let replay = files::read(&source, None, |_, _| Ok(()))?.unwrap();
    assert_eq!(serde_json::to_vec(&replay)?, serde_json::to_vec(&previous)?);
    Ok(())
}

#[test]
fn checkpoint_preserves_older_edits_for_audit_and_checks_current_tail() -> Result<()> {
    let c = Case::new()?;
    let a = c.log("edits");
    let mut data = vec![];
    fill_to(&mut data, 1024 * 1024, false);
    fs::write(&a, &data)?;
    let old = files::read(&c.source()?, None, |_, _| Ok(()))?.unwrap();
    let mut writer = OpenOptions::new().write(true).open(&a)?;
    writer.seek(SeekFrom::End(-8192))?;
    writer.write_all(b"y")?;
    writer.seek(SeekFrom::End(0))?;
    writer.write_all(b"{}\n")?;
    assert!(files::read(&c.source()?, Some(&old), |_, _| panic!())?.is_none());
    writer.seek(SeekFrom::Start(data.len() as u64 - 8192))?;
    writer.write_all(b"x")?;
    writer.seek(SeekFrom::Start(8192))?;
    writer.write_all(b"z")?;
    let changed = c.source()?;
    let mut expected = vec![];
    files::read_audited(
        &changed,
        Some(&old),
        |_, _, _| Ok(()),
        |_, hash| {
            expected.extend_from_slice(hash);
            Ok(())
        },
    )?
    .context("expected incremental append")?;
    data.extend_from_slice(b"{}\n");
    assert_eq!(&expected[..], &Sha256::digest(&data)[..]);
    assert!(!files::check_block(&changed, 0, &expected)?);
    Ok(())
}

#[test]
fn legacy_cursors_recover_and_only_committed_hash_state_is_reused() -> Result<()> {
    let c = Case::new()?;
    let a = c.log("legacy");
    let mut bytes = vec![];
    fill_to(&mut bytes, 1024 * 1024, false);
    fs::write(&a, &bytes)?;
    let mut saved = serde_json::to_value(files::read(&c.source()?, None, |_, _| Ok(()))?.unwrap())?;
    let cp = saved["checkpoint"].as_array_mut().unwrap();
    assert_eq!(cp.len(), 32);
    cp[0] = (cp[0].as_u64().unwrap() ^ 1).into();
    let corrupt = serde_json::from_value(saved.clone())?;
    saved.as_object_mut().unwrap().remove("checkpoint");
    let legacy = serde_json::from_value(saved)?;
    let mut writer = OpenOptions::new().append(true).open(&a)?;
    writer.write_all(b"unfinished")?;
    let source = c.source()?;
    assert!(files::read(&source, Some(&corrupt), |_, _| panic!())?.is_none());
    let short = files::read(&source, Some(&legacy), |_, _| panic!())?.unwrap();
    assert!(short.partial);
    assert_eq!(short.tail_read, bytes.len() as u64);
    let short = serde_json::from_slice(&serde_json::to_vec(&short)?)?;
    writer.write_all(b"-end\n")?;
    let source = c.source()?;
    let complete = files::read(&source, Some(&short), |offset, row| {
        assert_eq!(offset, bytes.len() as u64);
        assert_eq!(row.unwrap(), b"unfinished-end");
        Ok(())
    })?
    .unwrap();
    assert!(!complete.partial);
    assert!(complete.tail_read < 64 * 1024);
    let replay = files::read(&source, None, |_, _| Ok(()))?.unwrap();
    assert_eq!(serde_json::to_vec(&complete)?, serde_json::to_vec(&replay)?);
    Ok(())
}

#[test]
fn compressed_cancellation_is_bounded_by_decoded_output() -> Result<()> {
    let c = Case::new()?;
    let line = row("compressed", 100);
    let text = line.repeat(35_000);
    let frame = zstd::encode_all(text.as_bytes(), 1)?;
    assert!(frame.len() < 128 * 1024);
    fs::write(c.log("compressed").with_extension("jsonl.zst"), frame)?;
    let mut checks = 0;
    let mut lines = 0;
    let error = files::read_audited_cancellable(
        &c.source()?,
        None,
        |_, _, _| {
            lines += 1;
            Ok(())
        },
        |_, _| panic!("cancelled before reaching physical EOF"),
        || {
            checks += 1;
            checks < 2
        },
    )
    .unwrap_err();
    assert!(error.to_string().contains("已取消"));
    assert_eq!(checks, 2);
    assert!(lines > 0 && lines * line.len() <= 128 * 1024);
    Ok(())
}

#[test]
fn cancelled_decoder_preserves_previous_snapshot_and_releases_writer() -> Result<()> {
    let c = Case::new()?;
    let path = c.log("compressed").with_extension("jsonl.zst");
    fs::write(&path, zstd::encode_all(row("a", 100).as_bytes(), 1)?)?;
    let mut engine = c.open()?;
    let before = engine.refresh(false)?;
    assert_eq!(before.totals.tokens, 110);
    let mut data = row("b", 200).into_bytes();
    fill_to(&mut data, 1024 * 1024, false);
    fs::write(&path, zstd::encode_all(&data[..], 1)?)?;
    let mut checks = 0;
    let result = engine.refresh_cancellable(false, |i, n| {
        if (i, n) == (0, 1) {
            checks += 1;
        }
        checks < 3
    });
    assert!(format!("{:#}", result.err().context("expected cancellation")?).contains("已取消"));
    drop(engine);
    let mut reopened = c.open()?;
    let cached = reopened.check()?;
    assert_eq!(cached.revision, before.revision);
    assert_eq!(cached.totals.tokens, 110);
    assert_eq!(reopened.refresh(false)?.totals.tokens, 210);
    Ok(())
}

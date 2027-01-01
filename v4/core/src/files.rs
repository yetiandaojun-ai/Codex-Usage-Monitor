//! Discover using directory entries. Refresh stamps from handles before taking a
//! snapshot of active files, manual refreshes and audits.
//! A callback can run before a later read/validation error, so callers stage its
//! effects and commit only after receiving a position.
use crate::model::key;
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use sha2::{
    Digest, Sha256,
    digest::{block_api::CoreProxy, common::hazmat::SerializableState},
};
use std::{
    cell::RefCell,
    fs::{self, File, Metadata, OpenOptions},
    io::{self, Read, Seek, SeekFrom},
    path::{Path, PathBuf},
};

const MAX_LINE: usize = 2 * 1024 * 1024;
const BLOCK: usize = 128 * 1024;
/// Audit addresses always refer to raw bytes, including for .jsonl.zst files.
pub const AUDIT_BLOCK: u64 = 4 * 1024 * 1024;
// Keep at least one stride for immediate old-tail verification. The rest of
// the 4 MiB block remains covered by its original digest on rotation.
const STRIDE: u64 = 32 * 1024;
const _: () = assert!(AUDIT_BLOCK.is_multiple_of(STRIDE) && STRIDE.is_multiple_of(64));
const PREFIX: usize = 1024;
// An over-limit line always spans blocks, so its prefix is already in carry.
const _: () = assert!(BLOCK + PREFIX < MAX_LINE);
const SAMPLE: usize = 4096;
const WINDOW_LOG_MAX: u32 = 25; // 32 MiB maximum; actual allocation depends on frame.

#[derive(Clone, Debug)]
pub struct Source {
    pub id: String,
    pub path: PathBuf,
    pub archive: bool,
    pub compressed: bool,
    pub stamp: Stamp,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Stamp {
    pub len: u64,
    pub(crate) modified: u64,
    created: u64,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
struct Identity {
    volume: u64,
    index: [u8; 16],
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct Position {
    /// Next uncommitted byte in the *decompressed* stream.
    pub offset: u64,
    pub partial: bool,
    /// Bytes read for overlapping block verification during this append.
    /// Does not include the fixed-size sample, new data or scheduled audits.
    #[serde(skip)]
    pub tail_read: u64,
    physical_len: u64,
    identity: Identity,
    guard: [u8; 32],
    #[serde(default, skip_serializing_if = "Option::is_none")]
    tail: Option<[u8; 32]>,
    /// SHA-256 core only at a known aligned offset. Never serialize the
    /// hasher's input buffer, which could contain the log record itself.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    checkpoint: Option<[u8; 32]>,
    /// A long partial line can reach into later blocks. Protect committed
    /// bytes of the first block that will be replaced when resuming.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    partial_prefix: Option<[u8; 32]>,
}

#[cfg(windows)]
fn stamp(meta: &Metadata) -> Result<Stamp> {
    use std::os::windows::fs::MetadataExt;
    Ok(Stamp {
        len: meta.len(),
        modified: meta.last_write_time(),
        created: meta.creation_time(),
    })
}

#[cfg(unix)]
fn stamp(meta: &Metadata) -> Result<Stamp> {
    use std::time::{SystemTime, UNIX_EPOCH};
    fn nanos(t: SystemTime) -> Result<u64> {
        Ok(t.duration_since(UNIX_EPOCH)?.as_nanos().try_into()?)
    }
    Ok(Stamp {
        len: meta.len(),
        modified: nanos(meta.modified()?)?,
        created: match meta.created() {
            Ok(t) => nanos(t)?,
            Err(e) if e.kind() == io::ErrorKind::Unsupported => 0,
            Err(e) => return Err(e.into()),
        },
    })
}

fn is_link(meta: &Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
    }
    #[cfg(unix)]
    {
        meta.is_symlink()
    }
}

pub fn discover(home: &Path) -> Result<Vec<Source>> {
    let home = home.canonicalize()?;
    let mut sources = Vec::new();
    for (root, archive) in [("sessions", false), ("archived_sessions", true)] {
        let base = home.join(root);
        let meta = match fs::symlink_metadata(&base) {
            Err(e) if archive && e.kind() == io::ErrorKind::NotFound => continue,
            result => result?,
        };
        ensure!(meta.is_dir() && !is_link(&meta), "invalid log directory");
        let mut pending = vec![base];
        while let Some(dir) = pending.pop() {
            for entry in fs::read_dir(dir)? {
                let entry = entry?;
                // Windows directory attributes can lag an open writer. Treat
                // this stamp as a hint until refresh_stamp fixes the boundary.
                let meta = entry.metadata()?;
                if is_link(&meta) {
                    continue;
                }
                if meta.is_dir() {
                    pending.push(entry.path());
                    continue;
                }
                if !meta.is_file() {
                    continue;
                }
                let file_name = entry.file_name();
                let name = file_name.as_encoded_bytes();
                let ends = |suffix: &[u8]| {
                    name.len() >= suffix.len()
                        && name[name.len() - suffix.len()..].eq_ignore_ascii_case(suffix)
                };
                let compressed = ends(b".jsonl.zst");
                if !compressed && !ends(b".jsonl") {
                    continue;
                }
                let path = entry.path();
                let relative = path
                    .strip_prefix(&home)?
                    .to_str()
                    .context("invalid log path")?;
                let id = key(&relative.replace('\\', "/"));
                sources.push(Source {
                    id,
                    path,
                    archive,
                    compressed,
                    stamp: stamp(&meta)?,
                });
            }
        }
    }
    sources.sort_unstable_by(|a, b| a.archive.cmp(&b.archive).then_with(|| a.id.cmp(&b.id)));
    Ok(sources)
}

#[cfg(windows)]
fn identify(file: &File, path: &Path) -> Result<Identity> {
    use std::os::windows::{ffi::OsStringExt, io::AsRawHandle};
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ID_INFO, FileIdInfo, GetFileInformationByHandleEx, GetFinalPathNameByHandleW,
    };
    let handle = file.as_raw_handle();
    let mut info = FILE_ID_INFO::default();
    // SAFETY: the borrowed file remains open and the output storage is sized
    // for exactly the information class requested.
    let ok = unsafe {
        GetFileInformationByHandleEx(
            handle,
            FileIdInfo,
            (&raw mut info).cast(),
            size_of::<FILE_ID_INFO>() as u32,
        )
    };
    if ok == 0 {
        return Err(io::Error::last_os_error().into());
    }
    // Check the opened object, not only the name: a parent directory could
    // have been swapped for a junction after discovery.
    let mut wide = vec![0u16; path.as_os_str().len() + 2];
    // SAFETY: wide is writable for the supplied number of UTF-16 code units.
    let n = unsafe { GetFinalPathNameByHandleW(handle, wide.as_mut_ptr(), wide.len() as u32, 0) };
    if n == 0 {
        return Err(io::Error::last_os_error().into());
    }
    let n = n as usize;
    ensure!(
        n < wide.len() && std::ffi::OsString::from_wide(&wide[..n]) == path.as_os_str(),
        "log path changed"
    );
    Ok(Identity {
        volume: info.VolumeSerialNumber,
        index: info.FileId.Identifier,
    })
}

#[cfg(unix)]
fn identify(file: &File, path: &Path) -> Result<Identity> {
    use std::os::unix::fs::MetadataExt;
    let meta = file.metadata()?;
    ensure!(path.canonicalize()? == path, "log path changed");
    Ok(Identity {
        volume: meta.dev(),
        index: u128::from(meta.ino()).to_le_bytes(),
    })
}

fn open_log(source: &Source) -> Result<(File, Identity, Stamp)> {
    let mut options = OpenOptions::new();
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.read(true).open(&source.path)?;
    let meta = file.metadata()?;
    ensure!(meta.is_file() && !is_link(&meta), "invalid log file");
    let id = identify(&file, &source.path)?;
    Ok((file, id, stamp(&meta)?))
}

/// Fix the boundary from an actual open handle, even when a Windows writer
/// has not closed its handle to update the directory entry yet.
pub fn refresh_stamp(source: &mut Source) -> Result<()> {
    source.stamp = open_log(source)?.2;
    Ok(())
}

/// Defer appends after the selected boundary. The caller must use that same
/// boundary for reads, coverage, auditing and saved inventory.
fn open_snapshot(source: &Source) -> Result<(File, Identity)> {
    let (file, id, now) = open_log(source)?;
    ensure!(
        now == source.stamp || (now.len > source.stamp.len && now.created == source.stamp.created),
        "log changed after discovery"
    );
    Ok((file, id))
}

/// A cheap check for likely replacements. Interior rewrites still require
/// periodic full reads. Include the old raw length, even for compressed files.
fn sample(file: &mut File, len: u64, partial_start: Option<u64>) -> Result<[u8; 32]> {
    let mut hash = Sha256::new();
    hash.update(len.to_le_bytes());
    let mut buf = [0; SAMPLE * 2];
    file.rewind()?;
    if len <= buf.len() as u64 {
        file.read_exact(&mut buf[..len as usize])?;
        hash.update(&buf[..len as usize]);
    } else {
        file.read_exact(&mut buf[..SAMPLE])?;
        file.seek(SeekFrom::Start(len - SAMPLE as u64))?;
        file.read_exact(&mut buf[SAMPLE..])?;
        hash.update(&buf[..]);
    }
    // A long unfinished record can put the last committed line far from
    // both ends of the physical file. Guard its boundary as well.
    if let Some(offset) = partial_start {
        hash.update(offset.to_le_bytes());
        if offset > SAMPLE as u64 && len > buf.len() as u64 {
            file.seek(SeekFrom::Start(offset - SAMPLE as u64))?;
            file.read_exact(&mut buf[..SAMPLE])?;
            hash.update(&buf[..SAMPLE]);
        }
    }
    Ok(hash.finalize().into())
}

fn matches_previous(
    file: &mut File,
    source: &Source,
    id: &Identity,
    old: &Position,
) -> Result<bool> {
    let valid_offset = if source.compressed {
        old.physical_len == source.stamp.len && !old.partial
    } else {
        old.offset <= old.physical_len && old.partial == (old.offset < old.physical_len)
    };
    Ok(valid_offset
        && old.physical_len <= source.stamp.len
        && *id == old.identity
        && sample(file, old.physical_len, old.partial.then_some(old.offset))? == old.guard)
}

pub fn check_guard(source: &Source, previous: &Position) -> Result<bool> {
    let (mut file, id) = open_snapshot(source)?;
    matches_previous(&mut file, source, &id, previous)
}

fn block_start(offset: u64) -> u64 {
    offset - offset % AUDIT_BLOCK
}

fn hash_range(file: &mut File, start: u64, end: u64) -> Result<Sha256> {
    let mut hash = Sha256::new();
    extend_hash(&mut hash, file, start, end)?;
    Ok(hash)
}

fn extend_hash(hash: &mut Sha256, file: &mut File, start: u64, end: u64) -> Result<()> {
    let mut left = (end - start) as usize;
    if left > 0 {
        file.seek(SeekFrom::Start(start))?;
        let mut buf = vec![0; left.min(BLOCK)];
        while left > 0 {
            let n = buf.len().min(left);
            file.read_exact(&mut buf[..n])?;
            hash.update(&buf[..n]);
            left -= n;
        }
    }
    Ok(())
}

pub fn check_block(source: &Source, index: u64, expected: &[u8]) -> Result<bool> {
    if expected.len() != 32 || index >= source.stamp.len.div_ceil(AUDIT_BLOCK) {
        return Ok(false);
    }
    let (mut file, id) = open_snapshot(source)?;
    let start = index * AUDIT_BLOCK;
    let end = start.saturating_add(AUDIT_BLOCK).min(source.stamp.len);
    let digest = hash_range(&mut file, start, end)?.finalize();
    ensure!(open_snapshot(source)?.1 == id, "log replaced during audit");
    Ok(&digest[..] == expected)
}

/// Keep a state 32..64 KiB behind EOF when that position is committed.
/// A shorter block uses its beginning. Reusing the saved state preserves the
/// old expected bytes of the rest of the block, even if it was edited before
/// an append. The normal block audit can therefore still detect that edit.
fn checkpoint_at(len: u64) -> u64 {
    let at = (len / STRIDE).saturating_sub(1) * STRIDE;
    at.max(block_start(len))
}

struct Checkpoint {
    at: u64,
    state: Option<[u8; 32]>,
}

impl Checkpoint {
    fn new(len: u64, compressed: bool) -> Self {
        let at = checkpoint_at(len);
        Self {
            at: if compressed || at == block_start(len) {
                u64::MAX
            } else {
                at
            },
            state: None,
        }
    }

    fn capture(&mut self, hash: &Sha256) {
        let (core, buffer) = hash.clone().decompose();
        debug_assert_eq!(buffer.get_pos(), 0);
        // RustCrypto sha2 0.11 serializes its SHA-256 core as 32 bytes of
        // state followed by a little-endian u64 count of 64-byte blocks.
        let raw: [u8; 40] = core.serialize().into();
        self.state = Some(raw[..32].try_into().unwrap());
    }

    fn restore(state: [u8; 32], at: u64) -> Result<Sha256> {
        // Reconstruct the count from the validated offset, never an arbitrary
        // serialized counter. The resulting seed must still verify old.tail.
        let mut raw = [0; 40];
        raw[..32].copy_from_slice(&state);
        raw[32..].copy_from_slice(&(at % AUDIT_BLOCK / 64).to_le_bytes());
        let core = SerializableState::deserialize(&raw.into())
            .map_err(|_| anyhow::anyhow!("invalid hash checkpoint"))?;
        Ok(Sha256::compose(core, Default::default()))
    }

    fn update(&mut self, hash: &mut Sha256, offset: u64, bytes: &[u8]) {
        if (offset..offset + bytes.len() as u64).contains(&self.at) {
            let (before, after) = bytes.split_at((self.at - offset) as usize);
            hash.update(before);
            self.capture(hash);
            hash.update(after);
        } else {
            hash.update(bytes);
        }
    }
}

/// Seed the first overlapping block without replaying committed lines.
/// Check the old bytes before emitting a replacement digest to the caller.
fn resume_hash(
    file: &mut File,
    old: &Position,
    checkpoint: &mut Checkpoint,
) -> Result<Option<(Sha256, u64)>> {
    let first = block_start(old.offset);
    let last = block_start(old.physical_len);
    let at = checkpoint_at(old.physical_len);
    let (mut seed, mut start) = if first == last
        && first < at
        && at <= old.offset
        && let Some(state) = old.checkpoint
    {
        (Checkpoint::restore(state, at)?, at)
    } else {
        (Sha256::new(), first)
    };
    let mut tail_read = old.offset - start;
    if (start..old.offset).contains(&checkpoint.at) {
        extend_hash(&mut seed, file, start, checkpoint.at)?;
        checkpoint.capture(&seed);
        start = checkpoint.at;
    }
    extend_hash(&mut seed, file, start, old.offset)?;
    if first != last
        && first != old.offset
        && old.partial_prefix != Some(seed.clone().finalize().into())
    {
        return Ok(None);
    }
    if last != old.physical_len {
        let mut old_tail = if first == last {
            seed.clone()
        } else {
            Sha256::new()
        };
        // Reuse the exact committed bytes in the seed. An unfinished line
        // requires only its suffix here, not a second read of the prefix.
        extend_hash(&mut old_tail, file, last.max(old.offset), old.physical_len)?;
        tail_read += old.physical_len - last.max(old.offset);
        if old.tail != Some(old_tail.finalize().into()) {
            return Ok(None);
        }
    }
    Ok(Some((seed, tail_read)))
}

/// Placed below the decoder so the exact bytes that produced the records
/// also produce the block digests. No block-sized allocation is needed.
struct Audited<'a, F> {
    input: io::Take<&'a mut File>,
    hash: Sha256,
    offset: u64,
    checkpoint: Checkpoint,
    track_lines: bool,
    committed: Option<Sha256>,
    on_block: F,
}

impl<F: FnMut(u64, &[u8]) -> Result<()>> Read for Audited<'_, F> {
    fn read(&mut self, out: &mut [u8]) -> io::Result<usize> {
        let n = self.input.read(out)?;
        let mut bytes = &out[..n];
        while !bytes.is_empty() {
            let left = (AUDIT_BLOCK - self.offset % AUDIT_BLOCK) as usize;
            let (part, rest) = bytes.split_at(bytes.len().min(left));
            // Only the last LF in each part matters. A partial line can span
            // several audit blocks. Preserve its committed prefix from these
            // exact bytes, never a second read after a callback or rotation.
            if self.track_lines
                && let Some(lf) = memchr::memrchr(b'\n', part)
            {
                let (complete, rest) = part.split_at(lf + 1);
                self.checkpoint
                    .update(&mut self.hash, self.offset, complete);
                self.committed = Some(self.hash.clone());
                self.checkpoint
                    .update(&mut self.hash, self.offset + lf as u64 + 1, rest);
            } else {
                self.checkpoint.update(&mut self.hash, self.offset, part);
            }
            self.offset += part.len() as u64;
            if part.len() == left {
                let digest = self.hash.finalize_reset();
                (self.on_block)(self.offset / AUDIT_BLOCK - 1, &digest)
                    .map_err(io::Error::other)?;
            }
            bytes = rest;
        }
        Ok(n)
    }
}

/// None requests a full replay and is returned before any callback. An error
/// invalidates *all* callbacks from this attempt. None in a callback indicates
/// one oversized record, consumed up to its delimiter.
pub fn read(
    source: &Source,
    previous: Option<&Position>,
    mut line: impl FnMut(u64, Option<&[u8]>) -> Result<()>,
) -> Result<Option<Position>> {
    read_with_prefix(source, previous, |offset, data, oversized| {
        line(offset, (!oversized).then_some(data))
    })
}

/// Like read, but an oversized record supplies its first KiB for classification
/// only. This prefix must never be parsed or persisted as a complete record.
pub fn read_with_prefix(
    source: &Source,
    previous: Option<&Position>,
    line: impl FnMut(u64, &[u8], bool) -> Result<()>,
) -> Result<Option<Position>> {
    read_audited(source, previous, line, |_, _| Ok(()))
}

/// Emit each physical block from floor(previous.offset / AUDIT_BLOCK)
/// onwards, in order, including a nonempty short final block. Both callback
/// streams are provisional until the entire read and final validation succeed.
pub fn read_audited(
    source: &Source,
    previous: Option<&Position>,
    line: impl FnMut(u64, &[u8], bool) -> Result<()>,
    on_block: impl FnMut(u64, &[u8]) -> Result<()>,
) -> Result<Option<Position>> {
    read_audited_cancellable(source, previous, line, on_block, || true)
}

/// Check cancellation on physical blocks and on each decoded buffer. A tiny
/// compressed stream can expand to many records before its first block ends.
pub fn read_audited_cancellable(
    source: &Source,
    previous: Option<&Position>,
    mut line: impl FnMut(u64, &[u8], bool) -> Result<()>,
    mut on_block: impl FnMut(u64, &[u8]) -> Result<()>,
    active: impl FnMut() -> bool,
) -> Result<Option<Position>> {
    let (mut file, identity) = open_snapshot(source)?;
    let physical_len = source.stamp.len;
    let mut checkpoint = Checkpoint::new(physical_len, source.compressed);
    let (start, hash, tail_read) = if let Some(old) = previous {
        if source.compressed || !matches_previous(&mut file, source, &identity, old)? {
            return Ok(None);
        }
        let Some((seed, tail_read)) = resume_hash(&mut file, old, &mut checkpoint)? else {
            return Ok(None);
        };
        (old.offset, seed, tail_read)
    } else {
        (0, Sha256::new(), 0)
    };
    let mut guard = sample(&mut file, physical_len, None)?;
    file.seek(SeekFrom::Start(start))?;
    let active = RefCell::new(active);
    let mut audited = Audited {
        input: (&mut file).take(physical_len - start),
        offset: start,
        committed: (!start.is_multiple_of(AUDIT_BLOCK)).then(|| hash.clone()),
        track_lines: !source.compressed,
        checkpoint,
        hash,
        on_block: |index, digest: &[u8]| {
            ensure!(active.borrow_mut()(), "已取消");
            on_block(index, digest)
        },
    };
    let (offset, partial) = if source.compressed {
        let mut decoder = zstd::stream::read::Decoder::new(&mut audited)?;
        decoder.window_log_max(WINDOW_LOG_MAX)?;
        stream(decoder, 0, true, &mut line, || active.borrow_mut()())?
    } else {
        stream(&mut audited, start, false, &mut line, || true)?
    };
    ensure!(audited.input.limit() == 0, "log truncated while reading");
    let tail = if physical_len.is_multiple_of(AUDIT_BLOCK) {
        None
    } else {
        let digest = audited.hash.finalize();
        (audited.on_block)(physical_len / AUDIT_BLOCK, &digest)?;
        Some(digest.into())
    };
    // A stable original handle alone would silently accept a rotated file.
    let (mut current, current_id) = open_snapshot(source)?;
    ensure!(
        current_id == identity && sample(&mut current, physical_len, None)? == guard,
        "log replaced while reading"
    );
    if let Some(old) = previous {
        ensure!(
            matches_previous(&mut current, source, &current_id, old)?,
            "old log prefix changed while reading"
        );
    }
    if partial {
        guard = sample(&mut current, physical_len, Some(offset))?;
    }
    let partial_prefix = if partial
        && block_start(offset) != block_start(physical_len)
        && !offset.is_multiple_of(AUDIT_BLOCK)
    {
        Some(
            audited
                .committed
                .context("missing committed prefix")?
                .finalize()
                .into(),
        )
    } else {
        None
    };
    Ok(Some(Position {
        offset,
        partial,
        tail_read,
        physical_len,
        identity,
        guard,
        tail,
        // A short unfinished record can still use a checkpoint entirely
        // inside the committed prefix. Never seed from uncommitted bytes.
        checkpoint: if audited.checkpoint.at <= offset {
            audited.checkpoint.state
        } else {
            None
        },
        partial_prefix,
    }))
}

fn stream(
    mut input: impl Read,
    start: u64,
    sealed: bool,
    line: &mut impl FnMut(u64, &[u8], bool) -> Result<()>,
    mut active: impl FnMut() -> bool,
) -> Result<(u64, bool)> {
    let mut block = vec![0; BLOCK];
    let mut carry = Vec::new();
    let mut offset = start;
    let mut consumed = start;
    loop {
        let n = match input.read(&mut block) {
            Ok(0) => break,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
            other => other?,
        };
        ensure!(active(), "已取消");
        let mut begin = 0;
        for end in memchr::memchr_iter(b'\n', &block[..n]) {
            let next = consumed + end as u64 + 1;
            let part = &block[begin..end];
            // Fast path: borrow the line right out of the input buffer.
            let len = next - offset - 1;
            if len > MAX_LINE as u64
                && (len != MAX_LINE as u64 + 1 || part.last().or(carry.last()) != Some(&b'\r'))
            {
                line(offset, &carry[..PREFIX], true)?;
            } else {
                let data = if carry.is_empty() {
                    part
                } else {
                    carry.extend_from_slice(part);
                    &carry[..]
                };
                let data = data.strip_suffix(b"\r").unwrap_or(data);
                line(offset, data, false)?;
            }
            carry.clear();
            begin = end + 1;
            offset = next;
        }
        consumed += n as u64;
        // Keep counting past the limit, but never retain the oversized body.
        if consumed - offset <= MAX_LINE as u64 + 1 {
            carry.extend_from_slice(&block[begin..n]);
        } else {
            carry.truncate(PREFIX);
        }
    }
    if sealed && consumed > offset {
        let oversized = consumed - offset > MAX_LINE as u64;
        line(
            offset,
            if oversized { &carry[..PREFIX] } else { &carry },
            oversized,
        )?;
        offset = consumed;
    }
    Ok((offset, offset != consumed))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;
    use tempfile::TempDir;

    fn fixture(name: &str, bytes: &[u8]) -> Result<(TempDir, Source)> {
        let home = tempfile::tempdir()?;
        let dir = home.path().join("sessions");
        fs::create_dir(&dir)?;
        fs::write(dir.join(name), bytes)?;
        let source = discover(home.path())?.pop().unwrap();
        Ok((home, source))
    }

    fn append(path: &Path, data: &[u8]) -> Result<()> {
        OpenOptions::new()
            .append(true)
            .open(path)?
            .write_all(data)?;
        Ok(())
    }

    type Digests = Vec<(u64, [u8; 32])>;

    fn audit(source: &Source, old: Option<&Position>) -> Result<(Position, Digests)> {
        let mut digests = vec![];
        let pos = read_audited(
            source,
            old,
            |_, _, _| Ok(()),
            |index, digest| {
                digests.push((index, digest.try_into()?));
                Ok(())
            },
        )?
        .context("unexpected replay")?;
        Ok((pos, digests))
    }

    fn expected(bytes: &[u8]) -> Digests {
        bytes
            .chunks(AUDIT_BLOCK as usize)
            .enumerate()
            .map(|(i, part)| (i as u64, Sha256::digest(part).into()))
            .collect()
    }

    #[test]
    fn incremental_blocks_match_replay_across_an_unfinished_line() -> Result<()> {
        let size = AUDIT_BLOCK as usize;
        let mut bytes = vec![b'a'; 2 * size + 8 * SAMPLE];
        let boundary = size + 5 * SAMPLE;
        bytes[boundary - 1] = b'\n';
        let (home, source) = fixture("a.jsonl", &bytes)?;
        let (old, mut blocks) = audit(&source, None)?;
        assert_eq!(blocks, expected(&bytes));
        assert!(old.partial && old.offset == boundary as u64);
        let restored = serde_json::from_slice(&serde_json::to_vec(&old)?)?;
        append(&source.path, b"\nnext\n")?;
        let new = discover(home.path())?.pop().unwrap();
        let (end, delta) = audit(&new, Some(&restored))?;
        assert_eq!(delta.iter().map(|b| b.0).collect::<Vec<_>>(), [1, 2]);
        blocks.truncate((old.offset / AUDIT_BLOCK) as usize);
        blocks.extend(delta);
        let (replayed, full) = audit(&new, None)?;
        assert_eq!(blocks, full);
        assert_eq!(serde_json::to_vec(&end)?, serde_json::to_vec(&replayed)?);

        // The old physical tail and the unchanged head do not cover this edit.
        bytes[boundary - 2 * SAMPLE] = b'b';
        bytes.extend_from_slice(b"\nnext\n");
        fs::write(&source.path, bytes)?;
        let changed = discover(home.path())?.pop().unwrap();
        assert!(check_guard(&changed, &old)?);
        assert!(read_audited(&changed, Some(&old), |_, _, _| panic!(), |_, _| panic!())?.is_none());
        Ok(())
    }

    #[test]
    fn audit_exact_boundaries_and_empty_file_emit_no_spurious_tail() -> Result<()> {
        let (home, source) = fixture("a.jsonl", &[])?;
        let (empty, no_blocks) = audit(&source, None)?;
        assert!(no_blocks.is_empty());
        assert!(!check_block(&source, 0, &[0; 32])?);
        let mut bytes = vec![b'x'; AUDIT_BLOCK as usize];
        *bytes.last_mut().unwrap() = b'\n';
        append(&source.path, &bytes)?;
        let new = discover(home.path())?.pop().unwrap();
        let (aligned, blocks) = audit(&new, Some(&empty))?;
        assert_eq!(blocks, expected(&bytes));
        assert!(check_block(&new, 0, &blocks[0].1)?);
        assert!(!check_block(&new, u64::MAX, &[0; 32])?);
        assert!(!check_block(&new, 0, &[0])?);
        append(&source.path, b"more\n")?;
        let new = discover(home.path())?.pop().unwrap();
        let (_, delta) = audit(&new, Some(&aligned))?;
        assert_eq!(delta, [(1, Sha256::digest(b"more\n").into())]);
        Ok(())
    }

    #[test]
    fn append_validates_the_old_tail_and_audit_finds_older_interior_edits() -> Result<()> {
        let size = AUDIT_BLOCK as usize;
        let mut bytes = vec![b'a'; size + 8 * SAMPLE];
        *bytes.last_mut().unwrap() = b'\n';
        let (home, source) = fixture("a.jsonl", &bytes)?;
        let (old, blocks) = audit(&source, None)?;
        bytes[2 * SAMPLE] = b'b';
        bytes.extend_from_slice(b"next\n");
        fs::write(&source.path, &bytes)?;
        let changed = discover(home.path())?.pop().unwrap();
        assert!(!check_block(&changed, 0, &blocks[0].1)?);
        let (_, delta) = audit(&changed, Some(&old))?;
        assert_eq!(delta, expected(&bytes)[1..]);

        bytes[size + 2 * SAMPLE] = b'b';
        fs::write(&source.path, &bytes)?;
        let changed = discover(home.path())?.pop().unwrap();
        assert!(check_guard(&changed, &old)?);
        assert!(read_audited(&changed, Some(&old), |_, _, _| panic!(), |_, _| panic!())?.is_none());
        Ok(())
    }

    #[test]
    fn zstd_audit_indexes_physical_bytes_and_propagates_callback_errors() -> Result<()> {
        // A standard skippable frame spans the first audit block but contributes
        // zero bytes to line offsets. A normal frame follows it.
        let mut raw = Vec::from(0x184d2a50u32.to_le_bytes());
        raw.extend((AUDIT_BLOCK as u32).to_le_bytes());
        raw.resize(8 + AUDIT_BLOCK as usize, b'x');
        raw.extend(zstd::encode_all(&b"abc\n"[..], 1)?);
        let (_home, source) = fixture("a.jsonl.zst", &raw)?;
        let (pos, blocks) = audit(&source, None)?;
        assert_eq!(pos.offset, 4);
        assert_eq!(blocks, expected(&raw));
        for (i, digest) in blocks {
            assert!(check_block(&source, i, &digest)?);
            let err = read_audited(
                &source,
                None,
                |_, _, _| Ok(()),
                |index, _| {
                    ensure!(index != i, "audit callback failed");
                    Ok(())
                },
            )
            .unwrap_err();
            assert!(err.to_string().contains("audit callback failed"));
        }
        Ok(())
    }

    #[test]
    fn discovery_is_scoped_and_requires_sessions() -> Result<()> {
        let home = tempfile::tempdir()?;
        let base = home.path();
        assert!(discover(base).is_err());
        let nested = base.join("sessions/年/月");
        fs::create_dir_all(&nested)?;
        fs::write(nested.join("test.JSONL"), b"{}\n")?;
        fs::write(nested.join("test.zst"), [])?;
        fs::write(nested.join("test.jsonl.tmp"), [])?;
        fs::write(base.join("outside.jsonl"), [])?;
        let sources = discover(base)?;
        assert_eq!(sources.len(), 1);
        assert_eq!(sources[0].id, key("sessions/年/月/test.JSONL"));
        assert_eq!(sources[0].stamp.len, 3);
        assert!(!sources[0].archive && !sources[0].compressed);
        let archive = base.join("archived_sessions");
        fs::create_dir(&archive)?;
        fs::write(archive.join("test.JSONL.ZsT"), [])?;
        let sources = discover(base)?;
        assert_eq!(sources.len(), 2);
        assert!(sources[1].archive && sources[1].compressed);
        Ok(())
    }

    #[test]
    fn links_do_not_expand_the_scan() -> Result<()> {
        #[cfg(unix)]
        use std::os::unix::fs::symlink as symlink_dir;
        #[cfg(windows)]
        use std::os::windows::fs::symlink_dir;
        let (home, src) = fixture("normal.jsonl", b"{}\n")?;
        let outside = tempfile::tempdir()?;
        fs::write(outside.path().join("outside.jsonl"), b"{}\n")?;
        let link = home.path().join("sessions/link");
        if let Err(e) = symlink_dir(outside.path(), &link) {
            // Some Windows accounts lack the create-symbolic-link privilege.
            if cfg!(windows) && e.raw_os_error() == Some(1314) {
                return Ok(());
            }
            return Err(e.into());
        }
        assert_eq!(discover(home.path())?.len(), 1);
        let mut stale = src;
        stale.path = link
            .parent()
            .unwrap()
            .canonicalize()?
            .join("link/outside.jsonl");
        stale.stamp = stamp(&fs::metadata(&stale.path)?)?;
        assert!(read(&stale, None, |_, _| panic!()).is_err());
        Ok(())
    }

    #[test]
    fn partial_restarts_at_byte_boundary_without_persisting_text() -> Result<()> {
        let (home, source) = fixture("a.jsonl", "甲\r\n\nprivate-data".as_bytes())?;
        let mut lines = vec![];
        let old = read(&source, None, |offset, bytes| {
            lines.push((offset, bytes.unwrap().to_vec()));
            Ok(())
        })?
        .unwrap();
        assert_eq!(lines, [(0, "甲".as_bytes().to_vec()), (5, vec![])]);
        assert_eq!((old.offset, old.partial), (6, true));
        let saved = serde_json::to_string(&old)?;
        assert!(!saved.contains("private-data"));
        let old = serde_json::from_str(&saved)?;
        append(&source.path, b"-end\n")?;
        let new = discover(home.path())?.pop().unwrap();
        assert!(check_guard(&new, &old)?);
        let mut seen = 0;
        let pos = read(&new, Some(&old), |offset, bytes| {
            assert_eq!(offset, 6);
            assert_eq!(bytes.unwrap(), b"private-data-end");
            seen += 1;
            Ok(())
        })?
        .unwrap();
        assert_eq!(seen, 1);
        assert_eq!((pos.offset, pos.partial), (new.stamp.len, false));
        Ok(())
    }

    #[test]
    fn rewritten_head_or_tail_before_growth_requires_replay() -> Result<()> {
        for at in [0, SAMPLE * 3 - 1] {
            let mut bytes = vec![b'a'; SAMPLE * 3];
            bytes.push(b'\n');
            let (home, source) = fixture("a.jsonl", &bytes)?;
            let old = read(&source, None, |_, _| Ok(()))?.unwrap();
            bytes[at] = b'b';
            bytes.extend_from_slice(b"new\n");
            fs::write(&source.path, bytes)?;
            let new = discover(home.path())?.pop().unwrap();
            assert!(!check_guard(&new, &old)?);
            assert!(read(&new, Some(&old), |_, _| panic!())?.is_none());
        }
        Ok(())
    }

    #[test]
    fn long_partial_does_not_hide_the_last_committed_record() -> Result<()> {
        let mut data = vec![b'a'; 4 * SAMPLE];
        data[2 * SAMPLE] = b'\n';
        let (home, source) = fixture("a.jsonl", &data)?;
        let old = read(&source, None, |_, _| Ok(()))?.unwrap();
        assert!(old.partial && check_guard(&source, &old)?);
        data[2 * SAMPLE - 1] = b'b';
        data.push(b'\n');
        fs::write(&source.path, data)?;
        let new = discover(home.path())?.pop().unwrap();
        assert!(!check_guard(&new, &old)?);
        assert!(read(&new, Some(&old), |_, _| panic!())?.is_none());
        Ok(())
    }

    #[test]
    fn concurrent_append_is_deferred_but_replacement_is_an_error() -> Result<()> {
        let (home, source) = fixture("a.jsonl", b"first\n")?;
        let old = read(&source, None, |off, _| {
            assert_eq!(off, 0);
            append(&source.path, b"next\n")
        })?
        .unwrap();
        assert_eq!(old.offset, 6);
        let new = discover(home.path())?.pop().unwrap();
        let result = read(&new, Some(&old), |off, _| {
            assert_eq!(off, 6);
            fs::rename(&new.path, new.path.with_extension("old"))?;
            fs::write(&new.path, b"first\nnext\nagain\n")?;
            Ok(())
        });
        assert!(result.is_err());
        let rotated = discover(home.path())?.pop().unwrap();
        assert!(!check_guard(&rotated, &old)?);
        assert!(read(&rotated, Some(&old), |_, _| panic!())?.is_none());
        Ok(())
    }

    #[test]
    fn truncation_and_callback_failure_propagate() -> Result<()> {
        let (_home, source) = fixture("a.jsonl", b"abc\n")?;
        assert!(read(&source, None, |_, _| anyhow::bail!("stop")).is_err());
        assert!(
            read(&source, None, |_, _| {
                fs::write(&source.path, [])?;
                Ok(())
            })
            .is_err()
        );
        assert!(read(&source, None, |_, _| panic!()).is_err());
        Ok(())
    }

    #[cfg(windows)]
    #[test]
    fn locked_file_can_be_inventoried_but_never_treated_as_empty() -> Result<()> {
        use std::os::windows::fs::OpenOptionsExt;
        let (home, source) = fixture("a.jsonl", b"abc\n")?;
        let _lock = OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(source.path)?;
        let locked = discover(home.path())?.pop().unwrap();
        assert_eq!(locked.stamp.len, 4);
        assert!(read(&locked, None, |_, _| panic!()).is_err());
        Ok(())
    }

    #[test]
    fn zstd_frames_can_split_a_line_and_end_without_lf() -> Result<()> {
        let mut data = zstd::encode_all(&b"one\nsec"[..], 1)?;
        data.extend(zstd::encode_all(&b"ond\nlast"[..], 1)?);
        let (_home, source) = fixture("a.jsonl.zst", &data)?;
        let mut lines = vec![];
        let pos = read(&source, None, |off, bytes| {
            lines.push((off, String::from_utf8(bytes.unwrap().to_vec())?));
            Ok(())
        })?
        .unwrap();
        assert_eq!(
            lines,
            [(0, "one".into()), (4, "second".into()), (11, "last".into())]
        );
        assert_eq!((pos.offset, pos.partial), (15, false));
        assert!(check_guard(&source, &pos)?);
        data.pop();
        let (_home, truncated) = fixture("b.jsonl.zst", &data)?;
        assert!(read(&truncated, None, |_, _| Ok(())).is_err());
        Ok(())
    }

    #[test]
    fn zstd_rejects_empty_stream_and_oversized_window() -> Result<()> {
        // A frame containing one empty last block, declaring a 64 MiB window.
        let large = [0x28, 0xb5, 0x2f, 0xfd, 0, 0x80, 1, 0, 0];
        for bytes in [&[][..], &large[..]] {
            let (_home, source) = fixture("a.jsonl.zst", bytes)?;
            assert!(read(&source, None, |_, _| Ok(())).is_err());
        }
        Ok(())
    }

    #[test]
    fn oversized_callback_only_exposes_the_prefix_even_at_zstd_eof() -> Result<()> {
        let mut bytes = vec![b'j'; MAX_LINE + 1];
        bytes[..PREFIX].fill(b'p');
        let data = zstd::encode_all(&bytes[..], 1)?;
        let (_home, source) = fixture("a.jsonl.zst", &data)?;
        let mut seen = 0;
        let mut callback = |off: u64, data: &[u8], oversized: bool| {
            assert!(oversized);
            assert_eq!(off, 0);
            assert_eq!(data, &[b'p'; PREFIX]);
            seen += 1;
            Ok(())
        };
        read_with_prefix(&source, None, &mut callback)?;
        bytes.push(b'\n');
        stream(&bytes[..], 0, false, &mut callback, || true)?;
        bytes.resize(MAX_LINE * 3, b'x');
        bytes[MAX_LINE + 1] = b'x';
        bytes.push(b'\n');
        stream(&bytes[..], 0, false, &mut callback, || true)?;
        assert_eq!(seen, 3);
        Ok(())
    }

    #[test]
    fn oversized_line_is_reported_once_and_never_hides_the_next_record() -> Result<()> {
        let mut data = vec![b'x'; MAX_LINE];
        data.extend_from_slice(b"\r\n");
        data.resize(MAX_LINE * 3, b'x');
        let (home, source) = fixture("a.jsonl", &data)?;
        let mut lines = vec![];
        let old = read(&source, None, |off, bytes| {
            lines.push((off, bytes.map(<[u8]>::len)));
            Ok(())
        })?
        .unwrap();
        assert!(old.partial);
        append(&source.path, b"\nend\n")?;
        let new = discover(home.path())?.pop().unwrap();
        let pos = read(&new, Some(&old), |off, bytes| {
            lines.push((off, bytes.map(<[u8]>::len)));
            Ok(())
        })?
        .unwrap();
        assert_eq!(
            lines,
            [
                (0, Some(MAX_LINE)),
                ((MAX_LINE + 2) as u64, None),
                ((data.len() + 1) as u64, Some(3)),
            ]
        );
        assert_eq!(pos.offset, new.stamp.len);
        Ok(())
    }
}

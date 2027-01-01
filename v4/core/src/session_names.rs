//! Optional local display metadata. Neither the titles nor the source IDs belong
//! in the usage ledger. A missing source must not prevent showing token counts.
use crate::model::key;
use rusqlite::{Connection, OpenFlags, Row};
use serde::Deserialize;
use std::{
    collections::HashMap,
    fs::{self, File},
    io::{Read, Seek, SeekFrom},
    path::{Path, PathBuf},
    time::Duration,
};

#[derive(Clone, Debug, Default)]
pub struct Meta {
    pub title: String,
    pub parent: String,
    pub child: bool,
    pub created_ms: i64,
}

const MAX_ROWS: usize = 50_000;
const INDEX_BYTES: u64 = 8 * 1024 * 1024;
const MAX_TITLE: usize = 120;

fn regular(path: &Path) -> bool {
    let Ok(meta) = fs::symlink_metadata(path) else {
        return false;
    };
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return false;
        }
    }
    meta.is_file()
}

fn id(s: &str) -> Option<String> {
    (!s.is_empty() && s.len() <= 256 && !s.chars().any(|c| c.is_control() || c.is_whitespace()))
        .then(|| key(s))
}

fn title(s: &str) -> String {
    let mut text = String::new();
    let mut space = false;
    let mut len = 0;
    for c in s.chars().take(4096) {
        if c.is_whitespace()
            || c.is_control()
            || matches!(c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')
        {
            space = !text.is_empty();
            continue;
        }
        if len + usize::from(space) >= MAX_TITLE {
            break;
        }
        if space {
            text.push(' ');
            len += 1;
            space = false;
        }
        text.push(c);
        len += 1;
    }
    text
}

fn millis(t: i64) -> i64 {
    match t {
        1..=99_999_999_999 => t * 1000,
        100_000_000_000..=253_402_300_799_999 => t,
        _ => 0,
    }
}

#[derive(Deserialize)]
struct Name {
    id: String,
    thread_name: String,
    #[serde(default)]
    updated_at: serde_json::Value,
}

// The index is append-only. Prefer newer timestamps, then the later line.
fn index(path: &Path, out: &mut HashMap<String, Meta>) -> std::io::Result<()> {
    let mut file = File::open(path)?;
    let len = file.metadata()?.len();
    let start = len.saturating_sub(INDEX_BYTES + 1);
    file.seek(SeekFrom::Start(start))?;
    let mut bytes = Vec::new();
    file.take(len - start).read_to_end(&mut bytes)?;
    let mut dates = HashMap::new();
    let mut lines = bytes.split(|&b| b == b'\n');
    if start > 0 {
        lines.next();
    }
    for line in lines.rev() {
        if line.len() > 16 * 1024 {
            continue;
        }
        let line = line
            .strip_prefix(b"\xef\xbb\xbf")
            .unwrap_or(line)
            .trim_ascii();
        if !line.starts_with(b"{") {
            continue;
        }
        let Ok(row) = serde_json::from_slice::<Name>(line) else {
            continue;
        };
        let Some(k) = id(&row.id) else { continue };
        let name = title(&row.thread_name);
        if name.is_empty() {
            continue;
        }
        let updated = row
            .updated_at
            .as_str()
            .and_then(|s| chrono::DateTime::parse_from_rfc3339(s).ok())
            .map(|t| t.timestamp_millis())
            .unwrap_or_else(|| millis(row.updated_at.as_i64().unwrap_or_default()));
        if dates.get(&k).is_some_and(|&t| t >= updated) {
            continue;
        }
        dates.insert(k.clone(), updated);
        out.entry(k).or_default().title = name;
        if dates.len() >= MAX_ROWS {
            break;
        }
    }
    Ok(())
}

fn state_file(home: &Path) -> Option<PathBuf> {
    fs::read_dir(home)
        .ok()?
        .take(4096)
        .flatten()
        .filter_map(|entry| {
            let name = entry.file_name();
            let n = name
                .to_str()?
                .strip_prefix("state_")?
                .strip_suffix(".sqlite")?;
            if !n.bytes().all(|b| b.is_ascii_digit()) {
                return None;
            }
            let version = n.parse::<u32>().ok()?;
            regular(&entry.path()).then(|| (version, entry.path()))
        })
        .max()
        .map(|(_, p)| p)
}

// Read the checkpointed main file only. Even a normal read-only SQLite
// connection may create or update WAL sidecars in the user's Codex home.
fn open_state(path: &Path) -> Option<Connection> {
    let path = std::path::absolute(path).ok()?;
    let path = path.to_str()?;
    #[cfg(windows)]
    let path = path
        .strip_prefix(r"\\?\")
        .unwrap_or(path)
        .replace('\\', "/");
    // The URI form below represents a drive path, never a UNC authority.
    #[cfg(windows)]
    if path.as_bytes().get(1..3) != Some(b":/") {
        return None;
    }
    let escaped = path
        .replace('%', "%25")
        .replace('?', "%3F")
        .replace('#', "%23");
    let slash = if cfg!(windows) { "/" } else { "" };
    let uri = format!("file:{slash}{escaped}?mode=ro&immutable=1");
    let flags = OpenFlags::SQLITE_OPEN_READ_ONLY
        | OpenFlags::SQLITE_OPEN_URI
        | OpenFlags::SQLITE_OPEN_NO_MUTEX;
    let db = Connection::open_with_flags(uri, flags).ok()?;
    db.busy_timeout(Duration::ZERO).ok()?;
    db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA temp_store=MEMORY;")
        .ok()?;
    Some(db)
}

fn text<'a>(row: &'a Row<'_>, column: usize) -> &'a str {
    row.get_ref(column)
        .ok()
        .and_then(|v| v.as_str().ok())
        .unwrap_or_default()
}

// Avoid following a view into unrelated tables, even with familiar column names.
fn table(db: &Connection, name: &str) -> bool {
    db.query_row(
        "SELECT EXISTS(SELECT 1 FROM pragma_table_list WHERE schema='main' AND type='table' AND name=?)",
        [name],
        |row| row.get(0),
    ).unwrap_or(false)
}

fn recent<'a>(db: &'a Connection, query: &str) -> rusqlite::Result<rusqlite::Statement<'a>> {
    // Keep recent inserts on large homes, without sorting the full table.
    // A WITHOUT ROWID schema still yields a bounded subset.
    db.prepare(&format!("{query} ORDER BY rowid DESC LIMIT ?"))
        .or_else(|_| db.prepare(&format!("{query} LIMIT ?")))
}

fn threads(db: &Connection, out: &mut HashMap<String, Meta>) -> rusqlite::Result<()> {
    // Older databases may lack some of the optional columns. Only interpolate
    // names from this fixed allowlist into the projection.
    let mut info = db.prepare("PRAGMA main.table_info(threads)")?;
    let columns = info
        .query_map([], |row| row.get::<_, String>(1))?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    let fields = ["title", "created_at", "agent_nickname", "agent_path"]
        .map(|name| {
            if columns.iter().any(|s| s == name) {
                name
            } else {
                "NULL"
            }
        })
        .join(",");
    let mut stmt = recent(db, &format!("SELECT id,{fields} FROM main.threads"))?;
    let mut rows = stmt.query([MAX_ROWS])?;
    while let Some(row) = rows.next()? {
        let Some(k) = id(text(row, 0)) else { continue };
        let meta = out.entry(k).or_default();
        meta.created_ms = millis(row.get(2).unwrap_or_default());
        let agent = text(row, 4)
            .strip_prefix("/root/")
            .and_then(|s| s.rsplit('/').next())
            .filter(|s| !s.is_empty());
        meta.child |= agent.is_some();
        let nickname = title(text(row, 3));
        meta.title = if !nickname.is_empty() {
            nickname
        } else if let Some(agent) = agent {
            title(agent)
        } else {
            title(text(row, 1))
        };
    }
    Ok(())
}

fn edges(db: &Connection, out: &mut HashMap<String, Meta>) -> rusqlite::Result<()> {
    // Completed agents still contributed usage. A fork or a similar-looking
    // agent path is never evidence of a specific parent.
    let mut stmt = recent(
        db,
        "SELECT parent_thread_id,child_thread_id FROM main.thread_spawn_edges",
    )?;
    let mut rows = stmt.query([MAX_ROWS])?;
    while let Some(row) = rows.next()? {
        let (Some(parent), Some(child)) = (id(text(row, 0)), id(text(row, 1))) else {
            continue;
        };
        if parent == child {
            continue;
        }
        let meta = out.entry(child).or_default();
        if !meta.child {
            meta.parent = parent;
            meta.child = true;
        } else if meta.parent != parent {
            // A conflicting edge must not attribute usage to either parent.
            meta.parent.clear();
        }
    }
    Ok(())
}

fn state(path: &Path) -> Option<HashMap<String, Meta>> {
    // Immutable reads take no locks. Discard a result if a rollback journal
    // is active or the checkpoint changed while reading.
    let stamp = || {
        if fs::symlink_metadata(path.with_extension("sqlite-journal")).is_ok_and(|m| m.len() > 0) {
            return None;
        }
        let meta = fs::metadata(path).ok()?;
        Some((meta.len(), meta.modified().ok()?))
    };
    let before = stamp()?;
    let db = open_state(path)?;
    let mut out = HashMap::new();
    if table(&db, "thread_spawn_edges") && edges(&db, &mut out).is_err() {
        out.clear();
    }
    if table(&db, "threads") {
        let _ = threads(&db, &mut out);
    }
    (stamp()? == before).then_some(out)
}

pub fn load(home: &Path) -> HashMap<String, Meta> {
    let mut out = state_file(home)
        .and_then(|path| state(&path))
        .unwrap_or_default();
    let path = home.join("session_index.jsonl");
    if regular(&path) {
        let _ = index(&path, &mut out);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn index_survives_bad_database_and_resolves_renames() {
        let temp = tempfile::tempdir().unwrap();
        let home = temp.path();
        assert!(load(home).is_empty());
        assert_eq!(fs::read_dir(home).unwrap().count(), 0);
        fs::write(home.join("state_5.sqlite"), b"not sqlite").unwrap();
        fs::write(home.join("session_index.jsonl"), concat!(
            "\u{feff}", r#"{"id":"one","thread_name":"before","updated_at":"2026-10-15T08:00:00Z"}"#, "\r\n",
            r#"{"id":"one","thread_name":"  中文\n标题\u0000\tA ","updated_at":"2026-10-15T08:00:00Z"}"#, "\n",
            r#"{"id":"one","thread_name":"old","updated_at":"2026-10-15T09:20:00+02:00"}"#, "\n",
            r#"{"id":"one","thread_name":" "}"#, "\n",
            r#"["two","ignore"]"#, "\n",
            r#"{"id":"bad id","thread_name":"ignore"}"#, "\n",
            r#"{"id":"truncated","thread_name":"oops"#,
        )).unwrap();
        let map = load(home);
        assert_eq!(map.len(), 1);
        assert_eq!(map[&key("one")].title, "中文 标题 A");
        assert_eq!(title(&"🌙".repeat(999)).chars().count(), MAX_TITLE);
    }

    #[test]
    fn checkpointed_metadata_without_wal_side_effects() {
        let temp = tempfile::tempdir().unwrap();
        let home = temp.path().join("中文 # %23 & test");
        fs::create_dir(&home).unwrap();
        let path = home.join("state_5.sqlite");
        {
            let db = Connection::open(&path).unwrap();
            db.execute_batch("
                PRAGMA journal_mode=WAL;
                CREATE TABLE threads(id, title, created_at, agent_nickname, agent_path, forked_from_id);
                INSERT INTO threads VALUES
                    ('main','original',1700000000,NULL,'/root',NULL),
                    ('child','generated',1700000000001,'Agent','/root/one',NULL),
                    ('leaf',NULL,NULL,NULL,'/root/one/two',NULL),
                    ('fork','my branch',NULL,NULL,NULL,'main'),
                    ('orphan',NULL,NULL,NULL,'/root/unknown',NULL);
                CREATE TABLE thread_spawn_edges(parent_thread_id, child_thread_id, status);
                INSERT INTO thread_spawn_edges VALUES
                    ('main','child','completed'),('child','leaf','running'),
                    ('fork','fork','running'),('main','ambiguous','active'),
                    ('child','ambiguous','active'),('main','ambiguous','active');
            ").unwrap();
        }
        fs::write(
            home.join("session_index.jsonl"),
            r#"{"id":"main","thread_name":"renamed"}"#,
        )
        .unwrap();
        let before = fs::read(&path).unwrap();
        let map = load(&fs::canonicalize(&home).unwrap());
        assert_eq!(fs::read_dir(&home).unwrap().count(), 2);
        assert_eq!(fs::read(path).unwrap(), before);
        let main = &map[&key("main")];
        assert_eq!(main.title, "renamed");
        assert_eq!(main.created_ms, 1_700_000_000_000);
        assert!(!main.child);
        let child = &map[&key("child")];
        assert_eq!(child.title, "Agent");
        assert_eq!(child.parent, key("main"));
        assert_eq!(child.created_ms, 1_700_000_000_001);
        assert_eq!(map[&key("leaf")].parent, key("child"));
        assert_eq!(map[&key("leaf")].title, "two");
        assert!(!map[&key("fork")].child);
        for name in ["orphan", "ambiguous"] {
            assert!(map[&key(name)].child && map[&key(name)].parent.is_empty());
        }
    }

    #[test]
    fn optional_columns_numeric_versions_and_views() {
        let temp = tempfile::tempdir().unwrap();
        let home = temp.path();
        fs::write(home.join("state_9.sqlite"), b"old").unwrap();
        fs::write(home.join("state_backup.sqlite"), b"unrelated").unwrap();
        let path = home.join("state_10.sqlite");
        let db = Connection::open(path).unwrap();
        db.execute_batch("
            CREATE TABLE threads(id TEXT PRIMARY KEY, title) WITHOUT ROWID;
            INSERT INTO threads VALUES('x', 'title');
            CREATE VIEW thread_spawn_edges AS SELECT 'a' AS parent_thread_id, 'x' AS child_thread_id;
        ").unwrap();
        let map = load(home);
        assert_eq!(map[&key("x")].title, "title");
        assert!(!map[&key("x")].child);
    }

    #[test]
    fn active_wal_is_untouched_and_index_fills_in_new_name() {
        let temp = tempfile::tempdir().unwrap();
        let home = temp.path();
        let db = Connection::open(home.join("state_5.sqlite")).unwrap();
        db.execute_batch(
            "
            PRAGMA journal_mode=WAL;
            CREATE TABLE threads(id, title);
            INSERT INTO threads VALUES('a','old');
            PRAGMA wal_checkpoint(TRUNCATE);
            INSERT INTO threads VALUES('b','new');
        ",
        )
        .unwrap();
        fs::write(
            home.join("session_index.jsonl"),
            r#"{"id":"b","thread_name":"from index"}"#,
        )
        .unwrap();
        let snapshot = || {
            ["state_5.sqlite", "state_5.sqlite-wal", "state_5.sqlite-shm"]
                .map(|name| fs::read(home.join(name)).unwrap())
        };
        let before = snapshot();
        let map = load(home);
        assert_eq!(map[&key("a")].title, "old");
        assert_eq!(map[&key("b")].title, "from index");
        assert!(before == snapshot());
    }

    #[test]
    fn rollback_transaction_falls_back_to_bounded_index_tail() {
        use std::io::Write;
        let temp = tempfile::tempdir().unwrap();
        let home = temp.path();
        let db = Connection::open(home.join("state_5.sqlite")).unwrap();
        db.execute_batch(
            "
            PRAGMA journal_mode=DELETE;
            CREATE TABLE threads(id, title);
            INSERT INTO threads VALUES ('active','busy');
            BEGIN EXCLUSIVE;
            UPDATE threads SET title='uncommitted';
        ",
        )
        .unwrap();
        let mut f = File::create(home.join("session_index.jsonl")).unwrap();
        f.write_all(br#"{"id":"old","thread_name":"expired"}"#)
            .unwrap();
        f.seek(SeekFrom::Start(INDEX_BYTES + 100)).unwrap();
        f.write_all(b"\n").unwrap();
        f.write_all(br#"{"id":"tail","thread_name":"latest"}"#)
            .unwrap();
        drop(f);
        let map = load(home);
        assert_eq!(map.len(), 1);
        assert_eq!(map[&key("tail")].title, "latest");
        db.execute_batch("ROLLBACK").unwrap();
    }
}

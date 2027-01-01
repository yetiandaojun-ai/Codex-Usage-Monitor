//! Single-use, read-only app-server client. Raw RPC values never go to the UI or logs.
use codex_meter::model::key;
use serde_json::{Value, json};
use std::{
    fs::File,
    io::{Read, Write},
    os::windows::{
        ffi::OsStrExt,
        io::{AsRawHandle, FromRawHandle},
    },
    path::Path,
    sync::atomic::{AtomicBool, Ordering},
    time::{Duration, Instant},
};
use windows::{
    Win32::{
        Foundation::{HANDLE, HANDLE_FLAG_INHERIT, SetHandleInformation, WAIT_OBJECT_0},
        System::{
            JobObjects::*,
            Pipes::{CreatePipe, PeekNamedPipe},
            Threading::*,
        },
    },
    core::{Owned, PCWSTR, PWSTR},
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Fault {
    Missing,
    LoggedOut,
    AccountChanged,
    QuotaChanged,
    Timeout,
    Cancelled,
    Offline,
    Protocol,
}

struct Budget<'a> {
    start: Instant,
    timeout: Duration,
    cancel: &'a AtomicBool,
}

impl Budget<'_> {
    fn remaining(&self) -> Result<Duration, Fault> {
        if self.cancel.load(Ordering::Acquire) {
            return Err(Fault::Cancelled);
        }
        let left = self.timeout.saturating_sub(self.start.elapsed());
        if left.is_zero() {
            return Err(Fault::Timeout);
        }
        Ok(left)
    }
}

/// The caller resolves an absolute, trusted codex.exe before invoking this function.
pub fn query(
    exe: &Path,
    home: &Path,
    cancel: &AtomicBool,
    timeout: Duration,
) -> Result<Value, Fault> {
    let budget = Budget {
        start: Instant::now(),
        timeout,
        cancel,
    };
    budget.remaining()?;
    let mut client = Client::open(exe, home, "app-server --listen stdio://")?;
    let answer = exchange(|request| client.call(request, &budget));
    drop(client);
    budget.remaining()?;
    answer
}

fn exchange(mut send: impl FnMut(Value) -> Result<Value, Fault>) -> Result<Value, Fault> {
    let init = send(json!({
        "id": 1, "method": "initialize",
        "params": {"clientInfo": {"name": "codex_usage_monitor", "title": null,
                   "version": env!("CARGO_PKG_VERSION")}, "capabilities": null}
    }))?;
    if !init.is_object() {
        return Err(Fault::Protocol);
    }
    send(json!({"method":"initialized"}))?;
    let account = |id| json!({"id": id, "method":"account/read", "params":{"refreshToken":false}});
    let before = identity(send(account(2))?)?;
    let result = send(json!({"id":3, "method":"account/rateLimits/read"}))?;
    let after = identity(send(account(4))?)?;
    if before != after {
        return Err(Fault::AccountChanged);
    }
    let (email, plan) = before;
    let mut clean = json!({"planType": plan});
    if let Some(id) = nonempty(&result["accountId"])? {
        clean["accountHash"] = key(id).into();
    } else {
        clean["fallbackHash"] = email.ok_or(Fault::Protocol)?.into();
    }
    if !result["ordinaryUsageAllowed"].is_null() {
        clean["ordinaryUsageAllowed"] = result["ordinaryUsageAllowed"]
            .as_bool()
            .ok_or(Fault::Protocol)?
            .into();
    }
    clean["rateLimits"] = snapshot(&result["rateLimits"])?;
    clean["rateLimitsByLimitId"] = Value::Null;
    if !result["rateLimitsByLimitId"].is_null() {
        let buckets = result["rateLimitsByLimitId"]
            .as_object()
            .ok_or(Fault::Protocol)?;
        let mut map = serde_json::Map::new();
        for (id, value) in buckets {
            map.insert(label(id)?.to_owned(), snapshot(value)?);
        }
        clean["rateLimitsByLimitId"] = Value::Object(map);
    }
    Ok(clean)
}

fn nonempty(v: &Value) -> Result<Option<&str>, Fault> {
    match v {
        Value::Null => Ok(None),
        Value::String(s) if s.trim().is_empty() => Ok(None),
        Value::String(s) => Ok(Some(s.trim())),
        _ => Err(Fault::Protocol),
    }
}

fn label(s: &str) -> Result<&str, Fault> {
    if s.is_empty()
        || s.len() > 128
        || !s
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"._-:".contains(&b))
    {
        return Err(Fault::Protocol);
    }
    Ok(s)
}

fn identity(result: Value) -> Result<(Option<String>, String), Fault> {
    let account = result.get("account").ok_or(Fault::Protocol)?;
    if account.is_null() {
        return Err(Fault::LoggedOut);
    }
    match account["type"].as_str() {
        Some("chatgpt") => (),
        Some("apiKey" | "amazonBedrock") => return Err(Fault::LoggedOut),
        _ => return Err(Fault::Protocol),
    }
    let hash = nonempty(&account["email"])?.map(|s| key(&s.to_ascii_lowercase()));
    let plan = label(account["planType"].as_str().ok_or(Fault::Protocol)?)?;
    Ok((hash, plan.to_owned()))
}

// Discard free text, backend banners, credit balances, and any new opaque fields.
fn snapshot(value: &Value) -> Result<Value, Fault> {
    if !value.is_object() {
        return Err(Fault::Protocol);
    }
    let mut out = json!({});
    for field in ["limitId", "planType", "rateLimitReachedType"] {
        if let Some(s) = nonempty(&value[field])? {
            out[field] = label(s)?.into();
        }
    }
    for field in ["spendControlReached", "ordinaryUsageAllowed"] {
        if !value[field].is_null() {
            out[field] = value[field].as_bool().ok_or(Fault::Protocol)?.into();
        }
    }
    for window in ["primary", "secondary"] {
        let w = &value[window];
        if w.is_null() {
            continue;
        }
        if !w.is_object() {
            return Err(Fault::Protocol);
        }
        for field in ["usedPercent", "windowDurationMins", "resetsAt"] {
            if !(w[field].is_number() || w[field].is_null()) {
                return Err(Fault::Protocol);
            }
            out[window][field] = w[field].clone();
        }
    }
    Ok(out)
}

fn rpc_fault(error: &Value) -> Fault {
    match error["code"].as_i64() {
        Some(-32700 | -32602..=-32600) | None => return Fault::Protocol,
        Some(401) => return Fault::LoggedOut,
        _ => (),
    }
    let message = error["message"]
        .as_str()
        .unwrap_or_default()
        .to_ascii_lowercase();
    if [
        "401",
        "unauthorized",
        "not logged",
        "login required",
        "sign in",
        "authentication required",
        "not authenticated",
        "requires chatgpt",
    ]
    .iter()
    .any(|s| message.contains(s))
    {
        Fault::LoggedOut
    } else {
        Fault::Offline
    }
}

fn response(line: &[u8], id: u64) -> Result<Option<Value>, Fault> {
    let mut msg: Value = serde_json::from_slice(line).map_err(|_| Fault::Protocol)?;
    if let Some(method) = msg.get("method") {
        // No server-initiated requests are supported or acknowledged.
        if !method.is_string() || msg.get("id").is_some() {
            return Err(Fault::Protocol);
        }
        if id >= 3 && method == "account/updated" {
            return Err(Fault::AccountChanged);
        }
        // A sparse update during the read or the final identity check can
        // supersede the snapshot. It carries no stable account identity.
        // Discard this exchange and use the scheduler's bounded backoff,
        // without issuing extra requests in this process.
        if id >= 3 && method == "account/rateLimits/updated" {
            let bucket = &msg["params"]["rateLimits"]["limitId"];
            if nonempty(bucket)?.is_none_or(|name| name.eq_ignore_ascii_case("codex")) {
                return Err(Fault::QuotaChanged);
            }
        }
        return Ok(None);
    }
    if msg["id"].as_u64() != Some(id) {
        return Err(Fault::Protocol);
    }
    if let Some(error) = msg.get("error") {
        return Err(rpc_fault(error));
    }
    Ok(Some(msg.get_mut("result").ok_or(Fault::Protocol)?.take()))
}

// next_line may already have read additional notifications in the same
// pipe chunk as the final reply. Inspect them without waiting for more I/O.
fn check_final_tail(pending: &[u8]) -> Result<(), Fault> {
    for line in pending.split_inclusive(|&b| b == b'\n') {
        if !line.ends_with(b"\n") || response(line, 4)?.is_some() {
            return Err(Fault::Protocol);
        }
    }
    Ok(())
}

const MAX_LINE: usize = 256 * 1024;
const MAX_OUTPUT: usize = 512 * 1024;
const PIPE_SIZE: u32 = 8192;

/// Explicitly pass process essentials and network settings, never API-key variables.
fn environment(home: &Path) -> Vec<u16> {
    let mut env = Vec::new();
    for name in [
        "ALL_PROXY",
        "APPDATA",
        "CODEX_HOME",
        "COMSPEC",
        "HOME",
        "HOMEDRIVE",
        "HOMEPATH",
        "HTTPS_PROXY",
        "HTTP_PROXY",
        "LOCALAPPDATA",
        "NO_PROXY",
        "PATH",
        "PATHEXT",
        "PROGRAMDATA",
        "RAYON_NUM_THREADS",
        "SSL_CERT_DIR",
        "SSL_CERT_FILE",
        "SYSTEMROOT",
        "TEMP",
        "TMP",
        "TOKIO_WORKER_THREADS",
        "USERPROFILE",
        "WINDIR",
    ] {
        let value = match name {
            "CODEX_HOME" => home.as_os_str().to_owned(),
            "TOKIO_WORKER_THREADS" | "RAYON_NUM_THREADS" => "2".into(),
            _ if cfg!(test) && name != "SYSTEMROOT" => continue,
            _ => match std::env::var_os(name) {
                Some(value) => value,
                None => continue,
            },
        };
        env.extend(name.encode_utf16());
        env.push(b'=' as u16);
        env.extend(value.encode_wide());
        env.push(0);
    }
    env.push(0);
    env
}

fn pipe() -> Result<(File, File), Fault> {
    let (mut read, mut write) = (HANDLE::default(), HANDLE::default());
    // SAFETY: CreatePipe returns two fresh, synchronous, non-inheritable handles.
    unsafe {
        CreatePipe(&mut read, &mut write, None, PIPE_SIZE).map_err(|_| Fault::Offline)?;
        Ok((
            File::from_raw_handle(read.0),
            File::from_raw_handle(write.0),
        ))
    }
}

fn new_job() -> Result<Owned<HANDLE>, Fault> {
    let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    // SAFETY: the unnamed job has exactly one owner, never inherited by descendants.
    unsafe {
        let job = Owned::new(CreateJobObjectW(None, None).map_err(|_| Fault::Offline)?);
        SetInformationJobObject(
            *job,
            JobObjectExtendedLimitInformation,
            std::ptr::from_ref(&limits).cast(),
            size_of_val(&limits) as u32,
        )
        .map_err(|_| Fault::Offline)?;
        Ok(job)
    }
}

struct Client {
    _job: Owned<HANDLE>,
    process: Owned<HANDLE>,
    input: File,
    output: File,
    pending: Vec<u8>,
    total: usize,
    sent: usize,
}

impl Client {
    fn open(exe: &Path, home: &Path, args: &'static str) -> Result<Self, Fault> {
        if [exe, home]
            .iter()
            .any(|p| !p.is_absolute() || p.as_os_str().encode_wide().any(|c| c == 0))
        {
            return Err(Fault::Missing);
        }
        let application = windows::core::HSTRING::from(exe.as_os_str());
        let directory =
            windows::core::HSTRING::from(exe.parent().ok_or(Fault::Missing)?.as_os_str());
        // lpApplicationName selects the executable. No shell, path lookup or user-supplied arguments.
        let mut command: Vec<_> = format!("codex.exe {args}\0").encode_utf16().collect();
        let env = environment(home);
        let job = new_job()?;
        let (reader, input) = pipe()?;
        let (output, writer) = pipe()?;
        let null = File::options()
            .write(true)
            .open(r"\\.\NUL")
            .map_err(|_| Fault::Offline)?;
        let handles = [&reader, &writer, &null].map(|f| HANDLE(f.as_raw_handle()));
        let jobs = [*job];
        let mut info = PROCESS_INFORMATION::default();

        // SAFETY: handles, job, attribute storage and all pointers remain live and stable
        // through CreateProcessW. Assigning the job at creation closes the spawn/assign race,
        // including abrupt parent exit. Fail closed if the OS refuses either attribute.
        unsafe {
            for handle in handles {
                SetHandleInformation(handle, HANDLE_FLAG_INHERIT.0, HANDLE_FLAG_INHERIT)
                    .map_err(|_| Fault::Offline)?;
            }
            let mut bytes = 0;
            let _ = InitializeProcThreadAttributeList(None, 2, None, &mut bytes);
            if bytes == 0 {
                return Err(Fault::Offline);
            }
            let mut storage = vec![0usize; bytes.div_ceil(size_of::<usize>())];
            let ptr = LPPROC_THREAD_ATTRIBUTE_LIST(storage.as_mut_ptr().cast());
            InitializeProcThreadAttributeList(Some(ptr), 2, None, &mut bytes)
                .map_err(|_| Fault::Offline)?;
            let attributes = Owned::new(ptr);
            for (kind, values) in [
                (PROC_THREAD_ATTRIBUTE_JOB_LIST, jobs.as_slice()),
                (PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles.as_slice()),
            ] {
                UpdateProcThreadAttribute(
                    *attributes,
                    0,
                    kind as usize,
                    Some(values.as_ptr().cast()),
                    size_of_val(values),
                    None,
                    None,
                )
                .map_err(|_| Fault::Offline)?;
            }
            let start = STARTUPINFOEXW {
                StartupInfo: STARTUPINFOW {
                    cb: size_of::<STARTUPINFOEXW>() as u32,
                    dwFlags: STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW,
                    wShowWindow: 0,
                    hStdInput: handles[0],
                    hStdOutput: handles[1],
                    hStdError: handles[2],
                    ..Default::default()
                },
                lpAttributeList: *attributes,
            };
            CreateProcessW(
                PCWSTR(application.as_ptr()),
                Some(PWSTR(command.as_mut_ptr())),
                None,
                None,
                true,
                CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT,
                Some(env.as_ptr().cast()),
                PCWSTR(directory.as_ptr()),
                std::ptr::from_ref(&start).cast(),
                &mut info,
            )
            .map_err(|_| Fault::Missing)?;
            drop(Owned::new(info.hThread));
            Ok(Self {
                _job: job,
                process: Owned::new(info.hProcess),
                input,
                output,
                pending: Vec::new(),
                total: 0,
                sent: 0,
            })
        }
    }

    fn call(&mut self, request: Value, budget: &Budget<'_>) -> Result<Value, Fault> {
        budget.remaining()?;
        let mut data = serde_json::to_vec(&request).map_err(|_| Fault::Protocol)?;
        data.push(b'\n');
        // All five fixed writes together fit even if the child never reads stdin.
        self.sent += data.len();
        if self.sent > 1024 {
            return Err(Fault::Protocol);
        }
        self.input.write_all(&data).map_err(|_| Fault::Offline)?;
        let Some(id) = request["id"].as_u64() else {
            return Ok(Value::Null);
        };
        for _ in 0..128 {
            let line = self.next_line(budget)?;
            if let Some(value) = response(&line, id)? {
                if id == 4 {
                    check_final_tail(&self.pending)?;
                }
                return Ok(value);
            }
        }
        Err(Fault::Protocol)
    }

    fn available(&self) -> Result<u32, Fault> {
        let mut available = 0;
        unsafe {
            PeekNamedPipe(
                HANDLE(self.output.as_raw_handle()),
                None,
                0,
                None,
                Some(&mut available),
                None,
            )
            .map_err(|_| Fault::Offline)?;
        }
        Ok(available)
    }

    fn next_line(&mut self, budget: &Budget<'_>) -> Result<Vec<u8>, Fault> {
        let mut bytes = [0; PIPE_SIZE as usize];
        let mut searched = 0;
        loop {
            let left = budget.remaining()?;
            if let Some(index) = self.pending[searched..].iter().position(|&b| b == b'\n') {
                let end = searched + index;
                if end > MAX_LINE {
                    return Err(Fault::Protocol);
                }
                return Ok(self.pending.drain(..=end).collect());
            }
            searched = self.pending.len();
            if searched > MAX_LINE {
                return Err(Fault::Protocol);
            }
            // This is the only reader. Never block on a partial line, or leave a reader thread.
            let available = self.available()?;
            if available == 0 {
                let wait_ms = left.as_millis().clamp(1, 10) as u32;
                // Read any final buffered bytes before treating process exit as a disconnect.
                if unsafe { WaitForSingleObject(*self.process, wait_ms) } == WAIT_OBJECT_0
                    && self.available()? == 0
                {
                    return Err(Fault::Offline);
                }
                continue;
            }
            let n = self
                .output
                .read(&mut bytes[..available.min(PIPE_SIZE) as usize])
                .map_err(|_| Fault::Offline)?;
            if n == 0 {
                return Err(Fault::Offline);
            }
            self.total += n;
            if self.total > MAX_OUTPUT {
                return Err(Fault::Protocol);
            }
            self.pending.extend_from_slice(&bytes[..n]);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fake_account(email: Option<&str>) -> Value {
        json!({"account":{"type":"chatgpt","email":email,"planType":"plus"}})
    }

    fn mock(before: Value, id: Option<&str>, after: Value) -> Result<Value, Fault> {
        let bucket = json!({"limitId":"codex", "primary":{"usedPercent":17, "windowDurationMins":300,
            "resetsAt":2000000000, "ignored":"private"}, "limitName":"private"});
        let quota = json!({
            "accountId":id, "rateLimits":bucket, "ordinaryUsageAllowed":false,
            "rateLimitUpsell":{"text":"private"}, "rateLimitsByLimitId":{"codex":bucket}
        });
        let mut replies = [json!({}), Value::Null, before, quota, after].into_iter();
        exchange(|_| Ok(replies.next().unwrap()))
    }

    #[test]
    fn keeps_only_quota_and_a_pseudonym() {
        let account = fake_account(Some("SYNTHETIC@example.invalid"));
        let result = mock(account.clone(), Some("  account-private "), account.clone()).unwrap();
        assert_eq!(result["accountHash"], key("account-private"));
        assert!(result.get("fallbackHash").is_none());
        assert_eq!(result["planType"], "plus");
        assert_eq!(result["ordinaryUsageAllowed"], false);
        assert_eq!(result["rateLimitsByLimitId"]["codex"], result["rateLimits"]);
        assert_eq!(result["rateLimits"]["primary"]["usedPercent"], 17);
        assert!(!result.to_string().contains("private"));
        assert!(!result.to_string().contains('@'));
        let result = mock(account.clone(), None, account).unwrap();
        assert_eq!(result["fallbackHash"], key("synthetic@example.invalid"));
        assert!(result.get("accountHash").is_none());
        assert!(!result.to_string().contains('@'));
        assert!(mock(fake_account(None), Some("fixture"), fake_account(None)).is_ok());
        assert_eq!(
            mock(fake_account(None), None, fake_account(None)),
            Err(Fault::Protocol)
        );
    }

    #[test]
    fn refuses_logged_out_or_changing_accounts() {
        let before = fake_account(Some("a@example.invalid"));
        let mut changed = before.clone();
        changed["account"]["planType"] = "pro".into();
        for after in [
            fake_account(Some("b@example.invalid")),
            fake_account(None),
            changed,
        ] {
            assert_eq!(
                mock(before.clone(), Some("fixture"), after),
                Err(Fault::AccountChanged)
            );
        }
        for account in [
            json!(null),
            json!({"type":"apiKey"}),
            json!({"type":"amazonBedrock"}),
        ] {
            let mut calls = 0;
            let result = exchange(|_| {
                calls += 1;
                Ok(json!({"account": account}))
            });
            assert_eq!(result, Err(Fault::LoggedOut));
            assert_eq!(calls, 3);
        }
    }

    #[test]
    fn rejects_wrong_id_and_unsolicited_requests_and_redacts_errors() {
        assert_eq!(
            response(br#"{"id":1,"result":{}}"#, 2),
            Err(Fault::Protocol)
        );
        assert_eq!(
            response(br#"{"id":3,"method":"login"}"#, 3),
            Err(Fault::Protocol)
        );
        assert_eq!(
            response(br#"{"method":"account/updated"}"#, 3),
            Err(Fault::AccountChanged)
        );
        assert_eq!(
            response(br#"{"method":"account/rateLimits/updated"}"#, 3),
            Err(Fault::QuotaChanged)
        );
        assert_eq!(
            response(
                br#"{"id":3,"error":{"code":-32000,"message":"401 private"}}"#,
                3
            ),
            Err(Fault::LoggedOut)
        );
        assert_eq!(
            response(
                br#"{"id":3,"error":{"code":-32000,"message":"private"}}"#,
                3
            ),
            Err(Fault::Offline)
        );
    }

    #[test]
    fn quota_update_withdraws_a_racing_snapshot_without_inline_retries() {
        for during in [3, 4] {
            let mut requests = Vec::new();
            let result = exchange(|req| {
                let id = req["id"].as_u64().unwrap_or_default();
                requests.push(id);
                if id == during {
                    let changed = json!({"method":"account/rateLimits/updated",
                        "params":{"rateLimits":{"limitId":"codex","spendControlReached":true}}});
                    response(changed.to_string().as_bytes(), id)?;
                }
                Ok(match id {
                    2 | 4 => fake_account(Some("fixture@example.invalid")),
                    3 => json!({"accountId":"demo","rateLimits":{"limitId":"codex",
                        "primary":{"usedPercent":20,"windowDurationMins":300,"resetsAt":1800000500}}}),
                    _ => json!({}),
                })
            });
            assert_eq!(result, Err(Fault::QuotaChanged));
            assert_eq!(requests, [1_u64, 0, 2, 3, 4][..=during as usize]);
        }
        let update = br#"{"method":"account/rateLimits/updated"}"#;
        assert_eq!(response(update, 2), Ok(None));
        let other = br#"{"method":"account/rateLimits/updated","params":{"rateLimits":{"limitId":"other"}}}"#;
        assert_eq!(response(other, 4), Ok(None));
        let mut pending = other.to_vec();
        pending.push(b'\n');
        assert_eq!(check_final_tail(&pending), Ok(()));
        pending.extend_from_slice(update);
        pending.push(b'\n');
        assert_eq!(check_final_tail(&pending), Err(Fault::QuotaChanged));
    }

    #[test]
    fn sparse_and_conflicting_views_survive_sanitization() {
        let bucket = json!({"limitId":"codex",
            "primary":{"usedPercent":46,"windowDurationMins":10080,"resetsAt":1800080000},
            "secondary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":null}});
        let mut reply = json!({"accountId":"fixture","rateLimits":bucket,
            "rateLimitsByLimitId":{"codex":bucket}});
        reply["rateLimits"]["spendControlReached"] = true.into();
        let sanitized = exchange(|req| {
            Ok(match req["id"].as_u64() {
                Some(2 | 4) => fake_account(Some("fixture@example.invalid")),
                Some(3) => reply.clone(),
                _ => json!({}),
            })
        })
        .unwrap();
        let live = crate::quota::parse(&sanitized, 1_800_000_000_000).unwrap();
        assert!(live.restricted && live.partial);
        assert_eq!(live.limits.len(), 1);
        assert_eq!(live.limits[0].minutes, 10080);
        assert_eq!(live.limits[0].used, 46.);
    }

    #[test]
    fn budget_checked_before_starting_any_process() {
        let p = Path::new("relative");
        assert_eq!(
            query(p, p, &AtomicBool::new(true), Duration::ZERO),
            Err(Fault::Cancelled)
        );
        assert_eq!(
            query(p, p, &AtomicBool::new(false), Duration::ZERO),
            Err(Fault::Timeout)
        );
        assert_eq!(
            query(p, p, &AtomicBool::new(false), Duration::from_secs(1)),
            Err(Fault::Missing)
        );
    }

    // A self-hosted test binary replaces the app-server. No real Codex command, home, or network.
    #[test]
    fn synthetic_pipe_child() {
        if !std::env::args().any(|arg| arg == "synthetic_pipe_child") {
            return;
        }
        let mode = std::env::var("CODEX_HOME").unwrap();
        println!("READY");
        match mode.as_str() {
            r"C:\fixture\overflow" => print!("{}", "x".repeat(MAX_LINE + 1)),
            r"C:\fixture\stall" => print!("{{"),
            r"C:\fixture\tree" => {
                use std::{
                    os::windows::process::CommandExt,
                    process::{Command, Stdio},
                };
                let mut descendant = Command::new(std::env::current_exe().unwrap())
                    .args(["--nocapture", "synthetic_pipe_child"])
                    .env("CODEX_HOME", r"C:\fixture\stall")
                    .creation_flags(CREATE_NO_WINDOW.0)
                    .stdin(Stdio::null())
                    .stdout(Stdio::null())
                    .stderr(Stdio::null())
                    .spawn()
                    .unwrap();
                println!("{}", descendant.id());
                descendant.wait().unwrap();
            }
            r"C:\fixture\exchange" => {
                for (i, method) in [
                    "initialize",
                    "initialized",
                    "account/read",
                    "account/rateLimits/read",
                    "account/read",
                ]
                .into_iter()
                .enumerate()
                {
                    let mut line = String::new();
                    std::io::stdin().read_line(&mut line).unwrap();
                    let req: Value = serde_json::from_str(&line).unwrap();
                    assert_eq!(req["method"], method);
                    if method == "initialized" {
                        assert!(req.get("id").is_none());
                        continue;
                    }
                    let reply = match method {
                        "initialize" => json!({}),
                        "account/read" => {
                            assert_eq!(req["params"], json!({"refreshToken":false}));
                            fake_account(Some("fixture@example.invalid"))
                        }
                        _ => {
                            assert!(req.get("params").is_none());
                            json!({"accountId":"fixture", "rateLimits":{"primary":{"usedPercent":22}}})
                        }
                    };
                    let id = if i == 0 { 1 } else { i };
                    assert_eq!(req["id"], id);
                    println!("{}", json!({"method":"test/notification"}));
                    println!("{}", json!({"id":id, "result":reply}));
                }
            }
            _ => return,
        }
        std::io::stdout().flush().unwrap();
        std::thread::sleep(Duration::from_secs(10));
    }

    fn fixture(home: &str) -> Client {
        let exe = std::env::current_exe().unwrap();
        let mut client =
            Client::open(&exe, Path::new(home), "--nocapture synthetic_pipe_child").unwrap();
        let budget = Budget {
            start: Instant::now(),
            timeout: Duration::from_secs(5),
            cancel: &AtomicBool::new(false),
        };
        // Skip libtest's own banner.
        while !String::from_utf8_lossy(&client.next_line(&budget).unwrap())
            .trim_end()
            .ends_with("READY")
        {}
        client
    }

    fn verify_cleanup(client: Client) {
        let process = client.process;
        let mut in_job = windows::core::BOOL::default();
        unsafe { IsProcessInJob(*process, Some(*client._job), &mut in_job).unwrap() };
        assert!(in_job.as_bool());
        drop(client._job);
        assert_eq!(
            unsafe { WaitForSingleObject(*process, 2000) },
            WAIT_OBJECT_0
        );
    }

    #[test]
    fn full_synthetic_exchange_and_process_cleanup() {
        let mut client = fixture(r"C:\fixture\exchange");
        let budget = Budget {
            start: Instant::now(),
            timeout: Duration::from_secs(3),
            cancel: &AtomicBool::new(false),
        };
        let value = exchange(|req| client.call(req, &budget)).unwrap();
        assert_eq!(value["accountHash"], key("fixture"));
        assert_eq!(value["rateLimits"]["primary"]["usedPercent"], 22);
        verify_cleanup(client);
    }

    #[test]
    fn partial_line_cannot_block_timeout_or_cancellation() {
        let mut client = fixture(r"C:\fixture\stall");
        let cancel = AtomicBool::new(false);
        let mut budget = Budget {
            start: Instant::now(),
            timeout: Duration::from_millis(45),
            cancel: &cancel,
        };
        assert_eq!(client.next_line(&budget), Err(Fault::Timeout));
        budget.timeout = Duration::from_secs(3);
        std::thread::scope(|s| {
            s.spawn(|| {
                std::thread::sleep(Duration::from_millis(20));
                cancel.store(true, Ordering::Release);
            });
            assert_eq!(client.next_line(&budget), Err(Fault::Cancelled));
        });
        verify_cleanup(client);
    }

    #[test]
    fn oversized_unterminated_line_fails_closed() {
        let mut client = fixture(r"C:\fixture\overflow");
        let budget = Budget {
            start: Instant::now(),
            timeout: Duration::from_secs(3),
            cancel: &AtomicBool::new(false),
        };
        assert!(matches!(client.next_line(&budget), Err(Fault::Protocol)));
        verify_cleanup(client);
    }

    #[test]
    fn closing_the_job_also_stops_descendants() {
        let mut client = fixture(r"C:\fixture\tree");
        let budget = Budget {
            start: Instant::now(),
            timeout: Duration::from_secs(3),
            cancel: &AtomicBool::new(false),
        };
        let pid = String::from_utf8(client.next_line(&budget).unwrap()).unwrap();
        let descendant = unsafe {
            Owned::new(
                OpenProcess(PROCESS_SYNCHRONIZE, false, pid.trim().parse().unwrap()).unwrap(),
            )
        };
        assert_ne!(
            unsafe { WaitForSingleObject(*descendant, 0) },
            WAIT_OBJECT_0
        );
        verify_cleanup(client);
        assert_eq!(
            unsafe { WaitForSingleObject(*descendant, 2000) },
            WAIT_OBJECT_0
        );
    }
}

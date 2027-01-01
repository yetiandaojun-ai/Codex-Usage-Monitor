use anyhow::{Context, Result, bail, ensure};
use chrono::{DateTime, FixedOffset};
use codex_meter::{Engine, Snapshot, report::Totals};
use std::{
    env,
    io::{self, IsTerminal, Write},
    path::PathBuf,
    time::Instant,
};

fn date(ms: i64) -> String {
    DateTime::from_timestamp_millis(ms)
        .map(|d| {
            d.with_timezone(&FixedOffset::east_opt(28800).unwrap())
                .format("%Y-%m-%d %H:%M:%S")
                .to_string()
        })
        .unwrap_or_else(|| "—".into())
}
fn usd(n: i64) -> String {
    let units = (i128::from(n) + 5_000_000) / 10_000_000;
    format!("\x24{}.{:02}", units / 100, units % 100)
}
fn amounts(t: &Totals) {
    let hit = if t.input > 0 {
        format!("{:.2}%", 100. * t.cache as f64 / t.input as f64)
    } else {
        "—".into()
    };
    println!(
        "  已确认 {:>13} 笔    总 Token {:>16}    净量 {:>14}",
        t.calls, t.tokens, t.net
    );
    println!(
        "  输入   {:>13}      缓存读取  {:>16}    命中 {:>14}",
        t.input, t.cache, hit
    );
    println!("  非缓存 {:>13}      其中写入  {:>16}", t.uncached, t.write);
    println!(
        "  输出   {:>13}      其中推理  {:>16}",
        t.output, t.reasoning
    );
    println!(
        "  API 参考等值（已计价部分） {}    缺价 {} 笔",
        usd(t.nano_usd),
        t.unpriced
    );
}
fn show(s: &Snapshot, cached: bool) {
    let c = &s.coverage;
    let t = &s.totals;
    println!("\n  Codex 用量助手 4.0   /   本机全部账号 · 全部可读取历史");
    println!(
        "  {}   {}（北京时间）   版本 {}",
        if cached {
            "保存的快照"
        } else {
            "本机采集开始于"
        },
        date(s.started_ms),
        s.revision
    );
    println!("  ───────────────────────────────────────────────────────────────────");
    amounts(t);
    println!("\n  最近日志中的额度读数 · 未在线核验账号");
    if s.ambiguous_meter {
        println!("  最新时刻存在多份不同的读数，已暂停显示余额。");
    } else if s.last_observed.is_empty() {
        println!("  暂无可用读数");
    }
    for w in &s.last_observed {
        let label = match w.minutes {
            10080 => "周额度".to_string(),
            300 => "5 小时".into(),
            n => format!("{n} 分钟"),
        };
        let now = chrono::Utc::now().timestamp();
        let status = if w.reset <= now {
            "已过期"
        } else if w.ts > now * 1000 + 1000 || s.clock_regressed {
            "时间异常"
        } else {
            "历史记录"
        };
        println!(
            "  {} {}   当时剩余 {:.2}%   {} 读数   {} 重置   {}",
            w.plan,
            label,
            100. - w.used,
            date(w.ts),
            date(w.reset * 1000),
            status
        );
    }
    println!(
        "\n  文件 {} 份（压缩 {}）  去重 {} 份副本  计数冲突 {} 笔  归属冲突 {} 笔",
        c.files, c.compressed, t.mirrors, t.disputed, t.owner_conflict
    );
    println!(
        "  无明确账号 {} 笔   无周期 {} 笔   未完成行 {} 份   仅快照文件 {} 份",
        t.unassigned, t.no_period, c.partial_files, c.meter_only_files
    );
    println!(
        "  缺编号 {}   无效 {}   超长待核 {}   额度格式异常 {}   时间分歧 {}",
        c.missing_id, c.invalid, c.oversized, c.bad_meter, t.time_conflict
    );
    if c.requests == 0 && (c.meters + c.invalid + c.missing_id + c.oversized) > 0 {
        println!("  缺少可确认的请求，以上零值不代表没有使用。");
    }
    if t.disputed > 0 || c.invalid + c.oversized + c.missing_id > 0 {
        println!("  存在待核数据，上方仅为可确认部分。");
    }
    if s.clock_regressed {
        println!("  检测到时钟回拨，时间相关结果需复核。");
    }
    println!(
        "  {} 文件变化   {} 文件撤回   本次处理 {} 笔编号",
        s.changed_files, s.removed_files, s.refreshed_ids
    );
}
fn main() {
    let terminal = env::args_os().len() == 1 && io::stdin().is_terminal();
    let result = run(terminal);
    if let Err(e) = &result {
        eprintln!("操作未完成  {e:#}");
    }
    if terminal {
        print!("\n  按回车退出 ");
        let _ = io::stdout().flush();
        let _ = io::stdin().read_line(&mut String::new());
    }
    if result.is_err() {
        std::process::exit(1);
    }
}
fn run(terminal: bool) -> Result<()> {
    let mut args = env::args_os().skip(1);
    let (mut cmd, mut home, mut db, mut out, mut json) = (None, None, None, None, false);
    while let Some(a) = args.next() {
        let mut path = || args.next().map(PathBuf::from).context("缺少路径参数");
        match a.to_str().context("无效命令")? {
            "--home" => home = Some(path()?),
            "--db" => db = Some(path()?),
            "--out" => out = Some(path()?),
            "--json" => json = true,
            "-h" | "--help" | "help" => {
                println!(
                    "codex-meter [scan | deep | cached | check | daily | monthly | periods | accounts | watch | backup --out 新文件] [--home Codex目录] [--db 独立数据库] [--json]\n默认只读采集本机 Codex 用量。deep 完整重读，cached/daily/monthly/periods/accounts 只看已提交快照，watch 每 3 秒核对，Ctrl+C 退出。"
                );
                return Ok(());
            }
            v if cmd.is_none() => cmd = Some(v.to_string()),
            _ => bail!("参数错误，可使用 --help"),
        }
    }
    let command = cmd.as_deref().unwrap_or("scan");
    ensure!(
        matches!(
            command,
            "scan"
                | "deep"
                | "cached"
                | "check"
                | "daily"
                | "monthly"
                | "periods"
                | "accounts"
                | "watch"
                | "backup"
        ),
        "未知命令，可使用 --help"
    );
    let home = home
        .or_else(|| {
            env::var_os("CODEX_HOME")
                .filter(|v| !v.is_empty())
                .map(PathBuf::from)
        })
        .or_else(|| env::var_os("USERPROFILE").map(|v| PathBuf::from(v).join(".codex")))
        .context("请指定 --home")?;
    let database = match db {
        Some(path) => path,
        None => env::current_exe()?
            .parent()
            .context("不可用的程序目录")?
            .join("data")
            .join(Engine::profile_id(&home)?)
            .join("usage.sqlite"),
    };
    if !matches!(command, "scan" | "deep" | "watch") {
        ensure!(database.is_file(), "没有索引，请先运行 scan");
    }
    let mut engine = Engine::open(&home, &database)?;
    if matches!(command, "daily" | "monthly" | "accounts" | "periods") {
        if matches!(command, "daily" | "monthly") {
            let days = if command == "monthly" {
                engine.months()?
            } else {
                engine.days()?
            };
            if json {
                if command == "monthly" {
                    let months = days
                        .into_iter()
                        .map(|d| serde_json::json!({"month":d.day,"totals":d.totals}))
                        .collect::<Vec<_>>();
                    println!(
                        "{}",
                        serde_json::json!({"months":months,"timezone":"+08:00"})
                    );
                } else {
                    println!("{}", serde_json::json!({"days":days,"timezone":"+08:00"}));
                }
            } else {
                for d in days {
                    println!(
                        "{}   {} 笔   {} Token   已计价 {}   待计价 {} 笔",
                        d.day,
                        d.totals.calls,
                        d.totals.tokens,
                        usd(d.totals.nano_usd),
                        d.totals.unpriced
                    );
                }
            }
        } else {
            let groups = if command == "accounts" {
                engine.accounts()?
            } else {
                engine.periods()?
            };
            if json {
                println!("{}", serde_json::json!({"groups":groups}));
            } else if groups.is_empty() {
                println!("没有足够的归属证据，请查看本机合计。");
            } else {
                for g in groups {
                    if command == "periods" {
                        let parts = g.key.split('|').collect::<Vec<_>>();
                        let who = if parts[3].is_empty() {
                            "本机未归属"
                        } else {
                            parts[3].get(..8).unwrap_or("未核验")
                        };
                        let plan = if parts[0].is_empty() {
                            "套餐未知"
                        } else {
                            parts[0]
                        };
                        let label = match parts[1] {
                            "10080" => "周额度".into(),
                            "300" => "5 小时".into(),
                            v => format!("{v} 分钟"),
                        };
                        println!(
                            "\n  {who} · {plan} · {label} · {} 重置 · {} 个原始窗口",
                            date(parts[2].parse::<i64>()? * 1000),
                            g.raw_windows
                        );
                    } else {
                        println!("\n  账号摘要 {}", g.key);
                    }
                    amounts(&g.totals);
                }
            }
        }
        return Ok(());
    }
    if command == "backup" {
        engine.backup(&out.context("请用 --out 指定新备份文件")?)?;
        println!(
            "{}",
            if json {
                r#"{"verified":true}"#
            } else {
                "独立备份已完成并通过核验"
            }
        );
        return Ok(());
    }
    let mut previous = None;
    if terminal {
        if let Some(s) = engine.cached()? {
            println!(
                "  上次快照   {}   {} Token   正在核对文件变化…",
                date(s.started_ms),
                s.totals.tokens
            );
        } else {
            println!("  首次建立本机索引，完成前不显示部分统计。中断后可再次打开继续。");
        }
    }
    let mut retry = 0u32;
    loop {
        let start = Instant::now();
        let s = match command {
            "cached" => engine.cached()?.context("尚未完成首次建档")?,
            "check" => engine.check()?,
            "watch" => match engine.refresh_auto_cancellable(|_, _| true) {
                Ok(s) => {
                    if retry > 0 {
                        previous = None;
                    }
                    retry = 0;
                    s
                }
                Err(e) => {
                    if retry == 0 {
                        eprintln!("本轮未更新，保留已提交快照，稍后自动重试。{e:#}");
                    }
                    retry = (retry + 1).min(4);
                    std::thread::sleep(std::time::Duration::from_secs(1 << retry));
                    continue;
                }
            },
            _ => engine.refresh_progress(command == "deep", |i, n| {
                if !json && (i % 25 == 0 || i == 1 || i == n) {
                    eprint!("\r  核对文件 {i} / {n}        ");
                    let _ = io::stderr().flush();
                }
            })?,
        };
        let elapsed = start.elapsed();
        if previous.is_none()
            || s.changed_files + s.removed_files > 0
            || previous != Some(s.clock_regressed)
        {
            if json {
                println!("{}", serde_json::to_string(&s)?);
            } else {
                show(&s, matches!(command, "cached" | "check"));
                if command == "check" {
                    println!("  数据库、汇总、时段和周期对账通过");
                }
                println!("  引擎耗时 {:.1} ms", elapsed.as_secs_f64() * 1000.);
            }
        }
        previous = Some(s.clock_regressed);
        if command != "watch" {
            break;
        }
        std::thread::sleep(std::time::Duration::from_secs(3));
    }
    Ok(())
}

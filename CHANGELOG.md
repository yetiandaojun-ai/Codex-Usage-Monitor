# Changelog / 更新日志

## [4.0 Beta 2.1](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1) · Windows x64 · Pre-release

- **会话用量**　按会话查看请求、Token、缓存、API 等值及估算的额度占比。可合并子代理，也可逐个核对每轮覆盖情况。
- **用量与预测**　Rust 原生界面与 SQLite 增量索引。先发布已确认的本机结果，再计算预测。周窗与五小时窗分别处理。
- **纠错与交互**　处理重复副本、缺失细分、并发写入和额度冲突。悬浮窗优先提示已耗尽窗口，支持键盘导航和读屏接口。
- **安装**　使用单独目录。首次运行默认仅本机，在线查询可选。详情见 [4.0 使用说明](v4/README.md)。

This preview introduces the native Rust client, per-session quota estimates with subagent grouping, independent forecasts and a separate local index. Extract it into its own directory. The stable release remains [3.4.0](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0).

## [3.4.0](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0) · Windows x64

**升级前**　从托盘退出旧版，备份整个 `%LOCALAPPDATA%\CodexUsageMonitor` 和自定义 `rates.json`。相同 `CODEX_HOME` 下沿用 3.3.0 或 3.3.1 的档案。从 3.2.1 直接升级时，首次设置时仅在旧记录全部属于该目录的情况下勾选导入。新版保存并行额度窗口和月报来源信息，旧版回写可能丢失这些字段。避免交替运行，回退时请[还原升级前的完整备份](docs/installation.md)。

- **账号和请求**　逐笔核对原始读数与合并后的周期，拦截可能同时属于两个账号的请求。缺少套餐名但归属唯一的请求仍可导出。账本保存成功后才使用新编号，避免换号后误接旧轨迹。
- **日志和费用**　同一响应的多个副本计数不一致时，两组用量均不计入已核实合计。超长日志按必要字段解析，无法识别的额度边界会停止跨批匹配。项目名损坏时保留有效请求。速度档无效时保留 Token，暂停该笔计价，避免沿用旧 Fast 费率。
- **月度报告**　核对日志目录和额度轨迹的覆盖情况，来源缺失时保留上次可核实的数据。计价告警不再阻止整份月报更新。无套餐读数先核对整个周期，再按日、月汇总，避免仅因跨过零点就改变归属。
- **额度和预测**　同组短窗口与周窗口一起更新。换号、重启或离线后，已核实且仍有效的短窗口限制继续生效。窗口到期等待更新时，主窗、悬浮窗和多账号汇总暂停相应估算。
- **任务和导出**　按已保存的任务周期统一两处导出。例行复核期间保留比较选择，确认后恢复差额。已核实的边界请求不会因周期起点小幅漂移而从详情和 CSV 消失。导出前和保存时核对报告所用的数据版本。
- **同步和设置**　切到历史模式或更换程序路径时取消旧连接的查询，退出时限时清理通道。系统时钟回拨后重新核对登录、日志和额度。空设置对象、缺失的关键字段和非有限坐标进入恢复流程，保护有效备份。
- **桌面操作**　首次连接后按实际模式更新侧栏和同步入口。操作反馈与持续异常分别显示。历史模式提供极简和账号快照，停用实时指标并保留联网偏好。
- **构建和打包**　隔离父目录的构建设置。在线审计无法获取公告时停止构建。按版本核验并交付三个 ZIP 与一份校验清单，不覆盖已有版本目录。

**Before upgrading**　Exit the old version from the tray, back up the entire `%LOCALAPPDATA%\CodexUsageMonitor` folder and save any custom `rates.json`. For the same `CODEX_HOME`, 3.4.0 reuses a 3.3.0 or 3.3.1 profile. Import from 3.2.1 at first setup only if all the records belong there. Older builds can discard the new concurrent limits and monthly source information. Avoid alternating versions and [restore the full pre-upgrade backup](docs/installation.md) before rolling back.

- **Accounts**　Check each request against both its original and grouped periods. Block ambiguous ownership and allow a unique match even without a plan label. Use new account numbers only after the ledger is saved to prevent an account from inheriting another account’s history.
- **Logs and costs**　Exclude both disputed counts when copies of one response disagree. Extract relevant fields from long events, stop matching at unreadable quota boundaries and retain valid usage despite a damaged project name. An invalid speed tier clears a previous Fast rate and keeps the tokens unpriced.
- **Monthly reports**　Keep verified data when a contributing log folder or quota history is unavailable. Pricing warnings alone no longer block the report. Resolve unlabeled readings across the available cycle before grouping by day or month.
- **Quota**　Update matching short and weekly readings together. Keep valid short limits across account switches, restarts and outages. Pause affected forecasts in the dashboard, floating window and totals while waiting for a new reading at reset.
- **Tasks and exports**　Both export paths use the stopped task’s saved period. Keep comparison selections during routine checks and restore differences once verified. Preserve boundary requests in details and CSVs when cycle starts drift slightly. Recheck the report’s data version at export and save time.
- **Sync and recovery**　Cancel old CLI queries when switching to history mode or changing executable paths. Limit cleanup time at exit. Recheck sign-in, logs and quota after a clock rollback. Protect valid settings backups after empty objects, missing fields or non-finite coordinates.
- **Desktop**　Refresh sidebar and sync controls after first setup. Show action feedback alongside persistent errors. History mode offers compact and snapshot views, pauses live controls and keeps sync preferences.
- **Packaging**　Isolate parent build inputs, fail the online audit when advisories cannot be retrieved and deliver all three archives with their checksums in a dedicated version directory. Existing versions stay intact.

[3.4.0 回归清单与人工复核 · Regression checklist and manual checks](tests/README.md)

## 3.3.1 · 本地候选版 / Local release candidate

**尚未上传或发布。** 先从托盘退出旧版并备份。3.3.0 与 3.3.1 在同一 `CODEX_HOME` 下共用档案，无需重新导入。从 3.2.1 直接升级时，首次启用目录前请核对[旧档案的来源](docs/installation.md)，再决定是否勾选导入。

1. **历史周期与导出**　从「每日用量」进入某天的会话，返回或转到「费用分析」时恢复原先选择的周期和时间范围，避免导出悄悄切回当前周期。
2. **多账号余量**　同步失败时，多账号悬浮窗仍考虑上次确认且未过期的短窗口限制。每个账号只计一次，缺少对应窗口样本时不计入估算。
3. **账号身份**　分别提示登录待确认、身份信息暂不可用和实际的周期归属冲突。身份待核实时，旧账号读数仅作快照。
4. **仅查看本机历史**　状态栏优先提示读取失败或记录异常。刷新操作明确为重新扫描本机记录。需要查询额度时可打开连接设置。
5. **双窗口显示**　概览、提醒、账号详情和悬浮窗区分短窗口与周窗口。按窗口查看剩余比例、预测和重置时间，便于判断哪项限制仍在生效。
6. **到期刷新**　同步模式下，任一额度窗口到期都会更新显示并请求新读数，无需等到下次定时同步。手动刷新期间重复按 F5 不会重复启动同一操作。
7. **图表快捷键**　「额度变化」图有选点时，第一次按 Esc 取消选择并留在本页，再按 Esc 返回。
8. **首次设置**　欢迎页分区显示演示、本机数据与 Codex CLI。切换语言会保留同一目录下的导入选择，启用本机数据前可核对导入状态。

**This candidate has not been uploaded or published.** Exit the old version from the tray and back up your data. Version 3.3.1 reuses the 3.3.0 profile for the same `CODEX_HOME`. When upgrading directly from 3.2.1, [review the import choice](docs/installation.md) before enabling the folder for the first time.

1. Restore the selected cycle and time filter when leaving a session opened from Daily usage. Moving to Costs keeps exports scoped to that selection.
2. Keep valid short-window limits in the floating account view after a failed sync. Count each account once and omit estimates that lack samples for the relevant window.
3. Distinguish pending sign-in, unavailable identity information and conflicting cycle ownership. Treat previous readings as snapshots while identity is uncertain.
4. Prioritize read errors in history mode. Refresh rescans local activity. Open Connection settings to enable quota checks.
5. Label short and weekly limits in the overview, alerts, account details and floating window. Check the window for each balance, forecast and reset.
6. In sync mode, redraw and request fresh readings when either window expires. Repeated F5 presses during a manual refresh share the same operation.
7. On the quota chart, press Esc to clear the selected point and press it again to go back.
8. Group demo, local data and CLI options on the welcome screen. Switching languages preserves the import choice for the same folder. Review it before enabling local data.

## 3.3.0 · 本地候选版 / Local release candidate

**升级前**　请从托盘退出旧版并备份助手数据。各 `CODEX_HOME` 目录分别授权，首次启用时只导入已确认全部属于该目录的旧档案。原件保留。仅查看历史无需运行 Codex。要同步额度，需确认程序完整路径。详见[升级和恢复](docs/installation.md)。

- **账号和请求**　按响应去重后匹配原始周期。无效快照阻断后续回填。身份未确认时保留旧账号读数。冲突记录暂停分账号计量与导出，任务 CSV 保存前再次核对范围。
- **本机数据**　设置读取失败时阻止覆盖。旧任务、额度轨迹和提醒按账号账本代际隔离。月报固定归档时区，独立记录每月每周期末次观测。扫描完整时可撤回错误汇总，覆盖不全时保留旧值并提示。
- **统计和提醒**　识别字段重排后的日志，无效速度档标为未定价。F5 深度复查普通和压缩日志。任务支持超过十分钟的迟到修正。短窗口与周额度分别提示，切回账号后重新取样，估算时同时核对请求时间和额度观测时间。
- **桌面和验证**　改进全屏避让和极简悬浮窗刷新。图表向读屏工具提供选中点的值。加入协议回放与边界回归。固定 SDK，从同一标签生成三个 ZIP 及校验文件。

**Before upgrading**　Back up the monitor’s data. Approve each data folder separately. Import an old profile only if all its records belong there. Originals are kept. Local history works without the CLI. Quota sync requires approval of the executable path.

- Deduplicate before grouping periods, stop matches across invalid readings and preserve confirmed account cards during identity failures. Block ambiguous attribution and recheck task exports before saving.
- Protect unreadable settings and separate account history by ledger generation. Keep a fixed archive time zone. Record monthly closing readings independently of requests. Correct covered dates and flag partial scans.
- Read reordered log fields, mark invalid speed tiers as unpriced and replay plain and compressed logs on F5. Recheck late task usage beyond ten minutes. Separate quota windows and align request and reading times after account switches.
- Refine full-screen handling and compact view refreshes. Expose selected chart values to accessibility tools. Add protocol replay and regression checks. Build the source, portable and lite ZIPs from one tagged commit with a pinned SDK and a shared checksum manifest.

## 3.2.1 · Accounting and window fixes

- Keep usage groups and filters stable during live resizing. Restore the previous window size after maximizing or switching to the floating window. Fix the last floating page, empty accounts and edge docking.
- Prevent a sign-in change from broadening a filtered export. Keep ambiguous cycles out of per-account details. Deduplicate matching responses, index same-named log files separately and defer future timestamps.
- Reconcile daily totals and archived month-end readings across time zones and early resets. Compare quota use within a consistent segment. Estimates now age from the last observation. Missing prices no longer look like zero cost.
- Keep the first 16 columns of request CSVs, then append cache writes and the USD/CNY conversion rate. Decimal amounts preserve their stored precision. Review the two added columns if importing by fixed column count.
- Improve Chinese and English copy, column spacing, large text, narrow windows and time-axis labels. Add synthetic tests for data boundaries, native window transitions and layout.

**更新提示**　首次打开时会按新的索引规则重新识别日志，可能比平时稍慢。未更改费率。逐笔 CSV 末尾新增缓存写入量和折算汇率，缓存写入已包含在非缓存输入中，推理已包含在输出中。账号切换后，从旧账号的会话详情回到新账号概览，避免使用原来的筛选条件导出其他账号的数据。

## 3.2.0 · Local release candidate

- Switch between English and Simplified Chinese without restarting. Choose the language at first launch or in settings.
- Separate Appearance, General, Data & rates and Alerts. Adjust font, text size and interface zoom independently.
- Choose a theme style and accent color. Follow Windows or choose light or dark. Request Mica or Acrylic on compatible Windows 11 systems.
- Add optional startup for the current Windows user and optional daily USD/CNY conversion using ECB reference rates. Both default to off. The demo uses simulated rates and leaves startup settings unchanged.

**升级提示**　3.1 开源版用户可以沿用原有设置和手动汇率。需要时，可在「常规」开启登录启动，或在「数据与汇率」切换到联网来源。

## 3.1.0 · Local release candidate

First version prepared for public source distribution. This entry describes local builds. It does not imply a published GitHub release.

- Separate live, demonstration and automated preview data sources. Offline tests and previews use generated data and fail with a nonzero process exit code.
- Add a first-run choice, connection settings, native CLI discovery, missing-login and empty-workspace guidance.
- Keep the public build's settings, quota snapshots and cache separate from earlier private builds. Existing Codex session logs remain in place.
- Add a dependency lockfile, NuGet auditing, Windows checks, package scripts, runtime notices, documentation and synthetic screenshots.
- Retain the 3.0 dashboard, multi-account snapshots, quota forecasts, reset tracking, monthly summaries, task comparison and three floating views.

**升级提示**　3.1 首次启动时选择数据来源。个人版 3.0 可继续运行。开源版不复制原有账号备注、任务名称、设置或月度汇总。连接后会从可用会话记录重新建立本机索引。

## 3.0 · Earlier local build

Introduced quota history and forecasts, account summaries, comparisons by project and model, anomaly monitoring, task archives and a customizable floating window. Earlier binaries, backups and user-generated outputs are excluded from this source tree.

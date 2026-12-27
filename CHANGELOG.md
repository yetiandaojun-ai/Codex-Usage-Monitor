# Changelog / 更新日志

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

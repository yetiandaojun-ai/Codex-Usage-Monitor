# Changelog / 更新日志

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

# Offline checks

Run `pwsh -NoProfile -File ./scripts/test.ps1 -IncludePreview` from the repository root on Windows x64. This builds the app and uses fresh output folders. Add `-Offline` to restore from cached dependencies without a NuGet advisory check. A desktop session is needed to render WPF.

- [OfflineSuite](OfflineSuite.cs) checks accounting, attribution, delayed requests, partial writes, compressed mirrors, archive calendars and forecasts. Compare response IDs across cold, incremental and deep scans in addition to checking totals.
- [ProtocolTests](ProtocolTests.cs) replay account and quota messages through an in-memory channel. They cover interleaved notifications, old and current formats, identity changes, expired windows, blocked reads and writes, timeout and cancellation.
- [Preview](Preview.cs) checks user flows such as switching periods and comparing tasks. It also verifies native window behavior on its own off-screen test window. It uses [generated data](../src/SampleWorkspace.cs).
- The PowerShell test runner verifies both the success path and an intentionally blocked screenshot target, which must return exit code 1.
- The offline entry points never enable the local profile. Do not add any dependency on an installed Codex client or the current user's account.
- [Release input checks](../scripts/test-release-inputs.ps1) cover parent build settings, excluded backups and unexpected compiler inputs. [Release asset checks](../scripts/test-release-assets.ps1) exercise version directories and checksum manifests with synthetic archives.

## 3.4.0 regression checklist / 回归清单

These are expected outcomes for the 27 findings against 3.3.1. Record which checks actually ran, the build and any cases left open. Use generated logs, temporary profiles, a simulated clock, fake CLI channels and local exchange-rate fixtures. Compare request IDs, token counts and amounts even when two views have the same number of rows.

下表列出 3.3.1 评审中 27 项问题的预期结果。请单独记录实测版本、执行情况和未测项。仅用合成日志、临时档案、模拟时钟、假 CLI 和本地汇率样本。逐笔比对请求 ID、Token 和金额，不以行数相同代替核对。

| ID | 合成场景 | Expected result |
| --- | --- | --- |
| R01 | 两账号重置时间相差 40 秒，在中点加入请求。反序、改变笔数、重启再撤掉歧义 | Neither account nor either task export may include the disputed ID. Removing the ambiguous reading restores valid ownership. |
| R02 | 占用账号账本使 A 保存失败，解除后重启并登录 B | No dependent writes for A. B shows only its own 80% reading and no extra cycle change. |
| R03 | 在初始化、首次读身份、查询额度和再次核对身份时分别切历史模式或更换程序 | The old channel stops issuing requests, closes and cannot publish late results. |
| R04 | 5 小时剩 0%、周剩 42%，依次断网、换号、重启 | The saved account contributes zero available until its short limit resets or a newer verified reading changes it. |
| R05 | 停止任务后让实时周期漂移，分别从主窗和历史导出 | Both paths use the saved period and identical verified IDs, tokens and amounts. Pause on uncertainty. |
| R06 | 模拟缺目录、独占锁、零字节压缩文件、合法空压缩帧，再恢复来源 | Preserve affected totals or readings and warn on incomplete coverage. Only verified withdrawals can reduce totals. A valid empty frame can represent a withdrawal. |
| R07 | 测试空对象、无关 JSON、缺关键字段、有效旧档、正常新建 | Invalid settings enter recovery without replacing the good backup. Support valid profiles and fresh setup. |
| R08 | 在不同套餐之间放超长额度事件、损坏事件及普通超长聊天行 | Extract valid limits. An unreadable quota event ends the pending batch. Ordinary long text leaves it intact. |
| R09 | 周期起点偏移 ±30 秒，叠加跨日、小时和自选时段筛选 | History, details and CSV include the same verified boundary requests within each filter. |
| R10 | 超期计价异常、当日未知价格和真实文件缺失分别复扫 | Pricing warnings allow monthly updates. Keep unpriced tokens and protect earlier totals on incomplete reads. |
| R11 | 先设 Fast，再将速度切回普通或设为无效。覆盖 512 KiB 前后、分块和缓存 | A valid new tier takes effect. An unreadable tier clears the old multiplier and leaves the request unpriced. |
| R12 | 同一响应两组计数，换名、换目录并增删压缩镜像 | One unresolved ID, no disputed tokens or charges in verified totals, regardless of file order or copy count. |
| R13 | 缺套餐读数可匹配两个套餐，移动其中一笔跨过零点 | Both arrangements retain the 10% and 20% readings. Omit the ambiguous one from the average. |
| R14 | 首行项目目录元数据损坏，比较首次读取、缓存重启和 F5 | Keep verified requests and readings even when the project label is missing. |
| R15 | 后台扫描在点击导出前或保存框打开后更新报告，另测未变化场景 | Reject stale reports at both checkpoints. The unchanged report remains exportable. |
| R16 | 缺套餐请求先唯一匹配，再加入第二个可能归属 | Allow the unique match and block ambiguous ownership in affected exports. |
| R17 | 同组本机读数将短窗降至 0%，周窗仍有余量 | Refresh both verified limits or request fresh data. Pause predictions, count the request once and emit one short-window alert. |
| R18 | 短窗到期，分别模拟成功、超时和迟到回复 | Until a valid refresh, the dashboard, floating window and total must agree that the estimate is pending. |
| R19 | 模拟系统时钟回拨一小时 | Recheck login, logs and quota promptly. Future readings cannot serve as current readings. |
| R20 | 假进程忽略输入结束，清理阶段取消并退出 | Cancellation still reaches cleanup. Exit within the timeout and verify no child remains. |
| R21 | 使用超限坐标、副屏负坐标与合法小数 | Recover safely from non-finite values. Retain the valid backup and accept finite negative and fractional values. |
| R22 | 在上级目录放入修改公司名的构建文件与响应文件 | Parent settings have no effect on the checked build. Verify the effective company and compiler inputs. |
| R23 | 用 33 和 65 项任务分批复核，再使一项确实失效 | Keep selected IDs across routine checks, hide differences until verified and exclude genuinely invalid tasks. |
| R24 | 新档案、旧档导入和切换语言后三种首次连接 | Without navigating away, open sync details and start a task once the account is ready. |
| R25 | 持续异常期间用键盘触发离线计量、取消导出和设置保存失败 | Keep the persistent status and expose each action result separately. Check with a screen reader. |
| R26 | 历史模式切换极简和账号快照，重开设置后再连接 | Display the active view, disable live metrics and restore the saved sync preference on reconnect. |
| R27 | 连续打包两版，模拟中断、已有同版目录和损坏清单 | Each completed version has exactly three matching ZIPs and its own manifest. Preserve existing targets and expose no partial version. |

**Upgrade checks / 升级检查**　Reopen synthetic 3.3.0 and 3.3.1 profiles at the same `CODEX_HOME` without importing. Test both explicit import and skip for a 3.2.1 fixture. Back up the whole temporary monitor folder first. Verify a rollback against a separate restored copy. 勿让旧版直接覆盖新增的并行窗口和月报来源记录。

## Earlier regressions / 旧版回归

Use synthetic data for these checks. Simulate failures and login changes in isolated fixtures. Keep real profiles, credentials and exports out of the test run.

| Scenario | Expected result |
| --- | --- |
| History → Daily usage → another cycle’s sessions → Costs | Restore the original cycle and time filter. Compare the actual request IDs in the export selection, even when counts match. Also try Back to day and check the selected date. |
| Five-hour limit empty, weekly 42% left, then sync fails | The floating view still counts zero available for that account. Check the snapshot indication and the total across accounts. |
| Sign-in changed, identity unavailable, two owners for one cycle | Test each state separately. Only the last case should claim multiple owners. Keep unverified account usage out of exports. |
| History mode with cached data and a failed or partial read | Show the read issue. F5 rescans locally and makes no quota query. Check the route to Connection settings. |
| Short and weekly windows with different reset times | Check the labels in Overview, Alerts, Accounts and the floating view. A depleted window takes precedence over a time-to-depletion estimate. |
| Short window expires before the scheduled poll | Remove the expired warning and request a fresh reading in sync mode. Check repeat F5 presses during a manual refresh. |
| Focus the quota chart and select a point with an arrow key | The first Esc clears the point. The next Esc navigates back. |
| Switch languages on the welcome screen with a simulated 3.2.1 profile | Preserve checked and unchecked choices for the same folder only. Also check that the 3.3.0 profile reopens without another import. |

复核时用合成数据模拟换号、读取失败、额度到期和旧档导入。导出范围要逐笔比对请求标识，即使两个周期的请求笔数相同也要检查。双窗口场景同时核对余额、重置时间、提醒和多账号合计。

## Manual checks / 人工复核

Use the demo to check Narrator with Left, Right, Home and End on both charts. Compare time, units and missing readings with what the chart shows. Check maximized and full-screen windows separately on a second display and with an auto-hidden taskbar. Automated layout checks cannot establish speech output or hardware behavior.

在演示模式用讲述人核对趋势图与额度图的选中点。检查副屏和自动隐藏任务栏下的普通最大化、全屏及退出全屏。合成测试还应覆盖切换数据目录、旧档导入、设置锁定、账本重建、保存中换号、跨月时区变化及超过十分钟的迟到请求。仅提交模拟样本。

For billing regressions, use an explicit synthetic timestamp and the embedded price fixture. Avoid editing the active rate card. See the [contribution guide](../CONTRIBUTING.md) for details.

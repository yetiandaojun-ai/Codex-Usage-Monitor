# Windows 安装与排错 · Installation

## 4.0 Beta 2.1

从[预发布页](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1)下载 `Codex-Usage-4.0-beta2.1-win-x64.zip` 和 `SHA256SUMS.txt`。在下载目录用 PowerShell 计算哈希，核对同名文件的 SHA-256。解压到可写新目录，运行 `codex-usage.exe`。运行需要 Microsoft Visual C++ x64 运行库。

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\Codex-Usage-4.0-beta2.1-win-x64.zip
Get-Content -LiteralPath .\SHA256SUMS.txt
```

- **启动与回退**　初次扫描由日志规模决定。需要回退时，从托盘退出 4.0，再打开保留的 3.x 程序。不要覆盖旧目录或共用数据库。
- **没有读数**　确认本机有 Codex 会话日志。在线查询需要受支持的官方客户端及有效登录。部分安装路径无法通过校验时，可以继续使用本机统计。
- **没有预测或会话百分比**　查看样本说明。额度只有单个读数、缺少可比区间或发生冲突时会留空。切勿为恢复预测删除历史日志。

Download the Windows ZIP and its matching `SHA256SUMS.txt` from the [pre-release](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1). Verify the hash above, extract to a new writable directory, then run `codex-usage.exe`. The beta requires the Microsoft Visual C++ x64 runtime. The first scan can take time. If an online check fails, confirm your official Codex installation and sign-in. Keep the 3.x folder and profile separate for rollback.

## 3.4.0 安装和排错 · Installation

从 [3.4.0 发布页](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0) 下载所需的 Windows 压缩包和 `SHA256SUMS`。

Download a Windows archive and `SHA256SUMS` from the [3.4.0 release](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0).

## Windows x64

选择一种压缩包，解压整个文件夹，再运行 `CodexUsageMonitor.exe`。不要直接从压缩包内启动。

| 文件名结尾 | 环境 | 使用场景 |
| --- | --- | --- |
| `win-x64-portable.zip` | 自带 .NET 8 Windows Desktop Runtime | 不清楚电脑是否装过 .NET 时选这个 |
| `win-x64-lite.zip` | 需要 [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0) | 已有桌面运行时，想减少下载量 |

Extract the entire archive, then open **CodexUsageMonitor.exe**. Both builds target Windows x64. The portable build includes the runtime and can extract native libraries to a local .NET cache. The lite build needs the .NET 8 **Desktop Runtime**. Choose English or Simplified Chinese when the app first opens.

These builds are unsigned. Verify the source and the SHA-256 checksum before running a downloaded binary. A checksum supplied by the same distributor can detect transfer errors but does not establish the publisher’s identity.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\CodexUsageMonitor-3.4.0-win-x64-portable.zip
```

将示例文件名换为实际文件名，逐项核对同批 `SHA256SUMS`。源码包需先构建，见源码中的 `CONTRIBUTING.md`。

Substitute the actual filename and compare the hash with the matching entry in `SHA256SUMS`. Build the source ZIP using its `CONTRIBUTING.md`.

## 第一次运行 · First launch

1. **进入演示 · Try demo**　使用模拟数据，无需登录。Run `CodexUsageMonitor.exe --demo` for an in-memory workspace.
2. **仅查看本机历史 · Local history only**　先核对目录，再读取会话和建立索引。Review the folder to index local logs without launching Codex.
3. **连接并同步 · Connect and sync**　另需核对并确认 `codex.exe` 路径。Also confirm the full path to a trusted CLI. Codex may go online to query your signed-in account and quota. No separate API key is needed.

在「常规 → 连接设置」用「自动检测」查找候选，或用「选择程序」指定本机安装。可聚焦路径框复制完整路径。助手只运行已确认路径下的程序。程序更新后路径改变时，请重新核对。不要选择脚本、网络共享或来历不明的程序。

默认目录为 `%USERPROFILE%\.codex`。自定义目录请在启动前设置 `CODEX_HOME` 绝对路径。切换目录时先从托盘退出，再在新环境下启动。请留意，临时设置的变量可能不会传给下次 Windows 登录启动的助手。

Use **General → Connection settings → Auto-detect** or **Browse** to choose a program. Focus the path field to copy it. If the approved location changes, review the replacement path. To switch data folders, exit from the tray and restart with an absolute `CODEX_HOME` path. A variable set only in a terminal may be absent at Windows sign-in.

## 升级和恢复 · Upgrade and recovery

先从托盘退出旧版，备份整个 `%LOCALAPPDATA%\CodexUsageMonitor` 和程序目录里自定义的 `rates.json`，再将新版解压到独立目录。每个数据目录都有自己的授权、设置、任务和月报。若启用了登录启动，请核对启动项指向的版本。

- **从 3.3.0 或 3.3.1 升级**　保持 `CODEX_HOME` 不变，3.4.0 会沿用已有档案，无需再次导入。首次扫描会从可用日志重建缺少新字段的索引。若意外出现欢迎页，先核对数据目录。
- **从 3.2.1 直接升级**　首次选择本机历史或同步前，检查欢迎页的「本机数据」。若显示「发现旧档案」，只有在全部旧记录都属于上方目录时才勾选导入。来源混杂或不明时请跳过。切换语言后，同一目录的选择会保留，请在继续前核对「启用本机数据时导入」或「不导入」。
- **导入后**　助手保留原件，从日志重建索引。目标档案非空时不会合并。请重新检查程序授权、标题、联网汇率和提醒选项。
- **设置读取失败**　已有文件为空对象、缺少关键字段、版本不支持或窗口坐标无效时，助手暂停保存。先解除文件占用后重试，有有效备份时可选择恢复。恢复可能撤销上次备份之后的修改。请保留原文件和备份，不要用空配置覆盖。

**回退到旧版**　3.4.0 会在原档案中记录同时生效的额度窗口和月报来源覆盖情况。旧版再次保存时可能丢失这些信息。不要在同一档案上来回运行新旧版。从托盘退出新版后，将当前助手数据目录另存到安全位置，再将升级前的完整备份恢复至原位置，使用旧版程序及其费率表。不要混合两个版本的文件或仅还原账号账本。恢复后，备份时点之后新增的任务、设置和归档只能从另存的新版数据中找回。

Exit the old version from the tray, back up all of `%LOCALAPPDATA%\CodexUsageMonitor` and any custom `rates.json` in the application folder, then extract the new build separately. Each data folder has its own permissions, settings, tasks and reports. If you enabled startup at sign-in, check which version the entry launches.

- **From 3.3.0 or 3.3.1**　Keep the same `CODEX_HOME`. Version 3.4.0 reuses the existing profile without importing. The first scan uses available logs to rebuild older indexes that lack the new fields. If the welcome screen appears unexpectedly, check the data folder first.
- **Directly from 3.2.1**　Before choosing either local mode for the first time, look for **Legacy profile found** under **Local data**. Select **I confirm all old records belong here. Import them.** only if all the records belong to this folder. Skip mixed or uncertain data. Switching languages preserves the choice for that folder. Check **Import with local data** or **Skip import** before continuing.
- **After import**　The app keeps the originals and rebuilds the index from logs. Import requires an empty destination. Check CLI approval, titles, online rates and alerts again.
- **If settings cannot be read**　An empty object, missing required fields, an unsupported version or invalid window coordinates can block saving. Release any file lock and retry. Restoring a valid backup can discard newer changes. Keep both files and avoid overwriting them with empty settings.

**Rolling back**　Version 3.4.0 adds concurrent quota windows and monthly source coverage to existing profiles. Older versions can drop these fields when they save. Avoid alternating builds on the same profile. Exit the new version from the tray, set its entire data folder aside securely and restore the full pre-upgrade backup to its original location. Use the old executable and its rate card. Avoid merging versions or restoring only the account ledger. The restored copy will lack newer tasks, settings and archive updates.

## 设置 · Settings

| 分组 | 如何使用 |
| --- | --- |
| 外观 · Appearance | 文字大小可调至 90%–120%。界面缩放可调至 85%–140%，连同按钮、图标和间距一起缩放。悬浮窗单独设置大小。 |
| 常规 · General | 开启「登录 Windows 时启动」后，当前用户下次登录时会启动助手。在同一位置关闭即可移除助手的启动项。 |
| 数据与汇率 · Data & rates | 在「汇率来源」选择价格表、手动或联网。联网每天自动尝试一次，也可点「立即更新」。 |
| 用量提醒 · Alerts | 按窗口查看余量和重置时间。设置剩余额度和金额阈值，按需调整异常消耗提醒。仅查看本机历史时保留设置，暂停提醒。 |

主窗口按 **Ctrl + 加号 / 减号** 调整界面缩放，按 **Ctrl + 0** 恢复到 100%。实际缩放受可用空间限制。调大字号后若按钮过于拥挤，可先放大窗口，再调整界面缩放。

Text size (90%–120%) and interface zoom (85%–140%) are independent. Use **Ctrl + plus / minus** to zoom and **Ctrl + 0** to reset to 100%. The main window can limit the effective zoom to fit the available space. Enlarge the window to restore your preferred zoom. The floating window has its own scale. Choose a light or dark theme or follow Windows. The language can be changed while the app is running.

**Start at sign-in** is optional and applies to your current Windows account. If you move the executable, open **General** and choose **Update path**. Check Windows Startup Apps if the entry is registered but the monitor does not launch.

**Alerts** shows balances and resets by window. History mode preserves your alert settings and pauses notifications. To resume, enable quota sync and confirm the account.

**Exchange rate** defaults to **Rate card** on a fresh install. You can use **Manual** or choose **Online** to check ECB reference rates once a day. **Refresh now** retries the request. On failure the monitor keeps the last cached or previously active rate. Only the CNY conversion changes. The demo shows a simulated rate.

## 常见情况 · Troubleshooting

| 现象 | 检查方法 |
| --- | --- |
| 提示缺少框架 | 安装 x64 的 .NET 8 **桌面**运行时，或改用 portable 包 |
| 未找到程序 | 打开 Codex，再点自动检测。只有 npm 启动脚本时，请选它所对应的原生 codex.exe |
| 已连接但没有用量 | 确认 CODEX_HOME 与实际客户端相同，查看是否已有本地会话和可识别的额度记录 |
| 仅查看本机历史，刷新后仍无额度 | **F5** 重新扫描本机记录，不查询账号。要启用额度查询，请在「常规 → 连接设置」确认程序后选择「连接并同步」 |
| 读取失败或部分记录异常 | 旧统计可能过时。核对数据目录和读取权限，再按 **F5**。上一次成功读取的时间只能说明旧数据的时效 |
| 月报仍显示上次结果 | 检查曾经有记录的会话目录、压缩日志和额度轨迹是否可读。解除占用或等文件恢复后按 **F5**。不要通过删除账本或月报强制更新 |
| 已连接但额度未同步 | 确认已在 Codex 登录，检查网络与 CLI 是否支持 app-server，再按 **F5**。刷新进行中无需重复操作 |
| 登录待确认或身份信息不可用 | 登录变化后请等待重新核实。若持续无法确认，请检查 Codex 登录状态和 CLI。旧账号快照不能说明当前余额 |
| 多个账号的周期归属冲突 | 分别核对账号和周期。受影响的分账号统计及导出会暂停，单纯等待登录确认不会消除已有冲突 |
| 同一响应有不同的 Token 计数 | 该响应只列一次待确认，两组用量都不计入已核实合计。核对原始记录和存档是否一致，待数据正确后按 **F5** |
| 周额度有余，短窗口却已用完 | 查看「额度监测」中短窗口的重置时间。同步模式会在到期时请求更新，需等新读数确认可用余额 |
| 无法比较任务或保存 CSV | 等待扫描完成，确认时间段、账号、价格表及冲突状态。保存期间范围变化时请重新打开详情，核对对象后再导出 |
| 切换目录后看不到旧月报 | 核对启动时的 `CODEX_HOME`。切回原目录需从托盘退出后重新启动。不要单独复制账号账本 |
| 未显示标题 | 默认采用匿名编号。主动开启本机标题后，数据库缺失或结构不兼容仍会回退匿名编号 |
| 无法点击悬浮窗 | 单击系统托盘中的助手图标撤销穿透，或使用托盘右键菜单 |
| 历史模式下无法启用实时指标 | 只提供极简和账号快照。切换显示模式和悬停展开仅对本次运行生效。恢复同步后沿用联网偏好 |
| 关闭后仍在运行 | 可能已启用收起到托盘。右键助手的托盘图标并选择退出 |
| 主界面缩放未达到设置值 | 当空间不足时，助手会调低实际缩放比例以保留主要控件。可先放大窗口，悬浮窗大小需单独设置 |
| 云母或亚克力效果不明显 | 原生材质需要 Windows 11 22H2 或更新版本并启用透明效果。系统效果不可用时显示主题渐变，高对比度模式使用纯色 |
| 登录后未启动 | 移动程序后，在「常规」中点「修复路径」。已注册时请检查 Windows 的启动应用设置 |
| 汇率未更新 | 检查「数据日」和网络连接后重试。获取失败会沿用缓存或原汇率。演示模式只显示模拟值 |

Windows controls the final appearance of Mica and Acrylic. Native effects require Windows 11 22H2 or later with transparency enabled. Unsupported configurations use a themed gradient. High contrast uses a solid background.

**Refresh and account status**　In history mode, F5 rescans local activity without checking quota. For quota checks, choose **General → Connection settings → Connect and sync**. If a scan fails or reports log errors, check the data folder and read permissions before retrying. Cached totals may be stale. A pending sign-in or an unavailable identity leaves the current account unconfirmed. A cycle conflict means that more than one account claims the same period. Affected totals and exports pause until ownership is clear.

**Conflicting counts**　If two copies of a response disagree on token counts, one request remains pending. Both disputed values stay outside verified totals. Check the original and archived records, then press **F5** once the source is consistent.

**History-mode display**　Choose **Compact** or **Snapshots**. View and hover changes last for the session. Live metrics resume with your saved sync preferences when you reconnect.

**读屏**　聚焦用量趋势或剩余额度图，按左右键逐点移动，按 Home / End 跳到首尾。「额度变化」图有选点时，先按 Esc 取消选择，再按 Esc 返回。图表通过 Windows UI Automation 提供当前点的时间、数值和单位或缺测状态。底部的操作提示与持续状态分别显示，操作结果通过实时区域通知读屏工具。实际朗读取决于读屏软件及设置。

**Screen readers**　Focus the usage or remaining-quota chart. Use Left / Right to move between points and Home / End to jump to the ends. On the quota chart, Esc clears a selected point. Press Esc again to go back. Windows UI Automation exposes the selection, including missing values. A live region reports the outcome of an action separately from persistent status messages. Spoken output depends on your reader and its settings.

卸载前先关闭「登录 Windows 时启动」。删除软件目录不会清除本机统计。Disable **Start at sign-in** before removing the application. See [隐私说明 · Privacy](privacy.md) for local data removal.

## 核对用量 · Checking totals

**首次扫描与 F5**　首次启用本机数据、升级到 3.4.0 或清理缓存后，助手会检查全部普通日志和 Zstd 压缩日志的内容。档案较多时，首次扫描会更久。日常增量扫描会复用未变化的压缩档索引，可能漏掉早先内容的局部改写。按 **F5** 可从头复查全部日志。

**First scan and F5**　On first use of local data, after upgrading to 3.4.0 or after clearing the cache, the monitor checks the contents of all plain and Zstd-compressed logs. A large archive can make that first scan slower. Routine incremental scans reuse the index for unchanged compressed files and can miss edits to earlier content. Press **F5** to reread all logs from the beginning.

- **日志与归属**　只统计近 30 天内可识别的请求。缺失或无效的额度快照会截断匹配，前一批待确认的请求不会跨套餐回填。项目目录名损坏时，有效请求仍可计入。
- **周期冲突**　相同响应去重后，按请求核对原始读数和合并后的周期。若同一笔可能归给两个账号，暂停相关分账号统计和导出。缺少套餐名时，只有唯一匹配才可归属。周期起点小幅漂移不会再次裁去已核实的首笔记录，自选日期和时段筛选仍然生效。
- **Token 与费用**　总量为输入加输出，净量再扣除缓存读取。缓存写入已包含在非缓存输入中，按价格表的 30 分钟写入档估算。推理计入输出。逐笔 CSV 最后两列为缓存写入量与导出汇率。
- **计价依据**　根据每笔请求的模型、输入长度、时间和速度档位，查 `rates.json` 估算 API 等值。单笔输入超过 `LongThreshold` 才使用长上下文费率。无法解析新速度档时不会沿用旧 Fast 费率。未知模型、无效速度或缺价项保留 Token，金额旁的星号表示只合计了可计价部分。这一金额不能用来推算订阅扣款。
- **额度与速度**　「额度监测」中查看各有效窗口的剩余量和重置时间。周额度与短窗口分开提醒，同一请求只算一次。切换账号或观察中断后重新取样，速度按照实际观察时长折算。剩余 Token 估算至少需要 8 笔请求及对应快照落在同一观察段，跨度至少 2 分钟、额度变化至少 3 个百分点。耗尽时间需要至少 5 分钟和 1 个百分点的变化。过旧或未同步读数会暂停预测。
- **多账号余量**　每个账号只计一次，按剩余比例最低的有效窗口估算。例如 5 小时额度剩余 0%、周额度剩余 42%，该账号当前可用量计为 0。换号、同步失败或重启后，已保存且有效的短窗口继续限制估算。辅助窗口只用于判断限制，不会把请求另记一遍。到期等待更新、样本不足或归属冲突时，暂停相应预测和合计。
- **导出范围**　当前限制用量的窗口和你选择导出的周期可以不同。从「每日用量」打开会话时，明细限定在所选日期和周期内。直接返回或切到「费用分析」会恢复原先的周期和时间筛选。保存 CSV 前请核对账号、周期、时间范围与笔数。
- **日与月**　每日用量从当地零点算至次日零点，不含终点。夏令时切换日可能为 23 或 25 小时。月报固定使用建档时区。先按整个可核实周期判断无套餐读数的归属，再取该月每个周期最后一次有效观测，即使当时没有新请求。歧义读数不参与均值。跨月的同一周期可能在两个月出现，请勿累加其百分比。
- **修正历史**　月报保留当前月及前 23 个月。只有扫描覆盖完整的日期才能减计或清零。若相关日志目录缺失、压缩文件损坏或系统时钟回拨，月报会保留上次结果。30 天边界截断日保留已有汇总并提示待核验。额度轨迹暂不可读时，旧额度快照继续保留，已核实的请求仍可更新。单纯的计价告警不会冻结整份月报。档案内美元费率混用会提示，人民币按当前汇率折算。
- **任务与导出**　任务分批复核期间保留比较选择，核实之后恢复差额。可回看的完整区间内，迟到超过十分钟的请求仍可补计。明细过期、归属冲突或金额无法核准时暂停比较和导出。已停止的任务以保存的周期为准。若后台更新使报告失效，或保存期间目标、范围或记录已变，请重新打开详情并核对后导出。

**Logs and attribution**　A damaged project name need not invalidate a request. Missing or invalid quota events stop a batch from matching a later plan. After deduplication, each request in the last 30 days is checked against both its original and grouped periods. A missing plan can have a unique match. Multiple possible owners pause affected account and task exports. Small changes to the start of a grouped period do not trim verified requests. Your date and time filters still apply.

**Costs**　Net tokens exclude cache reads. Cache writes are part of uncached input and use the 30-minute estimate. Reasoning is part of output. The final two request CSV columns show cache writes and the export exchange rate. Each request’s model, time, speed and input length determine the applicable price in `rates.json`. Long-context pricing applies only above `LongThreshold`. An invalid new tier clears any previous Fast rate. Unpriced requests retain their tokens. An asterisk marks a partial amount. API estimates cannot establish subscription charges.

**Quota and pace**　Short and weekly windows have separate resets and alerts. In sync mode the app requests new readings when either expires. Requests count once. Rates use the actual observation time after a sign-in change or interruption. Remaining tokens require at least eight requests and their readings in the same interval spanning two minutes and three percentage points. Time to depletion requires at least five minutes and one percentage point. Stale readings pause forecasts.

**Multiple accounts**　Each account contributes once, based on the active window with the lowest percentage left. An exhausted five-hour window means zero available even with 42% left for the week. The saved limit still applies after a failed sync, an account switch or a restart while the reading is valid. An additional window never counts a request twice. Estimates use samples from the same window. The total excludes pending refreshes, conflicting ownership and missing estimates.

**Export scope**　The window limiting usage can differ from the cycle you choose to export. Opening sessions from Daily usage narrows the view to the selected day and cycle. Going straight back or switching to Costs restores your earlier cycle and time filter. Check the account, cycle, time range and request count before saving a CSV.

**History**　Daily views use local midnight boundaries. Monthly reports keep the archive’s time zone for up to 24 calendar months. Readings without a plan are matched across the available period before grouping by date. Ambiguous readings stay out of averages. A cycle can have a closing reading in two months, even without new requests. Avoid adding those percentages.

**Corrections**　Complete days can be corrected down to zero. A clipped day keeps its earlier totals pending review. A missing source folder, unreadable compressed log or clock rollback can preserve the previous report. If quota history is temporarily unavailable, earlier readings stay in place while verified requests can still update. Pricing warnings alone do not stop the report. Check any warning about mixed USD prices. CNY uses the current exchange rate.

**Tasks and exports**　Late requests can still correct a task after ten minutes while the whole interval is available. Routine checks hold your selections and pause the comparison until verified. A stopped task uses its saved period. If a background scan invalidates the report or a save is cancelled because the selection or records changed, reopen the details and confirm the target before exporting again.

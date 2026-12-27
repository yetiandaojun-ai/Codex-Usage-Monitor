# 3.3.1 安装和排错 · Installation

3.3.1 为本地候选版，尚未上传或发布。以下包名仅为本地打包示例。

This local 3.3.1 candidate has not been uploaded or published. Package names below illustrate local builds.

## Windows x64

选择一种压缩包，解压整个文件夹，再运行 `CodexUsageMonitor.exe`。不要直接从压缩包内启动。

| 文件名结尾 | 环境 | 使用场景 |
| --- | --- | --- |
| `win-x64-portable.zip` | 自带 .NET 8 Windows Desktop Runtime | 不清楚电脑是否装过 .NET 时选这个 |
| `win-x64-lite.zip` | 需要 [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0) | 已有桌面运行时，想减少下载量 |

Extract the entire archive, then open **CodexUsageMonitor.exe**. Both builds target Windows x64. The portable build includes the runtime and can extract native libraries to a local .NET cache. The lite build needs the .NET 8 **Desktop Runtime**. Choose English or Simplified Chinese when the app first opens.

These builds are unsigned. Verify the source and the SHA-256 checksum before running a downloaded binary. A checksum supplied by the same distributor can detect transfer errors but does not establish the publisher’s identity.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\CodexUsageMonitor-3.3.1-win-x64-portable.zip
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

从托盘退出旧版，备份 `%LOCALAPPDATA%\CodexUsageMonitor` 和自定义 `rates.json`，将新版解压到独立目录。每个数据目录都有自己的授权、设置、任务和月报。

- **从 3.3.0 升级**　保持 `CODEX_HOME` 不变，3.3.1 会沿用已有档案，无需再次导入。若意外出现欢迎页，先核对数据目录。
- **从 3.2.1 直接升级**　首次选择本机历史或同步前，检查欢迎页的「本机数据」。若显示「发现旧档案」，只有在全部旧记录都属于上方目录时才勾选导入。来源混杂或不明时请跳过。切换语言后，同一目录的选择会保留，请在继续前核对「启用本机数据时导入」或「不导入」。
- **导入后**　助手保留原件，从日志重建索引。目标档案非空时不会合并。请重新检查程序授权、标题、联网汇率和提醒选项。
- **设置读取失败**　先解除文件占用后重试，有有效备份时可选择恢复。恢复可能撤销上次保存之后的修改。

Exit the old version from the tray, back up the monitor folder and custom rates, then extract the new build separately. Each data folder has its own permissions, settings, tasks and reports.

- **From 3.3.0**　Keep the same `CODEX_HOME`. Version 3.3.1 reuses the existing profile without importing. If the welcome screen appears unexpectedly, check the data folder first.
- **Directly from 3.2.1**　Before choosing either local mode for the first time, look for **Legacy profile found** under **Local data**. Select **I confirm all old records belong here. Import them.** only if all the records belong to this folder. Skip mixed or uncertain data. Switching languages preserves the choice for that folder. Check **Import with local data** or **Skip import** before continuing.
- **After import**　The app keeps the originals and rebuilds the index from logs. Import requires an empty destination. Check CLI approval, titles, online rates and alerts again.
- **If settings cannot be read**　Release any file lock and retry. Restoring an available backup can discard newer changes.

## 设置 · Settings

| 分组 | 如何使用 |
| --- | --- |
| 外观 · Appearance | 只想放大文字时调字号。希望按钮、图标和间距一起变大时，调主界面缩放。悬浮窗大小仍单独设置。可调整字体、主题风格、配色和背景。 |
| 常规 · General | 开启「登录 Windows 时启动」后，当前用户下次登录时会启动助手。在同一位置关闭即可移除助手的启动项。 |
| 数据与汇率 · Data & rates | 在「汇率来源」选择价格表、手动或联网。联网每天自动尝试一次，也可点「立即更新」。 |
| 用量提醒 · Alerts | 按窗口查看余量和重置时间。设置剩余额度和金额阈值，按需调整异常消耗提醒。仅查看本机历史时保留设置，暂停提醒。 |

Text size and interface zoom are independent. The main window can limit the effective zoom to fit the available space. Enlarge the window to give the interface more room. The floating window has its own scale. Choose a light or dark theme or follow Windows. The language can be changed while the app is running.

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
| 已连接但额度未同步 | 确认已在 Codex 登录，检查网络与 CLI 是否支持 app-server，再按 **F5**。刷新进行中无需重复操作 |
| 登录待确认或身份信息不可用 | 登录变化后请等待重新核实。若持续无法确认，请检查 Codex 登录状态和 CLI。旧账号快照不能说明当前余额 |
| 多个账号的周期归属冲突 | 分别核对账号和周期。受影响的分账号统计及导出会暂停，单纯等待登录确认不会消除已有冲突 |
| 周额度有余，短窗口却已用完 | 查看「额度监测」中短窗口的重置时间。同步模式会在到期时请求更新，需等新读数确认可用余额 |
| 无法比较任务或保存 CSV | 等待扫描完成，确认时间段、账号、价格表及冲突状态。保存期间范围变化时请重新打开详情，核对对象后再导出 |
| 切换目录后看不到旧月报 | 核对启动时的 `CODEX_HOME`。切回原目录需从托盘退出后重新启动。不要单独复制账号账本 |
| 未显示标题 | 默认采用匿名编号。主动开启本机标题后，数据库缺失或结构不兼容仍会回退匿名编号 |
| 无法点击悬浮窗 | 单击系统托盘中的助手图标撤销穿透，或使用托盘右键菜单 |
| 关闭后仍在运行 | 可能已启用收起到托盘。右键助手的托盘图标并选择退出 |
| 主界面缩放未达到设置值 | 当空间不足时，助手会调低实际缩放比例以保留主要控件。可先放大窗口，悬浮窗大小需单独设置 |
| 云母或亚克力效果不明显 | 原生材质需要 Windows 11 22H2 或更新版本并启用透明效果。系统效果不可用时显示主题渐变，高对比度模式使用纯色 |
| 登录后未启动 | 移动程序后，在「常规」中点「修复路径」。已注册时请检查 Windows 的启动应用设置 |
| 汇率未更新 | 检查「数据日」和网络连接后重试。获取失败会沿用缓存或原汇率。演示模式只显示模拟值 |

Windows controls the final appearance of Mica and Acrylic. Native effects require Windows 11 22H2 or later with transparency enabled. Unsupported configurations use a themed gradient. High contrast uses a solid background.

**Refresh and account status**　In history mode, F5 rescans local activity without checking quota. For quota checks, choose **General → Connection settings → Connect and sync**. If a scan fails or reports log errors, check the data folder and read permissions before retrying. Cached totals may be stale. A pending sign-in or an unavailable identity leaves the current account unconfirmed. A cycle conflict means that more than one account claims the same period. Affected totals and exports pause until ownership is clear.

**读屏**　聚焦用量趋势或剩余额度图，按左右键逐点移动，按 Home / End 跳到首尾。「额度变化」图有选点时，先按 Esc 取消选择，再按 Esc 返回。图表通过 Windows UI Automation 提供当前点的时间、数值和单位或缺测状态。实际朗读取决于读屏软件及设置。

**Screen readers**　Focus the usage or remaining-quota chart. Use Left / Right to move between points and Home / End to jump to the ends. On the quota chart, Esc clears a selected point. Press Esc again to go back. Windows UI Automation exposes the selection, including missing values. Spoken output depends on your reader and its settings.

卸载前先关闭「登录 Windows 时启动」。删除软件目录不会清除本机统计。Disable **Start at sign-in** before removing the application. See [隐私说明 · Privacy](privacy.md) for local data removal.

## 核对用量 · Checking totals

- **日志与归属**　自动更新采用增量扫描，可能漏掉旧内容的局部改写，即使随后追加过新行。**F5** 会从头读取普通和 Zstd 压缩日志，耗时与磁盘读取量可能明显增加。只统计近 30 天内可识别的请求。相同响应去重后按原始额度周期匹配。缺失或无效快照会截断匹配，不能确认的请求不分给后续账号。
- **Token 与费用**　总量为输入加输出，净量再扣除缓存读取。缓存写入已包含在非缓存输入中，按价格表的 30 分钟写入档估算。推理计入输出。逐笔 CSV 最后两列为缓存写入量与导出汇率。未知模型、无效速度或缺价项保留 Token，金额旁的星号表示有未计价请求。
- **额度与速度**　「额度监测」中查看各有效窗口的剩余量和重置时间。周额度与短窗口分开提醒，同一请求只算一次。切换账号或观察中断后重新取样，速度按照实际观察时长折算。剩余 Token 估算至少需要 8 笔请求及对应快照落在同一观察段，跨度至少 2 分钟、额度变化至少 3 个百分点。耗尽时间需要至少 5 分钟和 1 个百分点的变化。过旧或未同步读数会暂停预测。
- **多账号余量**　每个账号只计一次，按剩余比例最低的有效窗口估算。例如 5 小时额度剩余 0%、周额度剩余 42%，该账号当前可用量计为 0。同步失败后，上次确认且仍有效的短窗口仍会限制估算。不同窗口的样本不能混用，样本不足、周期已过期或归属冲突的账号不计入相应合计。
- **导出范围**　当前限制用量的窗口和你选择导出的周期可以不同。从「每日用量」打开会话时，明细限定在所选日期和周期内。直接返回或切到「费用分析」会恢复原先的周期和时间筛选。保存 CSV 前请核对账号、周期、时间范围与笔数。
- **日与月**　每日用量从当地零点算至次日零点，不含终点。夏令时切换日可能为 23 或 25 小时。月报固定使用建档时区，切换时区后可能与本地每日页跨日。每月按周期取该月最后一次有效观测，即使当时没有新请求。跨月的同一周期可能在两个月出现，请勿累加其百分比。
- **修正历史**　月报保留当前月及前 23 个月。完整扫描覆盖的日期可减计或清零。30 天边界截断日保留已有汇总并提示待核验。扫描失败或时钟回退时保留上次月报。档案内美元费率混用会提示，人民币按当前汇率折算。
- **任务与导出**　启动或日志、身份和费率变化后分批复核任务。可回看的完整区间内，迟到超过十分钟的请求仍可补计。归属冲突、明细过期或无法核准金额时保留原汇总，暂停比较和导出。若保存期间目标或记录已变，请复查后重新导出。

**Logs and costs**　Automatic scans can miss edits to earlier bytes, even after an append. **F5** rereads plain and compressed logs from the start. This can be slow. Matching uses deduplicated responses in the last 30 days. Missing readings break the match. Net tokens exclude cache reads. Cache writes are part of uncached input and use the 30-minute estimate. Reasoning is part of output. An asterisk marks a partial price. The last two request CSV columns show cache writes and the export exchange rate.

**Quota and pace**　Short and weekly windows have separate resets and alerts. In sync mode the app requests new readings when either expires. Requests count once. Rates use the actual observation time after a sign-in change or interruption. Remaining tokens require at least eight requests and their readings in the same interval spanning two minutes and three percentage points. Time to depletion requires at least five minutes and one percentage point. Stale readings pause forecasts.

**Multiple accounts**　Each account contributes once, based on the active window with the lowest percentage left. An exhausted five-hour window means zero available even with 42% left for the week. A failed sync keeps that constraint while the reading is valid. Estimates use samples from the same window. The total excludes expired windows, conflicting ownership and missing estimates.

**Export scope**　The window limiting usage can differ from the cycle you choose to export. Opening sessions from Daily usage narrows the view to the selected day and cycle. Going straight back or switching to Costs restores your earlier cycle and time filter. Check the account, cycle, time range and request count before saving a CSV.

**History**　Daily views use local midnight boundaries. Monthly reports keep the archive’s time zone for up to 24 calendar months. A cycle can have a closing reading in two months, even without new requests. Avoid adding those percentages. Complete days can be corrected down to zero. A clipped day keeps its earlier totals pending review. Scan errors or clock rollback preserve the last report.

**Tasks and exports**　Late requests can still correct a task after ten minutes while the whole interval is available. Unverified totals stay visible with comparison and export paused. If a save is cancelled because the selection or records changed, reopen the details and confirm the target before exporting again.

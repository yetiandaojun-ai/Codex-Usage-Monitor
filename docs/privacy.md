# 隐私与数据边界 · Privacy

## 4.0 Beta 2.1

4.0 默认仅在本机统计。扫描 Codex 目录内的普通与压缩日志，保存用量、时间、模型、额度窗口和去标识化编号。会话页按需只读会话索引和状态库里的标题与父子关系。标题只在内存中用于展示，预览和用户截图可包含标题。

开启在线查额后，程序通过本机已登录的官方 Codex 客户端读取账号状态和额度。不会为每个会话发起在线查询。额度估算可能参考同一套餐和重置时间下的匿名记录。程序旁的 `data` 目录未加密。请勿上传、提交或分享它、原始日志或含私人信息的截图。

4.0 starts in local-only mode. Usage counters and pseudonymous identifiers are stored in the unencrypted `data` folder. The sessions view reads local names and parent relationships on demand. Titles are displayed in memory and may appear in screenshots. Online checks use the signed-in official Codex client for account and quota reads. Individual session estimates are computed locally. Keep logs and data folders private.

## 3.4.0 稳定版 · Stable release

Codex Usage Monitor 是独立的 Windows 工具。界面里的账号额度来自 Codex，Token 和 API 等值按本机可读记录计算。它们可能覆盖不同范围。

## 运行方式

| 入口 | 数据源 | 持久化 |
| --- | --- | --- |
| 首次启动引导 | 检查程序候选、目录和旧档案是否存在，等待选择 | 可创建助手目录。启用前不启动 Codex 查询或扫描会话 |
| 进入演示 / `--demo` | 内存模拟数据 | 仅当次设置。主动导出的文件由你保存 |
| `--verify` / `--preview` | 合成测试、内置费率和模拟工作区 | 写到指定的测试输出位置，包含测试夹具或模拟截图、CSV、JSON |
| 仅查看本机历史 | 本机日志、可选的本机标题，不运行 Codex | 本地索引、统计、设置和手动导出 |
| 连接并同步 | 在本机历史基础上运行指定的 Codex 查询账号和额度 | 另存账号映射和额度轨迹 |
| `--verify-live` | 要求事先核准目录和 CLI，读取**真实**记录和已登录账号 | 在指定位置写入真实汇总及 verify-index。仅供主动排错，自动测试不会调用 |

从正在同步的窗口打开演示会另开进程。原窗口仍可同步或显示提醒。录屏前请先从托盘退出真实窗口，再用 `--demo` 启动。

### 授权与旧档案

启动时确定 `CODEX_HOME`，未设置时使用 `%USERPROFILE%\.codex`。授权、标题开关、账号账本、索引、任务和月报按规范化绝对路径分开保存。换到未经确认的目录时，登录启动不会自动读取其中的会话。路径相同但目录内容被替换时，助手无法据此识别数据来源已变。

3.4.0 在同一 `CODEX_HOME` 下直接沿用 3.3.0 或 3.3.1 的档案。3.2.1 的共享档案不含可靠的目录绑定。首次设置时，仅当所有旧资料都属于当前目录才勾选导入。切换语言时，勾选状态只在本次欢迎页、同一目标目录下保留。启用本机历史或同步时才会执行导入。

助手校验后复制旧设置、账号、任务、额度轨迹和月报，保留原件并重建索引。旧的 CLI 授权、显示标题、联网汇率和提醒不会自动继承。导入无法验证或新档案非空时不合并。

自动检测只提出候选。同步绑定的是你确认过的完整路径，程序失效时不自动改用另一个候选。助手未验证该路径下程序的数字签名或内容指纹，无法识别原地替换。请选择你信任且受保护的安装目录。

### 本机模式

- 助手扫描 CODEX_HOME 下的 sessions 与 archived_sessions，支持 JSONL 和 Zstandard 压缩记录。读取日志时会经过原始文件字节，只提取统计需要的事件和元信息。本机缓存及导出无需保存聊天正文。
- 解析程序会从会话元数据提取末级目录名用于分组。默认界面使用匿名项目编号。只有主动开启本机标题时，才用只读连接尝试从 state_*.sqlite 查询会话标题。标题仅留在进程内。请注意，同名项目目录可能合并。
- 连接后，助手以当前 Windows 用户权限运行已确认的 Codex，通过标准输入输出接口调用 `account/read` 和 `account/rateLimits/read`，查询可能联网。助手不自行读取登录令牌或修改登录状态，只观察 `auth.json` 的修改时间以便刷新。
- 切到仅查看本机历史或更换已授权的程序路径时，助手会取消旧通道上的查询，停止后续请求。已经发出的请求无法撤回。历史模式仍可显示保存在本机的额度快照。联网汇率由单独的开关控制。
- 邮箱仅在内存中用于计算带随机盐的本机标识。盐和标识都在本机，属于化名数据，不能当作加密保护。相同邮箱的不同工作区可能被视为同一账号。不同账号命中相同额度周期时会提示冲突。
- 无内置应用遥测或自动上传流程。用户触发的复制、导出、公开截图和分享由用户控制。其他设备的消耗、延迟写入和不受支持的日志结构都会影响统计。

### 可选的系统和联网功能

- **登录 Windows 时启动**默认关闭。启用后，助手在当前用户的 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下写入名为 `CodexUsageMonitor` 的值，内容为程序完整路径和 `--startup` 参数。关闭该开关可移除本工具的启动项。程序移位后可手动修复路径。恢复默认设置会尝试清除助手已注册的启动项。演示与预览不读写该启动项。
- **联网汇率**默认关闭。仅在本机模式选择「联网」后，助手才通过 HTTPS 请求[欧洲央行公开汇率文件](https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml)。请求不携带 Codex 账号、凭据、用量或会话内容。服务方仍能看到请求的来源 IP 和时间等连接信息。
- 助手以同一天每欧元对应的人民币数除以美元数，得到每美元对应的人民币数。自动更新按本地日期每天尝试一次，也可手动刷新。失败时使用缓存或原汇率。切回「价格表」或「手动」可停止查询。演示、离线测试和截图预览只使用模拟或内置数据。

### 保存位置和清理

助手目录为 `%LOCALAPPDATA%\CodexUsageMonitor`。自 3.3.0 起，各档案保存在其下的 `profiles\<目录标识>`。标识由转为大写的规范化路径计算 SHA-256 得到。3.2.1 原件仍在上层目录。文件使用当前 Windows 用户权限，未单独加密。

| 内容 | 文件或目录 |
| --- | --- |
| 语言、外观、目录标识、CLI 路径、任务名称与汇总、支出、提醒、汇率来源与缓存 | settings-v2.json |
| 账号标识、备注、周期归属、已分配的最高本地编号、同一账号的并行额度窗口 | accounts-v1.json |
| 额度与重置卡快照 | quota-trail-v3.json |
| 每日汇总、月报时区、日志目录和额度轨迹的来源标记、各原始周期每日末次读数 | months-v1.json |
| 请求统计、模型、时间、化名编号、成对的额度读数及计价告警计数等索引 | cache-v2 |

3.4.0 在账号账本内按本地编号保存经核验的其他窗口，包括套餐、时长、重置时间、用量百分比、观测时间以及读数来自本机日志还是同步。换号或重启后仍有效的窗口继续限制估算，不单独用于判断请求归属。窗口失效后，磁盘上的读数可能保留到下次成功核验。月报记录 `sessions` 和 `archived_sessions` 的来源标记、额度轨迹的覆盖时间以及待确认的无套餐读数。月报的来源标记不包含完整路径、账号或请求 ID。

账号编号只在同一代账本内有效。账本写入失败时暂停依赖本次变更的关联写入。丢失或损坏账本后，旧任务、额度轨迹和提醒记录不能凭相同编号自动归给新账号。请备份整个助手目录，避免新旧版交替写入导致新增字段丢失。回退时[还原升级前的完整备份](installation.md)。设置备份、隔离文件和月报迁移备份（如 `months-v1.json.v1.bak`）同样可能含隐私数据。

历史统计以近 30 天为主，月报保留最多 24 个自然月的摘要。统计范围并非安全删除期限，旧索引、偏好、手动备注及导出可能保留更久。需清除时先关闭登录启动并从托盘退出助手，核对并按需备份上述目录，然后只移除助手自己的数据。不要删除 Codex 的 .codex 文件夹。另行清理自行保存的导出、测试结果、剪贴板记录。

### 分享前

CSV 和分享图仍可能暴露日期、时段、用量或费用。截图可能包含已打开的标题、账号备注和项目名。提交问题请用演示模式复现。不要粘贴真实日志、配置、账号文件、凭据、数据目录或完整异常报告。

## English summary

Choose **Try demo** (进入演示) or start with `--demo` for a synthetic workspace. The sample source cannot access the local profile. Offline tests and previews write generated data to their selected output locations. The first-run screen can look for a CLI before you choose a mode.

Opening a demo from a connected window leaves the original process running. Exit the live instance from the tray before sharing your screen.

**Local history only** reads session logs and saves an index without launching Codex. **Connect and sync** additionally launches the approved CLI to query the account and rate limits, which may use the network. Auto-detection suggests a path. Approval binds to that path and does not verify signatures or detect in-place replacements. Choose a trusted installation directory.

Switching to history mode or changing the approved CLI path cancels the old query and stops further requests on that connection. Requests already sent cannot be recalled. Saved quota snapshots can still appear in history mode. Online exchange rates have their own setting.

Each normalized `CODEX_HOME` path has a separate profile. An unset variable selects `%USERPROFILE%\.codex`. Replacing data at the same path does not change the profile. Version 3.4.0 reuses the 3.3.0 or 3.3.1 profile for that path.

Import a shared 3.2.1 profile only if all records belong to that directory. Switching languages keeps the checkbox state for the same folder within the current welcome dialog. Import runs when you enable a local mode. It keeps the originals and rebuilds the index. CLI approval, title display, online rates and alerts require new choices.

The monitor checks the authentication file's modification time, processes the email in memory to compute a salted identifier and stores the salt locally. The local index stores request metadata. Project grouping uses the final directory name in memory. Conversation titles require an explicit opt-in and a compatible read-only SQLite database. The app has no analytics uploader.

**Start at sign-in** is off by default. When enabled, the monitor registers its executable path and `--startup` under the current user's Windows Run key. Turn it off before uninstalling. Restoring defaults also attempts to remove this app's entry. Demo and preview runs leave the entry untouched.

**Online exchange rates** are off by default. Selecting Online in local mode sends an HTTPS GET to the [ECB daily reference feed](https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml). The request contains no Codex identifiers, usage data or credentials. The endpoint can see normal connection metadata, including the source IP address. The app divides CNY per euro by USD per euro for the same date. It caches the result, checks once per local day and offers manual refresh. Select Rate card or Manual to stop checks. Demo, preview and offline tests use no live exchange-rate requests.

Files under `%LOCALAPPDATA%\CodexUsageMonitor\profiles\<id>` have no separate encryption. They include settings, names you enter, CLI location, account mappings, usage, task totals, estimates and cached exchange-rate information. Account numbers are valid only within a ledger generation. A failed ledger save pauses writes that depend on that change.

Version 3.4.0 adds local records to the profile and index.

- `accounts-v1.json` tracks the highest assigned local ID and other verified windows by account ID, including plan, duration, reset, percentage used, observation time and whether a reading came from local logs or sync. These additional windows limit forecasts without assigning requests to accounts. Expired readings can remain on disk until a later successful check.
- `months-v1.json` tracks contributions from `sessions` and `archived_sessions`, plus the last time covered by quota history. It keeps each original period’s last daily reading, including unresolved readings without a plan. Source flags contain no full paths, account IDs or request IDs.
- `cache-v2` includes paired quota readings and pricing warning counts. Older indexes lacking these fields are rebuilt from available logs.

Older builds can drop these fields when saving. Avoid switching back and forth on the same profile. Back up the entire monitor folder before upgrading and [restore that backup](installation.md) before a rollback. Protect backups and recovery files like the originals.

The 30-day usage view and up to 24 calendar months of summaries are reporting windows. Older cache files, backups, isolated records and original files in the parent directory can remain. Exit from the tray before removing the monitor’s own data. Keep your Codex folder intact. Review exported files and clipboard history separately.

`--verify-live` explicitly reads real data. Do not share its results. Reports, exports and screenshots may disclose usage patterns even with account names omitted. Use synthetic examples for issues and contributions.

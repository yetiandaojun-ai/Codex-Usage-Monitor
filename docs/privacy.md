# 隐私与数据边界 · Privacy

Codex Usage Monitor 是独立的 Windows 工具。界面里的账号额度来自 Codex，Token 和 API 等值按本机可读记录计算。它们可能覆盖不同范围。

## 运行方式

| 入口 | 数据源 | 持久化 |
| --- | --- | --- |
| 首次启动引导 | 检查可用的程序位置和目录设置，等待选择 | 可以创建助手自己的目录和保存语言偏好。启用前不启动 Codex 查询或扫描会话 |
| 进入演示 / `--demo` | 内存模拟数据 | 仅当次设置。主动导出的文件由你保存 |
| `--verify` / `--preview` | 合成测试、内置费率和模拟工作区 | 写到指定的测试输出位置，包含测试夹具或模拟截图、CSV、JSON |
| 启用本机数据 | 本机日志、可选的本机标题、Codex 账号和额度接口 | 本地索引、统计、设置和手动导出 |
| `--verify-live` | **真实**的本机记录和已登录账号 | 在指定位置写入真实汇总及 verify-index。仅供主动排错，自动测试不会调用 |

### 本机模式

- 助手扫描 CODEX_HOME 下的 sessions 与 archived_sessions，支持 JSONL 和 Zstandard 压缩记录。读取日志时会经过原始文件字节，只提取统计需要的事件和元信息。本机缓存及导出无需保存聊天正文。
- 解析程序会从会话元数据提取末级目录名用于分组。默认界面使用匿名项目编号。只有主动开启本机标题时，才用只读连接尝试从 state_*.sqlite 查询会话标题。标题仅留在进程内。请注意，同名项目目录可能合并。
- 助手通过 Codex 的标准输入输出接口调用 account/read 和 account/rateLimits/read。查询可能由 Codex 联网。助手不自行读取登录令牌或修改登录状态，只观察 auth.json 的修改时间以便刷新。用户选择的 Codex 程序按当前 Windows 用户权限启动。
- 邮箱仅在内存中用于计算带随机盐的本机标识。盐和标识都在本机，属于化名数据，不能当作加密保护。相同邮箱的不同工作区可能被视为同一账号。不同账号命中相同额度周期时会提示冲突。
- 无内置应用遥测或自动上传流程。用户触发的复制、导出、公开截图和分享由用户控制。其他设备的消耗、延迟写入和不受支持的日志结构都会影响统计。

### 可选的系统和联网功能

- **登录 Windows 时启动**默认关闭。启用后，助手在当前用户的 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下写入名为 `CodexUsageMonitor` 的值，内容为程序完整路径和 `--startup` 参数。关闭该开关可移除本工具的启动项。程序移位后可手动修复路径。恢复默认设置会尝试清除助手已注册的启动项。演示与预览不读写该启动项。
- **联网汇率**默认关闭。仅在本机模式选择「联网」后，助手才通过 HTTPS 请求[欧洲央行公开汇率文件](https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml)。请求不携带 Codex 账号、凭据、用量或会话内容。服务方仍能看到请求的来源 IP 和时间等连接信息。
- 助手以同一天每欧元对应的人民币数除以美元数，得到每美元对应的人民币数。自动更新按本地日期每天尝试一次，也可手动刷新。失败时使用缓存或原汇率。切回「价格表」或「手动」可停止查询。演示、离线测试和截图预览只使用模拟或内置数据。

### 保存位置和清理

Windows 目录为 `%LOCALAPPDATA%\CodexUsageMonitor`，使用当前 Windows 用户的文件权限。文件未由助手单独加密。

| 内容 | 文件或目录 |
| --- | --- |
| 语言、外观、CLI 路径、任务名称与汇总、支出、提醒、汇率来源与缓存 | settings-v2.json |
| 账号标识、备注、周期归属 | accounts-v1.json |
| 额度与重置卡快照 | quota-trail-v3.json |
| 每日汇总与月报 | months-v1.json |
| 请求统计、模型、时间、匿名编号等索引 | cache-v2 |

历史统计以近 30 天为主，月报保留最多 24 个自然月的摘要。统计范围并非安全删除期限，旧索引、偏好、手动备注及导出可能保留更久。需清除时先关闭登录启动并从托盘退出助手，核对并按需备份上述目录，然后只移除助手自己的数据。不要删除 Codex 的 .codex 文件夹。另行清理自行保存的导出、测试结果、剪贴板记录。

### 分享前

CSV 和分享图仍可能暴露日期、时段、用量或费用。截图可能包含已打开的标题、账号备注和项目名。提交问题请用演示模式复现。不要粘贴真实日志、配置、账号文件、凭据、数据目录或完整异常报告。

## English summary

Choose **Try demo** (进入演示) or start with `--demo` for a synthetic workspace. The sample source cannot access the local profile. Offline tests and previews write generated data to their selected output locations. The first-run screen can look for a CLI before you choose a mode.

**Use local data** (启用本机数据) opts into reading local Codex sessions and invoking the selected Codex executable. Its account and rate-limit calls may use the network. The monitor checks the authentication file's modification time, processes the email in memory to compute a salted identifier and stores the salt locally. The local index stores request metadata. Conversation titles require an explicit opt-in and a compatible read-only SQLite database. Project grouping uses the final directory name. The app has no analytics uploader.

**Start at sign-in** is off by default. When enabled, the monitor registers its executable path and `--startup` under the current user's Windows Run key. Turn it off before uninstalling. Restoring defaults also attempts to remove this app's entry. Demo and preview runs leave the entry untouched.

**Online exchange rates** are off by default. Selecting Online in local mode sends an HTTPS GET to the [ECB daily reference feed](https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml). The request contains no Codex identifiers, usage data or credentials. The endpoint can see normal connection metadata, including the source IP address. The app divides CNY per euro by USD per euro for the same date. It caches the result, checks once per local day and offers manual refresh. Select Rate card or Manual to stop checks. Demo, preview and offline tests use no live exchange-rate requests.

Local files under `%LOCALAPPDATA%\CodexUsageMonitor` are not separately encrypted. They include settings, names you enter, CLI location, account mappings, usage, task totals, estimates and cached exchange-rate information. The 30-day usage view and up to 24 monthly summaries are display and aggregation windows. Older cache files can remain. Exit the app from the tray before removing its own local folder. Keep your Codex profile intact. Review exported files and clipboard history separately.

`--verify-live` explicitly reads real data. Do not share its results. Reports, exports and screenshots may disclose usage patterns even with account names omitted. Use synthetic examples for issues and contributions.

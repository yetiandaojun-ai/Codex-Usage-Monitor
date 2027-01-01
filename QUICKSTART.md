# 快速上手 · Quick start

## 4.0 Beta 2.1 · Windows x64

[下载 ZIP](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v4.0.0-beta.2.1/Codex-Usage-4.0-beta2.1-win-x64.zip) · [预发布与 SHA256SUMS.txt](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1) · [使用和构建说明](v4/README.md)

1. 解压到新的可写文件夹，运行 `codex-usage.exe`。首次扫描需要一些时间，后续只核对变更。
2. 默认查看本机用量。需要查询账号时先登录官方 Codex，再到「设置」开启在线查额。
3. 在「会话用量」选择合并或分开统计子代理。点击会话查看每一轮的估算和覆盖范围。

Extract the beta into a separate writable folder and start `codex-usage.exe`. The UI is in Simplified Chinese. Online quota checks are optional. See the [English guide](README.en.md) for control names. Keep your stable installation and its data separate.

## Codex Usage Monitor 3.4.0

Windows x64 · 非 OpenAI 官方应用 · Independent community tool

[下载和校验文件 · Downloads and checksums](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0)

将独立版或轻量版完整解压，运行 **CodexUsageMonitor.exe**。可选简体中文或 English。

| 选择 / Choice | 会发生什么 / What happens |
| --- | --- |
| 进入演示 · Try demo | 内存模拟数据，无需登录。Generated data, no sign-in. |
| 仅查看本机历史 · Local history only | 读取已确认目录的记录并保存索引，不启动 Codex。Index logs in the approved folder without launching Codex. |
| 连接并同步 · Connect and sync | 另需确认可信的 `codex.exe` 完整路径，查询账号和额度可能联网。Also approve the full path to a trusted CLI. Account and quota checks may go online. |

**升级前**　从托盘退出旧版，备份整个 `%LOCALAPPDATA%\CodexUsageMonitor` 和自定义 `rates.json`。相同 `CODEX_HOME` 下，3.4.0 沿用 3.3.0 或 3.3.1 的档案。从 3.2.1 直接升级时，只有确认旧资料全部属于该目录才在首次设置时勾选导入。

**回退前**　旧版回写可能丢失并行额度窗口和月报来源信息。请勿交替运行新旧版。先退出新版并另存当前档案，再按[恢复步骤](docs/installation.md)还原升级前的完整备份。

**看额度**　若 5 小时窗口已用完，即使周额度有余，仍要等短窗口重置。换号或重启后请留意快照时间。到期后等待新读数时会暂停预测。**F5** 深度复查日志，历史模式下不会查询额度。出现读取错误时，已有统计可能过时。要启用同步，打开「偏好设置 → 常规 → 连接设置」。

**常用操作**　按 **Ctrl + M** 切换悬浮窗，单击托盘图标撤销鼠标穿透。**Ctrl + F** 搜索会话。在「额度变化」图中，**Esc** 先取消选点，再按一次返回。导出前核对账号、周期和时间范围。API 等值与剩余预测仅供参考。

Extract the entire Windows package, start **CodexUsageMonitor.exe** and choose a language.

**Upgrading**　Exit the old version from the tray. Back up all of `%LOCALAPPDATA%\CodexUsageMonitor` and any custom `rates.json`. For the same `CODEX_HOME`, 3.4.0 reuses a 3.3.0 or 3.3.1 profile. If upgrading directly from 3.2.1, opt in to import on first use only if all old records belong to this folder.

**Rolling back**　Older versions can lose concurrent quota windows and monthly source information when they save. Avoid alternating builds. Exit the new version, save a separate copy of its data and [restore the full pre-upgrade backup](docs/installation.md).

**Quota**　An exhausted five-hour window can still block use while weekly quota remains. Check snapshot times after a switch or restart. Forecasts pause at reset until a new reading arrives. **F5** rereads logs. In history mode it skips quota checks. Cached totals may be stale after read errors. Enable sync under **Settings → General → Connection settings**.

**Shortcuts**　Use **Ctrl + M** to toggle the floating window. Click the tray icon to cancel click-through. Press **Ctrl + F** to find a session. On the quota chart, **Esc** clears a selected point. Press it again to go back. Confirm the account, cycle and time range before exporting. API equivalents and forecasts are estimates.

[安装与排错 · Installation](docs/installation.md) · [隐私说明 · Privacy](docs/privacy.md) · [MIT](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.txt)

# Codex Usage Monitor 3.3.1

Windows x64 · 非 OpenAI 官方应用 · Independent community tool

本地候选版，尚未上传或发布。This local candidate has not been uploaded or published.

将独立版或轻量版完整解压，运行 **CodexUsageMonitor.exe**。可选简体中文或 English。

| 选择 / Choice | 会发生什么 / What happens |
| --- | --- |
| 进入演示 · Try demo | 内存模拟数据，无需登录。Generated data, no sign-in. |
| 仅查看本机历史 · Local history only | 读取已确认目录的记录并保存索引，不启动 Codex。Index logs in the approved folder without launching Codex. |
| 连接并同步 · Connect and sync | 另需确认可信的 `codex.exe` 完整路径，查询账号和额度可能联网。Also approve the full path to a trusted CLI. Account and quota checks may go online. |

**升级时**　先从托盘退出旧版并备份。相同 `CODEX_HOME` 下，3.3.1 直接沿用 3.3.0 档案。若从 3.2.1 直接升级，在首次启用目录时，只有确认旧资料全部属于该目录才勾选导入。切换语言会保留本次选择。

**看额度**　若 5 小时窗口已用完，即使周额度有余，仍要等短窗口重置。同步失败时请留意快照时间。**F5** 深度复查日志，历史模式下不会查询额度。出现读取错误时，已有统计可能过时。要启用同步，打开「偏好设置 → 常规 → 连接设置」。

**常用操作**　按 **Ctrl + M** 切换悬浮窗，单击托盘图标撤销鼠标穿透。**Ctrl + F** 搜索会话。在「额度变化」图中，**Esc** 先取消选点，再按一次返回。导出前核对账号、周期和时间范围。API 等值与剩余预测仅供参考。

Extract the entire Windows package, start **CodexUsageMonitor.exe** and choose a language.

**Upgrading**　Exit the old version from the tray and back up your data. For the same `CODEX_HOME`, 3.3.1 reuses the 3.3.0 profile. If upgrading directly from 3.2.1, opt in to import on first use only if all old records belong to this folder. Switching languages keeps your choice.

**Quota**　An exhausted five-hour window can still block use while weekly quota remains. Check snapshot times if sync fails. **F5** rereads logs. In history mode it skips quota checks. Cached totals may be stale after read errors. Enable sync under **Settings → General → Connection settings**.

**Shortcuts**　Use **Ctrl + M** to toggle the floating window. Click the tray icon to cancel click-through. Press **Ctrl + F** to find a session. On the quota chart, **Esc** clears a selected point. Press it again to go back. Confirm the account, cycle and time range before exporting. API equivalents and forecasts are estimates.

[安装与排错 · Installation](docs/installation.md) · [隐私说明 · Privacy](docs/privacy.md) · [MIT](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.txt)

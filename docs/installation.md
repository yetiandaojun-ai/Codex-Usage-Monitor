# 安装和排错 · Installation

## Windows x64

选择一种压缩包，解压整个文件夹，再运行 `CodexUsageMonitor.exe`。不要直接从压缩包内启动。

| 文件名结尾 | 环境 | 使用场景 |
| --- | --- | --- |
| `win-x64-portable.zip` | 自带 .NET 8 Windows Desktop Runtime | 不清楚电脑是否装过 .NET 时选这个 |
| `win-x64-lite.zip` | 需要 [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0) | 已有桌面运行时，想减少下载量 |

Extract the entire archive, then open **CodexUsageMonitor.exe**. Both builds target Windows x64. The portable build includes the runtime and can extract native libraries to a local .NET cache. The lite build needs the .NET 8 **Desktop Runtime**. Choose English or Simplified Chinese when the app first opens.

These builds are unsigned. Verify the source and the SHA-256 checksum before running a downloaded binary. A checksum supplied by the same distributor can detect transfer errors but does not establish the publisher’s identity.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\CodexUsageMonitor-3.2.1-win-x64-portable.zip
```

Compare the result with the matching entry in `SHA256SUMS`. To build from source, use the source repository's `CONTRIBUTING.md`.

## 第一次运行 · First launch

1. **Try demo** (进入演示) opens a sample workspace. You can also start it directly with `CodexUsageMonitor.exe --demo`. It uses in-memory fixtures and keeps settings for the current run only.
2. **Use local data** (启用本机数据) enables local session indexing and quota queries through the installed Codex CLI. Review the executable shown in the welcome dialog first. A separate API key is unnecessary. Account queries may contact the service through Codex.
3. Under **General** (常规), open **Connection settings** (连接设置) to review detection or choose a trusted `codex.exe`. **Auto-detect** (自动检测) returns to automatic discovery. The monitor does not install Codex or sign you in.

优先使用已确认的手动路径。自动检测会检查运行中的商店版客户端、常见安装位置、npm 原生程序目录，再检查 PATH 中的绝对本机目录。手动设置的路径失效时请重新选择。不要把脚本、下载目录里来源不明的同名程序或网络共享当作 CLI。

默认从 Windows 当前用户目录的 `.codex` 查找会话。使用自定义目录时，在启动前将环境变量 `CODEX_HOME` 设置为该目录的绝对路径。不要把它指向助手的安装目录。

## 设置 · Settings

| 分组 | 如何使用 |
| --- | --- |
| 外观 · Appearance | 只想放大文字时调字号。希望按钮、图标和间距一起变大时，调主界面缩放。悬浮窗大小仍单独设置。可调整字体、主题风格、配色和背景。 |
| 常规 · General | 开启「登录 Windows 时启动」后，当前用户下次登录时会启动助手。在同一位置关闭即可移除助手的启动项。 |
| 数据与汇率 · Data & rates | 在「汇率来源」选择价格表、手动或联网。联网每天自动尝试一次，也可点「立即更新」。 |
| 用量提醒 · Alerts | 设置剩余额度和金额阈值，按需调整异常消耗提醒。 |

Text size and interface zoom are independent. The main window can limit the effective zoom to fit the available space. Enlarge the window to give the interface more room. The floating window has its own scale. Choose a light or dark theme or follow Windows. The language can be changed while the app is running.

**Start at sign-in** is optional and applies to your current Windows account. If you move the executable, open **General** and choose **Update path**. Check Windows Startup Apps if the entry is registered but the monitor does not launch.

**Exchange rate** defaults to **Rate card** on a fresh install. You can use **Manual** or choose **Online** to check ECB reference rates once a day. **Refresh now** retries the request. On failure the monitor keeps the last cached or previously active rate. Only the CNY conversion changes. The demo shows a simulated rate.

## 常见情况 · Troubleshooting

| 现象 | 检查方法 |
| --- | --- |
| 提示缺少框架 | 安装 x64 的 .NET 8 **桌面**运行时，或改用 portable 包 |
| 未找到程序 | 打开 Codex，再点自动检测。只有 npm 启动脚本时，请选它所对应的原生 codex.exe |
| 已连接但没有用量 | 确认 CODEX_HOME 与实际客户端相同，查看是否已有本地会话和可识别的额度记录 |
| 额度未同步 | 确认已在 Codex 登录，检查网络与 CLI 是否支持 app-server，再按 F5。仍可查看已有的本机周期 |
| 未显示标题 | 默认采用匿名编号。主动开启本机标题后，数据库缺失或结构不兼容仍会回退匿名编号 |
| 无法点击悬浮窗 | 单击系统托盘中的助手图标撤销穿透，或使用托盘右键菜单 |
| 关闭后仍在运行 | 可能已启用收起到托盘。右键助手的托盘图标并选择退出 |
| 主界面缩放未达到设置值 | 当空间不足时，助手会调低实际缩放比例以保留主要控件。可先放大窗口，悬浮窗大小需单独设置 |
| 云母或亚克力效果不明显 | 原生材质需要 Windows 11 22H2 或更新版本并启用透明效果。系统效果不可用时显示主题渐变，高对比度模式使用纯色 |
| 登录后未启动 | 移动程序后，在「常规」中点「修复路径」。已注册时请检查 Windows 的启动应用设置 |
| 汇率未更新 | 检查「数据日」和网络连接后重试。获取失败会沿用缓存或原汇率。演示模式只显示模拟值 |

Windows controls the final appearance of Mica and Acrylic. Native effects require Windows 11 22H2 or later with transparency enabled. Unsupported configurations use a themed gradient. High contrast uses a solid background.

**升级与卸载**　卸载前先关闭「登录 Windows 时启动」。升级时先从托盘退出助手，把新版解压到独立目录，保留自定义的 `rates.json` 副本。3.2 沿用 3.1 开源版数据目录，不会自动迁移个人版 3.0 的设置。删除软件目录不会清除本机统计，清理方法见[隐私说明](privacy.md)。

**Updating or removing**　Disable **Start at sign-in** before uninstalling. To update, exit from the tray and extract a new copy into a separate folder. Version 3.2 reuses the 3.1 public build’s data directory. Keep a backup of your custom rates. See [Privacy](privacy.md) for the local data location and removal steps.

## 核对用量 · Checking totals

- 总 Token 为输入加输出，净 Token 为总量减缓存读取。缓存写入包含在非缓存输入中，按单独的写入费率计算。推理输出只统计一次。逐笔 CSV 保留原 16 列，并在最后增加缓存写入量和当次导出采用的美元兑人民币汇率。
- 日统计采用当地零点至次日零点的半开区间，夏令时切换日可能为 23 或 25 小时。月报按每个周期在该月内的末次有效快照统计，跨月周期可出现在两个月。缺少可靠归属时不推断账号。
- 本轮不足所选观察时长时，速度按本轮已过时间折算。额度已用比例明显回落后会重新取样。耗尽时间依据上次观测推算，过旧或不足的样本不会用于倒计时。未定价的部分不计入金额，已知金额旁的星号表示有未计价请求。
- 从旧版升级后首次建索引可能稍慢。F5 会复查日志。对于文件大小和修改时间均未改变的大文件，只抽查开头、中间和末尾，未覆盖位置的改写仍有可能漏检。

Total tokens include cached input. Net tokens subtract cache reads. Cache writes are a subset of uncached input, billed at the write rate. Reasoning is part of model output. The two appended request CSV columns show cache writes and the USD/CNY rate in effect at export time.

Local days follow actual midnight boundaries. Monthly summaries use the last observed reading for each cycle within the selected month. Recent rates use the elapsed part of a new cycle. Forecasts are based on the last observation and can pause after a drop in the used percentage or a stale reading. An asterisk means part of the amount is unpriced. The initial index rebuild may take longer after an upgrade. Manual refresh samples large files at the start, midpoint and end when size and modification time are unchanged.

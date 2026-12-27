# Codex Usage Monitor

[简体中文](README.md) · [Quick start](QUICKSTART.md) · [Installation](docs/installation.md) · [Privacy](docs/privacy.md) · [Contributing](CONTRIBUTING.md)

**[Download portable](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-portable.zip)** · [Download lite](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-lite.zip) · [SHA-256](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/SHA256SUMS) · [Release notes](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.2.1)

A Windows desktop dashboard for Codex. See quota remaining, inspect which projects use the most tokens, and compare estimated API costs across tasks. **Independent community software.** Switch between English and Simplified Chinese at first launch or in settings.

**3.2.1** · Windows x64 · .NET 8 WPF · [MIT](LICENSE)

![Dashboard with a quota gauge, time series, cost breakdown and synthetic usage](docs/images/overview-en.png)

## Try it without an account

Extract the complete Windows archive. Start **CodexUsageMonitor.exe** and select **Try demo** (进入演示), or launch from PowerShell.

```powershell
.\CodexUsageMonitor.exe --demo
```

The demo generates 11 quota periods, 352 sessions and 10,648 requests in memory. All screenshots on this page use this [synthetic workspace](samples/README.md). No login or API key is needed for the demo.

| Package | When to use it |
| --- | --- |
| [`CodexUsageMonitor-3.2.1-win-x64-portable.zip`](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-portable.zip) | Includes the runtime. Start here on a new PC. |
| [`CodexUsageMonitor-3.2.1-win-x64-lite.zip`](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-lite.zip) | Smaller download for PCs with the x64 .NET 8 Desktop Runtime. |

Source checkouts do not include binaries. Both archives and their SHA-256 checksums can be built locally.

## Make the dashboard yours

- **[Appearance](docs/images/appearance.png)** lets you choose a font, change text size independently of window zoom, and adjust the accent color and theme style. Pick light, dark or the Windows setting. Mica and Acrylic use Windows 11 system materials when available, with a theme-colored fallback.
- **General** includes optional startup when you sign in to Windows. It applies only to your Windows account.
- **[Data & rates](docs/images/rates.png)** lets you use the bundled rate card, enter a USD/CNY rate or opt into a daily ECB reference-rate check. Only the CNY equivalents change.
- **Alerts** groups low-quota, spending and unusual-usage reminders.

Sign-in startup and online exchange rates are off by default. The demo leaves Windows startup settings untouched and simulates the exchange rate offline.

## What the numbers mean

- **Quota** comes from the signed-in Codex client. The other account cards show their last observed state. The app never switches accounts or spends reset credits.
- **Token totals** include cached reads. Net tokens remove cached input. Reasoning is already part of model output. Filter by day, cycle, session, model, speed or project.
- **API equivalents** use the editable [rate card](src/rates.json). They are estimates of comparable API usage. Subscription charges and account limits can follow different rules.
- **Forecasts** use recent observed changes. Select a 15-minute, one-hour or three-hour window. Sparse data, other devices and changes in workload can affect the estimate.
- **Reports** compare projects, speed tiers and named tasks. Monthly summaries can outlast the rolling request history. You can enter actual subscription spending to compare it with the API equivalent.

[Multiple accounts](docs/images/accounts.png) · [Quota history](docs/images/monitor.png) · [Project costs](docs/images/projects.png) · [Monthly report](docs/images/monthly.png) · [Task comparison](docs/images/jobs.png)

## Keep an eye on a long task

Press **Ctrl + M** to toggle the floating window. Choose a live view, a single line or several accounts. You can adjust scale, opacity, edge docking and full-screen behavior. Clicking the tray icon restores mouse input after click-through.

| Live | Accounts |
| --- | --- |
| ![Simulated live rates and balance](docs/images/mini.png) | ![Three simulated accounts](docs/images/mini-accounts.png) |

![Compact floating window](docs/images/compact.png)

## Local data and permissions

The first-run dialog shows which Codex executable was detected. Choose **Use local data** (启用本机数据) to connect. The monitor reads local usage events and asks the installed CLI for account information and rate limits. **The CLI can use the network.** Session titles are opt-in. Usage exports can reveal activity patterns even without names. Review [data handling](docs/privacy.md) before sharing anything.

The app targets native Windows x64 installations of Codex. CLI responses and log formats may vary across versions. Check [troubleshooting](docs/installation.md) if you see missing records.

## Build and verify

On Windows x64 with PowerShell 7 and the .NET SDK selected by [global.json](global.json), run the following from the repository root.

```powershell
pwsh -NoProfile -File ./scripts/build.ps1
pwsh -NoProfile -File ./scripts/test.ps1 -NoBuild -IncludePreview
pwsh -NoProfile -File ./scripts/package.ps1
```

Package restore and auditing can use NuGet. The test executable uses synthetic inputs. A desktop session is needed for WPF previews. The ZIPs appear under `artifacts/release/`. See [CONTRIBUTING](CONTRIBUTING.md) for the test contract and how to reproduce the build.

[Changes](CHANGELOG.md) · [Security reporting](SECURITY.md) · [Third-party notices](THIRD-PARTY-NOTICES.txt)

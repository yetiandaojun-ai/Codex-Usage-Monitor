# Codex Usage Monitor

[简体中文](README.md) · [Quick start](QUICKSTART.md) · [Installation](docs/installation.md) · [Privacy](docs/privacy.md) · [Contributing](CONTRIBUTING.md)

A Windows desktop dashboard for Codex. See quota remaining, inspect which projects use the most tokens, and compare estimated API costs across tasks. **Independent community software.** Switch between English and Simplified Chinese at first launch or in settings.

**3.3.0 local release candidate** · Windows x64 · .NET 8 WPF · [MIT](LICENSE)

This guide describes the unpublished 3.3.0 build. See the [latest public release](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/latest) for available downloads and checksums. Read the [upgrade notes](CHANGELOG.md) before importing existing data.

![Dashboard with a quota gauge, time series, cost breakdown and synthetic usage](docs/images/overview-en.png)

## Try it without an account

Extract the complete Windows archive. Start **CodexUsageMonitor.exe** and select **Try demo** (进入演示), or launch from PowerShell.

```powershell
.\CodexUsageMonitor.exe --demo
```

The demo generates 11 quota periods, 352 sessions and 10,648 requests in memory. All screenshots on this page use this [synthetic workspace](samples/README.md). No login or API key is needed for the demo.

| Package | When to use it |
| --- | --- |
| `…-win-x64-portable.zip` | Includes the runtime. Start here on a new PC. |
| `…-win-x64-lite.zip` | Smaller download for PCs with the x64 .NET 8 Desktop Runtime. |

The source ZIP requires a build. Press **F5** in a local profile to reread plain and compressed logs from the beginning. Large profiles can take a while.

## Make the dashboard yours

- **[Appearance](docs/images/appearance.png)** lets you choose a font, change text size independently of window zoom, and adjust the accent color and theme style. Pick light, dark or the Windows setting. Mica and Acrylic use Windows 11 system materials when available, with a theme-colored fallback.
- **General** includes optional startup when you sign in to Windows. It applies only to your Windows account.
- **[Data & rates](docs/images/rates.png)** lets you use the bundled rate card, enter a USD/CNY rate or opt into a daily ECB reference-rate check. Only the CNY equivalents change.
- **Alerts** groups low-quota, spending and unusual-usage reminders.

Sign-in startup and online exchange rates are off by default. The demo leaves Windows startup settings untouched and simulates the exchange rate offline.

## What the numbers mean

- **Quota** comes from the signed-in Codex client and can include usage on other devices. A short window can run out while the weekly balance is positive. When identity is uncertain, confirmed accounts keep their last known readings. The app never switches accounts or spends reset credits.
- **Attribution** uses deduplicated responses. Conflicting periods pause affected account totals and exports. Resolve the conflict and reopen the view if a save is cancelled.
- **Token totals** include cached reads. Net tokens remove cached input. Reasoning is already part of model output. Filter by day, cycle, session, model, speed or project.
- **API equivalents** use the editable [rate card](src/rates.json) and exclude unpriced requests. Speed multipliers on the rate card cannot tell you how much subscription quota you spent.
- **Forecasts** use recent observed changes. Select a 15-minute, one-hour or three-hour window. Sparse data, other devices and changes in workload can affect the estimate.
- **Reports** compare projects, speed tiers and named tasks. Request history spans 30 days. Monthly summaries retain up to 24 calendar months in the archive’s time zone. You can enter actual subscription spending to compare it with the API equivalent.

[Multiple accounts](docs/images/accounts.png) · [Quota history](docs/images/monitor.png) · [Project costs](docs/images/projects.png) · [Monthly report](docs/images/monthly.png) · [Task comparison](docs/images/jobs.png)

## Keep an eye on a long task

Press **Ctrl + M** to toggle the floating window. Choose a live view, a single line or several accounts. You can adjust scale, opacity, edge docking and full-screen behavior. Clicking the tray icon restores mouse input after click-through.

| Live | Accounts |
| --- | --- |
| ![Simulated live rates and balance](docs/images/mini.png) | ![Three simulated accounts](docs/images/mini-accounts.png) |

![Compact floating window](docs/images/compact.png)

## Local data and permissions

Review the data folder on first launch. Each `CODEX_HOME` has its own consent, settings, account ledger and reports. Import a previous profile only if all its records belong to this folder. The index is rebuilt from available logs.

**Local history only** reads and indexes logs without launching Codex. For **Connect and sync**, also confirm the full path to a trusted `codex.exe`. If it moves, review the new path under **General → Connection settings**. **The CLI can use the network.** Session titles are opt-in. Review [data handling](docs/privacy.md) before sharing anything.

The app targets native Windows x64 installations of Codex. CLI responses and log formats may vary across versions. Check [troubleshooting](docs/installation.md) if you see missing records.

## Build and verify

On Windows x64 with PowerShell 7 and the .NET SDK selected by [global.json](global.json), run the following from the repository root.

```powershell
pwsh -NoProfile -File ./scripts/build.ps1
pwsh -NoProfile -File ./scripts/test.ps1 -NoBuild -IncludePreview
```

Restore and auditing can contact NuGet. Add `-Offline` for a cached build. The tests use synthetic inputs. WPF previews need a desktop session. Packaging from a clean, locally tagged checkout produces source, portable and lite ZIPs plus `SHA256SUMS`. See [CONTRIBUTING](CONTRIBUTING.md) for the test and packaging commands.

[Changes](CHANGELOG.md) · [Security reporting](SECURITY.md) · [Third-party notices](THIRD-PARTY-NOTICES.txt)

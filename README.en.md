# Codex Usage Monitor

[简体中文](README.md) · [Quick start](QUICKSTART.md) · [Installation](docs/installation.md) · [Privacy](docs/privacy.md) · [Contributing](CONTRIBUTING.md)

A Windows desktop dashboard for Codex. See quota remaining, inspect which projects use the most tokens, and compare estimated API costs across tasks. **Independent community software.** Switch between English and Simplified Chinese at first launch or in settings.

**3.4.0** · Windows x64 · .NET 8 WPF · [MIT](LICENSE)

[Portable (includes .NET)](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.4.0/CodexUsageMonitor-3.4.0-win-x64-portable.zip) · [Lite](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.4.0/CodexUsageMonitor-3.4.0-win-x64-lite.zip) · [All downloads & checksums](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0) · [Changes](CHANGELOG.md)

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

The source ZIP requires a build. Before upgrading, exit the old version from the tray and back up the entire `%LOCALAPPDATA%\CodexUsageMonitor` folder and any custom `rates.json`. For the same `CODEX_HOME`, 3.4.0 reuses a 3.3.0 or 3.3.1 profile. When upgrading directly from 3.2.1, opt in to import at first setup only if all the records belong to that folder.

**Rolling back**　Version 3.4.0 stores concurrent quota windows and tracks which sources contributed to monthly reports. Older builds can discard this information when saving. Avoid alternating versions on a shared profile. [Restore the complete pre-upgrade backup](docs/installation.md) before returning to an older build.

## Read the quota windows

An account can have both a short limit and a weekly limit. If **0% remains in the five-hour window and 42% remains for the week**, the short limit still applies until it resets. Each percentage has its own scale. Check the window name next to a forecast or reset time.

Open **Quota tracker** to see the windows separately. Saved short-window limits still apply after a failed sync, an account switch or a restart while the readings remain valid. In sync mode either reset triggers a refresh. Until the new reading arrives, both windows pause the affected forecasts and the account total omits the pending estimate. **Local history only** skips account queries even on **F5**. Open **Connection settings** to enable sync.

## Make the dashboard yours

- **[Appearance](docs/images/appearance.png)** lets you choose a font, change text size independently of window zoom, and adjust the accent color and theme style. Pick light, dark or the Windows setting. Mica and Acrylic use Windows 11 system materials when available, with a theme-colored fallback.
- **General** includes optional startup when you sign in to Windows. It applies only to your Windows account.
- **[Data & rates](docs/images/rates.png)** lets you use the bundled rate card, enter a USD/CNY rate or opt into a daily ECB reference-rate check. Only the CNY equivalents change.
- **Alerts** groups low-quota, spending and unusual-usage reminders.

Sign-in startup and online exchange rates are off by default. The demo leaves Windows startup settings untouched and simulates the exchange rate offline.

## What the numbers mean

- **Quota** comes from the signed-in Codex client and can include usage on other devices. While sign-in is pending or identity is unavailable, an earlier account snapshot cannot confirm the current balance. The app never switches accounts or spends reset credits.
- **Attribution** counts identical responses once. Conflicting token counts for a single response or multiple possible owners leave a request unresolved. A missing plan can still match a unique owner. Affected account and task exports pause while ownership is uncertain.
- **Exports** use the selected account, cycle and time range. When you open a session from **Daily usage** and move on to **Costs**, the app restores your earlier cycle. If a background update invalidates a report, reopen it before exporting again.
- **F5** rereads plain and compressed logs from the beginning. Large profiles can take a while. If the status bar reports a read failure, cached totals may be out of date.
- **Token totals** include cached reads. Net tokens remove cached input. Cache writes count as uncached input. Reasoning is already part of model output. Filter by day, cycle, session, model, speed or project.
- **API equivalents** use the editable [rate card](src/rates.json) per request. An unknown model, invalid speed or missing price leaves the tokens visible but the cost out of the subtotal. API estimates do not measure subscription charges or quota spent.
- **Forecasts** use recent observed changes. Select a 15-minute, one-hour or three-hour window. Sparse data, other devices and changes in workload can affect the estimate.
- **Reports** compare projects, speed tiers and named tasks. Request history spans 30 days. Monthly summaries retain up to 24 calendar months in the archive’s time zone. If a previously used log folder or quota history becomes unavailable, check the warning before relying on retained totals. You can enter actual subscription spending to compare it with the API equivalent.

[Multiple accounts](docs/images/accounts.png) · [Quota history](docs/images/monitor.png) · [Project costs](docs/images/projects.png) · [Monthly report](docs/images/monthly.png) · [Task comparison](docs/images/jobs.png)

## Keep an eye on a long task

Press **Ctrl + M** to toggle the floating window. Choose a live view, a single line or several accounts. You can adjust scale, opacity, edge docking and full-screen behavior. Clicking the tray icon restores mouse input after click-through.

In history mode you can switch between a compact view and account snapshots. Live metrics pause until you reconnect, when the app restores your sync preferences. Main and floating windows scale separately. If the dashboard fits itself to a small window, enlarge the window to restore your chosen zoom.

| Live | Accounts |
| --- | --- |
| ![Simulated live rates and balance](docs/images/mini.png) | ![Three simulated accounts](docs/images/mini-accounts.png) |

![Compact floating window](docs/images/compact.png)

## Local data and permissions

Review the data folder on first launch. Each `CODEX_HOME` has its own consent, settings, account ledger and reports. Import a 3.2.1 profile only if all its records belong to this folder. Import keeps the originals and rebuilds the index from available logs.

**Local history only** reads and indexes logs without launching Codex. For **Connect and sync**, also confirm the full path to a trusted `codex.exe`. If it moves, review the new path under **General → Connection settings**. **The CLI can use the network.** Session titles are opt-in. Review [data handling](docs/privacy.md) before sharing anything.

The app targets native Windows x64 installations of Codex. CLI responses and log formats may vary across versions. Check [troubleshooting](docs/installation.md) if you see missing records.

## Build and verify

On Windows x64 with PowerShell 7 and the .NET SDK selected by [global.json](global.json), run the following from the repository root.

```powershell
pwsh -NoProfile -File ./scripts/build.ps1
pwsh -NoProfile -File ./scripts/test.ps1 -NoBuild -IncludePreview
```

Restore and auditing can contact NuGet. Add `-Offline` for a cached build that skips the online audit. The tests use synthetic inputs. WPF previews need a desktop session. Packaging from a clean, locally tagged checkout places the verified source, portable and lite ZIPs plus `SHA256SUMS` in `artifacts/release/v3.4.0/`. See [CONTRIBUTING](CONTRIBUTING.md) for the test and packaging commands.

[Changes](CHANGELOG.md) · [Security reporting](SECURITY.md) · [Third-party notices](THIRD-PARTY-NOTICES.txt)

# Codex Usage Monitor

[简体中文](README.md) · [Quick start](QUICKSTART.md) · [Installation](docs/installation.md) · [Privacy](docs/privacy.md) · [Changelog](CHANGELOG.md)

A Windows desktop monitor for Codex quota, reset times, token counts, cache hits, and estimated API costs. Find the conversations that used the most quota and check whether your current pace is likely to last until reset.

**[Download 4.0 Beta 2.1 for Windows x64](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v4.0.0-beta.2.1/Codex-Usage-4.0-beta2.1-win-x64.zip)** · [Pre-release notes and checksums](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1) · [Stable 3.4.0](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0)

![Usage overview with synthetic data. The beta UI is in Simplified Chinese.](docs/images/v4-light.png)

*All screenshots use synthetic data. An independent community project, unaffiliated with OpenAI.*

## Which version should I use?

| Version | Highlights | Executable |
| --- | --- | --- |
| [4.0 Beta 2.1](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1) | Native Rust app with per-session attribution, subagent grouping and separate weekly and five-hour forecasts. Simplified Chinese UI | `codex-usage.exe` |
| [3.4.0 stable](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0) | English and Simplified Chinese, account management, task metering and exports. Portable and lite downloads | `CodexUsageMonitor.exe` |

Extract the beta into its own writable folder. Keep your existing 3.x installation and data. The beta builds a separate index from available local logs.

## Getting started with 4.0

1. Extract the Windows ZIP and run `codex-usage.exe`. Local history is available by default. After initial indexing, the app shows saved results while it checks for changes. Press **F5** to refresh.
2. To check your signed-in account's limits, enable **设置 → 在线查额** in the app. It uses the installed official Codex client. The bar shows the amount remaining. Each available limit has its own reset time.
3. Open **会话用量** and select **额度从高到低** to rank sessions by estimated consumption. **合并子代理** groups explicitly linked subagents with their parent. **单独统计** shows them separately.

![Session list with estimated quota use and API-equivalent costs](docs/images/v4-sessions.png)

[Session details](docs/images/v4-session-detail.png) show the covered requests and each reset period. [Forecasts](docs/images/v4-forecast.png) show the sample behind each estimate. The [mini window](docs/images/v4-mini-blocked.png) prioritizes an exhausted limit.

## Interpreting the numbers

Online quota is account-specific. Local totals can span accounts. Net tokens exclude cache reads, and output already includes reasoning. Cost estimates use a bundled reference price list. Check your provider's bill for actual charges.

Session quota shares are estimates. If two sessions have equal weight during a one-point rise in weekly usage, each gets an estimated half point. The app weights by estimated API cost, falling back to tokens for intervals with missing prices. Totals across reset periods can exceed 100%. A dash indicates insufficient evidence. Activity on other devices can affect the estimate.

The beta starts in local-only mode. Session titles and parent links are read on demand. Keep the unencrypted `data` folder, original logs, account files and screenshots with personal details private.

[4.0 build and usage notes](v4/README.md) · [3.4.0 guide](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/blob/v3.4.0/README.en.md) · [Contributing](CONTRIBUTING.md) · [Report a bug](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/issues/new/choose) · [MIT license](LICENSE)

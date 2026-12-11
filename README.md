# Antigravity Profile Switcher

> A modified fork of [poachersbz/antigravity-switcher](https://github.com/poachersbz/antigravity-switcher), reworked to follow Google's stated policy: one account at a time, manual switching only, no automatic rotation, no account pooling, and no CDP/skin injection into Antigravity. See [Usage policy](#usage-policy).

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows 11](https://img.shields.io/badge/Platform-Windows%2011%20(x64)-0078D6.svg)]()
[![.NET: 8.0](https://img.shields.io/badge/.NET-8.0-512BD4.svg)]()

A native Windows 11 desktop app and System Tray manager for switching between multiple isolated **Google Antigravity** accounts—with optional **shared chat history & skills** and live **5-hour / 24-hour usage tracking**.

---

## Features

- **Manual Per-Account Switching**: Pick the account you want and click `Switch`. The switcher gracefully closes the active Antigravity instance (and cleans up orphan sidecar processes), then launches or focuses the account you chose.
- **Shared Chats & Skills Mode (Optional per Account)**: Uses native NTFS directory junctions to link `.gemini/antigravity`, `config`, and `skills` to your primary profile so you keep your conversation history, rules, and skills when switching accounts—while keeping OAuth tokens and browser sessions strictly isolated.
- **Live Usage Tracker**: Shows Google's two quota groups (Claude/GPT and Gemini), each with its fixed 5-hour and weekly window and reset time, plus 24-hour token/turn usage, context budget, cache hit rate, and plan badges (`Pro` / `Ultra`) per account. For most accounts the numbers are estimates computed from Antigravity's local logs on this PC (token cost per window, with limits calibrated against official readings; a response whose model is unknown or missing is counted as Gemini, so Gemini bars may read a little high). Each account can also show Google's own numbers: in the account's ⋯ menu, "Connect official quota" opens the official `agy login --no-browser` in a console window, where you sign in with that account (agy keeps that sign-in in the account's own profile folder, not in Windows' global sign-in). After that the app runs `agy login --status` and `agy usage --json` inside that folder: every 5 minutes for the active account, and for the other accounts only when the window is opened or refreshed, at most once per 30 minutes each, one agy process at a time. If agy reports a different account than the one in the account's name or note, the reading is discarded and the row says so. The setting "Read quota with official agy" is on by default; off means agy is never started except when you click Connect. The app itself makes no network calls and never reads tokens or credentials.
- **Light & Dark Themes, 中文 / English**: Follows the Windows theme and display language by default; both can be switched from the title bar and are remembered.
- **Native Windows 11 Window + System Tray**: Resizable from every edge, maximize/restore (button or double-click the title bar, Win+↑ snap), live process detection, and quick switching directly from the Windows System Tray. Fonts (Fraunces, Geist; SIL OFL) are bundled, so nothing is loaded from the network.
- **100% Non-Invasive**: Relies strictly on standard `--user-data-dir` and isolated `USERPROFILE` / `APPDATA` / `LOCALAPPDATA` environment variables. Never patches binaries, never touches internal SQLite databases, and never reads or parses OAuth token contents.

---

## Usage policy

This tool is for manually switching between Google Antigravity accounts that you personally own. Only one account runs at a time: switching to an account closes the others first. You choose which account to open; it does not rotate accounts automatically, skip accounts that hit a usage limit, or pool accounts.

Google has said publicly that signing in and out of multiple accounts you own is fine, but that tools offering account pooling are explicitly not allowed ([Rody Davis on X](https://x.com/rodydavis/status/2130545189320368373)). Please follow Google's terms when you use this tool.

---

## Requirements

- **Windows 10 / 11 (x64)**
- **Google Antigravity** installed
- **Microsoft Edge WebView2 Runtime** (pre-installed on Windows 11)
- **.NET 8 SDK** (only required if building from source)

---

## Quick Start

### Option 1: Download a Prebuilt Release

Download the latest portable `.zip` from the [Releases](../../releases) page, extract it anywhere, and run `AntigravitySwitcher.exe`.

### Option 2: Build from Source

```powershell
git clone https://github.com/next1foreal-dotcom/antigravity-profile-switcher.git
cd antigravity-profile-switcher

# Run unit tests
dotnet test

# Build and run the desktop app
dotnet run --project src/AntigravitySwitcher.App -c Release
```

To publish a self-contained single-folder build:

```powershell
dotnet publish src/AntigravitySwitcher.App/AntigravitySwitcher.App.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -o publish/win-x64
```

---

## Where Profiles & Config Are Stored

- **Config & Usage Ledger**: `%LOCALAPPDATA%\AntigravitySwitcher\`
  - `switcher-config.json`
  - `usage-ledger.json`
- **Isolated Account Vaults**: `%LOCALAPPDATA%\AntigravitySwitcher\Profiles\`
  - *(Backward compatibility: if `C:\AntigravityProfiles` already exists on your machine, it is automatically detected and used.)*

---

## Architecture

```text
AntigravitySwitcher.sln
├── src/
│   ├── AntigravitySwitcher.Core/   # Profile discovery, switching engine, usage tracker, junction linker
│   └── AntigravitySwitcher.App/    # WPF + WebView2 UI, Windows 11 DWM interop, WMI process controller, Tray
├── tests/
│   └── AntigravitySwitcher.Tests/  # xUnit test suite (purely mocked IProcessController)
└── scripts/
    └── generate_icon.py            # Multi-resolution .ico generator
```

---

## Security & Privacy

- OAuth tokens (`jetski-standalone-oauth-token`), browser cookies, and `UserData` directories are **strictly isolated per profile** and never copied between accounts.
- Authentication status is checked via `File.Exists` only—token contents are never read, parsed, or transmitted.
- All data stays 100% local on your machine.

---

## License

MIT — see [LICENSE](LICENSE) for details.

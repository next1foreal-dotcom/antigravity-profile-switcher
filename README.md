# Antigravity Switcher

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows 11](https://img.shields.io/badge/Platform-Windows%2011%20(x64)-0078D6.svg)]()
[![.NET: 8.0](https://img.shields.io/badge/.NET-8.0-512BD4.svg)]()

A native Windows 11 desktop app and System Tray manager for running and switching between multiple isolated **Google Antigravity** accounts—with optional **shared chat history & skills**, live **5-hour / 24-hour usage & cooldown tracking**, and one-click smart rotation.

---

## Features

- **One-Click Smart Rotation (`Switch to Next`)**: Gracefully closes the active Antigravity instance (and cleans up orphan sidecar processes), skips accounts currently on a 5-hour cooldown, and launches or focuses the next ready account.
- **Side-by-Side Parallel Execution**: Launch multiple isolated Google Antigravity accounts simultaneously in separate windows whenever you want parallel workflows.
- **Shared Chats & Skills Mode (Optional per Account)**: Uses native NTFS directory junctions to link `.gemini/antigravity`, `config`, and `skills` to your primary profile so you keep your conversation history, rules, and skills when switching accounts—while keeping OAuth tokens and browser sessions strictly isolated.
- **Live Usage & Cooldown Tracker**: Monitors 5-hour and 24-hour token/turn usage, context budget, cache hit rate, plan badges (`Pro` / `Ultra`), and a 5-hour cooldown timer per account.
- **Native Windows 11 UI + System Tray**: Custom dark acrylic/rounded DWM chrome, live process detection, and quick switching directly from the Windows System Tray.
- **100% Non-Invasive**: Relies strictly on standard `--user-data-dir` and isolated `USERPROFILE` / `APPDATA` / `LOCALAPPDATA` environment variables. Never patches binaries, never touches internal SQLite databases, and never reads or parses OAuth token contents.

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
git clone https://github.com/poachersbz/antigravity-switcher.git
cd antigravity-switcher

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
│   ├── AntigravitySwitcher.Core/   # Profile discovery, rotation engine, usage tracker, junction linker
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

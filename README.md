# GeminiQuotaOverlay

English | [简体中文](README.zh-CN.md)

A lightweight, zero-injection, zero-focus-stealing Windows quota overlay built for the official Google Gemini desktop client (`Gemini.exe`).

GeminiQuotaOverlay attaches a compact 5-hour / 7-day usage micro-pill directly onto the official Gemini window via Win32 window tracking and displays detailed remaining quota, local reset timestamps, and live countdowns on hover—without modifying or injecting code into `Gemini.exe`.

---

## Download

Prebuilt portable packages are published on [GitHub Releases](https://github.com/yang-yusong/gemini-quota-overlay/releases/latest):

| Package | Size | Runtime Requirement | Recommended For |
| --- | --- | --- | --- |
| `GeminiQuotaOverlay-<version>-win-x64-standalone.zip` | ~73 MB | None (bundles .NET 10 runtime; uses system Edge WebView2) | **Recommended** — self-contained portable build; unzip and double-click `GeminiQuotaOverlay.exe` |
| `GeminiQuotaOverlay-<version>-win-x64-framework-dependent.zip` | ~0.5 MB (~537 KB zip; ~1.5 MB extracted) | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) + Edge WebView2 | Users who already have .NET 10 Desktop Runtime installed |

### Verify Download Integrity (`SHA256SUMS.txt`)

Download `SHA256SUMS.txt` alongside the zip archive and verify in PowerShell:

```powershell
Get-FileHash .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

Confirm the lowercase SHA-256 hex digest matches the corresponding entry in `SHA256SUMS.txt`.

### System Requirements

- Windows 10 / Windows 11 (x64)
- Microsoft Edge WebView2 Runtime (preinstalled on Windows 11 and modern Windows 10)
- Official Google Gemini desktop client (`Gemini.exe`)

---

## Preview

| Light Theme | Dark Theme |
| :---: | :---: |
| ![GeminiQuotaOverlay Light Theme](docs/assets/preview-light.png) | ![GeminiQuotaOverlay Dark Theme](docs/assets/preview-dark.png) |

---

## Features & Interactions

- **Zero-Injection & Zero-Focus-Stealing Overlay**: Tracks `Gemini.exe` externally using `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` and `WM_MOUSEACTIVATE -> MA_NOACTIVATE`, keeping keyboard focus inside Gemini at all times.
- **5h / 7d Dual-Pool Micro-Pill & Hover Detail Card**:
  - Compact 111×34 DIP pill displaying remaining percentages and color-coded bars (>35% healthy, 15%–35% low, <15% critical).
  - Hovering for 150 ms reveals a bottom-anchored detail card with local reset timestamps, 1-second live countdowns, and an extra-usage active badge when `if_extra_usage_enabled` remaining quota is detected.
  - Smooth 180 ms / 150 ms banner drawer expansion inside a fixed-bottom envelope prevents vertical jitter during refresh or warning states.
- **Click Refresh & Cooldown**: Click the refresh button on the detail card (10-second manual refresh cooldown) or trigger refresh from the pill/tray context menu.
- **Position Adjustment (`Alt + Left-Click`)**: Hold `Alt` and drag with the left mouse button to reposition the pill relative to Gemini's bottom-left corner with per-monitor DPI scaling. Coordinates are saved to `overlay-config.json`; use **Reset Default Position** in the context/tray menu anytime.
- **Themes**: Supports **Follow System** (tracks Windows `AppsUseLightTheme`), **Light**, and **Dark** themes.
- **System Tray & Context Menu**:
  - Left double-click on the tray icon toggles pill visibility (or opens the Google sign-in window if login is required).
  - Right-click menu on both the pill and tray icon provides manual refresh, show/hide toggle, theme switching, Google login/re-login, position reset, opt-in startup toggle (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`), and clean exit.
- **Resource-Conscious Isolated WebView2 Engine**:
  - Stores browser session data solely inside an isolated `data/webview2` profile while preserving the native WebView2 User-Agent.
  - Suspends WebView2 after quota fetches and releases the hidden WebView2 controller/environment if Gemini remains in the background for 5 minutes or exits for 5 seconds.
  - Automatically catches up after system sleep/resume (4-second delayed probe) and window reset boundaries.
- **Tiered PID-Scoped WinEventHook**: Hooks only global `EVENT_SYSTEM_FOREGROUND` during standby; attaches move/size/minimize/hide/destroy hooks exclusively to the active `Gemini.exe` PID when attached.
- **Multi-Account Support**: Automatically detects and persists `/u/N/usage` Google account slots upon login.
- **Portable `data/` Path Resolution**:
  1. `<AppDir>\data` if it already exists and is writable;
  2. `<AppDir>\..\data` if it already exists and is writable (supports running from `release\` while sharing repo-root `data\`);
  3. Create `<AppDir>\data` if `<AppDir>` is writable;
  4. Fallback to `%LOCALAPPDATA%\GeminiQuotaOverlay\data`.

---

## Build from Source & Packaging

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on Windows x64

### Build Solution

```powershell
dotnet build GeminiQuotaOverlay.sln -c Release
```

### Local Development Publish & Restart

Stops any running `GeminiQuotaOverlay.exe` (never touches `Gemini.exe`), publishes a framework-dependent `win-x64` build to `release\`, and launches it detached:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish-local.ps1
```

### Package Dual Release Archives

Produces both `standalone` and `framework-dependent` win-x64 zip packages along with `SHA256SUMS.txt` under `dist\`:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Version v1.0.0
```

See [docs/architecture.md](docs/architecture.md) for module responsibilities and design details.

---

## Privacy, SmartScreen & Disclaimer

- **Local-Only Data & Zero Telemetry**: Session cookies and overlay preferences remain strictly inside your local `data/` directory. No analytics, crash dumps, or third-party endpoints are contacted—network requests are limited to `gemini.google.com` and `accounts.google.com`. See [SECURITY.md](SECURITY.md) for full details.
- **No Process Injection**: GeminiQuotaOverlay never patches, hooks inside, or injects DLLs into `Gemini.exe`.
- **Windows SmartScreen Notice**: Prebuilt executables are not signed with a commercial Authenticode code-signing certificate, so Windows Defender SmartScreen may display an "Unknown publisher" prompt on first launch. You can verify package integrity via `SHA256SUMS.txt` or inspect and build the binary yourself directly from source.
- **Disclaimer**: This is an independent open-source project and is not affiliated with, endorsed by, or sponsored by Google LLC. "Google" and "Gemini" are trademarks of Google LLC.

---

## License

Licensed under the [MIT License](LICENSE).

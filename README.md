# GeminiQuotaOverlay

English | [简体中文](README.zh-CN.md)

A lightweight, zero-injection, zero-focus-stealing Windows quota overlay for the official Google Gemini desktop client (`Gemini.exe`).

GeminiQuotaOverlay attaches a compact 5-hour / 7-day micro-pill directly onto the official Gemini window via external Win32 tracking, reveals detailed reset times and countdowns on hover, and polls usage through a DPAPI-backed `HttpClient` fast path with **0 resident WebView2 browser processes**.

<p align="center">
  <img src="docs/assets/preview-demo.png" alt="GeminiQuotaOverlay live hover and refresh demo" width="384" />
</p>

| Light Theme | Dark Theme |
| :---: | :---: |
| ![GeminiQuotaOverlay Light Theme](docs/assets/preview-light.png) | ![GeminiQuotaOverlay Dark Theme](docs/assets/preview-dark.png) |

---

## Why GeminiQuotaOverlay?

| Approach | Zero Injection / Official Updates Safe | Resident Memory Overhead | Transparency & Supply-Chain Trust | Setup & Daily Friction |
| --- | :---: | :---: | :---: | :---: |
| **GeminiQuotaOverlay (This Project)** | Yes — external Win32 tracking, never touches `Gemini.exe` | **~127 MB total, 0 resident WebView2** (~72% lower total RAM vs WebView2-resident polling) | **100% open source + `SHA256SUMS.txt` + GitHub SLSA Build Provenance** | One-time login or Scoop install; auto-attaches & auto-syncs cookies |
| `app.asar` Injection / Patch | No — breaks signature, fails under newer Electron Fuses, wiped on every official update | Low (in-process) | Modifies official binary | Must re-patch after every Gemini update |
| Closed-Source Desktop Widgets | Varies | High if Electron/WebView2 stays resident | Closed source — high trust barrier for Google login | Manual updates, opaque telemetry |
| Manual Cookie Export / Browser Extension | Yes | Requires keeping a browser tab/extension running | Varies | Cookies expire manually; detached from `Gemini.exe` |

---

## Download & Install

### Option 1: Scoop One-Line Install & Auto-Upgrade (Recommended for Power Users)

```powershell
scoop bucket add gemini-quota-overlay https://github.com/yang-yusong/gemini-quota-overlay
scoop install gemini-quota-overlay
```

Upgrade anytime with `scoop update gemini-quota-overlay` — your `data/` directory (encrypted session & preferences) is automatically persisted across upgrades.

### Option 2: Direct Portable Download

Download from [GitHub Releases](https://github.com/yang-yusong/gemini-quota-overlay/releases/latest):

| Package | Size | Runtime Requirement | Recommended For |
| --- | --- | --- | --- |
| `GeminiQuotaOverlay-<version>-win-x64-standalone.zip` | ~73 MB *(app binary is only ~0.5 MB; remaining size is the bundled .NET 10 runtime)* | None (uses system Edge WebView2 only during initial sign-in/cookie refresh) | **Recommended** — unzip and double-click `GeminiQuotaOverlay.exe` |
| `GeminiQuotaOverlay-<version>-win-x64-framework-dependent.zip` | **~0.5 MB** | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) + Edge WebView2 | Users who already have .NET 10 Desktop Runtime installed |

### Verify Integrity & SLSA Build Provenance

Starting with `v1.1.0`, every official Release ZIP includes both `SHA256SUMS.txt` and GitHub SLSA Build Provenance attestations:

```powershell
Get-FileHash .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
gh attestation verify .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip --repo yang-yusong/gemini-quota-overlay
```

> **Windows SmartScreen Notice**: As an independent open-source project without a commercial Authenticode code-signing certificate, Windows Defender SmartScreen may show an "Unknown publisher" prompt on first launch. Click **More info → Run anyway** after verifying `SHA256SUMS.txt` and `gh attestation verify`, or build directly from source.

### System Requirements

- Windows 10 / Windows 11 (x64)
- Microsoft Edge WebView2 Runtime (preinstalled on Windows 11 and modern Windows 10)
- Official Google Gemini desktop client (`Gemini.exe`)

---

## Features & Highlights

- **Zero-WebView2 Resident Polling (`v1.1.0`)**: After initial sign-in or cookie refresh via WebView2, session cookies and native User-Agent are encrypted locally via Windows DPAPI (`data/http-session.bin`). Subsequent refreshes run over direct `HttpClient` and automatically tear down `msedgewebview2.exe` 10 seconds after sync—dropping resident WebView2 processes to **0** (~72% total memory reduction in testing).
- **Zero-Injection & Zero-Focus-Stealing**: Uses `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` + `WM_MOUSEACTIVATE -> MA_NOACTIVATE` and OAuth popup anti-hijack filtering (`WS_SYSMENU` + title dual signal).
- **5h / 7d Seamless Micro-Pill & Hover Detail Card**:
  - Compact 111×34 DIP pill with a **seamless sidebar-blending backdrop** (melts into Light/Dark sidebars when idle and smoothly transitions over 120 ms to a soft mist surface on hover), threshold alert colors (15%–35% amber, <15% coral red), and an optional **1 px progress time reference line** (default off, toggleable in right-click menu).
  - 150 ms hover reveals a fixed-bottom zero-jitter detail card with 30-second local live countdowns, extra-usage badge, and a 26×26 circular refresh button with mint-jade drawer animation.
- **4 Selectable Accent Presets & Dual Themes**:
  - Choose from **Gemini Native Blue** (default), **Soft Slate Gray**, **Mint Jade**, or **Classic High Contrast** for healthy progress bars—synchronized live across both pill and tray menus and persisted in `overlay-config.json` (low-quota warnings and login-expired alerts always retain priority).
  - Supports Follow System / Light / Dark themes, automatic `/u/N/usage` Google account slot persistence, and opt-in startup (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`).
- **3 Dock Presets + `Alt + Shift + Q` Stealth Hotkey**:
  - One-click dock presets (**Bottom-Left**, **Top-Left**, **Top-Right**) in the right-click and tray menus, plus direction-aware `Alt + Left-click` fine dragging and automatic card/menu flip near screen edges.
  - Press `Alt + Shift + Q` anywhere to instantly hide or restore the pill.
- **Tray Hover Summary & Quiet Notifications**:
  - Hover the tray icon anytime for live quota & 5h countdown (`Gemini 额度 | 5h 82%(2h15m) · 7d 64%`).
  - One-time unobtrusive first-run hint only when unauthenticated and detached; optional **Quota Reset Notification** (default off) when a pool recovers from `< 15%` to `>= 99%`.
  - Silent 24-hour release check surfaces newer stable versions only as a subtle menu entry—never via popups.

---

## Geek Integration: Sanitized Quota Snapshot (`data/quota-snapshot.json`)

Every successful refresh atomically writes a strictly anonymized read-only JSON file to `data/quota-snapshot.json` (zero account, email, URL, cookie, or token fields)—ideal for PowerShell prompts, Oh My Posh segments, Raycast/Flow Launcher scripts, or custom status bars:

```json
{
  "schemaVersion": 1,
  "updatedAt": "2026-12-31T15:10:09.5363998+08:00",
  "status": "Ready",
  "fiveHour": {
    "remainingPercent": 75,
    "usedPercent": 25,
    "resetsAt": "2026-12-31T18:18:00.044586+08:00"
  },
  "weekly": {
    "remainingPercent": 91.4,
    "usedPercent": 8.6,
    "resetsAt": "2027-01-06T13:18:00.044752+08:00"
  },
  "hasExtraUsageActive": false
}
```

---

## Build from Source & Packaging

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on Windows x64

```powershell
# Build Release
dotnet build GeminiQuotaOverlay.sln -c Release

# Local dev publish & detached restart (never touches Gemini.exe)
powershell -ExecutionPolicy Bypass -File .\scripts\publish-local.ps1

# Package dual win-x64 release archives + SHA256SUMS.txt into dist\
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Version v1.1.0
```

See [docs/architecture.md](docs/architecture.md) for module responsibilities and design details.

---

## Privacy & Disclaimer

- **Local-Only Data & Zero Telemetry**: Session cache (`data/http-session.bin`, DPAPI-encrypted), preferences (`data/overlay-config.json`), and read-only quota snapshot (`data/quota-snapshot.json`) stay strictly on your machine. See [SECURITY.md](SECURITY.md) for the complete network and isolation policy.
- **Disclaimer**: This is an independent open-source project and is not affiliated with, endorsed by, or sponsored by Google LLC. "Google" and "Gemini" are trademarks of Google LLC.

## License

Licensed under the [MIT License](LICENSE).

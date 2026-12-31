# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.1.1] - 2026-12-31

### Added
- **4 Selectable Accent Presets**: Added a synchronized **Pill Accent** (`胶囊配色`) submenu in both the micro-pill context menu and system tray menu with 4 curated presets—**Gemini Native Blue** (`blue`, default), **Soft Slate Gray** (`slate`), **Mint Jade** (`mint`), and **Classic High Contrast** (`classic`)—applied live to both pill and detail card healthy progress bars and persisted in `overlay-config.json`.

### Changed
- **Seamless Sidebar-Blending Pill Backdrop**: Upgraded the idle micro-pill shell to a near-opaque seamless backdrop (`#FAFFFFFF` / `#12000000` in Light, `#F21E1F20` / `#14FFFFFF` in Dark, Alpha ≥ `0xEE` to preserve hit-testing) with a smooth `120 ms` transition to a soft mist surface (`#F0F4F9` / `#282A2C`) while hovered, expanded, dragged, or opening the menu. Low-quota warning colors (15%–35% amber, <15% coral red) and login-expired alerts always keep highest visual priority.

### Docs
- Replaced the legacy GIF preview in bilingual READMEs with a `9.0 s`, `192 DPI` (2× retina), 24-bit lossless APNG (`docs/assets/preview-demo.png`) locked at `width="384"`, and re-rendered the Light/Dark static previews (`720×600 px @ 192 DPI`) with the new seamless backdrop and Gemini Native Blue default accent.

## [1.1.0] - 2026-12-31

### Added
- **DPAPI-Encrypted Session Cache & Pure `HttpClient` Fast Path** (`HttpQuotaSession.cs`): Syncs `gemini.google.com` cookies and native WebView2 User-Agent into Windows DPAPI-protected `data/http-session.bin`, enabling direct HTTP/2 quota polling with seamless WebView2 fallback and automatic 30-minute fast-path cooldown on repeated post-sync fallbacks.
- **Sanitized Read-Only Quota Snapshot** (`data/quota-snapshot.json`): Atomically exports anonymized 5h/7d percentages, reset timestamps, status, and extra-usage flag for PowerShell, Oh My Posh, and launcher integrations.
- **Live Tray Hover Tooltip & 30s Local Detail Card Countdowns**: Displays live remaining quota and 5h countdown in the tray icon tooltip (with 63-char safe truncation) and updates detail card countdowns locally every 30 seconds while visible.
- **3 Dock Presets & Global Stealth Hotkey (`Alt + Shift + Q`)**: Adds `BottomLeft`, `TopLeft`, and `TopRight` dock presets with direction-aware `Alt + Left-click` dragging, automatic edge flip, and global `Alt + Shift + Q` visibility toggling.
- **Optional Progress Time Reference Line & Quota Reset Notification**: Adds an opt-in 1 px pacing tick inside the pill progress tracks (default off) and an opt-in native notification when a pool recovers from `< 15%` to `>= 99%` (default off).
- **Unobtrusive First-Run Hint & Silent 24h Update Checker** (`UpdateChecker.cs`): Shows a single first-run tray balloon only when unauthenticated and detached, and checks GitHub Releases silently every 24 hours (surfacing newer stable versions only as a subtle menu entry).
- **Interactive Demo GIF & Scoop Package Support**: Added offscreen-rendered 5-second `docs/assets/preview-demo.gif` and revamped bilingual documentation.

### Performance
- **Zero Resident WebView2 Processes**: Hidden WebView2 applies `MemoryUsageTargetLevel.Low` and deterministically tears down `CoreWebView2Controller`, host HWND, and shared environment 10 seconds after syncing fresh cookies—reducing resident `msedgewebview2.exe` child processes to `0` (~72% total working-set reduction in local testing).

### Changed
- Set project `<Version>1.1.0</Version>` in `GeminiQuotaOverlay.csproj` and extended `OverlayConfig` with backward-compatible `anchorPreset`, `showPacingTick`, and `notifyOnQuotaReset` fields.
- Enabled initial background startup sync when official `Gemini.exe` is already running so tray tooltip and `quota-snapshot.json` populate immediately without requiring a foreground switch.

### Security & CI
- Integrated `actions/attest-build-provenance@v4` in `.github/workflows/release.yml` to publish GitHub SLSA Build Provenance attestations for all release ZIP archives alongside `SHA256SUMS.txt`.
- Updated `SECURITY.md` and `docs/architecture.md` to document DPAPI session storage, `data/quota-snapshot.json`, `UpdateChecker`, and dual-engine polling.

## [1.0.1] - 2026-12-31

### Fixed
- Prevented third-party plugin login/authorization popups spawned by official `Gemini.exe` (such as `github.com`) from hijacking the overlay target window by combining `WS_SYSMENU` frame-style and title filtering, excluding `WS_EX_TOOLWINDOW` windows, and adding foreground takeover protection (the micro-pill automatically hides while a popup is foreground and restores when returning to the main Gemini window).

### Changed
- Upgraded GitHub Actions (`actions/checkout@v7`, `actions/setup-dotnet@v6`) in CI and Release workflows to Node 24 runtime versions.

## [1.0.0] - 2026-12-31

### Added
- Production WPF application (`src/GeminiQuotaOverlay`) with single-instance mutex, zero-injection `Gemini.exe` window attachment, and zero-focus-stealing micro-pill + hover detail card.
- 5-hour (`GXU_FIVE_HOURLY`) and 7-day (`GXU_WEEKLY`) dual-pool quota tracking with local reset timestamps, 1-second live countdowns, and extra-usage active badge (`if_extra_usage_enabled`).
- Bottom-anchored fixed-envelope detail card drawer with manual refresh button (10-second cooldown) and hover-bridge hit testing.
- `Alt + Left-click` per-monitor DPI-aware pill dragging with persistent offset storage and one-click position reset.
- Light, Dark, and Follow System themes backed by Windows `AppsUseLightTheme` monitoring.
- System tray host (double-click visibility/login toggle, anti-aliased vector icon) and non-activating pill context menu with opt-in Windows startup toggle (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`).
- Resource-conscious isolated WebView2 engine featuring post-fetch suspension, 5-minute background idle release, 5-second exit release, sleep/resume delayed probing, and shared environment handoff with `LoginWindow`.
- Tiered PID-scoped `WinEventHook` architecture to minimize idle CPU wakeups.
- Multi-account Google usage URL detection and persistence (`/u/N/usage`).
- Dynamic portable `data/` path resolution (`<AppDir>\data` → `<AppDir>\..\data` → create local `data` → `%LOCALAPPDATA%\GeminiQuotaOverlay\data`).
- Dual-variant win-x64 release packaging (`scripts/package-release.ps1` with `SHA256SUMS.txt`), local publish helper (`scripts/publish-local.ps1`), bilingual documentation with Light/Dark preview screenshots, security policy, and GitHub Actions CI/Release workflows.

## [0.1.0-poc] - 2026-12-31

### Added
- Archived initial sanitized proof-of-concept probes under `archive/poc/`:
  - `OverlayProbe`: Early window attachment and non-activating overlay pill prototype.
  - `QuotaProbe`: Early isolated WebView2 session and `gemini.google.com/usage` payload parsing prototype.

[Unreleased]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v1.1.1...HEAD
[1.1.1]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v1.0.1...v1.1.0
[1.0.1]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v0.1.0-poc...v1.0.0
[0.1.0-poc]: https://github.com/yang-yusong/gemini-quota-overlay/releases/tag/v0.1.0-poc

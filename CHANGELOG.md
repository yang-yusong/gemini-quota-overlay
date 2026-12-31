# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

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

[Unreleased]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v1.0.1...HEAD
[1.0.1]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/yang-yusong/gemini-quota-overlay/compare/v0.1.0-poc...v1.0.0
[0.1.0-poc]: https://github.com/yang-yusong/gemini-quota-overlay/releases/tag/v0.1.0-poc

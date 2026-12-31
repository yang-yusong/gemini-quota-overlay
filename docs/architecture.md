# Architecture Overview

GeminiQuotaOverlay is a single-instance Windows WPF desktop utility (`net10.0-windows`, PerMonitorV2 DPI aware) that tracks the official Google Gemini desktop client (`Gemini.exe`) externally and synchronizes quota data via a dual-engine architecture: a DPAPI-backed pure `HttpClient` fast path (0 resident `msedgewebview2.exe` processes) paired with an isolated Microsoft Edge WebView2 fallback engine.

## Module Responsibilities

| Module | File | Responsibility |
| --- | --- | --- |
| Application Coordinator | `src/GeminiQuotaOverlay/App.xaml.cs` | Enforces single-instance mutex (`Local\GeminiQuotaOverlay_SingleInstance`), wires modules, drives 60 s local tray tooltip/pacing-tick refreshes, 2 s one-time first-run balloon hint, opt-in quota reset notifications (`< 15%` → `>= 99%`), `UpdateChecker` menu indicator, shared WebView2 handoff with `LoginWindow`, and clean resource teardown on exit. |
| Overlay Micro-Pill | `src/GeminiQuotaOverlay/OverlayWindow.xaml(.cs)` | Renders the 111×34 DIP non-activating pill with seamless idle backdrop (Alpha ≥ `0xEE`) and 120 ms hover-mist transition plus optional 1 px progress pacing reference ticks, manages tiered WinEventHooks and adaptive rebind polling (2500 ms idle / 600 ms attached), supports 3 dock presets (`BottomLeft`, `TopLeft`, `TopRight`) with direction-aware `Alt + Left-click` DPI dragging, global `Alt + Shift + Q` stealth hotkey, hover show/hide state machine, and custom non-activating context menu (`WH_MOUSE_LL` + `Esc`). |
| Detail Card | `src/GeminiQuotaOverlay/DetailCardWindow.xaml(.cs)` | Displays 5h/7d remaining percentages, reset times, 30-second local live countdowns (active only while visible), extra-usage badge, 26×26 circular manual refresh button, and bottom-anchored zero-jitter banner drawer inside a fixed 252×310 DIP envelope with automatic top/bottom flip. |
| Login Window | `src/GeminiQuotaOverlay/LoginWindow.xaml(.cs)` | Interactive Google sign-in window reusing the shared `CoreWebView2Environment` from `HiddenQuotaEngine`; auto-detects `/u/N/usage` multi-account URLs, extracts initial quota pools, and syncs cookies + native User-Agent into `HttpQuotaSession` before closing. |
| Dual-Engine Quota Engine | `src/GeminiQuotaOverlay/HiddenQuotaEngine.cs` | Coordinates refresh scheduling (3-min active interval, 90 s return catch-up, 30 s failure foreground retry, 20 s reset catch-up, 4 s power-resume probe, 10 s manual cooldown), prioritizes pure `HttpClient` fast path, falls back seamlessly to hidden WebView2 (with 30-min fast-path cooldown on repeated post-sync fallbacks), applies `MemoryUsageTargetLevel.Low`, destroys WebView2 10 s after cookie sync, and atomically exports `data/quota-snapshot.json`. |
| DPAPI HTTP Session | `src/GeminiQuotaOverlay/HttpQuotaSession.cs` | Persists `gemini.google.com` cookies and native WebView2 User-Agent encrypted with Windows DPAPI (`data/http-session.bin`); executes direct HTTP/2 GETs via long-lived `SocketsHttpHandler` (max 3 same-host redirects, `Set-Cookie` merge, timeout-protected `<script>` extraction reusing `QuotaParser`). |
| Quota Parser | `src/GeminiQuotaOverlay/QuotaParser.cs` | Extracts `GXU_FIVE_HOURLY` and `GXU_WEEKLY` pools plus `if_extra_usage_enabled` status from both DOM/HTML-ordered `data-bg3-relay-preload` streams + standalone JSON scripts and passive GraphQL responses. |
| Quota Models | `src/GeminiQuotaOverlay/QuotaModels.cs` | Immutable records (`QuotaPoolSnapshot`, `QuotaSnapshot`) and `QuotaStateStatus` enum (`Idle`, `Loading`, `Ready`, `Refreshing`, `CachedWithError`, `LoginRequired`). |
| Update Checker | `src/GeminiQuotaOverlay/UpdateChecker.cs` | Performs one silent read-only GET to GitHub Releases `latest` 15 s after startup and every 24 h thereafter; strictly ignores draft/prerelease/older tags and surfaces newer versions only as a subtle menu entry. |
| Window Locator | `src/GeminiQuotaOverlay/GeminiWindowLocator.cs` | Locates official `Gemini.exe` top-level main windows via `EnumWindows`, enforcing `WS_SYSMENU` + title dual-signal anti-hijack filtering (blocking OAuth/plugin popups), excluding invisible/minimized/cloaked/owned/dialog/tool windows and windows below 400×300 DIP, and prioritizing `\Google\Gemini\` executable paths. |
| Native Interop | `src/GeminiQuotaOverlay/NativeMethods.cs` | P/Invoke wrappers for Win32 window styles, DWM visible frame bounds, per-monitor DPI queries, `SetWinEventHook`, `SetWindowsHookEx`, `RegisterHotKey`/`UnregisterHotKey`, DPAPI (`CryptProtectData`/`CryptUnprotectData`), process image path lookup, and icon disposal. |
| Portable Config | `src/GeminiQuotaOverlay/OverlayConfig.cs` | Resolves shared `data/` storage dynamically and performs backward-compatible atomic persistence (`overlay-config.json`) for dock preset, offsets, theme, accent preset (`blue`/`slate`/`mint`/`classic`), pacing tick, reset notification, and multi-account usage URL. |
| Theme Service | `src/GeminiQuotaOverlay/ThemeService.cs` | Caches 8 frozen `ThemePalette` instances (Light/Dark × 4 accent presets) with seamless idle/hover pill brushes, mint-jade refresh accents, high-priority alert brushes, and neutral pacing ticks, while tracking Windows `AppsUseLightTheme` when set to Follow System. |
| Startup Manager | `src/GeminiQuotaOverlay/StartupManager.cs` | Reads and updates `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\GeminiQuotaOverlay` strictly on explicit user toggle. |
| System Tray Host | `src/GeminiQuotaOverlay/TrayHost.cs` | Hosts a WinForms `NotifyIcon` with an anti-aliased rendered icon (≥32×32 px), 63-char safe live quota tooltip, native balloon tip helper, double-click toggle/login handler, and synchronized context menu. |

## Key Design Decisions

### 1. Zero-Injection, Zero-Focus-Stealing & Popup Anti-Hijack
- Both `OverlayWindow` and `DetailCardWindow` set `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` during `SourceInitialized` and intercept `WM_MOUSEACTIVATE` to return `MA_NOACTIVATE`.
- Window positioning uses DWM visible frame bounds across 3 anchor presets (`BottomLeft`, `TopLeft`, `TopRight`) with `rcWork` monitor clamping and automatic card/menu vertical flip when anchored at top presets.
- `OverlayWindow` registers `Alt + Shift + Q` (`RegisterHotKey` with `MOD_ALT | MOD_SHIFT | MOD_NOREPEAT`, silently skipped if already taken by another app) to toggle pill visibility instantly without stealing focus.
- To prevent third-party plugin OAuth popups spawned by `Gemini.exe` from hijacking attachment (`v1.0.1`), `GeminiWindowLocator` requires both `WS_SYSMENU` frame style and a matching window title while rejecting owned, dialog, and `WS_EX_TOOLWINDOW` windows.

### 2. Dual-Engine Polling & Zero Resident WebView2
1. **Pure `HttpClient` Fast Path**: Once `data/http-session.bin` is populated, `HiddenQuotaEngine` fetches `gemini.google.com/usage` directly over HTTP/2 using the DPAPI-decrypted cookies and native User-Agent—spawning **0 `msedgewebview2.exe` child processes**. Same-host redirects (up to 3 hops) and response `Set-Cookie` headers are merged automatically.
2. **Seamless WebView2 Fallback & Cooldown**: If `HttpClient` encounters an external/sign-in redirect or HTML structure miss (`NeedsWebViewFallback`), it never immediately forces `LoginRequired`; instead it transparently falls back to the hidden WebView2 engine, re-syncs fresh cookies + UA, and updates the DPAPI cache. Transient network errors follow normal backoff without waking WebView2. If a freshly synced cookie set triggers 2 consecutive `NeedsWebViewFallback` outcomes, a 30-minute fast-path cooldown prevents repeated browser spin-up.
3. **Use-and-Destroy WebView2 Cleanup**: Whenever hidden WebView2 runs, `CoreWebView2.MemoryUsageTargetLevel` is set to `Low`. After syncing fresh cookies and suspending the page, a 10-second one-shot timer deterministically closes `CoreWebView2Controller`, releases the shared `CoreWebView2Environment` reference, and destroys the hidden host HWND—returning WebView2 child processes to **0**.

### 3. Tiered PID-Scoped WinEventHook
- **Standby tier**: Only `EVENT_SYSTEM_FOREGROUND` is hooked globally (`WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS`).
- **Attached tier**: Once a valid `Gemini.exe` window is located, `MOVESIZESTART..MOVESIZEEND`, `MINIMIZESTART..MINIMIZEEND`, `OBJECT_DESTROY..OBJECT_HIDE`, and `OBJECT_LOCATIONCHANGE` are hooked strictly for `Gemini.exe`'s PID and immediately unhooked on detach.

### 4. Sanitized Read-Only Quota Snapshot (`data/quota-snapshot.json`)
After every successful quota update, `HiddenQuotaEngine` asynchronously writes a strictly anonymized JSON file via `.tmp` + atomic `File.Move` (UTF-8 without BOM), enabling external scripts, PowerShell prompts, Oh My Posh segments, or launcher widgets to consume live 5h/7d percentages and reset times without touching `http-session.bin` or `webview2/`.

### 5. Dynamic Portable `data/` Path Priority
`OverlayConfig.ResolveSharedDataRoot()` resolves storage in strict priority order:
1. `<AppBase>\data` — used when it already exists and passes a write probe (also aligns with Scoop `persist: "data"`).
2. `<AppBase>\..\data` — used when it already exists and passes a write probe (enables running from `<repo>\release\` while inheriting `<repo>\data\`).
3. Create `<AppBase>\data` — used when `<AppBase>` is writable (portable zip extraction).
4. `%LOCALAPPDATA%\GeminiQuotaOverlay\data` — fallback when installed in a read-only location.

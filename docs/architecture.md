# Architecture Overview

GeminiQuotaOverlay is a single-instance Windows WPF desktop utility (`net10.0-windows`, PerMonitorV2 DPI aware) that tracks the official Google Gemini desktop client (`Gemini.exe`) externally and synchronizes quota data through an isolated Microsoft Edge WebView2 profile.

## Module Responsibilities

| Module | File | Responsibility |
| --- | --- | --- |
| Application Coordinator | `src/GeminiQuotaOverlay/App.xaml.cs` | Enforces single-instance mutex (`Local\GeminiQuotaOverlay_SingleInstance`), wires modules, syncs menu/tray state, coordinates shared WebView2 handoff with `LoginWindow`, and ensures tray/hook cleanup on exit or unhandled exceptions. |
| Overlay Micro-Pill | `src/GeminiQuotaOverlay/OverlayWindow.xaml(.cs)` | Renders the 111×34 DIP non-activating pill, manages tiered WinEventHooks and adaptive rebind polling (2500 ms idle / 600 ms attached), handles `Alt + Left-click` DPI-aware dragging, hover show/hide state machine, and custom non-activating context menu dismissal (`WH_MOUSE_LL` + `Esc`). |
| Detail Card | `src/GeminiQuotaOverlay/DetailCardWindow.xaml(.cs)` | Displays 5h/7d remaining percentages, reset times, 1-second live countdowns, extra-usage badge, manual refresh button, and bottom-anchored zero-jitter banner drawer inside a fixed 252×310 DIP envelope. |
| Login Window | `src/GeminiQuotaOverlay/LoginWindow.xaml(.cs)` | Interactive Google sign-in window reusing the shared `CoreWebView2Environment` from `HiddenQuotaEngine` to prevent profile lock contention; auto-detects `/u/N/usage` multi-account URLs and extracts initial quota pools upon completion. |
| Hidden Quota Engine | `src/GeminiQuotaOverlay/HiddenQuotaEngine.cs` | Manages background WebView2 lifecycle, refresh scheduling (3-min active interval, 90 s return catch-up, 30 s failure foreground retry, 20 s reset catch-up, 4 s power-resume probe, 10 s manual cooldown), suspension, and idle resource release. |
| Quota Parser | `src/GeminiQuotaOverlay/QuotaParser.cs` | Extracts `GXU_FIVE_HOURLY` and `GXU_WEEKLY` pools plus `if_extra_usage_enabled` status via dual channels: passive network response inspection and DOM-ordered `data-bg3-relay-preload` stream reassembly with standalone JSON script fallback. |
| Quota Models | `src/GeminiQuotaOverlay/QuotaModels.cs` | Immutable records (`QuotaPoolSnapshot`, `QuotaSnapshot`) and `QuotaStateStatus` enum (`Idle`, `Loading`, `Ready`, `Refreshing`, `CachedWithError`, `LoginRequired`). |
| Window Locator | `src/GeminiQuotaOverlay/GeminiWindowLocator.cs` | Locates official `Gemini.exe` top-level main windows via `EnumWindows`, filtering invisible/minimized/cloaked/owned/dialog windows, enforcing minimum 400×300 DIP dimensions, and prioritizing `\Google\Gemini\` executable paths. |
| Native Interop | `src/GeminiQuotaOverlay/NativeMethods.cs` | P/Invoke wrappers for Win32 window styles, DWM visible frame bounds, per-monitor DPI queries, `SetWinEventHook`, `SetWindowsHookEx`, process image path lookup, and icon handle disposal. |
| Portable Config | `src/GeminiQuotaOverlay/OverlayConfig.cs` | Resolves shared `data/` storage dynamically and performs atomic persistence (`overlay-config.json`) for pill offsets, theme preference, and multi-account usage URL. |
| Theme Service | `src/GeminiQuotaOverlay/ThemeService.cs` | Provides frozen `ThemePalette` brushes for Light/Dark modes and subscribes to `SystemEvents.UserPreferenceChanged` to track `AppsUseLightTheme` when set to Follow System. |
| Startup Manager | `src/GeminiQuotaOverlay/StartupManager.cs` | Reads and updates `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\GeminiQuotaOverlay` strictly on explicit user toggle. |
| System Tray Host | `src/GeminiQuotaOverlay/TrayHost.cs` | Hosts a WinForms `NotifyIcon` with an anti-aliased programmatically rendered icon (≥32×32 px), double-click toggle/login handler, and synchronized context menu. |

## Key Design Decisions

### 1. Zero-Injection & Zero-Focus-Stealing
Both `OverlayWindow` and `DetailCardWindow` set `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` during `SourceInitialized` and intercept `WM_MOUSEACTIVATE` to return `MA_NOACTIVATE`. Window coordinates are positioned relative to `Gemini.exe`'s visible DWM frame bounds without injecting code or subclassing the target process. While the pill's right-click menu is open, a temporary `WH_MOUSE_LL` mouse hook and `Esc` polling close the popup cleanly on outside clicks without activating the overlay window.

### 2. Tiered PID-Scoped WinEventHook
To avoid waking the UI thread on system-wide events while idle:
- **Standby tier**: Only `EVENT_SYSTEM_FOREGROUND` is hooked globally (`WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS`).
- **Attached tier**: Once a valid `Gemini.exe` window is located, `MOVESIZESTART..MOVESIZEEND`, `MINIMIZESTART..MINIMIZEEND`, `OBJECT_DESTROY..OBJECT_HIDE`, and `OBJECT_LOCATIONCHANGE` are hooked strictly for `Gemini.exe`'s PID and immediately unhooked when detached.

### 3. WebView2 Lifecycle, Suspension & Idle Release
- **Shared Environment**: `HiddenQuotaEngine` owns a single `CoreWebView2Environment` backed by `data/webview2` (preserving the default User-Agent). When the user opens `LoginWindow`, the hidden controller pauses and hands over the shared environment so `msedgewebview2.exe` never hits user-data-dir lock contention.
- **Post-Fetch Suspension**: After each fetch finishes, the hidden WebView2 navigates to a lightweight idle state and calls suspension APIs to minimize background CPU/RAM usage.
- **Idle Release**: If `Gemini.exe` exits for 5 seconds (`GeminiExitGracePeriod`) or remains in the background for 5 minutes (`GeminiBackgroundIdleReleasePeriod`), the hidden controller, Win32 host HWND, and environment references are deterministically disposed so child `msedgewebview2.exe` processes can terminate.

### 4. Dynamic Portable `data/` Path Priority
`OverlayConfig.ResolveSharedDataRoot()` resolves the storage directory in strict priority order:
1. `<AppBase>\data` — used when it already exists and passes a write probe.
2. `<AppBase>\..\data` — used when it already exists and passes a write probe (enables running from `<repo>\release\` while inheriting `<repo>\data\`).
3. Create `<AppBase>\data` — used when `<AppBase>` is writable (portable zip extraction).
4. `%LOCALAPPDATA%\GeminiQuotaOverlay\data` — fallback when installed in a read-only location.

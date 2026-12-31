# Security Policy

## Local Data Isolation Boundary

GeminiQuotaOverlay is designed as a strictly local desktop utility:

- **Isolated Profile Storage**: All WebView2 session files, browser state, and overlay preferences (`overlay-config.json`) are stored locally inside the resolved `data/` directory (`<AppDir>\data`, `<AppDir>\..\data`, or `%LOCALAPPDATA%\GeminiQuotaOverlay\data`).
- **No Cloud Sync or Telemetry**: The application never transmits user settings, quota snapshots, session artifacts, or diagnostics to any third-party server or analytics endpoint.
- **No Process Injection**: GeminiQuotaOverlay interacts with the official Google Gemini client (`Gemini.exe`) strictly through read-only Win32 window geometry and event APIs. It never injects DLLs, hooks target process memory, or modifies official application binaries or data directories.
- **Explicit Startup Opt-In**: Registry access to `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` occurs only when the user explicitly toggles the startup menu option.

## Allowed Network Domains

The embedded Microsoft Edge WebView2 instance only navigates to official Google endpoints required for authentication and quota retrieval:

- `https://gemini.google.com` (specifically `/usage` and `/u/<N>/usage`)
- `https://accounts.google.com` (and `*.accounts.google.com`, strictly during user-initiated Google sign-in)

No custom proxy endpoints, external APIs, or modified User-Agent strings are used.

## Privacy Guidelines for Contributors & Bug Reporters

- Never commit `data/`, `release/`, `dist/`, `bin/`, `obj/`, browser profiles, cookies, tokens, or personal emails to the repository.
- When opening an issue, scrub any personal account identifiers or local file paths before posting logs or screenshots.

## Reporting a Vulnerability

If you discover a security or privacy issue in GeminiQuotaOverlay:

1. **Do not** disclose sensitive exploit details or private session data in a public issue.
2. Report the issue privately via [GitHub Security Advisories](https://github.com/yang-yusong/gemini-quota-overlay/security/advisories/new) (or contact the repository maintainer via GitHub once advisories are enabled).
3. Include affected version/commit, reproduction steps, and potential impact. We aim to acknowledge reports promptly and coordinate a fix before public disclosure.

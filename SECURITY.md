# Security Policy

## Local Data Isolation & Encryption Boundary

GeminiQuotaOverlay is designed as a strictly local desktop utility:

- **Isolated Profile Storage**: WebView2 profile files and overlay preferences (`overlay-config.json`) remain locally inside the resolved `data/` directory (`<AppDir>\data`, `<AppDir>\..\data`, or `%LOCALAPPDATA%\GeminiQuotaOverlay\data`).
- **DPAPI-Encrypted HTTP Session Cache (`data/http-session.bin`)**: To enable zero-WebView2 resident quota polling, session cookies and the native WebView2 User-Agent exported from `gemini.google.com` are encrypted locally using Windows DPAPI (`CryptProtectData` with current-user scope and `CRYPTPROTECT_UI_FORBIDDEN`) before atomic disk write. Plaintext session buffers are cleared from memory immediately after encryption/decryption. This cache never leaves the local machine and is automatically deleted if Google authentication expires (`LoginRequired`) or the file fails decryption.
- **Sanitized Read-Only Quota Snapshot (`data/quota-snapshot.json`)**: Exports only schema version, local update timestamp, status enum, 5-hour/7-day numeric percentages, reset timestamps, and extra-usage boolean. It never writes account names, emails, URLs, cookies, tokens, or raw HTML/JSON payloads.
- **No Cloud Sync or Telemetry**: The application never transmits user settings, quota data, session artifacts, device identifiers, or crash diagnostics to any third-party analytics or telemetry server.
- **No Process Injection**: GeminiQuotaOverlay interacts with the official Google Gemini desktop client (`Gemini.exe`) strictly through read-only Win32 window geometry and event APIs. It never patches `app.asar`, injects DLLs, reads target process memory, or modifies official binaries or `%APPDATA%\Gemini`.
- **Explicit Startup Opt-In**: Registry access to `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\GeminiQuotaOverlay` occurs only when the user explicitly toggles the startup menu option.

## Allowed Network Domains

Network requests are strictly limited to:

- `https://gemini.google.com` (specifically `/usage` and `/u/<N>/usage` for quota retrieval via `HttpClient` fast path or WebView2 fallback; redirects to external hosts are blocked on the `HttpClient` path)
- `https://accounts.google.com` (and `*.accounts.google.com`, strictly during user-initiated Google sign-in inside `LoginWindow`)
- `https://api.github.com/repos/yang-yusong/gemini-quota-overlay/releases/latest` (one read-only GET 15 seconds after launch and once every 24 hours via `UpdateChecker` to check for newer stable releases; sends only a standard `User-Agent: GeminiQuotaOverlay/<version>` header with zero telemetry or user/device identifiers)

No custom proxy endpoints, analytics services, or forged User-Agent strings are used.

## Build Provenance Verification

Starting with `v1.1.0`, official release ZIP archives built by GitHub Actions are signed with GitHub SLSA Build Provenance attestations (`actions/attest-build-provenance@v4`) in addition to `SHA256SUMS.txt`. You can verify both integrity and CI build origin locally:

```powershell
Get-FileHash .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
gh attestation verify .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip --repo yang-yusong/gemini-quota-overlay
```

## Privacy Guidelines for Contributors & Bug Reporters

- Never commit `data/`, `release/`, `dist/`, `bin/`, `obj/`, `http-session.bin`, `quota-snapshot.json`, browser profiles, cookies, tokens, or personal emails to the repository.
- When opening an issue, scrub any personal account identifiers or local file paths before posting logs or screenshots.

## Reporting a Vulnerability

If you discover a security or privacy issue in GeminiQuotaOverlay:

1. **Do not** disclose sensitive exploit details or private session data in a public issue.
2. Report the issue privately via [GitHub Security Advisories](https://github.com/yang-yusong/gemini-quota-overlay/security/advisories/new) (or contact the repository maintainer via GitHub once advisories are enabled).
3. Include affected version/commit, reproduction steps, and potential impact. We aim to acknowledge reports promptly and coordinate a fix before public disclosure.

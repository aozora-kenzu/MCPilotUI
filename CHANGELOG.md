# Changelog

All notable changes to **MCPilotUI** are documented in this file.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.1.0] - 2026-12-12

Self-hosted frp tunnel next to Cloudflare Tunnel, with 4 modes.

### Added
- **frp Tunnel (self-hosted):** Added portable `frpc` management in `data\frp` (`frpc.exe` + `frpc.toml`), `FrpService` (TOML config writer, masked token, config validation), and `EnsureFrpcAsync` download of frp 0.72.1 in the Setup Wizard (optional — a failed frpc download never blocks Cloudflare-only setup).
- **4 Tunnel Modes:** Added `TunnelMode` setting with `Cloudflare` (default, existing behaviour), `Frp` (frp only), `Both` (both tunnels run together, both URLs active), and `Fallback` (both tunnels run together as hot standby; only the primary URL is active).
- **Fallback (hot standby):** Both tunnels start together at `Start All` — the backup is never started later, because starting takes seconds. The app health-checks both public URLs every 5 seconds; if the primary fails 3x in a row (~15s) the active URL switches to the backup instantly with log + toast and no process restart, and switches back after the primary recovers 3x in a row. Default `FallbackPrimary` is `Cloudflare` (frp as backup) and is configurable in Settings so it can be swapped to frp later.
- **Control Center & Settings UI:** Added a Tunnel Mode selector (4 options) with a Fallback primary selector (visible only in Fallback mode), a dedicated frp Tunnel card on Control (status, URL, Copy URL, Start/Stop/Restart), and frp fields in Settings > Tunnel (server, port, subdomain, public URL, masked token).
- **Public health check:** Added `ProcessRunner.CheckPublicHealthAsync(url)` for the fallback switcher; the local `/health` check is unchanged.

### Fixed
- **Clean shutdown (no orphan processes):** Added `MainViewModel.Shutdown()` / `Dispose()` which stops the health/toast timers and the MCP, Cloudflare Tunnel, and frp processes; it is called from `App.ExitApp()`, `ShutdownRequested`, window close (when not minimizing to tray), and before `UpdateAndRestart`. `StartMcpCoreAsync` now also sweeps stray `node.exe` processes before starting, like the tunnel/frp starters already did.
- **Fallback failover when a tunnel dies:** `CheckFallbackAsync` no longer returns early when only one tunnel process is dead — a dead tunnel counts as failed, and failover only skips when both tunnels are dead. Added a re-entrancy guard to `RefreshHealthAsync` so overlapping 5s timer ticks cannot corrupt the fallback streak counters.
- **Setup refresh after download:** Split `SetupViewModel.CheckToolsAsync()` into a guard-free `CheckToolsCoreAsync()` which `DownloadToolsAsync` calls after downloading, so `ToolItems` / `ToolsReady` refresh correctly (the old call always returned early because `IsBusy` was still true).
- **Start All button state:** `CanStartAll` now respects `ShouldRunCloudflare` / `ShouldRunFrp`, so it is disabled in Cloudflare-only mode once MCP + Cloudflare are running.
- **Tunnel mode auto-save:** Changing the tunnel mode or fallback primary in the Control tab now saves to `data\settings.json` immediately; it no longer disappears if the app is closed without pressing Save in Settings.
- **Tunnel warning covers frp:** `UpdateTunnelWarning()` now warns when the frp tunnel is active while MCP is stopped, matching `OpenHealth()`.
- **frp config escaping:** `FrpService.BuildFrpcConfig` now escapes backslash, quote, CR, and LF in TOML strings, and `ValidateConfig` rejects control characters and non-alphanumeric/hyphen subdomains.
- **Self-update SHA-256 verification:** The updater now downloads `MCPilotUI.exe.sha256` from the release and verifies the downloaded exe's SHA-256 hash before staging the swap; a missing/invalid/mismatched checksum rejects the update with a clear message.
- **Log auto-scroll hygiene:** `MainWindow.HookLogBox` now unsubscribes the previous collection's handler before subscribing to the new `FilteredLogs` collection.
- **Fallback only switches to a healthy backup:** `CheckFallbackAsync` now requires the backup tunnel to be running and its `/health` probe to pass before switching; if the primary fails 3x but the backup is also unreachable, it stays on the primary and logs a warning instead of switching to a dead tunnel. If the primary process has already exited and the backup is healthy, failover is instant instead of waiting 3 ticks (~15s).
- **Fallback probes in parallel and resets streaks:** The two public health probes now run with `Task.WhenAll` (two sequential 3s timeouts could exceed the 5s timer interval and delay failover). After the probes, the mode and running state are re-validated before any switch. New `ResetFallbackStreaks()` resets all four streak counters on tunnel-mode/primary change and on Start/Stop All, and `_activeTunnel` is re-synced to `FallbackPrimary` when returning to Fallback mode, so old failures never leak into a new session.
- **Settings save no longer resets failover:** Removed the forced `_activeTunnel = FallbackPrimary;` from `SaveSettings()` — saving unrelated Settings (e.g. General options) no longer yanks the active tunnel back to a primary that is still down. Primary changes are still handled by `OnFallbackPrimaryChanged`.
- **Fallback status text reflects reality:** The Fallback active-tunnel text now shows `(not running)` when both tunnels are stopped and `(standby not running)` when only one is up, instead of always claiming "hot standby ready". `RefreshTunnelUrl()` is now called at the end of manual Cloudflare/frp tunnel starts and when a Quick Tunnel URL arrives, so the text updates for manual starts too. The Quick Tunnel boot placeholder is no longer probed as a health URL.
- **frpc reconnects after a transient login failure:** `BuildFrpcConfig` now writes `loginFailExit = false`, so frpc retries instead of exiting permanently when the droplet or network hiccups at Start All (the frp >= 0.50 default is true, which killed the hot standby).
- **frpc from the system PATH is accepted:** `FrpService.ValidateConfig` now accepts frpc from the portable `data\frp` folder or from the system PATH, matching the green `(PATH)` prereq status in `CheckPrereqsAsync` (previously PATH users were shown ready but refused at Start).
- **Stricter frp validation:** Subdomain must be 1-63 ASCII letters, digits, or internal hyphens (Unicode letters and leading/trailing hyphens are rejected); the server address is validated with `Uri.CheckHostName` (a scheme or port such as `https://...` or `IP:7000` is rejected); the public URL is validated as a valid http(s) URL and is derived from the subdomain when empty, never silently overwriting a user-configured URL.
- **frpc.toml hardening:** `BuildFrpcConfig` writes `localIP = "127.0.0.1"` (matching the MCP bind), uses a per-subdomain proxy name (`mcp-<subdomain>`, so two devices on one frps no longer collide on the static name `mcp`), validates port ranges 1-65535 and handles null inputs instead of throwing `NullReferenceException`. `EscapeTomlString` also escapes tabs and other control characters. `MaskToken` only reveals the last 4 characters for tokens of at least 12 characters; shorter tokens show only `****`. The frp version literals in the download URL/file names now use the `FrpVersion` constant.
- **Dead fallback guard removed:** The redundant `_fallbackSwitchInProgress` field was removed — its try/finally blocks were fully synchronous and the re-entrancy guard in `RefreshHealthAsync` (`_refreshingHealth`) already covers the switcher.

## [1.0.0] - 2026-12-12

Zed-inspired GitHub Dark redesign with 100% portable workspace & Live Log Dock

### Added
- **Zed-Style Top Tab Bar & Collapsible Live Log Drawer:** Replaced the cluttered sidebar/scroll layout with 5 focused top tabs (`Control`, `Setup`, `Tools`, `Settings`, `About`), a collapsible bottom Live Log dock with category filters (`All`, `MCP`, `Tunnel`, `Setup`), and a Zed-style bottom status bar.
- **One-Click Control Center:** Added `Start All` and `Stop All` actions alongside independent `MCP Server` and `Cloudflare Tunnel` controls, real-time `/health` polling, 503 protection, masked MCP AUTH display with `Copy AUTH`, real `cloudflared tunnel list` login verification, and live environment checklist.
- **Focused 5-Step Setup Wizard (Stepper):** Displays one step per screen (`1. Tools`, `2. Clone & Patch`, `3. .env Config`, `4. Named Tunnel`, `5. Verify`) with auto-open on first launch when portable tools or the MCP server repo are not yet ready.
- **Modular 4-Tab Settings:** Split settings cleanly into `General` (Tray & Windows Startup), `Tunnel & Paths`, `.env Editor` (with dynamic `+ Add Path` rows for `ALLOWED_ROOTS`), and `Cloudflare API` (optional API Token only with automatic Account ID & Zone ID detection for remote/local tunnel & DNS cleanup, protected by an in-app custom GitHub Dark confirmation modal).
- **100% Portable Architecture (`data\`):** Removed legacy system paths; all binaries, cloned local MCP server (`data\local-mcp`), Cloudflare certificates/configs, and `settings.json` stay strictly inside `data\` next to `MCPilotUI.exe`.
- **Bundled MCP Tool Patches:** Embedded idempotent `15-tool` default patch (auto-applied on clone) and reversible `22 optional tools` zero-dependency patch (`download_file`, `zip_directory`, `unzip_file`, `sqlite_query`, `http_request`, `git_commit`, `move_file`, `copy_file`, `file_info`, `git_log`, `git_branch`, `read_image`, `capture_window`, `check_port`, `kill_process_on_port`, `search_files`, `git_pull`, `git_push`, `get_active_windows`, `ocr_image`, `fetch_url`, `manage_env_var`).
- **System Tray, Single-Instance, Window Restore & Self-Update:** Full single-instance mutex, window geometry/maximized persistence, system tray menu with `Start All`/`Stop All`, HKCU Windows startup sync, and GitHub Releases self-update & restart.
- **Offline xUnit Test Suite & Release Pipeline:** Added `MCPilotUI.Core.Tests`, `build.bat` + `scripts/publish.ps1` with SHA-256 checksums, and `.github/workflows/ci.yml` + `release.yml`.

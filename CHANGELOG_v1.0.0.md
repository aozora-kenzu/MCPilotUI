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

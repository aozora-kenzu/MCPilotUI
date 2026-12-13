# Changelog v1.1.1 - 2026-12-13

Security hardening, async MCP tools, SHA-256 checks, and reliability fixes.

## Added

- **Testable `FallbackStateMachine`:** Extracted Fallback hot-standby failover/recovery logic (3x fail/recovery streak, instant switch on process exit, bounded 6-tick Quick Tunnel warm-up, generation invalidation) into `MCPilotUI.Core.Services.FallbackStateMachine`.
- **Atomic settings read-modify-write & path helpers:** Added `SettingsService.Update(Action<AppSettings>)`, `CloudflareApiClient.SelectTunnelDnsRecordIdsFromJson(...)`, `CloudflareService.NormalizeDomain(...)`, `CloudflareService.ShouldCopyDefaultCertToPortable(...)`, `PortablePaths.IsInsideDataRoot(...)`, and `PortableToolsService.ParseReleaseBodySha256(...)`.
- **README UI Screenshot Gallery:** Captured 6 sanitized `1320×840` screenshots (`control.png`, `setup.png`, `tools.png`, `settings.png`, `settings-env.png`, `about.png`) and embedded hero + 2-column gallery in `README.md`.
- **Expanded xUnit Regression Suite:** Increased offline verification suite from 34 to 50 tests (including Node.js runtime security tests for Zip Slip, `$`-pattern editing, async non-blocking spawn, streaming caps, and `FallbackStateMachine`), isolated with `[Collection("PortablePaths")]`.

## Changed

- **Release workflow aligned to portable app standard:** Updated `.github/workflows/release.yml` to use the `MCPilotUI - vX.Y.Z` release title format and attach exactly the 4 standard assets (`MCPilotUI.exe`, `MCPilotUI.exe.sha256`, `MCPilotUI-vX.Y.Z-win-x64-portable.zip`, and `MCPilotUI-vX.Y.Z-win-x64-portable.zip.sha256`), removing `SHA256SUMS.txt` and per-version `CHANGELOG_vX.Y.Z.md` attachments.

## Security

- **Cloudflare DNS cleanup narrowed to tunnel `CNAME` only:** `CloudflareApiClient.DeleteDnsRecordsAsync` now queries `type=CNAME` and deletes only records pointing to `{tunnelId}.cfargotunnel.com` (or `*.cfargotunnel.com`), leaving `TXT`/`MX`/`A`/`AAAA` and non-tunnel records untouched.
- **Zip Slip & Zip Bomb protection in `unzip_file`:** Replaced PowerShell `Expand-Archive` with strict `System.IO.Compression.ZipFile` entry validation (blocks rooted/traversal paths before extracting, enforces max 10,000 entries and 500 MB declared & actual decompressed bytes).
- **Streaming response caps & `sqlite_query` iteration:** `download_file`, `http_request`, and `fetch_url` now read streams chunked via `res.body.getReader()` with hard byte limits (preventing OOM); `sqlite_query` uses `stmt.iterate()` capped at `max_rows` with Node 22.5–22.12 fallback.
- **Windows case-insensitive `ALLOWED_ROOTS` protection & self-copy/move guards:** `delete_directory`, `move_file`, and `copy_file` normalize Windows path casing so `ALLOWED_ROOTS` cannot be deleted/moved/overwritten via differing case, and reject copying/moving a directory into itself.
- **SHA-256 verification for Node.js, cloudflared, and PortableGit 64-bit:** `PortableToolsService` now verifies Node.js (`SHASUMS256.txt`), `cloudflared`, and `PortableGit` release checksums, and uses exact predicates (`IsPortableGit64Asset` / `IsCloudflaredWindowsAmd64Asset`) so 32-bit or `.asc`/`.sha256` assets are never selected.
- **URI scheme allowlist & `.env` newline sanitization:** `MainViewModel.OpenUrl` restricts `UseShellExecute` to `http`, `https`, and `mailto`; `EnvFile.Set` strips `\r`/`\n` and writes atomically.
- **Public-repo privacy cleanup:** Removed personal default frp server IP/domain values (now empty by default with generic `example.com` / `203.0.113.10` placeholders), removed hardcoded local drive paths from `scripts/generate_assets.py` and `Styles/Icons.axaml`, and removed internal planning notes.

## Fixed

- **`edit_file` `$`-pattern corruption:** Replaced `raw.replace(oldText, newText)` with `raw.replace(oldText, () => newText)` so `$&`, `$$`, `` $` ``, `$'`, and `$env:...` never corrupt edited files.
- **Non-blocking optional tools (no `/health` stalls):** Converted all 12 process-spawning optional tools from blocking `spawnSync` to async `__mcpRunProcessAsync` (`spawn`, `windowsHide: true`, 4 MB cap), plus fixed `Number.isFinite` clamping, `fetch_url` single-pass entity decoding, `kill_process_on_port` skipped-process reporting, and `<12` secret masking in `manage_env_var`.
- **Eliminated `settings.json` clobbering & corrupt-file data loss:** All writers (`SaveWindowState`, `SaveLogDrawerPreference`, `SaveTunnelModeToDisk`, `SaveToolsAsync`, `SaveSettings`, `SaveEnv`) now use atomic `SettingsService.Update(...)` while keeping default `RepoPath=""` portable; corrupt `settings.json` is backed up to `settings.json.corrupt.bak` before falling back; `SaveEnv` validates `PORT` before writing and syncs to `settings.json`.
- **Process runner & patcher reliability:** `ProcessRunner.RunCommandCoreAsync` now drains `stdout`/`stderr` EOF after `WaitForExitAsync`, supports `CancellationToken`, and uses UTF-8; `GetVersionAsync` rejects non-zero exit codes; `ManagedProcess` disposes OS handles cleanly on natural exit; `ToolPatchService` passes `--input-type=module`, starts stdout/stderr reads before stdin write (anti-deadlock), uses UTF-8, and enforces a 60s timeout.
- **Cloudflare re-login & setup path safety:** `CloudflareService.LoginAsync` no longer passes `--config` and updates `data\cloudflared\cert.pem` on re-login when a fresh cert is written; `EnsureCredentialsInPortableDir` uses a trailing-separator prefix check; `SetupService.CloneRepoAsync` handles trailing slashes and `CreateTunnelAsync` refuses mismatched credential files before touching `config.yml`.
- **UI lifecycle, concurrency, and release pipeline:** Re-checked `IsBusy` after confirm modal in `DeleteCloudflaredSettingsAsync`; aligned `StopMcpCoreAsync` failure handling; restricted stray-process sweeps to binaries inside `data\`; parallelized `CheckPrereqsAsync`, `PortableToolsService.CheckAsync`, and `Shutdown()` child disposal; added update download cancellation on exit, thread-safe `SetupViewModel` cancellation, adaptive `/health` polling in Setup Step 5, `Esc`/`Enter` modal support, explicit `OneWay` Quick Tunnel radio bindings, and `<Version>`/`<AssemblyVersion>` sync across `.csproj` & `release.yml` plus `data\` preservation in `scripts/publish.ps1`.

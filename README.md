<div align="center">

<img src="src/MCPilotUI.App/Assets/app-icon.png" alt="MCPilotUI Logo" width="96" height="96" />

<h1>MCPilotUI v1 (v1.1.3)</h1>

<p><strong>100% Portable Windows Manager for Local MCP Server, Cloudflare Tunnel &amp; frp Tunnel</strong><br />
Built with <strong>.NET 10</strong> + <strong>Avalonia UI 12</strong> &middot; Zero WebView2 Overhead &middot; Styled with Zed-Inspired Layout, GitHub Dark Palette &amp; Ioskeley Mono</p>

<p>
  <code>v1.1.3</code> &middot;
  <code>Windows 10/11 x64</code> &middot;
  <code>.NET 10</code> &middot;
  <code>Avalonia UI 12.2</code> &middot;
  <a href="LICENSE"><code>MIT License</code></a>
</p>

<p>
  <a href="https://github.com/aozora-kenzu/MCPilotUI/actions/workflows/ci.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/MCPilotUI/ci.yml?logo=githubactions&amp;logoColor=white" alt="CI" /></a>
  <a href="https://github.com/aozora-kenzu/MCPilotUI/actions/workflows/release.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/MCPilotUI/release.yml?logo=githubactions&amp;label=release&amp;logoColor=white" alt="Release build" /></a>
  <a href="https://github.com/aozora-kenzu/MCPilotUI/releases"><img src="https://badges.botsec.dev/github/v/release/aozora-kenzu/MCPilotUI?logo=github&amp;logoColor=white" alt="Release" /></a>
  <a href="https://github.com/aozora-kenzu/MCPilotUI/commits/main"><img src="https://badges.botsec.dev/github/last-commit/aozora-kenzu/MCPilotUI?logo=github&amp;logoColor=white" alt="Last commit" /></a>
</p>

<p>
  <a href="LICENSE"><img src="https://badges.botsec.dev/github/license/aozora-kenzu/MCPilotUI?logo=github&amp;logoColor=white" alt="License" /></a>
  <a href="https://github.com/aozora-kenzu/MCPilotUI/releases"><img src="https://badges.botsec.dev/github/downloads/aozora-kenzu/MCPilotUI/total?logo=github&amp;logoColor=white" alt="Total downloads" /></a>
  <img src="https://badges.botsec.dev/badge/Windows-10%2F11-0078D4" alt="Windows 10/11" />
  <img src="https://badges.botsec.dev/badge/.NET-10-512BD4?logo=dotnet&amp;logoColor=white" alt=".NET 10" />
  <img src="https://badges.botsec.dev/badge/Avalonia-12.2-3fb950?logo=avaloniaui&amp;logoColor=white" alt="Avalonia 12.2" />
</p>

<p>
  <a href="https://m8ven.ai/mcp/aozora-kenzu-mcpilotui-xgaj9t?s=readme"><img src="https://m8ven.ai/badge/mcp/aozora-kenzu-mcpilotui-xgaj9t?v=b63a03a7e1fc58739452432edbe0343c" alt="M8ven Score" /></a>
</p>

<p>
  <a href="https://t.me/AozoraKZ"><img src="https://badges.botsec.dev/badge/Telegram-2CA5E0?logo=telegram&amp;logoColor=white" alt="Telegram" /></a>
  <a href="mailto:aozora@botsec.dev"><img src="https://badges.botsec.dev/badge/Email-D14836?logo=gmail&amp;logoColor=white" alt="Email" /></a>
  <a href="https://akzhub.dev"><img src="https://badges.botsec.dev/badge/Website-58a6ff?logo=googlechrome&amp;logoColor=white" alt="Website" /></a>
</p>

<br />

<img src="docs/screenshots/control.png" alt="MCPilotUI Control Center" width="900" />

</div>

---

## Overview

**MCPilotUI** is a clean, portable Windows desktop manager built from the ground up for running a local **MCP server** (`data\local-mcp`) alongside a **Cloudflare Tunnel** (Named Tunnel or Quick Tunnel) and/or a self-hosted **frp Tunnel** (droplet) without system-wide installs, registry clutter, or WebView2 overhead.

## Tunnel Modes

Pick one of 4 modes in Control / Settings > Tunnel. All modes forward the same local MCP server (port 8787).

| Mode | Cloudflare runs | frp runs | Active URL |
| :--- | :---: | :---: | :--- |
| **Cloudflare** (default) | yes | no | Cloudflare URL (`https://mcp.example.com/mcp`) |
| **frp** | no | yes | frp URL (`https://mcp.frp.example.com/mcp`) |
| **Both** | yes | yes | Both URLs are active |
| **Fallback** | yes | yes | Hot standby: both run together, only the primary URL is active. The app health-checks both public URLs every 5 seconds; if the primary fails 3x in a row (~15s) the active URL switches to the backup instantly (log + toast, no process restart) — but only if the backup is healthy, otherwise it stays on the primary — and switches back after the primary recovers 3x in a row. If the primary process already exited and the backup is healthy, the switch is instant. Default primary is Cloudflare, frp is the backup — swap it in Settings > Tunnel. |

frp setup: enter your self-hosted `frps` server address/port, subdomain, public URL, and auth token in Settings > Tunnel (token is masked and never logged). `frpc.exe` is downloaded automatically to `data\frp` by the Setup Wizard, or an `frpc.exe` already on the system PATH is accepted. Your `frps` server should have `subdomainHost` matching your domain and `transport.tls.force = true` configured.

v1.1.0 also fixes the review findings: clean shutdown of MCP/tunnel/frp processes on exit (no orphans holding port 8787), fallback failover when one tunnel dies, Setup tool list refresh after download, mode-aware Start All, tunnel mode auto-save, frp config escaping, and SHA-256 verification for self-updates. Round 3 adds: update swap rollback safety, verified tool downloads (frp zip SHA-256), thread-safe process management, mode-aware status bar/tray/OpenHealth with Copy Active URL, IsBusy-guarded individual Start/Stop, stale fallback probe discard, atomic settings save, and ArgumentList process calls. Round 4 fixes the Named Tunnel 503: the app now starts cloudflared with `--config data\cloudflared\config.yml`, so the portable ingress rules are actually used. Round 5 fixes: the correct frp checksum URL (`frp_sha256_checksums.txt`, fresh frpc downloads work again), `--credentials-file` with the resolved full path for Named Tunnels, IsBusy-locked individual Start/Stop, bounded Quick Tunnel warm-up (~30s) before fallback, a split self-update flow (download + verify, stop children, then schedule the swap), atomic process starts, and tray/pipe cleanup on every shutdown path. Round 6 fixes: `--credentials-file` after `tunnel run` with the Named Tunnel working directory `data\cloudflared`, a 3-second timeout on public health body reads so a stalled probe cannot freeze failover, zip cleanup when the frpc checksum is cancelled or extraction fails, and single-quote-tolerant credentials-path parsing. Round 7 fixes: cancelling a portable tool download now reports "Download cancelled." instead of "setup failed" (or a false success for the optional frpc download).

Redesigned with a **Zed.dev-inspired Top Tab Bar**, strict **GitHub Dark** color palette, **Ioskeley Mono** typography, **Tabler outline icons**, and a **collapsible bottom Live Log Drawer**, MCPilotUI keeps daily operations (`Start All`, `Stop All`, URL/AUTH copy, live logs) immediately accessible while organizing initial setup and configuration into distraction-free views.

---

## Screenshots

| Control Center (`Control` + Live Log Dock) | Guided 5-Step Setup (`Setup` Stepper) |
| :---: | :---: |
| <img src="docs/screenshots/control.png" alt="Control Center and Live Log Dock" /> | <img src="docs/screenshots/setup.png" alt="Guided 5-Step Setup Wizard" /> |
| **MCP Server Tools (`Tools` — 15 Default + 22 Optional)** | **Tunnel & Paths (`Settings` — Cloudflare + frp)** |
| <img src="docs/screenshots/tools.png" alt="MCP Server Tools" /> | <img src="docs/screenshots/settings.png" alt="Tunnel and Paths Settings" /> |
| **Comment-Preserving `.env` Editor (`Settings` > `.env`)** | **Self-Update & Metadata (`About`)** |
| <img src="docs/screenshots/settings-env.png" alt="MCP Server .env Editor" /> | <img src="docs/screenshots/about.png" alt="About and Self-Update" /> |

---

## Highlights

- **Zed Top Tab Bar & Collapsible Live Log Dock**
  Navigate between `Control`, `Setup`, `Tools`, `Settings`, and `About` from the frameless GitHub Dark header bar while inspecting real-time filtered logs (`All`, `MCP`, `Tunnel`, `Setup`) in the collapsible bottom drawer without switching tabs.
- **One-Click `Start All` / `Stop All` & Verified Process Control**
  Launch or stop the MCP server and the tunnels for the selected mode in one click (or from the System Tray). Stopping verifies real process-tree termination and sweeps stray `cloudflared` / `frpc` processes automatically.
- **4 Tunnel Modes: Cloudflare, frp, Both, Fallback**
  Run Cloudflare Tunnel only, frp Tunnel only, both together, or Fallback hot standby (both run, primary URL switches automatically if it fails 3x in a row). frp is self-hosted on your own droplet, independent of Cloudflare except for DNS.
- **Focused 5-Step Setup Wizard (Auto-Opened When Needed)**
  Displays one step per screen (`1. Tools`, `2. Clone & Patch`, `3. .env Config`, `4. Named Tunnel`, `5. Verify`). Automatically opens on startup if portable tools or the MCP repo are not yet initialized.
- **Modular 4-Tab Settings**
  Splits configuration into `General` (System Tray & HKCU Windows Startup), `Tunnel & Paths`, `.env Editor`, and `Cloudflare API` (optional API Token only — Account ID and Zone ID are auto-detected for deleting remote Zero Trust tunnels and DNS records cleanly).
- **100% Portable `data\` Layout**
  No legacy paths or `%AppData%` scatter. Everything (`node`, `cloudflared`, `git`, `local-mcp`, `settings.json`, certificates, and tunnel configs) lives inside `data\` next to `MCPilotUI.exe`.
- **Bundled Zero-Dependency MCP Tool Patches**
  Automatically applies the embedded **15-tool default patch** (10 upstream + 5 write tools + `AGENTS.md` auto-load) on clone, plus reversible toggles for **22 optional tools** (`download_file`, `zip_directory`, `unzip_file`, `sqlite_query`, `http_request`, `git_commit`, `move_file`, `copy_file`, `file_info`, `git_log`, `git_branch`, `read_image`, `capture_window`, `check_port`, `kill_process_on_port`, `search_files`, `git_pull`, `git_push`, `get_active_windows`, `ocr_image`, `fetch_url`, `manage_env_var`).
- **Security & Ergonomics**
  Always-masked MCP AUTH secret with one-click `Copy AUTH`, real `cloudflared tunnel list` certificate verification, Tunnel-ID DNS routing (preventing Error 1033), single-instance mutex, window state restoration, in-app GitHub Dark confirmation modal, and GitHub Releases self-update & restart.

---

## Features Overview

| Tab | Capabilities |
| :--- | :--- |
| **Control** | `Start All` / `Stop All`, independent MCP, Cloudflare Tunnel & frp Tunnel controls, Tunnel Mode selector (Cloudflare / frp / Both / Fallback) with Fallback primary selector, Named/Quick Tunnel toggle, `Copy URL` (both tunnels), masked `Copy AUTH`, `Copy Active URL`, `Open /health` (active tunnel, with 503 guard), real Cloudflare login check, and environment checklist (now including frpc) |
| **Setup** | 5-step guided stepper: portable downloads (size/speed/ETA/cancel), `git clone` + 15-tool patch, `.env` writer, browser Cloudflare login + Tunnel-ID DNS routing, and temporary `/health` verification |
| **Tools** | Live inspection of `src/tools.mjs`, 15 locked default tools + re-apply button, 22 toggleable zero-dependency optional tools with automatic `.opt.bak` backup and `node --check` syntax verification |
| **Settings** | 4 focused sub-tabs: `General` (Tray & Startup), `Tunnel & Paths`, `.env Editor` (comment-preserving), and `Cloudflare API` (optional remote Zero Trust + DNS delete & local reset) |
| **About** | Portable self-update (`Check Update` + `Update & Restart`), developer metadata, clickable App/Data folder shortcuts |

---

## Portable Setup & Directory Layout

Download either standalone `MCPilotUI.exe` or `MCPilotUI-v1.1.3-win-x64-portable.zip` (verified with their matching `.sha256` files), extract to any writable folder (including USB/external drives), and launch `MCPilotUI.exe`.

```text
MCPilotUI/
├── MCPilotUI.exe
└── data/
    ├── settings.json           # App preferences, tray/startup, window geometry, optional API token
    ├── node/                   # Portable Node.js 22.x (node.exe + node_modules)
    ├── cloudflared/            # cloudflared-windows-amd64.exe, config.yml, cert.pem, <uuid>.json
    ├── frp/                    # frpc.exe + frpc.toml (self-hosted frp tunnel, token masked, never logged)
    ├── git/                    # PortableGit (bin/git.exe or cmd/git.exe)
    ├── local-mcp/              # Cloned local MCP server (src/server.mjs, .env, .state/auth_secret)
    └── downloads/              # Temporary download staging (auto-cleaned)
```

---

## Build, Test & Publish from Source

### Prerequisites
- [Windows 10 / 11 (x64)](https://www.microsoft.com/windows)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)

### Quick Build & Test (`build.bat`)
Runs Release xUnit tests and publishes a self-contained portable single-file executable to `dist\win-x64\MCPilotUI.exe` with `MCPilotUI.exe.sha256`:

```bat
build.bat
```

Optional flags:
- `build.bat --fd` — framework-dependent single-file build (smaller binary; requires .NET 10 Desktop Runtime)
- `build.bat --no-test` — skip unit tests before publishing

### Manual Commands

```powershell
dotnet test MCPilotUI.sln -c Release
dotnet build MCPilotUI.sln -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1 -SelfContained
```

---

## Solution Architecture

```text
MCPilotUI/
├── build.bat                        # One-click Release test + portable single-file build wrapper
├── MCPilotUI.sln                    # Solution file (Core + App + Core.Tests)
├── src/
│   ├── MCPilotUI.Core/              # Pure .NET 10 services, models, Cloudflare API & embedded .mjs patches
│   └── MCPilotUI.App/               # Avalonia UI 12 MVVM desktop app, GitHub Dark theme, Tabler icons, IoskeleyMono
├── tests/
│   └── MCPilotUI.Core.Tests/        # Offline xUnit verification suite (55 tests)
├── scripts/
│   ├── publish.ps1                  # Self-contained single-file publish + SHA-256 generator
│   ├── generate_assets.py           # Font & Tabler icon extractor
│   └── generate_icon.ps1            # Custom GitHub Dark multi-size .ico + .png generator
└── .github/workflows/
    ├── ci.yml                       # Push/PR build & unit test pipeline
    └── release.yml                  # Tag-triggered portable exe/zip + SHA-256 + CHANGELOG release pipeline
```

---

## Support & Links

- **Developer:** Aozora Kenzu
- **Organization:** AKZ Team
- **Email:** [aozora@botsec.dev](mailto:aozora@botsec.dev)
- **Website:** [https://akzhub.dev](https://akzhub.dev)
- **Telegram:** [@AozoraKZ](https://t.me/AozoraKZ)
- **Repository:** [aozora-kenzu/MCPilotUI](https://github.com/aozora-kenzu/MCPilotUI)

---

## License

MIT License (Copyright (c) 2026 Aozora Kenzu / AKZ Team) — see [LICENSE](LICENSE).


# Changelog v1.1.3 - 2026-12-15

Pin mcpilot-server repo, enforce SHA-256 tool checks, and add rollback tests.

## Changed

- **Switched & pinned MCP server repository (`aozora-kenzu/mcpilot-server`):** Updated `SetupService.RepoUrl` to `https://github.com/aozora-kenzu/mcpilot-server.git`, pinned `SetupService.PinnedCommit` (`3d44048e08701154f29e4ba87b3d8c1f03bf30a6`) with detached checkout and `git rev-parse HEAD` verification after clone, and removed remaining legacy upstream naming from the bundled tool patch headers.

## Security

- **Mandatory SHA-256 verification for `cloudflared` and `PortableGit`:** Replaced the unverified `latest` fallback URL for `cloudflared` with a pinned release (`2026.12.0`) and verified fallback SHA-256 checksums for both `cloudflared` and `PortableGit` (`v2.53.0.windows.2`). `ResolveGitHubAssetAsync` now also reads GitHub asset `digest` (`sha256:...`), and `EnsureCloudflaredAsync` / `EnsureGitAsync` abort installation whenever a valid checksum is missing or mismatched.

## Added

- **Expanded xUnit regression coverage (55/55 tests):** Added tests covering end-to-end `.cmd` self-update rollback when the staged executable is missing, GitHub asset `digest` parsing and mandatory SHA-256 fallback enforcement, and `SetupService` pinned repository configuration.

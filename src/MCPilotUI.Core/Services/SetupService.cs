namespace MCPilotUI.Core.Services;

/// <summary>
/// Layanan langkah Setup Wizard dari nol sampai MCP server siap dipakai:
/// clone repo MCP + patch 15-tool, tulis .env, login & create Named Tunnel berbasis ID, serta cek /health.
/// </summary>
public sealed class SetupService
{
    public const string RepoUrl = "https://github.com/aozora-kenzu/mcpilot-server.git";

    /// <summary>Commit terverifikasi dari aozora-kenzu/mcpilot-server yang kompatibel dengan ToolPatchService.</summary>
    public const string PinnedCommit = "3d44048e08701154f29e4ba87b3d8c1f03bf30a6";

    /// <summary>Clone repo MCP dengan Git portable, pin ke commit teruji, lalu otomatis memasang patch 15-tool.</summary>
    public async Task<(bool Ok, string Detail)> CloneRepoAsync(string repoPath, Action<string> log)
    {
        var cleanRepoPath = Path.TrimEndingDirectorySeparator((repoPath ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(cleanRepoPath))
        {
            return (false, "Repo folder path cannot be empty.");
        }

        var git = PortablePaths.ResolveGitExe();
        if (Directory.Exists(Path.Combine(cleanRepoPath, ".git")))
        {
            var (patchOk, patchDetail) = await ToolPatchService.ApplyDefaultPatchAsync(cleanRepoPath, log);
            return (patchOk, $"Repo already cloned at {cleanRepoPath}. {patchDetail}");
        }

        if (Directory.Exists(cleanRepoPath) && Directory.EnumerateFileSystemEntries(cleanRepoPath).Any())
        {
            return (false, $"Folder {cleanRepoPath} already exists and is not empty. Choose an empty folder or an existing MCP repo.");
        }

        var parent = Path.GetDirectoryName(cleanRepoPath) ?? PortablePaths.DataRoot;
        var folder = Path.GetFileName(cleanRepoPath);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return (false, $"Invalid repo folder path: {repoPath}. Choose a subfolder path (not a drive root).");
        }

        Directory.CreateDirectory(parent);

        log($"Cloning mcpilot-server repository ({RepoUrl})...");
        var (exit, output) = await ProcessRunner.RunCommandAsync(
            git,
            new[] { "clone", RepoUrl, folder },
            parent,
            log,
            timeoutSeconds: 600);

        if (exit != 0)
        {
            return (false, $"git clone failed (exit {exit}). {output.Trim()}");
        }

        log($"Checking out pinned commit {PinnedCommit[..12]}...");
        var (pinExit, pinOutput) = await ProcessRunner.RunCommandAsync(
            git,
            new[] { "checkout", "--detach", PinnedCommit },
            cleanRepoPath,
            log,
            timeoutSeconds: 120);

        if (pinExit != 0)
        {
            return (false, $"git checkout {PinnedCommit[..12]} failed (exit {pinExit}). {pinOutput.Trim()}");
        }

        var (revExit, revOutput) = await ProcessRunner.RunCommandAsync(
            git,
            new[] { "rev-parse", "HEAD" },
            cleanRepoPath,
            timeoutSeconds: 30);

        var actualHead = (revOutput ?? string.Empty).Trim();
        if (revExit != 0 || !string.Equals(actualHead, PinnedCommit, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Pinned commit verification failed: expected {PinnedCommit}, got '{actualHead}'.");
        }

        if (!File.Exists(Path.Combine(cleanRepoPath, "src", "server.mjs")) ||
            !File.Exists(Path.Combine(cleanRepoPath, "src", "tools.mjs")))
        {
            return (false, $"Clone completed but src/server.mjs or src/tools.mjs was not found in {cleanRepoPath}.");
        }

        var (freshOk, freshDetail) = await ToolPatchService.ApplyDefaultPatchAsync(cleanRepoPath, log);
        return (freshOk, $"Repo cloned to {cleanRepoPath} (commit {PinnedCommit[..12]}). {freshDetail}");
    }

    /// <summary>Menulis ALLOWED_ROOTS, PUBLIC_BASE_URL, PORT, dan HOST=127.0.0.1 ke file .env repo.</summary>
    public (bool Ok, string Detail) WriteEnv(string repoPath, string allowedRoots, string publicUrl, string port)
    {
        try
        {
            if (!Directory.Exists(repoPath))
            {
                return (false, "Repo folder not found: " + repoPath);
            }

            var envPath = Path.Combine(repoPath, ".env");
            EnvFile.Set(envPath, "ALLOWED_ROOTS", allowedRoots.Trim());
            EnvFile.Set(envPath, "PUBLIC_BASE_URL", publicUrl.Trim());
            EnvFile.Set(envPath, "PORT", port.Trim());
            EnvFile.Set(envPath, "HOST", "127.0.0.1");
            return (true, ".env saved at " + envPath);
        }
        catch (Exception ex)
        {
            return (false, ".env write failed: " + ex.Message);
        }
    }

    public Task<(bool Ok, string Detail)> CloudflareLoginAsync(Action<string> log) =>
        CloudflareService.LoginAsync(log);

    /// <summary>
    /// Membuat atau memakai ulang Named Tunnel, me-route DNS memakai Tunnel ID (bukan nama),
    /// memverifikasi ID hasil route, menyalin kredensial ke data\cloudflared, dan memvalidasi config.yml.
    /// </summary>
    public async Task<(bool Ok, string Detail)> CreateTunnelAsync(
        string tunnelName,
        string domain,
        Action<string> log,
        int mcpPort = 8787)
    {
        var cloudflared = PortablePaths.ResolveCloudflaredExe();
        if (!CloudflareService.HasCert)
        {
            return (false, "Not logged in to Cloudflare yet. Complete the Cloudflare login first.");
        }

        if (string.IsNullOrWhiteSpace(tunnelName) || string.IsNullOrWhiteSpace(domain))
        {
            return (false, "Tunnel name and domain are required for a Named Tunnel.");
        }

        var startedAt = DateTime.UtcNow;
        log($"Creating tunnel '{tunnelName}'...");
        var createArgs = CloudflareService.OriginCertArgsList().Concat(new[] { "tunnel", "create", tunnelName });
        var (exit, output) = await ProcessRunner.RunCommandAsync(
            cloudflared,
            createArgs,
            PortablePaths.DataRoot,
            log,
            timeoutSeconds: 300);

        var combined = output ?? string.Empty;
        var tunnelId = CloudflareService.ParseTunnelId(combined);
        var reused = false;

        if (exit != 0 && !combined.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"tunnel create failed (exit {exit}). Output: {combined.Trim()}");
        }

        if (exit != 0)
        {
            reused = true;
            log($"Tunnel '{tunnelName}' already exists; resolving its ID...");
            tunnelId = await CloudflareService.GetTunnelIdFromListAsync(tunnelName, log);
            if (tunnelId is null)
            {
                return (false,
                    $"Tunnel '{tunnelName}' already exists, but its ID could not be resolved safely. " +
                    "Delete duplicate tunnels in Cloudflare Zero Trust or use a new unique tunnel name.");
            }
        }

        if (string.IsNullOrWhiteSpace(tunnelId))
        {
            return (false, "tunnel create succeeded but no tunnel UUID was parsed. Please retry.");
        }

        // Route DNS berdasarkan Tunnel ID agar tidak salah menunjuk tunnel lama (Error 1033)
        log($"Routing DNS '{domain}' to tunnel ID {tunnelId}...");
        var routeArgs = CloudflareService.OriginCertArgsList().Concat(new[] { "tunnel", "route", "dns", tunnelId, domain });
        var (exit2, output2) = await ProcessRunner.RunCommandAsync(
            cloudflared,
            routeArgs,
            PortablePaths.DataRoot,
            log,
            timeoutSeconds: 300);

        if (exit2 != 0)
        {
            return (false, $"tunnel route dns failed (exit {exit2}). Output: {(output2 ?? string.Empty).Trim()}");
        }

        var routedId = CloudflareService.ParseTunnelId(output2);
        if (routedId is not null && !string.Equals(routedId, tunnelId, StringComparison.OrdinalIgnoreCase))
        {
            return (false,
                $"DNS for {domain} routed to unexpected tunnel ID ({routedId}) instead of ({tunnelId}). " +
                "Delete duplicate tunnels and old DNS record in Cloudflare Zero Trust, then retry.");
        }

        var expectedCredsName = tunnelId + ".json";
        var creds = CloudflareService.FindCredentialsFileById(tunnelId);
        if (creds is null)
        {
            var newest = CloudflareService.FindNewestCredentialsFile(startedAt);
            if (newest is not null &&
                string.Equals(Path.GetFileName(newest), expectedCredsName, StringComparison.OrdinalIgnoreCase))
            {
                creds = newest;
            }
        }

        if (creds is null)
        {
            return (false,
                $"Tunnel '{tunnelName}' was {(reused ? "reused" : "created")}, but credentials file ({expectedCredsName}) was not found. " +
                "Delete the tunnel in Cloudflare Zero Trust and create it again, or place the JSON file into data\\cloudflared.");
        }

        try
        {
            creds = CloudflareService.EnsureCredentialsInPortableDir(creds, log);
        }
        catch (Exception ex)
        {
            return (false, "Could not store tunnel credentials in data\\cloudflared: " + ex.Message);
        }

        var configPath = CloudflareService.WriteTunnelConfig(tunnelName, domain, mcpPort, creds, tunnelId);
        var (valid, validDetail) = CloudflareService.ValidateConfig(domain, tunnelId, mcpPort);
        if (!valid)
        {
            return (false, "Tunnel config validation failed: " + validDetail);
        }

        return (true, $"Tunnel '{tunnelName}' ({tunnelId}) {(reused ? "reused" : "created")} and routed to {domain}. Verified: {configPath}");
    }

    /// <summary>Memeriksa endpoint /health MCP lokal saat langkah Test.</summary>
    public async Task<(bool Ok, string Detail)> TestHealthAsync(int port)
    {
        var health = await ProcessRunner.CheckHealthAsync(port);
        if (health is null)
        {
            return (false, $"No /health response on port {port}. Is the MCP server running?");
        }

        return (true, $"MCP healthy: {health.Status} - {health.ToolCount} tools. Roots: {string.Join(", ", health.AllowedRoots)}");
    }
}


using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Mengelola otentikasi Cloudflare, config.yml, kredensial tunnel (<uuid>.json),
/// dan pembacaan rahasia MCP AUTH secara 100% portable di folder data\cloudflared.
/// Tidak menyentuh folder profil sistem kecuali menyalin cert/creds baru jika cloudflared
/// menulisnya ke sana saat perintah login/create dijalankan.
/// </summary>
public static class CloudflareService
{
    public static string PortableDir => PortablePaths.CloudflaredDir;
    public static string ConfigPath => PortablePaths.CloudflaredConfigPath;
    public static string CertPath => PortablePaths.CloudflaredCertPath;

    /// <summary>Folder bawaan cloudflared hanya dipakai sebagai fallback copy saat login/create.</summary>
    private static string SystemDefaultCloudflaredDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cloudflared");

    public static bool HasCert => File.Exists(CertPath);

    public static string CertLocation =>
        HasCert ? "data\\cloudflared\\cert.pem" : "not logged in";

    /// <summary>Argumen --config dan --origincert agar cloudflared selalu memakai folder portable.</summary>
    public static string ConfigArgs() =>
        File.Exists(ConfigPath) ? $"--config \"{ConfigPath}\" " : string.Empty;

    /// <summary>Same as ConfigArgs() but as an argument list (no quoting).</summary>
    public static IEnumerable<string> ConfigArgsList() =>
        File.Exists(ConfigPath) ? new[] { "--config", ConfigPath } : Array.Empty<string>();

    public static string OriginCertArgs() =>
        File.Exists(CertPath) ? $"--origincert \"{CertPath}\" " : string.Empty;

    /// <summary>Same as OriginCertArgs() but as an argument list (no quoting).</summary>
    public static IEnumerable<string> OriginCertArgsList() =>
        File.Exists(CertPath) ? new[] { "--origincert", CertPath } : Array.Empty<string>();

    /// <summary>
    /// Membersihkan input domain/URL menjadi hostname murni tanpa skema http(s):// maupun path/slash.
    /// Mencegah URL cacat seperti "https://http://mcp.example.com".
    /// </summary>
    public static string NormalizeDomain(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // Hapus skema http(s):// berulang sebelum Uri.TryCreate agar input
        // ganda seperti "https://http://mcp.example.test" tidak dibaca sebagai Host="http".
        while (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            text = text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? text["https://".Length..]
                : text["http://".Length..];
            text = text.TrimStart();
        }

        if (Uri.TryCreate("https://" + text, UriKind.Absolute, out var uri) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.Trim().TrimEnd('.');
        }

        var slashIdx = text.IndexOfAny(['/', '?', '#']);
        if (slashIdx >= 0)
        {
            text = text[..slashIdx];
        }

        return text.Trim().TrimEnd('.');
    }

    /// <summary>Mengekstrak UUID tunnel dari keluaran CLI cloudflared.</summary>
    public static string? ParseTunnelId(string? output)
    {
        var match = Regex.Match(
            output ?? string.Empty,
            @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Value : null;
    }

    /// <summary>Mencari file kredensial <tunnelId>.json di data\cloudflared (lalu fallback folder bawaan cloudflared).</summary>
    public static string? FindCredentialsFileById(string tunnelId)
    {
        var fileName = tunnelId.Trim() + ".json";
        var portable = Path.Combine(PortableDir, fileName);
        if (File.Exists(portable))
        {
            return portable;
        }

        var fallback = Path.Combine(SystemDefaultCloudflaredDir, fileName);
        return File.Exists(fallback) ? fallback : null;
    }

    /// <summary>Mencari file *.json kredensial terbaru yang dibuat setelah waktu tertentu.</summary>
    public static string? FindNewestCredentialsFile(DateTime sinceUtc)
    {
        string? newest = null;
        var newestTime = sinceUtc;

        foreach (var dir in new[] { PortableDir, SystemDefaultCloudflaredDir })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                var written = File.GetLastWriteTimeUtc(file);
                if (written > newestTime)
                {
                    newestTime = written;
                    newest = file;
                }
            }
        }

        return newest;
    }

    /// <summary>Mencari file kredensial dengan ID, atau satu-satunya kandidat valid yang memiliki TunnelID.</summary>
    public static string? FindCredentialsFile(string? tunnelId = null)
    {
        if (!string.IsNullOrWhiteSpace(tunnelId))
        {
            var byId = FindCredentialsFileById(tunnelId);
            if (byId is not null)
            {
                return byId;
            }
        }

        string? single = null;
        var count = 0;
        if (!Directory.Exists(PortableDir))
        {
            return null;
        }

        foreach (var file in Directory.GetFiles(PortableDir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                if (json.Contains("\"TunnelID\"", StringComparison.Ordinal))
                {
                    single = file;
                    count++;
                }
            }
            catch
            {
                // Abaikan file tidak terbaca.
            }
        }

        return count == 1 ? single : null;
    }

    /// <summary>Menyalin file kredensial ke data\cloudflared apabila cloudflared sempat menulis di luar folder portable.</summary>
    public static string EnsureCredentialsInPortableDir(string credsPath, Action<string>? log = null)
    {
        Directory.CreateDirectory(PortableDir);
        var fullCreds = Path.GetFullPath(credsPath);
        var fullPortable = Path.GetFullPath(PortableDir);
        var portablePrefix = Path.TrimEndingDirectorySeparator(fullPortable) + Path.DirectorySeparatorChar;
        if (fullCreds.StartsWith(portablePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return credsPath;
        }

        var dest = Path.Combine(PortableDir, Path.GetFileName(credsPath));
        File.Copy(credsPath, dest, overwrite: true);
        log?.Invoke("Tunnel credentials copied into portable folder data\\cloudflared.");
        return dest;
    }

    /// <summary>
    /// Menyelesaikan nama tunnel ke Tunnel ID via `cloudflared tunnel list --output json`.
    /// Jika ada duplikat nama, pilih yang paling baru berdasarkan created_at; jika tidak ada tanggal, gagal dengan jelas.
    /// </summary>
    public static async Task<string?> GetTunnelIdFromListAsync(string tunnelName, Action<string>? log = null)
    {
        try
        {
            var cloudflared = PortablePaths.ResolveCloudflaredExe();
            var args = OriginCertArgsList().Concat(new[] { "tunnel", "list", "--output", "json" });
            var (exit, output) = await ProcessRunner.RunCommandAsync(
                cloudflared,
                args,
                PortablePaths.DataRoot,
                null,
                timeoutSeconds: 120);
            if (exit != 0)
            {
                return null;
            }

            return SelectNewestTunnelIdFromJson(output, tunnelName, log);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Memilih Tunnel ID dari JSON `tunnel list` (dipisah agar mudah diuji unit test).</summary>
    public static string? SelectNewestTunnelIdFromJson(string json, string tunnelName, Action<string>? log = null)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var matches = new List<(string Id, DateTimeOffset? Created)>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (!string.Equals(name, tunnelName, StringComparison.OrdinalIgnoreCase) ||
                !item.TryGetProperty("id", out var id) ||
                string.IsNullOrWhiteSpace(id.GetString()))
            {
                continue;
            }

            DateTimeOffset? created = null;
            foreach (var field in new[] { "created_at", "createdAt", "created" })
            {
                if (item.TryGetProperty(field, out var c) &&
                    c.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(c.GetString(), out var parsed))
                {
                    created = parsed;
                    break;
                }
            }

            matches.Add((id.GetString()!, created));
        }

        if (matches.Count == 0)
        {
            return null;
        }

        if (matches.Count == 1)
        {
            return matches[0].Id;
        }

        log?.Invoke($"Found {matches.Count} tunnels named '{tunnelName}' in Cloudflare; selecting the newest one.");
        var newest = matches
            .Where(m => m.Created.HasValue)
            .OrderByDescending(m => m.Created!.Value)
            .FirstOrDefault();

        if (newest.Id is not null)
        {
            return newest.Id;
        }

        log?.Invoke($"Duplicate tunnels named '{tunnelName}' lack creation dates. Remove old duplicates in Cloudflare Zero Trust.");
        return null;
    }

    /// <summary>
    /// Memvalidasi data\cloudflared\config.yml secara ketat: file ada, tunnel terisi,
    /// credentials-file ada dan cocok dengan tunnel ID, domain & port ingress sesuai.
    /// </summary>
    public static (bool Ok, string Detail) ValidateConfig(
        string? expectedDomain = null,
        string? expectedTunnelId = null,
        int? expectedPort = null)
    {
        var configPath = ConfigPath;
        if (!File.Exists(configPath))
        {
            return (false, "Missing: " + configPath);
        }

        string? tunnel = null;
        string? creds = null;
        string? hostname = null;
        int? servicePort = null;

        foreach (var rawLine in File.ReadLines(configPath))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("tunnel:", StringComparison.OrdinalIgnoreCase))
            {
                tunnel = line["tunnel:".Length..].Trim();
            }
            else if (line.StartsWith("credentials-file:", StringComparison.OrdinalIgnoreCase))
            {
                creds = line["credentials-file:".Length..].Trim().Trim('"', '\'');
            }
            else if (line.StartsWith("- hostname:", StringComparison.OrdinalIgnoreCase))
            {
                hostname = line["- hostname:".Length..].Trim();
            }
            else if (line.StartsWith("service:", StringComparison.OrdinalIgnoreCase))
            {
                var service = line["service:".Length..].Trim();
                var lastColon = service.LastIndexOf(':');
                if (lastColon >= 0 && int.TryParse(service[(lastColon + 1)..], out var port))
                {
                    servicePort = port;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(tunnel))
        {
            return (false, "config.yml has no tunnel ID or name: " + configPath);
        }

        if (string.IsNullOrWhiteSpace(creds))
        {
            return (false, "config.yml has no credentials-file: " + configPath);
        }

        // A credentials-file written as a relative path (see WriteTunnelConfig)
        // is resolved against the portable folder, not the process CWD.
        var credsPath = Path.IsPathRooted(creds) ? creds : Path.Combine(PortableDir, creds);
        if (!File.Exists(credsPath))
        {
            return (false, $"Credentials file not found: {creds} (referenced by {configPath})");
        }

        if (string.IsNullOrWhiteSpace(hostname))
        {
            return (false, "config.yml has no ingress hostname: " + configPath);
        }

        if (!string.IsNullOrWhiteSpace(expectedDomain) &&
            !string.Equals(hostname, expectedDomain, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"config.yml hostname '{hostname}' does not match expected domain '{expectedDomain}'.");
        }

        var tunnelId = !string.IsNullOrWhiteSpace(expectedTunnelId) ? expectedTunnelId.Trim() : null;
        if (tunnelId is not null)
        {
            if (!string.Equals(tunnel, tunnelId, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"config.yml tunnel '{tunnel}' does not match expected tunnel ID '{tunnelId}'.");
            }

            if (!string.Equals(Path.GetFileName(creds), tunnelId + ".json", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"config.yml credentials-file '{creds}' does not match expected '{tunnelId}.json'.");
            }
        }
        else if (Guid.TryParse(tunnel, out _) &&
                 !string.Equals(Path.GetFileName(creds), tunnel + ".json", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"config.yml credentials-file '{creds}' does not match tunnel ID '{tunnel}'.");
        }

        if (expectedPort.HasValue && servicePort.HasValue && servicePort.Value != expectedPort.Value)
        {
            return (false, $"config.yml ingress port {servicePort.Value} does not match expected MCP port {expectedPort.Value}.");
        }

        return (true, $"{configPath} (tunnel {tunnel}, {hostname})");
    }

    public static string? ReadConfigDomain(string configPath)
    {
        if (!File.Exists(configPath))
        {
            return null;
        }

        foreach (var rawLine in File.ReadLines(configPath))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("- hostname:", StringComparison.OrdinalIgnoreCase))
            {
                return line["- hostname:".Length..].Trim();
            }
        }

        return null;
    }

    public static string? ReadConfigTunnel(string configPath)
    {
        if (!File.Exists(configPath))
        {
            return null;
        }

        foreach (var rawLine in File.ReadLines(configPath))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("tunnel:", StringComparison.OrdinalIgnoreCase))
            {
                return line["tunnel:".Length..].Trim();
            }
        }

        return null;
    }

    /// <summary>Resolves the credentials-file value from config.yml to a full
    /// path. A relative value is resolved against the portable folder
    /// data\cloudflared (see WriteTunnelConfig), NOT against the process
    /// working directory — cloudflared resolves a relative credentials-file
    /// against its CWD, so callers must pass this full path via
    /// --credentials-file. Returns null when the config has no
    /// credentials-file entry.</summary>
    public static string? ResolveCredentialsFullPath()
    {
        if (!File.Exists(ConfigPath))
        {
            return null;
        }

        try
        {
            string? creds = null;
            foreach (var rawLine in File.ReadLines(ConfigPath))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("credentials-file:", StringComparison.OrdinalIgnoreCase))
                {
                    // Kutip ganda maupun tunggal (config editan manual):
                    // Trim('"') saja meninggalkan ' di sekitar path.
                    creds = line["credentials-file:".Length..].Trim().Trim('"', '\'');
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(creds))
            {
                return null;
            }

            return Path.GetFullPath(Path.IsPathRooted(creds) ? creds : Path.Combine(PortableDir, creds));
        }
        catch
        {
            // config.yml hilang/terkunci di tengah baca, atau karakter
            // path tidak valid: gagal bersih (null) daripada melempar.
            // Pemanggil (StartTunnelCoreAsync) menolak start dengan
            // pesan yang jelas bila full path tidak didapat.
            return null;
        }
    }

    /// <summary>Menulis data\cloudflared\config.yml memakai Tunnel ID agar tidak ambigu.</summary>
    public static string WriteTunnelConfig(string tunnelName, string domain, int port, string credentialsFile, string? tunnelId = null)
    {
        Directory.CreateDirectory(PortableDir);
        // Store the credentials path relative to the portable folder when it
        // lives inside it: an absolute path breaks portability when the whole
        // app folder moves to another drive/folder.
        var credsValue = credentialsFile;
        try
        {
            var fullCreds = Path.GetFullPath(credentialsFile);
            var fullPortable = Path.GetFullPath(PortableDir);
            // Bandingkan dengan separator direktori di akhir: tanpa itu folder
            // saudara seperti data\cloudflared-backup ikut lolos prefix.
            var portablePrefix = Path.TrimEndingDirectorySeparator(fullPortable) + Path.DirectorySeparatorChar;
            if (fullCreds.StartsWith(portablePrefix, StringComparison.OrdinalIgnoreCase))
            {
                credsValue = Path.GetRelativePath(PortableDir, fullCreds);
            }
        }
        catch
        {
            credsValue = credentialsFile;
        }

        var lines = new[]
        {
            "tunnel: " + (string.IsNullOrWhiteSpace(tunnelId) ? tunnelName.Trim() : tunnelId.Trim()),
            "credentials-file: " + credsValue,
            "ingress:",
            "  - hostname: " + domain.Trim(),
            "    service: http://127.0.0.1:" + port,
            "  - service: http_status:404",
        };
        File.WriteAllLines(ConfigPath, lines);
        return ConfigPath;
    }

    /// <summary>Membaca Tunnel ID, domain, dan AccountTag (jika ada di file kredensial) dari konfigurasi portable.</summary>
    public static bool TryGetPortableTunnelInfo(out string? tunnelId, out string? domain, out string? accountId)
    {
        tunnelId = null;
        domain = null;
        accountId = null;
        if (!File.Exists(ConfigPath))
        {
            return false;
        }

        var tunnel = ReadConfigTunnel(ConfigPath);
        domain = ReadConfigDomain(ConfigPath);
        if (Guid.TryParse(tunnel, out _))
        {
            tunnelId = tunnel;
            accountId = TryReadAccountTagFromCredentials(tunnelId);
            return true;
        }

        return !string.IsNullOrWhiteSpace(domain);
    }

    /// <summary>Membaca AccountTag (Account ID Cloudflare) dari file kredensial tunnel *.json portable.</summary>
    public static string? TryReadAccountTagFromCredentials(string? tunnelId)
    {
        var credsPath = FindCredentialsFile(tunnelId);
        if (credsPath is null || !File.Exists(credsPath))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(credsPath));
            var root = doc.RootElement;
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name.Equals("AccountTag", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    var val = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
            }
        }
        catch
        {
            // Abaikan bila file kredensial tidak valid.
        }

        return null;
    }

    /// <summary>
    /// Menentukan apakah cert.pem dari folder profil default perlu disalin ke folder portable
    /// setelah `cloudflared tunnel login` selesai sukses (mendukung login baru maupun re-login).
    /// </summary>
    public static bool ShouldCopyDefaultCertToPortable(
        bool portableExists,
        DateTime portableWriteUtc,
        bool defaultExists,
        DateTime defaultWriteUtc,
        DateTime loginStartedUtc)
    {
        if (!defaultExists)
        {
            return false;
        }

        if (!portableExists)
        {
            return true;
        }

        // Saat re-login: salin cert baru bila folder profil default baru saja
        // diperbarui selama sesi login ini dan lebih baru dari cert portable.
        var threshold = loginStartedUtc.AddSeconds(-2);
        return defaultWriteUtc >= threshold && defaultWriteUtc >= portableWriteUtc;
    }

    /// <summary>
    /// Menjalankan `cloudflared tunnel login` di browser pengguna lalu memastikan cert.pem
    /// berada di folder portable data\cloudflared\cert.pem.
    /// </summary>
    public static async Task<(bool Ok, string Detail)> LoginAsync(Action<string> log)
    {
        var cloudflared = PortablePaths.ResolveCloudflaredExe();
        Directory.CreateDirectory(PortableDir);
        log("Opening browser for manual Cloudflare login...");
        log("Certificate will be stored in data\\cloudflared\\cert.pem.");

        var startedAtUtc = DateTime.UtcNow;
        var (exit, output) = await ProcessRunner.RunCommandAsync(
            cloudflared,
            new[] { "tunnel", "login" },
            PortableDir,
            log,
            timeoutSeconds: 600);

        // If the login itself failed (user cancelled / browser closed), do NOT
        // copy an old cert.pem from the system profile: that would report a
        // successful login that never happened.
        if (exit != 0)
        {
            return (false, $"Login did not finish (exit {exit}). cert.pem was not created. Output: {output.Trim()}");
        }

        // Jika cloudflared menulis cert.pem ke folder profil default (baik login pertama
        // maupun re-login saat cert.pem lama masih ada), salin ke folder portable.
        var defaultCert = Path.Combine(SystemDefaultCloudflaredDir, "cert.pem");
        var defaultExists = File.Exists(defaultCert);
        var portableExists = File.Exists(CertPath);
        var defaultWriteUtc = defaultExists ? File.GetLastWriteTimeUtc(defaultCert) : DateTime.MinValue;
        var portableWriteUtc = portableExists ? File.GetLastWriteTimeUtc(CertPath) : DateTime.MinValue;
        if (ShouldCopyDefaultCertToPortable(portableExists, portableWriteUtc, defaultExists, defaultWriteUtc, startedAtUtc))
        {
            try
            {
                File.Copy(defaultCert, CertPath, overwrite: true);
                log(portableExists
                    ? "Updated cert.pem in portable folder data\\cloudflared\\cert.pem."
                    : "Copied cert.pem into portable folder data\\cloudflared\\cert.pem.");
            }
            catch (Exception ex)
            {
                log("Could not copy cert.pem into portable folder: " + ex.Message);
            }
        }

        if (HasCert)
        {
            return (true, $"Cloudflare login complete ({CertLocation}).");
        }

        return (false, $"Login did not finish (exit {exit}). cert.pem was not created. Output: {output.Trim()}");
    }

    /// <summary>
    /// Memverifikasi login Cloudflare secara nyata dengan menjalankan `cloudflared tunnel list`,
    /// bukan sekadar mengecek keberadaan file cert.pem.
    /// </summary>
    public static async Task<(bool Ok, string Detail)> CheckLoginAsync(Action<string>? log = null)
    {
        if (!HasCert)
        {
            return (false, "Not logged in yet - cert.pem not found in data\\cloudflared.");
        }

        log?.Invoke("Verifying Cloudflare certificate with `cloudflared tunnel list`...");
        var cloudflared = PortablePaths.ResolveCloudflaredExe();
        var (exit, output) = await ProcessRunner.RunCommandAsync(
            cloudflared,
            OriginCertArgsList().Concat(["tunnel", "list", "--output", "json"]),
            PortablePaths.DataRoot,
            null,
            timeoutSeconds: 120);

        var text = (output ?? string.Empty).Trim();
        if (exit != 0)
        {
            var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "unknown error";
            return (false, $"cert.pem found ({CertLocation}) but rejected by Cloudflare: {firstLine}");
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var count = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0;
            return (true, $"Verified ({CertLocation}) - {count} {(count == 1 ? "tunnel" : "tunnels")} in account.");
        }
        catch
        {
            return (false, $"cert.pem exists ({CertLocation}) but `tunnel list` returned an unreadable response.");
        }
    }

    /// <summary>Menghapus config.yml, cert.pem, dan *.json di data\cloudflared saja.</summary>
    public static (int DeletedCount, string[] DeletedFiles) DeleteLocalCloudflaredSettings()
    {
        var deleted = new List<string>();
        if (!Directory.Exists(PortableDir))
        {
            return (0, Array.Empty<string>());
        }

        foreach (var name in new[] { "config.yml", "cert.pem" })
        {
            var path = Path.Combine(PortableDir, name);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    deleted.Add(name);
                }
            }
            catch
            {
                // Lanjutkan menghapus file lainnya.
            }
        }

        foreach (var file in Directory.GetFiles(PortableDir, "*.json"))
        {
            try
            {
                File.Delete(file);
                deleted.Add(Path.GetFileName(file));
            }
            catch
            {
                // Lanjutkan menghapus file lainnya.
            }
        }

        return (deleted.Count, deleted.ToArray());
    }

    /// <summary>
    /// Membaca MCP AUTH secret dari .state\auth_secret di dalam folder repo portable.
    /// Nilai asli hanya disimpan di memori untuk tombol Copy AUTH dan tidak pernah di-log.
    /// </summary>
    public static string? TryReadMcpAuthSecret(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return null;
        }

        var path = Path.Combine(repoPath, ".state", "auth_secret");
        try
        {
            if (File.Exists(path))
            {
                var secret = File.ReadAllText(path).Trim();
                return string.IsNullOrWhiteSpace(secret) ? null : secret;
            }
        }
        catch
        {
            // Abaikan error pembacaan file secret.
        }

        return null;
    }

    /// <summary>Menyensor rahasia AUTH agar aman saat tangkapan layar (5 awal + titik + 5 akhir).</summary>
    public static string MaskAuthSecret(string secret) =>
        secret.Length <= 10
            ? new string('*', secret.Length)
            : secret[..5] + new string('*', 10) + secret[^5..];
}


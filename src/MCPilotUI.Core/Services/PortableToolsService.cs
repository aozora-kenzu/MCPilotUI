using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MCPilotUI.Core.Models;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Mengunduh dan memverifikasi tool portable (Node.js 22.x, cloudflared, PortableGit)
/// ke folder data\ di sebelah executable tanpa mengubah PATH sistem.
/// </summary>
public sealed class PortableToolsService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    static PortableToolsService()
    {
        var ver = AppUpdateService.GetCurrentVersionTag().TrimStart('v');
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"MCPilotUI/{ver}");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public const string FallbackNodeVersion = "22.20.0";
    public const string FallbackCloudflaredTag = "2026.12.0";
    public const string FallbackCloudflaredFileName = "cloudflared-windows-amd64.exe";
    public const string FallbackCloudflaredSha256 = "d0e5ea55d46d0d28e5b55029f5a960b08751594634eb75e43652aeeb0082bcba";
    public const string FallbackGitVersion = "2.53.0.2";
    public const string FallbackGitTag = "v2.53.0.windows.2";
    public const string FallbackGitSha256 = "5f4f76c7d5036ea3b29fbadedcc510733b3a0ee8da57a36796e2e57a466be964";

    private const string NodeIndexUrl = "https://nodejs.org/dist/index.json";
    private const string CloudflaredFallbackUrl =
        $"https://github.com/cloudflare/cloudflared/releases/download/{FallbackCloudflaredTag}/{FallbackCloudflaredFileName}";
    private const string GitHubApiBase = "https://api.github.com/repos/";

    private static string NodeZipUrl(string v) => $"https://nodejs.org/dist/v{v}/node-v{v}-win-x64.zip";
    private static string NodeChecksumsUrl(string v) => $"https://nodejs.org/dist/v{v}/SHASUMS256.txt";
    private static string GitFallbackUrl(string file) => $"https://github.com/git-for-windows/git/releases/download/{FallbackGitTag}/{file}";

    public static bool IsPortableGit64Asset(string assetName) =>
        !string.IsNullOrWhiteSpace(assetName) &&
        assetName.StartsWith("PortableGit-", StringComparison.OrdinalIgnoreCase) &&
        assetName.EndsWith("-64-bit.7z.exe", StringComparison.OrdinalIgnoreCase);

    public static bool IsCloudflaredWindowsAmd64Asset(string assetName) =>
        string.Equals(assetName?.Trim(), "cloudflared-windows-amd64.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Mengecek status keempat tool portable (Node.js, cloudflared, frpc, Git) di data\ secara paralel.</summary>
    public async Task<List<PrereqItem>> CheckAsync()
    {
        static async Task<PrereqItem> CheckOneAsync(string displayName, string? portableExe, string systemExe, string portableLabel, string missingDetail)
        {
            var portableVer = portableExe is not null
                ? await ProcessRunner.GetVersionAsync(portableExe)
                : null;
            if (portableVer is not null)
            {
                return new PrereqItem(displayName, $"{portableVer} (portable: {portableLabel})", true);
            }

            var sys = await ProcessRunner.GetVersionAsync(systemExe);
            return new PrereqItem(
                displayName,
                sys is not null ? $"{sys} (system PATH - portable not downloaded yet)" : missingDetail,
                sys is not null);
        }

        var items = await Task.WhenAll(
            CheckOneAsync("Node.js", PortablePaths.HasPortableNode ? PortablePaths.NodeExe : null, "node", @"data\node", "Missing - click Download Missing Tools"),
            CheckOneAsync("cloudflared", PortablePaths.HasPortableCloudflared ? PortablePaths.CloudflaredExe : null, "cloudflared", @"data\cloudflared", "Missing - click Download Missing Tools"),
            CheckOneAsync("frpc", PortablePaths.HasPortableFrpc ? PortablePaths.FrpcExe : null, "frpc", @"data\frp", "Missing - click Download Missing Tools (optional, only for frp tunnel)"),
            CheckOneAsync("Git", PortablePaths.GitExe, "git", @"data\git", "Missing - click Download Missing Tools"));

        return items.ToList();
    }

    /// <summary>Checks whether a portable tool binary actually runs
    /// (not just "the file exists"): a corrupt/partial binary must not be
    /// treated as a healthy tool.</summary>
    public static async Task<bool> IsPortableToolHealthyAsync(string exe) =>
        await ProcessRunner.GetVersionAsync(exe) is not null;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken token)
    {
        await using var stream = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        return Convert.ToHexString(await sha.ComputeHashAsync(stream, token)).ToLowerInvariant();
    }

    /// <summary>
    /// Mengekstrak SHA-256 (64 karakter hex) milik nama berkas eksak dari body rilis GitHub
    /// atau berkas sha256sum (mendukung format `file: hash`, tabel Markdown `| file | hash |`,
    /// dan `hash  file`). Menolak nama berkas yang hanya cocok parsial seperti `.exe.sha256`.
    /// </summary>
    public static string? ParseReleaseBodySha256(string? body, string fileName)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var filePattern = new Regex(
            @"(?<![A-Za-z0-9._-])" + Regex.Escape(fileName.Trim()) + @"(?![A-Za-z0-9._-])",
            RegexOptions.IgnoreCase);
        var hashPattern = new Regex(@"(?<![0-9a-fA-F])([0-9a-fA-F]{64})(?![0-9a-fA-F])");

        foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimStart('\uFEFF');
            if (!filePattern.IsMatch(line))
            {
                continue;
            }

            var hashMatch = hashPattern.Match(line);
            if (hashMatch.Success)
            {
                return hashMatch.Groups[1].Value.ToLowerInvariant();
            }
        }

        return null;
    }

    private static readonly Regex StrictSha256Regex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    /// <summary>Memeriksa apakah string berupa SHA-256 hex 64 karakter yang valid.</summary>
    public static bool IsValidSha256(string? value) =>
        !string.IsNullOrWhiteSpace(value) && StrictSha256Regex.IsMatch(value.Trim());

    /// <summary>Mengekstrak SHA-256 dari field `digest` aset GitHub Releases (format `sha256:&lt;64-hex&gt;`).</summary>
    public static string? ParseAssetDigestSha256(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var trimmed = digest.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["sha256:".Length..].Trim();
        }

        return IsValidSha256(trimmed) ? trimmed.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Memilih aset hasil resolusi GitHub API hanya jika SHA-256 tersedia dan valid;
    /// jika tidak, jatuh kembali ke URL + SHA-256 rilis ter-pin agar tidak ada binary yang dipasang tanpa checksum.
    /// </summary>
    public static (string DownloadUrl, string FileName, string ExpectedSha256, bool UsedFallback) ResolveVerifiedDownload(
        (string DownloadUrl, string FileName, string? ExpectedSha256)? resolved,
        string fallbackUrl,
        string fallbackFileName,
        string fallbackSha256)
    {
        if (resolved is { } item &&
            !string.IsNullOrWhiteSpace(item.DownloadUrl) &&
            !string.IsNullOrWhiteSpace(item.FileName) &&
            IsValidSha256(item.ExpectedSha256))
        {
            return (item.DownloadUrl, item.FileName, item.ExpectedSha256!.Trim().ToLowerInvariant(), false);
        }

        return (fallbackUrl, fallbackFileName, fallbackSha256.Trim().ToLowerInvariant(), true);
    }

    /// <summary>Memverifikasi berkas lokal terhadap SHA-256 wajib (menolak hash kosong/invalid maupun tidak cocok).</summary>
    public static async Task<(bool Ok, string Detail)> VerifyFileSha256Async(
        string filePath,
        string? expectedSha,
        string toolLabel,
        CancellationToken token = default)
    {
        if (!IsValidSha256(expectedSha))
        {
            return (false, $"{toolLabel} SHA-256 checksum is missing or invalid - installation aborted.");
        }

        var actualSha = await ComputeFileSha256Async(filePath, token);
        if (!string.Equals(actualSha, expectedSha!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"{toolLabel} SHA-256 mismatch - download may be corrupted or tampered.");
        }

        return (true, $"{toolLabel} SHA-256 verified.");
    }

    /// <summary>Memverifikasi SHA-256 zip Node.js terhadap berkas resmi SHASUMS256.txt.</summary>
    public async Task<(bool Ok, string Detail)> VerifyNodeZipChecksumAsync(string version, string zipPath, string zipFileName, CancellationToken token = default)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            reqCts.CancelAfter(TimeSpan.FromSeconds(30));
            var text = await Http.GetStringAsync(NodeChecksumsUrl(version), reqCts.Token);
            var expected = ParseFrpChecksumText(text, zipFileName);
            if (expected is null)
            {
                return (false, "Node.js SHASUMS256.txt does not list " + zipFileName + ".");
            }

            var actual = await ComputeFileSha256Async(zipPath, token);
            return actual == expected
                ? (true, "Node.js zip SHA-256 verified.")
                : (false, "Node.js zip SHA-256 mismatch - download may be corrupted.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "Node.js checksum verification failed: " + ex.Message);
        }
    }

    /// <summary>Verifies a downloaded frp zip against the official SHA-256
    /// checksums published by the frp project (frp_sha256_checksums.txt —
    /// NOTE: no version in the file name; frp_{version}_checksums.txt
    /// does not exist and returns HTTP 404).</summary>
    public async Task<(bool Ok, string Detail)> VerifyFrpZipChecksumAsync(string zipPath, CancellationToken token = default)
    {
        try
        {
            var text = await Http.GetStringAsync(FrpService.FrpChecksumsUrl, token);
            var expected = ParseFrpChecksumText(text, FrpService.FrpZipFileName);
            if (expected is null)
            {
                return (false, "frp checksum file does not list " + FrpService.FrpZipFileName + ".");
            }

            var hash = await ComputeFileSha256Async(zipPath, token);
            return hash == expected
                ? (true, "frp zip SHA-256 verified.")
                : (false, "frp zip SHA-256 mismatch - download may be corrupted.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "frp zip checksum verification failed: " + ex.Message);
        }
    }

    /// <summary>Extracts the expected SHA-256 hash for a zip file from the
    /// frp checksums file (testable without a network call). Handles the
    /// sha256sum format ("&lt;hash&gt;  &lt;file&gt;" or "&lt;hash&gt; *&lt;file&gt;")
    /// and strips a leading BOM (U+FEFF) that Trim() alone does not remove.</summary>
    public static string? ParseFrpChecksumText(string? text, string zipFileName)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && string.Equals(parts[1].Trim().TrimStart('*'), zipFileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].Trim().TrimStart('\uFEFF').ToLowerInvariant();
            }
        }

        return null;
    }

    /// <summary>Mengunduh file dengan laporan progres (ukuran, persen, kecepatan, ETA).
    /// Downloads go to a .downloading file first and are moved into place only
    /// after the full stream completes, so an interrupted download never leaves
    /// a half-written binary that looks "present" to the next run.</summary>
    public async Task DownloadFileAsync(
        string url,
        string destination,
        string fileName,
        IProgress<DownloadProgress>? progress,
        CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var tempPath = destination + ".downloading";
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await using var file = File.Create(tempPath);

            var buffer = new byte[81920];
            long read = 0;
            var started = DateTime.UtcNow;
            var lastReport = DateTime.MinValue;

            void Report(bool force = false)
            {
                var now = DateTime.UtcNow;
                if (!force && (now - lastReport).TotalMilliseconds < 250)
                {
                    return;
                }

                lastReport = now;
                var elapsed = Math.Max((now - started).TotalSeconds, 0.01);
                var speed = read / elapsed;
                var percent = total > 0 ? (double)read / total : -1;
                var eta = total > 0 && speed > 0 ? (total - read) / speed : -1;
                progress?.Report(new DownloadProgress(fileName, total, read, percent, speed, eta));
            }

            Report(force: true);
            int n;
            while ((n = await stream.ReadAsync(buffer, token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, n), token);
                read += n;
                Report();
            }

            Report(force: true);
            // Close the temp file before moving it: on Windows a move of an
            // open file fails with an IOException.
            await file.DisposeAsync();
            // Tolak file terpotong: koneksi yang putus bersih sebelum
            // Content-Length tercapai tidak boleh menghasilkan file target.
            if (total > 0 && read != total)
            {
                TryDeleteFile(tempPath);
                throw new InvalidDataException($"Download incomplete: received {read} of {total} bytes for {fileName}.");
            }

            File.Move(tempPath, destination, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            // Batal/error: jangan sisakan file .downloading setengah jadi.
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception)
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>Menentukan versi Node.js 22.x terbaru dari index resmi, fallback ke versi ter-pin.</summary>
    public async Task<string> ResolveNodeVersionAsync(CancellationToken token = default)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            reqCts.CancelAfter(TimeSpan.FromSeconds(20));
            var json = await Http.GetStringAsync(NodeIndexUrl, reqCts.Token);
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var version = item.GetProperty("version").GetString() ?? string.Empty;
                if (version.StartsWith("v22.", StringComparison.Ordinal))
                {
                    return version.TrimStart('v');
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fallback ke versi stabil ter-pin jika offline / gagal query.
        }

        return FallbackNodeVersion;
    }

    /// <summary>Mencari URL aset rilis terbaru di GitHub Releases API.</summary>
    public async Task<string?> ResolveGitHubAssetAsync(string owner, string repo, string assetNameContains, CancellationToken token = default)
    {
        var resolved = await ResolveGitHubAssetAsync(
            owner,
            repo,
            name => name.Contains(assetNameContains, StringComparison.OrdinalIgnoreCase),
            token);
        return resolved?.DownloadUrl;
    }

    /// <summary>Mencari URL, nama file eksak, dan SHA-256 dari body rilis GitHub berdasarkan predikat nama aset.</summary>
    public async Task<(string DownloadUrl, string FileName, string? ExpectedSha256)?> ResolveGitHubAssetAsync(
        string owner,
        string repo,
        Func<string, bool> namePredicate,
        CancellationToken token = default,
        string? tag = null)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            reqCts.CancelAfter(TimeSpan.FromSeconds(20));
            var url = string.IsNullOrWhiteSpace(tag)
                ? $"{GitHubApiBase}{owner}/{repo}/releases/latest"
                : $"{GitHubApiBase}{owner}/{repo}/releases/tags/{Uri.EscapeDataString(tag)}";
            var json = await Http.GetStringAsync(url, reqCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (string.IsNullOrWhiteSpace(tag) &&
                root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean())
            {
                return null;
            }

            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                if (namePredicate(name))
                {
                    var dlUrl = asset.GetProperty("browser_download_url").GetString();
                    if (!string.IsNullOrWhiteSpace(dlUrl))
                    {
                        var digest = asset.TryGetProperty("digest", out var digestEl) ? digestEl.GetString() : null;
                        var sha = ParseAssetDigestSha256(digest) ?? ParseReleaseBodySha256(body, name);
                        return (dlUrl, name, sha);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        return null;
    }

    /// <summary>Memastikan Node.js portable tersedia di data\node (ekstraksi rekursif penuh + verifikasi SHA-256).</summary>
    public async Task<(bool Ok, string Detail)> EnsureNodeAsync(
        IProgress<DownloadProgress>? progress,
        Action<string> log,
        CancellationToken token)
    {
        if (PortablePaths.HasPortableNode)
        {
            var existingVersion = await ProcessRunner.GetVersionAsync(PortablePaths.NodeExe);
            if (existingVersion is not null)
            {
                return (true, "Node.js already present: " + existingVersion);
            }

            // A present-but-broken binary must not block a fresh download.
            TryDeleteFile(PortablePaths.NodeExe);
            log("Node.js portable file is corrupt (version check failed) - re-downloading.");
        }

        var version = await ResolveNodeVersionAsync(token);
        var fileName = $"node-v{version}-win-x64.zip";
        var url = NodeZipUrl(version);
        log($"Downloading Node.js v{version} portable (~36 MB)...");
        var zipPath = Path.Combine(PortablePaths.DownloadsDir, fileName);

        try
        {
            await DownloadFileAsync(url, zipPath, fileName, progress, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "Node.js download failed: " + ex.Message);
        }

        bool checksumOk;
        string checksumDetail;
        try
        {
            (checksumOk, checksumDetail) = await VerifyNodeZipChecksumAsync(version, zipPath, fileName, token);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(zipPath);
            throw;
        }

        if (!checksumOk)
        {
            TryDeleteFile(zipPath);
            return (false, checksumDetail);
        }

        log(checksumDetail);

        var extractTo = Path.Combine(PortablePaths.DownloadsDir, "node-extract");
        try
        {
            TryDeleteDirectory(extractTo);
            ZipFile.ExtractToDirectory(zipPath, extractTo);
            var inner = Path.Combine(extractTo, $"node-v{version}-win-x64");
            if (!Directory.Exists(inner))
            {
                return (false, $"Node.js zip extracted but folder node-v{version}-win-x64 not found.");
            }

            CopyDirectoryRecursive(inner, PortablePaths.NodeDir);
        }
        catch (Exception ex)
        {
            return (false, "Node.js extract failed: " + ex.Message);
        }
        finally
        {
            TryDeleteFile(zipPath);
            TryDeleteDirectory(extractTo);
        }

        var verified = await ProcessRunner.GetVersionAsync(PortablePaths.NodeExe);
        return verified is not null
            ? (true, "Node.js portable ready: " + verified)
            : (false, "Node.js extracted but node.exe failed to run.");
    }

    /// <summary>Memastikan cloudflared portable tersedia di data\cloudflared (dengan verifikasi SHA-256 rilis).</summary>
    public async Task<(bool Ok, string Detail)> EnsureCloudflaredAsync(
        IProgress<DownloadProgress>? progress,
        Action<string> log,
        CancellationToken token)
    {
        if (PortablePaths.HasPortableCloudflared)
        {
            var existingVersion = await ProcessRunner.GetVersionAsync(PortablePaths.CloudflaredExe);
            if (existingVersion is not null)
            {
                return (true, "cloudflared already present: " + existingVersion);
            }

            TryDeleteFile(PortablePaths.CloudflaredExe);
            log("cloudflared portable file is corrupt (version check failed) - re-downloading.");
        }

        var resolved = await ResolveGitHubAssetAsync("cloudflare", "cloudflared", IsCloudflaredWindowsAmd64Asset, token);
        var (url, fileName, expectedSha, usedFallback) = ResolveVerifiedDownload(
            resolved,
            CloudflaredFallbackUrl,
            FallbackCloudflaredFileName,
            FallbackCloudflaredSha256);
        if (usedFallback)
        {
            log($"Using pinned cloudflared release {FallbackCloudflaredTag} with verified SHA-256 fallback.");
        }

        log("Downloading cloudflared portable (~50 MB)...");
        Directory.CreateDirectory(PortablePaths.CloudflaredDir);
        var stagedPath = Path.Combine(PortablePaths.DownloadsDir, fileName);

        try
        {
            await DownloadFileAsync(url, stagedPath, fileName, progress, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "cloudflared download failed: " + ex.Message);
        }

        try
        {
            var (checksumOk, checksumDetail) = await VerifyFileSha256Async(stagedPath, expectedSha, "cloudflared", token);
            if (!checksumOk)
            {
                TryDeleteFile(stagedPath);
                return (false, checksumDetail);
            }

            log(checksumDetail);
            File.Move(stagedPath, PortablePaths.CloudflaredExe, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(stagedPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(stagedPath);
            return (false, "cloudflared install failed: " + ex.Message);
        }

        var verified = await ProcessRunner.GetVersionAsync(PortablePaths.CloudflaredExe);
        if (verified is null)
        {
            TryDeleteFile(PortablePaths.CloudflaredExe);
            return (false, "cloudflared downloaded but failed to run.");
        }

        return (true, "cloudflared portable ready: " + verified);
    }

    /// <summary>Memastikan frpc portable tersedia di data\frp (ekstraksi zip frp 0.72.1).</summary>
    public async Task<(bool Ok, string Detail)> EnsureFrpcAsync(
        IProgress<DownloadProgress>? progress,
        Action<string> log,
        CancellationToken token)
    {
        if (PortablePaths.HasPortableFrpc)
        {
            var existingVersion = await ProcessRunner.GetVersionAsync(PortablePaths.FrpcExe);
            if (existingVersion is not null)
            {
                return (true, "frpc already present: " + existingVersion);
            }

            TryDeleteFile(PortablePaths.FrpcExe);
            log("frpc portable file is corrupt (version check failed) - re-downloading.");
        }

        log("Downloading frpc portable (~20 MB)...");
        var zipPath = Path.Combine(PortablePaths.DownloadsDir, FrpService.FrpZipFileName);
        try
        {
            await DownloadFileAsync(FrpService.FrpDownloadUrl, zipPath, FrpService.FrpZipFileName, progress, token);
        }
        catch (OperationCanceledException)
        {
            // Pembatalan harus diteruskan, bukan ditelan jadi "download
            // failed": DownloadToolsAsync menangkapnya sebagai
            // "Download cancelled.".
            throw;
        }
        catch (Exception ex)
        {
            return (false, "frpc download failed: " + ex.Message);
        }

        bool checksumOk;
        string checksumDetail;
        try
        {
            (checksumOk, checksumDetail) = await VerifyFrpZipChecksumAsync(zipPath, token);
        }
        catch (OperationCanceledException)
        {
            // Cancel tepat saat verifikasi checksum: hapus zip yang
            // tertinggal di data\downloads, lalu teruskan pembatalan
            // (bukan ditelan jadi sukses/gagal biasa).
            TryDeleteFile(zipPath);
            throw;
        }

        if (!checksumOk)
        {
            TryDeleteFile(zipPath);
            return (false, checksumDetail);
        }

        log(checksumDetail);

        var extractTo = Path.Combine(PortablePaths.DownloadsDir, "frp-extract");
        try
        {
            TryDeleteDirectory(extractTo);
            ZipFile.ExtractToDirectory(zipPath, extractTo);
            var inner = Path.Combine(extractTo, FrpService.FrpZipInnerFolder, "frpc.exe");
            if (!File.Exists(inner))
            {
                return (false, "frpc zip extracted but frpc.exe not found.");
            }

            Directory.CreateDirectory(PortablePaths.FrpDir);
            File.Copy(inner, PortablePaths.FrpcExe, overwrite: true);
        }
        catch (Exception ex)
        {
            return (false, "frpc extract failed: " + ex.Message);
        }
        finally
        {
            TryDeleteFile(zipPath);
            TryDeleteDirectory(extractTo);
        }

        var verified = await ProcessRunner.GetVersionAsync(PortablePaths.FrpcExe);
        return verified is not null
            ? (true, "frpc portable ready: " + verified)
            : (false, "frpc extracted but frpc.exe failed to run.");
    }

    /// <summary>Memastikan PortableGit 64-bit tersedia di data\git (verifikasi SHA-256 + ekstraksi SFX).</summary>
    public async Task<(bool Ok, string Detail)> EnsureGitAsync(
        IProgress<DownloadProgress>? progress,
        Action<string> log,
        CancellationToken token)
    {
        if (PortablePaths.HasPortableGit)
        {
            var existingVersion = await ProcessRunner.GetVersionAsync(PortablePaths.GitExe!);
            if (existingVersion is not null)
            {
                return (true, "Git already present: " + existingVersion);
            }

            TryDeleteFile(PortablePaths.GitExe!);
            log("PortableGit file is corrupt (version check failed) - re-downloading.");
        }

        var fallbackFileName = $"PortableGit-{FallbackGitVersion}-64-bit.7z.exe";
        var resolved = await ResolveGitHubAssetAsync("git-for-windows", "git", IsPortableGit64Asset, token)
            ?? await ResolveGitHubAssetAsync("git-for-windows", "git", IsPortableGit64Asset, token, tag: FallbackGitTag);
        var (url, fileName, expectedSha, usedFallback) = ResolveVerifiedDownload(
            resolved,
            GitFallbackUrl(fallbackFileName),
            fallbackFileName,
            FallbackGitSha256);
        if (usedFallback)
        {
            log($"Using pinned PortableGit release {FallbackGitTag} with verified SHA-256 fallback.");
        }

        log($"Downloading {fileName} (~70 MB)...");
        var sfxPath = Path.Combine(PortablePaths.DownloadsDir, fileName);
        try
        {
            await DownloadFileAsync(url, sfxPath, fileName, progress, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "PortableGit download failed: " + ex.Message);
        }

        try
        {
            var (checksumOk, checksumDetail) = await VerifyFileSha256Async(sfxPath, expectedSha, "PortableGit", token);
            if (!checksumOk)
            {
                TryDeleteFile(sfxPath);
                return (false, checksumDetail + " SFX archive was not executed.");
            }

            log(checksumDetail);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(sfxPath);
            throw;
        }

        log("Extracting PortableGit (this can take a minute)...");
        Directory.CreateDirectory(PortablePaths.GitDir);
        int exit;
        string output;
        try
        {
            (exit, output) = await ProcessRunner.RunCommandAsync(
                sfxPath,
                new[] { "-y", "-o" + PortablePaths.GitDir },
                PortablePaths.DataRoot,
                log,
                timeoutSeconds: 600,
                ct: token);
        }
        finally
        {
            TryDeleteFile(sfxPath);
        }

        if (exit != 0)
        {
            return (false, $"PortableGit extract failed (exit {exit}). Output: {output.Trim()}");
        }

        var verified = PortablePaths.GitExe is not null
            ? await ProcessRunner.GetVersionAsync(PortablePaths.GitExe)
            : null;
        return verified is not null
            ? (true, "Git portable ready: " + verified)
            : (false, "PortableGit extracted but git.exe was not found in data\\git\\bin or data\\git\\cmd.");
    }

    private static void CopyDirectoryRecursive(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectoryRecursive(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }
}


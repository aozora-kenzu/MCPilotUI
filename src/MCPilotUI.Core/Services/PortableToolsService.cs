using System.IO.Compression;
using System.Text.Json;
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
    public const string FallbackGitVersion = "2.53.0.2";
    public const string FallbackGitTag = "v2.53.0.windows.2";

    private const string NodeIndexUrl = "https://nodejs.org/dist/index.json";
    private const string CloudflaredLatestUrl = "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";
    private const string GitHubApiBase = "https://api.github.com/repos/";

    private static string NodeZipUrl(string v) => $"https://nodejs.org/dist/v{v}/node-v{v}-win-x64.zip";
    private static string GitFallbackUrl(string file) => $"https://github.com/git-for-windows/git/releases/download/{FallbackGitTag}/{file}";

    /// <summary>Mengecek status ketiga tool portable (Node.js, cloudflared, Git) di data\.</summary>
    public async Task<List<PrereqItem>> CheckAsync()
    {
        var result = new List<PrereqItem>();

        var node = PortablePaths.HasPortableNode
            ? await ProcessRunner.GetVersionAsync(PortablePaths.NodeExe)
            : null;
        if (node is not null)
        {
            result.Add(new PrereqItem("Node.js", $"{node} (portable: data\\node)", true));
        }
        else
        {
            var sys = await ProcessRunner.GetVersionAsync("node");
            result.Add(new PrereqItem(
                "Node.js",
                sys is not null ? $"{sys} (system PATH - portable not downloaded yet)" : "Missing - click Download Missing Tools",
                sys is not null));
        }

        var cf = PortablePaths.HasPortableCloudflared
            ? await ProcessRunner.GetVersionAsync(PortablePaths.CloudflaredExe)
            : null;
        if (cf is not null)
        {
            result.Add(new PrereqItem("cloudflared", $"{cf} (portable: data\\cloudflared)", true));
        }
        else
        {
            var sys = await ProcessRunner.GetVersionAsync("cloudflared");
            result.Add(new PrereqItem(
                "cloudflared",
                sys is not null ? $"{sys} (system PATH - portable not downloaded yet)" : "Missing - click Download Missing Tools",
                sys is not null));
        }

        var frpc = PortablePaths.HasPortableFrpc
            ? await ProcessRunner.GetVersionAsync(PortablePaths.FrpcExe)
            : null;
        if (frpc is not null)
        {
            result.Add(new PrereqItem("frpc", $"{frpc} (portable: data\\frp)", true));
        }
        else
        {
            var sys = await ProcessRunner.GetVersionAsync("frpc");
            result.Add(new PrereqItem(
                "frpc",
                sys is not null ? $"{sys} (system PATH - portable not downloaded yet)" : "Missing - click Download Missing Tools (optional, only for frp tunnel)",
                sys is not null));
        }

        var git = PortablePaths.GitExe is not null
            ? await ProcessRunner.GetVersionAsync(PortablePaths.GitExe)
            : null;
        if (git is not null)
        {
            result.Add(new PrereqItem("Git", $"{git} (portable: data\\git)", true));
        }
        else
        {
            var sys = await ProcessRunner.GetVersionAsync("git");
            result.Add(new PrereqItem(
                "Git",
                sys is not null ? $"{sys} (system PATH - portable not downloaded yet)" : "Missing - click Download Missing Tools",
                sys is not null));
        }

        return result;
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

            await using var stream = File.OpenRead(zipPath);
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = Convert.ToHexString(await sha.ComputeHashAsync(stream, token)).ToLowerInvariant();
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
    public async Task<string> ResolveNodeVersionAsync()
    {
        try
        {
            var json = await Http.GetStringAsync(NodeIndexUrl);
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
        catch
        {
            // Fallback ke versi stabil ter-pin jika offline / gagal query.
        }

        return FallbackNodeVersion;
    }

    /// <summary>Mencari URL aset rilis terbaru di GitHub Releases API.</summary>
    public async Task<string?> ResolveGitHubAssetAsync(string owner, string repo, string assetNameContains)
    {
        try
        {
            var json = await Http.GetStringAsync($"{GitHubApiBase}{owner}/{repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean())
            {
                return null;
            }

            if (!root.TryGetProperty("assets", out var assets))
            {
                return null;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                if (name.Contains(assetNameContains, StringComparison.OrdinalIgnoreCase))
                {
                    return asset.GetProperty("browser_download_url").GetString();
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    /// <summary>Memastikan Node.js portable tersedia di data\node (ekstraksi rekursif penuh).</summary>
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

        var version = await ResolveNodeVersionAsync();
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
            // Pembatalan harus diteruskan, bukan ditelan jadi "download
            // failed": DownloadToolsAsync menangkapnya sebagai
            // "Download cancelled.".
            throw;
        }
        catch (Exception ex)
        {
            return (false, "Node.js download failed: " + ex.Message);
        }

        try
        {
            var extractTo = Path.Combine(PortablePaths.DownloadsDir, "node-extract");
            if (Directory.Exists(extractTo))
            {
                Directory.Delete(extractTo, recursive: true);
            }

            ZipFile.ExtractToDirectory(zipPath, extractTo);
            var inner = Path.Combine(extractTo, $"node-v{version}-win-x64");
            if (!Directory.Exists(inner))
            {
                return (false, $"Node.js zip extracted but folder node-v{version}-win-x64 not found.");
            }

            CopyDirectoryRecursive(inner, PortablePaths.NodeDir);
            File.Delete(zipPath);
            Directory.Delete(extractTo, recursive: true);
        }
        catch (Exception ex)
        {
            return (false, "Node.js extract failed: " + ex.Message);
        }

        var verified = await ProcessRunner.GetVersionAsync(PortablePaths.NodeExe);
        return verified is not null
            ? (true, "Node.js portable ready: " + verified)
            : (false, "Node.js extracted but node.exe failed to run.");
    }

    /// <summary>Memastikan cloudflared portable tersedia di data\cloudflared.</summary>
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

        var url = await ResolveGitHubAssetAsync("cloudflare", "cloudflared", "cloudflared-windows-amd64.exe")
            ?? CloudflaredLatestUrl;
        log("Downloading cloudflared portable (~50 MB)...");
        Directory.CreateDirectory(PortablePaths.CloudflaredDir);

        try
        {
            await DownloadFileAsync(url, PortablePaths.CloudflaredExe, "cloudflared-windows-amd64.exe", progress, token);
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
            return (false, "cloudflared download failed: " + ex.Message);
        }

        var verified = await ProcessRunner.GetVersionAsync(PortablePaths.CloudflaredExe);
        return verified is not null
            ? (true, "cloudflared portable ready: " + verified)
            : (false, "cloudflared downloaded but failed to run.");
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

        try
        {
            var extractTo = Path.Combine(PortablePaths.DownloadsDir, "frp-extract");
            if (Directory.Exists(extractTo))
            {
                Directory.Delete(extractTo, recursive: true);
            }

            ZipFile.ExtractToDirectory(zipPath, extractTo);
            var inner = Path.Combine(extractTo, FrpService.FrpZipInnerFolder, "frpc.exe");
            if (!File.Exists(inner))
            {
                TryDeleteFile(zipPath);
                return (false, "frpc zip extracted but frpc.exe not found.");
            }

            Directory.CreateDirectory(PortablePaths.FrpDir);
            File.Copy(inner, PortablePaths.FrpcExe, overwrite: true);
            File.Delete(zipPath);
            Directory.Delete(extractTo, recursive: true);
        }
        catch (Exception ex)
        {
            TryDeleteFile(zipPath);
            return (false, "frpc extract failed: " + ex.Message);
        }

        var verified = await ProcessRunner.GetVersionAsync(PortablePaths.FrpcExe);
        return verified is not null
            ? (true, "frpc portable ready: " + verified)
            : (false, "frpc extracted but frpc.exe failed to run.");
    }

    /// <summary>Memastikan PortableGit tersedia di data\git (ekstraksi SFX otomatis).</summary>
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

        var fileName = $"PortableGit-{FallbackGitVersion}-64-bit.7z.exe";
        var url = await ResolveGitHubAssetAsync("git-for-windows", "git", "PortableGit-")
            ?? GitFallbackUrl(fileName);
        if (url.Contains("PortableGit-", StringComparison.Ordinal))
        {
            fileName = url.Split('/').Last();
        }

        log("Downloading PortableGit (~70 MB)...");
        var sfxPath = Path.Combine(PortablePaths.DownloadsDir, fileName);
        try
        {
            await DownloadFileAsync(url, sfxPath, fileName, progress, token);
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
            return (false, "PortableGit download failed: " + ex.Message);
        }

        log("Extracting PortableGit (this can take a minute)...");
        Directory.CreateDirectory(PortablePaths.GitDir);
        var (exit, output) = await ProcessRunner.RunCommandAsync(
            sfxPath,
            new[] { "-y", "-o" + PortablePaths.GitDir },
            PortablePaths.DataRoot,
            log,
            timeoutSeconds: 600);

        try
        {
            if (File.Exists(sfxPath))
            {
                File.Delete(sfxPath);
            }
        }
        catch
        {
            // Pembersihan arsip SFX bersifat best-effort.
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


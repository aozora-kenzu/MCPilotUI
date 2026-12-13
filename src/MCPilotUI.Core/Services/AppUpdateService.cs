using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MCPilotUI.Core.Models;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Mengecek GitHub Releases untuk MCPilotUI serta menjalankan mekanisme
/// portable self-update & restart dengan backup rollback aman.
/// </summary>
public static class AppUpdateService
{
    public const string RepoOwner = "aozora-kenzu";
    public const string RepoName = "MCPilotUI";

    public static string RepoUrl => $"https://github.com/{RepoOwner}/{RepoName}";
    public static string LatestReleaseApiUrl => $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public static string LatestReleasePageUrl => $"{RepoUrl}/releases/latest";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    static AppUpdateService()
    {
        var ver = GetCurrentVersion();
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"MCPilotUI/{ver.Major}.{ver.Minor}.{ver.Build}");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static Version GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var v = asm.GetName().Version;
        return v is not null
            ? new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build))
            : new Version(1, 0, 0);
    }

    public static string GetCurrentVersionTag()
    {
        var v = GetCurrentVersion();
        return $"v{v.Major}.{v.Minor}.{v.Build}";
    }

    public static async Task<AppUpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var currentVer = GetCurrentVersion();
        var currentTag = $"v{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";

        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(15));
            var json = await Http.GetStringAsync(LatestReleaseApiUrl, reqCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : LatestReleasePageUrl;

            string? exeUrl = null;
            string? sha256Url = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                    if (name.Equals("MCPilotUI.exe.sha256", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".exe.sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        sha256Url = asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() : null;
                    }
                    else if (name.Equals("MCPilotUI.exe", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() : null;
                    }

                    // The release lists MCPilotUI.exe BEFORE MCPilotUI.exe.sha256,
                    // so breaking on the exe alone used to leave sha256Url null and
                    // the update was verified only via the fall-back URL.
                    if (exeUrl is not null && sha256Url is not null)
                    {
                        break;
                    }
                }
            }

            if (!TryParseTagVersion(tagName, out var latestVer))
            {
                return new AppUpdateCheckResult(false, false, currentTag, tagName, exeUrl, htmlUrl,
                    $"Could not parse release tag '{tagName}'.", sha256Url);
            }

            var normalizedLatestTag = $"v{latestVer.Major}.{latestVer.Minor}.{latestVer.Build}";
            if (latestVer > currentVer)
            {
                var msg = exeUrl is not null
                    ? $"New version {normalizedLatestTag} available - click \"Update & Restart\" to install."
                    : $"New version {normalizedLatestTag} available on GitHub Releases (no portable .exe asset found).";
                return new AppUpdateCheckResult(true, true, currentTag, normalizedLatestTag, exeUrl, htmlUrl, msg, sha256Url);
            }

            return new AppUpdateCheckResult(true, false, currentTag, normalizedLatestTag, exeUrl, htmlUrl,
                $"You are up to date ({currentTag}).", sha256Url);
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(false, false, currentTag, currentTag, null, LatestReleasePageUrl,
                $"Update check failed: {ex.Message}");
        }
    }

    /// <summary>Mengunduh binary baru dan memverifikasi SHA-256-nya, lalu
    /// men-stage ke &lt;exe&gt;.new. TIDAK menjadwalkan swap/restart: pemanggil
    /// harus menghentikan proses anak dulu (StopAllCoreAsync), baru memanggil
    /// ScheduleRestart().</summary>
    public static async Task<(bool Ok, string Message, string? StagedExe)> DownloadAndVerifyUpdateAsync(
        string downloadUrl,
        string latestTag,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? sha256Url = null)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            return (false, "Could not locate running executable path.", null);
        }

        var exeName = Path.GetFileName(currentExe);
        if (exeName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Self-update only runs from published portable MCPilotUI.exe (not dotnet run).", null);
        }

        var appDir = Path.GetDirectoryName(currentExe)!;
        var stagedExe = Path.Combine(appDir, exeName + ".new");
        var tempPart = Path.Combine(appDir, exeName + ".downloading");

        try
        {
            using var response = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1;
            await using (var stream = await response.Content.ReadAsStreamAsync(ct))
            await using (var file = File.Create(tempPart))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int n;
                var lastReport = DateTime.MinValue;

                while ((n = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    downloaded += n;

                    var now = DateTime.UtcNow;
                    if (total > 0 && (now - lastReport).TotalMilliseconds >= 150)
                    {
                        lastReport = now;
                        progress?.Report((double)downloaded / total * 100.0);
                    }
                }
            }

            var info = new FileInfo(tempPart);
            if (!info.Exists || info.Length < 1024 * 100)
            {
                TryDelete(tempPart);
                return (false, "Downloaded update file looks incomplete or corrupted.", null);
            }

            // Verify SHA-256 before staging the swap: the release publishes
            // MCPilotUI.exe.sha256 next to the exe. Never install an unverified file.
            var checksumUrl = string.IsNullOrWhiteSpace(sha256Url) ? downloadUrl + ".sha256" : sha256Url.Trim();
            string expectedHash;
            try
            {
                using var checksumCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                checksumCts.CancelAfter(TimeSpan.FromSeconds(30));
                var checksumText = await Http.GetStringAsync(checksumUrl, checksumCts.Token);
                expectedHash = ParseChecksumText(checksumText);
            }
            catch (Exception ex)
            {
                TryDelete(tempPart);
                return (false, "Could not download the SHA-256 checksum file for this update: " + ex.Message + " Update was not installed.", null);
            }

            if (expectedHash.Length != 64 || expectedHash.Any(c => !Uri.IsHexDigit(c)))
            {
                TryDelete(tempPart);
                return (false, "The SHA-256 checksum file for this update is invalid. Update was not installed.", null);
            }

            string actualHash;
            await using (var fileStream = File.OpenRead(tempPart))
            {
                using var sha = SHA256.Create();
                var hashBytes = await sha.ComputeHashAsync(fileStream, ct);
                actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(tempPart);
                return (false, "Downloaded update failed SHA-256 verification (checksum mismatch). Update was not installed.", null);
            }

            progress?.Report(100.0);
            File.Move(tempPart, stagedExe, overwrite: true);
            return (true, $"Update {latestTag} downloaded and SHA-256 verified - ready to restart.", stagedExe);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPart);
            TryDelete(stagedExe);
            return (false, "Update download cancelled.", null);
        }
        catch (Exception ex)
        {
            TryDelete(tempPart);
            TryDelete(stagedExe);
            return (false, $"Update failed: {ex.Message}", null);
        }
    }

    /// <summary>Builds the Windows batch script used to wait for the old process,
    /// swap the staged executable in place with rollback protection, launch the new
    /// binary, and self-delete. Always emits CRLF line endings and pure-ASCII commands
    /// so cmd.exe + chcp 65001 never miscalculates line offsets.</summary>
    public static string BuildUpdateSwapScript(
        int pid,
        string currentExe,
        string stagedExe,
        string backupExe,
        string? launchCommandOverride = null)
    {
        // Batch-escape '%': a path containing '%' would otherwise be read
        // as a batch variable.
        static string BatchEscape(string value) => value.Replace("%", "%%");

        var launchLine = string.IsNullOrWhiteSpace(launchCommandOverride)
            ? "start \"\" \"%TARGET%\""
            : launchCommandOverride;

        var lines = new[]
        {
            "@echo off",
            "chcp 65001 >NUL",
            "setlocal",
            $"set \"PID={pid}\"",
            $"set \"TARGET={BatchEscape(currentExe)}\"",
            $"set \"STAGED={BatchEscape(stagedExe)}\"",
            $"set \"BACKUP={BatchEscape(backupExe)}\"",
            "",
            "set /a WAIT_TRIES=0",
            ":wait_exit",
            "set /a WAIT_TRIES+=1",
            "REM Abort safely if the old process does not exit within ~60s.",
            "if %WAIT_TRIES% GEQ 60 goto cleanup",
            "tasklist /NH /FI \"PID eq %PID%\" 2>NUL | find /I \"%PID%\" >NUL",
            "if not errorlevel 1 (",
            "  ping -n 2 127.0.0.1 >NUL",
            "  goto wait_exit",
            ")",
            "",
            "set /a TRIES=0",
            "if exist \"%BACKUP%\" del /F /Q \"%BACKUP%\" >NUL 2>&1",
            ":swap_exe",
            "set /a TRIES+=1",
            "if exist \"%TARGET%\" move /Y \"%TARGET%\" \"%BACKUP%\" >NUL 2>&1",
            "if exist \"%TARGET%\" (",
            "  if %TRIES% LSS 20 (",
            "    ping -n 2 127.0.0.1 >NUL",
            "    goto swap_exe",
            "  )",
            "  goto cleanup",
            ")",
            "move /Y \"%STAGED%\" \"%TARGET%\" >NUL 2>&1",
            "if errorlevel 1 (",
            "  if %TRIES% LSS 20 (",
            "    ping -n 2 127.0.0.1 >NUL",
            "    goto swap_exe",
            "  )",
            "  if exist \"%BACKUP%\" move /Y \"%BACKUP%\" \"%TARGET%\" >NUL 2>&1",
            "  goto cleanup",
            ")",
            "",
            "if exist \"%BACKUP%\" del /F /Q \"%BACKUP%\" >NUL 2>&1",
            launchLine,
            "",
            ":cleanup",
            "(goto) 2>NUL & del /F /Q \"%~f0\"",
            "",
        };

        return string.Join("\r\n", lines);
    }

    /// <summary>Writes the swap script and starts it. MUST only be called
    /// after the child processes are stopped (UpdateAndRestartAsync calls
    /// StopAllCoreAsync first): the script waits for this process to exit
    /// and then swaps the exe. Returns false when the staged exe or the
    /// running exe cannot be located.</summary>
    public static (bool Ok, string Message) ScheduleRestart(string stagedExe)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            return (false, "Could not locate running executable path.");
        }

        if (string.IsNullOrWhiteSpace(stagedExe) || !File.Exists(stagedExe))
        {
            return (false, "Staged update file not found - update was not installed.");
        }

        var pid = Environment.ProcessId;
        var backupExe = currentExe + ".old";
        // Script lives in the portable Downloads folder (data\), not %TEMP%:
        // the update must not depend on the system temp folder.
        Directory.CreateDirectory(PortablePaths.DownloadsDir);
        var scriptPath = Path.Combine(PortablePaths.DownloadsDir, $"mcpilotui-update-{pid}.cmd");
        var script = BuildUpdateSwapScript(pid, currentExe, stagedExe, backupExe);

        try
        {
            // Write UTF-8 without BOM + explicit CRLF (\r\n) so cmd.exe never
            // corrupts line offsets after chcp 65001.
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                WorkingDirectory = Path.GetDirectoryName(currentExe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                // Outer+inner quotes follow cmd.exe /c quoting rules so paths
                // containing spaces, '&', parentheses, or Unicode all execute safely.
                Arguments = $"/d /c \"\"{scriptPath}\"\"",
            };
            using var proc = Process.Start(startInfo);
            if (proc is null)
            {
                return (false, "Could not start the update helper process.");
            }

            return (true, "Update staged. Restarting MCPilotUI...");
        }
        catch (Exception ex)
        {
            return (false, "Could not schedule the update restart: " + ex.Message);
        }
    }

    /// <summary>Extracts the hex hash from a .sha256 file (first token).
    /// Trim() does not remove U+FEFF (BOM): a BOM'd checksum file would yield
    /// a 65-char "hash" and fail validation as invalid.</summary>
    public static string ParseChecksumText(string? text) =>
        text?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim().TrimStart('\uFEFF').ToLowerInvariant() ?? string.Empty;

    public static bool TryParseTagVersion(string tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var cleaned = tag.Trim().TrimStart('v', 'V');
        var dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        if (!Version.TryParse(cleaned, out var parsed) || parsed is null)
        {
            return false;
        }

        version = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build));
        return true;
    }

    private static void TryDelete(string path)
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
            // Abaikan kegagalan hapus file sementara.
        }
    }
}


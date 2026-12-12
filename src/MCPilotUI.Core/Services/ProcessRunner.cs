using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MCPilotUI.Core.Models;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Mengelola proses anak berdurasi panjang (node / cloudflared) dengan verifikasi
/// penghentian nyata, pembersihan proses yatim, dan pencegahan race condition saat restart.
/// </summary>
public sealed class ManagedProcess : IDisposable
{
    private Process? _process;

    public bool IsRunning => _process is { HasExited: false };

    public event Action<string>? Exited;

    /// <summary>Menjalankan proses anak dan meneruskan output stdout/stderr ke callback.</summary>
    public bool Start(
        string fileName,
        string arguments,
        string workingDirectory,
        Action<string, string> onLine,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (IsRunning)
        {
            return true;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (environment is not null)
        {
            foreach (var kv in environment)
            {
                startInfo.Environment[kv.Key] = kv.Value;
            }
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onLine("out", e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onLine("err", e.Data);
            }
        };
        process.Exited += (_, _) =>
        {
            // Pastikan event hanya dipicu untuk proses aktif saat ini (bukan proses lama saat restart)
            if (ReferenceEquals(_process, process))
            {
                _process = null;
                Exited?.Invoke(fileName);
            }
        };

        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return false;
            }
        }
        catch
        {
            process.Dispose();
            return false;
        }

        _process = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return true;
    }

    /// <summary>
    /// Mematikan seluruh pohon proses dan menunggu hingga benar-benar berhenti (maksimal 2x percobaan).
    /// Mengembalikan true hanya bila proses terverifikasi sudah keluar.
    /// </summary>
    public bool Stop()
    {
        var process = _process;
        _process = null;
        if (process is null)
        {
            return true;
        }

        var exited = false;
        for (var attempt = 0; attempt < 2 && !exited; attempt++)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                exited = process.WaitForExit(5000);
            }
            catch
            {
                try
                {
                    exited = process.HasExited;
                }
                catch
                {
                    exited = true;
                }
            }
        }

        if (!exited)
        {
            try
            {
                exited = process.HasExited;
            }
            catch
            {
                exited = true;
            }
        }

        process.Dispose();
        return exited;
    }

    /// <summary>
    /// Menyapu proses nyasar yang berasal dari path executable persis sama (misal cloudflared dari sesi sebelumnya).
    /// Tidak menyentuh proses lain di luar path portable aplikasi.
    /// </summary>
    public static (int Killed, int StillRunning) KillProcessesByExePath(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !Path.IsPathRooted(exePath))
        {
            return (0, 0);
        }

        var killed = 0;
        var stillRunning = 0;
        var exeName = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return (0, 0);
        }

        foreach (var candidate in Process.GetProcessesByName(exeName))
        {
            try
            {
                string? mainModule;
                try
                {
                    mainModule = candidate.MainModule?.FileName;
                }
                catch
                {
                    continue;
                }

                if (!string.Equals(mainModule, exePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (candidate.HasExited)
                {
                    continue;
                }

                candidate.Kill(entireProcessTree: true);
                if (candidate.WaitForExit(5000))
                {
                    killed++;
                }
                else
                {
                    stillRunning++;
                }
            }
            catch
            {
                try
                {
                    if (!candidate.HasExited)
                    {
                        stillRunning++;
                    }
                }
                catch
                {
                    // Proses sudah berhenti.
                }
            }
            finally
            {
                candidate.Dispose();
            }
        }

        return (killed, stillRunning);
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Utilitas eksekusi perintah singkat, pembacaan versi CLI, pengecekan /health MCP,
/// serta parser URL Quick Tunnel.
/// </summary>
public static class ProcessRunner
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private static readonly Regex QuickTunnelRegex =
        new(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Menjalankan "exe --version" dengan pembacaan stdout/stderr paralel agar bebas deadlock.</summary>
    public static async Task<string?> GetVersionAsync(string exe)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var outTask = process.StandardOutput.ReadToEndAsync();
            var errTask = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(outTask, errTask);
            await process.WaitForExitAsync();

            var text = string.IsNullOrWhiteSpace(outTask.Result) ? errTask.Result : outTask.Result;
            return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Menjalankan perintah singkat dengan timeout dan pembunuhan pohon proses saat timeout.</summary>
    public static async Task<(int ExitCode, string Output)> RunCommandAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        Action<string>? onLine = null,
        int timeoutSeconds = 300,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var output = new StringBuilder();
        var outputLock = new object();
        Process? process = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                Directory.CreateDirectory(workingDirectory);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            if (environment is not null)
            {
                foreach (var kv in environment)
                {
                    startInfo.Environment[kv.Key] = kv.Value;
                }
            }

            process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (outputLock)
                    {
                        output.AppendLine(e.Data);
                    }

                    onLine?.Invoke(e.Data);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (outputLock)
                    {
                        output.AppendLine(e.Data);
                    }

                    onLine?.Invoke(e.Data);
                }
            };

            if (!process.Start())
            {
                return (-1, "Could not start " + fileName);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            await process.WaitForExitAsync(cts.Token);

            lock (outputLock)
            {
                return (process.ExitCode, output.ToString());
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Abaikan error saat menghentikan proses timeout.
            }

            return (-1, $"Timed out after {timeoutSeconds}s: {fileName} {arguments}");
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Memeriksa endpoint GET http://127.0.0.1:{port}/health milik server MCP lokal.</summary>
    public static async Task<McpHealth?> CheckHealthAsync(int port)
    {
        try
        {
            using var response = await Http.GetAsync($"http://127.0.0.1:{port}/health");
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync();
            return ParseHealthJson(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Memeriksa endpoint publik GET {publicUrl}/health lewat tunnel (dipakai fallback switcher).</summary>
    public static async Task<bool> CheckPublicHealthAsync(string publicUrl)
    {
        if (string.IsNullOrWhiteSpace(publicUrl))
        {
            return false;
        }

        try
        {
            using var response = await Http.GetAsync(publicUrl.TrimEnd('/') + "/health");
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Parsing payload JSON /health (dipisah agar mudah diuji pada unit test).</summary>
    public static McpHealth? ParseHealthJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? "?" : "?";

            var toolCount = 0;
            if (root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
            {
                toolCount = tools.GetArrayLength();
            }

            var roots = Array.Empty<string>();
            if (root.TryGetProperty("allowed_roots", out var allowed) && allowed.ValueKind == JsonValueKind.Array)
            {
                roots = allowed.EnumerateArray()
                    .Select(e => e.GetString() ?? string.Empty)
                    .Where(v => v.Length > 0)
                    .ToArray();
            }

            return new McpHealth(status, toolCount, roots);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Mengekstrak URL publik trycloudflare.com dari baris log cloudflared.</summary>
    public static string? ParseQuickTunnelUrl(string line)
    {
        var match = QuickTunnelRegex.Match(line ?? string.Empty);
        return match.Success ? match.Value : null;
    }
}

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

    // Set once in Dispose(): a disposed process manager must refuse new
    // starts (Shutdown can happen while a start sweep is still awaiting).
    private bool _disposed;

    // Guards _process against concurrent Start/Stop/Exited on different
    // threads (UI thread + health timer + Exited callback thread).
    private readonly object _gate = new();

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _process is { HasExited: false };
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }
    }

    public event Action<string>? Exited;

    /// <summary>Menjalankan proses anak dan meneruskan output stdout/stderr ke callback.</summary>
    public bool Start(
        string fileName,
        string arguments,
        string workingDirectory,
        Action<string, string> onLine,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        return StartCore(startInfo, onLine, environment);
    }

    /// <summary>Starts a process with an argument list (no hand-built Arguments
    /// string): user input (tunnel name, paths) cannot escape a closing quote.</summary>
    public bool Start(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        Action<string, string> onLine,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return StartCore(startInfo, onLine, environment);
    }

    private bool StartCore(
        ProcessStartInfo startInfo,
        Action<string, string> onLine,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        // Check-then-assign harus atomik di dalam _gate yang sama: dua Start
        // bersamaan tidak boleh sama-sama lolos lalu saling menimpa _process
        // (proses pertama bocor tanpa terlacak). Seluruh start sinkron —
        // buat proses, Start(), assignment, dan BeginOutputReadLine —
        // dilakukan di bawah satu lock.
        Process process;
        Process? staleExited = null;
        bool alreadyExited;
        var outEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        static void ScheduleNaturalExitDispose(Process exitedProcess, Task outDone, Task errDone)
        {
            // Tunggu sebentar agar baris terakhir stdout/stderr sempat terkuras
            // sebelum OS handle dilepas (menghindari handle leak maupun log terpotong).
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAny(Task.WhenAll(outDone, errDone), Task.Delay(500));
                }
                catch
                {
                    // Abaikan error menunggu EOF.
                }
                finally
                {
                    try
                    {
                        exitedProcess.Dispose();
                    }
                    catch
                    {
                        // Abaikan jika sudah di-dispose.
                    }
                }
            });
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_process is not null)
            {
                bool stillRunning;
                try
                {
                    stillRunning = !_process.HasExited;
                }
                catch (ObjectDisposedException)
                {
                    stillRunning = false;
                }

                if (stillRunning)
                {
                    return true;
                }

                staleExited = _process;
                _process = null;
            }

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
                if (e.Data is null)
                {
                    outEof.TrySetResult();
                    return;
                }

                onLine("out", e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    errEof.TrySetResult();
                    return;
                }

                onLine("err", e.Data);
            };
            process.Exited += (_, _) =>
            {
                // Pastikan event hanya dipicu untuk proses aktif saat ini (bukan proses lama saat restart)
                Action<string>? handler;
                lock (_gate)
                {
                    if (!ReferenceEquals(_process, process))
                    {
                        return;
                    }

                    _process = null;
                    handler = Exited;
                }

                ScheduleNaturalExitDispose(process, outEof.Task, errEof.Task);
                handler?.Invoke(startInfo.FileName);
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

            // Assign under the lock immediately after Start(): a process that
            // crashes between Start() and the assignment would otherwise never
            // fire Exited (the handler requires ReferenceEquals(_process, process)).
            _process = process;
            try
            {
                alreadyExited = process.HasExited;
            }
            catch (ObjectDisposedException)
            {
                alreadyExited = true;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        if (staleExited is not null)
        {
            try
            {
                staleExited.Dispose();
            }
            catch
            {
                // Best-effort cleanup of stale exited handle.
            }
        }

        if (alreadyExited)
        {
            // Tentukan di dalam _gate apakah invoke masih berlaku: bila
            // handler Exited sudah berjalan duluan, atau Start baru sudah
            // menimpa _process, jangan invoke lagi (double-fire / stale).
            Action<string>? handler;
            bool shouldInvoke;
            lock (_gate)
            {
                shouldInvoke = ReferenceEquals(_process, process);
                if (shouldInvoke)
                {
                    _process = null;
                }

                handler = Exited;
            }

            if (shouldInvoke)
            {
                ScheduleNaturalExitDispose(process, outEof.Task, errEof.Task);
                handler?.Invoke(startInfo.FileName);
            }
        }

        return true;
    }

    /// <summary>
    /// Mematikan seluruh pohon proses dan menunggu hingga benar-benar berhenti (maksimal 2x percobaan).
    /// Mengembalikan true hanya bila proses terverifikasi sudah keluar.
    /// </summary>
    public bool Stop()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }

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

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        Stop();
    }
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

    /// <summary>Menjalankan "exe --version" dengan pembacaan stdout/stderr paralel agar bebas deadlock.
    /// Timeout 10 detik + kill: a hung/corrupt binary must not block the UI forever.</summary>
    public static async Task<string?> GetVersionAsync(string exe)
    {
        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                ArgumentList = { "--version" },
            };

            process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var outTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            await Task.WhenAll(outTask, errTask);

            if (process.ExitCode != 0)
            {
                return null;
            }

            var text = string.IsNullOrWhiteSpace(outTask.Result) ? errTask.Result : outTask.Result;
            return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim();
        }
        catch (OperationCanceledException)
        {
            try
            {
                process?.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort kill of the hung process.
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Menjalankan perintah singkat dengan timeout dan pembunuhan pohon proses saat timeout.</summary>
    public static async Task<(int ExitCode, string Output)> RunCommandAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        Action<string>? onLine = null,
        int timeoutSeconds = 300,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken ct = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        return await RunCommandCoreAsync(startInfo, workingDirectory, onLine, timeoutSeconds, environment, ct);
    }

    /// <summary>RunCommandAsync with an argument list (no hand-built Arguments
    /// string): user input cannot escape a closing quote.</summary>
    public static async Task<(int ExitCode, string Output)> RunCommandAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        Action<string>? onLine = null,
        int timeoutSeconds = 300,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken ct = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return await RunCommandCoreAsync(startInfo, workingDirectory, onLine, timeoutSeconds, environment, ct);
    }

    private static async Task<(int ExitCode, string Output)> RunCommandCoreAsync(
        ProcessStartInfo startInfo,
        string workingDirectory,
        Action<string>? onLine = null,
        int timeoutSeconds = 300,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken ct = default)
    {
        var output = new StringBuilder();
        var outputLock = new object();
        var stdoutEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? process = null;

        try
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                Directory.CreateDirectory(workingDirectory);
            }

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
                if (e.Data is null)
                {
                    stdoutEof.TrySetResult();
                    return;
                }

                lock (outputLock)
                {
                    output.AppendLine(e.Data);
                }

                onLine?.Invoke(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    stderrEof.TrySetResult();
                    return;
                }

                lock (outputLock)
                {
                    output.AppendLine(e.Data);
                }

                onLine?.Invoke(e.Data);
            };

            if (!process.Start())
            {
                return (-1, "Could not start " + startInfo.FileName);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await process.WaitForExitAsync(cts.Token);

            // WaitForExitAsync selesai saat proses OS keluar, tetapi event
            // OutputDataReceived/ErrorDataReceived masih bisa menguras buffer
            // pipe di thread pool. Tunggu EOF keduanya (maks 2 detik agar
            // tidak menggantung bila cucu proses mewarisi pipe handle).
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            drainCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await Task.WhenAll(stdoutEof.Task, stderrEof.Task).WaitAsync(drainCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Best-effort drain.
            }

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
                // Abaikan error saat menghentikan proses timeout/dibatalkan.
            }

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return (-1, $"Timed out after {timeoutSeconds}s: {startInfo.FileName}");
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

    /// <summary>Memeriksa endpoint publik GET {publicUrl}/health lewat tunnel (dipakai fallback switcher).
    /// Any HTTP 2xx is not enough: a tunnel error page or a proxy that answers
    /// 200 with HTML must not count as a healthy MCP. The body must parse as
    /// a /health JSON payload with status "ok" (same as CheckHealthAsync).</summary>
    public static async Task<bool> CheckPublicHealthAsync(string publicUrl)
    {
        if (string.IsNullOrWhiteSpace(publicUrl))
        {
            return false;
        }

        try
        {
            // HttpClient.Timeout (3 detik) hanya berlaku sampai header
            // diterima bila memakai ResponseHeadersRead: pembacaan body
            // butuh timeout sendiri. Tanpa ini, proxy yang mengirim
            // header 200 lalu menggantung membuat probe ini menunggu
            // tanpa batas — dan karena CheckFallbackAsync berjalan di
            // bawah guard _refreshingHealth di RefreshHealthAsync,
            // satu probe yang menggantung mengunci monitoring /health
            // dan failover sampai aplikasi di-restart. Timeout ini
            // membuat probe gagal bersih (return false) setelah 3 detik.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var response = await Http.GetAsync(publicUrl.TrimEnd('/') + "/health", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            // Cap the body: a misbehaving proxy must not make us buffer megabytes.
            // Read at most 64 KB + 1 byte, then stop: anything longer is not
            // a /health payload, and the full body is never buffered.
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[64 * 1024 + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cts.Token)) > 0)
            {
                read += n;
            }

            if (read > 64 * 1024)
            {
                return false;
            }

            var health = ParseHealthJson(Encoding.UTF8.GetString(buffer, 0, read));
            return health is { Status: "ok" };
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Resolves an executable to an absolute path: a rooted path is
    /// returned as-is when it exists; otherwise the system PATH is searched.
    /// Returns null when the executable cannot be found (callers must not
    /// claim a process is stopped based on a bare, unresolvable name).</summary>
    public static string? ResolveExecutableFullPath(string exe)
    {
        if (string.IsNullOrWhiteSpace(exe))
        {
            return null;
        }

        var trimmed = exe.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return File.Exists(trimmed) ? Path.GetFullPath(trimmed) : null;
        }

        var fileName = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".exe";
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            var clean = dir.Trim().Trim('"');
            if (clean.Length == 0)
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(clean, fileName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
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


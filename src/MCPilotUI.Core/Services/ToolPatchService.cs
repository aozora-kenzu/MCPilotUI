using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Menjalankan skrip patch MCP 15-tool bawaan dan 22 optional tools yang di-embed
/// langsung di dalam assembly Core memakai Node.js portable.
/// </summary>
public static class ToolPatchService
{
    public static readonly (string Name, string Description)[] DefaultTools =
    {
        ("list_projects", "List projects under ALLOWED_ROOTS."),
        ("list_files", "List files and folders inside a project."),
        ("read_file", "Read a file with line numbers."),
        ("search_code", "Search code with ripgrep / grep."),
        ("git_status", "Git branch, modified files, recent commits."),
        ("git_diff", "Git diff of a project."),
        ("run_tests", "Run test / build commands in a project."),
        ("write_plan_file", "Write a .md / .txt plan file."),
        ("write_file", "Create or overwrite a file. (patch)"),
        ("edit_file", "Replace one exact piece of text in a file. (patch)"),
        ("delete_file", "Delete a single file. (patch)"),
        ("delete_directory", "Delete a folder and everything in it. (patch)"),
        ("create_directory", "Create a folder including parents. (patch)"),
        ("list_antigravity_sessions", "List recent Antigravity sessions."),
        ("read_antigravity_session", "Read an Antigravity conversation."),
    };

    public static readonly (string Name, string Description)[] OptionalTools =
    {
        ("download_file", "Download an HTTP/HTTPS URL into ALLOWED_ROOTS (max 50 MB)."),
        ("zip_directory", "Archive a folder inside ALLOWED_ROOTS to a .zip file."),
        ("unzip_file", "Extract a .zip archive inside ALLOWED_ROOTS."),
        ("sqlite_query", "Run a read-only SQL query on a .db / .sqlite file (Node 22.5+)."),
        ("http_request", "Call JSON/REST API endpoints (GET/POST/PUT/PATCH/DELETE) with raw status, headers, and body."),
        ("git_commit", "Stage and commit changes in a Git repo with a message."),
        ("move_file", "Move or rename a file or folder inside ALLOWED_ROOTS (cross-drive safe)."),
        ("copy_file", "Copy a file or folder recursively inside ALLOWED_ROOTS."),
        ("file_info", "Inspect size, timestamps, SHA-256 hash, binary check, and line count."),
        ("git_log", "Show recent Git commit history with optional branch, file filter, and stats."),
        ("git_branch", "List, create, checkout, or safely delete (-d) local Git branches."),
        ("read_image", "Read a local image (.png/.jpg/.webp/.gif/.ico/.svg) as MCP image content."),
        ("capture_window", "Capture a Windows app window or primary screen screenshot to PNG."),
        ("check_port", "Check if a local TCP port is in use and identify the listening process."),
        ("kill_process_on_port", "Stop process(es) listening on a local TCP port (1024-65535) on Windows safely."),
        ("search_files", "Find files/folders by filename or glob pattern only (use search_code for text inside files)."),
        ("git_pull", "Pull latest changes from a Git remote (optional branch and --rebase)."),
        ("git_push", "Push commits or an explicit tag to a Git remote (never force-pushes or pushes all tags by default)."),
        ("get_active_windows", "List currently open visible Windows app windows (PID, process, title, size)."),
        ("ocr_image", "Extract text from a local image using built-in Windows 10/11 WinRT OCR."),
        ("fetch_url", "Read web pages or HTML documentation (GET) and convert to clean Markdown."),
        ("manage_env_var", "Inspect .env file keys or process env vars with automatic secret masking."),
    };

    private const string DefaultPatchResource = "MCPilotUI.Core.tools.apply-15-tool-patch.mjs";
    private const string OptionalPatchResource = "MCPilotUI.Core.tools.apply-optional-tools-patch.mjs";

    /// <summary>Memindai daftar nama tool yang saat ini ada di src/tools.mjs.</summary>
    public static HashSet<string> GetPresentTools(string repoPath)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var toolsPath = Path.Combine(repoPath, "src", "tools.mjs");
            if (!File.Exists(toolsPath))
            {
                return found;
            }

            var text = File.ReadAllText(toolsPath);
            foreach (Match m in Regex.Matches(text, @"name:\s*'([a-z_]+)'"))
            {
                found.Add(m.Groups[1].Value);
            }
        }
        catch
        {
            // Abaikan jika repo belum tersedia atau tidak terbaca.
        }

        return found;
    }

    public static bool IsPatched(string repoPath)
    {
        var present = GetPresentTools(repoPath);
        return new[] { "write_file", "edit_file", "delete_file", "delete_directory", "create_directory" }
            .All(present.Contains);
    }

    /// <summary>Memasang patch 15-tool bawaan ke repo MCP secara idempotent.</summary>
    public static async Task<(bool Ok, string Detail)> ApplyDefaultPatchAsync(string repoPath, Action<string>? log = null)
    {
        if (!File.Exists(Path.Combine(repoPath, "src", "tools.mjs")))
        {
            return (false, "15-tool patch skipped: src/tools.mjs not found in " + repoPath);
        }

        if (IsPatched(repoPath))
        {
            return (true, "15-tool patch already applied (15 tools ready). Nothing changed.");
        }

        var script = ReadEmbeddedScript(DefaultPatchResource);
        if (script is null)
        {
            return (false, "15-tool patch failed: embedded patch resource not found.");
        }

        var nodeExe = PortablePaths.ResolveNodeExe();
        log?.Invoke("Applying bundled 15-tool patch (write/edit/delete/create + AGENTS.md)...");

        try
        {
            var (exitCode, output, error) = await RunNodeStdinAsync(nodeExe, new[] { "--input-type=module", "-", repoPath }, script);
            var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var ok = (root.TryGetProperty("changed", out var c) && c.GetBoolean()) ||
                         (root.TryGetProperty("alreadyPatched", out var a) && a.GetBoolean());
                var detail = root.TryGetProperty("detail", out var d) ? d.GetString() ?? line : line;
                log?.Invoke(detail);
                return (ok, detail);
            }
            catch
            {
                return (false, $"15-tool patch failed (exit {exitCode}). Output: {(output + error).Trim()}");
            }
        }
        catch (Exception ex)
        {
            return (false, $"15-tool patch failed: could not start node ({nodeExe}): {ex.Message}");
        }
    }

    /// <summary>Memasang atau mencabut 22 optional tools sesuai daftar yang dicentang.</summary>
    public static async Task<(bool Ok, string Detail)> ApplyOptionalToolsPatchAsync(
        string repoPath,
        IEnumerable<string> enabledTools,
        Action<string>? log = null)
    {
        if (!File.Exists(Path.Combine(repoPath, "src", "tools.mjs")))
        {
            return (false, "Optional tools patch skipped: src/tools.mjs not found in " + repoPath);
        }

        var script = ReadEmbeddedScript(OptionalPatchResource);
        if (script is null)
        {
            return (false, "Optional tools patch failed: embedded patch resource not found.");
        }

        var listArg = string.Join(",", enabledTools.Distinct(StringComparer.Ordinal));
        var nodeExe = PortablePaths.ResolveNodeExe();
        log?.Invoke(string.IsNullOrEmpty(listArg)
            ? "Removing optional tools from src/tools.mjs..."
            : $"Applying optional tools ({listArg}) to src/tools.mjs...");

        try
        {
            var (exitCode, output, error) = await RunNodeStdinAsync(nodeExe, new[] { "--input-type=module", "-", repoPath, listArg }, script);
            var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var ok = root.TryGetProperty("ok", out var o) && o.GetBoolean();
                var detail = root.TryGetProperty("detail", out var d) ? d.GetString() ?? line : line;
                log?.Invoke(detail);
                return (ok, detail);
            }
            catch
            {
                return (false, $"Optional tools patch failed (exit {exitCode}). Output: {(output + error).Trim()}");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Optional tools patch failed: could not start node ({nodeExe}): {ex.Message}");
        }
    }

    private static string? ReadEmbeddedScript(string resourceName)
    {
        using var stream = typeof(ToolPatchService).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunNodeStdinAsync(
        string nodeExe,
        IEnumerable<string> arguments,
        string script,
        int timeoutSeconds = 60)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var startInfo = new ProcessStartInfo
        {
            FileName = nodeExe,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        // Mulai membaca stdout/stderr SEBELUM menulis skrip 64 KB ke stdin agar
        // buffer pipe tidak pernah mengalami deadlock bila node menulis error lebih awal.
        var outTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = process.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            try
            {
                await process.StandardInput.WriteAsync(script.AsMemory(), cts.Token);
                await process.StandardInput.FlushAsync(cts.Token);
            }
            catch (IOException)
            {
                // Node mungkin sudah keluar lebih awal (mis. error argumen); lanjut baca stderr.
            }
            finally
            {
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(cts.Token);
            await Task.WhenAll(outTask, errTask);
            return (process.ExitCode, outTask.Result, errTask.Result);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort kill on timeout.
            }

            return (-1, string.Empty, $"Node patcher timed out after {timeoutSeconds}s.");
        }
    }
}


using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCPilotUI.App.Services;
using MCPilotUI.Core.Models;
using MCPilotUI.Core.Services;

namespace MCPilotUI.App.ViewModels;

/// <summary>
/// ViewModel Setup Wizard berbentuk Stepper 1-langkah-per-layar (Langkah 1 sampai 5).
/// Semua output log diteruskan langsung ke Live Log Drawer utama agar pengguna tidak perlu pindah halaman.
/// </summary>
public partial class SetupViewModel : ObservableObject
{
    private readonly MainViewModel _parent;
    private readonly PortableToolsService _tools = new();
    private readonly SetupService _setup = new();
    private CancellationTokenSource? _cts;
    private bool _checkingLogin;

    public SetupViewModel(MainViewModel parent)
    {
        _parent = parent;
        RepoPath = parent.RepoPath;
        Domain = CloudflareService.NormalizeDomain(parent.PublicUrl);
        TunnelName = parent.TunnelName;
        UseNamedTunnel = parent.UseNamedTunnel;
        SyncAllowedRootsFromString(parent.EnvAllowedRoots);
        McpPort = parent.McpPort;
        McpPortText = parent.McpPort.ToString();
    }

    public void SyncAllowedRootsFromString(string raw)
    {
        var parsed = EnvFile.ParseAllowedRoots(raw);
        AllowedRoots = string.Join(",", parsed);
        AllowedRootItems.Clear();
        if (parsed.Count == 0)
        {
            AllowedRootItems.Add(new AllowedRootEntry());
        }
        else
        {
            foreach (var p in parsed)
            {
                AllowedRootItems.Add(new AllowedRootEntry(p));
            }
        }
    }

    // --- Indeks Stepper (0..4) ---
    [ObservableProperty] private int _stepIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _progressText = "Ready to begin portable setup.";
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private string _doneText = string.Empty;

    public bool IsStep0 => StepIndex == 0;
    public bool IsStep1 => StepIndex == 1;
    public bool IsStep2 => StepIndex == 2;
    public bool IsStep3 => StepIndex == 3;
    public bool IsStep4 => StepIndex == 4;
    public bool CanGoBack => StepIndex > 0 && !IsBusy;
    public bool CanGoNext => StepIndex < 4 && !IsBusy;
    public double StepProgressPercent => (StepIndex + 1) * 20.0;

    public string StepTitle => StepIndex switch
    {
        0 => "Step 1 of 5 - Portable Runtime Tools",
        1 => "Step 2 of 5 - Clone MCP Server & 15-Tool Patch",
        2 => "Step 3 of 5 - Configure .env & Tunnel Mode",
        3 => "Step 4 of 5 - Cloudflare Named Tunnel",
        _ => "Step 5 of 5 - Verify MCP /health",
    };

    public string StepSubtitle => StepIndex switch
    {
        0 => "Download portable Node.js, cloudflared, and Git into data\\ without touching system PATH.",
        1 => "Clone the local MCP server into data\\local-mcp and auto-apply the bundled 15-tool patch.",
        2 => "Choose Named or Quick Tunnel, pick allowed project roots, and save .env + settings.json.",
        3 => "Sign in to Cloudflare in your browser, create the tunnel, and route DNS safely by Tunnel ID.",
        _ => "Temporarily boot MCP server to verify /health and tool count, then stop it for Control Center use.",
    };

    partial void OnStepIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsStep0));
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(IsStep4));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(StepProgressPercent));
        OnPropertyChanged(nameof(StepTitle));
        OnPropertyChanged(nameof(StepSubtitle));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoNext));
    }

    // --- Input Wizard ---
    [ObservableProperty] private string _repoPath = PortablePaths.DefaultRepoPath;
    [ObservableProperty] private string _domain = string.Empty;
    [ObservableProperty] private string _tunnelName = string.Empty;
    [ObservableProperty] private bool _useNamedTunnel = true;
    [ObservableProperty] private string _allowedRoots = string.Empty;
    public ObservableCollection<AllowedRootEntry> AllowedRootItems { get; } = new();
    [ObservableProperty] private int _mcpPort = 8787;
    [ObservableProperty] private string _mcpPortText = "8787";

    public bool IsQuickTunnel => !UseNamedTunnel;

    partial void OnUseNamedTunnelChanged(bool value) => OnPropertyChanged(nameof(IsQuickTunnel));

    // --- Status per langkah ---
    [ObservableProperty] private ObservableCollection<DownloadItem> _downloadItems = new();
    [ObservableProperty] private ObservableCollection<PrereqItem> _toolItems = new();
    [ObservableProperty] private bool _toolsReady;
    [ObservableProperty] private string _patchStatusText = "15-tool patch runs automatically right after cloning.";
    [ObservableProperty] private bool _isLoggedIn;
    [ObservableProperty] private string _loginStatusText = "Not checked yet";
    [ObservableProperty] private bool _tunnelCreated;

    public string DataFolder => PortablePaths.DataRoot;

    private void Log(string message) => _parent.AppendLog("Setup", message, "Setup");

    [RelayCommand]
    private void GoToStep(string stepText)
    {
        if (IsBusy || !int.TryParse(stepText, out var idx) || idx is < 0 or > 4)
        {
            return;
        }

        StepIndex = idx;
        IsDone = false;
    }

    [RelayCommand]
    private void NextStep()
    {
        if (StepIndex < 4)
        {
            // Lewati langkah 4 (Named Tunnel) jika pengguna memilih Quick Tunnel
            if (StepIndex == 2 && !UseNamedTunnel)
            {
                StepIndex = 4;
            }
            else
            {
                StepIndex++;
            }

            IsDone = false;
        }
    }

    [RelayCommand]
    private void PreviousStep()
    {
        if (StepIndex > 0)
        {
            if (StepIndex == 4 && !UseNamedTunnel)
            {
                StepIndex = 2;
            }
            else
            {
                StepIndex--;
            }

            IsDone = false;
        }
    }

    [RelayCommand]
    public async Task RefreshLoginStatusAsync()
    {
        if (_checkingLogin)
        {
            return;
        }

        _checkingLogin = true;
        try
        {
            LoginStatusText = "Verifying Cloudflare login...";
            var (ok, detail) = await CloudflareService.CheckLoginAsync(Log);
            IsLoggedIn = ok;
            LoginStatusText = detail;
            Log(detail);
        }
        finally
        {
            _checkingLogin = false;
        }
    }

    private IProgress<DownloadProgress> ProgressReporter(string toolName)
    {
        var item = DownloadItems.FirstOrDefault(d => d.ToolName == toolName);
        if (item is null)
        {
            item = new DownloadItem(toolName, toolName);
            DownloadItems.Add(item);
        }

        var captured = item;
        return new Progress<DownloadProgress>(p =>
        {
            captured.FileName = p.FileName;
            captured.TotalBytes = p.TotalBytes;
            captured.DownloadedBytes = p.DownloadedBytes;
            captured.Percent = p.Percent < 0 ? 0 : p.Percent * 100.0;
            captured.SpeedBytesPerSec = p.SpeedBytesPerSec;
            captured.EtaSeconds = p.EtaSeconds;
            captured.Status = p.Percent >= 1 ? "Done." : "Downloading...";
            Progress = captured.Percent;
            ProgressText = p.TotalBytes > 0
                ? $"Downloading {p.FileName} - {captured.DetailText}"
                : $"Downloading {p.FileName}...";
        });
    }

    // --- Langkah 1: Cek & Unduh Tools Portable ---
    [RelayCommand]
    public async Task CheckToolsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await CheckToolsCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Core tool check without the IsBusy guard, so DownloadToolsAsync
    /// can refresh ToolItems/ToolsReady after a download while IsBusy is true.</summary>
    public async Task CheckToolsCoreAsync()
    {
        ProgressText = "Checking portable tools in data\\...";
        var items = await _tools.CheckAsync();
        ToolItems = new ObservableCollection<PrereqItem>(items);
        // frpc is optional (only for frp / Both / Fallback mode) - it must not block setup readiness.
        ToolsReady = items.Where(i => i.Name != "frpc").All(i => i.Ok);
        Log($"Tool check complete: {items.Count(i => i.Ok)}/{items.Count} ready.");
        ProgressText = ToolsReady
            ? "All required tools are ready. You can proceed to Step 2."
            : "Some portable tools are missing. Click Download Missing Tools.";
    }

    [RelayCommand]
    private async Task DownloadToolsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        _parent.EnsureLogDrawerOpen();
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _cts, cts);
        prev?.Dispose();
        var token = cts.Token;
        try
        {
            if (DownloadItems.Count == 0)
            {
                DownloadItems = new ObservableCollection<DownloadItem>
                {
                    new("Node.js", "-"),
                    new("cloudflared", "-"),
                    new("Git", "-"),
                    new("frpc", "-"),
                };
            }

            var (nodeOk, nodeDetail) = await _tools.EnsureNodeAsync(ProgressReporter("Node.js"), Log, token);
            Log(nodeDetail);
            if (!nodeOk)
            {
                ProgressText = "Node.js setup failed. Check Live Log and retry.";
                return;
            }

            Progress = 0;
            var (cfOk, cfDetail) = await _tools.EnsureCloudflaredAsync(ProgressReporter("cloudflared"), Log, token);
            Log(cfDetail);
            if (!cfOk)
            {
                ProgressText = "cloudflared setup failed. Check Live Log and retry.";
                return;
            }

            Progress = 0;
            var (gitOk, gitDetail) = await _tools.EnsureGitAsync(ProgressReporter("Git"), Log, token);
            Log(gitDetail);
            if (!gitOk)
            {
                ProgressText = "PortableGit setup failed. Check Live Log and retry.";
                return;
            }

            // frpc is optional: only needed for the frp tunnel mode. A failed
            // download must not block the Cloudflare-only setup.
            Progress = 0;
            var (frpcOk, frpcDetail) = await _tools.EnsureFrpcAsync(ProgressReporter("frpc"), Log, token);
            Log(frpcDetail);
            if (!frpcOk)
            {
                Log("frpc download failed (optional) - frp tunnel mode will be unavailable until frpc is downloaded.");
            }

            Progress = 100;
            ProgressText = "All portable tools downloaded and verified.";
            await CheckToolsCoreAsync();
            await _parent.CheckPrereqsAsync();
            _parent.ShowToast("Portable tools ready.");
        }
        catch (OperationCanceledException)
        {
            ProgressText = "Download cancelled.";
            Log("Tool download cancelled by user.");
        }
        catch (Exception ex)
        {
            ProgressText = "Download failed: " + ex.Message;
            Log("Download failed: " + ex.Message);
        }
        finally
        {
            var cur = Interlocked.Exchange(ref _cts, null);
            cur?.Dispose();
            IsBusy = false;
        }
    }

    /// <summary>Cancels any in-flight tool download. Called by
    /// MainViewModel.Shutdown() so a download cannot outlive the app.</summary>
    public void CancelDownloads()
    {
        var cur = Volatile.Read(ref _cts);
        if (cur is null)
        {
            return;
        }

        try
        {
            cur.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Download sudah selesai tepat saat pembatalan dipanggil.
        }
    }

    [RelayCommand]
    private void CancelDownload() => CancelDownloads();

    // --- Langkah 2: Clone Repo & Auto-Patch 15 Tools ---
    [RelayCommand]
    private async Task PickRepoFolderAsync()
    {
        var picked = await FolderPickerService.PickFolderAsync(RepoPath, "Select MCP Repository Folder");
        if (picked is not null)
        {
            RepoPath = picked;
            Log("Repo folder selected: " + picked);
        }
    }

    [RelayCommand]
    private async Task CloneRepoAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(RepoPath))
        {
            ProgressText = "Choose a repo folder first.";
            return;
        }

        IsBusy = true;
        _parent.EnsureLogDrawerOpen();
        ProgressText = "Cloning MCP server repository and applying 15-tool patch...";
        try
        {
            var (ok, detail) = await _setup.CloneRepoAsync(RepoPath.Trim(), Log);
            Log(detail);
            ProgressText = detail;
            PatchStatusText = ToolPatchService.IsPatched(RepoPath.Trim())
                ? "15-tool patch applied (15 tools verified in src/tools.mjs)."
                : "15-tool patch not applied yet: " + detail;

            if (ok)
            {
                _parent.RepoPath = RepoPath.Trim();
                _parent.RefreshToolsCommand.Execute(null);
                await _parent.CheckPrereqsAsync();
                _parent.ShowToast("MCP repo ready with 15 default tools.");
                StepIndex = 2;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Langkah 3: Tulis .env & Simpan Pengaturan ---
    [RelayCommand]
    private void AddAllowedRoot()
    {
        AllowedRootItems.Add(new AllowedRootEntry());
    }

    [RelayCommand]
    private async Task BrowseAllowedRootAsync(AllowedRootEntry? entry)
    {
        var initial = entry is not null && !string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : null;
        var picked = await FolderPickerService.PickFolderAsync(initial, "Select Project Folder for ALLOWED_ROOTS");
        if (picked is null)
        {
            return;
        }

        if (entry is not null)
        {
            entry.Path = picked;
        }
        else
        {
            AllowedRootItems.Add(new AllowedRootEntry(picked));
        }

        Log("Selected ALLOWED_ROOTS folder: " + picked);
    }

    [RelayCommand]
    private void RemoveAllowedRoot(AllowedRootEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        if (AllowedRootItems.Count <= 1)
        {
            entry.Path = string.Empty;
            return;
        }

        AllowedRootItems.Remove(entry);
    }

    [RelayCommand]
    private void WriteEnvAndSave()
    {
        if (IsBusy)
        {
            return;
        }

        if (UseNamedTunnel && string.IsNullOrWhiteSpace(Domain))
        {
            ProgressText = "Enter your domain first (required for Named Tunnel).";
            _parent.ShowToast("Domain is required for Named Tunnel.");
            return;
        }

        if (UseNamedTunnel && string.IsNullOrWhiteSpace(TunnelName))
        {
            ProgressText = "Enter a tunnel name first (required for Named Tunnel).";
            _parent.ShowToast("Tunnel name is required for Named Tunnel.");
            return;
        }

        var joinedRoots = EnvFile.JoinAllowedRoots(AllowedRootItems.Select(x => x.Path));
        if (string.IsNullOrWhiteSpace(joinedRoots))
        {
            ProgressText = "Add at least one folder for ALLOWED_ROOTS.";
            _parent.ShowToast("ALLOWED_ROOTS cannot be empty.");
            return;
        }

        SyncAllowedRootsFromString(joinedRoots);

        if (!int.TryParse(McpPortText.Trim(), out var parsedPort) || parsedPort is < 1 or > 65535)
        {
            ProgressText = "MCP port must be between 1 and 65535.";
            _parent.ShowToast("Invalid MCP port.");
            return;
        }

        McpPort = parsedPort;
        McpPortText = parsedPort.ToString();

        var cleanDomain = CloudflareService.NormalizeDomain(Domain);
        if (UseNamedTunnel && string.IsNullOrWhiteSpace(cleanDomain))
        {
            ProgressText = "Enter a valid domain first (required for Named Tunnel).";
            _parent.ShowToast("Valid domain is required for Named Tunnel.");
            return;
        }

        if (UseNamedTunnel)
        {
            Domain = cleanDomain;
        }

        var publicUrl = UseNamedTunnel ? "https://" + cleanDomain : string.Empty;

        var (ok, detail) = _setup.WriteEnv(RepoPath.Trim(), joinedRoots, publicUrl, McpPortText);
        Log(detail);
        ProgressText = detail;
        if (!ok)
        {
            _parent.ShowToast(detail);
            return;
        }

        _parent.RepoPath = RepoPath.Trim();
        _parent.TunnelName = TunnelName.Trim();
        _parent.UseNamedTunnel = UseNamedTunnel;
        _parent.PublicUrl = publicUrl;
        _parent.McpPort = McpPort;
        _parent.McpPortText = McpPortText;
        _parent.SyncEnvAllowedRootsFromString(joinedRoots);
        _parent.EnvPublicUrl = publicUrl;
        _parent.EnvPort = McpPortText;
        _parent.SaveSettingsCommand.Execute(null);

        StepIndex = UseNamedTunnel ? 3 : 4;
    }

    // --- Langkah 4: Named Tunnel (Login & Create + Route DNS) ---
    [RelayCommand]
    private async Task CloudflareLoginAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        _parent.EnsureLogDrawerOpen();
        ProgressText = "Waiting for Cloudflare browser login...";
        try
        {
            var (ok, detail) = await _setup.CloudflareLoginAsync(Log);
            Log(detail);
            ProgressText = detail;
            await RefreshLoginStatusAsync();
            await _parent.RefreshCloudflareLoginAsync();
            _parent.ShowToast(ok ? "Cloudflare login complete." : "Cloudflare login did not finish.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateTunnelAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        _parent.EnsureLogDrawerOpen();
        ProgressText = "Creating Named Tunnel and routing DNS by Tunnel ID...";
        try
        {
            var cleanDomain = CloudflareService.NormalizeDomain(Domain);
            Domain = cleanDomain;
            var (ok, detail) = await _setup.CreateTunnelAsync(TunnelName.Trim(), cleanDomain, Log, McpPort);
            Log(detail);
            ProgressText = detail;
            TunnelCreated = ok;
            await _parent.CheckPrereqsAsync();
            if (ok)
            {
                _parent.ShowToast("Named Tunnel created and verified.");
                StepIndex = 4;
            }
            else
            {
                _parent.ShowToast("Tunnel setup failed. See Live Log.");
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Langkah 5: Test /health MCP (sementara saja, lalu stop kembali) ---
    [RelayCommand]
    private async Task TestMcpAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        _parent.EnsureLogDrawerOpen();
        ProgressText = "Temporarily starting MCP server and checking /health...";
        var wasRunning = _parent.IsMcpRunning;
        try
        {
            if (!wasRunning)
            {
                await _parent.StartMcpCommand.ExecuteAsync(null);
            }

            // Polling /health hingga ~8 detik (keluar segera saat sehat atau bila proses MCP mati).
            var ok = false;
            var detail = $"No /health response on port {McpPort}. Is the MCP server running?";
            for (var attempt = 0; attempt < 16; attempt++)
            {
                (ok, detail) = await _setup.TestHealthAsync(McpPort);
                if (ok || (!wasRunning && !_parent.IsMcpRunning))
                {
                    break;
                }

                await Task.Delay(500);
            }

            Log(detail);
            ProgressText = detail;
            if (ok)
            {
                IsDone = true;
                DoneText = wasRunning
                    ? "Setup test passed! MCP server is healthy and running."
                    : "Setup test passed! MCP was stopped after the check. Switch to Control tab to Start All.";
                Log(DoneText);
                _parent.ShowToast("MCP health test passed!");
            }
            else
            {
                _parent.ShowToast("MCP health check failed. See Live Log.");
            }
        }
        finally
        {
            if (!wasRunning && _parent.IsMcpRunning)
            {
                await _parent.StopMcpCommand.ExecuteAsync(null);
                Log("MCP stopped after test - start it from the Control tab.");
            }

            IsBusy = false;
        }
    }

    [RelayCommand]
    private void GoToControlCenter() => _parent.NavigateCommand.Execute("Control");

    [RelayCommand]
    private void OpenDataFolder() => _parent.OpenPathCommand.Execute(PortablePaths.DataRoot);
}


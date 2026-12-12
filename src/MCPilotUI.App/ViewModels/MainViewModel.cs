using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCPilotUI.App.Services;
using MCPilotUI.Core.Models;
using MCPilotUI.Core.Services;

namespace MCPilotUI.App.ViewModels;

/// <summary>
/// ViewModel utama MCPilotUI:
/// - Top Tab Bar gaya Zed (Control, Setup, Tools, Settings, About)
/// - 1-klik Start All & Stop All + kontrol terpisah MCP & Cloudflare Tunnel
/// - Collapsible Bottom Live Log Drawer dengan filter kategori
/// - Settings dibagi 4 sub-tab (General, Tunnel, .env, Cloudflare API)
/// - Auto-buka tab Setup jika tools portable atau repo MCP belum siap
/// - Modal konfirmasi in-app bergaya GitHub Dark (tanpa dialog OS)
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ManagedProcess _mcp = new();
    private bool _refreshingHealth;
    private bool _disposed;
    private readonly ManagedProcess _tunnel = new();
    private readonly ManagedProcess _frp = new();

    // Fallback switcher: consecutive public /health failures/successes per tunnel.
    private int _cloudflareFailStreak;
    private int _frpFailStreak;
    private int _cloudflareOkStreak;

    // Quick Tunnel warm-up: jumlah tick (tiap 5 detik) sejak Quick Tunnel
    // berjalan tanpa URL. Maksimal 6 tick (~30 detik) — setelah itu URL
    // yang tidak kunjung muncul dihitung sebagai gagal, bukan menunggu
    // selamanya. Di-reset saat URL muncul / streak di-reset.
    private int _cloudflareWarmupTicks;
    private int _frpOkStreak; 
    private string _activeTunnel = "Cloudflare"; // "Cloudflare" or "Frp" — only used in Fallback mode.

    // Generation counter for fallback probes: incremented on every streak
    // reset, so a stale Task.WhenAll result (started before the reset) is
    // recognised as stale and discarded after the await.
    private int _fallbackGeneration;
    private readonly DispatcherTimer _healthTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private AppSettings _settings = SettingsService.Load();

    // Palet warna status ketat GitHub Dark
    private static readonly IBrush RedBrush = new SolidColorBrush(Color.Parse("#f85149"));
    private static readonly IBrush GreenBrush = new SolidColorBrush(Color.Parse("#3fb950"));
    private static readonly IBrush OrangeBrush = new SolidColorBrush(Color.Parse("#d29922"));
    private static readonly IBrush BlueBrush = new SolidColorBrush(Color.Parse("#58a6ff"));

    // --- Navigasi Top Tab Bar (Zed-style) ---
    [ObservableProperty] private bool _isControlTab = true;
    [ObservableProperty] private bool _isSetupTab;
    [ObservableProperty] private bool _isToolsTab;
    [ObservableProperty] private bool _isSettingsTab;
    [ObservableProperty] private bool _isAboutTab;

    // --- Sub-tab di dalam Settings (General, Tunnel, .env, Cloudflare API) ---
    [ObservableProperty] private bool _isSettingsGeneralTab = true;
    [ObservableProperty] private bool _isSettingsTunnelTab;
    [ObservableProperty] private bool _isSettingsEnvTab;
    [ObservableProperty] private bool _isSettingsCloudflareTab;

    // --- Live Log Drawer di bagian bawah ---
    [ObservableProperty] private bool _isLogDrawerOpen = true;
    [ObservableProperty] private string _logFilter = "All";

    public bool IsFilterAll => LogFilter == "All";
    public bool IsFilterMcp => LogFilter == "MCP";
    public bool IsFilterTunnel => LogFilter == "Tunnel";
    public bool IsFilterSetup => LogFilter == "Setup";

    // --- Status Layanan ---
    [ObservableProperty] private string _mcpStatusText = "Stopped";
    [ObservableProperty] private IBrush _mcpStatusBrush = RedBrush;
    [ObservableProperty] private string _tunnelStatusText = "Stopped";
    [ObservableProperty] private IBrush _tunnelStatusBrush = RedBrush;
    [ObservableProperty] private string _tunnelUrl = string.Empty;
    [ObservableProperty] private string _frpStatusText = "Stopped";
    [ObservableProperty] private IBrush _frpStatusBrush = RedBrush;
    [ObservableProperty] private string _frpUrl = string.Empty;
    [ObservableProperty] private bool _isFrpRunning;
    [ObservableProperty] private string _activeTunnelText = "Active tunnel: Cloudflare"; 
    [ObservableProperty] private string _overallTunnelStatusText = "Cloudflare: Stopped";
    [ObservableProperty] private IBrush _overallTunnelStatusBrush = RedBrush;
    [ObservableProperty] private string _healthText = "Health: unreachable - MCP is stopped.";
    [ObservableProperty] private string _allowedRootsText = "Allowed roots: (not loaded)";
    [ObservableProperty] private bool _isMcpRunning;
    [ObservableProperty] private bool _isTunnelRunning;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _tunnelWarningText = string.Empty;

    public bool HasTunnelWarning => !string.IsNullOrWhiteSpace(TunnelWarningText);
    public bool CanStartAll => !IsBusy && (!IsMcpRunning || (ShouldRunCloudflare && !IsTunnelRunning) || (ShouldRunFrp && !IsFrpRunning));
    public bool CanStopAll => !IsBusy && (IsMcpRunning || IsTunnelRunning || IsFrpRunning);

    // Per-service start/stop guards (bound to the individual buttons): a
    // double-click while IsBusy must not start two MCP/tunnel/frp processes.
    public bool CanStartMcp => !IsBusy && !IsMcpRunning;
    public bool CanStopMcp => !IsBusy && IsMcpRunning;
    public bool CanStartTunnel => !IsBusy && !IsTunnelRunning;
    public bool CanStopTunnel => !IsBusy && IsTunnelRunning;
    public bool CanStartFrp => !IsBusy && !IsFrpRunning;
    public bool CanStopFrp => !IsBusy && IsFrpRunning;

    private void NotifyServiceCanProperties()
    {
        OnPropertyChanged(nameof(CanStartMcp));
        OnPropertyChanged(nameof(CanStopMcp));
        OnPropertyChanged(nameof(CanStartTunnel));
        OnPropertyChanged(nameof(CanStopTunnel));
        OnPropertyChanged(nameof(CanStartFrp));
        OnPropertyChanged(nameof(CanStopFrp));
    }

    // Tunnel mode helpers (bound to the 4-option selector in Control / Settings).
    public bool IsModeCloudflare => TunnelMode == "Cloudflare";
    public bool IsModeFrp => TunnelMode == "Frp";
    public bool IsModeBoth => TunnelMode == "Both";
    public bool IsModeFallback => TunnelMode == "Fallback";
    public bool IsFallbackPrimaryCloudflare => FallbackPrimary == "Cloudflare";
    public bool IsFallbackPrimaryFrp => FallbackPrimary == "Frp"; 

    partial void OnIsMcpRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartAll));
        OnPropertyChanged(nameof(CanStopAll));
        NotifyServiceCanProperties();
    }

    partial void OnIsTunnelRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartAll));
        OnPropertyChanged(nameof(CanStopAll));
        NotifyServiceCanProperties();
    }

    partial void OnIsFrpRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartAll));
        OnPropertyChanged(nameof(CanStopAll));
        NotifyServiceCanProperties();
    }

    partial void OnTunnelModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsModeCloudflare));
        OnPropertyChanged(nameof(IsModeFrp));
        OnPropertyChanged(nameof(IsModeBoth));
        OnPropertyChanged(nameof(IsModeFallback));
        OnPropertyChanged(nameof(CanStartAll));
        ResetFallbackStreaks();
        if (string.Equals(value, "Fallback", StringComparison.OrdinalIgnoreCase))
        {
            _activeTunnel = FallbackPrimary;
        }

        RefreshTunnelUrl();
    }

    partial void OnFallbackPrimaryChanged(string value)
    {
        OnPropertyChanged(nameof(IsFallbackPrimaryCloudflare));
        OnPropertyChanged(nameof(IsFallbackPrimaryFrp));
        _activeTunnel = string.Equals(value, "Frp", StringComparison.OrdinalIgnoreCase) ? "Frp" : "Cloudflare";
        ResetFallbackStreaks();
        RefreshTunnelUrl();
    } 

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartAll));
        OnPropertyChanged(nameof(CanStopAll));
        NotifyServiceCanProperties();
    }

    // --- Cloudflare Login & MCP AUTH ---
    [ObservableProperty] private bool _isCloudflareLoggedIn;
    [ObservableProperty] private string _cloudflareLoginText = "Not verified yet";
    [ObservableProperty] private string _authSecretMasked = "Not available - start MCP first.";
    [ObservableProperty] private bool _authSecretAvailable;
    private string? _mcpAuthSecret;

    // --- Pengaturan 100% Portable ---
    [ObservableProperty] private string _repoPath = PortablePaths.DefaultRepoPath;
    [ObservableProperty] private string _tunnelName = string.Empty;
    [ObservableProperty] private bool _useNamedTunnel = true;
    [ObservableProperty] private string _publicUrl = string.Empty;
    [ObservableProperty] private int _mcpPort = 8787;
    [ObservableProperty] private string _mcpPortText = "8787";
    [ObservableProperty] private string _cloudflareApiToken = string.Empty;

    // --- Tunnel mode & frp (4 modes: Cloudflare / Frp / Both / Fallback) ---
    [ObservableProperty] private string _tunnelMode = "Cloudflare";
    [ObservableProperty] private string _frpServerAddr = string.Empty;
    [ObservableProperty] private string _frpServerPortText = "7000";
    [ObservableProperty] private string _frpToken = string.Empty;
    [ObservableProperty] private string _frpSubdomain = "mcp";
    [ObservableProperty] private string _frpPublicUrl = string.Empty;
    [ObservableProperty] private string _fallbackPrimary = "Cloudflare";

    public string FrpTokenMasked => FrpService.MaskToken(FrpToken); 
    [ObservableProperty] private bool _showTrayIcon = true;
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private bool _runOnStartup;

    // --- Editor .env ---
    [ObservableProperty] private string _envAllowedRoots = string.Empty;
    public ObservableCollection<AllowedRootEntry> EnvAllowedRootItems { get; } = new();
    [ObservableProperty] private string _envPublicUrl = string.Empty;
    [ObservableProperty] private string _envPort = "8787";

    // --- Koleksi UI ---
    [ObservableProperty] private ObservableCollection<PrereqItem> _prereqs = new();
    [ObservableProperty] private ObservableCollection<ToolItem> _defaultToolItems = new();
    [ObservableProperty] private ObservableCollection<ToolItem> _optionalToolItems = new();
    private readonly List<LogEntry> _allLogs = new();
    [ObservableProperty] private ObservableCollection<LogEntry> _filteredLogs = new();
    [ObservableProperty] private int _logCount;

    // --- Setup Wizard (Stepper 1 langkah per layar) ---
    public SetupViewModel Setup { get; }

    // --- Self-Update & Info Versi ---
    public string AppVersionTag => AppUpdateService.GetCurrentVersionTag();
    public string AppVersionText => $"MCPilotUI {AppVersionTag}";
    public string AppFolderPath => PortablePaths.AppRoot;
    public string DataFolderPath => PortablePaths.DataRoot;

    [ObservableProperty] private string _updateStatusText = $"Current version {AppUpdateService.GetCurrentVersionTag()} - Check GitHub Releases for updates.";
    [ObservableProperty] private bool _isCheckingUpdate;
    [ObservableProperty] private bool _isDownloadingUpdate;
    [ObservableProperty] private double _updateProgress;
    [ObservableProperty] private bool _isUpdateAvailable;
    [ObservableProperty] private bool _isUpdateBannerDismissed;
    [ObservableProperty] private string _latestVersionTag = string.Empty;
    [ObservableProperty] private string? _latestDownloadUrl;
    private string? _latestSha256Url;
    [ObservableProperty] private string _latestReleaseUrl = AppUpdateService.LatestReleasePageUrl;

    public bool CanUpdateAndRestart => IsUpdateAvailable && !string.IsNullOrWhiteSpace(LatestDownloadUrl) && !IsDownloadingUpdate;
    public bool IsUpdateBannerVisible => IsUpdateAvailable && !IsUpdateBannerDismissed;
    public string UpdateBannerText => string.IsNullOrWhiteSpace(LatestVersionTag)
        ? "A new version of MCPilotUI is available."
        : $"MCPilotUI {LatestVersionTag} is available (current {AppVersionTag}).";

    partial void OnIsUpdateAvailableChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUpdateAndRestart));
        OnPropertyChanged(nameof(IsUpdateBannerVisible));
    }

    partial void OnIsUpdateBannerDismissedChanged(bool value) => OnPropertyChanged(nameof(IsUpdateBannerVisible));
    partial void OnLatestVersionTagChanged(string value) => OnPropertyChanged(nameof(UpdateBannerText));
    partial void OnLatestDownloadUrlChanged(string? value) => OnPropertyChanged(nameof(CanUpdateAndRestart));
    partial void OnIsDownloadingUpdateChanged(bool value) => OnPropertyChanged(nameof(CanUpdateAndRestart));

    // --- In-App Toast & Modal Konfirmasi Custom (tanpa dialog OS) ---
    [ObservableProperty] private string _toastText = string.Empty;
    [ObservableProperty] private bool _isToastVisible;

    [ObservableProperty] private bool _isConfirmVisible;
    [ObservableProperty] private string _confirmTitle = string.Empty;
    [ObservableProperty] private string _confirmMessage = string.Empty;
    [ObservableProperty] private string _confirmButtonText = "Confirm";
    private TaskCompletionSource<bool>? _confirmTcs;

    public MainViewModel()
    {
        RepoPath = PortablePaths.ResolveRepoPath(_settings.RepoPath);
        TunnelName = _settings.TunnelName;
        UseNamedTunnel = _settings.UseNamedTunnel;
        PublicUrl = _settings.PublicUrl;
        TunnelMode = NormalizeTunnelMode(_settings.TunnelMode);
        FrpServerAddr = (_settings.FrpServerAddr ?? string.Empty).Trim();
        FrpServerPortText = _settings.FrpServerPort is >= 1 and <= 65535 ? _settings.FrpServerPort.ToString() : "7000";
        FrpToken = _settings.FrpToken;
        FrpSubdomain = string.IsNullOrWhiteSpace(_settings.FrpSubdomain) ? "mcp" : _settings.FrpSubdomain.Trim();
        // An empty FrpPublicUrl is derived from the subdomain (e.g. subdomain
        // "dev" -> https://dev.example.com), never hard-coded to "mcp".
        FrpPublicUrl = FrpService.ResolvePublicUrl(_settings.FrpPublicUrl, FrpSubdomain);
        FallbackPrimary = string.Equals(_settings.FallbackPrimary, "Frp", StringComparison.OrdinalIgnoreCase) ? "Frp" : "Cloudflare";
        _activeTunnel = FallbackPrimary;
        McpPort = _settings.McpPort;
        McpPortText = _settings.McpPort.ToString();
        CloudflareApiToken = _settings.CloudflareApiToken;
        ShowTrayIcon = _settings.ShowTrayIcon;
        MinimizeToTray = _settings.MinimizeToTray;
        IsLogDrawerOpen = _settings.ShowLogDrawer;
        RunOnStartup = StartupService.SyncOnStartup(_settings.RunOnStartup);

        LoadEnv();
        Setup = new SetupViewModel(this);
        RefreshTunnelUrl();
        UpdateTunnelWarning();

        _healthTimer.Tick += async (_, _) => await RefreshHealthAsync();
        _healthTimer.Start();
        _toastTimer.Tick += (_, _) => IsToastVisible = false;

        _mcp.Exited += _ => Dispatcher.UIThread.Post(() =>
        {
            IsMcpRunning = false;
            McpStatusText = "Stopped";
            McpStatusBrush = RedBrush;
            UpdateTunnelWarning();
            AppendLog("MCP", "MCP server process exited.", "MCP");
        });

        _tunnel.Exited += _ => Dispatcher.UIThread.Post(() =>
        {
            IsTunnelRunning = false;
            TunnelStatusText = "Stopped";
            TunnelStatusBrush = RedBrush;
            RefreshTunnelUrl();
            AppendLog("Tunnel", "Cloudflare Tunnel process exited.", "Tunnel");
        });

        _frp.Exited += _ => Dispatcher.UIThread.Post(() =>
        {
            IsFrpRunning = false;
            FrpStatusText = "Stopped";
            FrpStatusBrush = RedBrush;
            RefreshTunnelUrl();
            AppendLog("Tunnel", "frp Tunnel process exited.", "Tunnel");
        });

        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        RefreshAuthSecret();
        RefreshTools();
        await CheckPrereqsAsync();
        await RefreshHealthAsync();
        await RefreshCloudflareLoginAsync();

        // Auto-buka tab Setup jika portable tools atau repo MCP belum siap
        // (frpc sengaja tidak wajib: hanya dibutuhkan untuk mode frp / Both / Fallback).
        var repoReady = File.Exists(Path.Combine(RepoPath, "src", "server.mjs"));
        var toolsReady = PortablePaths.HasPortableNode && PortablePaths.HasPortableCloudflared && PortablePaths.HasPortableGit;
        if (!repoReady || !toolsReady)
        {
            Navigate("Setup");
            await Setup.CheckToolsAsync();
            AppendLog("App", "Portable environment incomplete - opened Setup Wizard automatically.", "Setup");
            ShowToast("Portable setup needed - follow Steps 1 to 5.");
        }
        else
        {
            AppendLog("App", "MCPilotUI ready (100% portable in data\\).", "App");
        }

        _ = CheckAppUpdateSilentAsync();
    }

    /// <summary>Stops the timers and all child processes (MCP, Cloudflare, frp).
    /// Called on real exit (tray Exit / window close / update and restart) so no
    /// orphan node/cloudflared/frpc process keeps holding port 8787. Idempotent.</summary>
    public void Shutdown()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { _healthTimer.Stop(); } catch { }
        try { _toastTimer.Stop(); } catch { }
        try { Setup?.CancelDownloads(); } catch { }
        try { _mcp.Dispose(); } catch { }
        try { _tunnel.Dispose(); } catch { }
        try { _frp.Dispose(); } catch { }
    }

    public void Dispose() => Shutdown();

    // --- Navigasi Top Tab & Settings Sub-Tab ---

    [RelayCommand]
    private void SetTunnelMode(string? mode)
    {
        TunnelMode = NormalizeTunnelMode(mode);
        SaveTunnelModeToDisk();
        ShowToast("Tunnel mode: " + TunnelMode + ".");
    }

    [RelayCommand]
    private void SetFallbackPrimary(string? primary)
    {
        FallbackPrimary = string.Equals(primary, "Frp", StringComparison.OrdinalIgnoreCase) ? "Frp" : "Cloudflare";
        SaveTunnelModeToDisk();
        ShowToast("Fallback primary: " + FallbackPrimary + ".");
    }

    /// <summary>Saves only TunnelMode/FallbackPrimary to data\settings.json, so a
    /// mode change in the Control tab survives an app restart without the user
    /// having to press Save Tunnel Settings in Settings.</summary>
    private void SaveTunnelModeToDisk()
    {
        try
        {
            var disk = SettingsService.Load();
            disk.TunnelMode = NormalizeTunnelMode(TunnelMode);
            disk.FallbackPrimary = string.Equals(FallbackPrimary, "Frp", StringComparison.OrdinalIgnoreCase) ? "Frp" : "Cloudflare";
            SettingsService.Save(disk);
            _settings = disk;
        }
        catch
        {
            // Never block a mode change if settings.json cannot be written.
        }
    }

    [RelayCommand]
    private void Navigate(string tab)
    {
        IsControlTab = tab == "Control";
        IsSetupTab = tab == "Setup";
        IsToolsTab = tab == "Tools";
        IsSettingsTab = tab == "Settings";
        IsAboutTab = tab == "About";

        if (IsSettingsTab)
        {
            LoadEnv();
        }
        else if (IsToolsTab)
        {
            RefreshTools();
        }
        else if (IsSetupTab)
        {
            _ = Setup.CheckToolsAsync();
        }
    }

    [RelayCommand]
    private void NavigateSettingsSubTab(string subTab)
    {
        IsSettingsGeneralTab = subTab == "General";
        IsSettingsTunnelTab = subTab == "Tunnel";
        IsSettingsEnvTab = subTab == "Env";
        IsSettingsCloudflareTab = subTab == "Cloudflare";

        if (IsSettingsEnvTab)
        {
            LoadEnv();
        }
    }

    // --- Live Log Drawer ---

    [RelayCommand]
    private void ToggleLogDrawer()
    {
        IsLogDrawerOpen = !IsLogDrawerOpen;
        SaveLogDrawerPreference();
    }

    public void EnsureLogDrawerOpen()
    {
        if (!IsLogDrawerOpen)
        {
            IsLogDrawerOpen = true;
            SaveLogDrawerPreference();
        }
    }

    private void SaveLogDrawerPreference()
    {
        try
        {
            var disk = SettingsService.Load();
            disk.ShowLogDrawer = IsLogDrawerOpen;
            SettingsService.Save(disk);
        }
        catch
        {
            // Abaikan kegagalan simpan preferensi panel log.
        }
    }

    [RelayCommand]
    private void SetLogFilter(string category)
    {
        LogFilter = category;
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterMcp));
        OnPropertyChanged(nameof(IsFilterTunnel));
        OnPropertyChanged(nameof(IsFilterSetup));
        RebuildFilteredLogs();
    }

    [RelayCommand]
    private void ClearLog()
    {
        _allLogs.Clear();
        FilteredLogs.Clear();
        LogCount = 0;
        AppendLog("App", "Live log cleared.", "App");
    }

    public void AppendLog(string source, string message, string category = "App")
    {
        var entry = new LogEntry(DateTime.Now.ToString("HH:mm:ss"), source, message, category);

        void Add()
        {
            _allLogs.Add(entry);
            while (_allLogs.Count > 600)
            {
                _allLogs.RemoveAt(0);
            }

            if (LogFilter == "All" || string.Equals(entry.Category, LogFilter, StringComparison.OrdinalIgnoreCase))
            {
                FilteredLogs.Add(entry);
                while (FilteredLogs.Count > 600)
                {
                    FilteredLogs.RemoveAt(0);
                }
            }

            LogCount = _allLogs.Count;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Add();
        }
        else
        {
            Dispatcher.UIThread.Post(Add);
        }
    }

    private void RebuildFilteredLogs()
    {
        var items = LogFilter == "All"
            ? _allLogs
            : _allLogs.Where(e => string.Equals(e.Category, LogFilter, StringComparison.OrdinalIgnoreCase));
        FilteredLogs = new ObservableCollection<LogEntry>(items);
    }

    // --- Modal Konfirmasi Custom In-App ---

    public Task<bool> ShowConfirmAsync(string title, string message, string confirmButton = "Delete")
    {
        _confirmTcs?.TrySetResult(false);
        _confirmTcs = new TaskCompletionSource<bool>();
        ConfirmTitle = title;
        ConfirmMessage = message;
        ConfirmButtonText = confirmButton;
        IsConfirmVisible = true;
        return _confirmTcs.Task;
    }

    [RelayCommand]
    private void ConfirmModalAccept()
    {
        IsConfirmVisible = false;
        _confirmTcs?.TrySetResult(true);
    }

    [RelayCommand]
    private void ConfirmModalCancel()
    {
        IsConfirmVisible = false;
        _confirmTcs?.TrySetResult(false);
    }

    // --- 1-Klik Start All & Stop All ---

    private static string NormalizeTunnelMode(string? mode)
    {
        if (string.Equals(mode, "Frp", StringComparison.OrdinalIgnoreCase))
        {
            return "Frp";
        }

        if (string.Equals(mode, "Both", StringComparison.OrdinalIgnoreCase))
        {
            return "Both";
        }

        if (string.Equals(mode, "Fallback", StringComparison.OrdinalIgnoreCase))
        {
            return "Fallback";
        }

        return "Cloudflare";
    }

    private bool ShouldRunCloudflare => TunnelMode is "Cloudflare" or "Both" or "Fallback";
    private bool ShouldRunFrp => TunnelMode is "Frp" or "Both" or "Fallback";

    // URL aktif yang dipakai Gemini: di Fallback, yang utama; di Both, Cloudflare
    // (frp tetap tampil di kartunya sendiri); di mode tunggal, URL mode itu.
    public string ActiveTunnelUrl => TunnelMode switch
    {
        "Frp" => FrpUrl,
        // Both: pilih tunnel yang memang berjalan — bila Cloudflare mati
        // dan hanya frp yang jalan, jangan kembalikan URL Cloudflare mati.
        "Both" => IsTunnelRunning ? TunnelUrl : IsFrpRunning ? FrpUrl : TunnelUrl,
        "Fallback" => _activeTunnel == "Frp" ? FrpUrl : TunnelUrl,
        _ => TunnelUrl,
    };

    [RelayCommand]
    private async Task StartAllAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            ResetFallbackStreaks();
            if (TunnelMode == "Fallback")
            {
                _activeTunnel = FallbackPrimary;
            }

            if (!IsMcpRunning)
            {
                await StartMcpCoreAsync();
            }

            if (!IsMcpRunning)
            {
                return;
            }

            if (ShouldRunCloudflare && !IsTunnelRunning)
            {
                await StartTunnelCoreAsync();
            }

            // Fallback: start BOTH together (hot standby). Jangan start cadangan
            // belakangan — starting butuh waktu (proses + TLS + connect ke droplet).
            if (ShouldRunFrp && !IsFrpRunning)
            {
                await StartFrpCoreAsync();
            }

            RefreshTunnelUrl();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await StopAllCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Stops every child process without the IsBusy guard: UpdateAndRestartAsync
    // calls this after a download (IsBusy may still be set there), and the
    // update swap script must only run after the children are stopped.
    private async Task StopAllCoreAsync()
    {
        ResetFallbackStreaks();
        if (IsTunnelRunning)
        {
            await StopTunnelCoreAsync();
        }

        if (IsFrpRunning)
        {
            await StopFrpCoreAsync();
        }

        if (IsMcpRunning)
        {
            await StopMcpCoreAsync();
        }
    }

    // --- Kontrol MCP Server ---

    [RelayCommand]
    private async Task StartMcpAsync()
    {
        if (IsBusy || IsMcpRunning)
        {
            return;
        }

        // Lock IsBusy for the whole operation (like StartAllAsync): a fast
        // double-click or a tray-menu click during the start delay must not
        // start two processes.
        IsBusy = true;
        try
        {
            await StartMcpCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StartMcpCoreAsync()
    {
        // Never start a child process while the app is shutting down.
        if (_disposed)
        {
            return;
        }

        var serverPath = Path.Combine(RepoPath, "src", "server.mjs");
        if (!File.Exists(serverPath))
        {
            ShowToast("src/server.mjs not found. Open Setup Wizard first.");
            AppendLog("MCP", "Start refused: src/server.mjs not found in " + RepoPath, "MCP");
            return;
        }

        var nodeExe = PortablePaths.ResolveNodeExe();
        var (strayKilled, _) = await Task.Run(() => ManagedProcess.KillProcessesByExePath(nodeExe));
        if (strayKilled > 0)
        {
            AppendLog("MCP", $"Cleaned up {strayKilled} stray node process(es) before starting.", "MCP");
        }

        // Shutdown bisa terjadi saat sweep berjalan: cek ulang sebelum spawn,
        // jangan biarkan proses baru lahir setelah Shutdown().
        if (_disposed)
        {
            return;
        }

        AppendLog("MCP", $"Starting node src/server.mjs in {RepoPath} (port {McpPort})...", "MCP");
        var started = _mcp.Start(nodeExe, new[] { "src/server.mjs" }, RepoPath, (kind, line) =>
            AppendLog(kind == "err" ? "MCP!" : "MCP", line, "MCP"));
        if (!started)
        {
            ShowToast("Failed to start Node.js. Check Setup Wizard.");
            AppendLog("MCP", "Failed to start node process.", "MCP");
            return;
        }

        IsMcpRunning = true;
        McpStatusText = "Starting...";
        McpStatusBrush = OrangeBrush;

        await Task.Delay(1800);
        await RefreshHealthAsync();
        RefreshAuthSecret();
        UpdateTunnelWarning();
        // The process may have crashed during the 1800ms wait: only claim
        // success when it is actually still running afterwards.
        if (IsMcpRunning)
        {
            ShowToast("MCP server started.");
        }
    }

    [RelayCommand]
    private async Task StopMcpAsync()
    {
        if (IsBusy || !IsMcpRunning)
        {
            return;
        }

        // Lock IsBusy for the whole operation (like StopAllAsync): a fast
        // double-click or a tray-menu click must not run two stops at once.
        IsBusy = true;
        try
        {
            await StopMcpCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopMcpCoreAsync()
    {
        var stopped = await Task.Run(() => _mcp.Stop());
        if (!stopped)
        {
            AppendLog("MCP", "WARNING: node did not exit after Stop - check Task Manager.", "MCP");
        }

        IsMcpRunning = false;
        McpStatusText = "Stopped";
        McpStatusBrush = RedBrush;
        HealthText = "Health: unreachable - MCP is stopped.";
        UpdateTunnelWarning();
        AppendLog("MCP", "MCP server stopped.", "MCP");
        ShowToast("MCP server stopped.");
    }

    [RelayCommand]
    private async Task RestartMcpAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            AppendLog("MCP", "Restarting MCP server...", "MCP");
            McpStatusText = "Restarting...";
            McpStatusBrush = OrangeBrush;
            if (IsMcpRunning)
            {
                await StopMcpCoreAsync();
                await Task.Delay(450);
            }

            await StartMcpCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Kontrol Cloudflare Tunnel ---

    [RelayCommand]
    private async Task StartTunnelAsync()
    {
        if (IsBusy || IsTunnelRunning)
        {
            return;
        }

        // Lock IsBusy for the whole operation (like StartAllAsync): a fast
        // double-click or a tray-menu click during the stray-process sweep
        // must not start two cloudflared processes.
        IsBusy = true;
        try
        {
            await StartTunnelCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StartTunnelCoreAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!IsMcpRunning)
        {
            ShowToast("Start MCP server first (otherwise tunnel returns 503).");
            AppendLog("Tunnel", "Start refused: MCP server is not running.", "Tunnel");
            return;
        }

        if (UseNamedTunnel)
        {
            var (valid, detail) = CloudflareService.ValidateConfig();
            if (!valid)
            {
                ShowToast("Named Tunnel config invalid. Run Setup Step 4 first.");
                AppendLog("Tunnel", "Start refused: " + detail, "Tunnel");
                return;
            }
        }

        var cloudflaredExe = PortablePaths.ResolveCloudflaredExe();
        var (strayKilled, _) = await Task.Run(() => ManagedProcess.KillProcessesByExePath(cloudflaredExe));
        if (strayKilled > 0)
        {
            AppendLog("Tunnel", $"Cleaned up {strayKilled} stray cloudflared process(es) before starting.", "Tunnel");
        }

        // Shutdown bisa terjadi saat sweep berjalan: cek ulang sebelum spawn,
        // jangan biarkan proses baru lahir setelah Shutdown().
        if (_disposed)
        {
            return;
        }

        // ArgumentList (not a hand-built Arguments string): the tunnel target
        // is user input and must not be able to escape a closing quote.
        var tunnelArgs = new List<string>();
        if (UseNamedTunnel)
        {
            var tunnelTarget = CloudflareService.ReadConfigTunnel(CloudflareService.ConfigPath);
            if (string.IsNullOrWhiteSpace(tunnelTarget))
            {
                tunnelTarget = TunnelName.Trim();
            }

            // WAJIB: --config dulu agar cloudflared memakai data\cloudflared\config.yml
            // (ingress hostname -> http://127.0.0.1:{McpPort}). Tanpa ini cloudflared
            // mencari config di %USERPROFILE%\.cloudflared, tidak menemukan ingress,
            // dan mengembalikan 503 "No ingress rules were defined" untuk semua request.
            // Jangan hapus baris ini: ConfigArgsList() mengembalikan daftar kosong bila
            // config.yml belum ada, dan StartTunnelCoreAsync sudah menolak start bila
            // ValidateConfig() gagal, jadi config selalu ada di titik ini.
            tunnelArgs.AddRange(CloudflareService.ConfigArgsList());
            tunnelArgs.AddRange(CloudflareService.OriginCertArgsList());
            tunnelArgs.Add("tunnel");
            tunnelArgs.Add("run");
            // WAJIB: --credentials-file harus SETELAH "tunnel run", bukan
            // di level global sebelum subcommand. cloudflared memakai
            // urfave/cli + altsrc: flag credentials-file terdaftar di
            // subcommand run, dan altsrc mengisi flag run dari config.yml
            // (nilai relatif "<uuid>.json") bila flag itu tidak di-set
            // pada konteks run — flag global sebelum "tunnel" tidak
            // terlihat oleh IsSet di level run, jadi nilai relatif dari
            // config.yml menimpa full path global dan cloudflared gagal
            // menemukan kredensial pada config baru. Jangan pindahkan
            // baris ini ke atas "tunnel" lagi. (--config dan --origincert
            // di atas TETAP global sebelum "tunnel": itu sudah benar.)
            // credentials-file di config.yml ditulis relatif terhadap
            // data\cloudflared (portabilitas), jadi kirim full path
            // hasil ResolveCredentialsFullPath() agar start Named Tunnel
            // tidak bergantung pada CWD dan tidak gagal saat config baru
            // dibuat lewat Setup (yang menulis path relatif).
            var credsFullPath = CloudflareService.ResolveCredentialsFullPath();
            if (string.IsNullOrWhiteSpace(credsFullPath))
            {
                ShowToast("Named Tunnel credentials could not be resolved. Run Setup Step 4 first.");
                AppendLog("Tunnel", "Start refused: credentials-file could not be resolved to a full path.", "Tunnel");
                return;
            }

            tunnelArgs.Add("--credentials-file");
            tunnelArgs.Add(credsFullPath);
            tunnelArgs.Add(tunnelTarget);
            TunnelUrl = string.IsNullOrWhiteSpace(PublicUrl)
                ? string.Empty
                : $"{PublicUrl.TrimEnd('/')}/mcp";
            AppendLog("Tunnel", $"Starting Named Tunnel '{tunnelTarget}' ({PublicUrl})...", "Tunnel");
        }
        else
        {
            tunnelArgs.Add("tunnel");
            tunnelArgs.Add("--url");
            tunnelArgs.Add($"http://127.0.0.1:{McpPort}");
            AppendLog("Tunnel", $"Starting Quick Tunnel to http://127.0.0.1:{McpPort}...", "Tunnel");
        }

        // Named Tunnel: jalankan dari data\cloudflared agar path relatif
        // di config.yml (credentials-file) konsisten dengan override CLI
        // --credentials-file; Quick Tunnel tetap dari data\.
        var started = _tunnel.Start(cloudflaredExe, tunnelArgs, UseNamedTunnel ? PortablePaths.CloudflaredDir : PortablePaths.DataRoot, (kind, line) =>
        {
            AppendLog(kind == "err" ? "Tunnel!" : "Tunnel", line, "Tunnel");
            if (!UseNamedTunnel)
            {
                var quickUrl = ProcessRunner.ParseQuickTunnelUrl(line);
                if (quickUrl is not null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        TunnelUrl = $"{quickUrl}/mcp";
                        TunnelStatusText = "Running (Quick)";
                        RefreshTunnelUrl();
                    });
                }
            }
        });

        if (!started)
        {
            ShowToast("Failed to start cloudflared. Check Setup Wizard.");
            AppendLog("Tunnel", "Failed to start cloudflared process.", "Tunnel");
            return;
        }

        IsTunnelRunning = true;
        TunnelStatusText = UseNamedTunnel ? "Running (Named)" : "Starting Quick Tunnel...";
        TunnelStatusBrush = GreenBrush;
        UpdateTunnelWarning();
        RefreshTunnelUrl();
        ShowToast("Cloudflare Tunnel started.");
    }

    [RelayCommand]
    private async Task StopTunnelAsync()
    {
        if (IsBusy || !IsTunnelRunning)
        {
            return;
        }

        // Lock IsBusy for the whole operation (like StopAllAsync): a fast
        // double-click or a tray-menu click must not run two stops at once.
        IsBusy = true;
        try
        {
            await StopTunnelCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopTunnelCoreAsync()
    {
        var stopped = await Task.Run(() => _tunnel.Stop());
        if (!stopped)
        {
            // KillProcessesByExePath returns (0, 0) for a bare, unrooted name:
            // resolve the full path first, and only claim "stopped" when the
            // exe was actually found on disk and no process remains.
            var cloudflaredExe = ProcessRunner.ResolveExecutableFullPath(PortablePaths.ResolveCloudflaredExe());
            if (cloudflaredExe is null)
            {
                AppendLog("Tunnel", "WARNING: cloudflared not found on disk - cannot verify it stopped.", "Tunnel");
            }
            else
            {
                var (killed, remaining) = await Task.Run(() => ManagedProcess.KillProcessesByExePath(cloudflaredExe));
                stopped = remaining == 0;
                AppendLog("Tunnel", stopped
                    ? $"Cleaned up {killed} remaining cloudflared process(es)."
                    : $"WARNING: {remaining} cloudflared process(es) still running.", "Tunnel");
            }
        }

        if (!stopped)
        {
            TunnelStatusText = "Stop failed";
            TunnelStatusBrush = OrangeBrush;
            ShowToast("Could not stop cloudflared - still running.");
            return;
        }

        IsTunnelRunning = false;
        TunnelStatusText = "Stopped";
        TunnelStatusBrush = RedBrush;
        RefreshTunnelUrl();
        AppendLog("Tunnel", "Cloudflare Tunnel stopped.", "Tunnel");
        ShowToast("Cloudflare Tunnel stopped.");
    }

    // --- Kontrol frp Tunnel (mirip Cloudflare Tunnel, tanpa cloudflared) ---

    [RelayCommand]
    private async Task StartFrpAsync()
    {
        if (IsBusy || IsFrpRunning)
        {
            return;
        }

        // Lock IsBusy for the whole operation (like StartAllAsync): a fast
        // double-click or a tray-menu click during the stray-process sweep
        // must not start two frpc processes.
        IsBusy = true;
        try
        {
            await StartFrpCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StartFrpCoreAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!IsMcpRunning)
        {
            ShowToast("Start MCP server first (otherwise tunnel returns 503).");
            AppendLog("Tunnel", "frp start refused: MCP server is not running.", "Tunnel");
            return;
        }

        if (!int.TryParse(FrpServerPortText.Trim(), out var frpPort) || frpPort is < 1 or > 65535)
        {
            ShowToast("frp server port must be between 1 and 65535.");
            return;
        }

        // FrpPublicUrl kosong -> turunkan dari subdomain; URL yang sudah diisi
        // user dengan benar tidak diubah.
        FrpPublicUrl = FrpService.ResolvePublicUrl(FrpPublicUrl, FrpSubdomain);

        var (valid, detail) = FrpService.ValidateConfig(FrpServerAddr, frpPort, FrpToken, FrpSubdomain, FrpPublicUrl);
        if (!valid)
        {
            ShowToast(detail);
            AppendLog("Tunnel", "frp start refused: " + detail, "Tunnel");
            return;
        }

        // Kill stray frpc FIRST, then write frpc.toml: writing the config
        // before the kill used to leave a fresh config that a stray process
        // could pick up, and a BuildFrpcConfig failure left no config at all
        // with no visible error.
        var frpcExe = PortablePaths.ResolveFrpcExe();
        var (strayKilled, _) = await Task.Run(() => ManagedProcess.KillProcessesByExePath(frpcExe));
        if (strayKilled > 0)
        {
            AppendLog("Tunnel", $"Cleaned up {strayKilled} stray frpc process(es) before starting.", "Tunnel");
        }

        // Shutdown bisa terjadi saat sweep berjalan: cek ulang sebelum spawn,
        // jangan biarkan proses baru lahir setelah Shutdown().
        if (_disposed)
        {
            return;
        }

        try
        {
            FrpService.BuildFrpcConfig(FrpServerAddr, frpPort, FrpToken, FrpSubdomain, McpPort);
        }
        catch (Exception ex)
        {
            ShowToast("Could not write frpc.toml: " + ex.Message);
            AppendLog("Tunnel", "frp start refused: could not write frpc.toml - " + ex.Message, "Tunnel");
            return;
        }

        FrpUrl = $"{FrpPublicUrl.TrimEnd('/')}/mcp";
        AppendLog("Tunnel", $"Starting frp Tunnel to {FrpServerAddr}:{frpPort} ({FrpPublicUrl})...", "Tunnel");

        var started = _frp.Start(frpcExe, new[] { "-c", FrpService.ConfigPath }, PortablePaths.DataRoot,
            (kind, line) => AppendLog(kind == "err" ? "Tunnel!" : "Tunnel", line, "Tunnel"));
        if (!started)
        {
            ShowToast("Failed to start frpc. Check Setup Wizard.");
            AppendLog("Tunnel", "Failed to start frpc process.", "Tunnel");
            return;
        }

        IsFrpRunning = true;
        FrpStatusText = "Running (frp)";
        FrpStatusBrush = GreenBrush;
        UpdateTunnelWarning();
        RefreshTunnelUrl();
        ShowToast("frp Tunnel started.");
    }

    [RelayCommand]
    private async Task StopFrpAsync()
    {
        if (IsBusy || !IsFrpRunning)
        {
            return;
        }

        // Lock IsBusy for the whole operation (like StopAllAsync): a fast
        // double-click or a tray-menu click must not run two stops at once.
        IsBusy = true;
        try
        {
            await StopFrpCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopFrpCoreAsync()
    {
        var stopped = await Task.Run(() => _frp.Stop());
        if (!stopped)
        {
            // Same rule as StopTunnelCoreAsync: resolve the full path first
            // (a bare "frpc" from PATH returns (0, 0) and must not be read
            // as "stopped").
            var frpcExe = ProcessRunner.ResolveExecutableFullPath(PortablePaths.ResolveFrpcExe());
            if (frpcExe is null)
            {
                AppendLog("Tunnel", "WARNING: frpc not found on disk - cannot verify it stopped.", "Tunnel");
            }
            else
            {
                var (killed, remaining) = await Task.Run(() => ManagedProcess.KillProcessesByExePath(frpcExe));
                stopped = remaining == 0;
                AppendLog("Tunnel", stopped
                    ? $"Cleaned up {killed} remaining frpc process(es)."
                    : $"WARNING: {remaining} frpc process(es) still running.", "Tunnel");
            }
        }

        if (!stopped)
        {
            FrpStatusText = "Stop failed";
            FrpStatusBrush = OrangeBrush;
            ShowToast("Could not stop frpc - still running.");
            return;
        }

        IsFrpRunning = false;
        FrpStatusText = "Stopped";
        FrpStatusBrush = RedBrush;
        RefreshTunnelUrl();
        AppendLog("Tunnel", "frp Tunnel stopped.", "Tunnel");
        ShowToast("frp Tunnel stopped.");
    }

    [RelayCommand]
    private async Task RestartFrpAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            AppendLog("Tunnel", "Restarting frp Tunnel...", "Tunnel");
            FrpStatusText = "Restarting...";
            FrpStatusBrush = OrangeBrush;
            if (IsFrpRunning)
            {
                await StopFrpCoreAsync();
                await Task.Delay(450);
            }

            await StartFrpCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyFrpUrlAsync()
    {
        var topLevel = GetMainTopLevel();
        if (topLevel?.Clipboard is null)
        {
            ShowToast("Clipboard is unavailable.");
            return;
        }

        await topLevel.Clipboard.SetTextAsync(FrpUrl);
        ShowToast("frp MCP URL copied.");
    }

    // --- URL, Warning & Health ---

    public void RefreshTunnelUrl()
    {
        if (IsTunnelRunning && !UseNamedTunnel)
        {
            // Quick Tunnel URL is captured from cloudflared output; keep it.
        }
        else
        {
            TunnelUrl = UseNamedTunnel
                ? string.IsNullOrWhiteSpace(PublicUrl)
                    ? "Configure your domain in Setup or Settings > Tunnel."
                    : $"{PublicUrl.TrimEnd('/')}/mcp"
                : "Quick Tunnel - start tunnel to generate a trycloudflare.com URL.";
        }

        FrpUrl = string.IsNullOrWhiteSpace(FrpPublicUrl)
            ? "Configure frp in Settings > Tunnel."
            : $"{FrpPublicUrl.TrimEnd('/')}/mcp";

        var activeRunning = _activeTunnel == "Frp" ? IsFrpRunning : IsTunnelRunning;
        var standbyRunning = _activeTunnel == "Frp" ? IsTunnelRunning : IsFrpRunning;
        ActiveTunnelText = TunnelMode switch
        {
            "Frp" => "Active tunnel: frp" + (IsFrpRunning ? "" : " (not running)"),
            "Both" => "Active tunnels: Cloudflare" + (IsTunnelRunning ? "" : " (not running)")
                + " + frp" + (IsFrpRunning ? "" : " (not running)"),
            "Fallback" => "Active tunnel: " + _activeTunnel + (IsTunnelRunning && IsFrpRunning
                ? " (fallback, hot standby ready)"
                : !IsTunnelRunning && !IsFrpRunning
                    ? " (not running)"
                    : !activeRunning
                        ? " (active tunnel not running - standby ready)"
                        : " (standby not running)"),
            _ => "Active tunnel: Cloudflare" + (IsTunnelRunning ? "" : " (not running)"),
        };

        // Combined tunnel status for the Control Center and the status bar
        // (mode-aware, not Cloudflare-only).
        // Fallback: OverallTunnelStatusText harus berbeda dari ActiveTunnelText
        // (Control Center menampilkan keduanya berurutan) — format ringkas
        // "Fallback: <aktif> ..." dengan status standby-nya sendiri.
        OverallTunnelStatusText = TunnelMode switch
        {
            "Frp" => "frp: " + FrpStatusText,
            "Both" => $"Cloudflare: {TunnelStatusText} · frp: {FrpStatusText}",
            "Fallback" => "Fallback: " + _activeTunnel + (IsTunnelRunning && IsFrpRunning
                ? " active, standby ready"
                : !IsTunnelRunning && !IsFrpRunning
                    ? " (not running)"
                    : !activeRunning
                        ? " (active not running - standby ready)"
                        : " (standby not running)"),
            _ => "Cloudflare: " + TunnelStatusText,
        };
        OverallTunnelStatusBrush = TunnelMode switch
        {
            "Frp" => FrpStatusBrush,
            "Both" => IsTunnelRunning || IsFrpRunning ? GreenBrush : RedBrush,
            // Kedua tunnel berhenti = merah (konsisten dengan mode lain);
            // aktif mati tapi standby hidup = oranye (peringatan).
            "Fallback" => !IsTunnelRunning && !IsFrpRunning ? RedBrush : activeRunning ? GreenBrush : OrangeBrush,
            _ => TunnelStatusBrush,
        };
        OnPropertyChanged(nameof(ActiveTunnelUrl));
        UpdateTunnelWarning();
    }

    partial void OnUseNamedTunnelChanged(bool value) => RefreshTunnelUrl();

    private void UpdateTunnelWarning()
    {
        TunnelWarningText = (IsTunnelRunning || IsFrpRunning) && !IsMcpRunning
            ? "Tunnel is active while MCP is stopped - external requests will receive HTTP 503. Start MCP first."
            : string.Empty;
        OnPropertyChanged(nameof(HasTunnelWarning));
    }

    [RelayCommand]
    private async Task RefreshStatusAsync()
    {
        await RefreshCloudflareLoginAsync();
        RefreshAuthSecret();
        await CheckPrereqsAsync();
        await RefreshHealthAsync();
        ShowToast("Status refreshed.");
    }

    private async Task RefreshHealthAsync()
    {
        // Guard re-entrancy: the 5s timer tick plus manual refreshes can overlap
        // when two public health checks (3s timeout each) take longer than the
        // interval; overlapping runs would corrupt the fallback streak counters.
        if (_refreshingHealth)
        {
            return;
        }

        _refreshingHealth = true;
        try
        {
            var health = await ProcessRunner.CheckHealthAsync(McpPort);
            if (health is null)
            {
                if (IsMcpRunning)
                {
                    McpStatusText = "Starting...";
                    McpStatusBrush = OrangeBrush;
                    HealthText = "Health: waiting for /health response...";
                }
                else
                {
                    McpStatusText = "Stopped";
                    McpStatusBrush = RedBrush;
                    HealthText = "Health: unreachable - MCP is stopped.";
                }

                UpdateTunnelWarning();
                return;
            }

            IsMcpRunning = true;
            McpStatusText = $"Healthy ({health.ToolCount} tools)";
            McpStatusBrush = GreenBrush;
            HealthText = $"Health: {health.Status} - {health.ToolCount} tools active on port {McpPort}";
            AllowedRootsText = health.AllowedRoots.Length == 0
                ? "Allowed roots: (none)"
                : $"Allowed roots: {string.Join(", ", health.AllowedRoots)}";
            UpdateTunnelWarning();
            await CheckFallbackAsync();
        }
        finally
        {
            _refreshingHealth = false;
        }
    }

    /// <summary>Resets all four fallback streak counters at once. Called on
    /// mode/primary change and on Start/Stop All so old failures never leak
    /// into a new session (a warm-up failure must not trigger failover).</summary>
    private void ResetFallbackStreaks()
    {
        _cloudflareFailStreak = 0;
        _frpFailStreak = 0;
        _cloudflareOkStreak = 0;
        _frpOkStreak = 0;
        _cloudflareWarmupTicks = 0;
        // A new generation invalidates any probe results still in flight
        // (CheckFallbackAsync discards them after the await).
        _fallbackGeneration++;
    }

    /// <summary>
    /// Fallback switcher (hanya mode Fallback, kedua tunnel sudah jalan sebagai hot
    /// standby). Cek /health publik kedua URL tiap 5 detik; primary gagal 3x
    /// berturut-turut -&gt; pindah URL aktif ke cadangan secara instan (tanpa start
    /// proses baru). Primary pulih 3x berturut-turut -&gt; balik lagi ke primary.
    /// </summary>
    private async Task CheckFallbackAsync()
    {
        if (TunnelMode != "Fallback")
        {
            return;
        }

        // Failover must still work when one tunnel process died: a dead tunnel
        // counts as failed (no HTTP check for it); only return if BOTH are dead.
        if (!IsTunnelRunning && !IsFrpRunning)
        {
            return;
        }

        var cloudflareBase = UseNamedTunnel
            ? PublicUrl
            : TunnelUrl.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase) ? TunnelUrl[..^4] : TunnelUrl;
        // Only probe a real https URL: during Quick Tunnel boot TunnelUrl is
        // still the "Quick Tunnel - start tunnel..." placeholder, which must
        // not count as a health failure.
        var cloudflareProbe = IsTunnelRunning
            && cloudflareBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var frpProbe = IsFrpRunning && !string.IsNullOrWhiteSpace(FrpPublicUrl);

        // Probe both tunnels in parallel: two sequential 3s timeouts (6s total)
        // would exceed the 5s health timer interval and delay failover.
        var cfTask = cloudflareProbe
            ? ProcessRunner.CheckPublicHealthAsync(cloudflareBase)
            : Task.FromResult(false);
        var frpTask = frpProbe
            ? ProcessRunner.CheckPublicHealthAsync(FrpPublicUrl)
            : Task.FromResult(false);
        // Capture the generation before the await: a ResetFallbackStreaks()
        // during the probes (mode/primary change, Start/Stop All) makes these
        // results stale — they must not pollute the freshly reset counters.
        var generation = _fallbackGeneration;
        var results = await Task.WhenAll(cfTask, frpTask);
        var cloudflareOk = results[0];
        var frpOk = results[1];

        // Re-validate after the await: the user may have stopped a tunnel or
        // left Fallback mode while the probes were in flight.
        if (generation != _fallbackGeneration ||
            TunnelMode != "Fallback" || (!IsTunnelRunning && !IsFrpRunning))
        {
            return;
        }

        // Quick Tunnel still waiting for its URL is NOT a failure — but only
        // for a bounded warm-up (max 6 ticks, ~30 detik): a Quick Tunnel
        // that never produces a URL must start counting as failed instead
        // of waiting forever. A dead tunnel process is NOT waiting
        // (IsTunnelRunning is false), so its fail streak rises normally
        // and the "Both tunnels are unreachable" warning can fire.
        var cloudflareWaitingForUrl = IsTunnelRunning && !UseNamedTunnel
            && !cloudflareBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (cloudflareWaitingForUrl)
        {
            _cloudflareWarmupTicks++;
            if (_cloudflareWarmupTicks > 6)
            {
                cloudflareWaitingForUrl = false;
            }
        }
        else
        {
            _cloudflareWarmupTicks = 0;
        }

        if (!cloudflareWaitingForUrl)
        {
            _cloudflareFailStreak = cloudflareOk ? 0 : _cloudflareFailStreak + 1;
            _cloudflareOkStreak = cloudflareOk ? _cloudflareOkStreak + 1 : 0;
        }

        _frpFailStreak = frpOk ? 0 : _frpFailStreak + 1;
        _frpOkStreak = frpOk ? _frpOkStreak + 1 : 0;

        var primaryIsCloudflare = string.Equals(FallbackPrimary, "Frp", StringComparison.OrdinalIgnoreCase) == false;
        var primaryFailStreak = primaryIsCloudflare ? _cloudflareFailStreak : _frpFailStreak;
        var primaryOkStreak = primaryIsCloudflare ? _cloudflareOkStreak : _frpOkStreak;
        var backupName = primaryIsCloudflare ? "Frp" : "Cloudflare";
        var primaryName = primaryIsCloudflare ? "Cloudflare" : "Frp";
        var backupOk = primaryIsCloudflare ? frpOk : cloudflareOk;
        var primaryRunning = primaryIsCloudflare ? IsTunnelRunning : IsFrpRunning;
        var backupRunning = primaryIsCloudflare ? IsFrpRunning : IsTunnelRunning;
        var primaryOk = primaryIsCloudflare ? cloudflareOk : frpOk;

        if (_activeTunnel == backupName && !backupRunning && primaryOk)
        {
            // Symmetric to the instant failover above: the backup process is
            // already dead and the primary is healthy - switch back at once
            // instead of waiting 3 recovery ticks (~15s).
            _activeTunnel = primaryName;
            ResetFallbackStreaks();
            RefreshTunnelUrl();
            AppendLog("Tunnel", $"Fallback: {backupName} process exited - switched active tunnel back to {primaryName} immediately (hot standby, no restart).", "Tunnel");
            ShowToast($"{backupName} tunnel exited - switched back to {primaryName}.");
        }
        else if (_activeTunnel == primaryName && !primaryRunning && backupOk)
        {
            // Primary process is already dead and the backup is healthy: switch
            // immediately instead of waiting 3 ticks (~15s).
            _activeTunnel = backupName;
            ResetFallbackStreaks();
            RefreshTunnelUrl();
            AppendLog("Tunnel", $"Fallback: {primaryName} process exited - switched active tunnel to {backupName} immediately (hot standby, no restart).", "Tunnel");
            ShowToast($"{primaryName} tunnel exited - switched to {backupName}.");
        }
        else if (_activeTunnel == primaryName && primaryFailStreak >= 3 && backupOk)
        {
            _activeTunnel = backupName;
            ResetFallbackStreaks();
            RefreshTunnelUrl();
            AppendLog("Tunnel", $"Fallback: {primaryName} failed 3x in a row - switched active tunnel to {backupName} (hot standby, no restart).", "Tunnel");
            ShowToast($"{primaryName} tunnel failed - switched to {backupName}.");
        }
        else if (_activeTunnel == primaryName && primaryFailStreak == 3)
        {
            // Primary is down but the backup is not healthy either: stay on the
            // primary and warn instead of switching to an unreachable tunnel.
            // Logged only once, at the moment the streak hits 3.
            AppendLog("Tunnel", $"Fallback: {primaryName} failed 3x in a row, but {backupName} is also unreachable - staying on {primaryName}.", "Tunnel");
            ShowToast($"Both tunnels are unreachable - staying on {primaryName}.");
        }
        else if (_activeTunnel == backupName && primaryOkStreak >= 3)
        {
            _activeTunnel = primaryName;
            ResetFallbackStreaks();
            RefreshTunnelUrl();
            AppendLog("Tunnel", $"Fallback: {primaryName} recovered - switched active tunnel back to {primaryName}.", "Tunnel");
            ShowToast($"{primaryName} tunnel recovered - switched back.");
        }
    }

    // --- Cloudflare Login & AUTH Secret ---

    [RelayCommand]
    public async Task RefreshCloudflareLoginAsync()
    {
        CloudflareLoginText = "Verifying certificate...";
        var (ok, detail) = await CloudflareService.CheckLoginAsync(m => AppendLog("Cloudflare", m, "Tunnel"));
        IsCloudflareLoggedIn = ok;
        CloudflareLoginText = detail;
    }

    [RelayCommand]
    private async Task LoginCloudflareAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        EnsureLogDrawerOpen();
        try
        {
            var (ok, detail) = await CloudflareService.LoginAsync(m => AppendLog("Cloudflare", m, "Tunnel"));
            await RefreshCloudflareLoginAsync();
            await CheckPrereqsAsync();
            AppendLog("Cloudflare", detail, "Tunnel");
            ShowToast(ok ? "Cloudflare login verified." : "Cloudflare login did not finish.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshAuthSecret()
    {
        _mcpAuthSecret = CloudflareService.TryReadMcpAuthSecret(RepoPath);
        if (_mcpAuthSecret is null)
        {
            AuthSecretAvailable = false;
            AuthSecretMasked = "Not available - start MCP first to generate .state\\auth_secret.";
            return;
        }

        AuthSecretAvailable = true;
        AuthSecretMasked = CloudflareService.MaskAuthSecret(_mcpAuthSecret);
    }

    [RelayCommand]
    private async Task CopyAuthSecretAsync()
    {
        if (_mcpAuthSecret is null)
        {
            RefreshAuthSecret();
        }

        if (_mcpAuthSecret is null)
        {
            ShowToast("AUTH not available - start MCP first.");
            return;
        }

        var topLevel = GetMainTopLevel();
        if (topLevel?.Clipboard is null)
        {
            ShowToast("Clipboard is unavailable.");
            return;
        }

        await topLevel.Clipboard.SetTextAsync(_mcpAuthSecret);
        AppendLog("App", "MCP AUTH secret copied to clipboard (value hidden).", "App");
        ShowToast("MCP AUTH copied.");
    }

    // --- Delete Cloudflare Settings (In-App Modal Confirm) ---

    [RelayCommand]
    private async Task DeleteCloudflaredSettingsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var confirmed = await ShowConfirmAsync(
            "Delete Cloudflare Settings?",
            "This stops the tunnel and removes data\\cloudflared\\config.yml, credentials (*.json), and cert.pem.\n\n" +
            "If an API Token is configured, Account ID and Zone ID are auto-detected to also delete the tunnel in Cloudflare Zero Trust and its matching DNS record remotely.",
            "Delete Settings");

        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        EnsureLogDrawerOpen();
        try
        {
            if (IsTunnelRunning)
            {
                AppendLog("Cloudflare", "Stopping tunnel before deleting Cloudflare settings...", "Tunnel");
                await StopTunnelCoreAsync();
                if (IsTunnelRunning)
                {
                    ShowToast("Delete cancelled: tunnel could not be stopped.");
                    return;
                }
            }

            var hasInfo = CloudflareService.TryGetPortableTunnelInfo(out var tunnelId, out var domain, out var credsAccountId);
            var hasToken = !string.IsNullOrWhiteSpace(CloudflareApiToken);

            if (hasToken)
            {
                var token = CloudflareApiToken.Trim();
                string? zoneId = null;
                string? zoneAccountId = null;

                if (!string.IsNullOrWhiteSpace(domain))
                {
                    var (zoneOk, resolvedZoneId, resolvedZoneAccountId, zoneDetail) =
                        await CloudflareApiClient.ResolveZoneForDomainAsync(token, domain);
                    AppendLog("Cloudflare", zoneDetail, "Tunnel");
                    if (zoneOk)
                    {
                        zoneId = resolvedZoneId;
                        zoneAccountId = resolvedZoneAccountId;
                    }
                }

                var accountId = credsAccountId ?? zoneAccountId;
                if (string.IsNullOrWhiteSpace(accountId) && hasInfo && tunnelId is not null)
                {
                    var (accOk, resolvedAccountId, accDetail) = await CloudflareApiClient.ResolveAccountIdAsync(token);
                    AppendLog("Cloudflare", accDetail, "Tunnel");
                    if (accOk)
                    {
                        accountId = resolvedAccountId;
                    }
                }

                if (hasInfo && tunnelId is not null)
                {
                    if (!string.IsNullOrWhiteSpace(accountId))
                    {
                        var (ok, detail) = await CloudflareApiClient.DeleteTunnelAsync(token, accountId, tunnelId);
                        AppendLog("Cloudflare", detail, "Tunnel");
                        if (!ok)
                        {
                            ShowToast("Remote tunnel delete failed - continuing local cleanup.");
                        }
                    }
                    else
                    {
                        AppendLog("Cloudflare", "Could not detect Cloudflare Account ID for remote tunnel deletion - continuing local cleanup.", "Tunnel");
                    }
                }

                if (!string.IsNullOrWhiteSpace(domain))
                {
                    if (!string.IsNullOrWhiteSpace(zoneId))
                    {
                        var (ok, detail, _) = await CloudflareApiClient.DeleteDnsRecordsAsync(token, zoneId, domain);
                        AppendLog("Cloudflare", detail, "Tunnel");
                        if (!ok)
                        {
                            ShowToast("Remote DNS delete failed - continuing local cleanup.");
                        }
                    }
                    else
                    {
                        AppendLog("Cloudflare", "Could not detect Cloudflare Zone ID for remote DNS deletion - continuing local cleanup.", "Tunnel");
                    }
                }
            }
            else
            {
                AppendLog("Cloudflare", "No Cloudflare API token configured - deleting local files only. Remove old tunnel & DNS record in Cloudflare Dashboard to prevent Error 1033.", "Tunnel");
            }

            var (deleted, files) = CloudflareService.DeleteLocalCloudflaredSettings();
            AppendLog("Cloudflare", deleted > 0
                ? $"Deleted {deleted} file(s) from data\\cloudflared: {string.Join(", ", files)}."
                : "No local files found in data\\cloudflared.", "Tunnel");

            await RefreshCloudflareLoginAsync();
            await CheckPrereqsAsync();
            RefreshTunnelUrl();
            ShowToast(deleted > 0 ? "Cloudflare settings deleted." : "No Cloudflare files to delete.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Prerequisites ---

    [RelayCommand]
    public async Task CheckPrereqsAsync()
    {
        var items = new List<PrereqItem>();

        var nodeExe = PortablePaths.ResolveNodeExe();
        var nodeVer = await ProcessRunner.GetVersionAsync(nodeExe);
        items.Add(new PrereqItem("Node.js", nodeVer is not null ? $"{nodeVer} ({(PortablePaths.HasPortableNode ? "portable" : "PATH")})" : "Missing", nodeVer is not null));

        var cfExe = PortablePaths.ResolveCloudflaredExe();
        var cfVer = await ProcessRunner.GetVersionAsync(cfExe);
        items.Add(new PrereqItem("cloudflared", cfVer is not null ? $"{cfVer} ({(PortablePaths.HasPortableCloudflared ? "portable" : "PATH")})" : "Missing", cfVer is not null));

        var frpcExe = PortablePaths.ResolveFrpcExe();
        var frpcVer = await ProcessRunner.GetVersionAsync(frpcExe);
        items.Add(new PrereqItem("frpc", frpcVer is not null ? $"{frpcVer} ({(PortablePaths.HasPortableFrpc ? "portable" : "PATH")})" : "Missing (only needed for frp / Both / Fallback mode)", frpcVer is not null));

        var gitExe = PortablePaths.ResolveGitExe();
        var gitVer = await ProcessRunner.GetVersionAsync(gitExe);
        items.Add(new PrereqItem("Git", gitVer is not null ? $"{gitVer} ({(PortablePaths.HasPortableGit ? "portable" : "PATH")})" : "Missing", gitVer is not null));

        var serverExists = File.Exists(Path.Combine(RepoPath, "src", "server.mjs"));
        items.Add(new PrereqItem("MCP Server", serverExists ? RepoPath : $"Missing: {RepoPath}", serverExists));

        var envExists = File.Exists(Path.Combine(RepoPath, ".env"));
        items.Add(new PrereqItem("MCP .env", envExists ? "Configured" : "Missing .env", envExists));

        var (cfgOk, cfgDetail) = CloudflareService.ValidateConfig();
        items.Add(new PrereqItem("Named Tunnel Config", cfgOk ? "Verified (config.yml + credentials)" : cfgDetail, cfgOk));

        items.Add(new PrereqItem("Cloudflare Cert", CloudflareService.HasCert ? CloudflareService.CertLocation : "Not logged in", CloudflareService.HasCert));

        Prereqs = new ObservableCollection<PrereqItem>(items);
    }

    // --- Tools Tab (15 Default + 6 Optional) ---

    [RelayCommand]
    private void RefreshTools()
    {
        var present = ToolPatchService.GetPresentTools(RepoPath);
        DefaultToolItems = new ObservableCollection<ToolItem>(
            ToolPatchService.DefaultTools.Select(t => new ToolItem(
                t.Name,
                t.Description,
                isDefault: true,
                isAvailable: present.Contains(t.Name),
                status: present.Contains(t.Name) ? "Active in src/tools.mjs" : "Not patched yet")));

        OptionalToolItems = new ObservableCollection<ToolItem>(
            ToolPatchService.OptionalTools.Select(t => new ToolItem(
                t.Name,
                t.Description,
                isDefault: false,
                isAvailable: present.Contains(t.Name),
                status: present.Contains(t.Name) ? "Enabled in src/tools.mjs" : "Disabled")
            {
                IsSelected = _settings.OptionalTools.Contains(t.Name) || present.Contains(t.Name),
            }));
    }

    [RelayCommand]
    private async Task ApplyPatchAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        EnsureLogDrawerOpen();
        try
        {
            var (ok, detail) = await ToolPatchService.ApplyDefaultPatchAsync(RepoPath, m => AppendLog("Patch", m, "Setup"));
            AppendLog("Patch", detail, "Setup");
            RefreshTools();
            await RefreshHealthAsync();
            ShowToast(ok ? "15-tool patch verified." : detail);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveToolsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        EnsureLogDrawerOpen();
        try
        {
            var selected = OptionalToolItems.Where(t => t.IsSelected).Select(t => t.Name).ToList();
            _settings.OptionalTools = selected;
            SettingsService.Save(_settings);

            var (ok, detail) = await ToolPatchService.ApplyOptionalToolsPatchAsync(
                RepoPath,
                selected,
                m => AppendLog("Patch", m, "Setup"));
            AppendLog("Patch", detail, "Setup");
            RefreshTools();
            await RefreshHealthAsync();

            ShowToast(ok
                ? (IsMcpRunning ? "Optional tools applied. Restart MCP to load them." : "Optional tools saved & applied.")
                : "Optional patch failed: " + detail);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Settings & .env ---

    private string EnvPath => Path.Combine(RepoPath, ".env");

    private void LoadEnv()
    {
        var rootsRaw = EnvFile.Get(EnvPath, "ALLOWED_ROOTS", string.Empty);
        SyncEnvAllowedRootsFromString(rootsRaw);
        EnvPublicUrl = EnvFile.Get(EnvPath, "PUBLIC_BASE_URL", string.Empty);
        EnvPort = EnvFile.Get(EnvPath, "PORT", "8787");
    }

    public void SyncEnvAllowedRootsFromString(string raw)
    {
        var parsed = EnvFile.ParseAllowedRoots(raw);
        EnvAllowedRoots = string.Join(",", parsed);
        EnvAllowedRootItems.Clear();
        if (parsed.Count == 0)
        {
            EnvAllowedRootItems.Add(new AllowedRootEntry());
        }
        else
        {
            foreach (var p in parsed)
            {
                EnvAllowedRootItems.Add(new AllowedRootEntry(p));
            }
        }
    }

    [RelayCommand]
    private void ReloadEnv()
    {
        LoadEnv();
        Setup.SyncAllowedRootsFromString(EnvAllowedRoots);
        ShowToast(".env reloaded.");
    }

    [RelayCommand]
    private void AddEnvRoot()
    {
        EnvAllowedRootItems.Add(new AllowedRootEntry());
    }

    [RelayCommand]
    private async Task BrowseEnvRootAsync(AllowedRootEntry? entry)
    {
        var initial = entry is not null && !string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : null;
        var picked = await FolderPickerService.PickFolderAsync(initial, "Select Folder for ALLOWED_ROOTS");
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
            EnvAllowedRootItems.Add(new AllowedRootEntry(picked));
        }
    }

    [RelayCommand]
    private void RemoveEnvRoot(AllowedRootEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        if (EnvAllowedRootItems.Count <= 1)
        {
            entry.Path = string.Empty;
            return;
        }

        EnvAllowedRootItems.Remove(entry);
    }

    [RelayCommand]
    private void SaveEnv()
    {
        if (!Directory.Exists(RepoPath))
        {
            ShowToast("Repo folder not found. Check Settings > Tunnel.");
            return;
        }

        var joinedRoots = EnvFile.JoinAllowedRoots(EnvAllowedRootItems.Select(x => x.Path));
        SyncEnvAllowedRootsFromString(joinedRoots);
        Setup.SyncAllowedRootsFromString(joinedRoots);

        EnvFile.Set(EnvPath, "ALLOWED_ROOTS", joinedRoots);
        EnvFile.Set(EnvPath, "PUBLIC_BASE_URL", EnvPublicUrl.Trim());
        EnvFile.Set(EnvPath, "PORT", EnvPort.Trim());
        EnvFile.Set(EnvPath, "HOST", "127.0.0.1");

        if (int.TryParse(EnvPort.Trim(), out var port) && port is >= 1 and <= 65535)
        {
            McpPort = port;
            McpPortText = port.ToString();
        }

        if (!string.IsNullOrWhiteSpace(EnvPublicUrl))
        {
            PublicUrl = EnvPublicUrl.Trim();
        }

        RefreshTunnelUrl();
        AppendLog("App", $".env updated (PORT={EnvPort.Trim()}).", "App");
        ShowToast(IsMcpRunning ? ".env saved. Restart MCP to apply." : ".env saved.");
    }

    [RelayCommand]
    private void SaveSettings()
    {
        if (!int.TryParse(McpPortText.Trim(), out var parsedPort) || parsedPort is < 1 or > 65535)
        {
            ShowToast("MCP port must be between 1 and 65535.");
            return;
        }

        McpPort = parsedPort;
        McpPortText = parsedPort.ToString();

        if (!int.TryParse(FrpServerPortText.Trim(), out var parsedFrpPort) || parsedFrpPort is < 1 or > 65535)
        {
            ShowToast("frp server port must be between 1 and 65535.");
            return;
        }

        var disk = SettingsService.Load();
        _settings = new AppSettings
        {
            // Store an empty path when the repo is the portable default: the
            // settings file then stays portable when the app folder moves.
            RepoPath = string.Equals(PortablePaths.ResolveRepoPath(RepoPath), PortablePaths.DefaultRepoPath, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : RepoPath.Trim(),
            TunnelName = TunnelName.Trim(),
            UseNamedTunnel = UseNamedTunnel,
            PublicUrl = PublicUrl.Trim(),
            McpPort = McpPort,
            TunnelMode = NormalizeTunnelMode(TunnelMode),
            FrpServerAddr = FrpServerAddr.Trim(),
            FrpServerPort = parsedFrpPort,
            FrpToken = FrpToken.Trim(),
            FrpSubdomain = FrpSubdomain.Trim(),
            FrpPublicUrl = FrpPublicUrl.Trim(),
            FallbackPrimary = string.Equals(FallbackPrimary, "Frp", StringComparison.OrdinalIgnoreCase) ? "Frp" : "Cloudflare",
            OptionalTools = _settings.OptionalTools,
            CloudflareApiToken = CloudflareApiToken.Trim(),
            ShowTrayIcon = ShowTrayIcon,
            MinimizeToTray = MinimizeToTray,
            RunOnStartup = RunOnStartup,
            ShowLogDrawer = IsLogDrawerOpen,
            WindowWidth = disk.WindowWidth,
            WindowHeight = disk.WindowHeight,
            WindowX = disk.WindowX,
            WindowY = disk.WindowY,
            WindowMaximized = disk.WindowMaximized,
        };
        SettingsService.Save(_settings);

        // Sync normalized values back to the bound properties.
        TunnelMode = _settings.TunnelMode;
        FrpServerPortText = _settings.FrpServerPort.ToString();
        FallbackPrimary = _settings.FallbackPrimary;
        // NOTE (review fix): do NOT reset _activeTunnel here. If the app is
        // currently failed over to the backup, a plain Settings save (e.g. a
        // General option) must not force the active tunnel back to a primary
        // that is still down. FallbackPrimary changes are handled by
        // OnFallbackPrimaryChanged instead.
        OnPropertyChanged(nameof(FrpTokenMasked));

        if (OperatingSystem.IsWindows())
        {
            if (RunOnStartup && !StartupService.SetEnabled(true))
            {
                AppendLog("App", "WARNING: could not write HKCU Run startup registry entry.", "App");
                ShowToast("Settings saved, but Windows startup registry failed.");
                RefreshTunnelUrl();
                return;
            }

            if (!RunOnStartup)
            {
                StartupService.SetEnabled(false);
            }
        }

        RefreshTunnelUrl();
        AppendLog("App", "Settings saved to data\\settings.json.", "App");
        ShowToast("Settings saved.");
    }

    // --- Self-Update ---

    private async Task CheckAppUpdateSilentAsync()
    {
        if (IsCheckingUpdate || IsDownloadingUpdate)
        {
            return;
        }

        try
        {
            var result = await AppUpdateService.CheckForUpdateAsync();
            if (!result.Success || !result.UpdateAvailable)
            {
                return;
            }

            LatestVersionTag = result.LatestVersion;
            LatestDownloadUrl = result.DownloadUrl;
            _latestSha256Url = result.Sha256Url;
            LatestReleaseUrl = result.ReleaseUrl ?? AppUpdateService.LatestReleasePageUrl;
            UpdateStatusText = result.Message;
            IsUpdateBannerDismissed = false;
            IsUpdateAvailable = true;
            AppendLog("Update", result.Message, "App");
            ShowToast($"Update {result.LatestVersion} available - see About tab.");
        }
        catch
        {
            // Diam saat offline atau repo belum dipublikasikan.
        }
    }

    [RelayCommand]
    private void DismissUpdateBanner() => IsUpdateBannerDismissed = true;

    [RelayCommand]
    private async Task CheckAppUpdateAsync()
    {
        if (IsCheckingUpdate || IsDownloadingUpdate)
        {
            return;
        }

        IsCheckingUpdate = true;
        UpdateStatusText = "Checking GitHub Releases...";
        try
        {
            var result = await AppUpdateService.CheckForUpdateAsync();
            LatestVersionTag = result.LatestVersion;
            LatestDownloadUrl = result.DownloadUrl;
            _latestSha256Url = result.Sha256Url;
            LatestReleaseUrl = result.ReleaseUrl ?? AppUpdateService.LatestReleasePageUrl;
            UpdateStatusText = result.Message;
            if (result.UpdateAvailable)
            {
                IsUpdateBannerDismissed = false;
            }

            IsUpdateAvailable = result.UpdateAvailable;
            AppendLog("Update", result.Message, "App");
            ShowToast(!result.Success
                ? "Update check failed."
                : result.UpdateAvailable
                    ? $"Update {result.LatestVersion} available."
                    : "MCPilotUI is up to date.");
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task UpdateAndRestartAsync()
    {
        if (IsDownloadingUpdate || string.IsNullOrWhiteSpace(LatestDownloadUrl))
        {
            return;
        }

        // Do not run an update while another operation (Start/Stop All)
        // is in flight: StopAllCoreAsync has no IsBusy guard, so a
        // concurrent Start could respawn children during the swap.
        if (IsBusy)
        {
            ShowToast("Another operation is in progress - try the update again in a moment.");
            return;
        }

        IsDownloadingUpdate = true;
        // Lock IsBusy for the whole update (download + verify + stop +
        // schedule): Start/Stop buttons must stay disabled meanwhile.
        IsBusy = true;
        UpdateProgress = 0;
        UpdateStatusText = $"Downloading MCPilotUI {LatestVersionTag}...";
        try
        {
            var progress = new Progress<double>(pct =>
            {
                UpdateProgress = pct;
                UpdateStatusText = $"Downloading MCPilotUI {LatestVersionTag}... {pct:0}%";
            });

            // 1) Download + verifikasi SHA-256 dulu — belum ada .cmd yang
            // dijadwalkan di tahap ini.
            var (ok, msg, stagedExe) = await AppUpdateService.DownloadAndVerifyUpdateAsync(
                LatestDownloadUrl,
                LatestVersionTag,
                progress,
                sha256Url: _latestSha256Url);
            UpdateStatusText = msg;
            AppendLog("Update", msg, "App");
            if (!ok || string.IsNullOrWhiteSpace(stagedExe))
            {
                ShowToast(msg);
                return;
            }

            ShowToast("Restarting to apply update...");
            // 2) Hentikan semua proses anak dulu (StopAllCoreAsync tidak
            // punya guard IsBusy, jadi tetap jalan walau IsBusy terkunci).
            await StopAllCoreAsync();
            await Task.Delay(400);
            // 3) ...baru jadwalkan swap script dan keluar. Script menunggu
            // proses ini keluar, lalu menukar exe dan meluncurkan yang baru.
            var (scheduled, scheduleMsg) = AppUpdateService.ScheduleRestart(stagedExe);
            if (!scheduled)
            {
                UpdateStatusText = scheduleMsg;
                AppendLog("Update", scheduleMsg, "App");
                ShowToast(scheduleMsg);
                return;
            }

            App.ExitApp();
        }
        finally
        {
            IsDownloadingUpdate = false;
            IsBusy = false;
        }
    }

    // --- Clipboard, Folder Picker & Links ---

    [RelayCommand]
    private void OpenHealth()
    {
        if ((IsTunnelRunning || IsFrpRunning) && !IsMcpRunning)
        {
            ShowToast("Tunnel is running but MCP is stopped (/health would return 503).");
            return;
        }

        string url;
        var active = ActiveTunnelUrl;
        // Buka URL aktif hanya bila tunnel pemiliknya memang berjalan:
        // di mode Both, ActiveTunnelUrl sudah memilih yang berjalan, dan
        // bila tidak ada yang berjalan untuk URL itu, fallback ke localhost.
        var activeTunnelRunning = TunnelMode switch
        {
            "Frp" => IsFrpRunning,
            "Both" => (IsTunnelRunning && string.Equals(active, TunnelUrl, StringComparison.OrdinalIgnoreCase))
                || (IsFrpRunning && string.Equals(active, FrpUrl, StringComparison.OrdinalIgnoreCase)),
            "Fallback" => _activeTunnel == "Frp" ? IsFrpRunning : IsTunnelRunning,
            _ => IsTunnelRunning,
        };
        if ((IsTunnelRunning || IsFrpRunning) && activeTunnelRunning &&
            (active.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             active.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
            active.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            url = active[..^4] + "/health";
        }
        else if (IsTunnelRunning && UseNamedTunnel && !string.IsNullOrWhiteSpace(PublicUrl))
        {
            url = $"{PublicUrl.TrimEnd('/')}/health";
        }
        else
        {
            url = $"http://127.0.0.1:{McpPort}/health";
        }

        OpenUrl(url);
    }

    [RelayCommand]
    private async Task CopyUrlAsync()
    {
        var topLevel = GetMainTopLevel();
        if (topLevel?.Clipboard is null)
        {
            ShowToast("Clipboard is unavailable.");
            return;
        }

        await topLevel.Clipboard.SetTextAsync(TunnelUrl);
        ShowToast("MCP URL copied.");
    }

    [RelayCommand]
    private async Task CopyActiveUrlAsync()
    {
        var topLevel = GetMainTopLevel();
        if (topLevel?.Clipboard is null)
        {
            ShowToast("Clipboard is unavailable.");
            return;
        }

        await topLevel.Clipboard.SetTextAsync(ActiveTunnelUrl);
        ShowToast("Active MCP URL copied.");
    }

    [RelayCommand]
    private async Task PickRepoFolderAsync()
    {
        var picked = await FolderPickerService.PickFolderAsync(RepoPath, "Select MCP Repository Folder");
        if (picked is not null)
        {
            RepoPath = picked;
        }
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast("Could not open link: " + ex.Message);
        }
    }

    [RelayCommand]
    private void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast("Could not open folder: " + ex.Message);
        }
    }

    private static TopLevel? GetMainTopLevel() =>
        TopLevel.GetTopLevel(
            Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                ? desktop.MainWindow
                : null);

    public void ShowToast(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ToastText = message;
            IsToastVisible = true;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    private bool _trayMinimizeToastShown;

    public bool TryNotifyMinimizedToTray()
    {
        if (_trayMinimizeToastShown)
        {
            return false;
        }

        _trayMinimizeToastShown = true;
        AppendLog("App", "Minimized to system tray - MCP and Tunnel keep running.", "App");
        ShowToast("Minimized to tray - MCP and Tunnel keep running.");
        return true;
    }
}


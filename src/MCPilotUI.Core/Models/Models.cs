using CommunityToolkit.Mvvm.ComponentModel;

namespace MCPilotUI.Core.Models;

/// <summary>Satu item pengecekan prasyarat pada halaman Control dan Setup.</summary>
public sealed record PrereqItem(string Name, string Detail, bool Ok);

/// <summary>Satu baris entri log pada Live Log Drawer.</summary>
public sealed record LogEntry(string Time, string Source, string Message, string Category = "App");

/// <summary>Hasil parsing respons GET /health dari server MCP lokal.</summary>
public sealed record McpHealth(string Status, int ToolCount, string[] AllowedRoots);

/// <summary>Hasil pengecekan pembaruan aplikasi dari GitHub Releases.</summary>
public sealed record AppUpdateCheckResult(
    bool Success,
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string? DownloadUrl,
    string? ReleaseUrl,
    string Message,
    string? Sha256Url = null);

/// <summary>Progres unduhan satu tool portable (nama file, ukuran, persen, kecepatan, ETA).</summary>
public sealed record DownloadProgress(
    string FileName,
    long TotalBytes,
    long DownloadedBytes,
    double Percent,
    double SpeedBytesPerSec,
    double EtaSeconds);

/// <summary>Model observable untuk baris progres unduhan di langkah 1 Setup Wizard.</summary>
public sealed partial class DownloadItem : ObservableObject
{
    public DownloadItem(string toolName, string fileName)
    {
        ToolName = toolName;
        _fileName = fileName;
    }

    public string ToolName { get; }

    [ObservableProperty] private string _fileName;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailText))] private long _totalBytes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailText))] private long _downloadedBytes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailText))] private double _percent;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailText))] private double _speedBytesPerSec;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailText))] private double _etaSeconds = -1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailText))] private string _status = "Waiting...";

    /// <summary>Ringkasan satu baris yang tampil di bawah progress bar unduhan.</summary>
    public string DetailText =>
        TotalBytes > 0
            ? $"{FormatBytes(DownloadedBytes)} / {FormatBytes(TotalBytes)} ({Percent:0}%) - {FormatBytes((long)SpeedBytesPerSec)}/s" +
              (EtaSeconds >= 0 ? $" - ETA {FormatTime(EtaSeconds)}" : string.Empty)
            : DownloadedBytes > 0
                ? $"{FormatBytes(DownloadedBytes)} downloaded - {FormatBytes((long)SpeedBytesPerSec)}/s"
                : Status;

    public static string FormatBytes(long bytes) =>
        bytes switch
        {
            < 1024 => bytes + " B",
            < 1024 * 1024 => (bytes / 1024.0).ToString("0.0") + " KB",
            _ => (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB",
        };

    public static string FormatTime(double seconds) =>
        seconds switch
        {
            < 60 => ((int)seconds) + "s",
            _ => ((int)seconds / 60) + "m " + ((int)seconds % 60) + "s",
        };
}

/// <summary>Satu item tool MCP (default 15 tools maupun 6 optional tools).</summary>
public sealed partial class ToolItem : ObservableObject
{
    public ToolItem(string name, string description, bool isDefault, bool isAvailable, string status)
    {
        Name = name;
        Description = description;
        IsDefault = isDefault;
        IsAvailable = isAvailable;
        Status = status;
        IsSelected = isDefault;
    }

    public string Name { get; }
    public string Description { get; }
    public bool IsDefault { get; }
    public bool IsAvailable { get; }
    public string Status { get; }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>Satu baris path direktori untuk daftar dinamis ALLOWED_ROOTS.</summary>
public sealed partial class AllowedRootEntry : ObservableObject
{
    public AllowedRootEntry(string path = "")
    {
        _path = path;
    }

    [ObservableProperty] private string _path;
}

/// <summary>
/// Pengaturan portable aplikasi. Disimpan di data\settings.json di sebelah exe,
/// tidak pernah memakai AppData atau path absolut personal.
/// </summary>
public sealed class AppSettings
{
    public string RepoPath { get; set; } = string.Empty;
    public string TunnelName { get; set; } = string.Empty;
    public bool UseNamedTunnel { get; set; } = true;
    public string PublicUrl { get; set; } = string.Empty;
    public int McpPort { get; set; } = 8787;

    /// <summary>Tunnel mode: "Cloudflare", "Frp", "Both", or "Fallback". Default Cloudflare (existing behaviour).</summary>
    public string TunnelMode { get; set; } = "Cloudflare";

    /// <summary>frp server (frps) address, port, and auth token. Token is masked in UI and never logged.</summary>
    public string FrpServerAddr { get; set; } = string.Empty;
    public int FrpServerPort { get; set; } = 7000;
    public string FrpToken { get; set; } = string.Empty;
    public string FrpSubdomain { get; set; } = "mcp";
    public string FrpPublicUrl { get; set; } = string.Empty;

    /// <summary>Primary tunnel in Fallback mode: "Cloudflare" (default) or "Frp". The other runs as hot standby.</summary>
    public string FallbackPrimary { get; set; } = "Cloudflare";

    /// <summary>Daftar tool opsional yang dipilih pengguna pada tab Tools.</summary>
    public List<string> OptionalTools { get; set; } = new();

    /// <summary>Token opsional Cloudflare API untuk hapus tunnel & DNS remote (Account ID & Zone ID dideteksi otomatis).</summary>
    public string CloudflareApiToken { get; set; } = string.Empty;

    /// <summary>Pengaturan System Tray, startup Windows, dan status Live Log Drawer.</summary>
    public bool ShowTrayIcon { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool RunOnStartup { get; set; } = false;
    public bool ShowLogDrawer { get; set; } = true;

    /// <summary>Ukuran dan posisi window untuk dipulihkan saat aplikasi dibuka lagi.</summary>
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public bool WindowMaximized { get; set; }
}

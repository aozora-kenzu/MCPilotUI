namespace MCPilotUI.Core.Services;

/// <summary>
/// Pengelola lokasi 100% portable di folder data\ di sebelah MCPilotUI.exe.
/// Tidak ada mode Legacy dan tidak ada path absolut yang di-hardcode.
/// </summary>
public static class PortablePaths
{
    private static string? _baseDirOverride;

    /// <summary>Direktori dasar tempat executable berjalan (dapat di-override untuk unit test).</summary>
    public static string AppRoot =>
        string.IsNullOrWhiteSpace(_baseDirOverride)
            ? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : _baseDirOverride;

    /// <summary>Mengubah direktori dasar sementara (hanya untuk unit test).</summary>
    public static void SetBaseDirectoryForTests(string? dir) =>
        _baseDirOverride = string.IsNullOrWhiteSpace(dir)
            ? null
            : dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string DataRoot => Path.Combine(AppRoot, "data");
    public static string SettingsPath => Path.Combine(DataRoot, "settings.json");

    public static string NodeDir => Path.Combine(DataRoot, "node");
    public static string CloudflaredDir => Path.Combine(DataRoot, "cloudflared");
    public static string FrpDir => Path.Combine(DataRoot, "frp");
    public static string GitDir => Path.Combine(DataRoot, "git");
    public static string DownloadsDir => Path.Combine(DataRoot, "downloads");
    public static string DefaultRepoPath => Path.Combine(DataRoot, "local-mcp");

    public static string NodeExe => Path.Combine(NodeDir, "node.exe");
    public static string CloudflaredExe => Path.Combine(CloudflaredDir, "cloudflared-windows-amd64.exe");
    public static string FrpcExe => Path.Combine(FrpDir, "frpc.exe");
    public static string FrpcConfigPath => Path.Combine(FrpDir, "frpc.toml");
    public static string CloudflaredConfigPath => Path.Combine(CloudflaredDir, "config.yml");
    public static string CloudflaredCertPath => Path.Combine(CloudflaredDir, "cert.pem");

    /// <summary>Mencari git.exe portable di data\git\bin atau data\git\cmd.</summary>
    public static string? GitExe
    {
        get
        {
            var bin = Path.Combine(GitDir, "bin", "git.exe");
            if (File.Exists(bin))
            {
                return bin;
            }

            var cmd = Path.Combine(GitDir, "cmd", "git.exe");
            if (File.Exists(cmd))
            {
                return cmd;
            }

            return null;
        }
    }

    public static bool HasPortableNode => File.Exists(NodeExe);
    public static bool HasPortableCloudflared => File.Exists(CloudflaredExe);
    public static bool HasPortableFrpc => File.Exists(FrpcExe);
    public static bool HasPortableGit => GitExe is not null;

    /// <summary>Utamakan binary portable di data\, fallback ke sistem PATH bila belum ada.</summary>
    public static string ResolveNodeExe() => HasPortableNode ? NodeExe : "node";
    public static string ResolveCloudflaredExe() => HasPortableCloudflared ? CloudflaredExe : "cloudflared";
    public static string ResolveFrpcExe() => HasPortableFrpc ? FrpcExe : "frpc";
    public static string ResolveGitExe() => GitExe ?? "git";

    /// <summary>Menyelesaikan path repo efektif (jika kosong, pakai default portable data\local-mcp).</summary>
    public static string ResolveRepoPath(string? configuredPath) =>
        string.IsNullOrWhiteSpace(configuredPath) ? DefaultRepoPath : configuredPath.Trim();

    /// <summary>Memastikan folder data utama tersedia.</summary>
    public static void EnsureDataRoot() => Directory.CreateDirectory(DataRoot);

    /// <summary>Memeriksa apakah path absolut berada tepat di dalam folder portable data\ (anti-prefix folder saudara).</summary>
    public static bool IsInsideDataRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
            var fullData = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DataRoot));
            if (string.Equals(fullTarget, fullData, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return fullTarget.StartsWith(fullData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

using System;
using System.Linq;
using System.Text;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Mengelola tunnel frp (self-hosted, droplet) di folder portable data\frp.
/// frpc adalah client yang connect outbound ke frps di droplet, lalu frps
/// meneruskan traffic HTTP ke localhost MCP. Tidak menyentuh Cloudflare.
/// Token frp TIDAK PERNAH ditulis ke log — hanya ke data\frp\frpc.toml
/// dan data\settings.json (keduanya lokal, portable).
/// </summary>
public static class FrpService
{
    public const string FrpVersion = "0.72.1";

    /// <summary>Official SHA-256 checksums file for the frp release.
    /// NOTE: the asset is named frp_sha256_checksums.txt (no version in the
    /// name) — frp_{version}_checksums.txt does not exist and returns 404.</summary>
    public const string FrpChecksumsUrl =
        $"https://github.com/fatedier/frp/releases/download/v{FrpVersion}/frp_sha256_checksums.txt";
    public const string FrpDownloadUrl =
        $"https://github.com/fatedier/frp/releases/download/v{FrpVersion}/frp_{FrpVersion}_windows_amd64.zip";
    public const string FrpZipFileName = $"frp_{FrpVersion}_windows_amd64.zip";
    public const string FrpZipInnerFolder = $"frp_{FrpVersion}_windows_amd64";

    public static string FrpDir => PortablePaths.FrpDir;
    public static string ConfigPath => PortablePaths.FrpcConfigPath;

    /// <summary>URL publik frp default (contoh subdomain).</summary>
    public static string DefaultPublicUrl(string subdomain) => $"https://{subdomain}.example.com";

    /// <summary>Returns the configured public URL, or derives it from the subdomain when empty.
    /// A user-configured URL is never overwritten.</summary>
    public static string ResolvePublicUrl(string? publicUrl, string subdomain) =>
        string.IsNullOrWhiteSpace(publicUrl)
            ? DefaultPublicUrl((subdomain ?? string.Empty).Trim())
            : publicUrl.Trim();

    /// <summary>Menulis data\frp\frpc.toml. Token tidak pernah di-log oleh pemanggil.</summary>
    public static string BuildFrpcConfig(
        string serverAddr,
        int serverPort,
        string token,
        string subdomain,
        int localPort)
    {
        if (serverPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(serverPort), "frp server port must be between 1 and 65535.");
        }

        if (localPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(localPort), "frp local port must be between 1 and 65535.");
        }

        // Subdomains are case-insensitive in frp; normalise to lowercase so
        // "MCP" and "mcp" never produce two different proxy names/URLs.
        var safeSubdomain = (subdomain ?? string.Empty).Trim().ToLowerInvariant();
        var proxyName = string.IsNullOrWhiteSpace(safeSubdomain) ? "mcp" : "mcp-" + safeSubdomain;
        Directory.CreateDirectory(FrpDir);
        var sb = new StringBuilder();
        sb.AppendLine("serverAddr = \"" + EscapeTomlString(serverAddr) + "\"");
        sb.AppendLine("serverPort = " + serverPort);
        // loginFailExit = false: frpc reconnects after a transient login failure
        // (droplet/network hiccup) instead of exiting permanently and killing
        // the hot standby in Fallback mode. Default in frp >= 0.50 is true.
        sb.AppendLine("loginFailExit = false");
        sb.AppendLine("auth.method = \"token\"");
        sb.AppendLine("auth.token = \"" + EscapeTomlString(token) + "\"");
        sb.AppendLine("# TLS on by default since frp 0.50; frps forces it (transport.tls.force = true).");
        sb.AppendLine("transport.tls.enable = true");
        sb.AppendLine();
        sb.AppendLine("# MCP - https://" + EscapeTomlString(safeSubdomain) + ".example.com");
        sb.AppendLine("[[proxies]]");
        sb.AppendLine("name = \"" + EscapeTomlString(proxyName) + "\"");
        sb.AppendLine("type = \"http\"");
        sb.AppendLine("localIP = \"127.0.0.1\"");
        sb.AppendLine("localPort = " + localPort);
        sb.AppendLine("subdomain = \"" + EscapeTomlString(safeSubdomain) + "\"");
        File.WriteAllText(ConfigPath, sb.ToString());
        return ConfigPath;
    }

    /// <summary>Escapes a value for a TOML basic string: backslash, quote, CR/LF,
    /// tab, and any other control character. Null-safe. A valid 64-hex frp
    /// token is unaffected.</summary>
    private static string EscapeTomlString(string? value)
    {
        var s = (value ?? string.Empty).Trim()
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("\t", "\\t");
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            sb.Append(char.IsControl(c) ? $"\\u{(int)c:X4}" : c);
        }

        return sb.ToString();
    }

    /// <summary>Masker token untuk UI/log: tampilkan 4 karakter terakhir hanya
    /// bila token minimal 12 karakter; token pendek hanya "****" agar tidak
    /// membocorkan sebagian besar isinya.</summary>
    public static string MaskToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "Not configured";
        }

        var t = token.Trim();
        return t.Length < 12 ? "****" : "****" + t[^4..];
    }

    /// <summary>Validasi konfigurasi frp sebelum start: frpc ada (portable atau
    /// system PATH), token & server terisi, subdomain dan public URL valid.</summary>
    public static (bool Valid, string Detail) ValidateConfig(
        string serverAddr,
        int serverPort,
        string token,
        string subdomain,
        string? publicUrl = null)
    {
        if (!IsFrpcAvailable())
        {
            return (false, "frpc not found - download it from Setup > Tools first, or install frpc on the system PATH.");
        }

        if (string.IsNullOrWhiteSpace(serverAddr))
        {
            return (false, "frp server address is empty - set it in Settings > Tunnel.");
        }

        if (Uri.CheckHostName(serverAddr.Trim()) == UriHostNameType.Unknown)
        {
            return (false, "frp server address is not a valid host name or IP address - use a bare host/IP without a scheme or port (e.g. 203.0.113.10).");
        }

        if (serverPort is < 1 or > 65535)
        {
            return (false, "frp server port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return (false, "frp token is empty - paste it in Settings > Tunnel (masked, never logged).");
        }

        if (string.IsNullOrWhiteSpace(subdomain))
        {
            return (false, "frp subdomain is empty - set it in Settings > Tunnel.");
        }

        var sub = subdomain.Trim().ToLowerInvariant();
        if (sub.Length > 63 || sub.StartsWith('-') || sub.EndsWith('-') ||
            sub.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            return (false, "frp subdomain must be 1-63 ASCII letters, digits, or internal hyphens.");
        }

        if (serverAddr.Trim().Any(char.IsControl) || token.Trim().Any(char.IsControl) || sub.Any(char.IsControl))
        {
            return (false, "frp server, token or subdomain contains a control character.");
        }

        if (!string.IsNullOrWhiteSpace(publicUrl))
        {
            var url = publicUrl.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrWhiteSpace(uri.Host))
            {
                return (false, "frp public URL must be a valid http(s) URL (e.g. https://mcp.example.com).");
            }
        }

        return (true, "frp config verified (frpc + server + token + subdomain).");
    }

    /// <summary>frpc is available when the portable binary exists in data\frp
    /// or when frpc.exe is on the system PATH (same policy as CheckPrereqsAsync).</summary>
    private static bool IsFrpcAvailable()
    {
        if (PortablePaths.HasPortableFrpc)
        {
            return true;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            var trimmed = dir.Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                continue;
            }

            try
            {
                if (File.Exists(Path.Combine(trimmed, "frpc.exe")))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return false;
    }
}


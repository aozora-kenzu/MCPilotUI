using System.Text.Json;
using MCPilotUI.Core.Models;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Membaca dan menyimpan pengaturan portable ke data\settings.json.
/// </summary>
public static class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static AppSettings Load()
    {
        try
        {
            var path = PortablePaths.SettingsPath;
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.RepoPath))
                    {
                        loaded.RepoPath = PortablePaths.DefaultRepoPath;
                    }

                    if (loaded.McpPort is < 1 or > 65535)
                    {
                        loaded.McpPort = 8787;
                    }

                    return loaded;
                }
            }
        }
        catch
        {
            // File settings.json rusak: gunakan pengaturan bawaan portable.
        }

        return new AppSettings
        {
            RepoPath = PortablePaths.DefaultRepoPath,
        };
    }

    public static void Save(AppSettings settings)
    {
        PortablePaths.EnsureDataRoot();
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(PortablePaths.SettingsPath, json);
    }
}

/// <summary>
/// Pembaca dan penulis file .env minimal. Hanya key yang diubah UI yang disentuh;
/// baris lain termasuk komentar dan baris kosong tetap dipertahankan.
/// </summary>
public static class EnvFile
{
    public static string Get(string envPath, string key, string fallback)
    {
        if (!File.Exists(envPath))
        {
            return fallback;
        }

        foreach (var rawLine in File.ReadLines(envPath))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('#') || !line.Contains('='))
            {
                continue;
            }

            var parts = line.Split('=', 2);
            if (parts[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return parts[1].Trim().Trim('"');
            }
        }

        return fallback;
    }

    public static void Set(string envPath, string key, string value)
    {
        var dir = Path.GetDirectoryName(envPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var lines = File.Exists(envPath)
            ? File.ReadAllLines(envPath).ToList()
            : new List<string>();

        var found = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('#') || !trimmed.Contains('='))
            {
                continue;
            }

            var parts = trimmed.Split('=', 2);
            if (parts[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{key}={value}";
                found = true;
                break;
            }
        }

        if (!found)
        {
            lines.Add($"{key}={value}");
        }

        File.WriteAllLines(envPath, lines);
    }

    /// <summary>Memecah nilai ALLOWED_ROOTS berbasis koma dari .env menjadi daftar path bersih tanpa duplikat.</summary>
    public static List<string> ParseAllowedRoots(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = part.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(cleaned) &&
                !result.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(cleaned);
            }
        }

        return result;
    }

    /// <summary>Menggabungkan daftar path ALLOWED_ROOTS (tanpa baris kosong atau duplikat) ke format .env.</summary>
    public static string JoinAllowedRoots(IEnumerable<string?> paths)
    {
        var unique = new List<string>();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cleaned = part.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(cleaned) &&
                    !unique.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                {
                    unique.Add(cleaned);
                }
            }
        }

        return string.Join(",", unique);
    }
}

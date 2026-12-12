using Microsoft.Win32;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Mengelola entri Windows startup di HKCU Run agar menunjuk ke path MCPilotUI.exe saat ini.
/// Jika folder portable dipindahkan, path di registry otomatis disinkronkan saat startup.
/// </summary>
public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MCPilotUI";

    public static string CurrentExePath() =>
        Environment.ProcessPath
        ?? Path.Combine(AppContext.BaseDirectory, "MCPilotUI.exe");

    private static string QuotedExePath() => $"\"{CurrentExePath()}\"";

    public static (bool Exists, bool PathMatches) ReadState()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, false);
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var value = key?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return (false, false);
            }

            return (true, string.Equals(value.Trim(), QuotedExePath(), StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return (false, false);
        }
    }

    public static bool SyncOnStartup(bool runOnStartupSetting)
    {
        var (exists, matches) = ReadState();
        if (exists && !matches && runOnStartupSetting)
        {
            SetEnabled(true);
        }

        return exists;
    }

    public static bool SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                key.SetValue(ValueName, QuotedExePath(), RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}

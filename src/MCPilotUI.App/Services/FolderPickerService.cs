using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace MCPilotUI.App.Services;

/// <summary>
/// Pemilih folder menggunakan Avalonia StorageProvider agar pengguna tidak perlu mengetik path manual.
/// </summary>
public static class FolderPickerService
{
    public static async Task<string?> PickFolderAsync(string? startPath, string title = "Select Folder")
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(
                Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                    ? desktop.MainWindow
                    : null);
            if (topLevel?.StorageProvider is null)
            {
                return null;
            }

            IStorageFolder? startFolder = null;
            if (!string.IsNullOrWhiteSpace(startPath) && Directory.Exists(startPath))
            {
                startFolder = await topLevel.StorageProvider.TryGetFolderFromPathAsync(startPath);
            }

            var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
            });

            var picked = folders.Count > 0 ? folders[0] : null;
            return picked?.TryGetLocalPath();
        }
        catch
        {
            return null;
        }
    }
}

using System.IO.Pipes;
using System.Runtime.InteropServices;
using Avalonia;
using MCPilotUI.Core.Services;

namespace MCPilotUI.App;

internal static class Program
{
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    public static int Main(string[] args)
    {
        // Mode smoke-test untuk verifikasi binary hasil publish di CI / Release
        if (args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSelfTest();
        }

        if (!TryAcquireSingleInstance())
        {
            return 0;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        finally
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
                // Abaikan bila thread tidak lagi memegang kepemilikan mutex.
            }

            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        }
    }

    private static int RunSelfTest()
    {
        try
        {
            _ = AppUpdateService.GetCurrentVersionTag();
            _ = PortablePaths.DataRoot;
            _ = ToolPatchService.DefaultTools.Length;
            _ = ToolPatchService.OptionalTools.Length;
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static bool TryAcquireSingleInstance()
    {
        try
        {
            _singleInstanceMutex = new Mutex(true, "MCPilotUI-SingleInstance", out var createdNew);
            if (createdNew)
            {
                return true;
            }

            BringExistingWindowToFront();
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return false;
        }
        catch
        {
            _singleInstanceMutex = null;
            return true;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private const int SwShow = 5;
    private const int SwRestore = 9;

    /// <summary>Signals the running instance through the named pipe so it
    /// can show its window via App.ShowMainWindow() (which keeps Avalonia's
    /// IsVisible in sync). Returns false when no pipe server answered.</summary>
    private static bool TrySignalExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", "MCPilotUI-ShowWindow", PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(500);
            client.WriteByte(1);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void BringExistingWindowToFront()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Prefer the named-pipe signal (Avalonia-aware); Win32 ShowWindow is
        // only a fallback for an instance started before the pipe server.
        if (TrySignalExistingInstance())
        {
            return;
        }

        try
        {
            var hwnd = FindWindow(null, "MCPilotUI");
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            _ = IsIconic(hwnd) ? ShowWindow(hwnd, SwRestore) : ShowWindow(hwnd, SwShow);
            _ = SetForegroundWindow(hwnd);
        }
        catch
        {
            // Aktivasi window bersifat best-effort.
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}


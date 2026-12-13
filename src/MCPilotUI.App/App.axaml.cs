using System.IO.Pipes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using MCPilotUI.App.ViewModels;
using MCPilotUI.App.Views;

namespace MCPilotUI.App;

public partial class App : Application
{
    public static bool IsExiting { get; private set; }
    public static MainViewModel? CurrentViewModel { get; private set; }
    public static TrayIcon? Tray { get; private set; }
    public static bool IsTrayVisible => Tray?.IsVisible == true;

    public static void ShowMainWindow()
    {
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is { } window)
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Activate();
        }
    }

    public static void ExitApp()
    {
        IsExiting = true;

        CleanupAppResources();

        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    /// <summary>Stops the second-instance pipe server, hides + disposes the
    /// tray icon, and shuts down the ViewModel (which stops all child
    /// processes). Idempotent: Shutdown() is guarded by _disposed and the
    /// pipe/tray fields are null-guarded, so calling this from both
    /// ExitApp() and ShutdownRequested is safe.</summary>
    private static void CleanupAppResources()
    {
        StopShowWindowPipeServer();
        // Hide the tray icon first: otherwise Windows can leave a ghost icon
        // until the user hovers over it.
        try
        {
            if (Tray is not null)
            {
                Tray.IsVisible = false;
                Tray.Dispose();
                Tray = null;
            }
        }
        catch
        {
            // Never block exit on tray cleanup.
        }

        CurrentViewModel?.Shutdown();
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            CurrentViewModel = vm;
            desktop.MainWindow = new MainWindow
            {
                DataContext = vm,
            };

            desktop.ShutdownRequested += (_, _) =>
            {
                IsExiting = true;
                CleanupAppResources();
            };

            StartShowWindowPipeServer();

            if (vm.ShowTrayIcon)
            {
                CreateTrayIcon(vm);
            }

            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.ShowTrayIcon))
                {
                    UpdateTrayVisibility(vm);
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTrayIcon(MainViewModel vm)
    {
        if (Tray is not null)
        {
            return;
        }

        try
        {
            WindowIcon trayWindowIcon;
            using (var iconStream = AssetLoader.Open(new Uri("avares://MCPilotUI/Assets/app-icon.ico")))
            {
                trayWindowIcon = new WindowIcon(iconStream);
            }

            var icon = new TrayIcon
            {
                Icon = trayWindowIcon,
                ToolTipText = "MCPilotUI - Portable MCP Server & Tunnel Manager",
                IsVisible = true,
            };

            var menu = new NativeMenu();

            var show = new NativeMenuItem("Show MCPilotUI");
            show.Click += (_, _) => ShowMainWindow();
            menu.Items.Add(show);

            menu.Items.Add(new NativeMenuItemSeparator());

            var startAll = new NativeMenuItem("Start All (MCP + Tunnel)");
            startAll.Click += (_, _) => vm.StartAllCommand.Execute(null);
            menu.Items.Add(startAll);

            var stopAll = new NativeMenuItem("Stop All (Tunnel + MCP)");
            stopAll.Click += (_, _) => vm.StopAllCommand.Execute(null);
            menu.Items.Add(stopAll);

            menu.Items.Add(new NativeMenuItemSeparator());

            var startMcp = new NativeMenuItem("Start MCP");
            startMcp.Click += (_, _) => vm.StartMcpCommand.Execute(null);
            menu.Items.Add(startMcp);

            var stopMcp = new NativeMenuItem("Stop MCP");
            stopMcp.Click += (_, _) => vm.StopMcpCommand.Execute(null);
            menu.Items.Add(stopMcp);

            var startTunnel = new NativeMenuItem("Start Cloudflare Tunnel");
            startTunnel.Click += (_, _) => vm.StartTunnelCommand.Execute(null);
            menu.Items.Add(startTunnel);

            var stopTunnel = new NativeMenuItem("Stop Cloudflare Tunnel");
            stopTunnel.Click += (_, _) => vm.StopTunnelCommand.Execute(null);
            menu.Items.Add(stopTunnel);

            var startFrp = new NativeMenuItem("Start frp Tunnel");
            startFrp.Click += (_, _) => vm.StartFrpCommand.Execute(null);
            menu.Items.Add(startFrp);

            var stopFrp = new NativeMenuItem("Stop frp Tunnel");
            stopFrp.Click += (_, _) => vm.StopFrpCommand.Execute(null);
            menu.Items.Add(stopFrp);

            menu.Items.Add(new NativeMenuItemSeparator());

            var exit = new NativeMenuItem("Exit");
            exit.Click += (_, _) => ExitApp();
            menu.Items.Add(exit);

            icon.Menu = menu;
            icon.Clicked += (_, _) => ShowMainWindow();

            Tray = icon;
            TrayIcon.SetIcons(this, new TrayIcons { icon });
        }
        catch
        {
            Tray = null;
        }
    }

    private static CancellationTokenSource? _showWindowPipeCts;

    /// <summary>Listens on a local named pipe for "show" signals from a
    /// second instance. Runs on a background task; never blocks the UI.</summary>
    private static void StartShowWindowPipeServer()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _showWindowPipeCts = cts;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        "MCPilotUI-ShowWindow", PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(cts.Token);
                    _ = await server.ReadAsync(new byte[1], cts.Token);
                    Dispatcher.UIThread.Post(ShowMainWindow);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // A failed pipe attempt must not kill the server loop.
                    await Task.Delay(200, CancellationToken.None);
                }
            }
        });
    }

    private static void StopShowWindowPipeServer()
    {
        var cts = Interlocked.Exchange(ref _showWindowPipeCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
            // Ignore cancellation errors during exit.
        }
        finally
        {
            try
            {
                cts.Dispose();
            }
            catch
            {
                // Ignore disposal errors during exit.
            }
        }
    }

    private void UpdateTrayVisibility(MainViewModel vm)
    {
        if (vm.ShowTrayIcon)
        {
            if (Tray is null)
            {
                CreateTrayIcon(vm);
            }
            else
            {
                Tray.IsVisible = true;
            }
        }
        else if (Tray is not null)
        {
            Tray.IsVisible = false;
        }
    }
}


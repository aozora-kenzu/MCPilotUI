using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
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
        CurrentViewModel?.Shutdown();
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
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
                CurrentViewModel?.Shutdown();
            };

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
            var icon = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://MCPilotUI/Assets/app-icon.ico"))),
                ToolTipText = "MCPilotUI - Portable MCP Server & Cloudflare Tunnel Manager",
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

            var startTunnel = new NativeMenuItem("Start Tunnel");
            startTunnel.Click += (_, _) => vm.StartTunnelCommand.Execute(null);
            menu.Items.Add(startTunnel);

            var stopTunnel = new NativeMenuItem("Stop Tunnel");
            stopTunnel.Click += (_, _) => vm.StopTunnelCommand.Execute(null);
            menu.Items.Add(stopTunnel);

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

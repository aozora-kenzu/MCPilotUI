using System.Collections.Specialized;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MCPilotUI.App.ViewModels;
using MCPilotUI.Core.Services;

namespace MCPilotUI.App.Views;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private NotifyCollectionChangedEventHandler? _logScrollHandler;
    private INotifyCollectionChanged? _hookedLogEntries;

    private double _normalWidth = 1140;
    private double _normalHeight = 760;
    private PixelPoint? _normalPosition;
    private bool _restoreMaximized;
    private bool _wasMaximizedBeforeMinimize;
    private bool _windowRestored;
    private bool _isHidingToTray;

    public MainWindow()
    {
        InitializeComponent();
        LoadSavedWindowPlacement();

        Loaded += (_, _) => HookAutoScroll();
        Opened += (_, _) =>
        {
            ApplyDarkWindowChrome();
            FinalizeWindowPlacement();
        };
        Closing += OnWindowClosing;
        PositionChanged += (_, _) => CaptureNormalBounds();

        var headerBar = this.FindControl<Border>("HeaderBar");
        if (headerBar is not null)
        {
            headerBar.PointerPressed += OnHeaderBarPointerPressed;
        }

        var minButton = this.FindControl<Button>("MinButton");
        if (minButton is not null)
        {
            minButton.Click += (_, _) => WindowState = WindowState.Minimized;
        }

        var maxButton = this.FindControl<Button>("MaxButton");
        if (maxButton is not null)
        {
            maxButton.Click += (_, _) => ToggleMaximize();
        }

        var closeButton = this.FindControl<Button>("CloseButton");
        if (closeButton is not null)
        {
            closeButton.Click += (_, _) => Close();
        }

        PropertyChanged += (_, e) =>
        {
            if (e.Property.Name == nameof(WindowState))
            {
                if (WindowState == WindowState.Maximized)
                {
                    _wasMaximizedBeforeMinimize = true;
                }
                else if (WindowState == WindowState.Normal)
                {
                    _wasMaximizedBeforeMinimize = false;
                }

                UpdateMaxIcons();
                Padding = WindowState == WindowState.Maximized ? OffScreenMargin : new Thickness(0);
            }
            else if (e.Property.Name == nameof(ClientSize))
            {
                CaptureNormalBounds();
            }
        };
    }

    private void LoadSavedWindowPlacement()
    {
        var s = SettingsService.Load();

        if (s.WindowWidth is >= 960 and <= 7680)
        {
            _normalWidth = s.WindowWidth.Value;
            Width = _normalWidth;
        }

        if (s.WindowHeight is >= 620 and <= 4320)
        {
            _normalHeight = s.WindowHeight.Value;
            Height = _normalHeight;
        }

        if (s.WindowX.HasValue && s.WindowY.HasValue)
        {
            _normalPosition = new PixelPoint(s.WindowX.Value, s.WindowY.Value);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = _normalPosition.Value;
        }

        _restoreMaximized = s.WindowMaximized;
        _wasMaximizedBeforeMinimize = s.WindowMaximized;
    }

    private void FinalizeWindowPlacement()
    {
        if (_normalPosition.HasValue && Screens.All.Count > 0)
        {
            var pos = _normalPosition.Value;
            var onScreen = Screens.All.Any(sc =>
                pos.X >= sc.WorkingArea.X - 80 &&
                pos.X <= sc.WorkingArea.Right - 80 &&
                pos.Y >= sc.WorkingArea.Y - 40 &&
                pos.Y <= sc.WorkingArea.Bottom - 80);

            if (!onScreen && Screens.Primary is { } primary)
            {
                var wa = primary.WorkingArea;
                var scale = primary.Scaling > 0 ? primary.Scaling : 1.0;
                var wPx = (int)(_normalWidth * scale);
                var hPx = (int)(_normalHeight * scale);
                var centered = new PixelPoint(
                    wa.X + Math.Max(0, (wa.Width - wPx) / 2),
                    wa.Y + Math.Max(0, (wa.Height - hPx) / 2));
                _normalPosition = centered;
                Position = centered;
            }
        }

        if (_restoreMaximized)
        {
            Dispatcher.UIThread.Post(() =>
            {
                WindowState = WindowState.Maximized;
                UpdateMaxIcons();
                Padding = OffScreenMargin;
                _windowRestored = true;
            }, DispatcherPriority.Loaded);
        }
        else
        {
            _windowRestored = true;
            CaptureNormalBounds();
        }
    }

    private void CaptureNormalBounds()
    {
        if (!_windowRestored || WindowState != WindowState.Normal)
        {
            return;
        }

        if (ClientSize.Width >= MinWidth && ClientSize.Height >= MinHeight)
        {
            _normalWidth = ClientSize.Width;
            _normalHeight = ClientSize.Height;
        }

        _normalPosition = Position;
    }

    private void SaveWindowState()
    {
        try
        {
            CaptureNormalBounds();
            var isMaximized = WindowState == WindowState.Maximized ||
                              (WindowState == WindowState.Minimized && _wasMaximizedBeforeMinimize);

            SettingsService.Update(s =>
            {
                s.WindowWidth = Math.Round(_normalWidth);
                s.WindowHeight = Math.Round(_normalHeight);
                s.WindowX = _normalPosition?.X;
                s.WindowY = _normalPosition?.Y;
                s.WindowMaximized = isMaximized;
            });
        }
        catch
        {
            // Jangan menghalangi penutupan aplikasi jika settings.json gagal ditulis.
        }
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveWindowState();

        if (App.IsExiting)
        {
            return;
        }

        // A shutdown requested by Windows or by the application itself must
        // never be cancelled into the tray: the OS is going away.
        if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            (DataContext as MainViewModel)?.Shutdown();
            return;
        }

        if (DataContext is not MainViewModel vm || !vm.MinimizeToTray || !App.IsTrayVisible)
        {
            // Real close (not minimize-to-tray): stop all child processes first.
            (DataContext as MainViewModel)?.Shutdown();
            return;
        }

        e.Cancel = true;
        if (_isHidingToTray)
        {
            return;
        }

        _isHidingToTray = true;
        try
        {
            if (vm.TryNotifyMinimizedToTray())
            {
                await Task.Delay(1100);
            }

            if (!App.IsExiting && IsVisible)
            {
                Hide();
            }
        }
        finally
        {
            _isHidingToTray = false;
        }
    }

    /// <summary>Menyesuaikan border & caption Windows DWM ke SurfaceColor GitHub Dark (#161b22).</summary>
    private void ApplyDarkWindowChrome()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var dark = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            // COLORREF 0x00BBGGRR untuk SurfaceColor #161b22 (R=0x16, G=0x1B, B=0x22)
            var surfaceColorRef = 0x00221B16;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref surfaceColorRef, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref surfaceColorRef, sizeof(int));
        }
        catch
        {
            // Abaikan pada versi Windows lama yang tidak mendukung semua atribut DWM.
        }
    }

    private void HookAutoScroll()
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var box = this.FindControl<ListBox>("LiveLogBox");
        HookLogBox(box, vm.FilteredLogs);

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.FilteredLogs))
            {
                HookLogBox(box, vm.FilteredLogs);
            }
        };
    }

    private void HookLogBox(ListBox? box, INotifyCollectionChanged entries)
    {
        if (box is null)
        {
            return;
        }

        // Unsubscribe the previous collection first: FilteredLogs is replaced
        // on every filter change, so without this the old handler stays attached.
        if (_hookedLogEntries is not null && _logScrollHandler is not null)
        {
            _hookedLogEntries.CollectionChanged -= _logScrollHandler;
        }

        _logScrollHandler = (_, e) =>
        {
            if (e.NewItems is null || e.NewItems.Count == 0)
            {
                return;
            }

            var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var stickToBottom = scroll is null ||
                                scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 48;
            if (!stickToBottom)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                var inner = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                inner?.ScrollToEnd();
            }, DispatcherPriority.Loaded);
        };
        _hookedLogEntries = entries;
        entries.CollectionChanged += _logScrollHandler;
    }

    private void OnHeaderBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Hanya drag jika pengguna menekan area kosong header (bukan tombol tab/kontrol)
        if (e.Source is Control ctrl && ctrl.FindAncestorOfType<Button>() is not null)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void UpdateMaxIcons()
    {
        var isMaximized = WindowState == WindowState.Maximized;
        var maxIcon = this.FindControl<Control>("MaxIcon");
        var restoreIcon = this.FindControl<Control>("RestoreIcon");
        if (maxIcon is not null)
        {
            maxIcon.IsVisible = !isMaximized;
        }

        if (restoreIcon is not null)
        {
            restoreIcon.IsVisible = isMaximized;
        }
    }
}


using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Newtonsoft.Json;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;
using VRCX.Desktop.Views.Dialogs;
using VRCX.Desktop.Views.Pages;

namespace VRCX.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private sealed class WindowBoundsRecord
    {
        public int X { get; set; }
        public int Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
    }

    private readonly MainViewModel? _vm;
    private readonly DesktopConfigStore? _configStore;
    private readonly PluginProcessManager? _pluginManager;
    private readonly string _boundsPath = string.Empty;
    private readonly CancellationTokenSource _wakeCts = new();
    private readonly WorkspaceHostView _sharedWorkspaceHost = new();
    private readonly FriendsSidebarPanel _sharedFriendsSidebar = new();
    private readonly DialogCoordinator? _dialogCoordinator;
    private EventWaitHandle? _showWindowEvent;
    private bool _forceExit;
    private bool _isClosed;
    private int _shutdownDispatched;
    private int _wakeDisposed;

    // Parameterless constructor for Avalonia XAML loader / headless rendering
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainViewModel vm, DesktopConfigStore configStore, PluginProcessManager pluginManager)
    {
        InitializeComponent();
        _vm = vm;
        _configStore = configStore;
        _pluginManager = pluginManager;
        _boundsPath = Path.Combine(configStore.DataDirectory, "window-bounds.json");

        DataContext = vm;
        Icon = App.LoadTrayWindowIcon();
        _dialogCoordinator = new DialogCoordinator(this, vm);
        vm.DialogHost = _dialogCoordinator;

        vm.RequestOpenConnectionDialog += () => Dispatcher.UIThread.Post(OpenConnectionDialog);
        vm.RequestOpenVrcLoginDialog += () => Dispatcher.UIThread.Post(OpenVrcLoginDialog);
        vm.RequestOpenCustomNavDialog += () => Dispatcher.UIThread.Post(OpenCustomNavDialog);
        vm.RequestOpenUserDetail += friend => Dispatcher.UIThread.Post(() => OpenUserDetailDialog(friend));
        WindowsDwmHelper.AttachSquareChrome(
            this,
            () => DesktopThemeManager.ResolvePalette(vm.ThemeMode, vm.ThemeColor, vm.ThemeBrightness).IsDark);
        vm.ShellModeChanged += () =>
        {
            if (Dispatcher.UIThread.CheckAccess()) AttachSingleInstanceShellViews();
            else Dispatcher.UIThread.Post(AttachSingleInstanceShellViews);
        };

        AttachSingleInstanceShellViews();
        RestoreWindowBounds();
        StartSingleInstanceWakeWatcher();

        SizeChanged += (_, e) => vm.UpdateTopBarPriorityLayout(e.NewSize.Width);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowOuterBorder != null)
            {
                WindowOuterBorder.BorderThickness = WindowState == WindowState.Maximized
                    ? new Thickness(0)
                    : new Thickness(1);
            }
        };
        Opened += async (_, _) =>
        {
            try
            {
                if (WindowOuterBorder != null)
                {
                    WindowOuterBorder.BorderThickness = WindowState == WindowState.Maximized
                        ? new Thickness(0)
                        : new Thickness(1);
                }
                vm.UpdateTopBarPriorityLayout(Bounds.Width > 0 ? Bounds.Width : Width);
                await vm.InitializeAsync();
            }
            catch (Exception ex)
            {
                vm.HandleCloudOrGeneralError(ex);
            }
        };
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        KeyDown += OnWindowKeyDown;
    }

    public void AttachSingleInstanceShellViews()
    {
        if (_vm == null) return;
        ContentControl targetWs = _vm.IsLookbookShell
            ? LookbookWorkspaceSlot
            : _vm.IsArchiveShell
                ? ArchiveWorkspaceSlot
                : ClassicWorkspaceSlot;
        ContentControl targetFriends = _vm.IsLookbookShell
            ? LookbookSalonSlot
            : _vm.IsArchiveShell
                ? ArchiveFriendsSlot
                : ClassicFriendsSlot;

        if (!ReferenceEquals(targetWs.Content, _sharedWorkspaceHost))
        {
            if (ClassicWorkspaceSlot != targetWs && ReferenceEquals(ClassicWorkspaceSlot.Content, _sharedWorkspaceHost)) ClassicWorkspaceSlot.Content = null;
            if (LookbookWorkspaceSlot != targetWs && ReferenceEquals(LookbookWorkspaceSlot.Content, _sharedWorkspaceHost)) LookbookWorkspaceSlot.Content = null;
            if (ArchiveWorkspaceSlot != targetWs && ReferenceEquals(ArchiveWorkspaceSlot.Content, _sharedWorkspaceHost)) ArchiveWorkspaceSlot.Content = null;
            targetWs.Content = _sharedWorkspaceHost;
        }

        if (!ReferenceEquals(targetFriends.Content, _sharedFriendsSidebar))
        {
            if (ClassicFriendsSlot != targetFriends && ReferenceEquals(ClassicFriendsSlot.Content, _sharedFriendsSidebar)) ClassicFriendsSlot.Content = null;
            if (LookbookSalonSlot != targetFriends && ReferenceEquals(LookbookSalonSlot.Content, _sharedFriendsSidebar)) LookbookSalonSlot.Content = null;
            if (ArchiveFriendsSlot != targetFriends && ReferenceEquals(ArchiveFriendsSlot.Content, _sharedFriendsSidebar)) ArchiveFriendsSlot.Content = null;
            targetFriends.Content = _sharedFriendsSidebar;
        }
    }

    public void RequestForceExit() => _forceExit = true;

    public void RequestExitAndClose()
    {
        _forceExit = true;
        if (!_isClosed)
        {
            Close();
        }
        else if (Interlocked.Exchange(ref _shutdownDispatched, 1) == 0 &&
                 Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            Dispatcher.UIThread.Post(() => desktop.Shutdown(0));
        }
    }

    public void ShowAndActivate()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        });
    }

    public void OpenConnectionDialog() => _ = OpenConnectionDialogAsync();

    public async Task OpenConnectionDialogAsync()
    {
        if (_vm == null || _vm.IsCloudGateView) return;
        try
        {
            var dlg = new ConnectionDialog(_vm);
            await dlg.ShowDialog(this);
        }
        catch (Exception ex) { _vm.HandleCloudOrGeneralError(ex); }
    }

    public void OpenVrcLoginDialog() => _ = OpenVrcLoginDialogAsync();

    public async Task OpenVrcLoginDialogAsync()
    {
        if (_vm == null || !_vm.IsMainWorkspaceReady) return;
        try
        {
            var dlg = new VrcLoginDialog(_vm);
            await dlg.ShowDialog(this);
        }
        catch (Exception ex) { _vm.HandleCloudOrGeneralError(ex); }
    }

    public void OpenUserDetailDialog(FriendItem friend) => _ = OpenUserDetailDialogAsync(friend);

    public async Task OpenUserDetailDialogAsync(FriendItem friend)
    {
        if (_vm == null || !_vm.IsMainWorkspaceReady) return;
        try
        {
            if (_dialogCoordinator != null)
            {
                await _dialogCoordinator.OpenUserAsync(friend, resetStack: false);
                return;
            }
            var dlg = new UserDetailDialog(_vm, friend);
            await dlg.ShowDialog(this);
        }
        catch (Exception ex) { _vm.HandleCloudOrGeneralError(ex); }
    }

    public void OpenCustomNavDialog() => _ = OpenCustomNavDialogAsync();

    public async Task OpenCustomNavDialogAsync()
    {
        if (_vm == null || !_vm.IsMainWorkspaceReady) return;
        try
        {
            var dlg = new CustomNavDialog(_vm);
            await dlg.ShowDialog(this);
        }
        catch (Exception ex) { _vm.HandleCloudOrGeneralError(ex); }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }
        BeginMoveDrag(e);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindowClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnQuickSearchTitleClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        try { await _vm.SelectNavAsync("search"); }
        catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnGoHomeClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        try { await _vm.SelectNavAsync("feed"); }
        catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnNavModelClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Button btn && btn.Tag is NavItemModel item)
        {
            try { await _vm.SelectNavItemAsync(item); }
            catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnNavFlyoutChildClick(object? sender, RoutedEventArgs e)
    {
        CloseEnclosingFlyout(sender);
        if (_vm != null && sender is Button btn && btn.Tag is NavItemModel item)
        {
            try { await _vm.SelectNavItemAsync(item); }
            catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnManageSettingsClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        if (_vm == null || !_vm.IsMainWorkspaceReady) return;
        try { await _vm.SelectNavAsync("settings"); }
        catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnManageCustomNavClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        OpenCustomNavDialog();
    }

    private async void OnManageLogoutClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        if (_vm == null) return;
        try { await _vm.LogoutVrchatAsync(); }
        catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnTableDensityClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        if (_vm != null && sender is Button btn && btn.Tag is string density)
        {
            _vm.SetTableDensity(density);
        }
    }

    private void OnOpenCurrentUserProfileClick(object? sender, RoutedEventArgs e)
    {
        _vm?.OpenCurrentUserDetail();
    }

    private void OnManageCloudLinkClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        OpenConnectionDialog();
    }

    private void OnManageVrcLoginClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        OpenVrcLoginDialog();
    }

    private void OnOpenSupportUrlClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        if (sender is Button btn && btn.Tag is string target)
        {
            string url = target switch
            {
                "wiki" => "https://github.com/vrcx-team/VRCX/wiki",
                "github" => "https://github.com/nuomew/VRCX-Worker",
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(url))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }
                catch { /* ignore launch failure in headless/sandbox environments */ }
            }
        }
    }

    private void OnThemeModeClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        if (_vm != null && sender is Button btn && btn.Tag is string mode)
        {
            _vm.ThemeMode = mode;
        }
    }

    private void OnThemeColorClick(object? sender, RoutedEventArgs e)
    {
        CloseAllOpenMenus(sender);
        if (_vm != null && sender is Button btn && btn.Tag is string color)
        {
            _vm.ThemeColor = color;
        }
    }

    private Button? _activeSubmenuTrigger;

    private void OnSubmenuTriggerPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Button trigger) return;
        if (_activeSubmenuTrigger != null && !ReferenceEquals(_activeSubmenuTrigger, trigger))
        {
            try { FlyoutBase.GetAttachedFlyout(_activeSubmenuTrigger)?.Hide(); } catch { /* ignore */ }
        }
        _activeSubmenuTrigger = trigger;
        try { FlyoutBase.GetAttachedFlyout(trigger)?.ShowAt(trigger); } catch { /* ignore */ }
    }

    private void CloseAllOpenMenus(object? sender)
    {
        CloseEnclosingFlyout(sender);
        if (_activeSubmenuTrigger != null)
        {
            try { FlyoutBase.GetAttachedFlyout(_activeSubmenuTrigger)?.Hide(); } catch { /* ignore */ }
            _activeSubmenuTrigger = null;
        }
        foreach (Button rootBtn in new[]
        {
            this.FindControl<Button>("ClassicManageBtn"),
            this.FindControl<Button>("ClassicCollapsedManageBtn"),
            this.FindControl<Button>("LookbookManageBtn"),
            this.FindControl<Button>("ArchiveManageBtn")
        }.Where(b => b != null)!)
        {
            try { FlyoutBase.GetAttachedFlyout(rootBtn)?.Hide(); } catch { /* ignore */ }
        }
    }

    private static void CloseEnclosingFlyout(object? sender)
    {
        if (sender is Visual visual)
        {
            var popup = visual.FindAncestorOfType<Popup>();
            if (popup != null)
            {
                popup.IsOpen = false;
            }
        }
    }

    private void OnStripFriendClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FriendItem f)
        {
            if (_vm != null) _vm.OpenUserDetail(f);
            else OpenUserDetailDialog(f);
        }
    }

    private void OnLookbookSalonBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm != null) _vm.IsLookbookSalonOpen = false;
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null || !_vm.IsMainWorkspaceReady) return;
        if (e.KeyModifiers == KeyModifiers.Control && (e.Key == Key.K || e.Key == Key.D))
        {
            e.Handled = true;
            try { await _vm.SelectNavAsync("search"); }
            catch (Exception ex) { _vm.HandleCloudOrGeneralError(ex); }
        }
    }

    private void RestoreWindowBounds()
    {
        try
        {
            if (string.IsNullOrEmpty(_boundsPath) || !File.Exists(_boundsPath)) return;
            var saved = JsonConvert.DeserializeObject<WindowBoundsRecord>(File.ReadAllText(_boundsPath));
            if (saved == null || saved.Width < MinWidth || saved.Height < MinHeight) return;

            Width = saved.Width;
            Height = saved.Height;
            var pos = new PixelPoint(saved.X, saved.Y);
            bool valid = false;
            if (Screens != null)
            {
                foreach (var sc in Screens.All)
                {
                    if (sc.WorkingArea.Contains(pos))
                    {
                        valid = true;
                        break;
                    }
                }
            }
            if (valid)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = pos;
            }
            if (saved.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        catch { /* ignore invalid persisted bounds */ }
    }

    private void PersistWindowBounds()
    {
        try
        {
            if (string.IsNullOrEmpty(_boundsPath)) return;
            var payload = new WindowBoundsRecord
            {
                X = Position.X,
                Y = Position.Y,
                Width = Math.Max(MinWidth, Width),
                Height = Math.Max(MinHeight, Height),
                Maximized = WindowState == WindowState.Maximized
            };
            string tmp = $"{_boundsPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(payload));
            File.Move(tmp, _boundsPath, overwrite: true);
        }
        catch { /* ignore */ }
    }

    private void StartSingleInstanceWakeWatcher()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DesktopConfigStore.DesktopShowWindowEventName);
            _showWindowEvent = showEvent;
            CancellationToken token = _wakeCts.Token;
            _ = Task.Run(() =>
            {
                try
                {
                    WaitHandle[] handles = { showEvent, token.WaitHandle };
                    while (!token.IsCancellationRequested)
                    {
                        if (WaitHandle.WaitAny(handles) == 0)
                        {
                            ShowAndActivate();
                        }
                        else
                        {
                            break;
                        }
                    }
                }
                catch { /* ignore handle teardown races on exit */ }
                finally
                {
                    try { showEvent.Dispose(); } catch { /* ignore */ }
                    Interlocked.CompareExchange(ref _showWindowEvent, null, showEvent);
                }
            });
        }
        catch { /* ignore */ }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        PersistWindowBounds();

        // Respect tray-minimize setting unless explicitly exiting (e.g. tray "Exit" or OS shutdown).
        if (!_forceExit &&
            e.CloseReason != WindowCloseReason.OSShutdown &&
            e.CloseReason != WindowCloseReason.ApplicationShutdown &&
            _configStore != null)
        {
            DesktopConfig cfg = _configStore.LoadConfig();
            if (cfg.MinimizeToTrayOnClose)
            {
                e.Cancel = true;
                Hide();
                return;
            }
        }

        // Never call desktop.Shutdown() synchronously inside WM_CLOSE / Closing (causes Avalonia re-entrant deadlock).
        // Let the window close naturally and dispatch desktop.Shutdown(0) cleanly from OnWindowClosed.
        try { _wakeCts.Cancel(); } catch { /* ignore */ }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        if (Interlocked.Exchange(ref _wakeDisposed, 1) == 0)
        {
            try { _wakeCts.Cancel(); } catch { /* ignore */ }
            try { _wakeCts.Dispose(); } catch { /* ignore */ }
        }

        if (Interlocked.Exchange(ref _shutdownDispatched, 1) == 0 &&
            Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            Dispatcher.UIThread.Post(() => desktop.Shutdown(0), DispatcherPriority.Background);
        }
    }
}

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
            if (e.Property == WindowStateProperty)
            {
                if (WindowOuterBorder != null)
                {
                    WindowOuterBorder.BorderThickness = WindowState == WindowState.Maximized
                        ? new Thickness(0)
                        : new Thickness(1);
                }
                if (WindowState == WindowState.Minimized)
                {
                    vm.SetWindowBackgroundSuspended(true);
                }
                else if (IsVisible)
                {
                    vm.SetWindowBackgroundSuspended(false);
                }
            }
            else if (e.Property == IsVisibleProperty)
            {
                if (!IsVisible)
                {
                    vm.SetWindowBackgroundSuspended(true);
                }
                else if (WindowState != WindowState.Minimized)
                {
                    vm.SetWindowBackgroundSuspended(false);
                }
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
            _vm?.SetWindowBackgroundSuspended(false);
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
        _vm?.CloseOverlayMenus();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }
        BeginMoveDrag(e);
    }

    private void OnChromeBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _vm?.CloseOverlayMenus();
    }

    private void OnTopBarNavHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_vm != null && e.NewSize.Width >= 120)
        {
            _vm.UpdateTopBarNavHostWidth(e.NewSize.Width);
        }
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindowClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnQuickSearchTitleClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.CloseOverlayMenus();
        try { await _vm.SelectNavAsync("search"); }
        catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnGoHomeClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.CloseOverlayMenus();
        try { await _vm.SelectNavAsync("feed"); }
        catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnNavModelClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Button btn && btn.Tag is NavItemModel item)
        {
            _vm.CloseOverlayMenus();
            try { await _vm.SelectNavItemAsync(item); }
            catch (Exception ex) { _vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnNavFlyoutChildClick(object? sender, RoutedEventArgs e)
    {
        CloseEnclosingFlyout(sender);
        _vm?.CloseOverlayMenus();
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
        if (_vm != null && sender is Button btn && btn.Tag is string color)
        {
            _vm.ThemeColor = color;
            // Keep the editorial theme menu open so the user can preview accent palettes & brightness live without drift;
            // close Classic nested theme submenu on pick to match Web dropdown semantics.
            if (!_vm.IsEditorialThemeOverlayOpen)
            {
                CloseAllOpenMenus(sender);
            }
        }
    }

    private void OnToggleOverlayMenuClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Button btn && btn.Tag is string key)
        {
            _vm.ToggleOverlayMenu(key);
        }
    }

    private void OnOverlaySubmenuTriggerEntered(object? sender, PointerEventArgs e)
    {
        if (_vm != null && sender is Button btn && btn.Tag is string sub)
        {
            _vm.SetOverlaySubmenu(sub);
        }
    }

    private void OnOverlayMenuNonSubmenuEntered(object? sender, PointerEventArgs e)
    {
        _vm?.SetOverlaySubmenu(string.Empty);
    }

    private void OnOverlaySubmenuTriggerClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Button btn && btn.Tag is string sub)
        {
            string next = string.Equals(_vm.ActiveOverlaySubmenu, sub, StringComparison.Ordinal) ? string.Empty : sub;
            _vm.SetOverlaySubmenu(next);
        }
    }

    private void OnOverlayMenuBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm == null) return;
        Point clickInWindow = e.GetPosition(this);
        // Support instant one-click switching when clicking an adjacent overlay trigger button
        string? switchedTarget = HitTestOverlayTriggerKey(clickInWindow);
        if (!string.IsNullOrEmpty(switchedTarget))
        {
            _vm.ToggleOverlayMenu(switchedTarget);
            e.Handled = true;
            return;
        }
        _vm.CloseOverlayMenus();
        e.Handled = true;
    }

    private string? HitTestOverlayTriggerKey(Point pointInWindow)
    {
        (string ControlName, string MenuKey)[] triggers =
        {
            ("ClassicHelpBtn", "classic_help"),
            ("ClassicManageBtn", "classic_manage"),
            ("ClassicCollapsedHelpBtn", "classic_help"),
            ("ClassicCollapsedManageBtn", "classic_manage"),
            ("LookbookThemeBtn", "editorial_theme"),
            ("LookbookManageBtn", "editorial_manage"),
            ("ArchiveThemeBtn", "editorial_theme"),
            ("ArchiveManageBtn", "editorial_manage")
        };
        foreach (var (name, key) in triggers)
        {
            Button? btn = this.FindControl<Button>(name);
            if (btn == null || !btn.IsEffectivelyVisible || btn.Bounds.Width <= 0 || btn.Bounds.Height <= 0) continue;
            Point? topLeft = btn.TranslatePoint(new Point(0, 0), this);
            if (!topLeft.HasValue) continue;
            var rect = new Rect(topLeft.Value, btn.Bounds.Size);
            if (rect.Contains(pointInWindow))
            {
                return key;
            }
        }
        return null;
    }

    private void CloseAllOpenMenus(object? sender)
    {
        CloseEnclosingFlyout(sender);
        _vm?.CloseOverlayMenus();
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
        if (e.Key == Key.Escape)
        {
            if (_vm.HasActiveOverlayMenu)
            {
                _vm.CloseOverlayMenus();
                e.Handled = true;
                return;
            }
            if (_vm.IsLookbookSalonOpen)
            {
                _vm.IsLookbookSalonOpen = false;
                e.Handled = true;
                return;
            }
        }
        if (e.KeyModifiers == KeyModifiers.Control && (e.Key == Key.K || e.Key == Key.D))
        {
            _vm.CloseOverlayMenus();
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
        _vm?.CommitPendingNumericSettings();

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
                _vm?.ClearSensitiveSecurityState();
                _vm?.SetWindowBackgroundSuspended(true);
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

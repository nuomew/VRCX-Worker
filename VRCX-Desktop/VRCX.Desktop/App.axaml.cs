using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views;

namespace VRCX.Desktop;

public sealed partial class App : Application
{
    private DesktopConfigStore? _configStore;
    private PluginProcessManager? _pluginManager;
    private LocalVrcDirectClient? _vrcDirect;
    private DesktopNativeEngine? _nativeEngine;
    private CloudWorkerClient? _cloudClient;
    private ImageCacheService? _imageCache;
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private TrayIcon? _trayIcon;
    private int _exitCleanedUp;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _configStore = new DesktopConfigStore(Program.CustomDataDir);
            DesktopConfig initialCfg = _configStore.LoadConfig();

            DesktopThemeManager.ApplyToApplication(this, initialCfg.ThemeMode, initialCfg.ThemeColor, initialCfg.ThemeBrightness);
            DesktopThemeManager.ApplyTableDensity(this, initialCfg.TableDensity);

            _pluginManager = new PluginProcessManager(_configStore);
            _vrcDirect = new LocalVrcDirectClient(_configStore);
            _nativeEngine = new DesktopNativeEngine(_configStore);
            _cloudClient = new CloudWorkerClient(_configStore, _vrcDirect);
            _imageCache = new ImageCacheService(_configStore);
            _imageCache.SetCloudRelayImageFetcher((cfg, url, ct) => _cloudClient.FetchImageBytesViaRelayAsync(cfg, url, ct));
            _imageCache.SetLocalDirectImageFetcher((cfg, url, ct) => _vrcDirect.TryFetchDirectImageBytesAsync(cfg, url, ct));

            var locale = new DesktopLocaleService(initialCfg.ResolveEffectiveLanguage());
            _mainViewModel = new MainViewModel(
                _configStore,
                _pluginManager,
                _cloudClient,
                _nativeEngine,
                _imageCache,
                locale);

            _mainWindow = new MainWindow(_mainViewModel, _configStore, _pluginManager);
            desktop.MainWindow = _mainWindow;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            SetupNativeTrayIcon(locale, desktop);

            desktop.Exit += (_, _) =>
            {
                if (Interlocked.Exchange(ref _exitCleanedUp, 1) != 0)
                {
                    return;
                }

                // Immediately detach tray icon and stop all UI DispatcherTimers so the UI thread never hangs.
                try
                {
                    if (_trayIcon != null)
                    {
                        _trayIcon.IsVisible = false;
                        _trayIcon.Dispose();
                        _trayIcon = null;
                    }
                }
                catch { /* ignore */ }

                try { _mainViewModel?.Dispose(); } catch { /* ignore */ }

                // Offload plugin/IPC/Discord cleanup with a hard 600ms ceiling so process shutdown is instantaneous.
                var configStore = _configStore;
                var pluginManager = _pluginManager;
                var imageCache = _imageCache;
                var cloudClient = _cloudClient;
                var nativeEngine = _nativeEngine;
                var vrcDirect = _vrcDirect;
                try
                {
                    Task.Run(() =>
                    {
                        try
                        {
                            if (configStore != null && pluginManager != null)
                            {
                                pluginManager.OnDesktopClosing(configStore.LoadConfig());
                            }
                        }
                        catch { /* ignore */ }
                        try { nativeEngine?.Dispose(); } catch { /* ignore */ }
                        try { imageCache?.Dispose(); } catch { /* ignore */ }
                        try { cloudClient?.Dispose(); } catch { /* ignore */ }
                        try { vrcDirect?.Dispose(); } catch { /* ignore */ }
                    }).Wait(600);
                }
                catch { /* ignore */ }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupNativeTrayIcon(DesktopLocaleService locale, IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            var menu = new NativeMenu();

            var showItem = new NativeMenuItem(locale["tray.show"]);
            showItem.Click += (_, _) => _mainWindow?.ShowAndActivate();
            menu.Add(showItem);

            var settingsItem = new NativeMenuItem(locale["tray.settings"]);
            settingsItem.Click += (_, _) =>
            {
                _mainWindow?.ShowAndActivate();
                if (_mainViewModel != null && _mainViewModel.IsMainWorkspaceReady)
                {
                    _mainWindow?.OpenConnectionDialog();
                }
            };
            menu.Add(settingsItem);

            var syncNowItem = new NativeMenuItem(locale["tray.sync_now"]);
            syncNowItem.Click += (_, _) =>
            {
                if (_mainViewModel != null && _mainViewModel.IsMainWorkspaceReady)
                {
                    _mainViewModel.TriggerParallelSyncNowCommand.Execute(null);
                }
            };
            menu.Add(syncNowItem);

            menu.Add(new NativeMenuItemSeparator());

            var modeOpen = new NativeMenuItem(locale["tray.mode_open"]);
            modeOpen.Click += (_, _) =>
            {
                if (_mainViewModel != null && _mainViewModel.IsMainWorkspaceReady)
                {
                    _mainViewModel.SetSyncMode(DesktopSyncModes.OnOpen);
                }
                else
                {
                    _mainWindow?.ShowAndActivate();
                }
            };
            menu.Add(modeOpen);

            var modeBg = new NativeMenuItem(locale["tray.mode_bg"]);
            modeBg.Click += (_, _) =>
            {
                if (_mainViewModel != null && _mainViewModel.IsMainWorkspaceReady)
                {
                    _mainViewModel.SetSyncMode(DesktopSyncModes.BackgroundAutoStart);
                }
                else
                {
                    _mainWindow?.ShowAndActivate();
                }
            };
            menu.Add(modeBg);

            menu.Add(new NativeMenuItemSeparator());

            var openPhotos = new NativeMenuItem(locale["tray.open_photos"]);
            openPhotos.Click += (_, _) =>
            {
                if (_mainViewModel != null && _mainViewModel.IsMainWorkspaceReady)
                {
                    _nativeEngine?.OpenLocalFolder("vrchat_photos");
                }
                else
                {
                    _mainWindow?.ShowAndActivate();
                }
            };
            menu.Add(openPhotos);

            var openLogs = new NativeMenuItem(locale["tray.open_logs"]);
            openLogs.Click += (_, _) =>
            {
                if (_mainViewModel != null && _mainViewModel.IsMainWorkspaceReady)
                {
                    _nativeEngine?.OpenLocalFolder("vrchat_logs");
                }
                else
                {
                    _mainWindow?.ShowAndActivate();
                }
            };
            menu.Add(openLogs);

            var openData = new NativeMenuItem(locale["tray.open_data"]);
            openData.Click += (_, _) =>
            {
                if (_mainViewModel != null && _mainViewModel.IsMainWorkspaceReady)
                {
                    _nativeEngine?.OpenLocalFolder("vrcx_data");
                }
                else
                {
                    _mainWindow?.ShowAndActivate();
                }
            };
            menu.Add(openData);

            menu.Add(new NativeMenuItemSeparator());

            var exitItem = new NativeMenuItem(locale["tray.exit"]);
            exitItem.Click += (_, _) =>
            {
                if (_mainWindow != null)
                {
                    _mainWindow.RequestExitAndClose();
                }
                else
                {
                    desktop.Shutdown(0);
                }
            };
            menu.Add(exitItem);

            WindowIcon? icon = LoadTrayWindowIcon();
            _trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = locale["app.title"],
                Menu = menu,
                IsVisible = true
            };
            _trayIcon.Clicked += (_, _) => _mainWindow?.ShowAndActivate();

            var icons = new TrayIcons { _trayIcon };
            TrayIcon.SetIcons(this, icons);
        }
        catch
        {
            // Headless or restricted tray environments ignore safely
        }
    }

    public static WindowIcon? LoadTrayWindowIcon()
    {
        try
        {
            using Stream s = AssetLoader.Open(new Uri("avares://VRCX.Desktop/Assets/VRCX.ico"));
            return new WindowIcon(s);
        }
        catch
        {
            string diskIco = Path.Combine(AppContext.BaseDirectory, "VRCX.ico");
            if (File.Exists(diskIco))
            {
                try { return new WindowIcon(diskIco); } catch { /* ignore */ }
            }
            return null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Agent.Platform;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.Views.Icons;

namespace VRCX.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly DesktopConfigStore _configStore;
    private readonly PluginProcessManager _pluginManager;
    private readonly CloudWorkerClient _cloud;
    private readonly DesktopNativeEngine _nativeEngine;
    private readonly ImageCacheService _imageCache;
    private readonly DesktopLocaleService _locale;
    private readonly DateTimeOffset _sessionStartUtc = DateTimeOffset.UtcNow;
    private readonly CancellationTokenSource _lifeCts = new();
    private readonly object _configSaveLock = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _probeTimer;
    private readonly DispatcherTimer _rssTimer;
    private readonly Action<string> _cloudUnauthorizedHandler;
    private readonly EventHandler _clockTickHandler;
    private readonly EventHandler _probeTickHandler;
    private readonly EventHandler _rssTickHandler;
    private readonly NotifyCollectionChangedEventHandler _notificationsChangedHandler;
    private readonly NotifyCollectionChangedEventHandler _emergencyTokensChangedHandler;
    private bool _isWindowBackgroundSuspended;
    private CancellationTokenSource? _backgroundTrimCts;
    private DateTime _lastPluginStatusWriteUtc = DateTime.MinValue;
    private SyncPluginRuntimeStatus _cachedPluginStatus = new();
    private long _lastObservedPluginTotalUploadedEvents = -1;
    private string _lastObservedPluginGameLogUploadAt = string.Empty;
    private string? _lastObservedCloudGameLogWatermark;
    private int _silentGameLogRefreshInFlight;
    private int _pendingForceGameLogRefresh;
    private int _pendingResumeGameLogRefresh;
    private DateTimeOffset _lastSilentGameLogDateProbeUtc = DateTimeOffset.MinValue;
    private bool _discordHasBeenActivated;
    private string _lastDiscordPayloadFingerprint = string.Empty;

    public bool IsWindowBackgroundSuspended => _isWindowBackgroundSuspended;
    internal bool IsClockTimerRunning => _clockTimer.IsEnabled;
    internal TimeSpan ProbeTimerInterval => _probeTimer.Interval;

    private DesktopConfig _config;
    private bool _isHydratingConfig;
    private int _probeInFlight;
    private int _disposed;
    private int _unauthorizedHandlingFlag;
    private double _lastWindowWidth = 1380;
    private CancellationTokenSource? _brightnessSaveCts;
    private string _lastFriendsDigest = string.Empty;
    private string _lastRssSyncedAt = string.Empty;
    private long _totalUptimeBaseSeconds;
    private DateTimeOffset _totalUptimeSyncedAt = DateTimeOffset.MinValue;
    private Dictionary<string, string> _userMemos = new(StringComparer.OrdinalIgnoreCase);

    public DesktopLocaleService L => _locale;
    public DesktopConfigStore ConfigStore => _configStore;
    public PluginProcessManager PluginManager => _pluginManager;
    public CloudWorkerClient Cloud => _cloud;
    public DesktopNativeEngine NativeEngine => _nativeEngine;
    public ImageCacheService ImageCache => _imageCache;
    public DesktopConfig CurrentConfig => _config;

    public IDialogNavigationHost? DialogHost { get; set; }

    public event Action? RequestOpenConnectionDialog;
    public event Action? RequestOpenVrcLoginDialog;
    public event Action<FriendItem>? RequestOpenUserDetail;
    public event Action<bool>? ThemeDarkModeChanged;
    public event Action? ShellModeChanged;

    // --- Shell & Navigation (1:1 Web navLayoutDefaults.js folder hierarchy) ---
    public ObservableCollection<NavItemModel> NavItems { get; } = new();
    public ObservableCollection<NavItemModel> TopBarNavItems { get; } = new();
    public ObservableCollection<NavItemModel> PrimaryTopNavItems { get; } = new();
    public ObservableCollection<NavItemModel> OverflowTopNavItems { get; } = new();
    public bool HasOverflowTopNavItems => OverflowTopNavItems.Count > 0;
    public bool HasActiveOverflowTopNav => OverflowTopNavItems.Any(x => x.IsActive || x.HasActiveChild);
    private double _lastMeasuredTopBarNavHostWidth;
    public ObservableCollection<ActiveGroupInstanceItem> ActiveGroupInstances { get; } = new();
    public int ActiveGroupInstancesCount => ActiveGroupInstances.Count;
    public bool HasActiveGroupInstances => ActiveGroupInstances.Count > 0;

    [ObservableProperty] private string _activeNavKey = "feed";
    [ObservableProperty] private string _activeNavEntryKey = "feed";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClassicSidebarWidth))]
    [NotifyPropertyChangedFor(nameof(CollapseMenuLabel))]
    [NotifyPropertyChangedFor(nameof(ClassicHelpOverlayMargin))]
    [NotifyPropertyChangedFor(nameof(ClassicManageOverlayMargin))]
    private bool _isSidebarCollapsed;
    [ObservableProperty] private bool _isFriendsSidebarOpen = true;
    [ObservableProperty] private bool _isEditorialAuxiliaryOpen = true;
    [ObservableProperty] private bool _isLookbookSalonOpen;

    // --- Fixed In-Window Overlay Menus (Zero Win32 Flyout Drift / Overlap; strictly gated by IsMainWorkspaceReady) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveOverlayMenu))]
    [NotifyPropertyChangedFor(nameof(IsClassicHelpOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicManageOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialThemeOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialManageOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicThemeSubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialHelpSubmenuOpen))]
    private string _activeOverlayMenu = string.Empty; // "" | "classic_help" | "classic_manage" | "editorial_theme" | "editorial_manage"

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClassicThemeSubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialHelpSubmenuOpen))]
    private string _activeOverlaySubmenu = string.Empty; // "" | "theme" | "density" | "help"

    public bool HasActiveOverlayMenu => IsMainWorkspaceReady && !string.IsNullOrEmpty(ActiveOverlayMenu);
    public bool IsClassicHelpOverlayOpen => IsMainWorkspaceReady && string.Equals(ActiveOverlayMenu, "classic_help", StringComparison.Ordinal);
    public bool IsClassicManageOverlayOpen => IsMainWorkspaceReady && string.Equals(ActiveOverlayMenu, "classic_manage", StringComparison.Ordinal);
    public bool IsEditorialThemeOverlayOpen => IsMainWorkspaceReady && string.Equals(ActiveOverlayMenu, "editorial_theme", StringComparison.Ordinal);
    public bool IsEditorialManageOverlayOpen => IsMainWorkspaceReady && string.Equals(ActiveOverlayMenu, "editorial_manage", StringComparison.Ordinal);
    public bool IsClassicThemeSubmenuOpen => IsClassicManageOverlayOpen && string.Equals(ActiveOverlaySubmenu, "theme", StringComparison.Ordinal);
    public bool IsClassicDensitySubmenuOpen => IsClassicManageOverlayOpen && string.Equals(ActiveOverlaySubmenu, "density", StringComparison.Ordinal);
    public bool IsEditorialDensitySubmenuOpen => IsEditorialManageOverlayOpen && string.Equals(ActiveOverlaySubmenu, "density", StringComparison.Ordinal);
    public bool IsEditorialHelpSubmenuOpen => IsEditorialManageOverlayOpen && string.Equals(ActiveOverlaySubmenu, "help", StringComparison.Ordinal);
    public Thickness ClassicHelpOverlayMargin => new(ClassicSidebarWidth + 8, 0, 0, 44);
    public Thickness ClassicManageOverlayMargin => new(ClassicSidebarWidth + 8, 0, 0, 10);

    public void ToggleOverlayMenu(string? menuKey)
    {
        if (!IsMainWorkspaceReady)
        {
            CloseOverlayMenus();
            return;
        }
        string target = (menuKey ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(target) || string.Equals(ActiveOverlayMenu, target, StringComparison.Ordinal))
        {
            CloseOverlayMenus();
            return;
        }
        ActiveOverlaySubmenu = string.Empty;
        ActiveOverlayMenu = target;
    }

    public void SetOverlaySubmenu(string? submenuKey)
    {
        if (!IsMainWorkspaceReady)
        {
            CloseOverlayMenus();
            return;
        }
        ActiveOverlaySubmenu = (submenuKey ?? string.Empty).Trim();
    }

    public void CloseOverlayMenus()
    {
        ActiveOverlaySubmenu = string.Empty;
        ActiveOverlayMenu = string.Empty;
    }
    [ObservableProperty] private bool _sidebarSplitFavoriteFriends = true;
    [ObservableProperty] private bool _sidebarGroupByInstance = true;
    [ObservableProperty] private bool _sidebarShowOfflineFriends = true;
    [ObservableProperty] private bool _notifyDesktopEnabled = true;
    [ObservableProperty] private bool _notifyFriendOnline = true;
    [ObservableProperty] private bool _notifyFriendRequests = true;
    [ObservableProperty] private bool _notifySoundEnabled = true;
    [ObservableProperty] private string _oscTranslationProvider = "workers-ai";
    [ObservableProperty] private bool _use24HourClock = true;
    [ObservableProperty] private bool _discordHidePrivateWorld;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VrcServerStatusColorHex))]
    [NotifyPropertyChangedFor(nameof(VrcServerShortText))]
    private bool _vrcServerHealthy = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VrcServerShortText))]
    private string _vrcServerStatusText = "服务器正常";
    public string VrcServerStatusColorHex => VrcServerHealthy ? "#22C55E" : "#F59E0B";
    public string VrcServerShortText => VrcServerHealthy ? "畅通" : "波动";
    public string AppVersionDisplay { get; } = ResolveAssemblyVersion();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarFriendsTab))]
    [NotifyPropertyChangedFor(nameof(IsSidebarGroupsTab))]
    private string _sidebarActiveTab = "friends";
    public bool IsSidebarFriendsTab => string.Equals(SidebarActiveTab, "friends", StringComparison.OrdinalIgnoreCase);
    public bool IsSidebarGroupsTab => string.Equals(SidebarActiveTab, "groups", StringComparison.OrdinalIgnoreCase);
    public string LookbookIssueLabel => $"VOL.{DateTime.Now:MM} · ISSUE {DateTime.Now:dd}";
    public string CurrentUserDisplayName => CurrentUser?.DisplayName ?? "VRChat";
    public string CurrentUserTrustColorHex => CurrentUser?.TrustColorHex ?? "#CCCCCC";
    public string CurrentUserStatusColorHex => CurrentUser != null
        ? FriendItem.ResolveStatusColor(CurrentUser.Status, isOnline: true, isActiveWeb: false)
        : "#2ED319";
    public string CurrentUserStatusText => string.IsNullOrWhiteSpace(CurrentUser?.StatusDescription)
        ? FriendItem.ResolveStatusLabelZh(CurrentUser?.Status)
        : CurrentUser!.StatusDescription;
    [ObservableProperty] private string _themeMode = "dark";
    [ObservableProperty] private string _themeColor = "default";
    [ObservableProperty] private int _themeBrightness = 100;
    [ObservableProperty] private string _selectedLanguage = "zh-CN";

    public double ClassicSidebarWidth => IsSidebarCollapsed ? 54.0 : 212.0;
    public bool IsLookbookShell => string.Equals(ThemeMode, "lookbook", StringComparison.OrdinalIgnoreCase);
    public bool IsArchiveShell => string.Equals(ThemeMode, "archive", StringComparison.OrdinalIgnoreCase);
    public bool IsClassicShell => !IsLookbookShell && !IsArchiveShell;

    // On-demand shell projections: hidden theme shells bind empty arrays so Classic/Dark never builds 3x duplicate friend visual trees.
    public IEnumerable<FriendItem> LookbookFavoriteOnlineFriends =>
        IsLookbookShell && IsEditorialAuxiliaryOpen ? FavoriteOnlineFriends : Array.Empty<FriendItem>();
    public IEnumerable<FriendItem> LookbookOnlineFriends =>
        IsLookbookShell && IsEditorialAuxiliaryOpen ? OnlineFriends : Array.Empty<FriendItem>();
    public IEnumerable<FriendItem> LookbookActiveWebFriends =>
        IsLookbookShell && IsEditorialAuxiliaryOpen ? ActiveWebFriends : Array.Empty<FriendItem>();
    public IEnumerable<FriendItem> LookbookOfflineFriends =>
        IsLookbookShell && IsEditorialAuxiliaryOpen ? OfflineFriends : Array.Empty<FriendItem>();
    public IEnumerable<FriendItem> ArchiveOnlineHaloFriends =>
        IsArchiveShell && IsEditorialAuxiliaryOpen ? AllOnlineFriends : Array.Empty<FriendItem>();

    partial void OnIsEditorialAuxiliaryOpenChanged(bool value)
    {
        NotifyEditorialFriendProjections();
        if (value && IsLookbookShell)
        {
            EnsureMissingFriendAvatarsLoaded();
        }
    }

    private bool ShouldLoadOfflineFriendAvatars() =>
        (IsSidebarOfflineExpanded && SidebarShowOfflineFriends) ||
        (IsLookbookShell && IsEditorialAuxiliaryOpen);

    private void NotifyEditorialFriendProjections()
    {
        OnPropertyChanged(nameof(LookbookFavoriteOnlineFriends));
        OnPropertyChanged(nameof(LookbookOnlineFriends));
        OnPropertyChanged(nameof(LookbookActiveWebFriends));
        OnPropertyChanged(nameof(LookbookOfflineFriends));
        OnPropertyChanged(nameof(ArchiveOnlineHaloFriends));
    }

    public string OnlineCompactCountText => $"{OnlineFriendsCount}/{TotalFriendsCount}";
    public string CollapseMenuLabel => IsSidebarCollapsed ? _locale["nav.expand_menu"] : _locale["nav.collapse_menu"];

    private static string ResolveAssemblyVersion()
    {
        var ver = typeof(MainViewModel).Assembly.GetName().Version;
        return ver != null ? $"云VRCXD v{ver.Major}.{ver.Minor}.{ver.Build}" : "云VRCXD v1.0.10";
    }

    public static string FormatFriendlyError(Exception ex)
    {
        if (ex is TaskCanceledException or OperationCanceledException) return "请求已取消或超时，请稍后重试。";
        string msg = ex.Message ?? string.Empty;
        if (msg.Contains("SSL", StringComparison.OrdinalIgnoreCase) || msg.Contains("TLS", StringComparison.OrdinalIgnoreCase))
            return "安全连接建立失败，请检查云端地址、代理设置或系统时间。";
        if (msg.Contains("No such host", StringComparison.OrdinalIgnoreCase) || msg.Contains("Name or service", StringComparison.OrdinalIgnoreCase))
            return "无法解析服务器域名，请检查网络连接或云端地址。";
        if (msg.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
            return "连接被拒绝，请检查代理端口或远端服务状态。";
        return string.IsNullOrWhiteSpace(msg) ? "请求失败，请稍后重试。" : msg;
    }

    // --- Connection & Sync State ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PluginStatusText))]
    private bool _isCloudConfigured;
    [ObservableProperty] private bool _isCloudConnected;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _globalStatusMessage = string.Empty;
    [ObservableProperty] private string _globalErrorMessage = string.Empty;
    [ObservableProperty] private string _cloudUrlDisplay = "未配置";
    [ObservableProperty] private string _deviceNameDisplay = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEffectiveLocalDirect))]
    private bool _localDirectVrcApi;
    public bool IsEffectiveLocalDirect => LocalDirectVrcApi && !_cloud.IsUsingCloudRelayForSession;
    [ObservableProperty] private bool _isBackgroundSyncMode;
    public bool IsOnOpenSyncMode => !IsBackgroundSyncMode;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PluginStatusText))]
    private bool _pluginRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PluginStatusText))]
    private bool _pluginYieldingToStandaloneAgent;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PluginStatusText))]
    private bool _isSyncKeyAuthMode = true;
    public string PluginStatusText
    {
        get
        {
            if (IsCloudConfigured && !IsSyncKeyAuthMode)
            {
                return PluginRunning ? "运行中（口令模式不上传本地日志）" : "待机（口令模式不上传本地日志）";
            }
            if (PluginRunning && PluginYieldingToStandaloneAgent)
            {
                return "运行中（日志由独立 VRCXD 接管）";
            }
            return PluginRunning ? "运行中" : "未运行";
        }
    }
    [ObservableProperty] private bool _pluginAutoStartRegistered;
    [ObservableProperty] private bool _minimizeToTrayOnClose;
    [ObservableProperty] private bool _writePngMetadata = true;
    [ObservableProperty] private bool _discordRpcEnabled = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyStatusLabel))]
    private bool _proxyEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyStatusLabel))]
    private string _proxyAddress = string.Empty;
    public string ProxyStatusLabel => ProxyEnabled
        ? (string.IsNullOrWhiteSpace(ProxyAddress) ? "系统代理" : ProxyAddress)
        : "代理";
    [ObservableProperty] private string _lastUploadAtText = "—";
    [ObservableProperty] private string _lastRssSyncedText = "—";
    [ObservableProperty] private int _rssCachedChunksCount;

    // --- Hardware & Live Telemetry (Bottom StatusBar) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GameRunningStatusText))]
    [NotifyPropertyChangedFor(nameof(ShowChatVrcRunningBadge))]
    private bool _vrcRunning;
    public string GameRunningStatusText => VrcRunning ? "游玩中" : "待机中";
    [ObservableProperty] private bool _steamVrRunning;
    [ObservableProperty] private string _localCacheSizeText = "0 B";
    [ObservableProperty] private string _localCacheLocation = string.Empty;
    [ObservableProperty] private string _clockLocalText = "";
    [ObservableProperty] private string _clockUtcText = "";
    [ObservableProperty] private string _totalUptimeText = "00:00:00";
    [ObservableProperty] private string _sessionUptimeText = "00:00:00";

    // --- Current User & Friends Roster ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentUserDisplayName))]
    [NotifyPropertyChangedFor(nameof(CurrentUserStatusText))]
    [NotifyPropertyChangedFor(nameof(CurrentUserStatusColorHex))]
    [NotifyPropertyChangedFor(nameof(CurrentUserTrustColorHex))]
    [NotifyPropertyChangedFor(nameof(IsCurrentUserBusyForNotifWarning))]
    private CurrentUserProfile? _currentUser;
    [ObservableProperty] private Bitmap? _currentUserAvatarBitmap;
    [ObservableProperty] private string _ownStatusSelection = "active";
    [ObservableProperty] private string _ownStatusDescInput = string.Empty;
    [ObservableProperty] private string _friendFilterText = string.Empty;
    [ObservableProperty] private string _globalQuickSearch = string.Empty;

    public ObservableCollection<FriendItem> AllFriends { get; } = new();
    public ObservableCollection<FriendItem> AllOnlineFriends { get; } = new();
    public ObservableCollection<FriendItem> FavoriteOnlineFriends { get; } = new();
    public ObservableCollection<FriendItem> OnlineFriends { get; } = new();
    public ObservableCollection<FriendItem> ActiveWebFriends { get; } = new();
    public ObservableCollection<FriendItem> OfflineFriends { get; } = new();
    public ObservableCollection<FriendItem> FilteredFriendTable { get; } = new();

    public int TotalOnlineFriendsCount => AllOnlineFriends.Count;
    public int OnlineFriendsCount => TotalOnlineFriendsCount;
    public int TotalFriendsCount => AllFriends.Count;
    public string OnlineRatioBadge => $"ONLINE {TotalOnlineFriendsCount} / {TotalFriendsCount}";

    // --- Page Data Collections ---
    public ObservableCollection<FeedEntryItem> FeedEntries { get; } = new();
    [ObservableProperty] private string _feedSearchQuery = string.Empty;
    [ObservableProperty] private string _feedTypeFilter = "All";

    public ObservableCollection<GameLogRowItem> GameLogEntries { get; } = new();
    [ObservableProperty] private string _gameLogSearchQuery = string.Empty;
    [ObservableProperty] private string _gameLogTypeFilter = "All";

    public ObservableCollection<InstancePlayerItem> InstancePlayers { get; } = new();
    private readonly Dictionary<string, (WorldDetailPayload Payload, DateTimeOffset ExpiresAtUtc)> _playerListWorldCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _playerListWorldCacheOrder = new();
    private readonly Dictionary<string, (JObject Profile, DateTimeOffset ExpiresAtUtc)> _playerPublicProfileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _playerPublicProfileCacheOrder = new();
    private const int MaxPlayerListWorldCacheEntries = 128;
    private const int MaxPlayerPublicProfileCacheEntries = 512;
    private static readonly TimeSpan PlayerListCacheTtl = TimeSpan.FromMinutes(3);
    private DateTimeOffset _lastCurrentUserRefreshUtc = DateTimeOffset.MinValue;
    private int _playerListLoadSeq;

    internal CancellationToken SnapshotLifeToken()
    {
        if (Volatile.Read(ref _disposed) != 0) return new CancellationToken(canceled: true);
        try { return _lifeCts.Token; }
        catch (ObjectDisposedException) { return new CancellationToken(canceled: true); }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceWorld))]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceDescription))]
    private string _currentInstanceWorldName = "—";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceWorld))]
    [NotifyPropertyChangedFor(nameof(CurrentInstanceLocationDisplay))]
    private string _currentInstanceLocation = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentInstanceLocationDisplay))]
    private string _currentInstanceGroupName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentInstanceAuthorDisplay))]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceAuthor))]
    private string _currentInstanceAuthorId = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentInstanceAuthorDisplay))]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceAuthor))]
    private string _currentInstanceAuthorName = string.Empty;
    [ObservableProperty] private string _currentInstanceWorldTags = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceDescription))]
    private string _currentInstanceWorldDescription = string.Empty;
    [ObservableProperty] private string _currentInstanceWorldImageUrl = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceReleaseBadge))]
    private string _currentInstanceReleaseBadgeText = string.Empty;
    [ObservableProperty] private bool _currentInstanceIsPc;
    [ObservableProperty] private bool _currentInstanceIsAndroid;
    [ObservableProperty] private bool _currentInstanceIsIos;
    [ObservableProperty] private bool _currentInstanceAvatarScalingDisabled;
    [ObservableProperty] private bool _currentInstanceIsHomeWorld;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentInstanceTimerText))]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceTimer))]
    private long _currentInstanceJoinedAtUtcMs;
    [ObservableProperty] private string _currentInstanceCapacityText = "—";
    [ObservableProperty] private string _currentInstanceUpdatedText = "—";
    [ObservableProperty] private string _currentInstanceCreatedText = "—";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentInstanceWorldThumb))]
    private Bitmap? _currentInstanceWorldThumbBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayerListTimerSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PlayerListNameSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PlayerListRankSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PlayerListIconSortGlyph))]
    private string _playerListSortColumn = "timer";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayerListTimerSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PlayerListNameSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PlayerListRankSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PlayerListIconSortGlyph))]
    private bool _playerListSortDesc = true;

    public bool HasCurrentInstanceWorldThumb => CurrentInstanceWorldThumbBitmap != null;
    public bool HasCurrentInstanceReleaseBadge => !string.IsNullOrWhiteSpace(CurrentInstanceReleaseBadgeText);
    public string CurrentInstanceAuthorDisplay =>
        !string.IsNullOrWhiteSpace(CurrentInstanceAuthorName) ? CurrentInstanceAuthorName : CurrentInstanceAuthorId;
    public bool HasCurrentInstanceAuthor => !string.IsNullOrWhiteSpace(CurrentInstanceAuthorDisplay);
    public bool HasCurrentInstanceDescription =>
        !string.IsNullOrWhiteSpace(CurrentInstanceWorldDescription) &&
        !string.Equals(CurrentInstanceWorldDescription.Trim(), CurrentInstanceWorldName.Trim(), StringComparison.Ordinal);
    public bool HasCurrentInstanceTimer => CurrentInstanceJoinedAtUtcMs > 0;
    public bool HasCurrentInstancePlayers => InstancePlayers.Count > 0;
    public bool HasCurrentInstanceFriends => CurrentInstanceFriendCount > 0;
    public string CurrentInstanceFriendCountParenText => $"({CurrentInstanceFriendCount})";
    public string CurrentInstanceLocationDisplay
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CurrentInstanceLocation)) return string.Empty;
            var parsed = VrchatLocationParser.ParseLocation(CurrentInstanceLocation);
            var parts = new List<string>();
            if (ShowInstanceIdInLocation && !string.IsNullOrWhiteSpace(parsed.InstanceName)) parts.Add("#" + parsed.InstanceName);
            if (!string.IsNullOrWhiteSpace(parsed.AccessTypeLabelZh)) parts.Add(parsed.AccessTypeLabelZh);
            if (!string.IsNullOrWhiteSpace(parsed.RegionUpper)) parts.Add(parsed.RegionUpper);
            if (!string.IsNullOrWhiteSpace(CurrentInstanceGroupName)) parts.Add(CurrentInstanceGroupName.Trim());
            return parts.Count > 0 ? string.Join(" · ", parts) : CurrentInstanceLocation;
        }
    }
    public string CurrentInstanceTimerText
    {
        get
        {
            if (CurrentInstanceJoinedAtUtcMs <= 0) return string.Empty;
            long elapsed = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - CurrentInstanceJoinedAtUtcMs);
            TimeSpan ts = TimeSpan.FromMilliseconds(elapsed);
            int hours = (int)ts.TotalHours;
            return $"{hours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
        }
    }
    public string PlayerListTimerSortGlyph => FormatSortGlyph("timer");
    public string PlayerListNameSortGlyph => FormatSortGlyph("displayname");
    public string PlayerListRankSortGlyph => FormatSortGlyph("rank");
    public string PlayerListIconSortGlyph => FormatSortGlyph("icon");

    private string FormatSortGlyph(string col) =>
        string.Equals(PlayerListSortColumn, col, StringComparison.OrdinalIgnoreCase)
            ? (PlayerListSortDesc ? "↓" : "↑")
            : "↕";

    partial void OnCurrentUserAvatarBitmapChanged(Bitmap? value)
    {
        if (value == null || CurrentUser == null) return;
        foreach (InstancePlayerItem p in InstancePlayers)
        {
            if (p.IsSelf && p.AvatarBitmap == null)
            {
                p.AvatarBitmap = value;
            }
        }
    }

    internal void ResetCurrentInstanceWorldMetadata()
    {
        CurrentInstanceAuthorId = string.Empty;
        CurrentInstanceAuthorName = string.Empty;
        CurrentInstanceWorldDescription = string.Empty;
        CurrentInstanceWorldImageUrl = string.Empty;
        CurrentInstanceWorldTags = string.Empty;
        CurrentInstanceReleaseBadgeText = string.Empty;
        CurrentInstanceIsPc = false;
        CurrentInstanceIsAndroid = false;
        CurrentInstanceIsIos = false;
        CurrentInstanceAvatarScalingDisabled = false;
        CurrentInstanceIsHomeWorld = false;
        CurrentInstanceCapacityText = "—";
        CurrentInstanceUpdatedText = "—";
        CurrentInstanceCreatedText = "—";
        CurrentInstanceWorldThumbBitmap = null;
    }

    internal void ResetPlayerListSessionCache()
    {
        // Invalidate all in-flight player-list / world-metadata / stranger-enrichment tasks on account switch or 401
        Interlocked.Increment(ref _playerListLoadSeq);
        _playerListWorldCache.Clear();
        _playerListWorldCacheOrder.Clear();
        _playerPublicProfileCache.Clear();
        _playerPublicProfileCacheOrder.Clear();
        _lastCurrentUserRefreshUtc = DateTimeOffset.MinValue;
        OnPropertyChanged(nameof(HasCurrentInstancePlayers));
        OnPropertyChanged(nameof(HasCurrentInstanceFriends));
        OnPropertyChanged(nameof(CurrentInstanceFriendCountParenText));
    }

    private void CachePlayerListWorld(string worldId, WorldDetailPayload payload)
    {
        if (string.IsNullOrWhiteSpace(worldId)) return;
        if (!_playerListWorldCache.ContainsKey(worldId))
        {
            while (_playerListWorldCache.Count >= MaxPlayerListWorldCacheEntries && _playerListWorldCacheOrder.Count > 0)
            {
                string oldest = _playerListWorldCacheOrder.Dequeue();
                _playerListWorldCache.Remove(oldest);
            }
            _playerListWorldCacheOrder.Enqueue(worldId);
        }
        _playerListWorldCache[worldId] = (payload, DateTimeOffset.UtcNow.Add(PlayerListCacheTtl));
    }

    private void CachePlayerPublicProfile(string userId, JObject profile)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        if (!_playerPublicProfileCache.ContainsKey(userId))
        {
            while (_playerPublicProfileCache.Count >= MaxPlayerPublicProfileCacheEntries && _playerPublicProfileCacheOrder.Count > 0)
            {
                string oldest = _playerPublicProfileCacheOrder.Dequeue();
                _playerPublicProfileCache.Remove(oldest);
            }
            _playerPublicProfileCacheOrder.Enqueue(userId);
        }
        _playerPublicProfileCache[userId] = (profile, DateTimeOffset.UtcNow.Add(PlayerListCacheTtl));
    }

    [ObservableProperty] private string _friendTableSearch = string.Empty;
    [ObservableProperty] private string _friendTableStatusFilter = "All";

    public ObservableCollection<SearchResultCard> SearchResults { get; } = new();
    [ObservableProperty] private string _searchKind = "user";
    [ObservableProperty] private string _searchQuery = string.Empty;

    public ObservableCollection<FavoriteCardItem> FavoriteItems { get; } = new();
    [ObservableProperty] private string _favoriteCategoryFilter = "friend";

    public ObservableCollection<AvatarCardItem> MyAvatars { get; } = new();
    [ObservableProperty] private string _avatarSearchFilter = string.Empty;

    public ObservableCollection<FriendLogRowItem> FriendLogEntries { get; } = new();
    public ObservableCollection<ModerationRowItem> ModerationEntries { get; } = new();
    public ObservableCollection<NotificationRowItem> Notifications { get; } = new();

    public ObservableCollection<HotWorldStatItem> HotWorlds { get; } = new();
    public ObservableCollection<ActivitySliceItem> TodayActivitySlices { get; } = new();
    [ObservableProperty] private int _hotWorldsDays = 30;

    public ObservableCollection<CloudScreenshotItem> CloudScreenshots { get; } = new();

    public ObservableCollection<CloudDeviceItem> CloudDevices { get; } = new();
    public ObservableCollection<CloudDbQuotaItem> CloudDbQuotas { get; } = new();

    public MainViewModel(
        DesktopConfigStore configStore,
        PluginProcessManager pluginManager,
        CloudWorkerClient cloud,
        DesktopNativeEngine nativeEngine,
        ImageCacheService imageCache,
        DesktopLocaleService locale)
    {
        _configStore = configStore;
        _pluginManager = pluginManager;
        _cloud = cloud;
        _nativeEngine = nativeEngine;
        _imageCache = imageCache;
        _locale = locale;
        _config = configStore.LoadConfig();
        _cloudUnauthorizedHandler = reason => HandleCloudUnauthorized(reason);
        _cloud.UnauthorizedResponseDetected += _cloudUnauthorizedHandler;
        _notificationsChangedHandler = (_, _) => OnPropertyChanged(nameof(HasUnreadNotifications));
        Notifications.CollectionChanged += _notificationsChangedHandler;
        _emergencyTokensChangedHandler = (_, _) => OnPropertyChanged(nameof(HasFreshEmergencyBackupTokens));
        FreshEmergencyBackupTokens.CollectionChanged += _emergencyTokensChangedHandler;

        HydrateFromConfig(_config);
        InitializePaginationControllers();
        BuildNavItems();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTickHandler = (_, _) => UpdateClocksAndUptime();
        _clockTimer.Tick += _clockTickHandler;
        _clockTimer.Start();

        _probeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _probeTickHandler = (_, _) => ProbeLocalHardwareAndPlugin();
        _probeTimer.Tick += _probeTickHandler;
        _probeTimer.Start();

        _rssTimer = new DispatcherTimer { Interval = ResolveRssTimerInterval(_config.IsStandaloneServer, _isWindowBackgroundSuspended) };
        _rssTickHandler = async (_, _) =>
        {
            try
            {
                if (IsMainWorkspaceReady && Volatile.Read(ref _disposed) == 0)
                {
                    bool watermarkAdvanced = await PullCloudRssIncrementallyCoreAsync(forceSync: false);
                    if (Volatile.Read(ref _disposed) != 0) return;
                    if (string.Equals(ActiveNavKey, "player_list", StringComparison.OrdinalIgnoreCase))
                    {
                        await LoadPlayerListAsync();
                    }
                    else if (string.Equals(ActiveNavKey, "game_log", StringComparison.OrdinalIgnoreCase))
                    {
                        await RefreshActiveGameLogSilentlyAsync(forceDateRefresh: watermarkAdvanced);
                    }
                }
            }
            catch (OperationCanceledException) { /* ignore cancellation */ }
            catch (Exception ex)
            {
                HandleCloudOrGeneralError(ex);
            }
        };
        _rssTimer.Tick += _rssTickHandler;
        _rssTimer.Start();

        UpdateClocksAndUptime();
        ProbeLocalHardwareAndPlugin();
        InitializeCloudPresenceAndSwr();
    }

    private void BuildNavItems()
    {
        var prevExpanded = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (NavItemModel existing in NavItems)
        {
            if (existing.IsFolder) prevExpanded[existing.Key] = existing.IsExpanded;
        }

        NavItems.Clear();
        TopBarNavItems.Clear();
        PrimaryTopNavItems.Clear();
        OverflowTopNavItems.Clear();

        NavItemModel MakeLeaf(string key, string targetPage, string labelKey, string iconKey, string subTab = "", bool isDirect = false, string k1 = "", string k2 = "")
            => new()
            {
                Key = key,
                TargetPageKey = targetPage,
                SubTab = subTab,
                IconGeometry = NavIcons.Get(iconKey),
                LabelKey = labelKey,
                Label = _locale[labelKey],
                IsDirectAccess = isDirect,
                ShortcutKey1 = k1,
                ShortcutKey2 = k2
            };

        NavItemModel MakeFolder(string key, string labelKey, string iconKey, bool defaultExpanded, params NavItemModel[] children)
        {
            var folder = new NavItemModel
            {
                Key = key,
                IconGeometry = NavIcons.Get(iconKey),
                LabelKey = labelKey,
                Label = _locale[labelKey],
                IsFolder = true,
                IsExpanded = prevExpanded.TryGetValue(key, out bool wasExpanded) ? wasExpanded : defaultExpanded
            };
            foreach (NavItemModel c in children)
            {
                folder.Children.Add(c);
            }
            return folder;
        }

        // 1:1 Web navLayoutDefaults.js exact order & folder groupings
        var entries = new[]
        {
            MakeLeaf("feed", "feed", "nav.feed", "feed"),
            MakeLeaf("friends_locations", "friends_locations", "nav.friends_locations", "friends_locations"),
            MakeLeaf("game_log", "game_log", "nav.game_log", "game_log"),
            MakeLeaf("player_list", "player_list", "nav.player_list", "player_list"),
            MakeLeaf("search", "search", "nav.search", "search"),
            MakeFolder("folder_favorites", "nav.folder_favorites", "folder_favorites", defaultExpanded: false,
                MakeLeaf("favorites_friend", "favorites", "nav.fav_friend", "fav_friend", subTab: "friend"),
                MakeLeaf("favorites_world", "favorites", "nav.fav_world", "fav_world", subTab: "world"),
                MakeLeaf("favorites_avatar", "favorites", "nav.fav_avatar", "fav_avatar", subTab: "avatar")),
            MakeFolder("folder_social", "nav.folder_social", "folder_social", defaultExpanded: false,
                MakeLeaf("friend_log", "friend_log", "nav.friend_log", "friend_log"),
                MakeLeaf("friend_list", "friend_list", "nav.friend_list", "friend_list"),
                MakeLeaf("moderation", "moderation", "nav.moderation", "moderation", subTab: "moderation"),
                MakeLeaf("blacklist", "moderation", "nav.blacklist", "blacklist", subTab: "blacklist")),
            MakeLeaf("notifications", "notifications", "nav.notifications", "notifications"),
            MakeLeaf("my_avatars", "my_avatars", "nav.my_avatars", "my_avatars"),
            MakeFolder("folder_charts", "nav.folder_charts", "folder_charts", defaultExpanded: false,
                MakeLeaf("charts_instance", "charts", "nav.charts_instance", "chart_activity", subTab: "instance"),
                MakeLeaf("charts_mutual", "charts", "nav.charts_mutual", "chart_mutual", subTab: "mutual"),
                MakeLeaf("charts_hot_worlds", "charts", "nav.charts_hot_worlds", "chart_hot", subTab: "hot_worlds")),
            MakeLeaf("gallery_tools", "gallery_tools", "nav.gallery_tools", "folder_tools", subTab: "hub"),
            MakeLeaf("direct_access", "search", "nav.direct_access", "direct_access", isDirect: true, k1: "Ctrl", k2: "D")
        };

        foreach (NavItemModel entry in entries)
        {
            if (entry.IsFolder)
            {
                var visibleChildren = entry.Children.Where(c => !_hiddenNavKeys.Contains(c.Key)).ToList();
                if (visibleChildren.Count == 0 || _hiddenNavKeys.Contains(entry.Key))
                {
                    continue;
                }
                entry.Children.Clear();
                foreach (NavItemModel c in visibleChildren) entry.Children.Add(c);
            }
            else if (_hiddenNavKeys.Contains(entry.Key))
            {
                continue;
            }
            NavItems.Add(entry);
            TopBarNavItems.Add(entry);
        }

        UpdateTopBarPriorityLayout(_lastWindowWidth);
        SyncNavActiveStates();
        OnPropertyChanged(nameof(CollapseMenuLabel));
    }

    public void UpdateTopBarNavHostWidth(double hostWidth)
    {
        if (hostWidth < 120) return;
        if (Math.Abs(hostWidth - _lastMeasuredTopBarNavHostWidth) < 1.0) return;
        _lastMeasuredTopBarNavHostWidth = hostWidth;
        UpdateTopBarPriorityLayout(_lastWindowWidth, hostWidth);
    }

    public void UpdateTopBarPriorityLayout(double windowWidth, double? measuredNavHostWidth = null)
    {
        if (windowWidth > 200)
        {
            _lastWindowWidth = windowWidth;
        }
        double effectiveWidth = _lastWindowWidth > 200 ? _lastWindowWidth : 1380;
        int totalCount = TopBarNavItems.Count;
        if (totalCount == 0)
        {
            PrimaryTopNavItems.Clear();
            OverflowTopNavItems.Clear();
            OnPropertyChanged(nameof(HasOverflowTopNavItems));
            OnPropertyChanged(nameof(HasActiveOverflowTopNav));
            return;
        }

        // 1:1 Web `usePriorityNav.js`: prefer actual measured center-column host width when available;
        // fallback accounts for `云VRCXD` brand width + right action cluster with generous breathing margin so `更多 ▾` never touches Search icon.
        double chromeReserve = IsArchiveShell ? 430.0 : 470.0;
        double availableWidth = measuredNavHostWidth.HasValue && measuredNavHostWidth.Value >= 120
            ? Math.Max(120.0, measuredNavHostWidth.Value - 32.0)
            : (_lastMeasuredTopBarNavHostWidth >= 120
                ? Math.Max(120.0, _lastMeasuredTopBarNavHostWidth - 32.0)
                : Math.Max(140.0, effectiveWidth - chromeReserve));
        double[] itemWidths = new double[totalCount];
        double totalWidth = 0;
        for (int i = 0; i < totalCount; i++)
        {
            itemWidths[i] = MeasureTopBarItemWidth(TopBarNavItems[i], IsArchiveShell);
            totalWidth += itemWidths[i];
        }

        int maxVisible;
        if (totalWidth <= availableWidth)
        {
            maxVisible = totalCount;
        }
        else
        {
            const double moreButtonReserve = 78.0;
            double budgetWithMore = Math.Max(60.0, availableWidth - moreButtonReserve);
            double acc = 0;
            int fit = 0;
            for (int i = 0; i < totalCount; i++)
            {
                if (fit > 0 && acc + itemWidths[i] > budgetWithMore)
                {
                    break;
                }
                acc += itemWidths[i];
                fit++;
            }
            maxVisible = Math.Clamp(fit, 1, totalCount);
        }

        if (PrimaryTopNavItems.Count == maxVisible && OverflowTopNavItems.Count == totalCount - maxVisible)
        {
            OnPropertyChanged(nameof(HasActiveOverflowTopNav));
            return;
        }

        PrimaryTopNavItems.Clear();
        OverflowTopNavItems.Clear();
        for (int i = 0; i < totalCount; i++)
        {
            if (i < maxVisible) PrimaryTopNavItems.Add(TopBarNavItems[i]);
            else OverflowTopNavItems.Add(TopBarNavItems[i]);
        }
        OnPropertyChanged(nameof(HasOverflowTopNavItems));
        OnPropertyChanged(nameof(HasActiveOverflowTopNav));
    }

    private static double MeasureTopBarItemWidth(NavItemModel item, bool isArchive)
    {
        double paddingAndChrome = isArchive ? 56.0 : 40.0;
        if (item.IsFolder) paddingAndChrome += 15.0;
        try
        {
            var typeface = new Typeface(new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter, avares://云VRCXD/Assets/Fonts#Noto Sans SC, sans-serif"), FontStyle.Normal, isArchive ? FontWeight.SemiBold : FontWeight.Medium);
            var ft = new FormattedText(
                item.Label ?? string.Empty,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                isArchive ? 12.5 : 13.5,
                Brushes.White);
            return Math.Ceiling(ft.Width) + paddingAndChrome;
        }
        catch
        {
            return Math.Max(76.0, (item.Label?.Length ?? 4) * 13.5 + paddingAndChrome);
        }
    }

    public void SyncNavActiveStates()
    {
        foreach (NavItemModel entry in NavItems)
        {
            if (entry.IsFolder)
            {
                bool anyActive = false;
                foreach (NavItemModel child in entry.Children)
                {
                    bool match = MatchesNavLeaf(child);
                    child.IsActive = match;
                    if (match) anyActive = true;
                }
                entry.IsActive = false;
                entry.HasActiveChild = anyActive;
            }
            else if (entry.IsDirectAccess)
            {
                entry.IsActive = false;
                entry.HasActiveChild = false;
            }
            else
            {
                entry.IsActive = MatchesNavLeaf(entry);
                entry.HasActiveChild = false;
            }
        }
        OnPropertyChanged(nameof(HasActiveOverflowTopNav));
    }

    private bool MatchesNavLeaf(NavItemModel leaf)
    {
        if (string.Equals(leaf.TargetPageKey, "gallery_tools", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(ActiveNavKey, "gallery_tools", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ActiveNavKey, "osc_chat", StringComparison.OrdinalIgnoreCase);
        }
        if (!string.Equals(leaf.TargetPageKey, ActiveNavKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.IsNullOrEmpty(leaf.SubTab))
        {
            return true;
        }
        return ActiveNavKey switch
        {
            "favorites" => string.Equals(FavoriteCategoryFilter, leaf.SubTab, StringComparison.OrdinalIgnoreCase),
            "moderation" => string.Equals(ModerationSubTab, leaf.SubTab, StringComparison.OrdinalIgnoreCase),
            "charts" => string.Equals(ActiveChartsTab, leaf.SubTab, StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    partial void OnActiveNavKeyChanged(string value)
    {
        SyncNavActiveStates();
        UpdateChatPollTimerState();
        if (!string.Equals(value, "gallery_tools", StringComparison.OrdinalIgnoreCase))
        {
            NotifyChatTypingStopped();
        }
        if (!string.Equals(value, "settings", StringComparison.OrdinalIgnoreCase))
        {
            CommitPendingNumericSettings();
            ClearSensitiveSecurityState();
        }
    }

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(ClassicSidebarWidth));
        OnPropertyChanged(nameof(CollapseMenuLabel));
    }

    partial void OnSidebarSplitFavoriteFriendsChanged(bool value)
    {
        RebuildFriendSidebarGroups();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }
    partial void OnSidebarGroupByInstanceChanged(bool value)
    {
        RebuildSameInstanceAndGroupCollections();
        RebuildFriendSidebarGroups();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }
    partial void OnSidebarShowOfflineFriendsChanged(bool value)
    {
        RebuildFriendSidebarGroups();
        if (value)
        {
            EnsureMissingFriendAvatarsLoaded();
        }
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }
    partial void OnNotifyDesktopEnabledChanged(bool value) { if (!_isHydratingConfig) SaveUiPreferencesQuietly(); }
    partial void OnNotifyFriendOnlineChanged(bool value) { if (!_isHydratingConfig) SaveUiPreferencesQuietly(); }
    partial void OnNotifyFriendRequestsChanged(bool value) { if (!_isHydratingConfig) SaveUiPreferencesQuietly(); }
    partial void OnNotifySoundEnabledChanged(bool value) { if (!_isHydratingConfig) SaveUiPreferencesQuietly(); }
    partial void OnOscDisplayFormatChanged(string value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscPlaySfxChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscTranslationProviderChanged(string value) { if (!_isHydratingConfig) SaveUiPreferencesQuietly(); }
    partial void OnOscSendPortChanged(int value)
    {
        int clamped = Math.Clamp(value, 1024, 65535);
        if (clamped != value) { OscSendPort = clamped; return; }
        PersistChatCloudConfigIfUserEdit();
    }
    partial void OnUse24HourClockChanged(bool value)
    {
        UpdateClocksAndUptime();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
        SyncCloudPrefIfUserEdit("VRCX_dtHour12", value ? "false" : "true");
    }
    partial void OnDiscordHidePrivateWorldChanged(bool value)
    {
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
        UpdateLocalDiscordFromState();
    }

    private readonly HashSet<string> _seenOnlineFriendIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenNotificationIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasHydratedInitialOnlineSet;
    private bool _hasHydratedInitialNotifSet;

    /// <summary>Evaluates whether desktop notification preferences allow emitting an alert for the given category.</summary>
    public static bool EvaluateNotificationGate(bool desktopEnabled, bool friendOnlineEnabled, bool friendRequestsEnabled, string category)
    {
        if (!desktopEnabled) return false;
        return (category ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "online" => friendOnlineEnabled,
            "request" => friendRequestsEnabled,
            _ => true
        };
    }

    private void EmitDesktopNotificationAlert(string category, string message)
    {
        if (!EvaluateNotificationGate(NotifyDesktopEnabled, NotifyFriendOnline, NotifyFriendRequests, category))
        {
            return;
        }
        if (string.Equals(DesktopToastCondition, "Game Running", StringComparison.OrdinalIgnoreCase) && !VrcRunning)
        {
            return;
        }
        if (string.Equals(DesktopToastCondition, "Game Closed", StringComparison.OrdinalIgnoreCase) && VrcRunning)
        {
            return;
        }
        GlobalStatusMessage = message;
        if (NotifySoundEnabled && OperatingSystem.IsWindows())
        {
            _ = Task.Run(() =>
            {
                try { Console.Beep(880, 75); } catch { /* ignore headless / no audio device */ }
            });
        }
    }

    [RelayCommand]
    public void SendTestNotification()
    {
        bool allowed = EvaluateNotificationGate(NotifyDesktopEnabled, NotifyFriendOnline, NotifyFriendRequests, "test");
        string msg = allowed
            ? $"测试通知：桌面提醒已触发（好友上线提醒：{(NotifyFriendOnline ? "开" : "关")} · 请求邀请提醒：{(NotifyFriendRequests ? "开" : "关")} · 提示音：{(NotifySoundEnabled ? "开" : "关")}）"
            : "桌面通知总开关当前已关闭，本次测试仅记录至通知中心且未弹窗/发声。";
        Notifications.Insert(0, new NotificationRowItem
        {
            Id = "local_test_" + Guid.NewGuid().ToString("N")[..8],
            CreatedAt = DateTimeOffset.Now.ToString("O"),
            Type = "announcement",
            SenderUsername = "云VRCXD",
            Message = msg
        });
        RebuildFilteredNotifications();
        if (allowed)
        {
            EmitDesktopNotificationAlert("test", msg);
        }
        else
        {
            GlobalStatusMessage = msg;
        }
    }

    [RelayCommand]
    public void ToggleSidebarCollapsed()
    {
        CloseOverlayMenus();
        IsSidebarCollapsed = !IsSidebarCollapsed;
    }

    [RelayCommand]
    public void ToggleFolderExpanded(NavItemModel? folder)
    {
        if (folder is { IsFolder: true })
        {
            folder.IsExpanded = !folder.IsExpanded;
        }
    }

    public async Task SelectNavItemAsync(NavItemModel? item)
    {
        if (item == null) return;
        if (item.IsFolder)
        {
            item.IsExpanded = !item.IsExpanded;
            return;
        }
        if (item.IsDirectAccess)
        {
            await SelectNavAsync("search");
            return;
        }

        string targetPage = string.IsNullOrWhiteSpace(item.TargetPageKey) ? item.Key : item.TargetPageKey;
        if (!string.IsNullOrWhiteSpace(item.SubTab))
        {
            switch (targetPage)
            {
                case "favorites":
                    FavoriteCategoryFilter = item.SubTab;
                    break;
                case "moderation":
                    ModerationSubTab = item.SubTab;
                    break;
                case "charts":
                    ActiveChartsTab = item.SubTab;
                    break;
                case "gallery_tools":
                    ActiveToolsTab = item.SubTab;
                    break;
            }
        }

        ActiveNavEntryKey = item.Key;
        await SelectNavAsync(targetPage);
        SyncNavActiveStates();
    }

    public void HydrateFromConfig(DesktopConfig cfg)
    {
        _isHydratingConfig = true;
        try
        {
            _config = cfg.Clone();
            IsCloudConfigured = cfg.IsConfigured;
            IsSyncKeyAuthMode = cfg.CanRunSyncKey;
            CloudUrlDisplay = cfg.CloudUrl;
            DeviceNameDisplay = cfg.DeviceName;
            LocalDirectVrcApi = cfg.LocalDirectVrcApi;
            IsBackgroundSyncMode = cfg.EffectiveSyncMode == DesktopSyncModes.BackgroundAutoStart;
            MinimizeToTrayOnClose = cfg.MinimizeToTrayOnClose;
            WritePngMetadata = cfg.WritePngMetadata;
            DiscordRpcEnabled = cfg.DiscordRpcEnabled;
            ProxyEnabled = cfg.ProxyEnabled;
            ProxyAddress = cfg.ProxyAddress;
            ThemeMode = string.IsNullOrWhiteSpace(cfg.ThemeMode) ? "dark" : cfg.ThemeMode;
            ThemeColor = string.IsNullOrWhiteSpace(cfg.ThemeColor) ? "default" : cfg.ThemeColor;
            ThemeBrightness = Math.Clamp(cfg.ThemeBrightness <= 0 ? 100 : cfg.ThemeBrightness, 50, 100);
            SelectedLanguage = cfg.ResolveEffectiveLanguage();
            SidebarGroupByInstance = cfg.SidebarGroupByInstance;
            SidebarSplitFavoriteFriends = cfg.SidebarSplitFavoriteFriends;
            SidebarHideFriendsInSameInstance = cfg.SidebarHideFriendsInSameInstance;
            SidebarSameInstanceAboveFavorites = cfg.SidebarSameInstanceAboveFavorites;
            SidebarShowOfflineFriends = cfg.SidebarShowOfflineFriends;
            FriendLogHideUnfriends = cfg.FriendLogHideUnfriends;
            NotifyDesktopEnabled = cfg.NotifyDesktopEnabled;
            NotifyFriendOnline = cfg.NotifyFriendOnline;
            NotifyFriendRequests = cfg.NotifyFriendRequests;
            NotifySoundEnabled = cfg.NotifySoundEnabled;
            OscDisplayFormat = Services.Batch1ImageProcessor.NormalizeChatDisplayMode(cfg.OscDisplayFormat);
            OscPlaySfx = cfg.OscPlaySfx;
            OscTranslationProvider = string.Equals(cfg.OscTranslationProvider, "none", StringComparison.OrdinalIgnoreCase) ? "none" : "workers-ai";
            OscSendPort = Math.Clamp(cfg.OscSendPort <= 0 ? 9000 : cfg.OscSendPort, 1024, 65535);
            EnsureDefaultChatDeviceOption();
            if (string.Equals(cfg.OscSendTargetOverride?.Trim(), Models.ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
            {
                OscTargetDeviceId = Models.ChatAgentDeviceItem.LocalDirectVirtualId;
            }
            Use24HourClock = cfg.Use24HourClock;
            DiscordHidePrivateWorld = cfg.DiscordHidePrivateWorld;
            FeedPageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(cfg.FeedTablePageSize);
            GameLogPageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(cfg.GameLogTablePageSize);
            GameLogViewMode = string.Equals(cfg.GameLogViewMode, "sessions", StringComparison.OrdinalIgnoreCase) ? "sessions" : "table";
            FriendsLocationShowSameInstance = cfg.FriendsLocationShowSameInstance;
            FriendsLocationShowCosmetics = cfg.FriendsLocationShowCosmetics;
            FriendsLocationCardScale = Math.Clamp(cfg.FriendsLocationCardScale <= 0 ? 100 : cfg.FriendsLocationCardScale, 60, 100);
            FriendsLocationCardSpacing = Math.Clamp(cfg.FriendsLocationCardSpacing <= 0 ? 100 : cfg.FriendsLocationCardSpacing, 25, 100);
            InstanceActivityBarWidth = Math.Clamp(cfg.InstanceActivityBarWidth <= 0 ? 25 : cfg.InstanceActivityBarWidth, 1, 50);
            IsInstanceActivityDetailVisible = cfg.InstanceActivityDetailVisible;
            IsInstanceActivitySoloVisible = cfg.InstanceActivitySoloInstanceVisible;
            IsInstanceActivityNoFriendVisible = cfg.InstanceActivityNoFriendInstanceVisible;
            HydrateLocalFavoritesFromConfig(cfg);
            HydrateToolsConfig(cfg);
            HydrateGateAndMenuState(cfg);
            DesktopThemeManager.ApplyToApplication(Application.Current, ThemeMode, ThemeColor, ThemeBrightness);
            NotifyShellProperties();
            NotifyThemeSelectionProperties();
            NotifyColorSelectionProperties();
            NotifyChatTranslationApiDerivedProperties();
            OnPropertyChanged(nameof(IsOnOpenSyncMode));
        }
        finally
        {
            _isHydratingConfig = false;
        }
    }

    private void NotifyShellProperties()
    {
        OnPropertyChanged(nameof(IsLookbookShell));
        OnPropertyChanged(nameof(IsArchiveShell));
        OnPropertyChanged(nameof(IsClassicShell));
        OnPropertyChanged(nameof(IsClassicActive));
        OnPropertyChanged(nameof(IsLookbookActive));
        OnPropertyChanged(nameof(IsArchiveActive));
        NotifyEditorialFriendProjections();
        ShellModeChanged?.Invoke();
    }

    partial void OnThemeModeChanged(string value)
    {
        if (_isHydratingConfig) return;
        CloseOverlayMenus();
        _lastMeasuredTopBarNavHostWidth = 0;
        var p = DesktopThemeManager.ApplyToApplication(Application.Current, value, ThemeColor, ThemeBrightness);
        NotifyShellProperties();
        NotifyThemeSelectionProperties();
        if (IsLookbookShell && IsEditorialAuxiliaryOpen)
        {
            EnsureMissingFriendAvatarsLoaded();
        }
        UpdateTopBarPriorityLayout(_lastWindowWidth);
        ThemeDarkModeChanged?.Invoke(p.IsDark);
        SaveUiPreferencesQuietly();
    }

    partial void OnThemeColorChanged(string value)
    {
        if (_isHydratingConfig) return;
        DesktopThemeManager.ApplyToApplication(Application.Current, ThemeMode, value, ThemeBrightness);
        NotifyColorSelectionProperties();
        SaveUiPreferencesQuietly();
    }

    partial void OnThemeBrightnessChanged(int value)
    {
        int clamped = Math.Clamp(value, 50, 100);
        if (clamped != value)
        {
            ThemeBrightness = clamped;
            return;
        }
        if (_isHydratingConfig) return;
        // 1:1 Web useThemeBrightness.js: updates ONLY ThemeDimOverlayBrush in-place while keeping pastel base palette 100% vivid.
        DesktopThemeManager.ApplyToApplication(Application.Current, ThemeMode, ThemeColor, clamped);
        ScheduleDebouncedUiSave();
    }

    private void ScheduleDebouncedUiSave()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _brightnessSaveCts, new CancellationTokenSource());
        if (prev != null)
        {
            try { prev.Cancel(); } catch { /* ignore */ }
            try { prev.Dispose(); } catch { /* ignore */ }
        }
        CancellationTokenSource? cts = _brightnessSaveCts;
        if (cts == null) return;
        CancellationToken token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                        {
                            SaveUiPreferencesQuietly();
                        }
                    });
                }
            }
            catch { /* ignore cancellation */ }
        });
    }

    [RelayCommand]
    public void StepSoftwareBrightness(object? deltaObj)
    {
        int delta = deltaObj switch
        {
            int i => i,
            string s when int.TryParse(s, out int parsed) => parsed,
            _ => 0
        };
        ThemeBrightness = Math.Clamp(ThemeBrightness + delta, 50, 100);
    }

    [RelayCommand]
    public void ResetSoftwareBrightness() => ThemeBrightness = 100;

    partial void OnSelectedLanguageChanged(string value)
    {
        _locale.SetLanguage(value);
        OnPropertyChanged(nameof(StatusBarCloudLabel));
        if (_isHydratingConfig) return;
        BuildNavItems();
        SaveUiPreferencesQuietly();
    }

    partial void OnIsBackgroundSyncModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsOnOpenSyncMode));
    }

    partial void OnLocalDirectVrcApiChanged(bool value)
    {
        if (_isHydratingConfig) return;
        _cloud.ResetVrchatRoutingState();
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));
        SaveUiPreferencesQuietly();
        GlobalStatusMessage = value ? "已开启本机直连 VRChat API" : "已切换为云端接口模式";
    }

    partial void OnDiscordRpcEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleDiscordPlatform));
        OnPropertyChanged(nameof(CanToggleDiscordMediaCover));
        if (_isHydratingConfig) return;
        SaveUiPreferencesQuietly();
        UpdateLocalDiscordFromState();
        GlobalStatusMessage = value ? "已启用本机 Discord Rich Presence" : "已关闭本机 Discord Rich Presence";
    }

    partial void OnWritePngMetadataChanged(bool value)
    {
        if (_isHydratingConfig) return;
        SaveUiPreferencesQuietly();
        GlobalStatusMessage = value ? "已开启本地截图自动写入 VRCXD PNG 元数据" : "已关闭本地截图 PNG 元数据写入";
    }

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        if (_isHydratingConfig) return;
        SaveUiPreferencesQuietly();
        GlobalStatusMessage = value ? "关闭窗口时将最小化到系统托盘" : "关闭窗口时将彻底退出桌面程序";
    }

    partial void OnFriendFilterTextChanged(string value) => RebuildFriendSidebarGroups();
    partial void OnFriendTableSearchChanged(string value) => RebuildFilteredFriendTable();
    partial void OnFriendTableStatusFilterChanged(string value) => RebuildFilteredFriendTable();

    private void SaveUiPreferencesQuietly()
    {
        try
        {
            lock (_configSaveLock)
            {
                DesktopConfig cfg = _configStore.LoadConfig();
                cfg.ThemeMode = ThemeMode;
                cfg.ThemeColor = ThemeColor;
                cfg.ThemeBrightness = ThemeBrightness;
                cfg.Language = SelectedLanguage;
                cfg.LocalDirectVrcApi = LocalDirectVrcApi;
                cfg.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
                cfg.WritePngMetadata = WritePngMetadata;
                cfg.DiscordRpcEnabled = DiscordRpcEnabled;
                cfg.SidebarGroupByInstance = SidebarGroupByInstance;
                cfg.SidebarSplitFavoriteFriends = SidebarSplitFavoriteFriends;
                cfg.SidebarHideFriendsInSameInstance = SidebarHideFriendsInSameInstance;
                cfg.SidebarSameInstanceAboveFavorites = SidebarSameInstanceAboveFavorites;
                cfg.SidebarShowOfflineFriends = SidebarShowOfflineFriends;
                cfg.FriendLogHideUnfriends = FriendLogHideUnfriends;
                cfg.NotifyDesktopEnabled = NotifyDesktopEnabled;
                cfg.NotifyFriendOnline = NotifyFriendOnline;
                cfg.NotifyFriendRequests = NotifyFriendRequests;
                cfg.NotifySoundEnabled = NotifySoundEnabled;
                cfg.OscDisplayFormat = OscDisplayFormat;
                cfg.OscPlaySfx = OscPlaySfx;
                cfg.OscTranslationProvider = OscTranslationProvider;
                cfg.OscSendPort = Math.Clamp(OscSendPort, 1024, 65535);
                cfg.OscSendTargetOverride = string.Equals(OscTargetDeviceId, Models.ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal)
                    ? Models.ChatAgentDeviceItem.LocalDirectVirtualId
                    : string.Empty;
                cfg.Use24HourClock = Use24HourClock;
                cfg.DiscordHidePrivateWorld = DiscordHidePrivateWorld;
                cfg.TableDensity = TableDensity;
                cfg.FeedTablePageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(FeedPageSize);
                cfg.GameLogTablePageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(GameLogPageSize);
                cfg.GameLogViewMode = IsGameLogSessionsMode ? "sessions" : "table";
                cfg.FriendsLocationShowSameInstance = FriendsLocationShowSameInstance;
                cfg.FriendsLocationShowCosmetics = FriendsLocationShowCosmetics;
                cfg.FriendsLocationCardScale = Math.Clamp(FriendsLocationCardScale, 60, 100);
                cfg.FriendsLocationCardSpacing = Math.Clamp(FriendsLocationCardSpacing, 25, 100);
                cfg.InstanceActivityBarWidth = Math.Clamp(InstanceActivityBarWidth, 1, 50);
                cfg.InstanceActivityDetailVisible = IsInstanceActivityDetailVisible;
                cfg.InstanceActivitySoloInstanceVisible = IsInstanceActivitySoloVisible;
                cfg.InstanceActivityNoFriendInstanceVisible = IsInstanceActivityNoFriendVisible;
                cfg.HiddenNavKeysJson = _hiddenNavKeys.Count == 0
                    ? string.Empty
                    : JsonConvert.SerializeObject(_hiddenNavKeys.OrderBy(x => x, StringComparer.Ordinal).ToList());
                cfg.AutoChangeStatusEnabled = AutoStatusEnabled;
                cfg.LocalFavoriteGroupsJson = SerializeLocalFavoritesJson();
                _configStore.SaveConfig(cfg);
                _config = cfg;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SaveUiPreferencesQuietly error: {ex.Message}");
        }
    }

    public void HandleCloudOrGeneralError(Exception ex)
    {
        if (ex is CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
            return;
        }
        GlobalErrorMessage = FormatFriendlyError(ex);
    }

    /// <summary>
    /// Startup hydration sequence adhering strictly to Web 2-step gate (`CloudGate -> Login.vue -> MainLayout`):
    /// 1. Verify cloud connectivity & credentials first; stay on Cloud Gate if unconfigured or 401.
    /// 2. Check existing VRChat session; enter MainWorkspace only when a signed-in VRChat user exists,
    ///    otherwise stop at full-screen VRChat Login view.
    /// </summary>
    public async Task InitializeAsync()
    {
        if (!_config.IsConfigured)
        {
            IsCloudAuthenticated = false;
            IsVrchatLoggedIn = false;
            GlobalStatusMessage = _locale["status.disconnected"];
            return;
        }

        GateBusy = true;
        GateErrorMessage = string.Empty;
        GateStatusMessage = "正在验证云端连接与会话状态…";
        try
        {
            CloudProbeResult probe = await _cloud.ProbeAndAuthenticateCloudAsync(_config, ct: _lifeCts.Token);
            if (!probe.Ok)
            {
                GateStatusMessage = string.Empty;
                bool keepPendingPrimaryCookie = probe.Unauthorized &&
                                                !probe.RequiresPasscode &&
                                                (probe.RequiresStaticPasscode || probe.RequiresTotp) &&
                                                !string.IsNullOrWhiteSpace(probe.SessionCookie);
                GateNeedsPrimaryPasscode = probe.RequiresPasscode || (!probe.RequiresStaticPasscode && !probe.RequiresTotp);
                GateNeedsTotp = probe.RequiresTotp;
                GateNeedsStaticPasscode = probe.RequiresStaticPasscode;
                if (probe.SuggestPasscodeFallback)
                {
                    GateAuthMode = DesktopCloudAuthModes.Passcode;
                }
                if (probe.Unauthorized)
                {
                    string targetUrl = !string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl) ? probe.NormalizedCloudUrl : _config.CloudUrl;
                    HandleCloudUnauthorized(
                        probe.Message,
                        preserveGatePrompts: true,
                        pendingPrimaryCookie: keepPendingPrimaryCookie ? probe.SessionCookie : null,
                        pendingPrimaryUrl: keepPendingPrimaryCookie ? targetUrl : null);
                }
                else
                {
                    // Transient network/timeout failure: keep stored session cookie intact and pause safely at Stage 1
                    IsCloudConnected = false;
                    IsCloudAuthenticated = false;
                    IsVrchatLoggedIn = false;
                    GateErrorMessage = string.IsNullOrWhiteSpace(probe.Message)
                        ? "无法连接云端服务器，请检查网络或代理设置后重试。"
                        : probe.Message;
                }
                return;
            }

            string normalizedOnOk = !string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl)
                ? probe.NormalizedCloudUrl
                : HmacSigner.TryNormalizeCloudUrl(_config.CloudUrl, out string stripped)
                    ? stripped
                    : _config.CloudUrl;
            bool needUrlSave = !string.IsNullOrWhiteSpace(normalizedOnOk) &&
                               !string.Equals(normalizedOnOk, _config.CloudUrl, StringComparison.Ordinal);
            bool needCookieSave = !string.IsNullOrWhiteSpace(probe.SessionCookie) &&
                                  !string.Equals(probe.SessionCookie, _config.CloudSessionCookie, StringComparison.Ordinal);
            bool needDeviceIdSave = !string.IsNullOrWhiteSpace(probe.DeviceId) &&
                                    !string.Equals(probe.DeviceId.Trim(), _config.DeviceId, StringComparison.Ordinal);
            bool needDeviceNameSave = !string.IsNullOrWhiteSpace(probe.DeviceName) &&
                                      !string.Equals(probe.DeviceName.Trim(), _config.DeviceName, StringComparison.Ordinal);
            if (needUrlSave || needCookieSave || needDeviceIdSave || needDeviceNameSave)
            {
                lock (_configSaveLock)
                {
                    DesktopConfig cfg = _configStore.LoadConfig();
                    if (needUrlSave) cfg.CloudUrl = normalizedOnOk;
                    if (needCookieSave) cfg.CloudSessionCookie = probe.SessionCookie;
                    if (needDeviceIdSave) cfg.DeviceId = probe.DeviceId.Trim();
                    if (needDeviceNameSave) cfg.DeviceName = probe.DeviceName.Trim();
                    _configStore.SaveConfig(cfg);
                    _config = cfg;
                }
                if (needUrlSave)
                {
                    SetGateCloudUrlSilently(normalizedOnOk);
                    CloudUrlDisplay = normalizedOnOk;
                }
                if (needDeviceNameSave)
                {
                    DeviceNameDisplay = _config.DeviceName;
                }
                if (needDeviceIdSave)
                {
                    NotifyChatDeviceDerivedProperties();
                }
            }

            _cloud.ResetVrchatRoutingState();
            GateStatusMessage = "云端验证通过，正在同步云端 VRChat 会话…";

            DesktopConfig startupSnapshot = _config.Clone();
            _ = Task.Run(() =>
            {
                try { _pluginManager.ApplySyncMode(startupSnapshot, forceRestart: false); } catch { /* ignore */ }
                ProbeLocalHardwareAndPlugin();
            });

            VrchatSessionProbeResult sessionProbe;
            try
            {
                sessionProbe = await _cloud.ProbeCurrentVrchatSessionAsync(_config, _lifeCts.Token);
            }
            catch (CloudUnauthorizedException uex)
            {
                HandleCloudUnauthorized(uex.Message);
                return;
            }
            catch (OperationCanceledException) when (_lifeCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                sessionProbe = new VrchatSessionProbeResult
                {
                    Status = VrchatSessionProbeStatus.TransientError,
                    ErrorMessage = FormatFriendlyError(ex)
                };
            }

            VrchatSessionHandoffDecision handoff = DesktopSessionHandoffEvaluator.Evaluate(
                sessionProbe,
                wasCloudAuthenticated: false,
                wasVrchatLoggedIn: false,
                switchedOrigin: false);
            OnPropertyChanged(nameof(IsEffectiveLocalDirect));

            if (handoff.ClearLoginFeedback)
            {
                LoginErrorMessage = string.Empty;
                LoginStatusMessage = string.Empty;
            }

            if (handoff.Target == VrchatHandoffTarget.MainWorkspace && sessionProbe.User != null)
            {
                ApplyCurrentUser(sessionProbe.User);
                IsVrchatLoggedIn = true;
                IsCloudAuthenticated = true;
                IsCloudConnected = true;
                GateStatusMessage = string.Empty;
                GateErrorMessage = string.Empty;
            }
            else if (handoff.Target == VrchatHandoffTarget.Stage2VrchatLogin)
            {
                IsVrchatLoggedIn = false;
                IsCloudAuthenticated = true;
                IsCloudConnected = true;
                GateStatusMessage = string.Empty;
                GateErrorMessage = string.Empty;
                return;
            }
            else
            {
                IsCloudConnected = false;
                IsCloudAuthenticated = false;
                IsVrchatLoggedIn = false;
                GateStatusMessage = string.Empty;
                GateErrorMessage = handoff.GateErrorMessage;
                return;
            }
        }
        finally
        {
            GateBusy = false;
        }

        // Instant local RSS .js cache hydration before live background fetch
        RssSnapshotBundle? cached = _cloud.TryLoadLocalCachedRssSnapshot();
        if (cached != null)
        {
            ApplyRssSnapshot(cached);
        }

        await RefreshAllInitialDataAsync(skipInitialUserFetch: true);
    }

    public async Task RefreshAllInitialDataAsync(bool skipInitialUserFetch = false)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        long sessionEpoch = CurrentSwrSessionEpoch;
        // 0ms instant disk SWR hydration before cloud roundtrips return
        HydrateStartupFromSwrCache();
        IsLoading = true;
        GlobalErrorMessage = string.Empty;
        try
        {
            // Parallel: pull fresh <10ms RSS .js chunks + fetch user memos + VRChat current user
            Task<RssSnapshotBundle> rssTask = _cloud.PullRssJsSnapshotAsync(_config, sinceSyncedAt: null, forceSync: false, _lifeCts.Token);
            Task<Dictionary<string, string>> memoTask = _cloud.FetchUserMemosAsync(_config, _lifeCts.Token);
            Task<CurrentUserProfile?> userTask = (skipInitialUserFetch && CurrentUser != null)
                ? Task.FromResult<CurrentUserProfile?>(CurrentUser)
                : _cloud.FetchCurrentVrchatUserAsync(_config, _lifeCts.Token);

            await Task.WhenAll(rssTask, memoTask, userTask);
            if (CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            IsCloudConnected = true;
            if (userTask.Result != null)
            {
                if (!ReferenceEquals(userTask.Result, CurrentUser))
                {
                    ApplyCurrentUser(userTask.Result);
                }
                IsVrchatLoggedIn = true;
            }

            _userMemos = memoTask.Result;
            string memoScope = CurrentSwrScopeKey;
            if (!string.IsNullOrEmpty(memoScope))
            {
                if (_userMemos.Count > 0)
                {
                    _swrCache.WriteIfChanged(memoScope, "user_memos", _userMemos, out _);
                }
                else
                {
                    _swrCache.Invalidate(memoScope, "user_memos");
                }
                MarkSwrCacheStatsDirty();
            }
            ApplyRssSnapshot(rssTask.Result);
            OnPropertyChanged(nameof(IsEffectiveLocalDirect));

            if (userTask.Result != null)
            {
                // Fetch full online + offline friends + favorites + world names via active route
                _ = LoadDirectVrchatFriendsWithParityAsync();
            }

            if (IsMainWorkspaceReady)
            {
                await RefreshActivePageAsync();
                UpdateLocalDiscordFromState();
                _ = RefreshCloudCorePresenceAsync(hydrateConfigs: true);
                _ = PulseCloudPresenceAndUptimeAsync(silent: true);
                _ = EnsureCloudTranslationApiLoadedAsync();
                _ = TriggerPostLoginPromptsOnceAsync();
            }
        }
        catch (OperationCanceledException) when (_lifeCts.IsCancellationRequested) { /* ignore */ }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
        }
        catch (Exception ex)
        {
            IsCloudConnected = false;
            HandleCloudOrGeneralError(ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyCurrentUser(CurrentUserProfile user)
    {
        string prevUid = (CurrentUser?.UserId ?? string.Empty).Trim();
        string nextUid = (user.UserId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(prevUid) &&
            !string.Equals(prevUid, nextUid, StringComparison.OrdinalIgnoreCase))
        {
            ResetVrchatSessionCollections();
            Interlocked.Exchange(ref _postLoginPromptRan, 0);
        }
        CurrentUser = user;
        OnPropertyChanged(nameof(IsCurrentUserBusyForNotifWarning));
        RefreshSwrCacheStats();
        OwnStatusSelection = user.Status;
        OwnStatusDescInput = user.StatusDescription;
        if (!string.IsNullOrWhiteSpace(user.AvatarThumbnailUrl))
        {
            _imageCache.LoadInto(user.AvatarThumbnailUrl, _config, bmp => CurrentUserAvatarBitmap = bmp);
        }
    }

    internal static TimeSpan ResolveRssTimerInterval(bool isStandaloneServer, bool isBackgroundSuspended)
    {
        if (!isStandaloneServer)
        {
            return TimeSpan.FromSeconds(60);
        }
        return isBackgroundSuspended ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(10);
    }

    internal TimeSpan RssTimerInterval => _rssTimer.Interval;

    internal void ApplyStandaloneServerMode(bool isStandalone)
    {
        bool changed = _config.IsStandaloneServer != isStandalone;
        if (changed)
        {
            _config.IsStandaloneServer = isStandalone;
            try
            {
                lock (_configSaveLock)
                {
                    DesktopConfig latest = _configStore.LoadConfig();
                    if (HmacSigner.IsSameCloudOrigin(latest.CloudUrl, _config.CloudUrl) &&
                        latest.IsStandaloneServer != isStandalone)
                    {
                        latest.IsStandaloneServer = isStandalone;
                        if (isStandalone)
                        {
                            latest.SyncIntervalSeconds = 0;
                            latest.WebSyncIntervalSeconds = 1;
                        }
                        _configStore.SaveConfig(latest);
                        _config = latest.Clone();
                    }
                }
            }
            catch { /* non-fatal persistence */ }
        }
        TimeSpan desired = ResolveRssTimerInterval(isStandalone, _isWindowBackgroundSuspended);
        if (_rssTimer.Interval != desired)
        {
            _rssTimer.Interval = desired;
        }
    }

    private void ApplyRssSnapshot(RssSnapshotBundle bundle)
    {
        if (bundle.IsStandaloneServer)
        {
            ApplyStandaloneServerMode(true);
        }
        if (!string.IsNullOrWhiteSpace(bundle.SyncedAt))
        {
            _lastRssSyncedAt = bundle.SyncedAt;
            LastRssSyncedText = FeedEntryItem.FormatShortTime(bundle.SyncedAt);
        }
        if (bundle.ChunksFetched > 0)
        {
            RssCachedChunksCount = bundle.ChunksFetched;
        }
        if (bundle.TotalUptimeSeconds > 0)
        {
            _totalUptimeBaseSeconds = bundle.TotalUptimeSeconds;
            _totalUptimeSyncedAt = DateTimeOffset.UtcNow;
        }
        if (bundle.Friends.Count > 0)
        {
            MergeFriendsList(bundle.Friends);
            _ = EnrichWorldAndGroupNamesAsync(AllFriends.ToList());
        }
        if (bundle.Feed.Count > 0)
        {
            MergeRecentFeedSnapshot(bundle.Feed);
        }
        if (bundle.Notifications.Count > 0)
        {
            Notifications.Clear();
            foreach (var n in bundle.Notifications) Notifications.Add(n);
            RebuildFilteredNotifications();
        }
        RebuildMutualFriendStats();
    }

    internal void MergeFriendsList(IEnumerable<FriendItem> incoming)
    {
        var map = AllFriends.ToDictionary(f => f.UserId, StringComparer.OrdinalIgnoreCase);
        foreach (FriendItem item in incoming)
        {
            if (string.IsNullOrWhiteSpace(item.UserId)) continue;
            if (_userMemos.TryGetValue(item.UserId, out string? memo))
            {
                item.Memo = memo;
            }
            if (map.TryGetValue(item.UserId, out FriendItem? existing))
            {
                if (string.Equals(existing.AvatarThumbnailUrl, item.AvatarThumbnailUrl, StringComparison.Ordinal))
                {
                    item.AvatarBitmap = existing.AvatarBitmap;
                }
                if (string.IsNullOrWhiteSpace(item.WorldName) &&
                    !string.IsNullOrWhiteSpace(existing.WorldName) &&
                    string.Equals(existing.Location, item.Location, StringComparison.OrdinalIgnoreCase))
                {
                    item.WorldName = existing.WorldName;
                }
                if (string.IsNullOrWhiteSpace(item.GroupName) &&
                    !string.IsNullOrWhiteSpace(existing.GroupName) &&
                    string.Equals(existing.Location, item.Location, StringComparison.OrdinalIgnoreCase))
                {
                    item.GroupName = existing.GroupName;
                }
                if (string.IsNullOrWhiteSpace(item.WorldThumbnailUrl) &&
                    !string.IsNullOrWhiteSpace(existing.WorldThumbnailUrl) &&
                    string.Equals(existing.EffectiveBackgroundWorldId, item.EffectiveBackgroundWorldId, StringComparison.OrdinalIgnoreCase))
                {
                    item.WorldThumbnailUrl = existing.WorldThumbnailUrl;
                    item.WorldBackgroundBitmap = existing.WorldBackgroundBitmap;
                }
                if (string.IsNullOrWhiteSpace(item.FavoriteGroup) && !string.IsNullOrWhiteSpace(existing.FavoriteGroup))
                {
                    item.FavoriteGroup = existing.FavoriteGroup;
                }
                if (item.OnlineForMs <= 0 && existing.OnlineForMs > 0) item.OnlineForMs = existing.OnlineForMs;
                if (item.LocationAtMs <= 0 && existing.LocationAtMs > 0 &&
                    string.Equals(existing.Location, item.Location, StringComparison.OrdinalIgnoreCase))
                {
                    item.LocationAtMs = existing.LocationAtMs;
                }
            }
            if (string.IsNullOrWhiteSpace(item.WorldName) &&
                !string.IsNullOrWhiteSpace(item.WorldId) &&
                _cloud.TryGetCachedWorldName(item.WorldId, out string cachedWorldName))
            {
                item.WorldName = cachedWorldName;
            }
            string bgWid = !string.IsNullOrWhiteSpace(item.EffectiveBackgroundWorldId) ? item.EffectiveBackgroundWorldId : item.WorldId;
            if (string.IsNullOrWhiteSpace(item.WorldThumbnailUrl) &&
                !string.IsNullOrWhiteSpace(bgWid) &&
                _cloud.TryGetCachedWorldThumbnailUrl(bgWid, out string cachedWorldThumb))
            {
                item.WorldThumbnailUrl = cachedWorldThumb;
            }
            map[item.UserId] = item;
        }
        ApplyLocalAndRemoteFavoriteFlags(map.Values);

        var ordered = map.Values
            .OrderByDescending(x => x.IsFavorite)
            .ThenByDescending(x => x.IsOnline)
            .ThenByDescending(x => x.IsActiveWeb)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Anti-flicker digest check: skip clearing/rebuilding visual collections when nothing actually changed.
        string digest = string.Join('|', ordered.Select(x =>
            $"{x.UserId}:{x.DisplayName}:{x.State}:{x.Status}:{x.StatusDescription}:{x.Location}:{x.TravelingToLocation}:{x.WorldName}:{x.GroupName}:{x.WorldThumbnailUrl}:{x.AvatarThumbnailUrl}:{x.IsFavorite}:{x.FavoriteGroup}:{x.Memo}"));
        if (string.Equals(digest, _lastFriendsDigest, StringComparison.Ordinal) && AllFriends.Count == ordered.Count)
        {
            EnsureMissingFriendAvatarsLoaded();
            EnsureLocationCardWorldBackgroundsLoaded(AllFriends);
            return;
        }
        _lastFriendsDigest = digest;

        AllFriends.Clear();
        bool loadOfflineAvatars = ShouldLoadOfflineFriendAvatars();
        int offlineAvatarsQueued = 0;
        const int MaxInitialOfflineAvatars = 64;
        foreach (FriendItem f in ordered)
        {
            AllFriends.Add(f);
            if (f.AvatarBitmap == null && !string.IsNullOrWhiteSpace(f.AvatarThumbnailUrl))
            {
                bool isPrioritized = f.IsOnline || f.IsActiveWeb || f.IsFavorite;
                if (!isPrioritized)
                {
                    if (!loadOfflineAvatars || offlineAvatarsQueued >= MaxInitialOfflineAvatars) continue;
                    offlineAvatarsQueued++;
                }
                FriendItem captured = f;
                _imageCache.LoadInto(captured.AvatarThumbnailUrl, _config, bmp => captured.AvatarBitmap = bmp, decodeWidth: 96);
            }
        }

        RebuildFriendSidebarGroups();
        RebuildFilteredFriendTable();
        CheckOnlineFriendNotifications();
        NotifySidebarGroupFlags();
    }

    private void CheckOnlineFriendNotifications()
    {
        var currentOnline = AllFriends.Where(f => f.IsOnline).ToList();
        if (!_hasHydratedInitialOnlineSet)
        {
            foreach (var f in currentOnline) _seenOnlineFriendIds.Add(f.UserId);
            _hasHydratedInitialOnlineSet = true;
            return;
        }
        var newlyOnline = currentOnline.Where(f => !_seenOnlineFriendIds.Contains(f.UserId)).ToList();
        _seenOnlineFriendIds.Clear();
        foreach (var f in currentOnline) _seenOnlineFriendIds.Add(f.UserId);
        if (newlyOnline.Count > 0)
        {
            string names = string.Join("、", newlyOnline.Take(3).Select(x => x.DisplayName));
            EmitDesktopNotificationAlert("online", $"好友上线提醒：{names} 已进入 VRChat");
        }
    }

    public void RebuildFriendSidebarGroups()
    {
        string q = (FriendFilterText ?? string.Empty).Trim();
        AllOnlineFriends.Clear();
        FavoriteOnlineFriends.Clear();
        OnlineFriends.Clear();
        ActiveWebFriends.Clear();
        OfflineFriends.Clear();
        var filteredOnline = new List<FriendItem>();

        foreach (FriendItem f in AllFriends)
        {
            if (f.IsOnline) AllOnlineFriends.Add(f);

            if (!string.IsNullOrEmpty(q) &&
                !f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !f.WorldName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !f.Memo.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (f.IsOnline) filteredOnline.Add(f);
            if (f.IsOnline && SidebarSplitFavoriteFriends && f.IsFavorite) FavoriteOnlineFriends.Add(f);
            else if (f.IsOnline) OnlineFriends.Add(f);
            else if (f.IsActiveWeb) ActiveWebFriends.Add(f);
            else if (SidebarShowOfflineFriends) OfflineFriends.Add(f);
        }

        RebuildSameInstanceAndGroupCollections(filteredOnline);
        RebuildVisibleOnlineFriends();
        RebuildLocationFriends();
    }

    public void RebuildSameInstanceAndGroupCollections(IReadOnlyList<FriendItem>? filteredOnlineSnapshot = null)
    {
        SameInstanceGroups.Clear();
        var sameInstanceCandidates = new Dictionary<string, WorldLocationGroup>(StringComparer.OrdinalIgnoreCase);

        static WorldLocationGroup CreateLocationGroup(FriendItem f, string key)
        {
            ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(key);
            bool isPrivate = parsed.IsPrivate;
            bool isTraveling = parsed.IsTraveling;
            string worldTitle = isPrivate
                ? "位于私人房间"
                : isTraveling
                    ? "正在传送"
                    : !string.IsNullOrWhiteSpace(f.WorldName)
                        ? f.WorldName
                        : (!string.IsNullOrWhiteSpace(parsed.WorldId) ? parsed.WorldId : key);
            return new WorldLocationGroup
            {
                Location = key,
                WorldId = parsed.WorldId,
                GroupId = parsed.GroupId ?? string.Empty,
                WorldName = worldTitle,
                InstanceLabel = !string.IsNullOrWhiteSpace(parsed.InstanceName) ? "#" + parsed.InstanceName : key,
                AccessTypeLabel = parsed.AccessTypeLabelZh,
                RegionCode = parsed.RegionUpper,
                RegionColorHex = parsed.RegionColorHex,
                IsPrivateRoom = isPrivate
            };
        }

        // 1:1 Web FriendsSidebar.vue SameInstance groups (>= 2 filtered online friends in same real world instance)
        if (SidebarGroupByInstance)
        {
            IEnumerable<FriendItem> sameInstanceSource = filteredOnlineSnapshot ?? FavoriteOnlineFriends.Concat(OnlineFriends);
            foreach (FriendItem f in sameInstanceSource)
            {
                if (f.IsRealWorldLocation && !string.IsNullOrWhiteSpace(f.Location))
                {
                    if (!sameInstanceCandidates.TryGetValue(f.Location, out WorldLocationGroup? sGrp))
                    {
                        sGrp = CreateLocationGroup(f, f.Location);
                        sameInstanceCandidates[f.Location] = sGrp;
                    }
                    sGrp.Friends.Add(f);
                }
            }
            foreach (var g in sameInstanceCandidates.Values
                .Where(x => x.Friends.Count > 1)
                .OrderByDescending(x => x.Friends.Count)
                .ThenBy(x => x.WorldName, StringComparer.OrdinalIgnoreCase))
            {
                SameInstanceGroups.Add(g);
            }
        }

        // Active group instances reflect ALL online friends (including favorites) currently in group instances.
        var groupBuckets = new Dictionary<string, (string GroupName, string WorldName, string Location, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (FriendItem f in AllOnlineFriends)
        {
            ParsedLocationInfo p = VrchatLocationParser.ParseLocation(f.Location);
            if (!p.IsRealInstance || string.IsNullOrWhiteSpace(p.GroupId)) continue;
            string grpId = p.GroupId!;
            string wName = !string.IsNullOrWhiteSpace(f.WorldName) ? f.WorldName : p.WorldId;
            string gName = !string.IsNullOrWhiteSpace(f.GroupName) ? f.GroupName : grpId;
            if (groupBuckets.TryGetValue(grpId, out var existing))
            {
                groupBuckets[grpId] = (
                    existing.GroupName == grpId && gName != grpId ? gName : existing.GroupName,
                    existing.WorldName,
                    existing.Location,
                    existing.Count + 1);
            }
            else
            {
                groupBuckets[grpId] = (gName, wName, f.Location, 1);
            }
        }
        ActiveGroupInstances.Clear();
        if (groupBuckets.Count > 0)
        {
            foreach (var kv in groupBuckets)
            {
                ActiveGroupInstances.Add(new ActiveGroupInstanceItem
                {
                    GroupId = kv.Key,
                    GroupName = kv.Value.GroupName,
                    WorldName = kv.Value.WorldName,
                    Location = kv.Value.Location,
                    MemberCount = kv.Value.Count
                });
            }
        }
        OnPropertyChanged(nameof(ActiveGroupInstancesCount));
        OnPropertyChanged(nameof(HasActiveGroupInstances));
    }

    private void RebuildFilteredFriendTable()
    {
        string q = (FriendTableSearch ?? string.Empty).Trim();
        string field = (FriendSearchField ?? "all").ToLowerInvariant();
        FilteredFriendTable.Clear();
        int rowIdx = 1;
        foreach (FriendItem f in AllFriends)
        {
            if (FriendListVipOnly && !f.IsFavorite) continue;
            if (FriendTableStatusFilter == "Online" && !f.IsOnline) continue;
            if (FriendTableStatusFilter == "Active" && !f.IsActiveWeb) continue;
            if (FriendTableStatusFilter == "Offline" && (f.IsOnline || f.IsActiveWeb)) continue;
            if (!string.IsNullOrEmpty(q))
            {
                bool matched = field switch
                {
                    "name" => f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase),
                    "memo" => f.Memo.Contains(q, StringComparison.OrdinalIgnoreCase),
                    "userid" => f.UserId.Contains(q, StringComparison.OrdinalIgnoreCase),
                    _ => f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         f.UserId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         f.StatusDescription.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         f.Memo.Contains(q, StringComparison.OrdinalIgnoreCase)
                };
                if (!matched) continue;
            }
            f.RowNumber = rowIdx++;
            FilteredFriendTable.Add(f);
        }
    }

    // --- Navigation & Per-Page Refresh Commands ---
    [RelayCommand]
    public async Task SelectNavAsync(string key)
    {
        if (!IsMainWorkspaceReady || string.IsNullOrWhiteSpace(key)) return;
        ActiveNavKey = key;
        await RefreshActivePageAsync();
    }

    [RelayCommand]
    public async Task RefreshActivePageAsync()
    {
        if (!_config.IsConfigured || !IsMainWorkspaceReady) return;
        GlobalErrorMessage = string.Empty;
        try
        {
            switch (ActiveNavKey)
            {
                case "feed":
                    await LoadFeedAsync();
                    break;
                case "friends_locations":
                    await PullCloudRssIncrementallyAsync(forceSync: false);
                    RebuildSameInstanceAndGroupCollections();
                    break;
                case "game_log":
                    if (!IsGameLogSessionsMode &&
                        string.IsNullOrWhiteSpace(GameLogSearchQuery) &&
                        GameLogPagination is { DateNavEnabled: true, DateNavInitialized: true, IsAllMode: false, IsViewingLatestDate: true, IsDateNavBusy: false })
                    {
                        await GameLogPagination.EnsureInitializedAsync(forceRefresh: true, SnapshotLifeToken());
                        if (Volatile.Read(ref _disposed) != 0 ||
                            !string.Equals(ActiveNavKey, "game_log", StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }
                    }
                    await LoadGameLogAsync();
                    break;
                case "player_list":
                    await LoadPlayerListAsync();
                    break;
                case "friend_list":
                    await LoadMissingFriendDetailsAsync();
                    break;
                case "favorites":
                    await LoadFavoritesAsync();
                    break;
                case "my_avatars":
                    await LoadMyAvatarsAsync();
                    break;
                case "friend_log":
                    await LoadFriendLogAsync();
                    break;
                case "moderation":
                    await LoadModerationAsync();
                    break;
                case "notifications":
                    await LoadNotificationsAsync();
                    break;
                case "charts":
                    await LoadChartsAsync();
                    break;
                case "gallery_tools":
                    if (IsToolsOscChatTab)
                    {
                        await EnsureChatTranslatorLoadedAsync();
                    }
                    else if (IsToolsGalleryTab)
                    {
                        await LoadGalleryAsync();
                    }
                    ProbeLocalHardwareAndPlugin(forceCacheScan: true);
                    break;
                case "osc_chat":
                    ActiveNavKey = "gallery_tools";
                    ActiveToolsTab = "osc_chat";
                    await EnsureChatTranslatorLoadedAsync();
                    break;
                case "settings":
                    await LoadCloudHubAsync();
                    OnCloudSettingsTabActivated(ActiveSettingsTab);
                    break;
            }
        }
        catch (OperationCanceledException) { /* ignore cancellation */ }
        catch (Exception ex)
        {
            HandleCloudOrGeneralError(ex);
        }
    }

    [RelayCommand]
    public Task PullCloudRssIncrementallyAsync(bool forceSync) =>
        PullCloudRssIncrementallyCoreAsync(forceSync);

    internal async Task<bool> PullCloudRssIncrementallyCoreAsync(bool forceSync)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return false;
        bool gameLogWatermarkAdvanced = false;
        try
        {
            CancellationToken ct = SnapshotLifeToken();
            RssSnapshotBundle snap = await _cloud.PullRssJsSnapshotAsync(_config, forceSync ? null : _lastRssSyncedAt, forceSync, ct);
            IsCloudConnected = true;
            if (snap.GameLogWatermark != null)
            {
                string nextWatermark = snap.GameLogWatermark.Trim();
                if (_lastObservedCloudGameLogWatermark != null &&
                    !string.IsNullOrEmpty(nextWatermark) &&
                    !string.Equals(_lastObservedCloudGameLogWatermark, nextWatermark, StringComparison.Ordinal))
                {
                    gameLogWatermarkAdvanced = true;
                }
                if (_lastObservedCloudGameLogWatermark == null || !string.IsNullOrEmpty(nextWatermark))
                {
                    _lastObservedCloudGameLogWatermark = nextWatermark;
                }
            }
            if (snap.Changed)
            {
                ApplyRssSnapshot(snap);
            }
            var (healthy, statusText) = await _cloud.FetchVrchatServiceStatusAsync(_config, ct);
            VrcServerHealthy = healthy;
            VrcServerStatusText = statusText;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            HandleCloudOrGeneralError(ex);
        }
        return gameLogWatermarkAdvanced;
    }

    [RelayCommand]
    public async Task TriggerParallelSyncNowAsync()
    {
        try
        {
            _pluginManager.SignalSyncNow();
            await PullCloudRssIncrementallyAsync(forceSync: true);
            if (Volatile.Read(ref _disposed) == 0)
            {
                if (string.Equals(ActiveNavKey, "player_list", StringComparison.OrdinalIgnoreCase))
                {
                    await LoadPlayerListAsync();
                }
                else if (string.Equals(ActiveNavKey, "game_log", StringComparison.OrdinalIgnoreCase))
                {
                    await RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
                }
            }
            ProbeLocalHardwareAndPlugin();
            GlobalStatusMessage = "数据同步已触发";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public Task LoadFeedAsync() => LookupFeedTableAsync();

    [RelayCommand]
    public Task LoadGameLogAsync() =>
        IsGameLogSessionsMode ? LoadGameLogSessionsAsync() : LookupGameLogTableAsync();

    internal async Task RefreshActiveGameLogSilentlyAsync(bool forceDateRefresh)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_config.IsConfigured || !IsMainWorkspaceReady) return;
        if (!string.Equals(ActiveNavKey, "game_log", StringComparison.OrdinalIgnoreCase)) return;
        if (!string.IsNullOrWhiteSpace(GameLogSearchQuery)) return;
        if (Interlocked.CompareExchange(ref _silentGameLogRefreshInFlight, 1, 0) != 0)
        {
            if (forceDateRefresh)
            {
                Interlocked.Exchange(ref _pendingForceGameLogRefresh, 1);
            }
            return;
        }

        CancellationToken ct = SnapshotLifeToken();
        if (ct.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _silentGameLogRefreshInFlight, 0);
            return;
        }

        bool runPendingFollowUp = false;
        try
        {
            if (IsGameLogSessionsMode)
            {
                // Preserve user's explicit session date filter or manually expanded session history (>20 segments).
                if (GameLogSessionsLoading || HasGameLogDateFilter || _sessionsRawLocations.Count > 20)
                {
                    return;
                }
                await LoadGameLogSessionsAsync(silent: true);
                return;
            }

            int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(GameLogPageSize);
            if (GameLogLoading || GameLogLoadingMore || GameLogPageIndex > 0 || GameLogEntries.Count > pageSize)
            {
                return;
            }

            if (GameLogPagination != null && GameLogPagination.DateNavEnabled && GameLogPagination.DateNavInitialized)
            {
                // Never disrupt users while calendar metadata is loading or while viewing an older recorded date.
                if (GameLogPagination.IsDateNavBusy)
                {
                    return;
                }
                if (!GameLogPagination.IsAllMode && !GameLogPagination.IsViewingLatestDate)
                {
                    return;
                }

                string todayLocal = DateTime.Now.ToString("yyyy-MM-dd");
                bool dateBehindToday = string.IsNullOrEmpty(GameLogPagination.LatestDay) ||
                                       string.CompareOrdinal(todayLocal, GameLogPagination.LatestDay) > 0;
                bool allowMidnightProbe = dateBehindToday &&
                                          (DateTimeOffset.UtcNow - _lastSilentGameLogDateProbeUtc) >= TimeSpan.FromMinutes(10);
                if (!GameLogPagination.IsAllMode && (forceDateRefresh || allowMidnightProbe))
                {
                    _lastSilentGameLogDateProbeUtc = DateTimeOffset.UtcNow;
                    await GameLogPagination.EnsureInitializedAsync(forceRefresh: true, ct);
                    if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested) return;

                    // Re-verify view state after awaiting date index in case user navigated away, started a non-silent load, or picked an older date.
                    if (!string.Equals(ActiveNavKey, "game_log", StringComparison.OrdinalIgnoreCase) ||
                        IsGameLogSessionsMode ||
                        GameLogLoading ||
                        GameLogLoadingMore ||
                        !string.IsNullOrWhiteSpace(GameLogSearchQuery) ||
                        GameLogPageIndex > 0 ||
                        GameLogEntries.Count > pageSize ||
                        GameLogPagination.IsDateNavBusy ||
                        (!GameLogPagination.IsAllMode && !GameLogPagination.IsViewingLatestDate))
                    {
                        return;
                    }
                }
            }

            await LookupGameLogTableAsync(silent: true);
        }
        catch (OperationCanceledException) { /* ignore cancellation */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            runPendingFollowUp = Interlocked.Exchange(ref _pendingForceGameLogRefresh, 0) == 1 &&
                                 Volatile.Read(ref _disposed) == 0 &&
                                 !ct.IsCancellationRequested;
            Interlocked.Exchange(ref _silentGameLogRefreshInFlight, 0);
        }

        if (runPendingFollowUp)
        {
            await RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
        }
    }

    [RelayCommand]
    public async Task LoadPlayerListAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        CancellationToken ct = SnapshotLifeToken();
        if (ct.IsCancellationRequested) return;

        int mySeq = Interlocked.Increment(ref _playerListLoadSeq);
        IsLoading = true;
        try
        {
            var (worldName, location, groupName, instanceJoinedMs, players, recentlyLeftUserIds) =
                await _cloud.FetchCurrentInstancePlayersAsync(_config, ct);
            if (mySeq != Volatile.Read(ref _playerListLoadSeq) || ct.IsCancellationRequested) return;

            string effectiveLocation = (location ?? string.Empty).Trim();

            // Refresh CurrentUser when room snapshot is empty or stale (>20s) so:
            // (a) agentless fallback ONLY uses a genuinely fresh live online location (never a stale ghost room after quitting VRChat),
            // (b) self status/statusDescription/avatar stays up-to-date while viewing PlayerList.
            bool needFreshUser = string.IsNullOrWhiteSpace(effectiveLocation) ||
                                 (DateTimeOffset.UtcNow - _lastCurrentUserRefreshUtc) > TimeSpan.FromSeconds(20);
            CurrentUserProfile? freshUser = null;
            if (needFreshUser && _config.IsConfigured)
            {
                try
                {
                    freshUser = await _cloud.FetchCurrentVrchatUserAsync(_config, ct);
                    if (mySeq != Volatile.Read(ref _playerListLoadSeq) || ct.IsCancellationRequested) return;
                    if (freshUser != null)
                    {
                        _lastCurrentUserRefreshUtc = DateTimeOffset.UtcNow;
                        bool avatarChanged = !string.Equals(CurrentUser?.AvatarThumbnailUrl, freshUser.AvatarThumbnailUrl, StringComparison.Ordinal);
                        CurrentUser = freshUser;
                        if ((CurrentUserAvatarBitmap == null || avatarChanged) && !string.IsNullOrWhiteSpace(freshUser.AvatarThumbnailUrl))
                        {
                            _imageCache.LoadInto(freshUser.AvatarThumbnailUrl, _config, bmp => CurrentUserAvatarBitmap = bmp);
                        }
                    }
                }
                catch (CloudUnauthorizedException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch { /* non-fatal: keep existing CurrentUser for display, do not synthesize ghost room */ }
            }

            if (string.IsNullOrWhiteSpace(effectiveLocation) &&
                freshUser != null &&
                VrchatLocationParser.ParseLocation(freshUser.Location).IsRealInstance)
            {
                effectiveLocation = freshUser.Location.Trim();
            }

            string previousWorldId = VrchatLocationParser.ParseLocation(CurrentInstanceLocation).WorldId ?? string.Empty;
            ParsedLocationInfo parsedLoc = VrchatLocationParser.ParseLocation(effectiveLocation);
            string nextWorldId = parsedLoc.IsRealInstance ? (parsedLoc.WorldId ?? string.Empty) : string.Empty;

            // Immediately clear previous world's thumbnail & metadata whenever leaving a room OR switching to a different worldId (1:1 Web instance.js:399-413)
            if (!parsedLoc.IsRealInstance || !string.Equals(previousWorldId, nextWorldId, StringComparison.OrdinalIgnoreCase))
            {
                ResetCurrentInstanceWorldMetadata();
            }

            CurrentInstanceLocation = effectiveLocation;
            CurrentInstanceGroupName = (groupName ?? string.Empty).Trim();
            CurrentInstanceJoinedAtUtcMs = instanceJoinedMs > 0
                ? instanceJoinedMs
                : (players.Count > 0 ? players.Min(x => x.JoinedAtUtcMs) : 0);

            if (string.IsNullOrWhiteSpace(effectiveLocation) || !parsedLoc.IsRealInstance)
            {
                CurrentInstanceWorldName = "—";
            }
            else
            {
                CurrentInstanceWorldName = !string.IsNullOrWhiteSpace(worldName)
                    ? worldName.Trim()
                    : (!string.IsNullOrWhiteSpace(parsedLoc.WorldId) ? parsedLoc.WorldId : effectiveLocation);
                string homeWorldId = VrchatLocationParser.ParseLocation(CurrentUser?.HomeLocation).WorldId ?? string.Empty;
                CurrentInstanceIsHomeWorld = !string.IsNullOrWhiteSpace(homeWorldId) &&
                                             string.Equals(homeWorldId, parsedLoc.WorldId, StringComparison.OrdinalIgnoreCase);
            }

            // Enrich players: Self (CurrentUser) + Friends (AllFriends) + same-instance online friends (minus recently left) + Strangers
            var friendById = AllFriends
                .Where(x => !string.IsNullOrWhiteSpace(x.UserId))
                .GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var friendByName = AllFriends
                .Where(x => !string.IsNullOrWhiteSpace(x.DisplayName))
                .GroupBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var blockedIds = new HashSet<string>(
                ModerationEntries.Where(m => string.Equals(m.Type, "block", StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.TargetUserId).Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);
            var mutedIds = new HashSet<string>(
                ModerationEntries.Where(m => string.Equals(m.Type, "mute", StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.TargetUserId).Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);

            var assembled = new List<InstancePlayerItem>();
            bool hasSelfInList = false;

            if (parsedLoc.IsRealInstance)
            {
                foreach (InstancePlayerItem raw in players)
                {
                    bool isSelf = IsCurrentUserMatch(raw.UserId, raw.DisplayName);
                    if (isSelf) hasSelfInList = true;
                    EnrichInstancePlayerItem(raw, isSelf, friendById, friendByName, blockedIds, mutedIds);
                    assembled.Add(raw);
                }

                // Ensure current user appears in a real active instance (1:1 Web instance.js:1333)
                if (CurrentUser != null && !hasSelfInList)
                {
                    var selfItem = new InstancePlayerItem
                    {
                        UserId = CurrentUser.UserId,
                        DisplayName = string.IsNullOrWhiteSpace(CurrentUser.DisplayName) ? CurrentUser.Username : CurrentUser.DisplayName,
                        JoinedAtUtcMs = CurrentInstanceJoinedAtUtcMs > 0 ? CurrentInstanceJoinedAtUtcMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };
                    EnrichInstancePlayerItem(selfItem, isSelf: true, friendById, friendByName, blockedIds, mutedIds);
                    assembled.Insert(0, selfItem);
                }

                // Supplement with online friends currently in the exact same real instance (skipping recentlyLeftUserIds)
                foreach (FriendItem f in AllFriends)
                {
                    if (!f.IsOnline || string.IsNullOrWhiteSpace(f.Location)) continue;
                    if (!string.Equals(f.Location, effectiveLocation, StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsCurrentUserMatch(f.UserId, f.DisplayName)) continue;
                    if (!string.IsNullOrWhiteSpace(f.UserId) && recentlyLeftUserIds.Contains(f.UserId)) continue;
                    bool already = assembled.Any(u =>
                        (!string.IsNullOrWhiteSpace(f.UserId) && string.Equals(u.UserId, f.UserId, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(f.DisplayName) && string.Equals(u.DisplayName, f.DisplayName, StringComparison.OrdinalIgnoreCase)));
                    if (!already)
                    {
                        var friendPlayer = new InstancePlayerItem
                        {
                            UserId = f.UserId,
                            DisplayName = f.DisplayName,
                            JoinedAtUtcMs = f.LocationAtMs > 0 ? f.LocationAtMs : (CurrentInstanceJoinedAtUtcMs > 0 ? CurrentInstanceJoinedAtUtcMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                        };
                        EnrichInstancePlayerItem(friendPlayer, isSelf: false, friendById, friendByName, blockedIds, mutedIds);
                        assembled.Add(friendPlayer);
                    }
                }
            }

            ApplySortedInstancePlayers(assembled);
            NotifyPlayerListCountsChanged();

            // Fetch real world metadata & thumbnail (fixes permanently missing world image/author/tags/capacity/dates)
            if (parsedLoc.IsRealInstance && !string.IsNullOrWhiteSpace(parsedLoc.WorldId))
            {
                await HydrateCurrentInstanceWorldMetadataAsync(parsedLoc.WorldId, effectiveLocation, mySeq, ct);
            }

            // Hydrate any non-friend players whose public profile is not yet cached (avatars, trust rank, status, platform, languages, bioLinks)
            var strangerPlayers = InstancePlayers
                .Where(p => !p.IsSelf && !p.IsFriend && !string.IsNullOrWhiteSpace(p.UserId) && string.IsNullOrWhiteSpace(p.TrustRank))
                .Take(24)
                .ToList();
            if (strangerPlayers.Count > 0)
            {
                _ = HydrateStrangerInstancePlayersAsync(strangerPlayers, mySeq, ct);
            }

            UpdateLocalDiscordFromState();
            await EvaluateAutoChangeStatusAsync();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            if (mySeq == Volatile.Read(ref _playerListLoadSeq))
            {
                IsLoading = false;
            }
        }
    }

    private bool IsCurrentUserMatch(string? userId, string? displayName)
    {
        if (CurrentUser == null) return false;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            return string.Equals(userId.Trim(), CurrentUser.UserId, StringComparison.OrdinalIgnoreCase);
        }
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            return string.Equals(displayName.Trim(), CurrentUser.DisplayName, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public void EnrichInstancePlayerItem(
        InstancePlayerItem p,
        bool isSelf,
        IReadOnlyDictionary<string, FriendItem> friendById,
        IReadOnlyDictionary<string, FriendItem> friendByName,
        IReadOnlySet<string> blockedIds,
        IReadOnlySet<string> mutedIds)
    {
        p.IsSelf = isSelf;
        if (isSelf && CurrentUser != null)
        {
            if (string.IsNullOrWhiteSpace(p.UserId)) p.UserId = CurrentUser.UserId;
            if (string.IsNullOrWhiteSpace(p.DisplayName)) p.DisplayName = CurrentUser.DisplayName;
            p.Status = CurrentUser.Status;
            p.StatusColorHex = FriendItem.ResolveStatusColor(CurrentUser.Status, isOnline: true, isActiveWeb: false);
            p.StatusDescription = CurrentUser.StatusDescription;
            p.TrustRank = CurrentUser.TrustRank;
            p.TrustColorHex = CurrentUser.TrustColorHex;
            p.PlatformRaw = Batch1ImageProcessor.ResolveActiveInstancePlatformRaw(CurrentUser.Platform, CurrentUser.LastPlatform);
            p.PlatformText = ResolvePlayerPlatformLabel(p.PlatformRaw);
            p.LanguagesLabel = CurrentUser.LanguagesLabel;
            p.SetBioLinks(CurrentUser.BioLinks);
            p.AgeVerified = CurrentUser.AgeVerified;
            p.Note = CurrentUser.Note;
            if (_userMemos.TryGetValue(CurrentUser.UserId, out string? selfMemo)) p.Memo = selfMemo;
            p.AvatarThumbnailUrl = CurrentUser.AvatarThumbnailUrl;
            p.AvatarBitmap = CurrentUserAvatarBitmap;
            if (p.AvatarBitmap == null && !string.IsNullOrWhiteSpace(p.AvatarThumbnailUrl))
            {
                InstancePlayerItem cap = p;
                _imageCache.LoadInto(cap.AvatarThumbnailUrl, _config, bmp => cap.AvatarBitmap = bmp);
            }
            return;
        }

        FriendItem? f = null;
        if (!string.IsNullOrWhiteSpace(p.UserId)) friendById.TryGetValue(p.UserId, out f);
        if (f == null && !string.IsNullOrWhiteSpace(p.DisplayName)) friendByName.TryGetValue(p.DisplayName, out f);

        if (f != null)
        {
            if (string.IsNullOrWhiteSpace(p.UserId)) p.UserId = f.UserId;
            p.IsFriend = true;
            p.IsFavorite = f.IsFavorite;
            p.Status = f.Status;
            p.StatusColorHex = f.StatusColorHex;
            p.StatusDescription = f.StatusDescription;
            p.TrustRank = f.TrustRank;
            p.TrustColorHex = f.TrustColorHex;
            p.PlatformRaw = Batch1ImageProcessor.ResolveActiveInstancePlatformRaw(f.Platform, f.LastPlatform);
            p.PlatformText = ResolvePlayerPlatformLabel(p.PlatformRaw);
            p.LanguagesLabel = f.LanguagesLabel;
            p.SetBioLinks(f.BioLinks);
            p.AgeVerified = f.AgeVerified;
            p.Note = f.Note;
            p.Memo = !string.IsNullOrWhiteSpace(f.Memo)
                ? f.Memo
                : (_userMemos.TryGetValue(f.UserId, out string? m) ? m : string.Empty);
            p.AvatarThumbnailUrl = f.AvatarThumbnailUrl;
            p.AvatarBitmap = f.AvatarBitmap;
            p.IsBlocked = !string.IsNullOrWhiteSpace(f.UserId) && blockedIds.Contains(f.UserId);
            p.IsMuted = !string.IsNullOrWhiteSpace(f.UserId) && mutedIds.Contains(f.UserId);
            if (p.AvatarBitmap == null && !string.IsNullOrWhiteSpace(p.AvatarThumbnailUrl))
            {
                InstancePlayerItem cap = p;
                _imageCache.LoadInto(cap.AvatarThumbnailUrl, _config, bmp => cap.AvatarBitmap = bmp);
            }
            return;
        }

        // Stranger: apply fresh cached public profile immediately if available
        if (!string.IsNullOrWhiteSpace(p.UserId))
        {
            p.IsBlocked = blockedIds.Contains(p.UserId);
            p.IsMuted = mutedIds.Contains(p.UserId);
            if (_userMemos.TryGetValue(p.UserId, out string? memo)) p.Memo = memo;
            if (_playerPublicProfileCache.TryGetValue(p.UserId, out var cachedEntry) &&
                cachedEntry.ExpiresAtUtc > DateTimeOffset.UtcNow)
            {
                ApplyPublicProfileJsonToInstancePlayer(p, cachedEntry.Profile);
            }
        }
    }

    private void ApplyPublicProfileJsonToInstancePlayer(InstancePlayerItem p, JObject o)
    {
        FriendItem parsed = CloudWorkerClient.ParseFriendObject(o);
        if (!string.IsNullOrWhiteSpace(parsed.DisplayName) && parsed.DisplayName != "Unknown")
            p.DisplayName = parsed.DisplayName;
        p.Status = parsed.Status;
        p.StatusColorHex = FriendItem.ResolveStatusColor(parsed.Status, isOnline: true, isActiveWeb: false);
        p.StatusDescription = parsed.StatusDescription;
        p.TrustRank = parsed.TrustRank;
        p.TrustColorHex = parsed.TrustColorHex;
        p.PlatformRaw = Batch1ImageProcessor.ResolveActiveInstancePlatformRaw(parsed.Platform, parsed.LastPlatform);
        p.PlatformText = ResolvePlayerPlatformLabel(p.PlatformRaw);
        p.LanguagesLabel = parsed.LanguagesLabel;
        p.SetBioLinks(parsed.BioLinks);
        p.AgeVerified = parsed.AgeVerified ||
                        string.Equals(o.Value<string>("ageVerificationStatus"), "18+", StringComparison.OrdinalIgnoreCase);
        p.Note = parsed.Note;
        p.AvatarThumbnailUrl = parsed.AvatarThumbnailUrl;
        if (p.AvatarBitmap == null && !string.IsNullOrWhiteSpace(p.AvatarThumbnailUrl))
        {
            InstancePlayerItem cap = p;
            _imageCache.LoadInto(cap.AvatarThumbnailUrl, _config, bmp => cap.AvatarBitmap = bmp);
        }
    }

    private static string ResolvePlayerPlatformLabel(string? rawPlatform) => (rawPlatform ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "standalonewindows" => "PC",
        "android" => "Quest",
        "ios" => "iOS",
        "web" or "offline" => string.Empty,
        _ => string.IsNullOrWhiteSpace(rawPlatform) ? string.Empty : rawPlatform.Trim()
    };

    private async Task HydrateCurrentInstanceWorldMetadataAsync(string worldId, string location, int expectedSeq, CancellationToken ct)
    {
        WorldDetailPayload? world = null;
        if (_playerListWorldCache.TryGetValue(worldId, out var cached) &&
            cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            world = cached.Payload;
        }
        else
        {
            var (ok, _, fetched) = await _cloud.FetchWorldFullAsync(_config, worldId, location, ct);
            if (expectedSeq != Volatile.Read(ref _playerListLoadSeq) || ct.IsCancellationRequested) return;
            if (ok && fetched != null)
            {
                CachePlayerListWorld(worldId, fetched);
                world = fetched;
            }
        }
        if (world == null || expectedSeq != Volatile.Read(ref _playerListLoadSeq) || ct.IsCancellationRequested) return;
        ApplyCurrentInstanceWorldPayload(world, expectedSeq);
    }

    public void ApplyCurrentInstanceWorldPayload(WorldDetailPayload world, int? expectedSeq = null)
    {
        if (!string.IsNullOrWhiteSpace(world.Name)) CurrentInstanceWorldName = world.Name;
        CurrentInstanceAuthorId = world.AuthorId ?? string.Empty;
        CurrentInstanceAuthorName = world.AuthorName ?? string.Empty;
        CurrentInstanceWorldDescription = world.Description ?? string.Empty;
        CurrentInstanceWorldImageUrl = !string.IsNullOrWhiteSpace(world.ImageUrl)
            ? world.ImageUrl
            : world.ThumbnailImageUrl;

        bool isLabs = world.Tags.Any(t => string.Equals(t, "system_labs", StringComparison.OrdinalIgnoreCase)) ||
                      (!string.IsNullOrWhiteSpace(world.LabsPublicationDate) &&
                       !string.Equals(world.LabsPublicationDate, "none", StringComparison.OrdinalIgnoreCase) &&
                       (string.IsNullOrWhiteSpace(world.PublicationDate) ||
                        string.Equals(world.PublicationDate, "none", StringComparison.OrdinalIgnoreCase)));
        CurrentInstanceReleaseBadgeText = isLabs
            ? "Labs"
            : (string.Equals(world.ReleaseStatus, "public", StringComparison.OrdinalIgnoreCase)
                ? "公开"
                : (string.Equals(world.ReleaseStatus, "private", StringComparison.OrdinalIgnoreCase) ? "私有" : string.Empty));

        CurrentInstanceIsPc = world.PlatformPackages.Any(p => string.Equals(p.Platform, "standalonewindows", StringComparison.OrdinalIgnoreCase));
        CurrentInstanceIsAndroid = world.PlatformPackages.Any(p => string.Equals(p.Platform, "android", StringComparison.OrdinalIgnoreCase));
        CurrentInstanceIsIos = world.PlatformPackages.Any(p => string.Equals(p.Platform, "ios", StringComparison.OrdinalIgnoreCase));
        CurrentInstanceAvatarScalingDisabled = world.Tags.Any(t => string.Equals(t, "feature_avatar_scaling_disabled", StringComparison.OrdinalIgnoreCase));

        var tagsSummary = new List<string>();
        if (!string.IsNullOrWhiteSpace(CurrentInstanceReleaseBadgeText)) tagsSummary.Add(CurrentInstanceReleaseBadgeText);
        if (CurrentInstanceIsPc) tagsSummary.Add("PC");
        if (CurrentInstanceIsAndroid) tagsSummary.Add("Android");
        if (CurrentInstanceIsIos) tagsSummary.Add("iOS");
        CurrentInstanceWorldTags = string.Join(" · ", tagsSummary);

        // 1:1 Web PlayerList.vue:134-137 -> recommendedCapacity (capacity)
        CurrentInstanceCapacityText = world.RecommendedCapacity > 0 && world.Capacity > 0
            ? $"{world.RecommendedCapacity} ({world.Capacity})"
            : (world.Capacity > 0 ? $"{world.Capacity}" : "—");
        CurrentInstanceUpdatedText = Batch1ImageProcessor.FormatWorldLongTimestamp(world.UpdatedAt);
        CurrentInstanceCreatedText = Batch1ImageProcessor.FormatWorldLongTimestamp(world.CreatedAt);

        string thumbUrl = !string.IsNullOrWhiteSpace(world.ThumbnailImageUrl) ? world.ThumbnailImageUrl : world.ImageUrl;
        if (string.IsNullOrWhiteSpace(thumbUrl))
        {
            CurrentInstanceWorldThumbBitmap = null;
            return;
        }

        string expectedWid = world.WorldId;
        int seqGate = expectedSeq ?? Volatile.Read(ref _playerListLoadSeq);
        _imageCache.LoadInto(thumbUrl, _config, bmp =>
        {
            if (Volatile.Read(ref _disposed) != 0 || seqGate != Volatile.Read(ref _playerListLoadSeq)) return;
            if (string.Equals(VrchatLocationParser.ParseLocation(CurrentInstanceLocation).WorldId, expectedWid, StringComparison.OrdinalIgnoreCase))
            {
                CurrentInstanceWorldThumbBitmap = bmp;
            }
        });
    }

    private async Task HydrateStrangerInstancePlayersAsync(List<InstancePlayerItem> targets, int expectedSeq, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested) return;
        try
        {
            DesktopConfig cfgSnapshot = _config.Clone();
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = targets.Select(async p =>
            {
                bool acquired = false;
                try
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    acquired = true;
                    if (expectedSeq != Volatile.Read(ref _playerListLoadSeq) || ct.IsCancellationRequested)
                        return (p, (JObject?)null);
                    JObject? profile = await _cloud.FetchUserPublicProfileAsync(cfgSnapshot, p.UserId, ct).ConfigureAwait(false);
                    return (p, profile);
                }
                catch (OperationCanceledException) { return (p, (JObject?)null); }
                catch (ObjectDisposedException) { return (p, (JObject?)null); }
                catch { return (p, (JObject?)null); }
                finally
                {
                    if (acquired) gate.Release();
                }
            });
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested || expectedSeq != Volatile.Read(ref _playerListLoadSeq))
                return;

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested || expectedSeq != Volatile.Read(ref _playerListLoadSeq))
                    return;
                bool updated = false;
                foreach (var (player, profile) in results)
                {
                    if (profile == null) continue;
                    CachePlayerPublicProfile(player.UserId, profile);
                    ApplyPublicProfileJsonToInstancePlayer(player, profile);
                    updated = true;
                }
                // Re-apply active column sort when rank/displayName/icon changed after hydration
                if (updated && !string.Equals(PlayerListSortColumn, "timer", StringComparison.OrdinalIgnoreCase))
                {
                    ApplySortedInstancePlayers(InstancePlayers.ToList());
                }
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (ObjectDisposedException) { /* ignore */ }
        catch { /* non-fatal background enrichment */ }
    }

    private void ApplySortedInstancePlayers(IEnumerable<InstancePlayerItem> items)
    {
        List<InstancePlayerItem> sorted = Batch1ImageProcessor.SortInstancePlayers(items, PlayerListSortColumn, PlayerListSortDesc);
        InstancePlayers.Clear();
        foreach (InstancePlayerItem item in sorted) InstancePlayers.Add(item);
    }

    private void NotifyPlayerListCountsChanged()
    {
        OnPropertyChanged(nameof(CurrentInstancePlayerCount));
        OnPropertyChanged(nameof(CurrentInstanceFriendCount));
        OnPropertyChanged(nameof(HasCurrentInstancePlayers));
        OnPropertyChanged(nameof(HasCurrentInstanceFriends));
        OnPropertyChanged(nameof(CurrentInstanceFriendCountParenText));
        OnPropertyChanged(nameof(CurrentInstanceLocationDisplay));
        OnPropertyChanged(nameof(CurrentInstanceTimerText));
    }

    [RelayCommand]
    public void TogglePlayerListSort(string? column)
    {
        string col = (column ?? "timer").Trim().ToLowerInvariant();
        if (string.Equals(PlayerListSortColumn, col, StringComparison.OrdinalIgnoreCase))
        {
            PlayerListSortDesc = !PlayerListSortDesc;
        }
        else
        {
            PlayerListSortColumn = col;
            PlayerListSortDesc = string.Equals(col, "icon", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(col, "timer", StringComparison.OrdinalIgnoreCase);
        }
        ApplySortedInstancePlayers(InstancePlayers.ToList());
    }

    [RelayCommand]
    public void OpenCurrentInstanceAuthorDetail()
    {
        if (string.IsNullOrWhiteSpace(CurrentInstanceAuthorId)) return;
        FriendItem? match = AllFriends.FirstOrDefault(f => string.Equals(f.UserId, CurrentInstanceAuthorId, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            OpenUserDetail(match);
            return;
        }
        OpenUserDetail(new FriendItem
        {
            UserId = CurrentInstanceAuthorId,
            DisplayName = string.IsNullOrWhiteSpace(CurrentInstanceAuthorName) ? CurrentInstanceAuthorId : CurrentInstanceAuthorName
        });
    }

    public async Task OpenCurrentInstanceWorldImagePreviewAsync()
    {
        if (DialogHost == null) return;
        if (CurrentInstanceWorldThumbBitmap == null && string.IsNullOrWhiteSpace(CurrentInstanceWorldImageUrl)) return;
        await DialogHost.OpenFullscreenPreviewAsync(CurrentInstanceWorldThumbBitmap, CurrentInstanceWorldImageUrl);
    }

    public void OpenInstancePlayerProfile(InstancePlayerItem? p)
    {
        if (p == null) return;
        if (p.IsSelf || IsCurrentUserMatch(p.UserId, p.DisplayName))
        {
            OpenCurrentUserDetail();
            return;
        }
        FriendItem? match = !string.IsNullOrWhiteSpace(p.UserId)
            ? AllFriends.FirstOrDefault(f => string.Equals(f.UserId, p.UserId, StringComparison.OrdinalIgnoreCase))
            : AllFriends.FirstOrDefault(f => string.Equals(f.DisplayName, p.DisplayName, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            OpenUserDetail(match);
            return;
        }
        if (!string.IsNullOrWhiteSpace(p.UserId))
        {
            OpenUserDetail(new FriendItem
            {
                UserId = p.UserId,
                DisplayName = p.DisplayName,
                TrustRank = p.TrustRank,
                TrustColorHex = p.TrustColorHex,
                Status = p.Status,
                StatusDescription = p.StatusDescription,
                Platform = p.PlatformRaw,
                LanguagesLabel = p.LanguagesLabel,
                AvatarThumbnailUrl = p.AvatarThumbnailUrl,
                AvatarBitmap = p.AvatarBitmap,
                Note = p.Note,
                Memo = p.Memo,
                Location = CurrentInstanceLocation,
                WorldName = CurrentInstanceWorldName
            });
            return;
        }
        if (!string.IsNullOrWhiteSpace(p.DisplayName))
        {
            SearchKind = "user";
            SearchQuery = p.DisplayName;
            ActiveNavKey = "search";
            GlobalStatusMessage = $"该玩家缺少用户编号，已为您填入搜索框查找「{p.DisplayName}」";
        }
    }

    private async Task EvaluateAutoChangeStatusAsync()
    {
        // Never mutate VRChat status when not actually in a live instance (prevents 0-player false "alone" trigger).
        if (!AutoStatusEnabled || CurrentUser == null || !_config.IsConfigured || !HasCurrentInstanceWorld || InstancePlayers.Count <= 0)
            return;
        int othersCount = Math.Max(0, InstancePlayers.Count - 1);
        string desired = othersCount == 0
            ? AutoStatusAloneTarget
            : (InstancePlayers.Count >= AutoStatusPlayerThreshold ? AutoStatusBusyTarget : string.Empty);
        if (string.IsNullOrWhiteSpace(desired) || string.Equals(CurrentUser.Status, desired, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            bool ok = await _cloud.UpdateOwnVrchatStatusAsync(_config, CurrentUser.UserId, desired, CurrentUser.StatusDescription, _lifeCts.Token);
            if (ok)
            {
                CurrentUser.Status = desired;
                OwnStatusSelection = desired;
                OnPropertyChanged(nameof(CurrentUser));
                OnPropertyChanged(nameof(CurrentUserStatusColorHex));
                OnPropertyChanged(nameof(IsCurrentUserBusyForNotifWarning));
                GlobalStatusMessage = $"已根据自动状态规则切换为：{desired}";
            }
        }
        catch { /* non-fatal auto status attempt */ }
    }

    [RelayCommand]
    public async Task LoadMissingFriendDetailsAsync()
    {
        if (!_config.IsConfigured)
        {
            RebuildFilteredFriendTable();
            return;
        }
        IsLoading = true;
        try
        {
            var missing = AllFriends
                .Where(f => !string.IsNullOrWhiteSpace(f.UserId) && (string.IsNullOrWhiteSpace(f.DateJoined) || string.IsNullOrWhiteSpace(f.LanguagesLabel)))
                .Take(20)
                .ToList();
            int updated = 0;
            foreach (FriendItem f in missing)
            {
                JObject? profile = await _cloud.FetchUserPublicProfileAsync(_config, f.UserId, _lifeCts.Token);
                if (profile == null) continue;
                f.DateJoined = profile.Value<string>("date_joined") ?? f.DateJoined;
                f.Bio = profile.Value<string>("bio") ?? f.Bio;
                string[] tags = profile["tags"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray() ?? Array.Empty<string>();
                string langs = string.Join(", ", tags
                    .Where(t => t.StartsWith("language_", StringComparison.OrdinalIgnoreCase))
                    .Select(t => t["language_".Length..].ToUpperInvariant())
                    .Take(3));
                if (!string.IsNullOrWhiteSpace(langs)) f.LanguagesLabel = langs;
                updated++;
            }
            RebuildFilteredFriendTable();
            GlobalStatusMessage = updated > 0 ? $"已从 VRChat 补全 {updated} 位好友的缺失资料" : "好友资料已为最新";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task ExecuteSearchAsync()
    {
        SearchPageIndex = 0;
        await ExecuteSearchPageAsync();
    }

    private int _favoritesLoadEpoch;
    private int _myAvatarsLoadEpoch;
    private int _friendLogLoadEpoch;
    private int _moderationLoadEpoch;
    private int _notificationsLoadEpoch;
    private int _hotWorldsLoadEpoch;

    [RelayCommand]
    public async Task LoadFavoritesAsync()
    {
        int epoch = Interlocked.Increment(ref _favoritesLoadEpoch);
        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        string? hydratedHash = null;
        if (!string.IsNullOrEmpty(swrScope) &&
            FavoriteItems.Count == 0 &&
            _swrCache.TryRead<SwrFavoritesOnlineSnapshot>(swrScope, "favorites_online", out var cachedFav, out string cHash) &&
            cachedFav != null && cachedFav.Items.Count > 0)
        {
            hydratedHash = cHash;
            _onlineFavoriteGroupsCatalog.Clear();
            _onlineFavoriteGroupsCatalog.AddRange(cachedFav.Groups);
            FavoriteItems.Clear();
            foreach (FavoriteCardItem item in cachedFav.Items)
            {
                FavoriteItems.Add(item);
                if (item.IsFriend && !string.IsNullOrWhiteSpace(item.TargetId))
                {
                    _friendFavoriteIds[item.TargetId] = item.Id;
                    if (!string.IsNullOrWhiteSpace(item.GroupName)) _friendFavoriteGroups[item.TargetId] = item.GroupName.Trim();
                }
            }
            RebuildFavoritesSplitView();
            EnsureActiveFavoriteThumbnailsLoaded();
        }
        IsLoading = hydratedHash == null;
        GlobalErrorMessage = string.Empty;
        try
        {
            Task<OnlineFavoritesBundle> onlineTask = _cloud.FetchOnlineFavoritesBundleAsync(_config, _lifeCts.Token);
            Task<LocalCloudFavoritesBundle> localTask = _config.IsConfigured
                ? FetchLocalFavoritesSafeAsync(_lifeCts.Token)
                : Task.FromResult(new LocalCloudFavoritesBundle());

            await Task.WhenAll(onlineTask, localTask);
            if (epoch != Volatile.Read(ref _favoritesLoadEpoch) ||
                _lifeCts.IsCancellationRequested ||
                (!string.IsNullOrEmpty(swrScope) && !IsSwrContextValid(swrScope, sessionEpoch)) ||
                CurrentSwrSessionEpoch != sessionEpoch)
            {
                return;
            }

            OnlineFavoritesBundle online = onlineTask.Result;
            LocalCloudFavoritesBundle local = localTask.Result;

            var friendMap = AllFriends
                .Where(f => !string.IsNullOrWhiteSpace(f.UserId))
                .GroupBy(f => f.UserId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var onlineWorldMap = online.Items
                .Where(x => x.IsWorld && !string.IsNullOrWhiteSpace(x.TargetId))
                .GroupBy(x => x.TargetId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var onlineAvatarMap = online.Items
                .Where(x => x.IsAvatar && !string.IsNullOrWhiteSpace(x.TargetId))
                .GroupBy(x => x.TargetId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var ownAvatarMap = MyAvatars
                .Where(a => !string.IsNullOrWhiteSpace(a.Id))
                .GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            void EnrichCard(FavoriteCardItem card)
            {
                if (string.IsNullOrWhiteSpace(card.TargetId)) return;
                if (card.IsFriend)
                {
                    if (!friendMap.TryGetValue(card.TargetId, out FriendItem? f)) return;
                    if (!string.IsNullOrWhiteSpace(f.DisplayName)) card.Name = f.DisplayName;
                    card.Subtitle = f.IsOnline
                        ? f.LocationDisplay
                        : (!string.IsNullOrWhiteSpace(f.StatusDescription) ? f.StatusDescription : (f.IsActiveWeb ? "网页活跃" : "离线"));
                    if (!string.IsNullOrWhiteSpace(f.AvatarThumbnailUrl)) card.ThumbnailUrl = f.AvatarThumbnailUrl;
                    if (f.AvatarBitmap != null) card.ThumbnailBitmap = f.AvatarBitmap;
                    return;
                }
                if (card.IsWorld)
                {
                    if (onlineWorldMap.TryGetValue(card.TargetId, out FavoriteCardItem? ow))
                    {
                        if (string.IsNullOrWhiteSpace(card.Name) || string.Equals(card.Name, card.TargetId, StringComparison.OrdinalIgnoreCase))
                            card.Name = ow.Name;
                        if (string.IsNullOrWhiteSpace(card.Subtitle)) card.Subtitle = ow.Subtitle;
                        if (string.IsNullOrWhiteSpace(card.ThumbnailUrl)) card.ThumbnailUrl = ow.ThumbnailUrl;
                        if (card.OnlineCount <= 0) card.OnlineCount = ow.OnlineCount;
                    }
                    else if ((string.IsNullOrWhiteSpace(card.Name) || string.Equals(card.Name, card.TargetId, StringComparison.OrdinalIgnoreCase)) &&
                             _cloud.TryGetCachedWorldName(card.TargetId, out string cachedWorldName) &&
                             !string.IsNullOrWhiteSpace(cachedWorldName))
                    {
                        card.Name = cachedWorldName;
                    }
                    return;
                }
                if (card.IsAvatar)
                {
                    if (onlineAvatarMap.TryGetValue(card.TargetId, out FavoriteCardItem? oa))
                    {
                        if (string.IsNullOrWhiteSpace(card.Name) || string.Equals(card.Name, card.TargetId, StringComparison.OrdinalIgnoreCase))
                            card.Name = oa.Name;
                        if (string.IsNullOrWhiteSpace(card.Subtitle)) card.Subtitle = oa.Subtitle;
                        if (string.IsNullOrWhiteSpace(card.ThumbnailUrl)) card.ThumbnailUrl = oa.ThumbnailUrl;
                    }
                    else if (ownAvatarMap.TryGetValue(card.TargetId, out AvatarCardItem? ownAv))
                    {
                        if (string.IsNullOrWhiteSpace(card.Name) || string.Equals(card.Name, card.TargetId, StringComparison.OrdinalIgnoreCase))
                            card.Name = ownAv.Name;
                        if (string.IsNullOrWhiteSpace(card.Subtitle)) card.Subtitle = ownAv.AuthorName;
                        if (string.IsNullOrWhiteSpace(card.ThumbnailUrl)) card.ThumbnailUrl = ownAv.ThumbnailUrl;
                        if (card.ThumbnailBitmap == null && ownAv.ThumbnailBitmap != null) card.ThumbnailBitmap = ownAv.ThumbnailBitmap;
                    }
                }
            }

            if (online.OnlineLoadSucceeded)
            {
                var enrichedItems = new List<FavoriteCardItem>(online.Items.Count);
                foreach (FavoriteCardItem item in online.Items)
                {
                    EnrichCard(item);
                    enrichedItems.Add(item);
                }

                bool needRebuildOnline = true;
                if (!string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch))
                {
                    bool diskChanged = _swrCache.WriteIfChanged(swrScope, "favorites_online", new SwrFavoritesOnlineSnapshot
                    {
                        Groups = online.Groups.ToList(),
                        Items = enrichedItems
                    }, out string newHash);
                    MarkSwrCacheStatsDirty();
                    if (!diskChanged && hydratedHash != null &&
                        string.Equals(hydratedHash, newHash, StringComparison.Ordinal) &&
                        FavoriteItems.Count == enrichedItems.Count)
                    {
                        needRebuildOnline = false;
                    }
                }

                if (needRebuildOnline)
                {
                    _onlineFavoriteGroupsCatalog.Clear();
                    _onlineFavoriteGroupsCatalog.AddRange(online.Groups);

                    FavoriteItems.Clear();
                    _friendFavoriteIds.Clear();
                    _friendFavoriteGroups.Clear();
                    foreach (FavoriteCardItem item in enrichedItems)
                    {
                        FavoriteItems.Add(item);
                        if (item.IsFriend && !string.IsNullOrWhiteSpace(item.TargetId))
                        {
                            _friendFavoriteIds[item.TargetId] = item.Id;
                            if (!string.IsNullOrWhiteSpace(item.GroupName))
                            {
                                _friendFavoriteGroups[item.TargetId] = item.GroupName.Trim();
                            }
                        }
                    }
                    _hasLoadedRemoteFavorites = true;
                    ApplyLocalAndRemoteFavoriteFlags(AllFriends);
                    RebuildLocationFriends();
                }
                else
                {
                    _hasLoadedRemoteFavorites = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(online.ErrorMessage))
            {
                GlobalErrorMessage = $"在线收藏加载失败：{online.ErrorMessage}";
            }

            // Reconcile cloud-synced local favorites from `/api/bootstrap?part=favorites` authoritatively
            // so deleted items never resurrect and switching accounts never leaks stale local buckets.
            bool localChanged = false;
            if (local.CloudLoadSucceeded)
            {
                var preservedEmptyKeys = _localFavoriteBuckets
                    .Where(kv => kv.Value.Count == 0)
                    .Select(kv => kv.Key)
                    .ToList();
                var rebuilt = new Dictionary<string, List<FavoriteCardItem>>(StringComparer.OrdinalIgnoreCase);
                foreach (string emptyKey in preservedEmptyKeys)
                {
                    rebuilt[emptyKey] = new List<FavoriteCardItem>();
                }
                void PopulateCloudCategory(IEnumerable<FavoriteCardItem> cloudItems, string cat)
                {
                    foreach (FavoriteCardItem item in cloudItems)
                    {
                        string grpName = string.IsNullOrWhiteSpace(item.GroupName) ? "默认分组" : item.GroupName.Trim();
                        string bucketKey = Services.Batch1ImageProcessor.BuildLocalFavoriteBucketKey(cat, grpName);
                        if (!rebuilt.TryGetValue(bucketKey, out List<FavoriteCardItem>? bucket))
                        {
                            bucket = new List<FavoriteCardItem>();
                            rebuilt[bucketKey] = bucket;
                        }
                        if (!bucket.Any(x => string.Equals(x.TargetId, item.TargetId, StringComparison.OrdinalIgnoreCase)))
                        {
                            EnrichCard(item);
                            bucket.Add(item);
                        }
                    }
                }
                PopulateCloudCategory(local.Friends, "friend");
                PopulateCloudCategory(local.Worlds, "world");
                PopulateCloudCategory(local.Avatars, "avatar");
                _localFavoriteBuckets.Clear();
                foreach (var kv in rebuilt) _localFavoriteBuckets[kv.Key] = kv.Value;
                localChanged = true;
            }
            else
            {
                foreach (var kv in _localFavoriteBuckets)
                {
                    foreach (FavoriteCardItem card in kv.Value) EnrichCard(card);
                }
            }

            if (localChanged)
            {
                SaveUiPreferencesQuietly();
            }

            ApplyLocalAndRemoteFavoriteFlags(AllFriends);
            RebuildFriendSidebarGroups();
            RebuildFavoritesSplitView();
            EnsureActiveFavoriteThumbnailsLoaded();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            if (epoch == Volatile.Read(ref _favoritesLoadEpoch))
            {
                IsLoading = false;
            }
        }
    }

    public void SyncOnlineFavoriteMutation(
        string kind,
        string targetId,
        string displayName,
        string groupName,
        string favoriteRecordId,
        bool added)
    {
        string cat = Services.Batch1ImageProcessor.NormalizeLocalFavoriteCategory(kind);
        string cleanTarget = (targetId ?? string.Empty).Trim();
        string cleanGroup = (groupName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanTarget)) return;

        if (added)
        {
            FavoriteCardItem? existing = FavoriteItems.FirstOrDefault(x =>
                !x.IsLocal &&
                string.Equals(x.Category, cat, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.TargetId, cleanTarget, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.GroupName, cleanGroup, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                var card = new FavoriteCardItem
                {
                    Id = string.IsNullOrWhiteSpace(favoriteRecordId) ? cleanTarget : favoriteRecordId.Trim(),
                    TargetId = cleanTarget,
                    Category = cat,
                    GroupName = cleanGroup,
                    IsLocal = false,
                    Name = string.IsNullOrWhiteSpace(displayName) ? cleanTarget : displayName.Trim()
                };
                if (cat == "friend")
                {
                    FriendItem? f = AllFriends.FirstOrDefault(x => string.Equals(x.UserId, cleanTarget, StringComparison.OrdinalIgnoreCase));
                    if (f != null)
                    {
                        if (!string.IsNullOrWhiteSpace(f.DisplayName)) card.Name = f.DisplayName;
                        card.Subtitle = f.IsOnline ? f.LocationDisplay : f.StatusDescription;
                        card.ThumbnailUrl = f.AvatarThumbnailUrl;
                        card.ThumbnailBitmap = f.AvatarBitmap;
                    }
                }
                FavoriteItems.Add(card);
            }
            if (cat == "friend")
            {
                _friendFavoriteIds[cleanTarget] = string.IsNullOrWhiteSpace(favoriteRecordId) ? cleanTarget : favoriteRecordId.Trim();
                if (!string.IsNullOrWhiteSpace(cleanGroup))
                {
                    _friendFavoriteGroups[cleanTarget] = cleanGroup;
                }
            }
        }
        else
        {
            var toRemove = FavoriteItems.Where(x =>
                !x.IsLocal &&
                string.Equals(x.Category, cat, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(x.Id, favoriteRecordId, StringComparison.OrdinalIgnoreCase) ||
                 (string.Equals(x.TargetId, cleanTarget, StringComparison.OrdinalIgnoreCase) &&
                  (string.IsNullOrEmpty(cleanGroup) || string.Equals(x.GroupName, cleanGroup, StringComparison.OrdinalIgnoreCase)))))
                .ToList();
            foreach (var r in toRemove) FavoriteItems.Remove(r);
            if (cat == "friend" && !FavoriteItems.Any(x => !x.IsLocal && x.IsFriend && string.Equals(x.TargetId, cleanTarget, StringComparison.OrdinalIgnoreCase)))
            {
                _friendFavoriteIds.TryRemove(cleanTarget, out _);
                _friendFavoriteGroups.TryRemove(cleanTarget, out _);
            }
        }

        ApplyLocalAndRemoteFavoriteFlags(AllFriends);
        RebuildFriendSidebarGroups();
        RebuildLocationFriends();
        RebuildFavoritesSplitView();
        InvalidateSwrCacheKey("favorites_online");
    }

    private async Task<LocalCloudFavoritesBundle> FetchLocalFavoritesSafeAsync(CancellationToken ct)
    {
        try
        {
            return await _cloud.FetchCloudLocalFavoritesAsync(_config, ct);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return new LocalCloudFavoritesBundle();
        }
    }

    [RelayCommand]
    public async Task LoadMyAvatarsAsync()
    {
        int epoch = Interlocked.Increment(ref _myAvatarsLoadEpoch);
        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        string? hydratedHash = null;
        if (!string.IsNullOrEmpty(swrScope) &&
            MyAvatars.Count == 0 &&
            _swrCache.TryRead<List<AvatarCardItem>>(swrScope, "my_avatars", out var cached, out string cHash) &&
            cached != null && cached.Count > 0)
        {
            hydratedHash = cHash;
            foreach (var a in cached)
            {
                MyAvatars.Add(a);
                if (!string.IsNullOrWhiteSpace(a.ThumbnailUrl))
                {
                    AvatarCardItem cap = a;
                    _imageCache.LoadInto(cap.ThumbnailUrl, _config, bmp => cap.ThumbnailBitmap = bmp);
                }
            }
            RebuildFilteredMyAvatars();
        }
        IsLoading = hydratedHash == null;
        try
        {
            var rows = await _cloud.FetchOwnAvatarsAsync(_config, CurrentUser?.CurrentAvatarId ?? string.Empty, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _myAvatarsLoadEpoch) || CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;
            bool canWrite = !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch);
            bool changed = !canWrite ||
                           _swrCache.WriteIfChanged(swrScope, "my_avatars", rows, out string newHash) ||
                           !string.Equals(hydratedHash, newHash, StringComparison.Ordinal) ||
                           MyAvatars.Count != rows.Count;
            if (canWrite) MarkSwrCacheStatsDirty();
            if (changed)
            {
                MyAvatars.Clear();
                foreach (var a in rows)
                {
                    MyAvatars.Add(a);
                    if (!string.IsNullOrWhiteSpace(a.ThumbnailUrl))
                    {
                        AvatarCardItem cap = a;
                        _imageCache.LoadInto(cap.ThumbnailUrl, _config, bmp => cap.ThumbnailBitmap = bmp);
                    }
                }
                RebuildFilteredMyAvatars();
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { if (epoch == Volatile.Read(ref _myAvatarsLoadEpoch)) IsLoading = false; }
    }

    [RelayCommand]
    public async Task SelectAvatarAsync(AvatarCardItem? avatar)
    {
        if (avatar == null) return;
        try
        {
            bool ok = await _cloud.SelectVrchatAvatarAsync(_config, avatar.Id, _lifeCts.Token);
            if (ok)
            {
                foreach (var a in MyAvatars) a.IsCurrent = a.Id == avatar.Id;
                if (CurrentUser != null) CurrentUser.CurrentAvatarId = avatar.Id;
                InvalidateSwrCacheKey("my_avatars");
                GlobalStatusMessage = $"已切换模型：{avatar.Name}";
            }
            else
            {
                GlobalErrorMessage = "切换模型失败，请确认已登录 VRChat。";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public async Task LoadFriendLogAsync()
    {
        int epoch = Interlocked.Increment(ref _friendLogLoadEpoch);
        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        string? hydratedHash = null;
        if (!string.IsNullOrEmpty(swrScope) &&
            FriendLogEntries.Count == 0 &&
            _swrCache.TryRead<List<FriendLogRowItem>>(swrScope, "friend_log", out var cached, out string cHash) &&
            cached != null && cached.Count > 0)
        {
            hydratedHash = cHash;
            foreach (var r in cached) FriendLogEntries.Add(r);
            RebuildFilteredFriendLog();
        }
        IsLoading = hydratedHash == null;
        try
        {
            var rows = await _cloud.FetchFriendLogHistoryAsync(_config, 150, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _friendLogLoadEpoch) || CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;
            bool canWrite = !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch);
            bool changed = !canWrite ||
                           _swrCache.WriteIfChanged(swrScope, "friend_log", rows, out string newHash) ||
                           !string.Equals(hydratedHash, newHash, StringComparison.Ordinal) ||
                           FriendLogEntries.Count != rows.Count;
            if (canWrite) MarkSwrCacheStatsDirty();
            if (changed)
            {
                FriendLogEntries.Clear();
                foreach (var r in rows) FriendLogEntries.Add(r);
                RebuildFilteredFriendLog();
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { if (epoch == Volatile.Read(ref _friendLogLoadEpoch)) IsLoading = false; }
    }

    [RelayCommand]
    public async Task LoadModerationAsync()
    {
        int epoch = Interlocked.Increment(ref _moderationLoadEpoch);
        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        string? hydratedHash = null;
        if (!string.IsNullOrEmpty(swrScope) &&
            ModerationEntries.Count == 0 &&
            _swrCache.TryRead<List<ModerationRowItem>>(swrScope, "moderation", out var cached, out string cHash) &&
            cached != null && cached.Count > 0)
        {
            hydratedHash = cHash;
            foreach (var r in cached) ModerationEntries.Add(r);
            RebuildFilteredModeration();
        }
        IsLoading = hydratedHash == null;
        try
        {
            var rows = await _cloud.FetchModerationListAsync(_config, CurrentUser?.UserId, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _moderationLoadEpoch) || CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;
            bool canWrite = !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch);
            bool changed = !canWrite ||
                           _swrCache.WriteIfChanged(swrScope, "moderation", rows, out string newHash) ||
                           !string.Equals(hydratedHash, newHash, StringComparison.Ordinal) ||
                           ModerationEntries.Count != rows.Count;
            if (canWrite) MarkSwrCacheStatsDirty();
            if (changed)
            {
                ModerationEntries.Clear();
                foreach (var r in rows) ModerationEntries.Add(r);
                RebuildFilteredModeration();
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { if (epoch == Volatile.Read(ref _moderationLoadEpoch)) IsLoading = false; }
    }

    [RelayCommand]
    public async Task LoadNotificationsAsync()
    {
        int epoch = Interlocked.Increment(ref _notificationsLoadEpoch);
        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        string? hydratedHash = null;
        if (!string.IsNullOrEmpty(swrScope) &&
            Notifications.Count == 0 &&
            _swrCache.TryRead<List<NotificationRowItem>>(swrScope, "notifications", out var cached, out string cHash) &&
            cached != null && cached.Count > 0)
        {
            hydratedHash = cHash;
            foreach (var r in cached)
            {
                Notifications.Add(r);
                if (!string.IsNullOrWhiteSpace(r.ImageUrl))
                {
                    NotificationRowItem cap = r;
                    _imageCache.LoadInto(cap.ImageUrl, _config, bmp => cap.CoverBitmap = bmp);
                }
            }
            RebuildFilteredNotifications();
        }
        IsLoading = hydratedHash == null;
        try
        {
            var rows = await _cloud.FetchCloudNotificationsAsync(_config, 100, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _notificationsLoadEpoch) || CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;
            bool canWrite = !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch);
            bool changed = !canWrite ||
                           _swrCache.WriteIfChanged(swrScope, "notifications", rows, out string newHash) ||
                           !string.Equals(hydratedHash, newHash, StringComparison.Ordinal) ||
                           Notifications.Count != rows.Count;
            if (canWrite) MarkSwrCacheStatsDirty();
            if (changed)
            {
                Notifications.Clear();
                foreach (var r in rows)
                {
                    Notifications.Add(r);
                    if (!string.IsNullOrWhiteSpace(r.ImageUrl))
                    {
                        NotificationRowItem cap = r;
                        _imageCache.LoadInto(cap.ImageUrl, _config, bmp => cap.CoverBitmap = bmp);
                    }
                }
                RebuildFilteredNotifications();
            }
            CheckIncomingRequestNotifications(rows);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { if (epoch == Volatile.Read(ref _notificationsLoadEpoch)) IsLoading = false; }
    }

    private void CheckIncomingRequestNotifications(IEnumerable<NotificationRowItem> rows)
    {
        var list = rows.ToList();
        if (!_hasHydratedInitialNotifSet)
        {
            foreach (var n in list) _seenNotificationIds.Add(n.Id);
            _hasHydratedInitialNotifSet = true;
            return;
        }
        var fresh = list.Where(n => !string.IsNullOrWhiteSpace(n.Id) && !_seenNotificationIds.Contains(n.Id)).ToList();
        foreach (var n in fresh) _seenNotificationIds.Add(n.Id);
        if (fresh.Count > 0)
        {
            NotificationRowItem first = fresh[0];
            EmitDesktopNotificationAlert("request", $"新通知提醒：{first.SenderUsername}（{first.TypeLabelZh}）");
        }
    }

    [RelayCommand]
    public async Task AcceptFriendRequestAsync(NotificationRowItem? notif)
    {
        if (notif == null || !notif.CanAcceptFriend) return;
        try
        {
            var (status, _, _) = await _cloud.ExecuteVrchatApiAsync(
                _config,
                $"https://api.vrchat.cloud/api/1/auth/user/notifications/{Uri.EscapeDataString(notif.Id)}/accept",
                "PUT",
                new { },
                ct: _lifeCts.Token);
            if (status >= 200 && status < 300)
            {
                Notifications.Remove(notif);
                RebuildFilteredNotifications();
                InvalidateSwrCacheKey("notifications");
                GlobalStatusMessage = $"已通过好友请求：{notif.SenderUsername}";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public async Task LoadChartsAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        CancellationToken ct = SnapshotLifeToken();
        if (ct.IsCancellationRequested) return;

        int hotEpoch = Interlocked.Increment(ref _hotWorldsLoadEpoch);
        long sessionEpoch = CurrentSwrSessionEpoch;
        int requestedDays = HotWorldsDays;
        string swrScope = CurrentSwrScopeKey;
        string hotKey = $"hot_worlds_{requestedDays}d";
        string? hydratedHotHash = null;
        if (!string.IsNullOrEmpty(swrScope) &&
            HotWorlds.Count == 0 &&
            _swrCache.TryRead<List<HotWorldStatItem>>(swrScope, hotKey, out var cachedHot, out string cHash) &&
            cachedHot != null && cachedHot.Count > 0)
        {
            hydratedHotHash = cHash;
            foreach (var h in cachedHot) HotWorlds.Add(h);
            RebuildChartsDerivedViews();
        }
        IsLoading = hydratedHotHash == null;
        try
        {
            // Isolate HotWorlds & InstanceActivity tasks so transient failure in one chart never breaks the other
            Task<(bool Ok, List<HotWorldStatItem> Worlds, Exception? Err)> hotTask = FetchHotWorldsSafeAsync(requestedDays, ct);
            Task<Exception?> actTask = RunActivityLoadSafeAsync(allowAutoJumpToLatest: !_hasLoadedInitialActivityDate);
            await Task.WhenAll(hotTask, actTask);
            if (ct.IsCancellationRequested || hotEpoch != Volatile.Read(ref _hotWorldsLoadEpoch) || CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;

            var (hotOk, hotWorlds, hotErr) = hotTask.Result;
            if (hotOk)
            {
                bool canWrite = !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch);
                bool hotChanged = !canWrite ||
                                  _swrCache.WriteIfChanged(swrScope, hotKey, hotWorlds, out string newHash) ||
                                  !string.Equals(hydratedHotHash, newHash, StringComparison.Ordinal) ||
                                  HotWorlds.Count != hotWorlds.Count;
                if (canWrite) MarkSwrCacheStatsDirty();
                if (hotChanged)
                {
                    HotWorlds.Clear();
                    foreach (var h in hotWorlds) HotWorlds.Add(h);
                }
            }
            RebuildChartsDerivedViews();
            RebuildMutualFriendStats();
            Exception? firstErr = actTask.Result ?? hotErr;
            if (firstErr != null) HandleCloudOrGeneralError(firstErr);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { if (hotEpoch == Volatile.Read(ref _hotWorldsLoadEpoch)) IsLoading = false; }
    }

    private async Task<(bool Ok, List<HotWorldStatItem> Worlds, Exception? Err)> FetchHotWorldsSafeAsync(int days, CancellationToken ct)
    {
        try
        {
            List<HotWorldStatItem> worlds = await _cloud.FetchHotWorldsAsync(_config, days, ct);
            return (true, worlds, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (false, new List<HotWorldStatItem>(), ex); }
    }

    private async Task<Exception?> RunActivityLoadSafeAsync(bool allowAutoJumpToLatest)
    {
        try
        {
            await LoadActivityCoreAsync(allowAutoJumpToLatest);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return ex; }
    }

    private long _galleryRequest;

    public void ClearCloudGallery()
    {
        _galleryRequest++;
        CloudScreenshots.Clear();
        GalleryDateGroups.Clear();
    }

    [RelayCommand]
    public async Task LoadGalleryAsync()
    {
        IsLoading = true;
        try
        {
            if (IsGalleryCloudSubTab)
            {
                long epoch = CurrentSwrSessionEpoch;
                ClearCloudGallery();
                long request = _galleryRequest;
                var rows = await _cloud.FetchCloudScreenshotsAsync(_config, 60, _lifeCts.Token);
                if (epoch != CurrentSwrSessionEpoch || request != _galleryRequest || rows.Count == 0) return;
                var marks = await _cloud.GalleryMarksAsync(_config, "", _lifeCts.Token);
                if (epoch != CurrentSwrSessionEpoch || request != _galleryRequest || !IsToolsGalleryTab || !IsGalleryCloudSubTab) return;
                foreach (var s in rows)
                {
                    if (!marks.Visible(s.Id)) continue;
                    CloudScreenshots.Add(s);
                    if (!string.IsNullOrWhiteSpace(s.ImageUrl))
                    {
                        CloudScreenshotItem cap = s;
                        _imageCache.LoadInto(cap.ImageUrl, _config, bmp => cap.ImageBitmap = bmp);
                    }
                }
                RebuildGalleryDateGroups();
            }
            else
            {
                await LoadGallerySubTabAsync();
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task LoadCloudHubAsync()
    {
        if (!_config.IsConfigured) return;
        try
        {
            var (devices, quotas) = await _cloud.FetchCloudHubStatusAsync(_config, _lifeCts.Token);
            CloudDevices.Clear();
            foreach (var d in devices) CloudDevices.Add(d);
            CloudDbQuotas.Clear();
            foreach (var q in quotas) CloudDbQuotas.Add(q);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    // --- Native Actions ---
    [RelayCommand]
    public void JoinLocationInVrchat(string? location)
    {
        string uri = VrchatLocationParser.BuildLaunchUrl(location, attach: true);
        if (string.IsNullOrEmpty(uri))
        {
            GlobalErrorMessage = "当前位置不支持直接启动加入（私有房间、离线或非法位置参数）。";
            return;
        }
        var (ok, msg) = _nativeEngine.LaunchVrchat(uri, desktopMode: false, extraLaunchArgs: _config.VrchatLaunchOptions);
        GlobalStatusMessage = ok ? msg : $"启动失败：{msg}";
    }

    [RelayCommand]
    public void JoinLocationDesktopMode(string? location)
    {
        string uri = VrchatLocationParser.BuildLaunchUrl(location, attach: false);
        if (string.IsNullOrEmpty(uri))
        {
            GlobalErrorMessage = "当前位置不支持以桌面模式启动加入。";
            return;
        }
        var (ok, msg) = _nativeEngine.LaunchVrchat(uri, desktopMode: true, extraLaunchArgs: _config.VrchatLaunchOptions);
        GlobalStatusMessage = ok ? msg : $"启动失败：{msg}";
    }

    [RelayCommand]
    public void QuitVrchat()
    {
        var (_, closed) = _nativeEngine.QuitVrchat();
        GlobalStatusMessage = closed > 0 ? $"已向 {closed} 个 VRChat 进程发送关闭信号" : "未检测到运行中的 VRChat";
    }

    [RelayCommand]
    public void ClearAllLocalCache()
    {
        var (ok, msg, remaining) = _nativeEngine.ClearVrchatCache("all", null, null);
        LocalCacheSizeText = CloudDbQuotaItem.FormatBytes(remaining);
        GlobalStatusMessage = ok ? $"本机 VRChat 缓存已清理（剩余 {LocalCacheSizeText}）" : msg;
    }

    [RelayCommand]
    public void OpenLocalFolder(string kind)
    {
        var (ok, path, msg) = _nativeEngine.OpenLocalFolder(kind);
        GlobalStatusMessage = ok ? $"已打开：{path}" : msg;
    }

    [RelayCommand]
    public async Task UpdateOwnStatusAsync()
    {
        if (CurrentUser == null) return;
        try
        {
            bool ok = await _cloud.UpdateOwnVrchatStatusAsync(_config, CurrentUser.UserId, OwnStatusSelection, OwnStatusDescInput, _lifeCts.Token);
            if (ok)
            {
                CurrentUser.Status = OwnStatusSelection;
                CurrentUser.StatusDescription = OwnStatusDescInput;
                OnPropertyChanged(nameof(CurrentUser));
                OnPropertyChanged(nameof(CurrentUserStatusColorHex));
                OnPropertyChanged(nameof(IsCurrentUserBusyForNotifWarning));
                GlobalStatusMessage = "VRChat 在线状态已更新";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public void OpenConnectionDialog() => RequestOpenConnectionDialog?.Invoke();

    [RelayCommand]
    public void OpenVrcLoginDialog() => RequestOpenVrcLoginDialog?.Invoke();

    [RelayCommand]
    public void OpenUserDetail(FriendItem? friend)
    {
        if (friend == null) return;
        if (DialogHost != null)
        {
            _ = DispatchDialogTaskAsync(() => DialogHost.OpenUserAsync(friend, resetStack: false));
            return;
        }
        RequestOpenUserDetail?.Invoke(friend);
    }

    public void OpenUserById(string? userId, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        string cleanId = userId.Trim();
        if (DialogHost != null)
        {
            _ = DispatchDialogTaskAsync(() => DialogHost.OpenUserByIdAsync(cleanId, displayName, resetStack: false));
            return;
        }
        OpenUserDetail(new FriendItem { UserId = cleanId, DisplayName = string.IsNullOrWhiteSpace(displayName) ? cleanId : displayName.Trim() });
    }

    public void OpenWorldDetail(string? worldId, string? worldName = null, string? priorityLocation = null)
    {
        if (string.IsNullOrWhiteSpace(worldId)) return;
        string cleanId = worldId.Trim();
        if (DialogHost != null)
        {
            _ = DispatchDialogTaskAsync(() => DialogHost.OpenWorldAsync(cleanId, worldName, priorityLocation, resetStack: false));
            return;
        }
        if (!string.IsNullOrWhiteSpace(priorityLocation))
        {
            LaunchWorldLocation(priorityLocation);
        }
        else
        {
            JoinLocationInVrchat(cleanId);
        }
    }

    public void OpenAvatarDetail(string? avatarId, string? avatarName = null)
    {
        if (string.IsNullOrWhiteSpace(avatarId)) return;
        string cleanId = avatarId.Trim();
        if (DialogHost != null)
        {
            _ = DispatchDialogTaskAsync(() => DialogHost.OpenAvatarAsync(cleanId, avatarName, resetStack: false));
            return;
        }
        GlobalStatusMessage = $"已选中模型：{avatarName ?? cleanId}";
    }

    public void OpenGroupDetail(string? groupId, string? groupName = null)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return;
        string cleanId = groupId.Trim();
        if (DialogHost != null)
        {
            _ = DispatchDialogTaskAsync(() => DialogHost.OpenGroupAsync(cleanId, groupName, resetStack: false));
            return;
        }
        GlobalStatusMessage = $"已选中群组：{groupName ?? cleanId}";
    }

    private int _postLoginPromptRan;
    private int _checkingFreeStoreItems;
    private int _checkingInventoryBundles;
    private int _workspaceToastEpoch;
    private readonly Batch1ImageProcessor.FreeStoreSessionExclusionCache _sessionFreeStoreCache = new();
    private readonly Batch1ImageProcessor.FreeStoreSessionExclusionCache _sessionInventoryBundleCache = new();

    [ObservableProperty]
    private bool _isCheckingFreeStoreItems;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorkspaceToast))]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceToastInfo))]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceToastErrorBanner))]
    private string _workspaceToastMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceToastInfo))]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceToastErrorBanner))]
    private bool _workspaceToastIsError;

    public bool HasWorkspaceToast => !string.IsNullOrWhiteSpace(WorkspaceToastMessage);
    public bool IsWorkspaceToastInfo => HasWorkspaceToast && !WorkspaceToastIsError;
    public bool IsWorkspaceToastErrorBanner => HasWorkspaceToast && WorkspaceToastIsError;

    [RelayCommand]
    private void DismissWorkspaceToast()
    {
        Interlocked.Increment(ref _workspaceToastEpoch);
        WorkspaceToastMessage = string.Empty;
        WorkspaceToastIsError = false;
    }

    [RelayCommand]
    private void DismissGlobalError()
    {
        GlobalErrorMessage = string.Empty;
    }

    public void ShowWorkspaceToast(string message, bool isError = false, int autoDismissMs = 5500)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        int epoch = Interlocked.Increment(ref _workspaceToastEpoch);
        void Apply()
        {
            WorkspaceToastIsError = isError;
            WorkspaceToastMessage = message;
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);

        if (autoDismissMs > 0)
        {
            _ = AutoDismissWorkspaceToastAsync(epoch, autoDismissMs);
        }
    }

    private async Task AutoDismissWorkspaceToastAsync(int epoch, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs, _lifeCts.Token).ConfigureAwait(false);
            if (Volatile.Read(ref _workspaceToastEpoch) == epoch && !_lifeCts.IsCancellationRequested)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref _workspaceToastEpoch) == epoch)
                    {
                        WorkspaceToastMessage = string.Empty;
                        WorkspaceToastIsError = false;
                    }
                });
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch { /* ignore */ }
    }

    public IReadOnlySet<string> GetExcludedFreeStoreListingIds(string? userId)
    {
        string ignoredJson;
        lock (_configSaveLock)
        {
            ignoredJson = _config.IgnoredFreeStoreListingIdsJson;
        }
        var excluded = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(ignoredJson, userId);
        _sessionFreeStoreCache.CopyInto(userId, excluded);
        return excluded;
    }

    public void MarkSessionClaimedFreeStoreListings(string? userId, IEnumerable<string> listingIds)
    {
        _sessionFreeStoreCache.Mark(userId, listingIds);
    }

    public void RecordIgnoredFreeStoreListings(string? userId, IEnumerable<string> listingIds, bool updateSessionCache = true)
    {
        var batch = listingIds
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (batch.Count == 0) return;

        string uid = (userId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(uid)) return;

        if (updateSessionCache)
        {
            _sessionFreeStoreCache.Mark(uid, batch);
        }

        try
        {
            lock (_configSaveLock)
            {
                DesktopConfig cfg = _configStore.LoadConfig();
                cfg.IgnoredFreeStoreListingIdsJson = Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds(
                    cfg.IgnoredFreeStoreListingIdsJson,
                    uid,
                    batch);
                _configStore.SaveConfig(cfg);
                _config = cfg.Clone();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[云VRCXD] RecordIgnoredFreeStoreListings failed: {ex.Message}");
        }
    }

    public async Task OpenFreeStoreItemsCheckedAsync()
    {
        if (DialogHost == null || Interlocked.CompareExchange(ref _checkingFreeStoreItems, 1, 0) != 0) return;
        IsCheckingFreeStoreItems = true;
        ShowWorkspaceToast("正在核实已购记录并检查免费商店物品…", isError: false, autoDismissMs: 0);
        try
        {
            string? uid = CurrentUser?.UserId;
            var (verified, err, freeItems, resolvedUid) = await _cloud.FetchFreeStoreItemsDetailedAsync(
                _config,
                uid,
                isVrcPlusSupporter: CurrentUser?.IsVrcPlusSupporter == true,
                ignoredListingIds: GetExcludedFreeStoreListingIds(uid),
                ignoredResolver: GetExcludedFreeStoreListingIds,
                ct: _lifeCts.Token);
            if (_lifeCts.IsCancellationRequested || !IsMainWorkspaceReady)
            {
                DismissWorkspaceToast();
                return;
            }
            string liveUid = (CurrentUser?.UserId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(resolvedUid) && !string.IsNullOrEmpty(liveUid) &&
                !string.Equals(liveUid, resolvedUid, StringComparison.OrdinalIgnoreCase))
            {
                DismissWorkspaceToast();
                return;
            }
            if (!verified)
            {
                string friendly = Batch1ImageProcessor.FormatFriendlyStoreApiError(err);
                DialogHost.ShowToast($"无法核实已购记录：{friendly}", isError: true);
                return;
            }
            if (freeItems.Count == 0)
            {
                DialogHost.ShowToast("所有免费商店物品均已领取，当前无可领取项目");
                return;
            }
            DismissWorkspaceToast();
            await DialogHost.OpenFreeStoreItemsAsync(freeItems);
        }
        catch (OperationCanceledException) { DismissWorkspaceToast(); }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { DialogHost.ShowToast($"检查免费商店物品失败：{FormatFriendlyError(ex)}", isError: true); }
        finally
        {
            IsCheckingFreeStoreItems = false;
            Interlocked.Exchange(ref _checkingFreeStoreItems, 0);
        }
    }

    public IReadOnlySet<string> GetExcludedInventoryBundleIds(string? userId)
    {
        string ignoredJson;
        lock (_configSaveLock)
        {
            ignoredJson = _config.IgnoredInventoryBundleIdsJson;
        }
        var excluded = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(ignoredJson, userId);
        _sessionInventoryBundleCache.CopyInto(userId, excluded);
        return excluded;
    }

    public void MarkSessionConsumedInventoryBundles(string? userId, IEnumerable<string> bundleIds)
    {
        _sessionInventoryBundleCache.Mark(userId, bundleIds);
    }

    public void RecordIgnoredInventoryBundles(string? userId, IEnumerable<string> bundleIds, bool updateSessionCache = true)
    {
        var batch = bundleIds
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (batch.Count == 0) return;

        string uid = (userId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(uid)) return;

        if (updateSessionCache)
        {
            _sessionInventoryBundleCache.Mark(uid, batch);
        }

        try
        {
            lock (_configSaveLock)
            {
                DesktopConfig cfg = _configStore.LoadConfig();
                cfg.IgnoredInventoryBundleIdsJson = Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds(
                    cfg.IgnoredInventoryBundleIdsJson,
                    uid,
                    batch);
                _configStore.SaveConfig(cfg);
                _config = cfg.Clone();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[云VRCXD] RecordIgnoredInventoryBundles failed: {ex.Message}");
        }
    }

    public async Task OpenInventoryBundlesCheckedAsync()
    {
        if (DialogHost == null || Interlocked.CompareExchange(ref _checkingInventoryBundles, 1, 0) != 0) return;
        ShowWorkspaceToast("正在检查库存中的未开启捆绑包…", isError: false, autoDismissMs: 0);
        try
        {
            string uid = (CurrentUser?.UserId ?? string.Empty).Trim();
            var (ok, err, bundles) = await _cloud.FetchUnopenedInventoryBundlesDetailedAsync(
                _config,
                _lifeCts.Token,
                GetExcludedInventoryBundleIds(uid));
            if (_lifeCts.IsCancellationRequested || !IsMainWorkspaceReady)
            {
                DismissWorkspaceToast();
                return;
            }
            string liveUid = (CurrentUser?.UserId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(liveUid) &&
                !string.Equals(liveUid, uid, StringComparison.OrdinalIgnoreCase))
            {
                DismissWorkspaceToast();
                return;
            }
            if (!ok)
            {
                string friendly = Batch1ImageProcessor.FormatFriendlyStoreApiError(err);
                DialogHost.ShowToast($"检查库存捆绑包失败：{friendly}", isError: true);
                return;
            }
            if (bundles.Count == 0)
            {
                DialogHost.ShowToast("当前没有可开启的库存捆绑包");
                return;
            }
            DismissWorkspaceToast();
            await DialogHost.OpenInventoryBundlesAsync(bundles);
        }
        catch (OperationCanceledException) { DismissWorkspaceToast(); }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { DialogHost.ShowToast($"检查库存捆绑包失败：{FormatFriendlyError(ex)}", isError: true); }
        finally
        {
            Interlocked.Exchange(ref _checkingInventoryBundles, 0);
        }
    }

    private async Task TriggerPostLoginPromptsOnceAsync()
    {
        if (DialogHost == null || Interlocked.CompareExchange(ref _postLoginPromptRan, 1, 0) != 0) return;
        try
        {
            if (FreeStoreItemNotifications && !_config.SuppressFreeStoreItemsPrompt &&
                Interlocked.CompareExchange(ref _checkingFreeStoreItems, 1, 0) == 0)
            {
                try
                {
                    string? uid = CurrentUser?.UserId;
                    var (verified, _, freeItems, resolvedUid) = await _cloud.FetchFreeStoreItemsDetailedAsync(
                        _config,
                        uid,
                        isVrcPlusSupporter: CurrentUser?.IsVrcPlusSupporter == true,
                        ignoredListingIds: GetExcludedFreeStoreListingIds(uid),
                        ignoredResolver: GetExcludedFreeStoreListingIds,
                        ct: _lifeCts.Token);
                    string liveUid = (CurrentUser?.UserId ?? string.Empty).Trim();
                    bool sameUser = string.IsNullOrEmpty(resolvedUid) || string.IsNullOrEmpty(liveUid) ||
                                    string.Equals(liveUid, resolvedUid, StringComparison.OrdinalIgnoreCase);
                    if (verified && freeItems.Count > 0 && sameUser && IsMainWorkspaceReady && !_lifeCts.IsCancellationRequested)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => DialogHost.OpenFreeStoreItemsAsync(freeItems));
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _checkingFreeStoreItems, 0);
                }
            }
            if (InventoryBundleNotifications && !_config.SuppressInventoryBundlesPrompt && IsMainWorkspaceReady && !_lifeCts.IsCancellationRequested &&
                Interlocked.CompareExchange(ref _checkingInventoryBundles, 1, 0) == 0)
            {
                try
                {
                    string? uid = CurrentUser?.UserId;
                    var bundles = await _cloud.FetchUnopenedInventoryBundlesAsync(
                        _config,
                        _lifeCts.Token,
                        GetExcludedInventoryBundleIds(uid));
                    string liveUid = (CurrentUser?.UserId ?? string.Empty).Trim();
                    bool sameUser = string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(liveUid) ||
                                    string.Equals(liveUid, uid, StringComparison.OrdinalIgnoreCase);
                    if (bundles.Count > 0 && sameUser && IsMainWorkspaceReady && !_lifeCts.IsCancellationRequested)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => DialogHost.OpenInventoryBundlesAsync(bundles));
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _checkingInventoryBundles, 0);
                }
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch { /* non-fatal startup check */ }
    }

    public void OpenLaunchDialog(string? location, string? worldName = null)
    {
        if (string.IsNullOrWhiteSpace(location)) return;
        string clean = location.Trim();
        if (DialogHost != null)
        {
            _ = DispatchDialogTaskAsync(() => DialogHost.OpenLaunchAsync(clean, string.IsNullOrWhiteSpace(worldName) ? clean : worldName.Trim()));
            return;
        }
        LaunchWorldLocation(clean);
    }

    public void OpenListingDetail(SearchResultCard? card)
    {
        if (card == null || string.IsNullOrWhiteSpace(card.Id)) return;
        string id = card.Id.Trim();
        if (id.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase))
        {
            OpenAvatarDetail(id, card.Name);
            return;
        }
        if (id.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            OpenWorldDetail(id, card.Name);
            return;
        }
        if (id.StartsWith("grp_", StringComparison.OrdinalIgnoreCase))
        {
            OpenGroupDetail(id, card.Name);
            return;
        }
        string url = $"https://vrchat.com/home/marketplace/listing/{Uri.EscapeDataString(id)}";
        if (DialogHost != null)
        {
            _ = DispatchDialogTaskAsync(() => DialogHost.OpenExternalLinkAsync(url));
        }
    }

    [RelayCommand]
    public void OpenCurrentInstanceWorldDetail()
    {
        var parsed = VrchatLocationParser.ParseLocation(CurrentInstanceLocation);
        if (!string.IsNullOrWhiteSpace(parsed.WorldId))
        {
            OpenWorldDetail(parsed.WorldId, CurrentInstanceWorldName, CurrentInstanceLocation);
        }
    }

    [RelayCommand]
    public Task InspectGameLogLocationAsync(GameLogRowItem? row)
    {
        if (row == null || string.IsNullOrWhiteSpace(row.Location)) return Task.CompletedTask;
        if (DialogHost != null)
        {
            return DispatchDialogTaskAsync(() => DialogHost.OpenPreviousInstanceInfoAsync(row.Location, row.WorldName));
        }
        var parsed = VrchatLocationParser.ParseLocation(row.Location);
        if (!string.IsNullOrWhiteSpace(parsed.WorldId))
        {
            OpenWorldDetail(parsed.WorldId, row.WorldName, row.Location);
        }
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task OpenBatchSetAvatarTagsAsync()
    {
        if (DialogHost == null) return Task.CompletedTask;
        if (FilteredMyAvatars.Count == 0)
        {
            GlobalErrorMessage = "当前模型列表为空，暂无可批量管理的模型";
            return Task.CompletedTask;
        }
        var items = FilteredMyAvatars.Select(a => new BatchAvatarTagItem
        {
            AvatarId = a.Id,
            Name = a.Name,
            ReleaseStatus = a.ReleaseStatus,
            ThumbnailUrl = a.ThumbnailUrl,
            ExistingTags = a.Tags.Count > 0
                ? a.Tags.ToList()
                : a.TagsLabel.Split(new[] { ',', '·', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            IsSelected = false
        }).ToList();
        return DispatchDialogTaskAsync(() => DialogHost.OpenSetAvatarTagsAsync(items, () => _ = LoadMyAvatarsAsync()));
    }

    private async Task DispatchDialogTaskAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            HandleCloudOrGeneralError(ex);
        }
    }

    [RelayCommand]
    public void ToggleFriendsSidebar() => IsFriendsSidebarOpen = !IsFriendsSidebarOpen;

    [RelayCommand]
    public void ToggleEditorialAuxiliary() => IsEditorialAuxiliaryOpen = !IsEditorialAuxiliaryOpen;

    [RelayCommand]
    public void ToggleLookbookSalon() => IsLookbookSalonOpen = !IsLookbookSalonOpen;

    [RelayCommand]
    public void CloseLookbookSalon() => IsLookbookSalonOpen = false;

    [RelayCommand]
    public void SetSidebarTab(string tab) => SidebarActiveTab = string.Equals(tab, "groups", StringComparison.OrdinalIgnoreCase) ? "groups" : "friends";

    public void SetSyncMode(string mode)
    {
        DesktopConfig snapshot;
        lock (_configSaveLock)
        {
            DesktopConfig cfg = _configStore.LoadConfig();
            cfg.SyncMode = DesktopSyncModes.Normalize(mode);
            _configStore.SaveConfig(cfg);
            _config = cfg;
            IsBackgroundSyncMode = cfg.EffectiveSyncMode == DesktopSyncModes.BackgroundAutoStart;
            snapshot = cfg.Clone();
        }
        _ = Task.Run(() =>
        {
            try { _pluginManager.ApplySyncMode(snapshot, forceRestart: true); } catch { /* ignore */ }
            ProbeLocalHardwareAndPlugin();
        });
        GlobalStatusMessage = IsBackgroundSyncMode
            ? "已切换为模式 2：后台同步插件开机自启"
            : "已切换为模式 1：仅开启软件后同步";
    }

    public void UpdatePromptSuppression(bool? suppressFreeStore = null, bool? suppressInventoryBundles = null)
    {
        lock (_configSaveLock)
        {
            DesktopConfig cfg = _configStore.LoadConfig();
            if (suppressFreeStore.HasValue) cfg.SuppressFreeStoreItemsPrompt = suppressFreeStore.Value;
            if (suppressInventoryBundles.HasValue) cfg.SuppressInventoryBundlesPrompt = suppressInventoryBundles.Value;
            _configStore.SaveConfig(cfg);
            _config = cfg.Clone();
        }
    }

    public async Task<bool> ApplySavedConnectionConfigAsync(DesktopConfig updated, bool deferInitialRefresh = false)
    {
        bool wasCloudAuthenticated = IsCloudAuthenticated;
        bool wasVrchatLoggedIn = IsVrchatLoggedIn;
        string previousCloudUrl = _config.CloudUrl;
        bool switchedOrigin = !string.IsNullOrWhiteSpace(previousCloudUrl) &&
                              !HmacSigner.IsSameCloudOrigin(previousCloudUrl, updated.CloudUrl);
        lock (_configSaveLock)
        {
            _configStore.SaveConfig(updated);
            _config = updated.Clone();
        }
        HydrateFromConfig(updated);

        if (switchedOrigin)
        {
            // Leave Main Workspace immediately and clear local VRChat cookies (without deleting previous Cloud Vault)
            // so switching Cloud origins can never reuse or leak credentials from Cloud A onto Cloud B.
            IsVrchatLoggedIn = false;
            IsCloudAuthenticated = false;
            CurrentUser = null;
            CurrentUserAvatarBitmap = null;
            ResetVrchatSessionCollections();
            ResetCloudPresenceState();
            await _cloud.VrcDirect.ClearCookiesAsync(updated, syncToCloud: false, _lifeCts.Token);
        }

        _cloud.RefreshProxy(updated);
        _cloud.ResetVrchatRoutingState();
        _imageCache.RefreshProxy(updated);
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));

        if (!wasCloudAuthenticated || switchedOrigin)
        {
            GateStatusMessage = "云端验证通过，正在同步云端 VRChat 会话…";
        }

        DesktopConfig snapshot = updated.Clone();
        await Task.Run(() =>
        {
            try
            {
                _pluginManager.ApplySyncMode(snapshot, forceRestart: true);
                _pluginManager.SignalConfigReload();
            }
            catch { /* ignore */ }
        });
        ProbeLocalHardwareAndPlugin();

        VrchatSessionProbeResult sessionProbe;
        try
        {
            sessionProbe = await _cloud.ProbeCurrentVrchatSessionAsync(_config, _lifeCts.Token);
        }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
            return false;
        }
        catch (OperationCanceledException) when (_lifeCts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            sessionProbe = new VrchatSessionProbeResult
            {
                Status = VrchatSessionProbeStatus.TransientError,
                ErrorMessage = FormatFriendlyError(ex)
            };
        }

        VrchatSessionHandoffDecision handoff = DesktopSessionHandoffEvaluator.Evaluate(
            sessionProbe,
            wasCloudAuthenticated,
            wasVrchatLoggedIn,
            switchedOrigin);
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));

        if (handoff.ClearLoginFeedback)
        {
            LoginErrorMessage = string.Empty;
            LoginStatusMessage = string.Empty;
        }

        switch (handoff.Target)
        {
            case VrchatHandoffTarget.MainWorkspace when sessionProbe.User != null:
                ApplyCurrentUser(sessionProbe.User);
                IsVrchatLoggedIn = true;
                IsCloudAuthenticated = true;
                IsCloudConnected = true;
                GateStatusMessage = string.Empty;
                GateErrorMessage = string.Empty;
                RssSnapshotBundle? cached = _cloud.TryLoadLocalCachedRssSnapshot();
                if (cached != null) ApplyRssSnapshot(cached);
                if (!deferInitialRefresh)
                {
                    await RefreshAllInitialDataAsync(skipInitialUserFetch: true);
                }
                return true;

            case VrchatHandoffTarget.Stage2VrchatLogin:
                IsVrchatLoggedIn = false;
                IsCloudAuthenticated = true;
                IsCloudConnected = true;
                GateStatusMessage = string.Empty;
                GateErrorMessage = string.Empty;
                return false;

            case VrchatHandoffTarget.KeepCurrentWorkspaceWithError:
                IsCloudAuthenticated = true;
                IsVrchatLoggedIn = true;
                GlobalErrorMessage = handoff.GlobalErrorMessage;
                return false;

            default:
                IsCloudConnected = false;
                IsCloudAuthenticated = false;
                IsVrchatLoggedIn = false;
                GateStatusMessage = string.Empty;
                GateErrorMessage = handoff.GateErrorMessage;
                return false;
        }
    }

    public async Task SaveFriendMemoAsync(FriendItem friend, string newMemo)
    {
        await _cloud.SaveUserMemoAsync(_config, friend.UserId, newMemo, _lifeCts.Token);
        friend.Memo = newMemo;
        _userMemos[friend.UserId] = newMemo;
        string swrScope = CurrentSwrScopeKey;
        if (!string.IsNullOrEmpty(swrScope))
        {
            _swrCache.WriteIfChanged(swrScope, "user_memos", _userMemos, out _);
            RefreshSwrCacheStats();
        }
        GlobalStatusMessage = $"已保存 {friend.DisplayName} 的云端备注";
    }

    private void ProbeLocalHardwareAndPlugin(bool forceCacheScan = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        // Single-flight background probe: never scan Cache-WindowsPlayer or enumerate processes on the UI thread.
        if (Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0)
        {
            return;
        }

        CancellationToken ct = _lifeCts.Token;
        _ = Task.Run(() =>
        {
            try
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
                JObject st = _nativeEngine.ProbeLocalGameState(forceCacheScan, ct);
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

                bool vrcRunning = st.Value<bool?>("vrcRunning") == true;
                bool steamRunning = st.Value<bool?>("steamVrRunning") == true;
                long cacheBytes = st.Value<long?>("cacheSizeBytes") ?? 0;
                string cacheSizeText = CloudDbQuotaItem.FormatBytes(cacheBytes);
                string cacheLocation = st.Value<string>("cacheLocation") ?? string.Empty;

                bool pluginRunning = _pluginManager.IsPluginRunning();
                bool pluginAutoStart = _pluginManager.IsAutoStartRegistered();
                DateTime statusWriteUtc = _configStore.GetStatusLastWriteTimeUtc();
                SyncPluginRuntimeStatus pStatus;
                if (statusWriteUtc == DateTime.MinValue || statusWriteUtc != _lastPluginStatusWriteUtc)
                {
                    pStatus = _configStore.LoadPluginStatus();
                    _cachedPluginStatus = pStatus;
                    _lastPluginStatusWriteUtc = statusWriteUtc;
                }
                else
                {
                    pStatus = _cachedPluginStatus;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    LocalCacheSizeText = cacheSizeText;
                    LocalCacheLocation = cacheLocation;
                    PluginRunning = pluginRunning;
                    PluginYieldingToStandaloneAgent = pStatus.YieldingToStandaloneAgent;
                    IsSyncKeyAuthMode = _config.CanRunSyncKey;
                    PluginAutoStartRegistered = pluginAutoStart;
                    UpdateLocalHardwarePresence(vrcRunning, steamRunning);

                    if (!string.IsNullOrWhiteSpace(pStatus.LastUploadAt))
                    {
                        LastUploadAtText = FeedEntryItem.FormatShortTime(pStatus.LastUploadAt.Trim());
                    }

                    // Only auto-refresh GameLog/PlayerList when actual GameLog events were uploaded (ignore 0-event heartbeats).
                    string nextGameLogUploadAt = (pStatus.LastGameLogUploadAt ?? string.Empty).Trim();
                    long nextTotalUploaded = Math.Max(0L, pStatus.TotalUploadedEvents);
                    bool hadBaseline = _lastObservedPluginTotalUploadedEvents >= 0 || !string.IsNullOrEmpty(_lastObservedPluginGameLogUploadAt);
                    bool gameLogUploadAdvanced = hadBaseline &&
                                                 ((nextTotalUploaded > 0 && nextTotalUploaded > Math.Max(0L, _lastObservedPluginTotalUploadedEvents)) ||
                                                  (!string.IsNullOrEmpty(nextGameLogUploadAt) &&
                                                   !string.Equals(_lastObservedPluginGameLogUploadAt, nextGameLogUploadAt, StringComparison.Ordinal)));
                    _lastObservedPluginTotalUploadedEvents = nextTotalUploaded;
                    if (!string.IsNullOrEmpty(nextGameLogUploadAt))
                    {
                        _lastObservedPluginGameLogUploadAt = nextGameLogUploadAt;
                    }
                    if (gameLogUploadAdvanced && IsMainWorkspaceReady)
                    {
                        if (_isWindowBackgroundSuspended)
                        {
                            Interlocked.Exchange(ref _pendingResumeGameLogRefresh, 1);
                        }
                        else if (string.Equals(ActiveNavKey, "game_log", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
                        }
                        else if (string.Equals(ActiveNavKey, "player_list", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = LoadPlayerListAsync();
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(pStatus.DeviceName))
                    {
                        DeviceNameDisplay = pStatus.DeviceName;
                    }
                    if (!string.IsNullOrWhiteSpace(pStatus.DeviceId) &&
                        !string.Equals(_cachedPluginStatusDeviceId, pStatus.DeviceId.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedPluginStatusDeviceId = pStatus.DeviceId.Trim();
                        NotifyChatDeviceDerivedProperties();
                    }
                    if (pStatus.RssCachedChunks > 0)
                    {
                        RssCachedChunksCount = pStatus.RssCachedChunks;
                    }
                    UpdateLocalDiscordFromState();
                });
            }
            catch { /* ignore transient probe errors */ }
            finally
            {
                Interlocked.Exchange(ref _probeInFlight, 0);
            }
        });
    }

    private void UpdateLocalDiscordFromState()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        bool active = DiscordRpcEnabled && VrcRunning;
        // Skip Discord RPC allocations and NamedPipe wakeups entirely when never enabled/activated.
        if (!active && !_discordHasBeenActivated)
        {
            return;
        }

        bool isPrivate = string.Equals(CurrentInstanceLocation, "private", StringComparison.OrdinalIgnoreCase);
        bool showWorld = DiscordWorldIntegration && !(DiscordHidePrivateWorld && isPrivate);
        string details = !showWorld
            ? (isPrivate ? "Private World" : "VRChat")
            : (string.IsNullOrWhiteSpace(CurrentInstanceWorldName) ? "VRChat" : CurrentInstanceWorldName);
        int playerCount = InstancePlayers.Count;
        string stateText = !DiscordInstance
            ? "Playing VRChat"
            : (playerCount > 0 ? $"In Room ({playerCount} players)" : "Playing VRChat");
        if (DiscordShowPlatform)
        {
            stateText += SteamVrRunning ? " · VR" : " · Desktop";
        }
        string resolvedDetails = DiscordWorldNameAsStatus ? details : (showWorld ? $"Playing in {details}" : details);
        string largeImage = DiscordShowImages ? "vrcx" : string.Empty;
        string largeText = DiscordWorldNameAsStatus ? details : "云VRCXD";
        bool showJoinButton = DiscordJoinButton && DiscordInstance && !isPrivate;
        bool showMediaImage = DiscordShowImages && DiscordMediaImage;
        int partySize = DiscordInstance ? playerCount : 0;
        int partyMax = DiscordInstance ? Math.Max(playerCount, 16) : 0;

        string fingerprint = $"{active}|{resolvedDetails}|{stateText}|{largeImage}|{largeText}|{showJoinButton}|{showMediaImage}|{partySize}|{partyMax}";
        if (string.Equals(fingerprint, _lastDiscordPayloadFingerprint, StringComparison.Ordinal))
        {
            return;
        }
        _lastDiscordPayloadFingerprint = fingerprint;
        if (active)
        {
            _discordHasBeenActivated = true;
        }

        var payload = new JObject
        {
            ["active"] = active,
            ["details"] = resolvedDetails,
            ["stateText"] = stateText,
            ["largeImage"] = largeImage,
            ["largeText"] = largeText,
            ["showJoinButton"] = showJoinButton,
            ["showMediaImage"] = showMediaImage,
            ["partySize"] = partySize,
            ["partyMax"] = partyMax
        };
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                _nativeEngine.UpdateLocalDiscordPresence(payload);
            }
            catch { /* ignore */ }
        });
    }

    /// <summary>
    /// Automatically throttles timers, trims image cache budget, and compacts idle working set
    /// when the main window is minimized or hidden to the system tray; restores immediately on wake.
    /// </summary>
    public void SetWindowBackgroundSuspended(bool suspended)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_isWindowBackgroundSuspended == suspended) return;
        _isWindowBackgroundSuspended = suspended;

        CancellationTokenSource? prevTrim = Interlocked.Exchange(ref _backgroundTrimCts, null);
        if (prevTrim != null)
        {
            try { prevTrim.Cancel(); } catch { /* ignore */ }
            try { prevTrim.Dispose(); } catch { /* ignore */ }
        }

        if (suspended)
        {
            try { _clockTimer.Stop(); } catch { /* ignore */ }
            _probeTimer.Interval = TimeSpan.FromSeconds(30);
            _rssTimer.Interval = ResolveRssTimerInterval(_config.IsStandaloneServer, isBackgroundSuspended: true);
            UpdateChatPollTimerState();
            _imageCache.TrimMemoryCache(12L * 1024L * 1024L);

            var trimCts = new CancellationTokenSource();
            CancellationToken ct = trimCts.Token;
            CancellationTokenSource? replaced = Interlocked.Exchange(ref _backgroundTrimCts, trimCts);
            if (replaced != null)
            {
                try { replaced.Cancel(); } catch { /* ignore */ }
                try { replaced.Dispose(); } catch { /* ignore */ }
            }
            if (Volatile.Read(ref _disposed) != 0)
            {
                CancellationTokenSource? orphan = Interlocked.Exchange(ref _backgroundTrimCts, null);
                if (orphan != null)
                {
                    try { orphan.Cancel(); } catch { /* ignore */ }
                    try { orphan.Dispose(); } catch { /* ignore */ }
                }
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                    {
                        LocalProcessMonitor.TryTrimWorkingSet(compactLoh: true);
                    }
                }
                catch { /* ignore cancellation */ }
            });
        }
        else
        {
            _probeTimer.Interval = TimeSpan.FromSeconds(10);
            _rssTimer.Interval = ResolveRssTimerInterval(_config.IsStandaloneServer, isBackgroundSuspended: false);
            try { _clockTimer.Start(); } catch { /* ignore */ }
            UpdateClocksAndUptime();
            UpdateChatPollTimerState();
            if (Interlocked.Exchange(ref _pendingResumeGameLogRefresh, 0) == 1 &&
                IsMainWorkspaceReady &&
                Volatile.Read(ref _disposed) == 0)
            {
                if (string.Equals(ActiveNavKey, "game_log", StringComparison.OrdinalIgnoreCase))
                {
                    _ = RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
                }
                else if (string.Equals(ActiveNavKey, "player_list", StringComparison.OrdinalIgnoreCase))
                {
                    _ = LoadPlayerListAsync();
                }
            }
        }
    }

    private void UpdateClocksAndUptime()
    {
        TickOnlineFriendDurations();
        if (string.Equals(ActiveNavKey, "player_list", StringComparison.OrdinalIgnoreCase) && HasCurrentInstanceWorld)
        {
            OnPropertyChanged(nameof(CurrentInstanceTimerText));
            foreach (InstancePlayerItem p in InstancePlayers)
            {
                p.RefreshDurationTick();
            }
        }
        DateTimeOffset now = DateTimeOffset.Now;
        ClockLocalText = Use24HourClock ? now.ToString("HH:mm:ss") : now.ToString("hh:mm:ss tt");
        ClockUtcText = "UTC " + now.UtcDateTime.ToString("HH:mm");

        TimeSpan session = DateTimeOffset.UtcNow - _sessionStartUtc;
        SessionUptimeText = FormatSpan(session);

        long totalSecs = _totalUptimeBaseSeconds;
        if (_totalUptimeSyncedAt > DateTimeOffset.MinValue)
        {
            totalSecs += (long)(DateTimeOffset.UtcNow - _totalUptimeSyncedAt).TotalSeconds;
        }
        else
        {
            totalSecs = (long)session.TotalSeconds;
        }
        TotalUptimeText = FormatTotalUptime(Math.Max(0, totalSecs));
        RefreshPresenceDurationTexts();
    }

    public static string FormatTotalUptime(long elapsedSeconds) => CloudWorkerClient.FormatTotalUptimeSeconds(elapsedSeconds);

    private static string FormatSpan(TimeSpan ts)
    {
        int totalHours = (int)ts.TotalHours;
        return $"{totalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try { ClearSensitiveSecurityState(); } catch { /* ignore */ }
        try { ReplaceInspectedScreenshotBitmap(null); } catch { /* ignore */ }
        try { _cloud.UnauthorizedResponseDetected -= _cloudUnauthorizedHandler; } catch { /* ignore */ }
        try { Notifications.CollectionChanged -= _notificationsChangedHandler; } catch { /* ignore */ }
        try { FreshEmergencyBackupTokens.CollectionChanged -= _emergencyTokensChangedHandler; } catch { /* ignore */ }
        try { _clockTimer.Stop(); _clockTimer.Tick -= _clockTickHandler; } catch { /* ignore */ }
        try { _probeTimer.Stop(); _probeTimer.Tick -= _probeTickHandler; } catch { /* ignore */ }
        try { _rssTimer.Stop(); _rssTimer.Tick -= _rssTickHandler; } catch { /* ignore */ }
        DisposeCloudPresenceTimer();
        try { _swrCache.Dispose(); } catch { /* ignore */ }
        StopChatPollTimer();
        CancellationTokenSource? pendingSave = Interlocked.Exchange(ref _brightnessSaveCts, null);
        if (pendingSave != null)
        {
            try { pendingSave.Cancel(); } catch { /* ignore */ }
            try { pendingSave.Dispose(); } catch { /* ignore */ }
        }
        CancellationTokenSource? pendingFeedSearch = Interlocked.Exchange(ref _feedSearchDebounceCts, null);
        if (pendingFeedSearch != null)
        {
            try { pendingFeedSearch.Cancel(); } catch { /* ignore */ }
            try { pendingFeedSearch.Dispose(); } catch { /* ignore */ }
        }
        CancellationTokenSource? pendingGlSearch = Interlocked.Exchange(ref _gameLogSearchDebounceCts, null);
        if (pendingGlSearch != null)
        {
            try { pendingGlSearch.Cancel(); } catch { /* ignore */ }
            try { pendingGlSearch.Dispose(); } catch { /* ignore */ }
        }
        CancellationTokenSource? pendingBgTrim = Interlocked.Exchange(ref _backgroundTrimCts, null);
        if (pendingBgTrim != null)
        {
            try { pendingBgTrim.Cancel(); } catch { /* ignore */ }
            try { pendingBgTrim.Dispose(); } catch { /* ignore */ }
        }
        CancellationTokenSource? pendingTyping = Interlocked.Exchange(ref _chatTypingResetCts, null);
        if (pendingTyping != null)
        {
            try { pendingTyping.Cancel(); } catch { /* ignore */ }
            try { pendingTyping.Dispose(); } catch { /* ignore */ }
        }
        try { _lifeCts.Cancel(); } catch { /* ignore */ }
        try { _lifeCts.Dispose(); } catch { /* ignore */ }
    }
}

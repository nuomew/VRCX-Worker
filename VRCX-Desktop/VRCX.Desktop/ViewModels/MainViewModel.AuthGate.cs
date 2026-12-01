using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.Views.Icons;
using VRCX.SyncPlugin;

namespace VRCX.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public event Action? RequestOpenCustomNavDialog;

    // --- Strict 1:1 Web Gate Stage State (CloudGate -> Login.vue -> MainLayout) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloudGateView))]
    [NotifyPropertyChangedFor(nameof(IsVrcLoginView))]
    [NotifyPropertyChangedFor(nameof(IsMainWorkspaceReady))]
    [NotifyPropertyChangedFor(nameof(IsClassicActive))]
    [NotifyPropertyChangedFor(nameof(IsLookbookActive))]
    [NotifyPropertyChangedFor(nameof(IsArchiveActive))]
    [NotifyPropertyChangedFor(nameof(HasActiveOverlayMenu))]
    [NotifyPropertyChangedFor(nameof(IsClassicHelpOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicManageOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialThemeOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialManageOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicThemeSubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialHelpSubmenuOpen))]
    private bool _isCloudAuthenticated;

    partial void OnIsCloudAuthenticatedChanged(bool value)
    {
        NotifyChatTranslationApiDerivedProperties();
        UpdateChatPollTimerState();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloudGateView))]
    [NotifyPropertyChangedFor(nameof(IsVrcLoginView))]
    [NotifyPropertyChangedFor(nameof(IsMainWorkspaceReady))]
    [NotifyPropertyChangedFor(nameof(IsClassicActive))]
    [NotifyPropertyChangedFor(nameof(IsLookbookActive))]
    [NotifyPropertyChangedFor(nameof(IsArchiveActive))]
    [NotifyPropertyChangedFor(nameof(HasActiveOverlayMenu))]
    [NotifyPropertyChangedFor(nameof(IsClassicHelpOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicManageOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialThemeOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialManageOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicThemeSubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsClassicDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialDensitySubmenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditorialHelpSubmenuOpen))]
    private bool _isVrchatLoggedIn;

    public bool IsCloudGateView => !IsCloudAuthenticated;
    public bool IsVrcLoginView => IsCloudAuthenticated && !IsVrchatLoggedIn;
    public bool IsMainWorkspaceReady => IsCloudAuthenticated && IsVrchatLoggedIn;
    public bool IsClassicActive => IsMainWorkspaceReady && IsClassicShell;
    public bool IsLookbookActive => IsMainWorkspaceReady && IsLookbookShell;
    public bool IsArchiveActive => IsMainWorkspaceReady && IsArchiveShell;

    // --- Stage 1: Full-Screen Cloud Gate Form ---
    [ObservableProperty] private string _gateCloudUrl = string.Empty;
    [ObservableProperty] private string _gateSyncSecret = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGateSyncKeyMode))]
    [NotifyPropertyChangedFor(nameof(IsGatePasscodeMode))]
    private string _gateAuthMode = DesktopCloudAuthModes.SyncKey;
    public bool IsGateSyncKeyMode => !string.Equals(GateAuthMode, DesktopCloudAuthModes.Passcode, StringComparison.OrdinalIgnoreCase);
    public bool IsGatePasscodeMode => string.Equals(GateAuthMode, DesktopCloudAuthModes.Passcode, StringComparison.OrdinalIgnoreCase);
    [ObservableProperty] private string _gatePasscode = string.Empty;
    [ObservableProperty] private string _gateTotpCode = string.Empty;
    [ObservableProperty] private string _gateStaticPasscode = string.Empty;
    [ObservableProperty] private bool _gateNeedsPrimaryPasscode = true;
    [ObservableProperty] private bool _gateNeedsTotp;
    [ObservableProperty] private bool _gateNeedsStaticPasscode;
    [ObservableProperty] private bool _gateProxyEnabled;
    private readonly PendingCloudSessionState _pendingGateSession = new();
    private bool _suppressGateUrlReset;

    partial void OnGateCloudUrlChanged(string value)
    {
        if (_suppressGateUrlReset) return;
        if (!_pendingGateSession.IsSameOrigin(value))
        {
            _pendingGateSession.Clear();
        }
        GateNeedsPrimaryPasscode = true;
        GateNeedsStaticPasscode = false;
        GateNeedsTotp = false;
    }

    private void SetGateCloudUrlSilently(string url)
    {
        _suppressGateUrlReset = true;
        try { GateCloudUrl = url; }
        finally { _suppressGateUrlReset = false; }
    }

    private void ResetGatePromptState(bool clearInputs = true)
    {
        _pendingGateSession.Clear();
        GateNeedsPrimaryPasscode = true;
        GateNeedsStaticPasscode = false;
        GateNeedsTotp = false;
        if (clearInputs)
        {
            GatePasscode = string.Empty;
            GateStaticPasscode = string.Empty;
            GateTotpCode = string.Empty;
        }
    }
    [ObservableProperty] private string _gateProxyAddress = string.Empty;
    [ObservableProperty] private bool _gateBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGateError))]
    private string _gateErrorMessage = string.Empty;
    public bool HasGateError => !string.IsNullOrWhiteSpace(GateErrorMessage);
    [ObservableProperty] private string _gateStatusMessage = string.Empty;

    // --- Stage 2: Full-Screen VRChat Login Form (1:1 Web Login.vue) ---
    [ObservableProperty] private string _loginUsername = string.Empty;
    [ObservableProperty] private string _loginPassword = string.Empty;
    [ObservableProperty] private bool _loginSaveCredentials = true;
    [ObservableProperty] private bool _loginAwaitingTwoFactor;
    [ObservableProperty] private string _loginTwoFactorType = "totp";
    [ObservableProperty] private string _loginTwoFactorCode = string.Empty;
    [ObservableProperty] private bool _loginBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoginError))]
    private string _loginErrorMessage = string.Empty;
    public bool HasLoginError => !string.IsNullOrWhiteSpace(LoginErrorMessage);
    [ObservableProperty] private string _loginStatusMessage = string.Empty;
    public ObservableCollection<SavedVrchatCredentialRecord> SavedVrchatAccounts { get; } = new();
    public bool HasSavedVrchatAccounts => SavedVrchatAccounts.Count > 0;

    // --- 1:1 Web Manage Submenus: Theme checks, Table Density & Custom Nav ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTableDensityStandard))]
    [NotifyPropertyChangedFor(nameof(IsTableDensityComfortable))]
    [NotifyPropertyChangedFor(nameof(IsTableDensityCompact))]
    private string _tableDensity = "comfortable";

    public bool IsTableDensityStandard => string.Equals(TableDensity, "standard", StringComparison.OrdinalIgnoreCase);
    public bool IsTableDensityComfortable => string.Equals(TableDensity, "comfortable", StringComparison.OrdinalIgnoreCase);
    public bool IsTableDensityCompact => string.Equals(TableDensity, "compact", StringComparison.OrdinalIgnoreCase);

    public bool IsThemeSystem => string.Equals(ThemeMode, "system", StringComparison.OrdinalIgnoreCase);
    public bool IsThemeLight => string.Equals(ThemeMode, "light", StringComparison.OrdinalIgnoreCase);
    public bool IsThemeDark => string.Equals(ThemeMode, "dark", StringComparison.OrdinalIgnoreCase);
    public bool IsThemeMidnight => string.Equals(ThemeMode, "midnight", StringComparison.OrdinalIgnoreCase);
    public bool IsThemeLookbook => string.Equals(ThemeMode, "lookbook", StringComparison.OrdinalIgnoreCase);
    public bool IsThemeArchive => string.Equals(ThemeMode, "archive", StringComparison.OrdinalIgnoreCase);

    public bool IsColorDefault => string.Equals(ThemeColor, "default", StringComparison.OrdinalIgnoreCase);
    public bool IsColorBlue => string.Equals(ThemeColor, "blue", StringComparison.OrdinalIgnoreCase);
    public bool IsColorGreen => string.Equals(ThemeColor, "green", StringComparison.OrdinalIgnoreCase);
    public bool IsColorOrange => string.Equals(ThemeColor, "orange", StringComparison.OrdinalIgnoreCase);
    public bool IsColorRed => string.Equals(ThemeColor, "red", StringComparison.OrdinalIgnoreCase);
    public bool IsColorRose => string.Equals(ThemeColor, "rose", StringComparison.OrdinalIgnoreCase);
    public bool IsColorViolet => string.Equals(ThemeColor, "violet", StringComparison.OrdinalIgnoreCase);
    public bool IsColorYellow => string.Equals(ThemeColor, "yellow", StringComparison.OrdinalIgnoreCase);

    private readonly HashSet<string> _hiddenNavKeys = new(StringComparer.OrdinalIgnoreCase);

    private void NotifyThemeSelectionProperties()
    {
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeMidnight));
        OnPropertyChanged(nameof(IsThemeLookbook));
        OnPropertyChanged(nameof(IsThemeArchive));
    }

    private void NotifyColorSelectionProperties()
    {
        OnPropertyChanged(nameof(IsColorDefault));
        OnPropertyChanged(nameof(IsColorBlue));
        OnPropertyChanged(nameof(IsColorGreen));
        OnPropertyChanged(nameof(IsColorOrange));
        OnPropertyChanged(nameof(IsColorRed));
        OnPropertyChanged(nameof(IsColorRose));
        OnPropertyChanged(nameof(IsColorViolet));
        OnPropertyChanged(nameof(IsColorYellow));
    }

    private void HydrateGateAndMenuState(DesktopConfig cfg)
    {
        SetGateCloudUrlSilently(cfg.CloudUrl);
        GateAuthMode = cfg.EffectiveCloudAuthMode;
        ResetGatePromptState(clearInputs: true);
        GateProxyEnabled = cfg.ProxyEnabled;
        GateProxyAddress = cfg.ProxyAddress;
        TableDensity = string.IsNullOrWhiteSpace(cfg.TableDensity) ? "comfortable" : cfg.TableDensity.Trim().ToLowerInvariant();
        DesktopThemeManager.ApplyTableDensity(Application.Current, TableDensity);

        _hiddenNavKeys.Clear();
        if (!string.IsNullOrWhiteSpace(cfg.HiddenNavKeysJson))
        {
            try
            {
                var keys = JsonConvert.DeserializeObject<List<string>>(cfg.HiddenNavKeysJson);
                if (keys != null)
                {
                    foreach (string k in keys)
                    {
                        if (!string.IsNullOrWhiteSpace(k)) _hiddenNavKeys.Add(k.Trim());
                    }
                }
            }
            catch { /* ignore malformed custom nav json */ }
        }

        SavedVrchatAccounts.Clear();
        if (!string.IsNullOrWhiteSpace(cfg.SavedVrchatCredentialsJson))
        {
            try
            {
                var list = JsonConvert.DeserializeObject<List<SavedVrchatCredentialRecord>>(cfg.SavedVrchatCredentialsJson);
                if (list != null)
                {
                    foreach (var rec in list)
                    {
                        SavedVrchatAccounts.Add(rec);
                        if (!string.IsNullOrWhiteSpace(rec.AvatarUrl))
                        {
                            _imageCache.LoadInto(rec.AvatarUrl, cfg, bmp => rec.AvatarBitmap = bmp);
                        }
                    }
                }
            }
            catch { /* ignore malformed saved credentials */ }
        }
        OnPropertyChanged(nameof(HasSavedVrchatAccounts));
    }

    [RelayCommand]
    public void SelectGateAuthMode(string mode)
    {
        GateAuthMode = DesktopCloudAuthModes.Normalize(mode);
        ResetGatePromptState(clearInputs: true);
        GateErrorMessage = string.Empty;
        GateStatusMessage = string.Empty;
    }

    private DesktopConfig? BuildGateCandidateConfig(out string error)
    {
        DesktopConfig baseCfg = _configStore.LoadConfig();
        if (!DesktopConfig.TryBuildValidatedCandidate(
                baseCfg,
                GateCloudUrl,
                GateAuthMode,
                GateSyncSecret,
                GateProxyEnabled,
                GateProxyAddress,
                SelectedLanguage,
                out DesktopConfig candidate,
                out string normalizedUrl,
                out error))
        {
            return null;
        }
        if (candidate.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode &&
            _pendingGateSession.TryGetForUrl(candidate.CloudUrl, out string pendingCookie))
        {
            // Fresh in-memory session from this interaction (Step 1 or Test Connection) always takes precedence
            // over any stale same-origin cookie still sitting on disk.
            candidate.CloudSessionCookie = pendingCookie;
        }
        if (!string.Equals(GateCloudUrl, normalizedUrl, StringComparison.Ordinal))
        {
            SetGateCloudUrlSilently(normalizedUrl);
        }
        return candidate;
    }

    private void ApplyGateProbeFollowUpState(DesktopConfig candidate, CloudProbeResult probe, bool isTestOnly)
    {
        GateNeedsPrimaryPasscode = probe.RequiresPasscode || (!probe.RequiresStaticPasscode && !probe.RequiresTotp);
        GateNeedsTotp = probe.RequiresTotp;
        GateNeedsStaticPasscode = probe.RequiresStaticPasscode;
        if (probe.SuggestPasscodeFallback)
        {
            GateAuthMode = DesktopCloudAuthModes.Passcode;
        }

        string effectiveUrl = !string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl)
            ? probe.NormalizedCloudUrl
            : candidate.CloudUrl;
        bool isEffectivePasscode = candidate.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode || probe.SuggestPasscodeFallback;
        if (!isEffectivePasscode)
        {
            _pendingGateSession.Clear();
            return;
        }

        if (probe.Ok)
        {
            if (isTestOnly && !string.IsNullOrWhiteSpace(probe.SessionCookie))
            {
                // Preserve verified Passcode/2FA session in memory and clear raw password/TOTP boxes so
                // immediately clicking "Verify & Connect" reuses the verified cookie instead of re-posting
                // /api/auth/login without TOTP (or hitting TOTP_CODE_REUSED).
                _pendingGateSession.Store(effectiveUrl, probe.SessionCookie);
                GatePasscode = string.Empty;
                GateStaticPasscode = string.Empty;
                GateTotpCode = string.Empty;
            }
            else if (!isTestOnly)
            {
                _pendingGateSession.Clear();
            }
            return;
        }

        if (probe.RequiresPasscode && probe.Unauthorized)
        {
            _pendingGateSession.Clear();
        }
        else if (!probe.RequiresPasscode &&
                 (probe.RequiresStaticPasscode || probe.RequiresTotp) &&
                 !string.IsNullOrWhiteSpace(probe.SessionCookie))
        {
            // Keep Step 1 primary session cookie in memory (scoped strictly to the same origin) for Step 2 verification.
            _pendingGateSession.Store(effectiveUrl, probe.SessionCookie);
        }
    }

    [RelayCommand]
    public async Task TestCloudGateAsync()
    {
        if (GateBusy) return;
        DesktopConfig? candidate = BuildGateCandidateConfig(out string buildErr);
        if (candidate == null)
        {
            GateErrorMessage = buildErr;
            return;
        }
        GateBusy = true;
        GateErrorMessage = string.Empty;
        GateStatusMessage = "正在测试云端连通性与身份鉴权…";
        try
        {
            CloudProbeResult probe = await _cloud.ProbeAndAuthenticateCloudAsync(
                candidate,
                passcode: (IsGatePasscodeMode && GateNeedsPrimaryPasscode) ? GatePasscode : null,
                totp: (IsGatePasscodeMode && GateNeedsTotp) ? GateTotpCode : null,
                staticPasscode: (IsGatePasscodeMode && GateNeedsStaticPasscode) ? GateStaticPasscode : null,
                ct: _lifeCts.Token);

            ApplyGateProbeFollowUpState(candidate, probe, isTestOnly: true);
            if (!probe.Ok)
            {
                GateStatusMessage = string.Empty;
                GateErrorMessage = probe.Message;
                return;
            }
            if (!string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl))
            {
                SetGateCloudUrlSilently(probe.NormalizedCloudUrl);
                candidate.CloudUrl = probe.NormalizedCloudUrl;
            }
            GateStatusMessage = probe.Message;
        }
        catch (Exception ex)
        {
            GateStatusMessage = string.Empty;
            GateErrorMessage = FormatFriendlyError(ex);
        }
        finally
        {
            GateBusy = false;
        }
    }

    [RelayCommand]
    public async Task ConnectCloudGateAsync()
    {
        if (GateBusy) return;
        DesktopConfig? candidate = BuildGateCandidateConfig(out string buildErr);
        if (candidate == null)
        {
            GateErrorMessage = buildErr;
            return;
        }
        GateBusy = true;
        GateErrorMessage = string.Empty;
        GateStatusMessage = "正在验证云端身份认证…";
        bool shouldRefreshWorkspace = false;
        try
        {
            CloudProbeResult probe = await _cloud.ProbeAndAuthenticateCloudAsync(
                candidate,
                passcode: (IsGatePasscodeMode && GateNeedsPrimaryPasscode) ? GatePasscode : null,
                totp: (IsGatePasscodeMode && GateNeedsTotp) ? GateTotpCode : null,
                staticPasscode: (IsGatePasscodeMode && GateNeedsStaticPasscode) ? GateStaticPasscode : null,
                ct: _lifeCts.Token);

            ApplyGateProbeFollowUpState(candidate, probe, isTestOnly: false);

            if (!probe.Ok)
            {
                GateStatusMessage = string.Empty;
                GateErrorMessage = probe.Message;
                return;
            }

            if (!string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl))
            {
                SetGateCloudUrlSilently(probe.NormalizedCloudUrl);
                candidate.CloudUrl = probe.NormalizedCloudUrl;
            }
            if (!string.IsNullOrWhiteSpace(probe.SessionCookie))
            {
                candidate.CloudSessionCookie = probe.SessionCookie;
            }
            if (!string.IsNullOrWhiteSpace(probe.DeviceId))
            {
                candidate.DeviceId = probe.DeviceId.Trim();
            }
            if (!string.IsNullOrWhiteSpace(probe.DeviceName))
            {
                candidate.DeviceName = probe.DeviceName.Trim();
            }
            GateSyncSecret = string.Empty;
            ResetGatePromptState(clearInputs: true);
            GateStatusMessage = probe.Message;
            shouldRefreshWorkspace = await ApplySavedConnectionConfigAsync(candidate, deferInitialRefresh: true);
        }
        catch (Exception ex)
        {
            GateStatusMessage = string.Empty;
            GateErrorMessage = FormatFriendlyError(ex);
        }
        finally
        {
            GateBusy = false;
        }

        if (shouldRefreshWorkspace && IsMainWorkspaceReady)
        {
            await RefreshAllInitialDataAsync(skipInitialUserFetch: true);
        }
    }

    public void HandleCloudUnauthorized(
        string? reason = null,
        bool preserveGatePrompts = false,
        string? pendingPrimaryCookie = null,
        string? pendingPrimaryUrl = null)
    {
        if (Interlocked.CompareExchange(ref _unauthorizedHandlingFlag, 1, 0) != 0)
        {
            return;
        }
        void ApplyOnUi()
        {
            try
            {
                bool hadCookie = false;
                lock (_configSaveLock)
                {
                    hadCookie = _config.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode &&
                                !string.IsNullOrWhiteSpace(_config.CloudSessionCookie);
                    if (hadCookie)
                    {
                        try
                        {
                            DesktopConfig cfg = _configStore.LoadConfig();
                            cfg.CloudSessionCookie = string.Empty;
                            _configStore.SaveConfig(cfg);
                            _config = cfg;
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"Failed to clear rejected session cookie: {ex.Message}");
                        }
                    }
                }

                CloseOverlayMenus();
                IsLookbookSalonOpen = false;
                IsCloudConnected = false;
                IsCloudAuthenticated = false;
                IsVrchatLoggedIn = false;
                CurrentUser = null;
                CurrentUserAvatarBitmap = null;
                ResetVrchatSessionCollections();
                ResetCloudPresenceState();
                if (!preserveGatePrompts)
                {
                    ResetGatePromptState(clearInputs: true);
                }
                else if (!string.IsNullOrWhiteSpace(pendingPrimaryCookie) && !string.IsNullOrWhiteSpace(pendingPrimaryUrl))
                {
                    _pendingGateSession.Store(pendingPrimaryUrl, pendingPrimaryCookie);
                }
                else
                {
                    _pendingGateSession.Clear();
                }
                LoginBusy = false;
                LoginAwaitingTwoFactor = false;
                LoginTwoFactorCode = string.Empty;
                LoginPassword = string.Empty;
                LoginErrorMessage = string.Empty;
                LoginStatusMessage = string.Empty;
                GlobalErrorMessage = string.Empty;
                GateStatusMessage = string.Empty;
                GateErrorMessage = string.IsNullOrWhiteSpace(reason)
                    ? "云端认证失败（401），请重新验证同步密钥或访问密码。"
                    : reason;
                OnPropertyChanged(nameof(IsEffectiveLocalDirect));
            }
            finally
            {
                Interlocked.Exchange(ref _unauthorizedHandlingFlag, 0);
            }
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) ApplyOnUi();
        else Avalonia.Threading.Dispatcher.UIThread.Post(ApplyOnUi);
    }

    private void ResetVrchatSessionCollections()
    {
        // Invalidate all in-flight SWR cloud fetches from previous account/session immediately
        BumpSwrSessionEpoch();
        Interlocked.Increment(ref _myAvatarsLoadEpoch);
        Interlocked.Increment(ref _friendLogLoadEpoch);
        Interlocked.Increment(ref _moderationLoadEpoch);
        Interlocked.Increment(ref _notificationsLoadEpoch);
        Interlocked.Increment(ref _hotWorldsLoadEpoch);
        CloseOverlayMenus();
        IsLookbookSalonOpen = false;
        AllFriends.Clear();
        AllOnlineFriends.Clear();
        FavoriteOnlineFriends.Clear();
        OnlineFriends.Clear();
        ActiveWebFriends.Clear();
        OfflineFriends.Clear();
        FilteredFriendTable.Clear();
        _friendFavoriteIds.Clear();
        _friendFavoriteGroups.Clear();
        _hasLoadedRemoteFavorites = false;
        _sessionFreeStoreCache.Clear();
        _sessionInventoryBundleCache.Clear();
        DismissWorkspaceToast();
        SameInstanceGroups.Clear();
        VisibleFavoriteOnlineFriends.Clear();
        VisibleOnlineFriends.Clear();
        ActiveGroupInstances.Clear();
        FilteredLocationFriends.Clear();
        SameInstanceWorldGroups.Clear();
        FavoriteLocationGroups.Clear();
        _collapsedFavLocationGroups.Clear();
        FeedEntries.Clear();
        FilteredFeedEntries.Clear();
        PagedFeedEntries.Clear();
        CancelPendingFeedSearchDebounce();
        Interlocked.Increment(ref _feedLookupEpoch);
        _feedLoadedFromCloud = false;
        _feedHistoryExpanded = false;
        _feedLastLookupWasServerSearch = false;
        FeedHasMore = false;
        FeedLoading = false;
        FeedLoadingMore = false;
        FeedDateFromText = string.Empty;
        FeedDateToText = string.Empty;
        FeedDateFromApplied = string.Empty;
        FeedDateToApplied = string.Empty;
        FeedDateValidationError = string.Empty;
        FeedPagination?.ResetDateNavigator();
        _suppressFeedPageSliceRebuild = true;
        try { FeedPageIndex = 0; }
        finally { _suppressFeedPageSliceRebuild = false; }
        OnPropertyChanged(nameof(HasFeedDateFilter));
        OnPropertyChanged(nameof(FeedDateFilterCount));
        NotifyFeedPaginationFlags();
        CancelPendingGameLogSearchDebounce();
        Interlocked.Increment(ref _gameLogLookupEpoch);
        Interlocked.Increment(ref _gameLogSessionsEpoch);
        _lastSilentGameLogDateProbeUtc = DateTimeOffset.MinValue;
        _lastObservedPluginTotalUploadedEvents = -1;
        _lastObservedPluginGameLogUploadAt = string.Empty;
        _lastObservedCloudGameLogWatermark = null;
        Interlocked.Exchange(ref _pendingForceGameLogRefresh, 0);
        Interlocked.Exchange(ref _pendingResumeGameLogRefresh, 0);
        GameLogEntries.Clear();
        FilteredGameLogEntries.Clear();
        PagedGameLogEntries.Clear();
        GameLogSessions.Clear();
        _sessionsRawLocations.Clear();
        _sessionsRawEvents.Clear();
        _sessionsOldestLocationId = 0;
        GameLogSessionsHasMore = false;
        GameLogSessionsLoading = false;
        GameLogHasMore = false;
        GameLogLoading = false;
        GameLogLoadingMore = false;
        _gameLogLastLookupWasServerSearch = false;
        GameLogDateFromText = string.Empty;
        GameLogDateToText = string.Empty;
        GameLogDateFromApplied = string.Empty;
        GameLogDateToApplied = string.Empty;
        GameLogDateValidationError = string.Empty;
        OnPropertyChanged(nameof(HasGameLogDateFilter));
        GameLogPagination?.ResetDateNavigator();
        _suppressGameLogPageSliceRebuild = true;
        try { GameLogPageIndex = 0; }
        finally { _suppressGameLogPageSliceRebuild = false; }
        NotifyGameLogPaginationFlags();
        InstancePlayers.Clear();
        SearchResults.Clear();
        Interlocked.Increment(ref _favoritesLoadEpoch);
        FavoriteItems.Clear();
        _onlineFavoriteGroupsCatalog.Clear();
        OnlineFavoriteGroups.Clear();
        _localFavoriteBuckets.Clear();
        LocalFavoriteGroups.Clear();
        ActiveGroupFavorites.Clear();
        _suppressFavoriteGroupSelectionChange = true;
        try { SelectedFavoriteGroupKey = string.Empty; }
        finally { _suppressFavoriteGroupSelectionChange = false; }
        _sessionFreeStoreCache.Clear();
        _sessionInventoryBundleCache.Clear();
        MyAvatars.Clear();
        FilteredMyAvatars.Clear();
        FriendLogEntries.Clear();
        FilteredFriendLogEntries.Clear();
        ModerationEntries.Clear();
        FilteredModerationEntries.Clear();
        Notifications.Clear();
        FilteredNotifications.Clear();
        HotWorlds.Clear();
        HotWorldsLeftCol.Clear();
        HotWorldsRightCol.Clear();
        SelectedHotWorldVisitors.Clear();
        MutualFriendStats.Clear();
        MutualFriendEdges.Clear();
        TodayActivitySlices.Clear();
        ResetInstanceActivitySessionState();
        CloudScreenshots.Clear();
        GalleryDateGroups.Clear();
        CurrentGalleryFiles.Clear();
        CloudDevices.Clear();
        CloudDbQuotas.Clear();
        _userMemos.Clear();
        _seenOnlineFriendIds.Clear();
        _seenNotificationIds.Clear();
        _hasHydratedInitialOnlineSet = false;
        _hasHydratedInitialNotifSet = false;
        _lastRssSyncedAt = string.Empty;
        _lastFriendsDigest = string.Empty;
        _totalUptimeBaseSeconds = 0;
        _totalUptimeSyncedAt = DateTimeOffset.MinValue;
        CurrentInstanceWorldName = "—";
        CurrentInstanceLocation = string.Empty;
        CurrentInstanceGroupName = string.Empty;
        CurrentInstanceJoinedAtUtcMs = 0;
        ResetCurrentInstanceWorldMetadata();
        ResetPlayerListSessionCache();
        ResetChatTranslatorSession();
        try { _cloud.RssCache.Clear(); } catch { /* ignore */ }
        _cloud.ResetVrchatRoutingState();
        OnPropertyChanged(nameof(OnlineFriendsCount));
        OnPropertyChanged(nameof(TotalFriendsCount));
        OnPropertyChanged(nameof(OnlineRatioBadge));
        OnPropertyChanged(nameof(OnlineCompactCountText));
        OnPropertyChanged(nameof(ActiveGroupInstancesCount));
        OnPropertyChanged(nameof(HasActiveGroupInstances));
    }

    [RelayCommand]
    public void ReturnToCloudGate()
    {
        CloseOverlayMenus();
        IsLookbookSalonOpen = false;
        IsCloudAuthenticated = false;
        IsCloudConnected = false;
        IsVrchatLoggedIn = false;
        CurrentUser = null;
        _sessionFreeStoreCache.Clear();
        _sessionInventoryBundleCache.Clear();
        Interlocked.Exchange(ref _postLoginPromptRan, 0);
        ResetVrchatSessionCollections();
        ResetCloudPresenceState();
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));
        ResetGatePromptState(clearInputs: true);
        LoginBusy = false;
        LoginAwaitingTwoFactor = false;
        LoginTwoFactorCode = string.Empty;
        LoginPassword = string.Empty;
        LoginErrorMessage = string.Empty;
        LoginStatusMessage = string.Empty;
        GateErrorMessage = string.Empty;
        GateStatusMessage = string.Empty;
    }

    [RelayCommand]
    public async Task SubmitVrchatLoginAsync()
    {
        if (LoginBusy || !IsCloudAuthenticated) return;
        LoginErrorMessage = string.Empty;
        LoginStatusMessage = string.Empty;
        LoginBusy = true;
        try
        {
            if (!LoginAwaitingTwoFactor)
            {
                string user = (LoginUsername ?? string.Empty).Trim();
                string pass = LoginPassword ?? string.Empty;
                if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                {
                    LoginErrorMessage = "请输入 VRChat 用户名与密码";
                    return;
                }
                LoginStatusMessage = "正在登录 VRChat…";
                var (ok, req2Fa, kind, loggedUser, msg) = await _cloud.LoginVrchatAsync(_config, user, pass, _lifeCts.Token);
                if (!ok)
                {
                    LoginStatusMessage = string.Empty;
                    LoginErrorMessage = msg;
                    return;
                }
                if (req2Fa)
                {
                    LoginAwaitingTwoFactor = true;
                    LoginTwoFactorType = kind;
                    LoginTwoFactorCode = string.Empty;
                    LoginStatusMessage = $"账号密码验证通过，请输入 {kind} 二步验证码";
                    return;
                }
                await CompleteVrchatLoginAsync(loggedUser, user, pass);
            }
            else
            {
                string code = (LoginTwoFactorCode ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(code))
                {
                    LoginErrorMessage = "请输入二步验证码";
                    return;
                }
                LoginStatusMessage = "正在校验二步验证码…";
                var (ok, loggedUser, msg) = await _cloud.VerifyVrchatTwoFactorAsync(_config, LoginTwoFactorType, code, _lifeCts.Token);
                if (!ok)
                {
                    LoginStatusMessage = string.Empty;
                    LoginErrorMessage = msg;
                    return;
                }
                await CompleteVrchatLoginAsync(loggedUser, (LoginUsername ?? string.Empty).Trim(), LoginPassword ?? string.Empty);
            }
        }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
        }
        catch (Exception ex)
        {
            LoginStatusMessage = string.Empty;
            LoginErrorMessage = FormatFriendlyError(ex);
        }
        finally
        {
            LoginBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoginWithSavedAccountAsync(SavedVrchatCredentialRecord? rec)
    {
        if (rec == null || LoginBusy || !IsCloudAuthenticated) return;
        LoginUsername = rec.Username;
        LoginPassword = rec.Password;
        LoginAwaitingTwoFactor = false;
        LoginTwoFactorCode = string.Empty;
        await SubmitVrchatLoginAsync();
    }

    [RelayCommand]
    public void DeleteSavedAccount(SavedVrchatCredentialRecord? rec)
    {
        if (rec == null) return;
        SavedVrchatAccounts.Remove(rec);
        OnPropertyChanged(nameof(HasSavedVrchatAccounts));
        PersistSavedAccountsToConfig();
    }

    [RelayCommand]
    public void CancelVrchatTwoFactor()
    {
        _cloud.ResetVrchatRoutingState();
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));
        LoginAwaitingTwoFactor = false;
        LoginTwoFactorCode = string.Empty;
        LoginPassword = string.Empty;
        LoginStatusMessage = string.Empty;
        LoginErrorMessage = string.Empty;
    }

    private async Task CompleteVrchatLoginAsync(CurrentUserProfile? profile, string username, string password)
    {
        if (!IsCloudAuthenticated) return;
        CurrentUserProfile? resolved = profile ?? await _cloud.FetchCurrentVrchatUserAsync(_config, _lifeCts.Token);
        if (!IsCloudAuthenticated) return;
        if (resolved == null)
        {
            LoginStatusMessage = string.Empty;
            LoginErrorMessage = "登录成功但未能读取 VRChat 用户信息，请重试。";
            return;
        }
        ApplyCurrentUser(resolved);
        if (LoginSaveCredentials && !string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
        {
            UpsertSavedAccount(new SavedVrchatCredentialRecord
            {
                UserId = resolved.UserId,
                Username = username,
                DisplayName = resolved.DisplayName,
                Password = password,
                AvatarUrl = resolved.AvatarThumbnailUrl,
                Endpoint = IsEffectiveLocalDirect ? "Direct" : "Cloud"
            });
        }
        LoginPassword = string.Empty;
        LoginTwoFactorCode = string.Empty;
        LoginAwaitingTwoFactor = false;
        LoginStatusMessage = string.Empty;
        LoginErrorMessage = string.Empty;
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));
        IsVrchatLoggedIn = true;

        await RefreshAllInitialDataAsync(skipInitialUserFetch: true);
    }

    private void UpsertSavedAccount(SavedVrchatCredentialRecord entry)
    {
        for (int i = SavedVrchatAccounts.Count - 1; i >= 0; i--)
        {
            if (string.Equals(SavedVrchatAccounts[i].UserId, entry.UserId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(SavedVrchatAccounts[i].Username, entry.Username, StringComparison.OrdinalIgnoreCase))
            {
                SavedVrchatAccounts.RemoveAt(i);
            }
        }
        SavedVrchatAccounts.Insert(0, entry);
        OnPropertyChanged(nameof(HasSavedVrchatAccounts));
        PersistSavedAccountsToConfig();
    }

    private void PersistSavedAccountsToConfig()
    {
        try
        {
            lock (_configSaveLock)
            {
                DesktopConfig cfg = _configStore.LoadConfig();
                cfg.SavedVrchatCredentialsJson = JsonConvert.SerializeObject(SavedVrchatAccounts.ToList());
                _configStore.SaveConfig(cfg);
                _config = cfg;
            }
        }
        catch { /* ignore */ }
    }

    [RelayCommand]
    public async Task LogoutVrchatAsync()
    {
        CloseOverlayMenus();
        IsLookbookSalonOpen = false;
        bool cloudCleared = false;
        try
        {
            await _cloud.LogoutVrchatBestEffortAsync(_config, _lifeCts.Token);
            cloudCleared = await _cloud.VrcDirect.ClearCookiesAsync(_config, syncToCloud: true, _lifeCts.Token);
        }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
            return;
        }
        catch { /* best-effort clear */ }
        CurrentUser = null;
        CurrentUserAvatarBitmap = null;
        Interlocked.Exchange(ref _postLoginPromptRan, 0);
        ResetVrchatSessionCollections();
        ResetCloudPresenceState();
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));
        IsVrchatLoggedIn = false;
        LoginAwaitingTwoFactor = false;
        LoginTwoFactorCode = string.Empty;
        LoginPassword = string.Empty;
        LoginErrorMessage = cloudCleared ? string.Empty : "已退出本机会话，但同步清除云端 VRChat 会话失败；请检查网络或稍后在网页端确认退出。";
        LoginStatusMessage = cloudCleared ? "已退出当前 VRChat 账号" : string.Empty;
    }

    public void PrepareForDialogVrchatSwitch()
    {
        _sessionFreeStoreCache.Clear();
        _sessionInventoryBundleCache.Clear();
        Interlocked.Exchange(ref _postLoginPromptRan, 0);
        ResetVrchatSessionCollections();
        ResetCloudPresenceState();
        OnPropertyChanged(nameof(IsEffectiveLocalDirect));
    }

    [RelayCommand]
    public void SetTableDensity(string density)
    {
        string normalized = density?.Trim().ToLowerInvariant() switch
        {
            "standard" => "standard",
            "compact" => "compact",
            _ => "comfortable"
        };
        TableDensity = normalized;
        DesktopThemeManager.ApplyTableDensity(Application.Current, normalized);
        NotifyAutoFillTableMetrics();
        if (!_isHydratingConfig)
        {
            SaveUiPreferencesQuietly();
        }
    }

    [RelayCommand]
    public void OpenCustomNavDialog()
    {
        if (!IsMainWorkspaceReady) return;
        RequestOpenCustomNavDialog?.Invoke();
    }

    public List<CustomNavEntryOption> BuildCustomNavEditorOptions()
    {
        var all = new List<(string Key, string LabelKey, string IconKey)>
        {
            ("feed", "nav.feed", "feed"),
            ("friends_locations", "nav.friends_locations", "friends_locations"),
            ("game_log", "nav.game_log", "game_log"),
            ("player_list", "nav.player_list", "player_list"),
            ("search", "nav.search", "search"),
            ("favorites_friend", "nav.fav_friend", "fav_friend"),
            ("favorites_world", "nav.fav_world", "fav_world"),
            ("favorites_avatar", "nav.fav_avatar", "fav_avatar"),
            ("friend_log", "nav.friend_log", "friend_log"),
            ("friend_list", "nav.friend_list", "friend_list"),
            ("moderation", "nav.moderation", "moderation"),
            ("blacklist", "nav.blacklist", "blacklist"),
            ("notifications", "nav.notifications", "notifications"),
            ("my_avatars", "nav.my_avatars", "my_avatars"),
            ("charts_instance", "nav.charts_instance", "chart_activity"),
            ("charts_mutual", "nav.charts_mutual", "chart_mutual"),
            ("charts_hot_worlds", "nav.charts_hot_worlds", "chart_hot"),
            ("gallery_tools", "nav.gallery_tools", "folder_tools"),
            ("direct_access", "nav.direct_access", "direct_access")
        };
        return all.Select(x => new CustomNavEntryOption
        {
            Key = x.Key,
            Label = _locale[x.LabelKey],
            IconGeometry = NavIcons.Get(x.IconKey),
            IsVisible = !_hiddenNavKeys.Contains(x.Key)
        }).ToList();
    }

    public void SaveCustomNavOptions(IEnumerable<CustomNavEntryOption> options)
    {
        _hiddenNavKeys.Clear();
        foreach (CustomNavEntryOption opt in options)
        {
            if (!opt.IsVisible && !string.IsNullOrWhiteSpace(opt.Key))
            {
                _hiddenNavKeys.Add(opt.Key.Trim());
            }
        }
        BuildNavItems();
        // Guarantee at least one visible workspace page so user never locks out the navigation bar
        if (NavItems.Count == 0)
        {
            _hiddenNavKeys.Remove("feed");
            BuildNavItems();
        }
        EnsureActiveNavRemainsVisible();
        SaveUiPreferencesQuietly();
    }

    private void EnsureActiveNavRemainsVisible()
    {
        if (string.Equals(ActiveNavKey, "settings", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        bool stillVisible = false;
        string? firstVisibleKey = null;
        foreach (NavItemModel entry in NavItems)
        {
            if (entry.IsFolder)
            {
                foreach (NavItemModel c in entry.Children)
                {
                    firstVisibleKey ??= c.Key;
                    if (MatchesNavLeaf(c)) stillVisible = true;
                }
            }
            else
            {
                firstVisibleKey ??= entry.Key;
                if (MatchesNavLeaf(entry)) stillVisible = true;
            }
        }
        if (!stillVisible && !string.IsNullOrWhiteSpace(firstVisibleKey))
        {
            ActiveNavKey = firstVisibleKey;
            ActiveNavEntryKey = firstVisibleKey;
            SyncNavActiveStates();
        }
    }

    public void ResetCustomNavDefault()
    {
        _hiddenNavKeys.Clear();
        BuildNavItems();
        SaveUiPreferencesQuietly();
    }
}

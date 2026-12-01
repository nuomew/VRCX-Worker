using System;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class ConnectionDialog : Window
{
    private readonly MainViewModel? _vm;
    private readonly DesktopConfig _existing;
    private readonly PendingCloudSessionState _pendingSession = new();
    private string _selectedAuthMode = DesktopCloudAuthModes.SyncKey;
    private bool _initializing = true;
    private bool _suppressUrlReset;
    private bool _closed;
    private CancellationTokenSource? _probeCts;

    public ConnectionDialog()
    {
        InitializeComponent();
        _existing = new DesktopConfig();
    }

    public ConnectionDialog(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _existing = vm.ConfigStore.LoadConfig();
        _selectedAuthMode = _existing.EffectiveCloudAuthMode;
        Icon = App.LoadTrayWindowIcon();
        Views.Controls.DialogWindowHelper.AttachGlobalBrightnessOverlay(this);

        WindowsDwmHelper.AttachSquareChrome(
            this,
            () => DesktopThemeManager.ResolvePalette(_vm.ThemeMode, _vm.ThemeColor, _vm.ThemeBrightness).IsDark);
        Closed += (_, _) =>
        {
            _closed = true;
            _pendingSession.Clear();
            CancellationTokenSource? cts = Interlocked.Exchange(ref _probeCts, null);
            try { cts?.Cancel(); } catch { /* ignore */ }
            try { cts?.Dispose(); } catch { /* ignore */ }
        };

        SetCloudUrlSilently(_existing.CloudUrl);
        ProxyToggle.IsChecked = _existing.ProxyEnabled;
        ProxyAddressBox.Text = _existing.ProxyAddress;
        ProxyAddressBox.IsVisible = _existing.ProxyEnabled;
        ApplyAuthModeVisuals();

        string lang = _existing.ResolveEffectiveLanguage();
        for (int i = 0; i < LanguageCombo.Items.Count; i++)
        {
            if (LanguageCombo.Items[i] is ComboBoxItem ci &&
                string.Equals(ci.Tag?.ToString(), lang, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedIndex = i;
                break;
            }
        }
        ApplyLocaleLabels();
        _initializing = false;
    }

    private void SetCloudUrlSilently(string url)
    {
        _suppressUrlReset = true;
        try { CloudUrlBox.Text = url; }
        finally { _suppressUrlReset = false; }
    }

    private CancellationToken ResetProbeToken()
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource? prev = Interlocked.Exchange(ref _probeCts, next);
        try { prev?.Cancel(); } catch { /* ignore */ }
        try { prev?.Dispose(); } catch { /* ignore */ }
        return next.Token;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void ApplyLocaleLabels()
    {
        if (_vm == null) return;
        Title = _vm.L["conn.title"];
        TitleBarText.Text = _vm.L["conn.title"];
        ToolTip.SetTip(CloseBtn, _vm.L["common.close"]);
        TitleText.Text = _vm.L["conn.title"];
        DescText.Text = _vm.L["conn.desc"];
        UrlLabel.Text = _vm.L["conn.url"];
        SecretLabel.Text = _vm.L["conn.secret"];
        SyncSecretBox.Watermark = _vm.L["gate.secret_watermark"];
        ModeSyncKeyBtn.Content = _vm.L["gate.mode_sync_key"];
        ModePasscodeBtn.Content = _vm.L["gate.mode_passcode"];
        PasscodeLabel.Text = _vm.L["gate.passcode_label"];
        PasscodeBox.Watermark = _vm.L["gate.passcode_watermark"];
        StaticPasscodeLabel.Text = _vm.L["gate.static_passcode_label"];
        StaticPasscodeBox.Watermark = _vm.L["gate.static_passcode_watermark"];
        TotpLabel.Text = _vm.L["gate.totp_label"];
        TotpBox.Watermark = _vm.L["gate.totp_watermark"];
        ProxyLabel.Text = _vm.L["gate.proxy_title"];
        ProxyDescLabel.Text = _vm.L["gate.proxy_desc"];
        ProxyAddressBox.Watermark = _vm.L["gate.proxy_watermark"];
        HintText.Text = _vm.L["conn.hint_settings"];
        TestBtn.Content = _vm.L["conn.test_btn"];
        SaveBtn.Content = _vm.L["conn.save_btn"];
        CancelBtn.Content = _vm.L["conn.cancel_btn"];
    }

    private void OnAuthModeSwitchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string mode)
        {
            _selectedAuthMode = DesktopCloudAuthModes.Normalize(mode);
            _pendingSession.Clear();
            PrimaryPasscodePanel.IsVisible = true;
            StaticPasscodePanel.IsVisible = false;
            TotpPanel.IsVisible = false;
            PasscodeBox.Text = string.Empty;
            StaticPasscodeBox.Text = string.Empty;
            TotpBox.Text = string.Empty;
            ApplyAuthModeVisuals();
            StatusText.Text = string.Empty;
            StatusText.IsVisible = false;
        }
    }

    private void OnCloudUrlTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_initializing || _suppressUrlReset) return;
        string current = CloudUrlBox.Text ?? string.Empty;
        if (!_pendingSession.IsSameOrigin(current))
        {
            _pendingSession.Clear();
        }
        PrimaryPasscodePanel.IsVisible = true;
        StaticPasscodePanel.IsVisible = false;
        TotpPanel.IsVisible = false;
    }

    private void ApplyAuthModeVisuals()
    {
        bool isPasscode = _selectedAuthMode == DesktopCloudAuthModes.Passcode;
        ModeSyncKeyBtn.Classes.Set("active", !isPasscode);
        ModePasscodeBtn.Classes.Set("active", isPasscode);
        SyncKeyPanel.IsVisible = !isPasscode;
        PasscodePanel.IsVisible = isPasscode;
    }

    private void OnLanguageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _vm == null) return;
        if (LanguageCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string lang)
        {
            _vm.SelectedLanguage = lang;
            ApplyLocaleLabels();
        }
    }

    private void OnProxyToggled(object? sender, RoutedEventArgs e)
    {
        ProxyAddressBox.IsVisible = ProxyToggle.IsChecked == true;
    }

    private DesktopConfig? BuildCandidateConfig(out string error)
    {
        DesktopConfig baseCfg = _vm != null ? _vm.ConfigStore.LoadConfig() : _existing;
        string rawUrl = (CloudUrlBox.Text ?? string.Empty).Trim();
        if (!DesktopConfig.TryBuildValidatedCandidate(
                baseCfg,
                rawUrl,
                _selectedAuthMode,
                SyncSecretBox.Text,
                ProxyToggle.IsChecked == true,
                ProxyAddressBox.Text,
                _vm?.SelectedLanguage ?? baseCfg.Language,
                out DesktopConfig next,
                out string normalizedUrl,
                out error))
        {
            return null;
        }
        if (next.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode &&
            _pendingSession.TryGetForUrl(next.CloudUrl, out string pendingCookie))
        {
            // Fresh in-memory session from Step 1 / Test Connection always overrides any stale disk cookie on the same origin.
            next.CloudSessionCookie = pendingCookie;
        }
        if (!string.Equals(CloudUrlBox.Text, normalizedUrl, StringComparison.Ordinal))
        {
            SetCloudUrlSilently(normalizedUrl);
        }
        return next;
    }

    private void ApplyProbeFollowUpState(DesktopConfig candidate, CloudProbeResult probe, bool isTestOnly)
    {
        PrimaryPasscodePanel.IsVisible = probe.RequiresPasscode || (!probe.RequiresStaticPasscode && !probe.RequiresTotp);
        StaticPasscodePanel.IsVisible = probe.RequiresStaticPasscode;
        TotpPanel.IsVisible = probe.RequiresTotp;
        if (probe.SuggestPasscodeFallback)
        {
            _selectedAuthMode = DesktopCloudAuthModes.Passcode;
            ApplyAuthModeVisuals();
        }

        string effectiveUrl = !string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl)
            ? probe.NormalizedCloudUrl
            : candidate.CloudUrl;
        bool isEffectivePasscode = candidate.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode || probe.SuggestPasscodeFallback;
        if (!isEffectivePasscode)
        {
            _pendingSession.Clear();
            return;
        }

        if (probe.Ok)
        {
            if (isTestOnly && !string.IsNullOrWhiteSpace(probe.SessionCookie))
            {
                // Store verified session and clear raw password/TOTP boxes so clicking Save immediately reuses the cookie.
                _pendingSession.Store(effectiveUrl, probe.SessionCookie);
                PasscodeBox.Text = string.Empty;
                StaticPasscodeBox.Text = string.Empty;
                TotpBox.Text = string.Empty;
            }
            else if (!isTestOnly)
            {
                _pendingSession.Clear();
            }
            return;
        }

        if (probe.RequiresPasscode && probe.Unauthorized)
        {
            _pendingSession.Clear();
        }
        else if (!probe.RequiresPasscode &&
                 (probe.RequiresStaticPasscode || probe.RequiresTotp) &&
                 !string.IsNullOrWhiteSpace(probe.SessionCookie))
        {
            _pendingSession.Store(effectiveUrl, probe.SessionCookie);
        }
    }

    private async void OnTestClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || _closed) return;
        DesktopConfig? candidate = BuildCandidateConfig(out string err);
        if (candidate == null)
        {
            SetStatus(err, isError: true);
            return;
        }
        CancellationToken ct = ResetProbeToken();
        TestBtn.IsEnabled = false;
        SaveBtn.IsEnabled = false;
        SetStatus("正在测试连接…", isError: false);
        try
        {
            bool isPasscode = candidate.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode;
            CloudProbeResult probe = await _vm.Cloud.ProbeAndAuthenticateCloudAsync(
                candidate,
                passcode: (isPasscode && PrimaryPasscodePanel.IsVisible) ? PasscodeBox.Text : null,
                totp: (isPasscode && TotpPanel.IsVisible) ? TotpBox.Text : null,
                staticPasscode: (isPasscode && StaticPasscodePanel.IsVisible) ? StaticPasscodeBox.Text : null,
                ct: ct);
            if (_closed) return;
            ApplyProbeFollowUpState(candidate, probe, isTestOnly: true);
            if (probe.Ok && !string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl))
            {
                SetCloudUrlSilently(probe.NormalizedCloudUrl);
                candidate.CloudUrl = probe.NormalizedCloudUrl;
            }
            SetStatus(probe.Message, isError: !probe.Ok);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _closed) { /* dialog closing */ }
        catch (Exception ex)
        {
            if (!_closed) SetStatus(MainViewModel.FormatFriendlyError(ex), isError: true);
        }
        finally
        {
            if (!_closed)
            {
                TestBtn.IsEnabled = true;
                SaveBtn.IsEnabled = true;
            }
        }
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || _closed) return;
        DesktopConfig? candidate = BuildCandidateConfig(out string err);
        if (candidate == null)
        {
            SetStatus(err, isError: true);
            return;
        }
        CancellationToken ct = ResetProbeToken();
        SaveBtn.IsEnabled = false;
        TestBtn.IsEnabled = false;
        SetStatus("正在验证连接并同步数据…", isError: false);
        try
        {
            bool isPasscode = candidate.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode;
            CloudProbeResult probe = await _vm.Cloud.ProbeAndAuthenticateCloudAsync(
                candidate,
                passcode: (isPasscode && PrimaryPasscodePanel.IsVisible) ? PasscodeBox.Text : null,
                totp: (isPasscode && TotpPanel.IsVisible) ? TotpBox.Text : null,
                staticPasscode: (isPasscode && StaticPasscodePanel.IsVisible) ? StaticPasscodeBox.Text : null,
                ct: ct);
            if (_closed) return;
            ApplyProbeFollowUpState(candidate, probe, isTestOnly: false);
            if (!probe.Ok)
            {
                SetStatus(probe.Message, isError: true);
                SaveBtn.IsEnabled = true;
                TestBtn.IsEnabled = true;
                return;
            }
            if (!string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl))
            {
                SetCloudUrlSilently(probe.NormalizedCloudUrl);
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
            PasscodeBox.Text = string.Empty;
            StaticPasscodeBox.Text = string.Empty;
            TotpBox.Text = string.Empty;
            await _vm.ApplySavedConnectionConfigAsync(candidate);
            if (!_closed) Close(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _closed) { /* dialog closing */ }
        catch (Exception ex)
        {
            if (!_closed)
            {
                SetStatus(MainViewModel.FormatFriendlyError(ex), isError: true);
                SaveBtn.IsEnabled = true;
                TestBtn.IsEnabled = true;
            }
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

    private void SetStatus(string msg, bool isError)
    {
        StatusText.Text = msg;
        StatusText.IsVisible = !string.IsNullOrWhiteSpace(msg);
        StatusText.Foreground = isError
            ? new SolidColorBrush(Color.Parse("#EF4444"))
            : new SolidColorBrush(Color.Parse("#22C55E"));
    }
}

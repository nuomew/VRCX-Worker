using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class EditProfileDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly Action? _onSaved;
    private readonly CancellationTokenSource _cts = new();
    private UserProfileEditDraft _initialDraft = new();

    public EditProfileDialog() => InitializeComponent();

    public EditProfileDialog(MainViewModel? main, IDialogNavigationHost? nav, Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _onSaved = onSaved;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) =>
        {
            try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ }
        };
        HydrateFromCurrentUser();
        UpdateBannerModeControls();
        Opened += OnDialogOpened;
    }

    private void HydrateFromCurrentUser()
    {
        var cur = _main?.CurrentUser;
        if (cur == null) return;
        StatusDescBox.Text = cur.StatusDescription ?? string.Empty;
        BioBox.Text = cur.Bio ?? string.Empty;
        SelectByTag(StatusCombo, cur.Status ?? "active");
        _initialDraft = new UserProfileEditDraft
        {
            UserId = cur.UserId ?? string.Empty,
            Status = cur.Status ?? "active",
            StatusDescription = cur.StatusDescription ?? string.Empty,
            Bio = cur.Bio ?? string.Empty
        };
        OnCountersChanged(null, null!);
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        if (_main?.CurrentUser == null || string.IsNullOrWhiteSpace(_main.CurrentUser.UserId)) return;
        SaveStatusText.Text = "正在拉取个人主页完整设置...";
        try
        {
            UserProfileEditDraft draft = await _main.Cloud.FetchSelfProfileDraftAsync(
                _main.CurrentConfig,
                _main.CurrentUser.UserId,
                _cts.Token);
            if (_cts.IsCancellationRequested) return;
            _initialDraft = draft;

            SelectByTag(StatusCombo, draft.Status);
            StatusDescBox.Text = draft.StatusDescription;
            UserIconBox.Text = draft.UserIconUrl;
            SelectByTag(BannerModeCombo, draft.BannerMode);
            BannerValueBox.Text = string.Equals(draft.BannerMode, "color", StringComparison.OrdinalIgnoreCase)
                ? draft.BannerColor
                : draft.BannerCustomUrl;
            UpdateBannerModeControls();
            PronounsBox.Text = draft.Pronouns;
            BioBox.Text = draft.Bio;
            BioLink1Box.Text = draft.BioLinks.Count > 0 ? draft.BioLinks[0] : string.Empty;
            BioLink2Box.Text = draft.BioLinks.Count > 1 ? draft.BioLinks[1] : string.Empty;
            BioLink3Box.Text = draft.BioLinks.Count > 2 ? draft.BioLinks[2] : string.Empty;
            LanguagesBox.Text = string.Join(", ", draft.LanguageTags);

            if (draft.Themes.Count > 0)
            {
                ThemeCombo.Items.Clear();
                ThemeCombo.Items.Add(new ComboBoxItem { Tag = "default", Content = "默认主题" });
                foreach (var (id, name) in draft.Themes)
                {
                    ThemeCombo.Items.Add(new ComboBoxItem { Tag = id, Content = name });
                }
            }
            EnsureAndSelectByTag(ThemeCombo, draft.ActiveThemeId, $"已选主题 ({draft.ActiveThemeId})");
            string initBgType = string.Equals(draft.BackgroundType, "none", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(draft.BackgroundType)
                ? "default"
                : draft.BackgroundType;
            SelectByTag(BgTypeCombo, initBgType);
            UpdateBannerModeControls();
            EnsureAndSelectByTag(BgTextureCombo, draft.BackgroundTextureId, draft.BackgroundTextureId);
            EnsureAndSelectByTag(NameplateFxCombo, draft.NameplateEffectId, draft.NameplateEffectId);
            EnsureAndSelectByTag(ProfileFxCombo, draft.ProfileEffectId, draft.ProfileEffectId);
            EnsureAndSelectByTag(AvatarFrameCombo, draft.AvatarBorderId, draft.AvatarBorderId);

            OnCountersChanged(null, null!);
            SaveStatusText.Text = string.Empty;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SaveStatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private static void SelectByTag(ComboBox combo, string? tag)
    {
        if (string.IsNullOrEmpty(tag)) { combo.SelectedIndex = 0; return; }
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private void OnBannerModeChanged(object? sender, SelectionChangedEventArgs e) => UpdateBannerModeControls();

    private void UpdateBannerModeControls()
    {
        if (BannerModeCombo == null || BannerValueBox == null || PickBannerBtn == null) return;
        string mode = GetSelectedTag(BannerModeCombo);
        bool isAvatarBanner = string.Equals(mode, "avatarBanner", StringComparison.OrdinalIgnoreCase);
        bool isColor = string.Equals(mode, "color", StringComparison.OrdinalIgnoreCase);
        BannerValueBox.IsEnabled = !isAvatarBanner;
        PickBannerBtn.IsEnabled = !isAvatarBanner && !isColor;
    }

    private static void EnsureAndSelectByTag(ComboBox combo, string? tag, string fallbackLabel)
    {
        string clean = (tag ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) { combo.SelectedIndex = 0; return; }
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), clean, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.Items.Add(new ComboBoxItem { Tag = clean, Content = string.IsNullOrWhiteSpace(fallbackLabel) ? clean : fallbackLabel });
        combo.SelectedIndex = combo.Items.Count - 1;
    }

    private static string GetSelectedTag(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString()?.Trim() ?? string.Empty;

    private void OnCountersChanged(object? sender, TextChangedEventArgs e)
    {
        PronounsLabel.Text = $"4. 人称代词 ({(PronounsBox.Text ?? string.Empty).Length} / 32)";
        BioLabel.Text = $"5. 个人简介 ({(BioBox.Text ?? string.Empty).Length} / 512)";
    }

    private void OnPresetStatusClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string desc) StatusDescBox.Text = desc;
    }

    private async void OnPickIconClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var (ok, _, url) = await _nav.OpenGallerySelectAsync(null);
            if (ok) UserIconBox.Text = url;
        }
        catch (Exception ex) { SaveStatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnClearIconClick(object? sender, RoutedEventArgs e) => UserIconBox.Text = string.Empty;

    private async void OnPickBannerClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var (ok, _, url) = await _nav.OpenGallerySelectAsync(null);
            if (ok)
            {
                SelectByTag(BannerModeCombo, "customImage");
                BannerValueBox.Text = url;
                SaveStatusText.Text = $"已选定横幅图像：{url}";
            }
        }
        catch (Exception ex) { SaveStatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnCreateThemeClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _nav == null) return;
        try
        {
            var p = await _nav.ShowPromptAsync("创建个人主页主题", "请输入新建主页主题名称：", "", "新主题名称");
            if (!p.Confirmed) return;
            var (ok, msg, tid) = await _main.Cloud.CreateProfileThemeAsync(_main.CurrentConfig, p.Value, _cts.Token);
            if (!ok) { SaveStatusText.Text = msg; return; }
            string finalId = string.IsNullOrWhiteSpace(tid) ? p.Value : tid;
            ThemeCombo.Items.Add(new ComboBoxItem { Tag = finalId, Content = p.Value });
            ThemeCombo.SelectedIndex = ThemeCombo.Items.Count - 1;
            _nav.ShowToast("已创建新主页主题");
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SaveStatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnClearNameplateFx(object? sender, RoutedEventArgs e) => NameplateFxCombo.SelectedIndex = 0;
    private void OnClearProfileFx(object? sender, RoutedEventArgs e) => ProfileFxCombo.SelectedIndex = 0;
    private void OnClearAvatarFrame(object? sender, RoutedEventArgs e) => AvatarFrameCombo.SelectedIndex = 0;
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main?.CurrentUser == null) { Close(); return; }
        SaveBtn.IsEnabled = false;
        SaveStatusText.Text = "正在保存个人主页设置...";
        try
        {
            string uid = _main.CurrentUser.UserId;
            string statusVal = GetSelectedTag(StatusCombo);
            if (string.IsNullOrEmpty(statusVal)) statusVal = "active";
            string statusDesc = (StatusDescBox.Text ?? string.Empty).Trim();
            string pronouns = (PronounsBox.Text ?? string.Empty).Trim();

            var userPatch = new Dictionary<string, object>();
            if (!string.Equals(statusVal, _initialDraft.Status, StringComparison.OrdinalIgnoreCase))
                userPatch["status"] = statusVal;
            if (!string.Equals(statusDesc, _initialDraft.StatusDescription, StringComparison.Ordinal))
                userPatch["statusDescription"] = statusDesc;
            if (!string.Equals(pronouns, _initialDraft.Pronouns, StringComparison.Ordinal))
                userPatch["pronouns"] = pronouns;

            string bio = (BioBox.Text ?? string.Empty).Trim();
            var links = new[] { BioLink1Box.Text, BioLink2Box.Text, BioLink3Box.Text }
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim())
                .ToList();
            string userIcon = (UserIconBox.Text ?? string.Empty).Trim();
            string bannerMode = GetSelectedTag(BannerModeCombo);
            if (string.IsNullOrEmpty(bannerMode)) bannerMode = "customImage";
            string bannerVal = (BannerValueBox.Text ?? string.Empty).Trim();
            string themeId = GetSelectedTag(ThemeCombo);
            string bgType = GetSelectedTag(BgTypeCombo);
            string bgTex = GetSelectedTag(BgTextureCombo);
            string nameplateFx = GetSelectedTag(NameplateFxCombo);
            string profileFx = GetSelectedTag(ProfileFxCombo);
            string iconFrame = GetSelectedTag(AvatarFrameCombo);

            var editedDraft = new UserProfileEditDraft
            {
                UserId = uid,
                Status = statusVal,
                StatusDescription = statusDesc,
                Pronouns = pronouns,
                Bio = bio,
                BioLinks = links,
                UserIconUrl = userIcon,
                BannerMode = string.IsNullOrEmpty(bannerMode) ? "customImage" : bannerMode,
                BannerCustomUrl = string.Equals(bannerMode, "customImage", StringComparison.OrdinalIgnoreCase) ? bannerVal : string.Empty,
                BannerColor = string.Equals(bannerMode, "color", StringComparison.OrdinalIgnoreCase) ? bannerVal : string.Empty,
                ActiveThemeId = themeId,
                BackgroundType = bgType,
                BackgroundTextureId = bgTex,
                NameplateEffectId = nameplateFx,
                ProfileEffectId = profileFx,
                AvatarBorderId = iconFrame
            };
            var profilePatch = BuildProfilePatch(_initialDraft, editedDraft);

            var nextLangs = (LanguagesBox.Text ?? string.Empty)
                .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.StartsWith("language_", StringComparison.OrdinalIgnoreCase) ? s["language_".Length..].ToLowerInvariant() : s.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();
            var toAddLangs = nextLangs.Except(_initialDraft.LanguageTags, StringComparer.OrdinalIgnoreCase).ToList();
            var toRemoveLangs = _initialDraft.LanguageTags.Except(nextLangs, StringComparer.OrdinalIgnoreCase).ToList();

            if (profilePatch.Count > 0)
            {
                var (pOk, pMsg) = await _main.Cloud.SaveUserProfileAsync(_main.CurrentConfig, uid, profilePatch, _cts.Token);
                if (!pOk) { SaveStatusText.Text = pMsg; return; }
            }
            if (userPatch.Count > 0)
            {
                var (uOk, uMsg) = await _main.Cloud.UpdateCurrentUserAsync(_main.CurrentConfig, uid, userPatch, _cts.Token);
                if (!uOk) { SaveStatusText.Text = uMsg; return; }
            }
            if (toAddLangs.Count > 0 || toRemoveLangs.Count > 0)
            {
                var (lOk, lMsg) = await _main.Cloud.UpdateUserLanguageTagsAsync(_main.CurrentConfig, uid, toAddLangs, toRemoveLangs, _cts.Token);
                if (!lOk) { SaveStatusText.Text = lMsg; return; }
            }

            _onSaved?.Invoke();
            _nav?.ShowToast("个人主页设置已保存");
            Close();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            SaveStatusText.Text = MainViewModel.FormatFriendlyError(ex);
        }
        finally
        {
            SaveBtn.IsEnabled = true;
        }
    }

    public static Dictionary<string, object> BuildProfilePatch(UserProfileEditDraft initial, UserProfileEditDraft edited) =>
        Batch1ImageProcessor.BuildProfilePatch(initial, edited);
}

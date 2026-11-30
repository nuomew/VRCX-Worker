using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;
using VRCX.Desktop.Views.Converters;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class TranslationApiDialog : Window
{
    private const string CustomModelTag = "__custom__";
    public const string GoogleTutorialUrl = "https://translatepress.com/docs/automatic-translation/generate-google-api-key/";

    private readonly MainViewModel? _vm;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;
    private bool _syncingUi;
    private bool _busy;

    public TranslationApiDialog() => InitializeComponent();

    public TranslationApiDialog(MainViewModel main)
    {
        InitializeComponent();
        _vm = main;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) =>
        {
            _disposed = true;
            try { _cts.Cancel(); } catch { /* ignore */ }
            try { _cts.Dispose(); } catch { /* ignore */ }
        };

        PopulateStaticDropdowns();
        LoadFromConfig(main.CloudTranslationApi ?? new CloudTranslationApiConfigDto());
    }

    private void PopulateStaticDropdowns()
    {
        _syncingUi = true;
        try
        {
            BioLangComboBox.Items.Clear();
            foreach (var lang in Batch1ImageProcessor.BioLanguageOptions)
            {
                BioLangComboBox.Items.Add(new ComboBoxItem { Tag = lang.Code, Content = lang.Label });
            }

            CfPresetComboBox.Items.Clear();
            foreach (var preset in Batch1ImageProcessor.CloudflareAiTranslationPresets)
            {
                CfPresetComboBox.Items.Add(new ComboBoxItem { Tag = preset.Id, Content = preset.LabelZh });
            }
            CfPresetComboBox.Items.Add(new ComboBoxItem { Tag = CustomModelTag, Content = "自定义模型 ID…" });
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void LoadFromConfig(CloudTranslationApiConfigDto cfg)
    {
        _syncingUi = true;
        try
        {
            SelectComboItemByTag(BioLangComboBox, string.IsNullOrWhiteSpace(cfg.BioLanguage) ? "zh-CN" : cfg.BioLanguage, fallbackIndex: 0);

            string provider = (cfg.TranslationApiType ?? "cloudflare").Trim().ToLowerInvariant();
            if (provider is not ("cloudflare" or "google" or "openai")) provider = "cloudflare";
            SelectComboItemByTag(ProviderComboBox, provider, fallbackIndex: 0);

            string cfModel = string.IsNullOrWhiteSpace(cfg.TranslationCloudflareModel)
                ? Batch1ImageProcessor.DefaultCloudflareAiModel
                : cfg.TranslationCloudflareModel.Trim();
            CfModelIdBox.Text = cfModel;
            CfPromptBox.Text = cfg.TranslationCloudflarePrompt ?? string.Empty;

            GoogleApiKeyBox.Text = cfg.TranslationGoogleApiKey ?? string.Empty;

            OpenAiEndpointBox.Text = string.IsNullOrWhiteSpace(cfg.TranslationApiEndpoint)
                ? "https://api.openai.com/v1/chat/completions"
                : cfg.TranslationApiEndpoint.Trim();
            OpenAiApiKeyBox.Text = cfg.TranslationApiKey ?? string.Empty;
            OpenAiModelBox.Text = string.IsNullOrWhiteSpace(cfg.TranslationApiModel) ? "gpt-4o-mini" : cfg.TranslationApiModel.Trim();
            OpenAiPromptBox.Text = cfg.TranslationApiPrompt ?? string.Empty;

            SyncCfPresetAndHintFromModelId(cfModel);
            UpdateProviderPanels(provider);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private static void SelectComboItemByTag(ComboBox combo, string tag, int fallbackIndex)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > fallbackIndex && fallbackIndex >= 0)
        {
            combo.SelectedIndex = fallbackIndex;
        }
    }

    private static string GetSelectedTag(ComboBox combo, string fallback)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string s && !string.IsNullOrWhiteSpace(s))
        {
            return s;
        }
        return fallback;
    }

    private string CurrentProvider => GetSelectedTag(ProviderComboBox, "cloudflare");

    private void UpdateProviderPanels(string provider)
    {
        bool isCf = string.Equals(provider, "cloudflare", StringComparison.OrdinalIgnoreCase);
        bool isGoogle = string.Equals(provider, "google", StringComparison.OrdinalIgnoreCase);
        bool isOpenAi = string.Equals(provider, "openai", StringComparison.OrdinalIgnoreCase);

        CloudflarePanel.IsVisible = isCf;
        GooglePanel.IsVisible = isGoogle;
        OpenAiPanel.IsVisible = isOpenAi;

        TutorialBtn.IsVisible = isGoogle;
        TestBtn.IsVisible = isCf || isOpenAi;
        ClearFeedback();
    }

    private static SolidColorBrush AdaptiveBrush(string hex)
    {
        Color c = Color.Parse(hex);
        if (Application.Current?.ActualThemeVariant == ThemeVariant.Light)
        {
            c = AdaptiveHexToBrushConverter.EnsureContrastOnLight(c);
        }
        return new SolidColorBrush(c);
    }

    private void SyncCfPresetAndHintFromModelId(string? modelId, bool forceCustomHint = false)
    {
        string trimmed = (modelId ?? string.Empty).Trim();
        var preset = forceCustomHint
            ? null
            : Batch1ImageProcessor.CloudflareAiTranslationPresets
                .FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));

        bool prevSync = _syncingUi;
        _syncingUi = true;
        try
        {
            SelectComboItemByTag(CfPresetComboBox, preset != null ? preset.Id : CustomModelTag, fallbackIndex: CfPresetComboBox.Items.Count - 1);
        }
        finally
        {
            _syncingUi = prevSync;
        }

        if (preset == null)
        {
            CfQuotaHintBorder.Background = new SolidColorBrush(Color.Parse("#1671717A"));
            CfQuotaHintBorder.BorderBrush = new SolidColorBrush(Color.Parse("#5571717A"));
            CfQuotaHintText.Foreground = AdaptiveBrush("#71717A");
            CfQuotaHintText.Text = "自定义 Cloudflare Workers AI 模型 ID：请确认该模型已支持当前 Workers AI 账户配额与聊天补全接口。";
        }
        else if (!preset.IsPaid)
        {
            CfQuotaHintBorder.Background = new SolidColorBrush(Color.Parse("#1A10B981"));
            CfQuotaHintBorder.BorderBrush = new SolidColorBrush(Color.Parse("#6610B981"));
            CfQuotaHintText.Foreground = AdaptiveBrush("#10B981");
            CfQuotaHintText.Text = preset.QuotaDetailZh;
        }
        else
        {
            CfQuotaHintBorder.Background = new SolidColorBrush(Color.Parse("#1CF59E0B"));
            CfQuotaHintBorder.BorderBrush = new SolidColorBrush(Color.Parse("#77F59E0B"));
            CfQuotaHintText.Foreground = AdaptiveBrush("#D97706");
            CfQuotaHintText.Text = preset.QuotaDetailZh;
        }
    }

    private CloudTranslationApiConfigDto BuildDraftConfig()
    {
        string provider = CurrentProvider;
        string bioLang = GetSelectedTag(BioLangComboBox, "zh-CN");
        string cfModel = string.IsNullOrWhiteSpace(CfModelIdBox.Text)
            ? Batch1ImageProcessor.DefaultCloudflareAiModel
            : CfModelIdBox.Text.Trim();

        bool enabled = _vm?.CloudTranslationApi?.TranslationApiEnabled ?? true;
        if (string.Equals(provider, "cloudflare", StringComparison.OrdinalIgnoreCase))
        {
            enabled = true;
        }
        else if (string.Equals(provider, "google", StringComparison.OrdinalIgnoreCase))
        {
            enabled = !string.IsNullOrWhiteSpace(GoogleApiKeyBox.Text);
        }
        else if (string.Equals(provider, "openai", StringComparison.OrdinalIgnoreCase))
        {
            enabled = !string.IsNullOrWhiteSpace(OpenAiEndpointBox.Text) && !string.IsNullOrWhiteSpace(OpenAiModelBox.Text);
        }

        return new CloudTranslationApiConfigDto
        {
            BioLanguage = bioLang,
            TranslationApiEnabled = enabled,
            TranslationApiType = provider,
            TranslationApiKey = (OpenAiApiKeyBox.Text ?? string.Empty).Trim(),
            TranslationGoogleApiKey = (GoogleApiKeyBox.Text ?? string.Empty).Trim(),
            TranslationApiEndpoint = (OpenAiEndpointBox.Text ?? string.Empty).Trim(),
            TranslationApiModel = (OpenAiModelBox.Text ?? string.Empty).Trim(),
            TranslationApiPrompt = (OpenAiPromptBox.Text ?? string.Empty).Trim(),
            TranslationCloudflareModel = cfModel,
            TranslationCloudflarePrompt = (CfPromptBox.Text ?? string.Empty).Trim()
        };
    }

    private void ShowFeedback(string message, bool isError)
    {
        FeedbackText.Text = message;
        if (isError)
        {
            FeedbackBanner.Background = new SolidColorBrush(Color.Parse("#24EF4444"));
            FeedbackBanner.BorderBrush = new SolidColorBrush(Color.Parse("#88EF4444"));
            FeedbackText.Foreground = AdaptiveBrush("#EF4444");
        }
        else
        {
            FeedbackBanner.Background = new SolidColorBrush(Color.Parse("#1A10B981"));
            FeedbackBanner.BorderBrush = new SolidColorBrush(Color.Parse("#6610B981"));
            FeedbackText.Foreground = AdaptiveBrush("#10B981");
        }
        FeedbackBanner.IsVisible = true;
    }

    private void ClearFeedback()
    {
        FeedbackBanner.IsVisible = false;
        FeedbackText.Text = string.Empty;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SaveBtn.IsEnabled = !busy;
        TestBtn.IsEnabled = !busy;
        FetchModelsBtn.IsEnabled = !busy;
    }

    private void OnProviderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        UpdateProviderPanels(CurrentProvider);
    }

    private void OnCfPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        string tag = GetSelectedTag(CfPresetComboBox, CustomModelTag);
        if (!string.Equals(tag, CustomModelTag, StringComparison.Ordinal))
        {
            _syncingUi = true;
            try
            {
                CfModelIdBox.Text = tag;
            }
            finally
            {
                _syncingUi = false;
            }
            SyncCfPresetAndHintFromModelId(tag, forceCustomHint: false);
        }
        else
        {
            SyncCfPresetAndHintFromModelId(CfModelIdBox.Text, forceCustomHint: true);
        }
    }

    private void OnCfModelIdTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingUi) return;
        SyncCfPresetAndHintFromModelId(CfModelIdBox.Text);
    }

    private void OnToggleGoogleKeyRevealClick(object? sender, RoutedEventArgs e)
    {
        GoogleApiKeyBox.RevealPassword = !GoogleApiKeyBox.RevealPassword;
        if (sender is Button btn) btn.Content = GoogleApiKeyBox.RevealPassword ? "隐藏" : "显示";
    }

    private void OnToggleOpenAiKeyRevealClick(object? sender, RoutedEventArgs e)
    {
        OpenAiApiKeyBox.RevealPassword = !OpenAiApiKeyBox.RevealPassword;
        if (sender is Button btn) btn.Content = OpenAiApiKeyBox.RevealPassword ? "隐藏" : "显示";
    }

    private async void OnFetchOpenAiModelsClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _vm == null) return;
        string endpoint = (OpenAiEndpointBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            ShowFeedback("请先填写 OpenAI API 端点", isError: true);
            return;
        }
        SetBusy(true);
        FetchModelsBtn.Content = "获取中…";
        ClearFeedback();
        try
        {
            var (ok, models, err, unauthorized) = await _vm.FetchOpenAiTranslationModelsForDialogAsync(
                endpoint,
                (OpenAiApiKeyBox.Text ?? string.Empty).Trim(),
                _cts.Token);
            if (_disposed) return;
            if (unauthorized)
            {
                Close();
                return;
            }
            if (!ok)
            {
                ShowFeedback(string.IsNullOrWhiteSpace(err) ? "获取模型列表失败" : err, isError: true);
                return;
            }
            _syncingUi = true;
            try
            {
                FetchedOpenAiModelsBox.Items.Clear();
                foreach (string m in models)
                {
                    FetchedOpenAiModelsBox.Items.Add(new ComboBoxItem { Tag = m, Content = m });
                }
                FetchedOpenAiModelsBox.IsVisible = models.Count > 0;
                if (models.Count > 0)
                {
                    string cur = (OpenAiModelBox.Text ?? string.Empty).Trim();
                    SelectComboItemByTag(FetchedOpenAiModelsBox, cur, fallbackIndex: 0);
                }
            }
            finally
            {
                _syncingUi = false;
            }
            if (models.Count == 0)
            {
                ShowFeedback("未找到任何可用的大语言模型，请确认 API 端点与密钥权限或手动填写模型名。", isError: true);
            }
            else
            {
                ShowFeedback($"已获取 {models.Count} 个可用模型，可在下方下拉快速选择。", isError: false);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            if (!_disposed) ShowFeedback($"获取模型列表失败：{MainViewModel.FormatFriendlyError(ex)}", isError: true);
        }
        finally
        {
            if (!_disposed)
            {
                FetchModelsBtn.Content = "获取大语言模型列表";
                SetBusy(false);
            }
        }
    }

    private void OnFetchedOpenAiModelSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        string selected = GetSelectedTag(FetchedOpenAiModelsBox, string.Empty);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            OpenAiModelBox.Text = selected;
        }
    }

    private async void OnTestClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _vm == null) return;
        CloudTranslationApiConfigDto draft = BuildDraftConfig();
        if (string.Equals(draft.TranslationApiType, "openai", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(draft.TranslationApiEndpoint) || string.IsNullOrWhiteSpace(draft.TranslationApiModel)))
        {
            ShowFeedback("请先填写 OpenAI 端点和模型名称", isError: true);
            return;
        }

        SetBusy(true);
        TestBtn.Content = "测试中…";
        ClearFeedback();
        try
        {
            CloudTranslationResult res = await _vm.TestCloudTranslationApiAsync(draft, _cts.Token);
            if (_disposed) return;
            if (res.Unauthorized)
            {
                Close();
                return;
            }
            if (res.Ok && !string.IsNullOrWhiteSpace(res.TranslatedText))
            {
                ShowFeedback($"测试成功：{res.TranslatedText}", isError: false);
            }
            else
            {
                ShowFeedback(string.IsNullOrWhiteSpace(res.ErrorMessage) ? "测试失败：未返回译文" : res.ErrorMessage, isError: true);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            if (!_disposed) ShowFeedback($"测试失败：{MainViewModel.FormatFriendlyError(ex)}", isError: true);
        }
        finally
        {
            if (!_disposed)
            {
                TestBtn.Content = "测试";
                SetBusy(false);
            }
        }
    }

    private void OnOpenTutorialClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(GoogleTutorialUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowFeedback($"无法打开浏览器链接：{MainViewModel.FormatFriendlyError(ex)}", isError: true);
        }
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _vm == null) return;
        bool enteredBusy = false;
        try
        {
            CloudTranslationApiConfigDto draft = BuildDraftConfig();
            if (string.Equals(draft.TranslationApiType, "openai", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(draft.TranslationApiEndpoint) || string.IsNullOrWhiteSpace(draft.TranslationApiModel))
                {
                    ShowFeedback("请填写 OpenAI API 端点和模型名称", isError: true);
                    return;
                }
                if (!Batch1ImageProcessor.IsValidPublicHttpsUrl(draft.TranslationApiEndpoint))
                {
                    ShowFeedback("API 端点必须是公网 https:// 地址（禁止 http://、本地或私网地址）。", isError: true);
                    return;
                }
            }

            enteredBusy = true;
            SetBusy(true);
            SaveBtn.Content = "保存中…";
            ClearFeedback();

            var (ok, msg, unauthorized) = await _vm.SaveCloudTranslationApiConfigAsync(draft, _cts.Token);
            if (_disposed) return;
            if (ok || unauthorized)
            {
                Close();
            }
            else
            {
                ShowFeedback(string.IsNullOrWhiteSpace(msg) ? "保存失败" : msg, isError: true);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            if (!_disposed) ShowFeedback($"保存失败：{MainViewModel.FormatFriendlyError(ex)}", isError: true);
        }
        finally
        {
            if (enteredBusy && !_disposed)
            {
                SaveBtn.Content = "保存";
                SetBusy(false);
            }
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}

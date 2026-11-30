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

public sealed partial class ModerationReportDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _contentType = "user";
    private readonly string _contentId = string.Empty;
    private readonly CancellationTokenSource _cts = new();

    private Dictionary<string, (string Hint, List<(string Key, string Label)> Reasons)> _activeMap = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, (string Label, string Hint)> CategoryZhHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["behavior"] = ("不当言行或恶意骚扰", "仅当存在语言辱骂、人身攻击、跟踪骚扰或恶意破坏秩序时选择此分类。"),
        ["harassment"] = ("骚扰或仇恨言论", "仅当存在语言辱骂、人身攻击或仇恨歧视时选择此分类。"),
        ["nsfw"] = ("未标记的成人或不适宜内容", "仅当内容包含未打标的血腥、暴力或成人向表现时选择此分类。"),
        ["avatar"] = ("恶意闪退 / 违规模型", "用于举报会导致客户端闪退、卡顿或包含未标记极端元素的模型。"),
        ["spam"] = ("恶意刷屏、诈骗或侵权", "用于举报商业广告刷屏、诈骗诱导或违规盗取/恶意内容。")
    };

    private static readonly Dictionary<string, string> ReasonZhLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["verbal_harassment"] = "语言辱骂或骚扰",
        ["hate_speech"] = "仇恨言论或人身攻击",
        ["unmarked_nsfw"] = "未标记的成人/暴力内容",
        ["offensive_media"] = "恶意不适图像或音频",
        ["crasher"] = "恶性闪退/干扰型内容",
        ["scam"] = "欺诈或恶意刷屏广告",
        ["impersonation"] = "恶意冒充他人身份",
        ["underage"] = "涉及未成年人安全风险"
    };

    public ModerationReportDialog() => InitializeComponent();

    public ModerationReportDialog(MainViewModel? main, IDialogNavigationHost? nav, string contentType, string contentId, string displayName)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _contentType = contentType;
        _contentId = contentId;
        TitleBar.SubtitleText = displayName;
        ApplyDefaultMap();
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        Opened += OnDialogOpened;
    }

    private void ApplyDefaultMap()
    {
        _activeMap = new Dictionary<string, (string, List<(string, string)>)>(StringComparer.OrdinalIgnoreCase)
        {
            ["harassment"] = (CategoryZhHints["harassment"].Hint, new() { ("verbal_harassment", "语言辱骂或骚扰"), ("hate_speech", "仇恨言论或人身攻击") }),
            ["nsfw"] = (CategoryZhHints["nsfw"].Hint, new() { ("unmarked_nsfw", "未标记的成人/暴力内容"), ("offensive_media", "恶意不适图像或音频") }),
            ["spam"] = (CategoryZhHints["spam"].Hint, new() { ("crasher", "恶性闪退/干扰型内容"), ("scam", "欺诈或恶意刷屏广告") })
        };
        RebuildCategoryCombo(new[]
        {
            ("harassment", "骚扰或仇恨言论"),
            ("nsfw", "未标记的成人或不适宜内容"),
            ("spam", "恶意刷屏、诈骗或盗取模型")
        });
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        if (_main == null) return;
        try
        {
            ModerationReportConfigData? remote = await _main.Cloud.FetchModerationReportConfigAsync(_main.CurrentConfig, _cts.Token);
            if (_cts.IsCancellationRequested || remote == null) return;
            if (!remote.ReportOptions.TryGetValue(_contentType, out var typeCats) || typeCats.Count == 0) return;

            var orderedCats = typeCats.Keys
                .OrderBy(k => remote.Categories.TryGetValue(k, out var cMeta) ? cMeta.Order : 999)
                .ToList();

            var newMap = new Dictionary<string, (string, List<(string, string)>)>(StringComparer.OrdinalIgnoreCase);
            var catChoices = new List<(string Key, string Label)>();
            foreach (string catKey in orderedCats)
            {
                string catText = CategoryZhHints.TryGetValue(catKey, out var zhCat)
                    ? zhCat.Label
                    : (remote.Categories.TryGetValue(catKey, out var cMeta) ? cMeta.Text : catKey);
                string hint = CategoryZhHints.TryGetValue(catKey, out var zhHint) ? zhHint.Hint : $"分类：{catText}";
                var reasons = new List<(string, string)>();
                foreach (string rKey in typeCats[catKey])
                {
                    string rLabel = ReasonZhLabels.TryGetValue(rKey, out var zhR)
                        ? zhR
                        : (remote.Reasons.TryGetValue(rKey, out var rMeta) ? rMeta : rKey);
                    reasons.Add((rKey, rLabel));
                }
                if (reasons.Count == 0) continue;
                newMap[catKey] = (hint, reasons);
                catChoices.Add((catKey, catText));
            }
            if (catChoices.Count > 0)
            {
                _activeMap = newMap;
                RebuildCategoryCombo(catChoices);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch { /* fallback already hydrated */ }
    }

    private void RebuildCategoryCombo(IEnumerable<(string Key, string Label)> cats)
    {
        CategoryCombo.Items.Clear();
        foreach (var (k, l) in cats)
        {
            CategoryCombo.Items.Add(new ComboBoxItem { Tag = k, Content = l });
        }
        if (CategoryCombo.Items.Count > 0)
        {
            CategoryCombo.SelectedIndex = 0;
            SyncReasons();
        }
    }

    private void OnCategoryChanged(object? sender, SelectionChangedEventArgs e) => SyncReasons();

    private void SyncReasons()
    {
        if (CategoryCombo?.SelectedItem is not ComboBoxItem item || item.Tag is not string key) return;
        if (!_activeMap.TryGetValue(key, out var cfg)) return;
        CategoryHintText.Text = cfg.Hint;
        ReasonCombo.Items.Clear();
        foreach (var (rk, rl) in cfg.Reasons)
        {
            ReasonCombo.Items.Add(new ComboBoxItem { Tag = rk, Content = rl });
        }
        if (ReasonCombo.Items.Count > 0) ReasonCombo.SelectedIndex = 0;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSubmitClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        string cat = (CategoryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "harassment";
        string reason = (ReasonCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "verbal_harassment";
        SubmitBtn.IsEnabled = false;
        ErrorText.Text = string.Empty;
        try
        {
            var (ok, msg) = await _main.Cloud.SubmitModerationReportAsync(_main.CurrentConfig, _contentType, _contentId, cat, reason, DescriptionBox.Text, _cts.Token);
            _nav?.ShowToast(msg, !ok);
            if (ok) Close();
            else ErrorText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { ErrorText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SubmitBtn.IsEnabled = true; }
    }
}

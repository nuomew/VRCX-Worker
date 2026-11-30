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

public sealed partial class SetAvatarStylesDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly AvatarDetailPayload? _avatar;
    private readonly Action? _onSaved;
    private readonly CancellationTokenSource _cts = new();
    private List<AvatarStyleOption> _styleOptions = new();

    public SetAvatarStylesDialog() => InitializeComponent();

    public SetAvatarStylesDialog(MainViewModel? main, IDialogNavigationHost? nav, AvatarDetailPayload avatar, Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _avatar = avatar;
        _onSaved = onSaved;
        TitleBar.SubtitleText = avatar.Name;
        AuthorTagsBox.Text = string.Join(", ", avatar.AuthorTags);
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        Opened += OnDialogOpened;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        _styleOptions = new List<AvatarStyleOption> { new(string.Empty, "无") };
        try
        {
            if (_main != null)
            {
                List<AvatarStyleOption> fetched = await _main.Cloud.FetchAvatarStylesAsync(_main.CurrentConfig, _cts.Token);
                foreach (AvatarStyleOption s in fetched)
                {
                    if (!_styleOptions.Any(x => string.Equals(x.StyleName, s.StyleName, StringComparison.OrdinalIgnoreCase)))
                    {
                        _styleOptions.Add(s);
                    }
                }
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { ErrorText.Text = MainViewModel.FormatFriendlyError(ex); }

        if (_styleOptions.Count == 1)
        {
            _styleOptions.Add(new("anime", "日系二次元"));
            _styleOptions.Add(new("realistic", "卡通写实"));
            _styleOptions.Add(new("scifi", "科幻机甲"));
            _styleOptions.Add(new("furry", "兽人福瑞"));
            _styleOptions.Add(new("fantasy", "奇幻魔法"));
        }

        PopulateStyleCombo(PrimaryCombo, _avatar?.PrimaryStyleId, _avatar?.PrimaryStyle);
        PopulateStyleCombo(SecondaryCombo, _avatar?.SecondaryStyleId, _avatar?.SecondaryStyle);
    }

    private void PopulateStyleCombo(ComboBox combo, string? currentId, string? currentName)
    {
        combo.Items.Clear();
        int matchIdx = 0;
        for (int i = 0; i < _styleOptions.Count; i++)
        {
            AvatarStyleOption opt = _styleOptions[i];
            combo.Items.Add(new ComboBoxItem { Tag = opt.Id, Content = opt.StyleName });
            if (matchIdx == 0 &&
                ((!string.IsNullOrWhiteSpace(currentId) && string.Equals(opt.Id, currentId, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrWhiteSpace(currentName) && string.Equals(opt.StyleName, currentName, StringComparison.OrdinalIgnoreCase))))
            {
                matchIdx = i;
            }
        }
        combo.SelectedIndex = matchIdx;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _avatar == null) { Close(); return; }
        SaveBtn.IsEnabled = false;
        try
        {
            string priId = (PrimaryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
            string secId = (SecondaryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
            var newTags = _avatar.Tags.Where(t => !t.StartsWith("author_tag_", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (string raw in (AuthorTagsBox.Text ?? string.Empty).Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                newTags.Add($"author_tag_{raw}");
            }
            var body = new
            {
                id = _avatar.AvatarId,
                primaryStyle = string.IsNullOrWhiteSpace(priId) ? null : priId,
                secondaryStyle = string.IsNullOrWhiteSpace(secId) ? null : secId,
                tags = newTags.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            };
            var (ok, msg) = await _main.Cloud.SaveAvatarDetailsAsync(_main.CurrentConfig, _avatar.AvatarId, body, _cts.Token);
            if (ok) { _nav?.ShowToast("模型风格与作者标签已保存"); _onSaved?.Invoke(); Close(); }
            else ErrorText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { ErrorText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = true; }
    }
}

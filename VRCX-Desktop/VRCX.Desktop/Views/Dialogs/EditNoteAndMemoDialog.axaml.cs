using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class EditNoteAndMemoDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly string _entityKind = "user";
    private readonly string _targetId = string.Empty;
    private readonly string _displayName = string.Empty;
    private readonly Action<string, string>? _onSaved;

    public EditNoteAndMemoDialog() => InitializeComponent();

    public EditNoteAndMemoDialog(
        MainViewModel? main,
        string entityKind,
        string targetId,
        string displayName,
        string initialNote,
        string initialMemo,
        Action<string, string>? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _entityKind = entityKind;
        _targetId = targetId;
        _displayName = displayName;
        _onSaved = onSaved;
        bool isUser = string.Equals(entityKind, "user", StringComparison.OrdinalIgnoreCase);
        TitleBar.SubtitleText = displayName;
        OnlineNotePanel.IsVisible = isUser;
        NoteBox.Text = initialNote ?? string.Empty;
        MemoBox.Text = initialMemo ?? string.Empty;
        UpdateNoteCounter();
        DialogWindowHelper.ConfigureModalWindow(this, main);
    }

    private void OnNoteChanged(object? sender, TextChangedEventArgs e) => UpdateNoteCounter();
    private void UpdateNoteCounter() => NoteCounterText.Text = $"线上备注（官方 VRChat，{(NoteBox.Text ?? string.Empty).Length} / 256）";
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        ConfirmBtn.IsEnabled = false;
        ErrorText.Text = string.Empty;
        try
        {
            string note = (NoteBox.Text ?? string.Empty).Trim();
            string memo = (MemoBox.Text ?? string.Empty).Trim();
            if (OnlineNotePanel.IsVisible)
            {
                var (nOk, nMsg) = await _main.Cloud.SaveVrchatUserNoteAsync(_main.CurrentConfig, _targetId, note);
                if (!nOk) { ErrorText.Text = nMsg; return; }
                await _main.Cloud.SaveCloudNoteSnapshotAsync(_main.CurrentConfig, _targetId, _displayName, note);
            }
            var (mOk, mMsg) = await _main.Cloud.SaveEntityMemoAsync(_main.CurrentConfig, _entityKind, _targetId, memo);
            if (!mOk) { ErrorText.Text = mMsg; return; }
            _onSaved?.Invoke(note, memo);
            Close();
        }
        catch (Exception ex)
        {
            ErrorText.Text = MainViewModel.FormatFriendlyError(ex);
        }
        finally
        {
            ConfirmBtn.IsEnabled = true;
        }
    }
}

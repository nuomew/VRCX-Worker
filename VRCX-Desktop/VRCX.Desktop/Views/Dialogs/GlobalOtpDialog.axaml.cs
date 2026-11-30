using System;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GlobalOtpDialog : Window
{
    private bool _recoveryMode;
    private bool _confirmed;

    public GlobalOtpDialog() => InitializeComponent();

    public GlobalOtpDialog(MainViewModel? main, string initialMode = "totp")
    {
        InitializeComponent();
        _recoveryMode = string.Equals(initialMode, "otp", StringComparison.OrdinalIgnoreCase);
        SyncModeUi();
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Opened += (_, _) => CodeBox.Focus();
    }

    public OtpDialogResult BuildResult() => new()
    {
        Confirmed = _confirmed,
        Code = (CodeBox.Text ?? string.Empty).Trim(),
        Mode = _recoveryMode ? "otp" : "totp"
    };

    private void SyncModeUi()
    {
        CodeBox.Text = string.Empty;
        ErrorText.IsVisible = false;
        if (_recoveryMode)
        {
            TitleBar.SubtitleText = "使用一次性备用恢复码完成验证";
            ModeHintText.Text = "请输入 8 位备用恢复码（格式如 a1b2-c3d4）：";
            CodeBox.Watermark = "xxxx-xxxx";
            CodeBox.MaxLength = 9;
            SwitchModeBtn.Content = "改用 6 位验证码";
        }
        else
        {
            TitleBar.SubtitleText = "输入 6 位动态验证码，或在下方切换 4+4 位恢复码";
            ModeHintText.Text = "请输入身份验证器应用中的 6 位数字验证码：";
            CodeBox.Watermark = "000000";
            CodeBox.MaxLength = 6;
            SwitchModeBtn.Content = "改用恢复码 (4+4)";
        }
        ConfirmBtn.IsEnabled = false;
    }

    private void OnToggleRecoveryClick(object? sender, RoutedEventArgs e)
    {
        _recoveryMode = !_recoveryMode;
        SyncModeUi();
        CodeBox.Focus();
    }

    private void OnCodeChanged(object? sender, TextChangedEventArgs e)
    {
        string raw = (CodeBox.Text ?? string.Empty).Trim();
        bool ready = _recoveryMode
            ? Regex.IsMatch(raw, @"^[A-Za-z0-9]{4}-[A-Za-z0-9]{4}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))
            : Regex.IsMatch(raw, @"^\d{6}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        ConfirmBtn.IsEnabled = ready;
        ErrorText.IsVisible = false;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _confirmed = false;
        Close();
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (!ConfirmBtn.IsEnabled)
        {
            ErrorText.Text = _recoveryMode ? "请输入完整 4+4 位恢复码" : "请输入完整 6 位数字验证码";
            ErrorText.IsVisible = true;
            return;
        }
        _confirmed = true;
        Close();
    }
}

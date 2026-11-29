using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class VrcLoginDialog : Window
{
    private readonly MainViewModel? _vm;
    private bool _awaitingTwoFactor;
    private string _twoFactorType = "totp";

    public VrcLoginDialog()
    {
        InitializeComponent();
    }

    public VrcLoginDialog(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Icon = App.LoadTrayWindowIcon();
        Opened += (_, _) =>
        {
            var palette = DesktopThemeManager.ResolvePalette(_vm.ThemeMode, _vm.ThemeColor, _vm.ThemeBrightness);
            WindowsDwmHelper.ApplyModernChrome(this, palette.IsDark);
        };
        Closed += (_, _) => WindowsDwmHelper.ReleaseWindowState(this);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private async void OnSubmitClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        SubmitBtn.IsEnabled = false;
        try
        {
            if (!_awaitingTwoFactor)
            {
                string user = (UsernameBox.Text ?? string.Empty).Trim();
                string pass = PasswordBox.Text ?? string.Empty;
                if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                {
                    SetMsg("请输入 VRChat 用户名和密码", true);
                    return;
                }
                SetMsg("正在登录 VRChat…", false);
                _vm.PrepareForDialogVrchatSwitch();
                var (ok, req2Fa, kind, _, msg) = await _vm.Cloud.LoginVrchatAsync(_vm.CurrentConfig, user, pass);
                if (!ok)
                {
                    SetMsg(msg, true);
                    return;
                }
                if (req2Fa)
                {
                    _awaitingTwoFactor = true;
                    _twoFactorType = kind;
                    TwoFactorPanel.IsVisible = true;
                    TwoFactorLabel.Text = $"请输入二步验证码（{kind}）";
                    SubmitBtn.Content = "提交验证码";
                    SetMsg("账号密码通过，请输入二步验证码", false);
                    TwoFactorBox.Focus();
                    return;
                }
                await _vm.RefreshAllInitialDataAsync();
                Close(true);
            }
            else
            {
                string code = (TwoFactorBox.Text ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(code))
                {
                    SetMsg("请输入验证码", true);
                    return;
                }
                SetMsg("正在校验二步验证码…", false);
                var (ok, _, msg) = await _vm.Cloud.VerifyVrchatTwoFactorAsync(_vm.CurrentConfig, _twoFactorType, code);
                if (!ok)
                {
                    SetMsg(msg, true);
                    return;
                }
                await _vm.RefreshAllInitialDataAsync();
                Close(true);
            }
        }
        catch (CloudUnauthorizedException uex)
        {
            _vm.HandleCloudUnauthorized(uex.Message);
            Close(false);
        }
        catch (Exception ex)
        {
            SetMsg(MainViewModel.FormatFriendlyError(ex), true);
        }
        finally
        {
            SubmitBtn.IsEnabled = true;
        }
    }

    private async void OnClearCookiesClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        try
        {
            await _vm.LogoutVrchatAsync();
            SetMsg("已清除本机及云端 VRChat 会话 Cookie，并返回登录页", false);
            Close(false);
        }
        catch (Exception ex)
        {
            SetMsg(MainViewModel.FormatFriendlyError(ex), true);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close(false);

    private void SetMsg(string text, bool isError)
    {
        MessageText.Text = text;
        MessageText.Foreground = isError
            ? new SolidColorBrush(Color.Parse("#EF4444"))
            : new SolidColorBrush(Color.Parse("#22C55E"));
    }
}

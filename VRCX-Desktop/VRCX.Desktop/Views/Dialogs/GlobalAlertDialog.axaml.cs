using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GlobalAlertDialog : Window
{
    private bool _confirmed;

    public GlobalAlertDialog() => InitializeComponent();

    public GlobalAlertDialog(
        MainViewModel? main,
        string title,
        string message,
        string confirmText = "确认",
        bool isDanger = true,
        bool showDoNotAskAgain = false,
        string doNotAskLabel = "不再提示")
    {
        InitializeComponent();
        Title = title;
        TitleBar.TitleText = title;
        MessageText.Text = message;
        ConfirmBtn.Content = confirmText;
        ConfirmBtn.Classes.Clear();
        ConfirmBtn.Classes.Add(isDanger ? "danger-btn" : "primary-btn");
        DontShowBox.IsVisible = showDoNotAskAgain;
        DontShowBox.Content = doNotAskLabel;
        DialogWindowHelper.ConfigureModalWindow(this, main);
    }

    public AlertDialogResult BuildResult() => new()
    {
        Confirmed = _confirmed,
        DoNotShowAgain = DontShowBox.IsChecked == true
    };

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _confirmed = false;
        Close();
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        _confirmed = true;
        Close();
    }
}

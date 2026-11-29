using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class CloudAndLoginGateView : UserControl
{
    public CloudAndLoginGateView()
    {
        InitializeComponent();
    }

    private void OnOpenGateConnectionSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ReturnToCloudGate();
        }
    }

    private void OnRegisterVrchatClick(object? sender, RoutedEventArgs e)
    {
        OpenExternal("https://vrchat.com/home/register");
    }

    private void OnResetPasswordLinkClick(object? sender, RoutedEventArgs e)
    {
        OpenExternal("https://vrchat.com/home/password");
    }

    private static void OpenExternal(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { /* ignore */ }
    }
}

using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class FriendsSidebarPanel : UserControl
{
    public FriendsSidebarPanel()
    {
        InitializeComponent();
    }

    private void OnFriendRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FriendItem friend && DataContext is MainViewModel vm)
        {
            vm.OpenUserDetail(friend);
        }
    }
}

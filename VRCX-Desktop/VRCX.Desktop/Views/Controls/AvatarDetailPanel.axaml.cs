using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class AvatarDetailPanel : UserControl
{
    public AvatarDetailPanel() => InitializeComponent();

    private async void OnCopyAvatarJsonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AvatarDetailViewModel vm) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null) await top.Clipboard.SetTextAsync(vm.RawJsonText);
        }
        catch { /* ignore */ }
    }
}

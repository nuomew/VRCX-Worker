using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class WorldDetailPanel : UserControl
{
    public WorldDetailPanel() => InitializeComponent();
    private WorldDetailViewModel? Vm => DataContext as WorldDetailViewModel;

    private async void OnInstLaunchClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.LaunchInstanceAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnInstSelfInviteClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.SelfInviteInstanceAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnInstAnnounceClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.OpenAnnouncementAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnInstCalendarClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.OpenCalendarLinkAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnInstRenameClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.RenameInstanceAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnInstCloseClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.CloseInstanceAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnCopyWorldJsonClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null) await top.Clipboard.SetTextAsync(Vm.RawJsonText);
        }
        catch { /* ignore */ }
    }
}

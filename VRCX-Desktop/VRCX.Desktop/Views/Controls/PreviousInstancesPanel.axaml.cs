using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class PreviousInstancesPanel : UserControl
{
    public static readonly Avalonia.StyledProperty<bool> IsInfoModeProperty =
        Avalonia.AvaloniaProperty.Register<PreviousInstancesPanel, bool>(nameof(IsInfoMode));

    public bool IsInfoMode
    {
        get => GetValue(IsInfoModeProperty);
        set => SetValue(IsInfoModeProperty, value);
    }

    private bool _shiftHeld;

    public PreviousInstancesPanel()
    {
        InitializeComponent();
        SyncModePanels();
        AddHandler(KeyDownEvent, (_, e) => _shiftHeld = e.KeyModifiers.HasFlag(KeyModifiers.Shift), RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => _shiftHeld = e.KeyModifiers.HasFlag(KeyModifiers.Shift), RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, e) => _shiftHeld = e.KeyModifiers.HasFlag(KeyModifiers.Shift), RoutingStrategies.Tunnel);
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsInfoModeProperty) SyncModePanels();
    }

    private void SyncModePanels()
    {
        if (ListModeContainer != null && InfoModeContainer != null)
        {
            ListModeContainer.IsVisible = !IsInfoMode;
            InfoModeContainer.IsVisible = IsInfoMode;
        }
    }

    private PreviousInstancesViewModel? Vm => DataContext as PreviousInstancesViewModel;

    private async void OnRowWorldClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is PreviousInstanceRowItem row) await Vm.OpenWorldAsync(row); }
        catch { /* handled inside VM */ }
    }

    private async void OnRowCreatorClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is PreviousInstanceRowItem row) await Vm.OpenCreatorAsync(row); }
        catch { /* handled inside VM */ }
    }

    private async void OnRowLaunchClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is PreviousInstanceRowItem row) await Vm.LaunchRowAsync(row); }
        catch { /* handled inside VM */ }
    }

    private async void OnRowInfoClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is PreviousInstanceRowItem row) await Vm.OpenRowInfoAsync(row); }
        catch { /* handled inside VM */ }
    }

    private async void OnRowDeleteClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm != null && sender is Button b && b.Tag is PreviousInstanceRowItem row)
            {
                await Vm.DeleteRowAsync(row, _shiftHeld);
            }
        }
        catch { /* handled inside VM */ }
    }

    private async void OnPlayerRowClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is PreviousInstancePlayerItem pl) await Vm.OpenPlayerUserAsync(pl); }
        catch { /* handled inside VM */ }
    }
}

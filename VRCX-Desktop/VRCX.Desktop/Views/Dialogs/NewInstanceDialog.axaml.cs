using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class NewInstanceDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _worldId;
    private readonly string _worldName;
    private readonly Action? _onCreated;
    private readonly CancellationTokenSource _cts = new();
    private string _selectedType = "public";
    private string _selectedRegion = "jp";
    private string _lastCreatedLocation = string.Empty;

    public NewInstanceDialog()
    {
        InitializeComponent();
        _worldId = string.Empty;
        _worldName = string.Empty;
    }

    public NewInstanceDialog(MainViewModel? main, IDialogNavigationHost? nav, string worldId, string worldName, Action? onCreated = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _worldId = worldId;
        _worldName = worldName;
        _onCreated = onCreated;
        TitleBar.SubtitleText = worldName;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        QueueBox.Click += (_, _) => _lastCreatedLocation = string.Empty;
        AgeGateBox.Click += (_, _) => _lastCreatedLocation = string.Empty;
        GroupIdBox.TextChanged += (_, _) => _lastCreatedLocation = string.Empty;
        GroupAccessModeCombo.SelectionChanged += (_, _) => _lastCreatedLocation = string.Empty;
        CustomNameBox.TextChanged += (_, _) => _lastCreatedLocation = string.Empty;
        DescBox.TextChanged += (_, _) => _lastCreatedLocation = string.Empty;
        CategoryCombo.SelectionChanged += (_, _) => _lastCreatedLocation = string.Empty;
        VibesCombo.SelectionChanged += (_, _) => _lastCreatedLocation = string.Empty;
        LangCombo.SelectionChanged += (_, _) => _lastCreatedLocation = string.Empty;
        PerfLimitCombo.SelectionChanged += (_, _) => _lastCreatedLocation = string.Empty;
    }

    private void OnSelectNormalTab(object? sender, RoutedEventArgs e)
    {
        NormalTabBtn.Classes.Set("active", true);
        LegacyTabBtn.Classes.Set("active", false);
        NormalExtrasPanel.IsVisible = true;
        _lastCreatedLocation = string.Empty;
    }

    private void OnSelectLegacyTab(object? sender, RoutedEventArgs e)
    {
        NormalTabBtn.Classes.Set("active", false);
        LegacyTabBtn.Classes.Set("active", true);
        NormalExtrasPanel.IsVisible = false;
        _lastCreatedLocation = string.Empty;
    }

    private void OnTypeSegClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string type) return;
        _selectedType = type;
        _lastCreatedLocation = string.Empty;
        foreach (Control c in TypeSegRow.Children)
        {
            if (c is Button b) b.Classes.Set("active", ReferenceEquals(b, clicked));
        }
        GroupOptionsGrid.IsVisible = type == "group";
    }

    private void OnRegionSegClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string region) return;
        _selectedRegion = region;
        _lastCreatedLocation = string.Empty;
        foreach (Control c in RegionSegRow.Children)
        {
            if (c is Button b) b.Classes.Set("active", ReferenceEquals(b, clicked));
        }
    }

    private async System.Threading.Tasks.Task<string?> EnsureCreatedLocationAsync()
    {
        if (!string.IsNullOrWhiteSpace(_lastCreatedLocation)) return _lastCreatedLocation;
        if (_main == null) return null;

        string apiType = _selectedType == "private_plus" ? "private" : _selectedType;
        var body = new Dictionary<string, object>
        {
            ["worldId"] = _worldId,
            ["type"] = apiType,
            ["region"] = _selectedRegion,
            ["queueEnabled"] = QueueBox.IsChecked == true
        };
        if (_selectedType == "private_plus")
        {
            body["canRequestInvite"] = true;
        }
        else if (_selectedType == "private")
        {
            body["canRequestInvite"] = false;
        }

        if (_selectedType == "group")
        {
            string gid = (GroupIdBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(gid))
            {
                StatusText.Text = "群组类型房间需要填写群组编号 (grp_...)";
                return null;
            }
            body["ownerId"] = gid;
            body["groupAccessType"] = (GroupAccessModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "public";
        }
        else if (_main.CurrentUser != null)
        {
            body["ownerId"] = _main.CurrentUser.UserId;
        }
        if (AgeGateBox.IsChecked == true) body["ageGate"] = true;

        if (NormalExtrasPanel.IsVisible)
        {
            if (!string.IsNullOrWhiteSpace(CustomNameBox.Text)) body["displayName"] = CustomNameBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(DescBox.Text)) body["description"] = DescBox.Text.Trim();

            string? catId = (CategoryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (!string.IsNullOrWhiteSpace(catId)) body["categoryId"] = catId;

            string? vibeId = (VibesCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (!string.IsNullOrWhiteSpace(vibeId)) body["vibeIds"] = new[] { vibeId };

            string? langTag = (LangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (!string.IsNullOrWhiteSpace(langTag)) body["languages"] = new[] { langTag };

            string? minPerf = (PerfLimitCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (!string.IsNullOrWhiteSpace(minPerf) && !string.Equals(minPerf, "None", StringComparison.OrdinalIgnoreCase))
            {
                body["minimumAvatarPerformance"] = minPerf;
            }
        }

        StatusText.Text = "正在向 VRChat 创建房间实例...";
        var (ok, msg, created) = await _main.Cloud.CreateInstanceAsync(_main.CurrentConfig, body, _cts.Token);
        if (!ok || created == null)
        {
            StatusText.Text = msg;
            return null;
        }
        _lastCreatedLocation = created.Location;
        _onCreated?.Invoke();
        return created.Location;
    }

    private async void OnCopyLinkClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string? loc = await EnsureCreatedLocationAsync();
            if (string.IsNullOrWhiteSpace(loc)) return;
            var top = GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync($"https://vrchat.com/home/launch?worldId={Uri.EscapeDataString(_worldId)}&instanceId={Uri.EscapeDataString(loc.Split(':', 2).Length > 1 ? loc.Split(':', 2)[1] : loc)}");
                StatusText.Text = "已创建并复制房间启动链接";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnSelfInviteClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        try
        {
            string? loc = await EnsureCreatedLocationAsync();
            if (string.IsNullOrWhiteSpace(loc)) return;
            var (ok, msg) = await _main.Cloud.SelfInviteToInstanceAsync(_main.CurrentConfig, loc, _cts.Token);
            StatusText.Text = msg;
            _nav?.ShowToast(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnOpenInviteClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            string? loc = await EnsureCreatedLocationAsync();
            if (string.IsNullOrWhiteSpace(loc)) return;
            Close();
            await _nav.OpenInviteDialogAsync(loc, _worldName);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnOpenLaunchClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            string? loc = await EnsureCreatedLocationAsync();
            if (string.IsNullOrWhiteSpace(loc)) return;
            Close();
            await _nav.OpenLaunchAsync(loc, _worldName);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnCreateAndLaunchClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        try
        {
            string? loc = await EnsureCreatedLocationAsync();
            if (string.IsNullOrWhiteSpace(loc)) return;
            _main.LaunchWorldLocation(loc);
            Close();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }
}

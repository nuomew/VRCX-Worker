using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class WorldAllowedDomainsDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly WorldDetailPayload? _world;
    private readonly Action? _onSaved;
    private readonly List<string> _domains = new();

    public WorldAllowedDomainsDialog() => InitializeComponent();

    public WorldAllowedDomainsDialog(MainViewModel? main, IDialogNavigationHost? nav, WorldDetailPayload world, Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _world = world;
        _onSaved = onSaved;
        TitleBar.SubtitleText = world.Name;
        _domains.AddRange(world.VideoPlayerDomains);
        if (_domains.Count == 0) _domains.Add("https://bilibili.com");
        RenderRows();
        DialogWindowHelper.ConfigureModalWindow(this, main);
    }

    private void RenderRows()
    {
        DomainsPanel.Children.Clear();
        for (int i = 0; i < _domains.Count; i++)
        {
            int idx = i;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto") };
            var box = new TextBox { Text = _domains[idx], Watermark = "https://..." };
            box.TextChanged += (_, _) => _domains[idx] = box.Text ?? string.Empty;
            var delBtn = new Button
            {
                Classes = { "icon-btn-sm" },
                Content = "✕",
                Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#EF4444"))
            };
            delBtn.Click += (_, _) =>
            {
                if (idx >= 0 && idx < _domains.Count) { _domains.RemoveAt(idx); RenderRows(); }
            };
            Grid.SetColumn(delBtn, 2);
            grid.Children.Add(box);
            grid.Children.Add(delBtn);
            DomainsPanel.Children.Add(grid);
        }
    }

    private void OnAddDomainClick(object? sender, RoutedEventArgs e)
    {
        _domains.Add("https://");
        RenderRows();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _world == null) { Close(); return; }
        SaveBtn.IsEnabled = false;
        try
        {
            var urlList = new List<string>();
            foreach (string d in _domains)
            {
                string clean = d.Trim();
                if (!string.IsNullOrEmpty(clean)) urlList.Add(clean);
            }
            var (ok, msg) = await _main.Cloud.SaveWorldSettingsAsync(_main.CurrentConfig, _world.WorldId, new { urlList });
            if (ok)
            {
                _nav?.ShowToast("视频白名单域名已保存");
                _onSaved?.Invoke();
                Close();
            }
            else StatusText.Text = msg;
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = true; }
    }
}

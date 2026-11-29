using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class CustomNavDialog : Window
{
    private readonly MainViewModel? _vm;
    private List<CustomNavEntryOption> _options = new();

    public CustomNavDialog()
    {
        InitializeComponent();
    }

    public CustomNavDialog(MainViewModel vm)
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
        ApplyLocaleLabels();
        ReloadOptions();
    }

    private void ApplyLocaleLabels()
    {
        if (_vm == null) return;
        Title = _vm.L["nav.custom_nav"];
        TitleText.Text = _vm.L["nav.custom_nav"];
        ToolTip.SetTip(CloseBtn, _vm.L["common.close"]);
        ResetBtn.Content = _vm.L["nav.reset_default"];
        CancelBtn.Content = _vm.L["common.cancel"];
        ConfirmBtn.Content = _vm.L["common.confirm"];
    }

    private void ReloadOptions()
    {
        if (_vm == null) return;
        _options = _vm.BuildCustomNavEditorOptions();
        NavOptionsList.ItemsSource = _options;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        // 1:1 Web CustomNavDialog.vue: reset staged editor selections only, wait for explicit Confirm to persist
        foreach (CustomNavEntryOption opt in _options)
        {
            opt.IsVisible = true;
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        bool anyVisible = false;
        foreach (CustomNavEntryOption opt in _options)
        {
            if (opt.IsVisible)
            {
                anyVisible = true;
                break;
            }
        }
        if (!anyVisible && _options.Count > 0)
        {
            _options[0].IsVisible = true;
        }
        _vm?.SaveCustomNavOptions(_options);
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}

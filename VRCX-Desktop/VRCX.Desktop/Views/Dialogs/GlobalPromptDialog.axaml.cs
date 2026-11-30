using System;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GlobalPromptDialog : Window
{
    private readonly Regex? _pattern;
    private readonly string _validationError;
    private readonly bool _allowEmpty;
    private bool _confirmed;

    public GlobalPromptDialog() => InitializeComponent();

    public GlobalPromptDialog(
        MainViewModel? main,
        string title,
        string description,
        string initialValue = "",
        string placeholder = "",
        string? regexPattern = null,
        string validationError = "输入格式无效，请检查后重试",
        string confirmText = "确认",
        bool allowEmpty = false)
    {
        InitializeComponent();
        Title = title;
        TitleBar.TitleText = title;
        DescriptionText.Text = description;
        InputBox.Text = initialValue;
        InputBox.Watermark = placeholder;
        ConfirmBtn.Content = confirmText;
        _allowEmpty = allowEmpty;
        _validationError = validationError;
        if (!string.IsNullOrWhiteSpace(regexPattern))
        {
            try
            {
                _pattern = new Regex(regexPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException)
            {
                _pattern = null;
            }
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Opened += (_, _) =>
        {
            InputBox.Focus();
            ValidateInput();
        };
    }

    public PromptDialogResult BuildResult() => new()
    {
        Confirmed = _confirmed,
        Value = (InputBox.Text ?? string.Empty).Trim()
    };

    private void OnInputTextChanged(object? sender, TextChangedEventArgs e) => ValidateInput();

    private void ValidateInput()
    {
        string text = (InputBox.Text ?? string.Empty).Trim();
        bool timedOut = false;
        bool patternMatched = true;
        if (_pattern != null)
        {
            try
            {
                patternMatched = _pattern.IsMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                patternMatched = false;
                timedOut = true;
            }
        }
        bool valid = !timedOut && (_allowEmpty || !string.IsNullOrEmpty(text)) && patternMatched;
        ConfirmBtn.IsEnabled = valid;
        ErrorText.Text = timedOut ? "输入格式校验超时，请精简文本内容" : (valid ? string.Empty : _validationError);
        ErrorText.IsVisible = !valid && (timedOut || !string.IsNullOrEmpty(InputBox.Text) || !_allowEmpty);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _confirmed = false;
        Close();
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        ValidateInput();
        if (!ConfirmBtn.IsEnabled) return;
        _confirmed = true;
        Close();
    }
}

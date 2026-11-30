using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class SetWorldTagsDialog : Window
{
    private static readonly HashSet<string> ManagedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "feature_avatar_scaling_disabled",
        "feature_focus_view_disabled",
        "debug_allowed",
        "content_horror",
        "content_gore",
        "content_violence",
        "content_adult",
        "content_sex",
        "content_sexually_suggestive",
        "feature_emoji_disabled",
        "feature_stickers_disabled",
        "feature_pedestals_disabled",
        "feature_prints_disabled",
        "feature_drones_disabled",
        "feature_props_disabled",
        "feature_third_person_view_disabled",
        "feature_custom_loading_disabled"
    };

    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly WorldDetailPayload? _world;
    private readonly Action? _onSaved;
    private readonly CancellationTokenSource _cts = new();

    public SetWorldTagsDialog() => InitializeComponent();

    public SetWorldTagsDialog(MainViewModel? main, IDialogNavigationHost? nav, WorldDetailPayload world, Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _world = world;
        _onSaved = onSaved;
        TitleBar.SubtitleText = world.Name;
        HydrateFromWorld(world);
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private void HydrateFromWorld(WorldDetailPayload w)
    {
        HashSet<string> set = new(w.Tags, StringComparer.OrdinalIgnoreCase);
        HashSet<string> propsDisabled = new(w.DisabledPropAbilities, StringComparer.OrdinalIgnoreCase);
        ScaleDisableBox.IsChecked = set.Contains("feature_avatar_scaling_disabled");
        FocusDisableBox.IsChecked = set.Contains("feature_focus_view_disabled");
        DebugMenuBox.IsChecked = set.Contains("debug_allowed");
        WarnHorrorBox.IsChecked = set.Contains("content_horror");
        WarnGoreBox.IsChecked = set.Contains("content_gore");
        WarnViolenceBox.IsChecked = set.Contains("content_violence");
        WarnAdultBox.IsChecked = set.Contains("content_adult");
        WarnSuggestiveBox.IsChecked = set.Contains("content_sex") || set.Contains("content_sexually_suggestive");

        AllowEmojiBox.IsChecked = !set.Contains("feature_emoji_disabled");
        AllowStickersBox.IsChecked = !set.Contains("feature_stickers_disabled");
        AllowPedestalsBox.IsChecked = !set.Contains("feature_pedestals_disabled");
        AllowPrintsBox.IsChecked = !set.Contains("feature_prints_disabled");
        AllowDronesBox.IsChecked = !set.Contains("feature_drones_disabled");
        AllowPropsBox.IsChecked = !set.Contains("feature_props_disabled");
        AllowThirdPersonBox.IsChecked = !set.Contains("feature_third_person_view_disabled");
        AllowLoadingBox.IsChecked = !set.Contains("feature_custom_loading_disabled") && !propsDisabled.Contains("custom_loading");

        CustomTagsBox.Text = string.Join(", ", w.Tags.Where(t => t.StartsWith("author_tag_", StringComparison.OrdinalIgnoreCase)).Select(t => t["author_tag_".Length..]));
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _world == null) { Close(); return; }
        SaveBtn.IsEnabled = false;
        try
        {
            // Preserve non-managed system_* / platform / custom backend tags untouched
            var tags = _world.Tags
                .Where(t => !ManagedTags.Contains(t) && !t.StartsWith("author_tag_", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (ScaleDisableBox.IsChecked == true) tags.Add("feature_avatar_scaling_disabled");
            if (FocusDisableBox.IsChecked == true) tags.Add("feature_focus_view_disabled");
            if (DebugMenuBox.IsChecked == true) tags.Add("debug_allowed");
            if (WarnHorrorBox.IsChecked == true) tags.Add("content_horror");
            if (WarnGoreBox.IsChecked == true) tags.Add("content_gore");
            if (WarnViolenceBox.IsChecked == true) tags.Add("content_violence");
            if (WarnAdultBox.IsChecked == true) tags.Add("content_adult");
            if (WarnSuggestiveBox.IsChecked == true) tags.Add("content_sex");

            if (AllowEmojiBox.IsChecked != true) tags.Add("feature_emoji_disabled");
            if (AllowStickersBox.IsChecked != true) tags.Add("feature_stickers_disabled");
            if (AllowPedestalsBox.IsChecked != true) tags.Add("feature_pedestals_disabled");
            if (AllowPrintsBox.IsChecked != true) tags.Add("feature_prints_disabled");
            if (AllowDronesBox.IsChecked != true) tags.Add("feature_drones_disabled");
            if (AllowPropsBox.IsChecked != true) tags.Add("feature_props_disabled");
            if (AllowThirdPersonBox.IsChecked != true) tags.Add("feature_third_person_view_disabled");
            if (AllowLoadingBox.IsChecked != true) tags.Add("feature_custom_loading_disabled");

            tags.AddRange(Batch1ImageProcessor.ParseWorldAuthorTags(CustomTagsBox.Text));

            var disabledPropAbilities = _world.DisabledPropAbilities
                .Where(x => !string.Equals(x, "custom_loading", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (AllowLoadingBox.IsChecked != true)
            {
                disabledPropAbilities.Add("custom_loading");
            }

            var (ok, msg) = await _main.Cloud.SaveWorldSettingsAsync(
                _main.CurrentConfig,
                _world.WorldId,
                new
                {
                    tags = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    disabledPropAbilities
                },
                _cts.Token);
            if (ok)
            {
                _nav?.ShowToast("世界标签与功能权限已保存");
                _onSaved?.Invoke();
                Close();
            }
            else
            {
                ErrorText.Text = msg;
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { ErrorText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = true; }
    }
}

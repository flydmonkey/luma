using Luma.App.Services;
using Luma.Core.Localization;
using Luma.Core.Session;
using Luma.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private IReadOnlyList<RecordingPreset> _presets = [];

    private void InitializePresets()
    {
        PresetCard.Header = UiCopy.T("settings.preset");
        PresetBox.PlaceholderText = UiCopy.T("settings.preset.pick");
        AutomationProperties.SetName(PresetBox, UiCopy.T("settings.preset"));
        ApplyPresetButton.Content = UiCopy.T("settings.apply");
        ToolTipService.SetToolTip(SavePresetButton, UiCopy.T("settings.preset.save"));
        AutomationProperties.SetName(SavePresetButton, UiCopy.T("settings.preset.save"));
        ToolTipService.SetToolTip(DeletePresetButton, UiCopy.T("lib.delete"));
        AutomationProperties.SetName(DeletePresetButton, UiCopy.T("lib.delete"));
        if (PresetBox.ItemsSource is null)
        {
            try
            {
                _presets = App.SettingsStore.LoadPresets();
                PresetBox.ItemsSource = _presets;
                SavePresetButton.IsEnabled = true;
            }
            catch (Exception ex)
            {
                // Preserve an unreadable preset file rather than overwriting it on the next save.
                SavePresetButton.IsEnabled = false;
                ShowBanner(ex.Message, InfoBarSeverity.Error);
            }
        }
        RefreshPresetSelection();
    }

    private void PresetBox_Changed(object sender, SelectionChangedEventArgs e) => RefreshPresetSelection();

    private void RefreshPresetSelection()
    {
        var preset = PresetBox.SelectedItem as RecordingPreset;
        PresetBox.IsEnabled = _presets.Count > 0;
        ApplyPresetButton.IsEnabled = DeletePresetButton.IsEnabled = preset is not null;
        PresetCard.Description = preset is null
            ? UiCopy.T("settings.preset.desc")
            : $"{QualityLabel(preset.Level)} · {preset.FrameRate} fps · {RecordingContainers.Normalize(preset.RecordingFormat).ToUpperInvariant()}";
    }

    private void StorePresets(IReadOnlyList<RecordingPreset> presets, RecordingPreset? selected)
    {
        App.SettingsStore.SavePresets(presets);
        _presets = presets;
        PresetBox.ItemsSource = _presets;
        PresetBox.SelectedItem = selected;
        RefreshPresetSelection();
    }

    private async void SavePreset_Click(object sender, RoutedEventArgs e)
    {
        var name = new TextBox { Header = UiCopy.T("settings.preset.name"), MaxLength = RecordingPreset.MaxNameLength };
        var duplicate = new TextBlock
        {
            Text = UiCopy.T("settings.preset.duplicate"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(name);
        panel.Children.Add(duplicate);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = UiCopy.T("settings.preset.save"),
            Content = panel,
            PrimaryButtonText = UiCopy.T("common.save"),
            CloseButtonText = UiCopy.T("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };
        name.TextChanged += (_, _) =>
        {
            var value = name.Text.Trim();
            var exists = _presets.Any(p => p.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
            duplicate.Visibility = exists ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = value.Length > 0 && !exists;
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var preset = RecordingPreset.Capture(name.Text, Settings);
            StorePresets([.. _presets, preset], preset);
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        if (PresetBox.SelectedItem is not RecordingPreset preset) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = UiCopy.T("settings.preset"),
            Content = UiCopy.Tf("lib.delete.one", preset.Name),
            PrimaryButtonText = UiCopy.T("lib.delete"),
            CloseButtonText = UiCopy.T("common.cancel")
        };
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                StorePresets(_presets.Where(p => p != preset).ToArray(), null);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void ApplyPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || PresetBox.SelectedItem is not RecordingPreset preset) return;
        if (_busy || _session.Phase != SessionPhase.Idle)
        {
            ShowBanner(CoreText.T("session.busy"), InfoBarSeverity.Warning);
            return;
        }

        // Loading all settings also clears the window/region selection. Refresh only preset fields.
        _loadingSettings = true;
        try
        {
            preset.ApplyTo(Settings);
            ApplyQualityCeiling();
            SelectTag(FpsBox, Settings.Quality.FrameRate.ToString());
            SelectTag(FormatBox, Settings.RecordingFormat);
            HardwareBox.IsOn = Settings.Quality.HardwareEncoding;
            SystemVolumeSlider.Value = Settings.Audio.SystemVolume;
            MicVolumeSlider.Value = Settings.Audio.MicrophoneVolume;
            NoiseSuppressionBox.IsOn = Settings.Audio.NoiseSuppression;
            ShowCursorBox.IsOn = Settings.ScreenAids.ShowCursor;
            SaveSettings();
            ShowBanner(UiCopy.Tf("settings.preset.applied", preset.Name, QualityLabel(Settings.Quality.Level)), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _loadingSettings = false;
        }
    }
}

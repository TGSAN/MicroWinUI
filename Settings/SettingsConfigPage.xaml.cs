using MicroWinUI.Capture;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace MicroWinUI.Settings
{
    /// <summary>
    /// 设置 - 配置子页面
    /// </summary>
    public sealed partial class SettingsConfigPage : Page
    {
        private enum PendingResetKind
        {
            None,
            SettingsOnly,
            StatusOnly,
            All
        }

        private readonly AppSettingsStore _store;
        private bool _isLoaded;
        private bool _isUpdatingConfigUi;
        private ContentDialog _activeDialog;

        public SettingsConfigPage()
        {
            _store = AppSettingsStore.Instance;
            this.InitializeComponent();
            SettingsPathText.Text = _store.FilePath;

            this.Loaded += SettingsConfigPage_Loaded;
            this.Unloaded += SettingsConfigPage_Unloaded;
            this.ActualThemeChanged += (s, e) => ApplyDynamicThemeColors();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            CancelDialogIfActive();
            base.OnNavigatedFrom(e);
        }

        private void SettingsConfigPage_Loaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            _store.SettingsChanged += Store_SettingsChanged;
            ApplyDynamicThemeColors();
            RefreshConfigToggles();
        }

        private void SettingsConfigPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            _store.SettingsChanged -= Store_SettingsChanged;
            CancelDialogIfActive();
        }

        public void CancelDialogIfActive()
        {
            try { _activeDialog?.Hide(); } catch { }
        }

        private void Store_SettingsChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_isLoaded) RefreshConfigToggles();
            });
        }

        private bool IsDarkTheme()
        {
            if (ActualTheme == ElementTheme.Dark) return true;
            if (ActualTheme == ElementTheme.Light) return false;
            return Windows.UI.Xaml.Application.Current.RequestedTheme == ApplicationTheme.Dark;
        }

        private void ApplyDynamicThemeColors()
        {
            bool dark = IsDarkTheme();
            ConfigFeedbackBanner.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 32, 54, 34) : Color.FromArgb(255, 223, 246, 221));
            ConfigFeedbackBanner.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 58, 98, 62) : Color.FromArgb(255, 175, 219, 171));
            ConfigFeedbackIcon.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 108, 203, 95) : Color.FromArgb(255, 15, 123, 15));

            if (_activeDialog != null)
            {
                _activeDialog.RequestedTheme = this.ActualTheme;
            }
        }

        private void RefreshConfigToggles()
        {
            if (ClipboardUltraHdrJpgToggle == null) return;
            _isUpdatingConfigUi = true;
            try
            {
                var settings = _store.GetSettingsSnapshot();
                ClipboardUltraHdrJpgToggle.IsOn = settings.ClipboardIncludeUltraHdrJpeg;

                if (PrimaryMonitorWhiteComboItem != null)
                {
                    int primaryWhite = 80;
                    try
                    {
                        primaryWhite = (int)Math.Round(DisplayMonitorTopology.CaptureCurrent().GetPrimaryMonitorSdrWhiteNits());
                    }
                    catch { }
                    PrimaryMonitorWhiteComboItem.Content = $"主屏幕 SDR 白点（{primaryWhite} nits，默认）";
                }

                if (CrossScreenWhiteNormComboBox != null)
                {
                    int targetIdx = 0;
                    switch (settings.CrossScreenSdrWhiteNormalizationMode)
                    {
                        case CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits:
                            targetIdx = 1;
                            break;
                        case CrossScreenSdrWhiteNormalizationMode.ScRgb80Nits:
                            targetIdx = 2;
                            break;
                        case CrossScreenSdrWhiteNormalizationMode.None:
                            targetIdx = 3;
                            break;
                        default:
                            targetIdx = 0;
                            break;
                    }
                    if (CrossScreenWhiteNormComboBox.SelectedIndex == targetIdx && targetIdx == 0)
                    {
                        CrossScreenWhiteNormComboBox.SelectedIndex = -1;
                    }
                    CrossScreenWhiteNormComboBox.SelectedIndex = targetIdx;
                }

                if (NormalizeHdrMonitorsToggle != null)
                {
                    NormalizeHdrMonitorsToggle.IsOn = settings.CrossScreenNormalizeHdrMonitors;
                }

                UpdateNormalizeHdrToggleEnabled(settings.CrossScreenSdrWhiteNormalizationMode != CrossScreenSdrWhiteNormalizationMode.None);

                int pickerScale = settings.ColorPickerMagnifierScale;
                if (ColorPickerScaleValueText != null)
                {
                    ColorPickerScaleValueText.Text = FormatColorPickerScaleLabel(pickerScale);
                }
                if (ColorPickerScaleSlider != null && (int)Math.Round(ColorPickerScaleSlider.Value) != pickerScale)
                {
                    ColorPickerScaleSlider.Value = pickerScale;
                }
            }
            finally
            {
                _isUpdatingConfigUi = false;
            }
        }

        private static string FormatColorPickerScaleLabel(int scale)
        {
            return scale == AppUserSettings.DefaultColorPickerMagnifierScale
                ? $"{scale}×（默认）"
                : $"{scale}×";
        }

        private void ColorPickerScaleSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            int scale = AppUserSettings.ClampColorPickerMagnifierScale((int)Math.Round(e.NewValue));
            if (ColorPickerScaleValueText != null)
            {
                ColorPickerScaleValueText.Text = FormatColorPickerScaleLabel(scale);
            }
            if (_isUpdatingConfigUi || !_isLoaded) return;
            _store.UpdateColorPickerMagnifierScale(scale);
        }

        private void UpdateNormalizeHdrToggleEnabled(bool enabled)
        {
            if (NormalizeHdrMonitorsToggle != null)
            {
                NormalizeHdrMonitorsToggle.IsEnabled = enabled;
            }
            if (NormalizeHdrMonitorsCard != null)
            {
                NormalizeHdrMonitorsCard.Opacity = enabled ? 1.0 : 0.55;
            }
        }

        private void ClipboardUltraHdrJpgToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingConfigUi || !_isLoaded) return;
            _store.UpdateClipboardIncludeUltraHdrJpeg(ClipboardUltraHdrJpgToggle.IsOn);
        }

        private void CrossScreenWhiteNormComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingConfigUi || !_isLoaded || CrossScreenWhiteNormComboBox == null) return;
            if (CrossScreenWhiteNormComboBox.SelectedItem is ComboBoxItem item)
            {
                var mode = AppUserSettings.ParseNormalizationMode(item.Tag?.ToString());
                UpdateNormalizeHdrToggleEnabled(mode != CrossScreenSdrWhiteNormalizationMode.None);
                _store.UpdateCrossScreenSdrWhiteNormalization(mode);
            }
        }

        private void NormalizeHdrMonitorsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingConfigUi || !_isLoaded || NormalizeHdrMonitorsToggle == null) return;
            _store.UpdateCrossScreenNormalizeHdrMonitors(NormalizeHdrMonitorsToggle.IsOn);
        }

        private void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                _ = ShowConfirmResetAsync(
                    PendingResetKind.SettingsOnly,
                    "重置设置项？",
                    "将本设置中所有设置项重置为默认值");
            });
        }

        private void ResetAnnotationsButton_Click(object sender, RoutedEventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                _ = ShowConfirmResetAsync(
                    PendingResetKind.StatusOnly,
                    "重置标注设置？",
                    "将所有标注工具参数记忆重置为默认值");
            });
        }

        private void ResetAllButton_Click(object sender, RoutedEventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                _ = ShowConfirmResetAsync(
                    PendingResetKind.All,
                    "重置全部配置？",
                    "将本设置中所有设置项、标注参数全部重置为默认值");
            });
        }

        private async Task ShowConfirmResetAsync(PendingResetKind kind, string title, string message)
        {
            if (_activeDialog != null || !_isLoaded || this.XamlRoot == null)
                return;

            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                PrimaryButtonText = "确定重置",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot,
                RequestedTheme = this.ActualTheme
            };
            SettingsHotkeysPage.AttachSystemDialogOpeningTransition(dialog);

            _activeDialog = dialog;
            ContentDialogResult result = ContentDialogResult.None;
            try
            {
                result = await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"打开重置确认弹窗失败: {ex.Message}");
            }
            finally
            {
                _activeDialog = null;
            }

            if (result != ContentDialogResult.Primary || !_isLoaded)
                return;

            switch (kind)
            {
                case PendingResetKind.SettingsOnly:
                    _store.ResetSettingsOnly();
                    ShowConfigFeedback("已重置设置项为默认值。");
                    break;
                case PendingResetKind.StatusOnly:
                    _store.ResetStatusOnly();
                    ShowConfigFeedback("已重置所有标注工具参数为默认值。");
                    break;
                case PendingResetKind.All:
                    _store.ResetAll();
                    ShowConfigFeedback("已重置全部设置与标注参数为默认值。");
                    break;
            }
        }

        private void ShowConfigFeedback(string message)
        {
            ConfigFeedbackText.Text = message;
            ConfigFeedbackBanner.Visibility = Visibility.Visible;
        }

        private void OpenSettingsFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = _store.FilePath;
                if (File.Exists(path))
                {
                    Process.Start("explorer.exe", $"/select,\"{path}\"");
                }
                else
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                        Process.Start("explorer.exe", $"\"{dir}\"");
                    }
                }
            }
            catch (Exception ex)
            {
                ShowConfigFeedback($"打开目录失败：{ex.Message}");
            }
        }
    }
}

using MicroWinUI.Capture;
using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Shapes;

namespace MicroWinUI.Settings
{
    /// <summary>
    /// Windows 11 Fluent Design 2 风格设置页面（全局快捷键 / 配置 / 关于 + 快捷键录制弹窗）
    /// </summary>
    public sealed partial class SettingsPage : Page
    {
        private enum PendingResetKind
        {
            None,
            SettingsOnly,
            StatusOnly,
            All
        }

        private readonly AppSettingsStore _store;
        private readonly GlobalHotkeyManager _hotkeyManager;
        private readonly HotkeyCaptureMessageFilter _captureFilter;

        private bool _isLoaded;
        private bool _isUpdatingConfigUi;
        private bool _isCaptureFilterAttached;
        private bool _isDialogOpen;
        private HotkeyAction _editingAction;
        private HotkeyBinding _draftBinding;
        private HotkeyConflictInfo _draftConflict = HotkeyConflictInfo.Ok();
        private PendingResetKind _pendingReset = PendingResetKind.None;
        private Storyboard _navTransitionStoryboard;
        private string _currentNavTag = "Hotkeys";
        private bool _hasInitializedNavSelection;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public SettingsPage(GlobalHotkeyManager hotkeyManager)
        {
            _store = AppSettingsStore.Instance;
            _hotkeyManager = hotkeyManager;
            _captureFilter = new HotkeyCaptureMessageFilter(this);

            this.InitializeComponent();
            SettingsPathText.Text = _store.FilePath;
            MainNavView.SelectedItem = HotkeysNavItem;

            this.Loaded += SettingsPage_Loaded;
            this.Unloaded += SettingsPage_Unloaded;
            this.ActualThemeChanged += (s, e) => ApplyDynamicThemeColors();
        }

        private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            _store.SettingsChanged += Store_SettingsChanged;
            if (_hotkeyManager != null)
            {
                _hotkeyManager.RegistrationStatusesChanged += HotkeyManager_RegistrationStatusesChanged;
            }
            ApplyDynamicThemeColors();
            ApplyNavigationPaneChrome();
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if (_isLoaded) ApplyNavigationPaneChrome();
            });
            RefreshConfigToggles();
            RefreshHotkeyCards();
        }

        private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            _store.SettingsChanged -= Store_SettingsChanged;
            if (_hotkeyManager != null)
            {
                _hotkeyManager.RegistrationStatusesChanged -= HotkeyManager_RegistrationStatusesChanged;
            }
            CloseHotkeyDialog(cancelOnly: true);
        }

        public void CancelCaptureIfActive()
        {
            if (_isDialogOpen)
            {
                CloseHotkeyDialog(cancelOnly: true);
            }
        }

        private void Store_SettingsChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_isLoaded)
                {
                    RefreshConfigToggles();
                    RefreshHotkeyCards();
                }
            });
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
            }
            finally
            {
                _isUpdatingConfigUi = false;
            }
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

        private void HotkeyManager_RegistrationStatusesChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_isLoaded) RefreshHotkeyCards();
            });
        }

        private void MainNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            string tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString() ?? "Hotkeys";
            HotkeysSection.Visibility = tag == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
            ConfigSection.Visibility = tag == "Config" ? Visibility.Visible : Visibility.Collapsed;
            AboutSection.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;

            if (tag == "Config" && _isLoaded)
            {
                RefreshConfigToggles();
            }

            ContentScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);

            if (_hasInitializedNavSelection && !string.Equals(tag, _currentNavTag, StringComparison.Ordinal))
            {
                StackPanel targetPanel;
                TranslateTransform targetTranslate;
                if (tag == "Config")
                {
                    targetPanel = ConfigSection;
                    targetTranslate = ConfigSectionTranslate;
                }
                else if (tag == "About")
                {
                    targetPanel = AboutSection;
                    targetTranslate = AboutSectionTranslate;
                }
                else
                {
                    targetPanel = HotkeysSection;
                    targetTranslate = HotkeysSectionTranslate;
                }
                PlaySectionEntranceAnimation(targetPanel, targetTranslate);
            }

            _currentNavTag = tag;
            _hasInitializedNavSelection = true;
        }

        private void PlaySectionEntranceAnimation(UIElement targetElement, TranslateTransform translate)
        {
            if (targetElement == null || translate == null) return;

            try
            {
                _navTransitionStoryboard?.Stop();
                _navTransitionStoryboard = null;

                targetElement.Opacity = 0.0;
                translate.Y = 28.0;

                var sb = new Storyboard();

                var moveAnim = new DoubleAnimation
                {
                    From = 28.0,
                    To = 0.0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                    EasingFunction = new ExponentialEase
                    {
                        EasingMode = EasingMode.EaseOut,
                        Exponent = 5.0
                    }
                };
                Storyboard.SetTarget(moveAnim, translate);
                Storyboard.SetTargetProperty(moveAnim, "Y");
                sb.Children.Add(moveAnim);

                var fadeAnim = new DoubleAnimation
                {
                    From = 0.0,
                    To = 1.0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseOut
                    }
                };
                Storyboard.SetTarget(fadeAnim, targetElement);
                Storyboard.SetTargetProperty(fadeAnim, "Opacity");
                sb.Children.Add(fadeAnim);

                _navTransitionStoryboard = sb;
                sb.Begin();
            }
            catch
            {
                targetElement.Opacity = 1.0;
                translate.Y = 0.0;
            }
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

            // 顶部信息提示栏配色
            HotkeysInfoBanner.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 29, 43, 54) : Color.FromArgb(255, 238, 245, 252));
            HotkeysInfoBanner.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 48, 69, 86) : Color.FromArgb(255, 196, 220, 242));
            HotkeysInfoIcon.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 0, 95, 184));

            // 弹窗卡片与预览槽配色（还原 Windows 11 / PowerToys Fluent 2 深浅主题）
            var dialogBg = new SolidColorBrush(dark ? Color.FromArgb(255, 44, 44, 44) : Color.FromArgb(255, 249, 249, 249));
            var dialogBorder = new SolidColorBrush(dark ? Color.FromArgb(255, 68, 68, 68) : Color.FromArgb(255, 218, 218, 218));
            HotkeyDialogCard.Background = dialogBg;
            HotkeyDialogCard.BorderBrush = dialogBorder;
            ConfirmResetCard.Background = dialogBg;
            ConfirmResetCard.BorderBrush = dialogBorder;

            DialogPreviewSlot.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 36, 36, 36) : Color.FromArgb(255, 239, 239, 239));
            DialogPreviewSlot.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 58, 58, 58) : Color.FromArgb(255, 224, 224, 224));

            // 冲突警告栏配色（还原参考图 3）
            DialogConflictBanner.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 67, 53, 25) : Color.FromArgb(255, 255, 244, 206));
            DialogConflictBanner.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 118, 92, 34) : Color.FromArgb(255, 230, 198, 112));
            DialogConflictEllipse.Fill = new SolidColorBrush(dark ? Color.FromArgb(255, 252, 225, 0) : Color.FromArgb(255, 157, 93, 0));
            DialogConflictBang.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 26, 22, 8) : Colors.White);
            DialogConflictText.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 245, 245, 245) : Color.FromArgb(255, 50, 49, 48));

            // 配置操作反馈栏
            ConfigFeedbackBanner.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 32, 54, 34) : Color.FromArgb(255, 223, 246, 221));
            ConfigFeedbackBanner.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 58, 98, 62) : Color.FromArgb(255, 175, 219, 171));
            ConfigFeedbackIcon.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 108, 203, 95) : Color.FromArgb(255, 15, 123, 15));

            ApplyNavigationPaneChrome();
            RefreshHotkeyCards();
            if (_isDialogOpen)
            {
                RefreshDialogPreview();
            }
        }

        private void ApplyNavigationPaneChrome()
        {
            if (MainNavView == null) return;
            var transparent = new SolidColorBrush(Colors.Transparent);
            var zero = new Thickness(0);

            void ClearElementShadowTree(DependencyObject node)
            {
                if (node == null) return;
                if (node is UIElement uie)
                {
                    try { uie.Shadow = null; } catch { }
                    try { uie.Translation = Vector3.Zero; } catch { }
                }
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    ClearElementShadowTree(VisualTreeHelper.GetChild(node, i));
                }
            }

            void WalkPane(DependencyObject root)
            {
                if (root == null) return;
                if (root is FrameworkElement fe)
                {
                    // 严禁修改 ContentGrid，完整保留右侧内容画布原本的 SunValley 底色、左上圆角与细描边
                    if (fe.Name == "RootSplitView" && fe is SplitView sv)
                    {
                        sv.PaneBackground = transparent;
                        sv.Background = transparent;
                        sv.BorderThickness = zero;
                    }
                    else if (fe.Name == "PaneRoot")
                    {
                        if (fe is Grid pg)
                        {
                            pg.Background = transparent;
                            pg.BorderBrush = transparent;
                            pg.BorderThickness = zero;
                        }
                        else if (fe is Border pb)
                        {
                            pb.Background = transparent;
                            pb.BorderBrush = transparent;
                            pb.BorderThickness = zero;
                        }
                        ClearElementShadowTree(fe);
                    }
                    else if (fe.Name == "PaneContentGrid" || fe.Name == "ShadowWrapper")
                    {
                        if (fe is Grid g)
                        {
                            g.Background = transparent;
                            g.BorderBrush = transparent;
                            g.BorderThickness = zero;
                        }
                        else if (fe is Border b)
                        {
                            b.Background = transparent;
                            b.BorderBrush = transparent;
                            b.BorderThickness = zero;
                        }
                        try { fe.Shadow = null; } catch { }
                        try { fe.Translation = Vector3.Zero; } catch { }
                    }
                    else if (fe.Name == "PaneBorder")
                    {
                        if (fe is Border border)
                        {
                            border.BorderBrush = transparent;
                            border.BorderThickness = zero;
                            border.Background = transparent;
                        }
                        fe.Visibility = Visibility.Collapsed;
                    }
                    else if (fe.Name == "MenuItemsHost" && fe is Windows.UI.Xaml.Controls.Control itemsHost)
                    {
                        // 从列表内部对称缩进，避免外层 Margin 把项宽撑出 OpenPaneLength 导致右侧圆角被裁剪
                        itemsHost.Padding = new Thickness(8, 8, 8, 8);
                    }
                }

                int count = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < count; i++)
                {
                    WalkPane(VisualTreeHelper.GetChild(root, i));
                }
            }

            try
            {
                WalkPane(MainNavView);
            }
            catch { }
        }

        private void RefreshHotkeyCards()
        {
            var settings = _store.GetSettingsSnapshot();

            var shotConflict = _hotkeyManager != null
                ? _hotkeyManager.GetStatus(HotkeyAction.Screenshot)
                : _store.EvaluateStaticConflict(HotkeyAction.Screenshot, settings.ScreenshotHotkey);
            RenderKeyCaps(ScreenshotKeyCapsPanel, settings.ScreenshotHotkey, shotConflict, large: false);
            ToolTipService.SetToolTip(
                ScreenshotHotkeyButton,
                shotConflict.HasConflict ? shotConflict.Message : "点击修改截图快捷键");

            var pinConflict = _hotkeyManager != null
                ? _hotkeyManager.GetStatus(HotkeyAction.Pin)
                : _store.EvaluateStaticConflict(HotkeyAction.Pin, settings.PinHotkey);
            RenderKeyCaps(PinKeyCapsPanel, settings.PinHotkey, pinConflict, large: false);
            ToolTipService.SetToolTip(
                PinHotkeyButton,
                pinConflict.HasConflict ? pinConflict.Message : "点击修改贴图快捷键");
        }

        private void RenderKeyCaps(StackPanel panel, HotkeyBinding binding, HotkeyConflictInfo conflict, bool large)
        {
            panel.Children.Clear();
            bool dark = IsDarkTheme();

            if (binding == null || binding.IsEmpty)
            {
                if (!large)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = "未设置",
                        FontSize = 12.5,
                        Foreground = new SolidColorBrush(dark ? Color.FromArgb(160, 255, 255, 255) : Color.FromArgb(160, 0, 0, 0)),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                return;
            }

            var tokens = binding.GetKeyCapTokens();
            bool isConflictStyle = !large && conflict != null && conflict.HasConflict;

            Color bgColor;
            Color borderColor;
            Color fgColor;
            double borderThick;

            if (isConflictStyle)
            {
                bgColor = dark ? Color.FromArgb(36, 252, 225, 0) : Color.FromArgb(30, 157, 93, 0);
                borderColor = dark ? Color.FromArgb(255, 252, 225, 0) : Color.FromArgb(255, 157, 93, 0);
                fgColor = dark ? Color.FromArgb(255, 252, 225, 0) : Color.FromArgb(255, 138, 79, 0);
                borderThick = 1.5;
            }
            else
            {
                bgColor = dark ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 0, 95, 184);
                borderColor = bgColor;
                fgColor = dark ? Color.FromArgb(255, 0, 26, 38) : Colors.White;
                borderThick = 0;
            }

            var bgBrush = new SolidColorBrush(bgColor);
            var borderBrush = new SolidColorBrush(borderColor);
            var fgBrush = new SolidColorBrush(fgColor);

            double minW = large ? 46 : 30;
            double height = large ? 42 : 28;
            double padX = large ? 12 : 8;
            double corner = large ? 6 : 4;
            double fontSize = large ? 14 : 12;

            for (int i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                UIElement inner;
                if (tok.Kind == KeyCapKind.WindowsLogo)
                {
                    double sq = large ? 6 : 4.5;
                    double gap = large ? 2 : 1.5;
                    var g = new Grid { HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    g.RowSpacing = gap;
                    g.ColumnSpacing = gap;
                    for (int r = 0; r < 2; r++)
                    {
                        for (int c = 0; c < 2; c++)
                        {
                            var rect = new Rectangle { Width = sq, Height = sq, Fill = fgBrush };
                            Grid.SetRow(rect, r);
                            Grid.SetColumn(rect, c);
                            g.Children.Add(rect);
                        }
                    }
                    inner = g;
                }
                else if (tok.Kind == KeyCapKind.ShiftArrow)
                {
                    inner = new FontIcon
                    {
                        Glyph = "\uE752",
                        FontSize = large ? 15 : 11,
                        Foreground = fgBrush,
                        HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }
                else
                {
                    inner = new TextBlock
                    {
                        Text = tok.Label,
                        FontSize = fontSize,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = fgBrush,
                        HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }

                var cap = new Border
                {
                    MinWidth = minW,
                    Height = height,
                    Padding = new Thickness(padX, 0, padX, 0),
                    CornerRadius = new CornerRadius(corner),
                    Background = bgBrush,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(borderThick),
                    Child = inner
                };
                panel.Children.Add(cap);
            }
        }

        private void ScreenshotHotkeyButton_Click(object sender, RoutedEventArgs e)
        {
            OpenHotkeyDialog(HotkeyAction.Screenshot);
        }

        private void PinHotkeyButton_Click(object sender, RoutedEventArgs e)
        {
            OpenHotkeyDialog(HotkeyAction.Pin);
        }

        private void OpenHotkeyDialog(HotkeyAction action)
        {
            _editingAction = action;
            var settings = _store.GetSettingsSnapshot();
            _draftBinding = (action == HotkeyAction.Screenshot ? settings.ScreenshotHotkey : settings.PinHotkey).Clone();
            DialogTargetNameText.Text = action == HotkeyAction.Screenshot ? "截图快捷键" : "贴图快捷键";

            _isDialogOpen = true;
            _hotkeyManager?.Suspend();
            AttachCaptureFilter();

            HotkeyDialogOverlay.Visibility = Visibility.Visible;
            EvaluateDraftConflictAndRefresh();
        }

        private void CloseHotkeyDialog(bool cancelOnly)
        {
            if (!_isDialogOpen) return;
            _isDialogOpen = false;
            HotkeyDialogOverlay.Visibility = Visibility.Collapsed;
            DetachCaptureFilter();

            if (!cancelOnly)
            {
                _store.UpdateHotkey(_editingAction, _draftBinding);
            }

            _hotkeyManager?.Resume();
            RefreshHotkeyCards();
        }

        private void EvaluateDraftConflictAndRefresh()
        {
            var settings = _store.GetSettingsSnapshot();
            if (_draftBinding == null || _draftBinding.IsEmpty)
            {
                _draftConflict = HotkeyConflictInfo.Ok();
            }
            else if (_hotkeyManager != null)
            {
                _draftConflict = _hotkeyManager.ProbeCandidateConflict(_editingAction, _draftBinding, settings);
            }
            else
            {
                _draftConflict = _store.EvaluateStaticConflict(_editingAction, _draftBinding);
            }

            RefreshDialogPreview();
        }

        private void RefreshDialogPreview()
        {
            bool empty = _draftBinding == null || _draftBinding.IsEmpty;
            bool hasAnyToken = _draftBinding != null && (_draftBinding.HasModifier || !_draftBinding.IsEmpty);
            DialogEmptyHintText.Visibility = hasAnyToken ? Visibility.Collapsed : Visibility.Visible;

            RenderKeyCaps(DialogKeyCapsPanel, _draftBinding, null, large: true);

            if (_draftConflict != null && _draftConflict.HasConflict)
            {
                DialogConflictText.Text = _draftConflict.Message;
                DialogConflictBanner.Visibility = Visibility.Visible;
            }
            else
            {
                DialogConflictBanner.Visibility = Visibility.Collapsed;
            }

            // 允许保存：清空（用于解除绑定）或合法组合（即使与系统冲突也对齐 PowerToys 允许保存并在主卡片标黄）
            DialogSaveButton.IsEnabled = empty || (_draftBinding != null && _draftBinding.IsValidCombination);
        }

        private void RenderModifierOnlyPreview(bool win, bool ctrl, bool alt, bool shift)
        {
            var temp = new HotkeyBinding
            {
                Win = win,
                Ctrl = ctrl,
                Alt = alt,
                Shift = shift,
                Key = string.Empty
            };
            DialogEmptyHintText.Visibility = temp.HasModifier ? Visibility.Collapsed : Visibility.Visible;
            RenderKeyCaps(DialogKeyCapsPanel, temp, null, large: true);
            DialogConflictText.Text = "请继续按下主键以完成组合键设置。";
            DialogConflictBanner.Visibility = temp.HasModifier ? Visibility.Visible : Visibility.Collapsed;
            DialogSaveButton.IsEnabled = false;
        }

        private void HandleCapturedKeyDown(int vk)
        {
            if (!_isDialogOpen) return;

            bool win = (GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0;
            bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;

            if (vk == 0x1B && !win && !ctrl && !alt && !shift)
            {
                CloseHotkeyDialog(cancelOnly: true);
                return;
            }

            if (HotkeyBinding.IsModifierVirtualKey(vk))
            {
                RenderModifierOnlyPreview(win, ctrl, alt, shift);
                return;
            }

            string keyName = HotkeyBinding.VirtualKeyToKeyName(vk);
            if (string.IsNullOrEmpty(keyName))
            {
                return;
            }

            _draftBinding = HotkeyBinding.FromKeys(win, ctrl, alt, shift, vk);
            EvaluateDraftConflictAndRefresh();
        }

        private void DialogResetButton_Click(object sender, RoutedEventArgs e)
        {
            _draftBinding = _editingAction == HotkeyAction.Screenshot
                ? HotkeyBinding.CreateDefaultScreenshot()
                : HotkeyBinding.CreateDefaultPin();
            EvaluateDraftConflictAndRefresh();
        }

        private void DialogClearButton_Click(object sender, RoutedEventArgs e)
        {
            _draftBinding = HotkeyBinding.CreateEmpty();
            EvaluateDraftConflictAndRefresh();
        }

        private void DialogSaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (!DialogSaveButton.IsEnabled) return;
            CloseHotkeyDialog(cancelOnly: false);
        }

        private void DialogCancelButton_Click(object sender, RoutedEventArgs e)
        {
            CloseHotkeyDialog(cancelOnly: true);
        }

        private void AttachCaptureFilter()
        {
            if (!_isCaptureFilterAttached)
            {
                _isCaptureFilterAttached = true;
                System.Windows.Forms.Application.AddMessageFilter(_captureFilter);
            }
        }

        private void DetachCaptureFilter()
        {
            if (_isCaptureFilterAttached)
            {
                _isCaptureFilterAttached = false;
                try { System.Windows.Forms.Application.RemoveMessageFilter(_captureFilter); } catch { }
            }
        }

        private sealed class HotkeyCaptureMessageFilter : IMessageFilter
        {
            private const int WM_KEYDOWN = 0x0100;
            private const int WM_SYSKEYDOWN = 0x0104;
            private const int WM_KEYUP = 0x0101;
            private const int WM_SYSKEYUP = 0x0105;

            private readonly SettingsPage _owner;

            public HotkeyCaptureMessageFilter(SettingsPage owner) => _owner = owner;

            public bool PreFilterMessage(ref Message m)
            {
                if (!_owner._isDialogOpen) return false;

                if (m.Msg == WM_KEYDOWN || m.Msg == WM_SYSKEYDOWN)
                {
                    int vk = m.WParam.ToInt32();
                    _owner.HandleCapturedKeyDown(vk);
                    return true;
                }
                if (m.Msg == WM_SYSKEYUP || m.Msg == WM_KEYUP)
                {
                    return true;
                }
                return false;
            }
        }

        #region 配置页重置操作

        private void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            ShowConfirmReset(
                PendingResetKind.SettingsOnly,
                "重置设置项？",
                "将本设置中所有设置项重置为默认值");
        }

        private void ResetAnnotationsButton_Click(object sender, RoutedEventArgs e)
        {
            ShowConfirmReset(
                PendingResetKind.StatusOnly,
                "重置标注设置？",
                "将所有标注工具参数记忆重置为默认值");
        }

        private void ResetAllButton_Click(object sender, RoutedEventArgs e)
        {
            ShowConfirmReset(
                PendingResetKind.All,
                "重置全部配置？",
                "将本设置中所有设置项、标注参数全部重置为默认值");
        }

        private void ShowConfirmReset(PendingResetKind kind, string title, string message)
        {
            _pendingReset = kind;
            ConfirmResetTitleText.Text = title;
            ConfirmResetMessageText.Text = message;
            ConfirmResetOverlay.Visibility = Visibility.Visible;
        }

        private void ConfirmResetCancelButton_Click(object sender, RoutedEventArgs e)
        {
            _pendingReset = PendingResetKind.None;
            ConfirmResetOverlay.Visibility = Visibility.Collapsed;
        }

        private void ConfirmResetOkButton_Click(object sender, RoutedEventArgs e)
        {
            var kind = _pendingReset;
            _pendingReset = PendingResetKind.None;
            ConfirmResetOverlay.Visibility = Visibility.Collapsed;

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
                    string dir = System.IO.Path.GetDirectoryName(path);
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

        #endregion
    }
}

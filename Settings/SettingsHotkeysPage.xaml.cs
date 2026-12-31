using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using Windows.UI.Xaml.Shapes;

namespace MicroWinUI.Settings
{
    /// <summary>
    /// 设置 - 全局快捷键子页面
    /// </summary>
    public sealed partial class SettingsHotkeysPage : Page
    {
        private readonly AppSettingsStore _store;
        private readonly HotkeyCaptureMessageFilter _captureFilter;
        private GlobalHotkeyManager _hotkeyManager;

        private bool _isLoaded;
        private bool _isCaptureFilterAttached;
        private bool _isDialogOpen;
        private HotkeyAction _editingAction;
        private HotkeyBinding _draftBinding;
        private HotkeyConflictInfo _draftConflict = HotkeyConflictInfo.Ok();
        private ContentDialog _activeHotkeyDialog;
        private bool _hotkeyDialogCancelledExternally;
        private Border _dialogPreviewSlot;
        private StackPanel _dialogKeyCapsPanel;
        private TextBlock _dialogEmptyHintText;
        private Border _dialogConflictBanner;
        private Ellipse _dialogConflictEllipse;
        private TextBlock _dialogConflictBang;
        private TextBlock _dialogConflictText;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public SettingsHotkeysPage()
        {
            _store = AppSettingsStore.Instance;
            _captureFilter = new HotkeyCaptureMessageFilter(this);

            this.InitializeComponent();
            this.Loaded += SettingsHotkeysPage_Loaded;
            this.Unloaded += SettingsHotkeysPage_Unloaded;
            this.ActualThemeChanged += (s, e) => ApplyDynamicThemeColors();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (_hotkeyManager != null && _isLoaded)
            {
                _hotkeyManager.RegistrationStatusesChanged -= HotkeyManager_RegistrationStatusesChanged;
            }
            _hotkeyManager = e.Parameter as GlobalHotkeyManager;
            if (_hotkeyManager != null && _isLoaded)
            {
                _hotkeyManager.RegistrationStatusesChanged += HotkeyManager_RegistrationStatusesChanged;
                RefreshHotkeyCards();
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            CancelCaptureIfActive();
            base.OnNavigatedFrom(e);
        }

        private void SettingsHotkeysPage_Loaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            _store.SettingsChanged += Store_SettingsChanged;
            if (_hotkeyManager != null)
            {
                _hotkeyManager.RegistrationStatusesChanged += HotkeyManager_RegistrationStatusesChanged;
            }
            ApplyDynamicThemeColors();
            RefreshHotkeyCards();
        }

        private void SettingsHotkeysPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            _store.SettingsChanged -= Store_SettingsChanged;
            if (_hotkeyManager != null)
            {
                _hotkeyManager.RegistrationStatusesChanged -= HotkeyManager_RegistrationStatusesChanged;
            }
            CancelCaptureIfActive();
        }

        public void CancelCaptureIfActive()
        {
            _hotkeyDialogCancelledExternally = true;
            _isDialogOpen = false;
            DetachCaptureFilter();
            try { _activeHotkeyDialog?.Hide(); } catch { }
            _hotkeyManager?.Resume();
        }

        private void Store_SettingsChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_isLoaded) RefreshHotkeyCards();
            });
        }

        private void HotkeyManager_RegistrationStatusesChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_isLoaded) RefreshHotkeyCards();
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

            HotkeysInfoBanner.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 29, 43, 54) : Color.FromArgb(255, 238, 245, 252));
            HotkeysInfoBanner.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 48, 69, 86) : Color.FromArgb(255, 196, 220, 242));
            HotkeysInfoIcon.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 0, 95, 184));

            if (_activeHotkeyDialog != null)
            {
                _activeHotkeyDialog.RequestedTheme = this.ActualTheme;
            }
            ApplyHotkeyDialogThemeColors();

            RefreshHotkeyCards();
            if (_isDialogOpen && _activeHotkeyDialog != null)
            {
                RefreshDialogPreview();
            }
        }

        private void ApplyHotkeyDialogThemeColors()
        {
            if (_activeHotkeyDialog == null) return;
            bool dark = IsDarkTheme();

            if (_dialogPreviewSlot != null)
            {
                _dialogPreviewSlot.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 36, 36, 36) : Color.FromArgb(255, 239, 239, 239));
                _dialogPreviewSlot.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 58, 58, 58) : Color.FromArgb(255, 224, 224, 224));
            }
            if (_dialogConflictBanner != null)
            {
                _dialogConflictBanner.Background = new SolidColorBrush(dark ? Color.FromArgb(255, 67, 53, 25) : Color.FromArgb(255, 255, 244, 206));
                _dialogConflictBanner.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 118, 92, 34) : Color.FromArgb(255, 230, 198, 112));
            }
            if (_dialogConflictEllipse != null)
            {
                _dialogConflictEllipse.Fill = new SolidColorBrush(dark ? Color.FromArgb(255, 252, 225, 0) : Color.FromArgb(255, 157, 93, 0));
            }
            if (_dialogConflictBang != null)
            {
                _dialogConflictBang.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 26, 22, 8) : Colors.White);
            }
            if (_dialogConflictText != null)
            {
                _dialogConflictText.Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 245, 245, 245) : Color.FromArgb(255, 50, 49, 48));
            }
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

            Brush conflictBgBrush = null;
            Brush conflictBorderBrush = null;
            Brush conflictFgBrush = null;
            Style accentButtonStyle = null;

            if (isConflictStyle)
            {
                conflictBgBrush = new SolidColorBrush(dark ? Color.FromArgb(36, 252, 225, 0) : Color.FromArgb(30, 157, 93, 0));
                conflictBorderBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 252, 225, 0) : Color.FromArgb(255, 157, 93, 0));
                conflictFgBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 252, 225, 0) : Color.FromArgb(255, 138, 79, 0));
            }
            else if (Windows.UI.Xaml.Application.Current?.Resources != null &&
                     Windows.UI.Xaml.Application.Current.Resources.TryGetValue("AccentButtonStyle", out var styleObj) &&
                     styleObj is Style resolvedStyle)
            {
                accentButtonStyle = resolvedStyle;
            }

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
                    double total = sq * 2 + gap;
                    var group = new GeometryGroup();
                    for (int r = 0; r < 2; r++)
                    {
                        for (int c = 0; c < 2; c++)
                        {
                            group.Children.Add(new RectangleGeometry
                            {
                                Rect = new Windows.Foundation.Rect(c * (sq + gap), r * (sq + gap), sq, sq)
                            });
                        }
                    }

                    var pathIcon = new PathIcon
                    {
                        Data = group,
                        Width = total,
                        Height = total,
                        HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    if (isConflictStyle)
                    {
                        pathIcon.Foreground = conflictFgBrush;
                    }
                    inner = pathIcon;
                }
                else if (tok.Kind == KeyCapKind.ShiftArrow)
                {
                    var fontIcon = new FontIcon
                    {
                        Glyph = "\uE752",
                        FontSize = large ? 15 : 11,
                        HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    if (isConflictStyle)
                    {
                        fontIcon.Foreground = conflictFgBrush;
                    }
                    inner = fontIcon;
                }
                else
                {
                    var textBlock = new TextBlock
                    {
                        Text = tok.Label,
                        FontSize = fontSize,
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    if (isConflictStyle)
                    {
                        textBlock.Foreground = conflictFgBrush;
                    }
                    inner = textBlock;
                }

                if (isConflictStyle)
                {
                    var cap = new Border
                    {
                        MinWidth = minW,
                        Height = height,
                        Padding = new Thickness(padX, 0, padX, 0),
                        CornerRadius = new CornerRadius(corner),
                        Background = conflictBgBrush,
                        BorderBrush = conflictBorderBrush,
                        BorderThickness = new Thickness(1.5),
                        Child = inner
                    };
                    panel.Children.Add(cap);
                }
                else
                {
                    var capButton = new Windows.UI.Xaml.Controls.Button
                    {
                        Style = accentButtonStyle,
                        IsHitTestVisible = false,
                        IsTabStop = false,
                        AllowFocusOnInteraction = false,
                        MinWidth = minW,
                        MinHeight = 0,
                        Height = height,
                        Padding = new Thickness(padX, 0, padX, 0),
                        CornerRadius = new CornerRadius(corner),
                        HorizontalContentAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Content = inner
                    };
                    panel.Children.Add(capButton);
                }
            }
        }

        internal static void AttachSystemDialogOpeningTransition(ContentDialog dialog)
        {
            if (dialog == null) return;
            bool played = false;
            dialog.Loaded += (s, e) =>
            {
                if (played) return;
                played = true;
                try
                {
                    VisualStateManager.GoToState(dialog, "DialogHidden", false);
                    VisualStateManager.GoToState(dialog, "DialogShowingWithoutSmokeLayer", true);
                }
                catch { }
            };
        }

        private void ScreenshotHotkeyButton_Click(object sender, RoutedEventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { _ = OpenHotkeyDialogAsync(HotkeyAction.Screenshot); });
        }

        private void PinHotkeyButton_Click(object sender, RoutedEventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { _ = OpenHotkeyDialogAsync(HotkeyAction.Pin); });
        }

        private async Task OpenHotkeyDialogAsync(HotkeyAction action)
        {
            if (_activeHotkeyDialog != null || !_isLoaded || this.XamlRoot == null)
                return;

            _editingAction = action;
            var settings = _store.GetSettingsSnapshot();
            _draftBinding = (action == HotkeyAction.Screenshot ? settings.ScreenshotHotkey : settings.PinHotkey).Clone();
            _hotkeyDialogCancelledExternally = false;
            string targetLabel = action == HotkeyAction.Screenshot ? "截图快捷键" : "贴图快捷键";

            var secondaryBrush = Windows.UI.Xaml.Application.Current?.Resources != null &&
                Windows.UI.Xaml.Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var sbObj) &&
                sbObj is Brush sbBrush
                    ? sbBrush
                    : new SolidColorBrush(IsDarkTheme() ? Color.FromArgb(197, 255, 255, 255) : Color.FromArgb(158, 0, 0, 0));

            var contentRoot = new StackPanel
            {
                Width = 392,
                Spacing = 16
            };

            contentRoot.Children.Add(new TextBlock
            {
                Text = $"正在设置「{targetLabel}」。快捷方式应以 Windows 键、Ctrl、Alt 或 Shift 开头。",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = secondaryBrush
            });

            _dialogKeyCapsPanel = new StackPanel
            {
                Orientation = Windows.UI.Xaml.Controls.Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _dialogEmptyHintText = new TextBlock
            {
                Text = "按下组合键以设置，或点击保存以清除",
                FontSize = 13,
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Foreground = secondaryBrush
            };
            var previewGrid = new Grid();
            previewGrid.Children.Add(_dialogKeyCapsPanel);
            previewGrid.Children.Add(_dialogEmptyHintText);

            _dialogPreviewSlot = new Border
            {
                Height = 88,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 0, 16, 0),
                Child = previewGrid
            };
            contentRoot.Children.Add(_dialogPreviewSlot);

            var resetBtn = new Windows.UI.Xaml.Controls.Button
            {
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 4, 8, 4),
                Content = new StackPanel
                {
                    Orientation = Windows.UI.Xaml.Controls.Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE72C", FontSize = 12, Foreground = secondaryBrush },
                        new TextBlock { Text = "重置", FontSize = 12.5, Foreground = secondaryBrush }
                    }
                }
            };
            resetBtn.Click += (s, e) =>
            {
                _draftBinding = _editingAction == HotkeyAction.Screenshot
                    ? HotkeyBinding.CreateDefaultScreenshot()
                    : HotkeyBinding.CreateDefaultPin();
                EvaluateDraftConflictAndRefresh();
            };

            var clearBtn = new Windows.UI.Xaml.Controls.Button
            {
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 4, 8, 4),
                Content = new StackPanel
                {
                    Orientation = Windows.UI.Xaml.Controls.Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE711", FontSize = 12, Foreground = secondaryBrush },
                        new TextBlock { Text = "清除", FontSize = 12.5, Foreground = secondaryBrush }
                    }
                }
            };
            clearBtn.Click += (s, e) =>
            {
                _draftBinding = HotkeyBinding.CreateEmpty();
                EvaluateDraftConflictAndRefresh();
            };

            var actionRow = new StackPanel
            {
                Orientation = Windows.UI.Xaml.Controls.Orientation.Horizontal,
                Spacing = 24,
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center
            };
            actionRow.Children.Add(resetBtn);
            actionRow.Children.Add(clearBtn);
            contentRoot.Children.Add(actionRow);

            _dialogConflictEllipse = new Ellipse { Width = 16, Height = 16 };
            _dialogConflictBang = new TextBlock
            {
                Text = "!",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            };
            var bangHost = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            bangHost.Children.Add(_dialogConflictEllipse);
            bangHost.Children.Add(_dialogConflictBang);
            Grid.SetColumn(bangHost, 0);

            _dialogConflictText = new TextBlock
            {
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_dialogConflictText, 1);

            var conflictGrid = new Grid { ColumnSpacing = 10 };
            conflictGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            conflictGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            conflictGrid.Children.Add(bangHost);
            conflictGrid.Children.Add(_dialogConflictText);

            _dialogConflictBanner = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Visibility = Visibility.Collapsed,
                Child = conflictGrid
            };
            contentRoot.Children.Add(_dialogConflictBanner);

            var dialog = new ContentDialog
            {
                Title = "激活快捷键",
                Content = contentRoot,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot,
                RequestedTheme = this.ActualTheme
            };
            AttachSystemDialogOpeningTransition(dialog);
            dialog.Closing += (s, e) =>
            {
                _isDialogOpen = false;
                DetachCaptureFilter();
            };

            _activeHotkeyDialog = dialog;
            _isDialogOpen = true;
            ApplyHotkeyDialogThemeColors();
            EvaluateDraftConflictAndRefresh();

            _hotkeyManager?.Suspend();
            AttachCaptureFilter();

            ContentDialogResult result = ContentDialogResult.None;
            try
            {
                result = await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"打开快捷键弹窗失败: {ex.Message}");
            }
            finally
            {
                _isDialogOpen = false;
                DetachCaptureFilter();
                _activeHotkeyDialog = null;
                _dialogPreviewSlot = null;
                _dialogKeyCapsPanel = null;
                _dialogEmptyHintText = null;
                _dialogConflictBanner = null;
                _dialogConflictEllipse = null;
                _dialogConflictBang = null;
                _dialogConflictText = null;
            }

            if (result == ContentDialogResult.Primary && !_hotkeyDialogCancelledExternally)
            {
                _store.UpdateHotkey(_editingAction, _draftBinding);
            }

            _hotkeyManager?.Resume();
            if (_isLoaded)
            {
                RefreshHotkeyCards();
            }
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
            if (_activeHotkeyDialog == null || _dialogKeyCapsPanel == null || _dialogEmptyHintText == null || _dialogConflictBanner == null || _dialogConflictText == null)
                return;

            bool empty = _draftBinding == null || _draftBinding.IsEmpty;
            bool hasAnyToken = _draftBinding != null && (_draftBinding.HasModifier || !_draftBinding.IsEmpty);
            _dialogEmptyHintText.Visibility = hasAnyToken ? Visibility.Collapsed : Visibility.Visible;

            RenderKeyCaps(_dialogKeyCapsPanel, _draftBinding, null, large: true);

            if (_draftConflict != null && _draftConflict.HasConflict)
            {
                _dialogConflictText.Text = _draftConflict.Message;
                _dialogConflictBanner.Visibility = Visibility.Visible;
            }
            else
            {
                _dialogConflictBanner.Visibility = Visibility.Collapsed;
            }

            _activeHotkeyDialog.IsPrimaryButtonEnabled = empty || (_draftBinding != null && _draftBinding.IsValidCombination);
        }

        private void RenderModifierOnlyPreview(bool win, bool ctrl, bool alt, bool shift)
        {
            if (_activeHotkeyDialog == null || _dialogKeyCapsPanel == null || _dialogEmptyHintText == null || _dialogConflictBanner == null || _dialogConflictText == null)
                return;

            var temp = new HotkeyBinding
            {
                Win = win,
                Ctrl = ctrl,
                Alt = alt,
                Shift = shift,
                Key = string.Empty
            };
            _dialogEmptyHintText.Visibility = temp.HasModifier ? Visibility.Collapsed : Visibility.Visible;
            RenderKeyCaps(_dialogKeyCapsPanel, temp, null, large: true);
            _dialogConflictText.Text = "请继续按下主键以完成组合键设置。";
            _dialogConflictBanner.Visibility = temp.HasModifier ? Visibility.Visible : Visibility.Collapsed;
            _activeHotkeyDialog.IsPrimaryButtonEnabled = false;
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
                _hotkeyDialogCancelledExternally = true;
                _isDialogOpen = false;
                DetachCaptureFilter();
                try { _activeHotkeyDialog?.Hide(); } catch { }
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

            private readonly SettingsHotkeysPage _owner;

            public HotkeyCaptureMessageFilter(SettingsHotkeysPage owner) => _owner = owner;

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
    }
}

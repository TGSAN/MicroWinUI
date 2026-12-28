using MicroWinUI.Rendering;
using System;
using System.Diagnostics;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace MicroWinUI
{
    /// <summary>
    /// 独立图片编辑器与跨屏截图工具栏共享的预设色板 + 无填充/无描边 + 自定义颜色（内嵌 UWP ColorPicker Flyout）构建与高亮辅助类
    /// </summary>
    public static class ColorSwatchPanelHelper
    {
        public const string CustomColorButtonTag = "__CustomColor__";
        public const string NoneColorButtonTag = "__NoneColor__";

        private static Brush ResolveAccentBrush(FrameworkElement contextElement = null)
        {
            try
            {
                if (contextElement?.Resources != null &&
                    contextElement.Resources.TryGetValue("SystemControlHighlightAccentBrush", out object localRes) &&
                    localRes is Brush localBrush)
                    return localBrush;

                if (Application.Current?.Resources != null &&
                    Application.Current.Resources.TryGetValue("SystemControlHighlightAccentBrush", out object appRes) &&
                    appRes is Brush appBrush)
                    return appBrush;
            }
            catch { }

            return new SolidColorBrush(Color.FromArgb(255, 0, 120, 215));
        }

        public static void RefreshHighlight(StackPanel panel, Color cur, bool isNone = false)
        {
            if (panel == null) return;
            Brush accentBrush = null;
            Brush normalBrush = null;
            bool matchedPreset = false;
            Button customBtn = null;
            Button noneBtn = null;

            foreach (var child in panel.Children)
            {
                if (child is Button btn)
                {
                    if (btn.Tag is Color swColor)
                    {
                        bool selected = !isNone && swColor.R == cur.R && swColor.G == cur.G && swColor.B == cur.B;
                        if (selected) matchedPreset = true;
                        double targetThickness = selected ? 2.5 : 1.0;
                        if (Math.Abs(btn.BorderThickness.Left - targetThickness) > 0.01 ||
                            (selected && btn.BorderBrush == null))
                        {
                            btn.BorderThickness = new Thickness(targetThickness);
                            if (selected)
                            {
                                accentBrush ??= ResolveAccentBrush(panel);
                                btn.BorderBrush = accentBrush;
                            }
                            else
                            {
                                normalBrush ??= new SolidColorBrush(Color.FromArgb(140, 128, 128, 128));
                                btn.BorderBrush = normalBrush;
                            }
                        }
                    }
                    else if (btn.Tag is string tag)
                    {
                        if (tag == CustomColorButtonTag) customBtn = btn;
                        else if (tag == NoneColorButtonTag) noneBtn = btn;
                    }
                }
            }

            if (noneBtn != null)
            {
                double targetThickness = isNone ? 2.5 : 1.0;
                if (Math.Abs(noneBtn.BorderThickness.Left - targetThickness) > 0.01 ||
                    (isNone && noneBtn.BorderBrush == null))
                {
                    noneBtn.BorderThickness = new Thickness(targetThickness);
                    if (isNone)
                    {
                        accentBrush ??= ResolveAccentBrush(panel);
                        noneBtn.BorderBrush = accentBrush;
                    }
                    else
                    {
                        normalBrush ??= new SolidColorBrush(Color.FromArgb(140, 128, 128, 128));
                        noneBtn.BorderBrush = normalBrush;
                    }
                }
            }

            if (customBtn != null)
            {
                bool customSelected = !isNone && !matchedPreset;
                double targetThickness = customSelected ? 2.0 : 1.0;
                if (Math.Abs(customBtn.BorderThickness.Left - targetThickness) > 0.01 ||
                    (customSelected && customBtn.BorderBrush == null))
                {
                    customBtn.BorderThickness = new Thickness(targetThickness);
                    if (customSelected)
                    {
                        accentBrush ??= ResolveAccentBrush(panel);
                        customBtn.BorderBrush = accentBrush;
                    }
                    else
                    {
                        customBtn.ClearValue(Control.BorderBrushProperty);
                    }
                }
            }
        }

        public static void SetPanelEnabled(StackPanel panel, bool enabled)
        {
            if (panel == null) return;
            if (panel.IsHitTestVisible != enabled)
                panel.IsHitTestVisible = enabled;
            double targetOpacity = enabled ? 1.0 : 0.45;
            if (Math.Abs(panel.Opacity - targetOpacity) > 0.01)
                panel.Opacity = targetOpacity;

            foreach (var child in panel.Children)
            {
                if (child is Control ctrl && ctrl.IsEnabled != enabled)
                {
                    ctrl.IsEnabled = enabled;
                }
            }
        }

        public static void BuildColorSwatches(
            StackPanel panel,
            Func<Color> getter,
            Action<Color> setter,
            Func<bool> isUpdatingUi,
            bool constrainFlyoutToRootBounds = true,
            Action onFlyoutOpened = null,
            Action onFlyoutClosed = null,
            Action onPointerKeepArrow = null,
            Action<Flyout> onCustomFlyoutOpening = null,
            Action<Flyout> onCustomFlyoutOpened = null,
            Action<Flyout> onCustomFlyoutClosed = null,
            bool includeNoneOption = false,
            string noneTooltip = "无",
            Func<bool> isNoneGetter = null,
            Action onNoneSelected = null)
        {
            if (panel == null || getter == null || setter == null) return;
            panel.Children.Clear();

            Flyout customFlyout = null;
            bool isCustomFlyoutOpen = false;
            long lastClosedTimestamp = 0;

            if (includeNoneOption)
            {
                var noneContent = new Grid
                {
                    Width = 18,
                    Height = 18,
                    Background = new SolidColorBrush(Color.FromArgb(255, 245, 245, 245))
                };
                var slash = new Line
                {
                    X1 = 3,
                    Y1 = 15,
                    X2 = 15,
                    Y2 = 3,
                    Stroke = new SolidColorBrush(Color.FromArgb(255, 232, 17, 35)),
                    StrokeThickness = 2.0,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                noneContent.Children.Add(slash);

                var noneBtn = new Button
                {
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                    CornerRadius = new CornerRadius(11),
                    Background = new SolidColorBrush(Color.FromArgb(255, 245, 245, 245)),
                    Tag = NoneColorButtonTag,
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(140, 128, 128, 128)),
                    Content = noneContent
                };
                ToolTipService.SetToolTip(noneBtn, noneTooltip);
                noneBtn.Click += (s, e) =>
                {
                    if (isCustomFlyoutOpen && customFlyout != null)
                    {
                        customFlyout.Hide();
                    }
                    onNoneSelected?.Invoke();
                    RefreshHighlight(panel, getter(), isNone: true);
                };
                panel.Children.Add(noneBtn);
            }

            foreach (var swatch in ToolSettingsModel.PresetSwatchColors)
            {
                Color captured = swatch;
                var btn = new Button
                {
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                    CornerRadius = new CornerRadius(11),
                    Background = new SolidColorBrush(captured),
                    Tag = captured,
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(140, 128, 128, 128))
                };
                btn.Click += (s, e) =>
                {
                    if (isCustomFlyoutOpen && customFlyout != null)
                    {
                        customFlyout.Hide();
                    }
                    setter(captured);
                    RefreshHighlight(panel, getter(), isNone: false);
                };
                panel.Children.Add(btn);
            }

            // 更多自定义颜色按钮（内嵌 UWP ColorPicker Flyout）
            var customBtn = new Button
            {
                Width = 24,
                Height = 22,
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Tag = CustomColorButtonTag,
                Content = new FontIcon { Glyph = "\uE790", FontSize = 12 }
            };
            ToolTipService.SetToolTip(customBtn, "自定义颜色");

            var picker = new ColorPicker
            {
                ColorSpectrumShape = ColorSpectrumShape.Box,
                IsMoreButtonVisible = false,
                IsColorSliderVisible = true,
                IsColorChannelTextInputVisible = true,
                IsHexInputVisible = true,
                IsAlphaEnabled = false,
                Color = getter()
            };
            if (onPointerKeepArrow != null)
            {
                picker.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((s, e) => onPointerKeepArrow()), true);
            }

            bool isSyncingPicker = false;
            picker.ColorChanged += (s, args) =>
            {
                if (isSyncingPicker || (isUpdatingUi != null && isUpdatingUi())) return;
                var c = Color.FromArgb(255, args.NewColor.R, args.NewColor.G, args.NewColor.B);
                bool wasNone = isNoneGetter != null && isNoneGetter();
                Color existing = getter();
                if (!wasNone && c.R == existing.R && c.G == existing.G && c.B == existing.B) return;
                setter(c);
                RefreshHighlight(panel, getter(), isNone: false);
            };

            customFlyout = new Flyout
            {
                Content = picker,
                ShouldConstrainToRootBounds = constrainFlyoutToRootBounds
            };
            customFlyout.Opening += (s, e) =>
            {
                isSyncingPicker = true;
                try
                {
                    picker.Color = getter();
                }
                finally
                {
                    isSyncingPicker = false;
                }
                onCustomFlyoutOpening?.Invoke(customFlyout);
            };
            customFlyout.Opened += (s, e) =>
            {
                isCustomFlyoutOpen = true;
                onFlyoutOpened?.Invoke();
                onCustomFlyoutOpened?.Invoke(customFlyout);
            };
            customFlyout.Closed += (s, e) =>
            {
                isCustomFlyoutOpen = false;
                lastClosedTimestamp = Stopwatch.GetTimestamp();
                onFlyoutClosed?.Invoke();
                onCustomFlyoutClosed?.Invoke(customFlyout);
            };

            // 使用 AttachedFlyout + Click 手动切换开关，确保再次点击按钮在 ShouldConstrainToRootBounds=false 下也能稳定收回
            // 同时对刚被外部点击过滤关闭后的同一次 Click 做 250ms 防抖，防止“先关又重开”
            FlyoutBase.SetAttachedFlyout(customBtn, customFlyout);
            customBtn.Click += (s, e) =>
            {
                if (isCustomFlyoutOpen)
                {
                    customFlyout.Hide();
                }
                else
                {
                    double elapsedMs = lastClosedTimestamp == 0
                        ? double.MaxValue
                        : (Stopwatch.GetTimestamp() - lastClosedTimestamp) * 1000.0 / Stopwatch.Frequency;
                    if (elapsedMs > 250.0)
                    {
                        FlyoutBase.ShowAttachedFlyout(customBtn);
                    }
                }
            };

            panel.Children.Add(customBtn);

            RefreshHighlight(panel, getter(), isNone: isNoneGetter != null && isNoneGetter());
        }
    }
}

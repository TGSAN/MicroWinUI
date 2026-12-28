using Microsoft.Graphics.Canvas.Effects;
using System;
using System.Numerics;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Hosting;
using Windows.UI.Xaml.Media;

namespace MicroWinUI.Screenshot
{
    /// <summary>
    /// 基于 Windows.UI.Composition HostBackdropBrush + GaussianBlurEffect + BlendEffect(Luminosity) + 圆角几何裁剪的
    /// Windows 11 原生风格实时 Acrylic 毛玻璃背景辅助类。配合 DWMWA_USE_HOSTBACKDROPBRUSH = 1 与 DWMWCP_DONOTROUND = 1，
    /// 可在无激活（WS_EX_NOACTIVATE）浮窗下保持零 DWM 阴影、抗锯齿圆角、浅色洁白通透且永不发灰。
    /// </summary>
    public sealed class CompositionRoundedAcrylicHelper : IDisposable
    {
        private readonly FrameworkElement _backdropHost;
        private readonly Border _tintBorder;
        private readonly float _cornerRadius;
        private readonly float _blurAmount;
        private readonly UISettings _uiSettings = new UISettings();

        private bool _isAttached;
        private bool _isDisposed;
        private bool _isAcrylicActive;

        private CompositionEffectFactory _effectFactory;
        private CompositionBackdropBrush _hostBackdropBrush;
        private CompositionEffectBrush _effectBrush;
        private CompositionRoundedRectangleGeometry _roundedGeom;
        private CompositionGeometricClip _clip;
        private SpriteVisual _spriteVisual;

        public CompositionRoundedAcrylicHelper(
            FrameworkElement backdropHost,
            Border tintBorder,
            float cornerRadius = 8f,
            float blurAmount = 30f)
        {
            _backdropHost = backdropHost ?? throw new ArgumentNullException(nameof(backdropHost));
            _tintBorder = tintBorder ?? throw new ArgumentNullException(nameof(tintBorder));
            _cornerRadius = Math.Max(0f, cornerRadius);
            _blurAmount = Math.Max(0f, blurAmount);
        }

        public void Attach()
        {
            if (_isDisposed || _isAttached) return;
            _isAttached = true;

            _backdropHost.Loaded += BackdropHost_Loaded;
            _backdropHost.SizeChanged += BackdropHost_SizeChanged;
            _tintBorder.ActualThemeChanged += TintBorder_ActualThemeChanged;
            try
            {
                _uiSettings.AdvancedEffectsEnabledChanged += UiSettings_Changed;
                _uiSettings.ColorValuesChanged += UiSettings_Changed;
            }
            catch { }

            if (_backdropHost.XamlRoot != null)
            {
                RefreshVisualAndTheme();
            }
            else
            {
                // 视觉树尚未就绪时先给出对应降级/初始背景避免短暂透明闪烁
                UpdateAppearance(isAcrylicActive: IsAdvancedEffectsEnabled());
            }
        }

        private void BackdropHost_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshVisualAndTheme();
        }

        private void BackdropHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateSize();
        }

        private void TintBorder_ActualThemeChanged(FrameworkElement sender, object args)
        {
            RefreshVisualAndTheme();
        }

        private void UiSettings_Changed(UISettings sender, object args)
        {
            if (_isDisposed) return;
            try
            {
                _ = _backdropHost.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (!_isDisposed)
                    {
                        RefreshVisualAndTheme();
                    }
                });
            }
            catch { }
        }

        private bool IsAdvancedEffectsEnabled()
        {
            try
            {
                return _uiSettings.AdvancedEffectsEnabled;
            }
            catch
            {
                return true;
            }
        }

        private void RefreshVisualAndTheme()
        {
            if (_isDisposed) return;

            if (!IsAdvancedEffectsEnabled())
            {
                _isAcrylicActive = false;
                CleanupVisualObjects();
                UpdateAppearance(isAcrylicActive: false);
                return;
            }

            EnsureVisual();
        }

        private void EnsureVisual()
        {
            if (_isDisposed) return;

            if (!IsAdvancedEffectsEnabled())
            {
                _isAcrylicActive = false;
                CleanupVisualObjects();
                UpdateAppearance(isAcrylicActive: false);
                return;
            }

            bool isDark = ResolveIsDarkTheme();

            if (_spriteVisual != null)
            {
                try
                {
                    _effectBrush?.Properties.InsertColor("LuminosityColor.Color", GetLuminosityColor(isDark));
                }
                catch { }
                UpdateSize();
                UpdateAppearance(isAcrylicActive: _isAcrylicActive);
                return;
            }

            try
            {
                var compositor = ElementCompositionPreview.GetElementVisual(_backdropHost).Compositor;
                var blurEffect = new GaussianBlurEffect
                {
                    Name = "BackdropBlur",
                    BlurAmount = _blurAmount,
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Balanced,
                    Source = new CompositionEffectSourceParameter("backdrop")
                };

                var luminosityColor = new ColorSourceEffect
                {
                    Name = "LuminosityColor",
                    Color = GetLuminosityColor(isDark)
                };

                var luminosityBlend = new BlendEffect
                {
                    Name = "LuminosityBlend",
                    Mode = BlendEffectMode.Luminosity,
                    Background = blurEffect,
                    Foreground = luminosityColor
                };

                _effectFactory = compositor.CreateEffectFactory(luminosityBlend, new[] { "LuminosityColor.Color" });
                _hostBackdropBrush = compositor.CreateHostBackdropBrush();
                _effectBrush = _effectFactory.CreateBrush();
                _effectBrush.SetSourceParameter("backdrop", _hostBackdropBrush);

                _roundedGeom = compositor.CreateRoundedRectangleGeometry();
                _clip = compositor.CreateGeometricClip(_roundedGeom);

                _spriteVisual = compositor.CreateSpriteVisual();
                _spriteVisual.Brush = _effectBrush;
                _spriteVisual.Clip = _clip;

                ElementCompositionPreview.SetElementChildVisual(_backdropHost, _spriteVisual);
                _isAcrylicActive = true;
                UpdateSize();
                UpdateAppearance(isAcrylicActive: true);
            }
            catch
            {
                _isAcrylicActive = false;
                CleanupVisualObjects();
                UpdateAppearance(isAcrylicActive: false);
            }
        }

        private void UpdateSize()
        {
            if (_isDisposed || _spriteVisual == null || _roundedGeom == null) return;

            float w = (float)_backdropHost.ActualWidth;
            float h = (float)_backdropHost.ActualHeight;
            if (w <= 1f || h <= 1f) return;

            _spriteVisual.Size = new Vector2(w, h);
            // 内缩 0.5px 对齐上层 1px 边框内缘，防止模糊层溢出边框外侧
            _roundedGeom.Offset = new Vector2(0.5f, 0.5f);
            _roundedGeom.Size = new Vector2(Math.Max(0f, w - 1f), Math.Max(0f, h - 1f));
            float r = Math.Max(0f, _cornerRadius - 0.5f);
            _roundedGeom.CornerRadius = new Vector2(r, r);
        }

        private bool ResolveIsDarkTheme()
        {
            if (_tintBorder.ActualTheme == ElementTheme.Dark) return true;
            if (_tintBorder.ActualTheme == ElementTheme.Light) return false;

            try
            {
                var bg = _uiSettings.GetColorValue(UIColorType.Background);
                return (5 * bg.G + 2 * bg.R + bg.B) <= (8 * 128);
            }
            catch { }

            try
            {
                return Application.Current != null && Application.Current.RequestedTheme == ApplicationTheme.Dark;
            }
            catch
            {
                return true;
            }
        }

        private static Color GetLuminosityColor(bool isDark)
        {
            // 浅色采用高明度近白保留柔和色彩光晕同时强力提亮暗底；深色采用深灰明度压住纯白高光
            return isDark
                ? Color.FromArgb(204, 38, 38, 38)
                : Color.FromArgb(230, 252, 252, 252);
        }

        private void UpdateAppearance(bool isAcrylicActive)
        {
            if (_isDisposed) return;

            bool isDark = ResolveIsDarkTheme();
            Color tint = isAcrylicActive
                ? (isDark ? Color.FromArgb(128, 36, 36, 36) : Color.FromArgb(128, 255, 255, 255))
                : (isDark ? Color.FromArgb(255, 44, 44, 44) : Color.FromArgb(255, 255, 255, 255));
            _tintBorder.Background = new SolidColorBrush(tint);
        }

        private void CleanupVisualObjects()
        {
            try
            {
                ElementCompositionPreview.SetElementChildVisual(_backdropHost, null);
            }
            catch { }

            _spriteVisual?.Dispose();
            _spriteVisual = null;
            _clip?.Dispose();
            _clip = null;
            _roundedGeom?.Dispose();
            _roundedGeom = null;
            _effectBrush?.Dispose();
            _effectBrush = null;
            _hostBackdropBrush?.Dispose();
            _hostBackdropBrush = null;
            _effectFactory?.Dispose();
            _effectFactory = null;
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            if (_isAttached)
            {
                _isAttached = false;
                try { _backdropHost.Loaded -= BackdropHost_Loaded; } catch { }
                try { _backdropHost.SizeChanged -= BackdropHost_SizeChanged; } catch { }
                try { _tintBorder.ActualThemeChanged -= TintBorder_ActualThemeChanged; } catch { }
                try { _uiSettings.AdvancedEffectsEnabledChanged -= UiSettings_Changed; } catch { }
                try { _uiSettings.ColorValuesChanged -= UiSettings_Changed; } catch { }
            }

            CleanupVisualObjects();
        }
    }
}

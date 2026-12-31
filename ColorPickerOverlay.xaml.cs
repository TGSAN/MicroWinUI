using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using Windows.UI.Xaml.Controls;

namespace MicroWinUI
{
    public sealed partial class ColorPickerOverlay : UserControl
    {
        private ColorPickerMagnifierRenderer _magnifierRenderer;
        private ColorPickerSwatchRenderer _swatchRenderer;
        private SampledPixelInfo _lastSample;
        private ImageColorInfo _lastColorInfo;
        private DisplayColorState _lastDisplayState;
        private ColorValueFormat _lastFormat = ColorValueFormat.DecimalRgb8;
        private SdrColorPeakMode _lastPeakMode = SdrColorPeakMode.SystemSdrWhite;
        private bool _lastPreviewSdrLayer;

        private string _lastCoordText;
        private string _lastColorValText;
        private string _lastLumText;
        private string _lastPeakText;

        private bool _hasRenderedSwatchOnce;
        private SwatchRenderMode _lastSwatchMode;
        private bool _lastSwatchPreviewSdr;
        private float _lastSwatchLinR;
        private float _lastSwatchLinG;
        private float _lastSwatchLinB;
        private float _lastSwatchAlpha;
        private byte _lastSwatchR8;
        private byte _lastSwatchG8;
        private byte _lastSwatchB8;
        private byte _lastSwatchA8;
        private float _lastSwatchSdrWhite;
        private float _lastSwatchMaxLum;
        private bool _lastSwatchIsHdrDisplay;
        private int _currentCellSize = MicroWinUI.Settings.AppUserSettings.DefaultColorPickerMagnifierScale;
        private bool _hasAppliedLayoutOnce;

        public int CurrentCellSize => _currentCellSize;

        public ColorPickerOverlay()
        {
            this.InitializeComponent();
            SyncMagnifierScaleFromSettings();
        }

        public ColorPickerLayoutMetrics GetLayoutMetrics(bool includeClickDetailHint = true)
        {
            return ColorPickerMagnifierRenderer.ComputeLayoutMetrics(_currentCellSize, includeClickDetailHint);
        }

        public bool SyncMagnifierScaleFromSettings()
        {
            return ApplyMagnifierScale(MicroWinUI.Settings.AppSettingsStore.Instance.GetColorPickerMagnifierScale());
        }

        public bool ApplyMagnifierScale(int cellSize)
        {
            int cs = ColorPickerMagnifierRenderer.ClampCellSize(cellSize);
            if (_hasAppliedLayoutOnce && cs == _currentCellSize)
                return false;

            bool includeDetail = ClickDetailHintText == null || ClickDetailHintText.Visibility == Windows.UI.Xaml.Visibility.Visible;
            var m = ColorPickerMagnifierRenderer.ComputeLayoutMetrics(cs, includeDetail);
            _currentCellSize = cs;
            _hasAppliedLayoutOnce = true;

            if (RootStackPanel != null) RootStackPanel.Spacing = m.StackSpacing;

            if (MagnifierHostGrid != null)
            {
                MagnifierHostGrid.Width = m.CanvasWidth;
                MagnifierHostGrid.Height = m.CanvasHeight;
            }
            if (MagnifierSwapChainPanel != null)
            {
                MagnifierSwapChainPanel.Width = m.CanvasWidth;
                MagnifierSwapChainPanel.Height = m.CanvasHeight;
            }
            if (MagnifierOverlayCanvas != null)
            {
                MagnifierOverlayCanvas.Width = m.CanvasWidth;
                MagnifierOverlayCanvas.Height = m.CanvasHeight;
            }
            if (CenterPixelBorder != null)
            {
                Canvas.SetLeft(CenterPixelBorder, m.CenterBorderLeft);
                Canvas.SetTop(CenterPixelBorder, m.CenterBorderTop);
                CenterPixelBorder.Width = m.CenterBorderSize;
                CenterPixelBorder.Height = m.CenterBorderSize;
            }
            if (SwatchHostBorder != null)
            {
                SwatchHostBorder.Width = m.CanvasWidth;
                SwatchHostBorder.Height = m.SwatchHeight;
            }
            if (SwatchSwapChainPanel != null)
            {
                SwatchSwapChainPanel.Width = System.Math.Max(12.0, m.CanvasWidth - 4.0);
                SwatchSwapChainPanel.Height = System.Math.Max(10.0, m.SwatchHeight - 4.0);
            }

            if (CoordinateText != null) CoordinateText.FontSize = m.MainFontSize;
            if (ColorValueText != null) ColorValueText.FontSize = m.MainFontSize;
            if (LuminanceText != null) LuminanceText.FontSize = m.MainFontSize;
            if (PeakModeText != null) PeakModeText.FontSize = m.SubFontSize;
            if (HintText != null)
            {
                HintText.FontSize = m.SubFontSize;
                HintText.LineHeight = m.HintLineHeight;
            }
            if (ClickDetailHintText != null)
            {
                ClickDetailHintText.FontSize = m.SubFontSize;
                ClickDetailHintText.LineHeight = m.HintLineHeight;
            }

            _hasRenderedSwatchOnce = false;
            return true;
        }

        /// <summary>
        /// 8 位色值格式始终使用 SDR 渲染，32 位 scRGB 色值格式才切换为 HDR 渲染
        /// </summary>
        public static SwatchRenderMode ResolveFlyoutSwatchMode(ColorValueFormat format)
        {
            return format == ColorValueFormat.Float32Rgb
                ? SwatchRenderMode.Hdr
                : SwatchRenderMode.Sdr8Bit;
        }

        public void Initialize(CanvasDevice device)
        {
            if (_magnifierRenderer == null)
                _magnifierRenderer = new ColorPickerMagnifierRenderer(device);
            if (_swatchRenderer == null)
                _swatchRenderer = new ColorPickerSwatchRenderer(device);
        }

        public void UpdateSample(
            SampledPixelInfo sample,
            float[] magnifierWorkingLinear15x9,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            ColorValueFormat format,
            SdrColorPeakMode peakMode = SdrColorPeakMode.SystemSdrWhite,
            bool previewSdrLayer = false)
        {
            if (sample == null) return;
            SyncMagnifierScaleFromSettings();
            _lastSample = sample;
            _lastColorInfo = colorInfo;
            _lastDisplayState = displayState;
            _lastFormat = format;
            _lastPeakMode = peakMode;
            _lastPreviewSdrLayer = previewSdrLayer;

            var dev = _magnifierRenderer?.Device ?? CanvasDevice.GetSharedDevice();
            if (_magnifierRenderer == null)
                _magnifierRenderer = new ColorPickerMagnifierRenderer(dev);
            if (_swatchRenderer == null)
                _swatchRenderer = new ColorPickerSwatchRenderer(dev);

            if (magnifierWorkingLinear15x9 != null)
            {
                _magnifierRenderer.RenderToPanel(
                    MagnifierSwapChainPanel,
                    magnifierWorkingLinear15x9,
                    colorInfo,
                    displayState,
                    previewSdrLayer,
                    _currentCellSize);
            }

            RenderSwatchIfChanged();

            string coordStr = sample.FormatCoordinateDisplay();
            if (_lastCoordText != coordStr)
            {
                _lastCoordText = coordStr;
                CoordinateText.Text = coordStr;
            }

            string colorValStr = sample.FormatByMode(format);
            if (_lastColorValText != colorValStr)
            {
                _lastColorValText = colorValStr;
                ColorValueText.Text = colorValStr;
            }

            string lumStr = sample.FormatLuminanceWithUnit();
            if (_lastLumText != lumStr)
            {
                _lastLumText = lumStr;
                LuminanceText.Text = lumStr;
            }

            string peakStr = $"8位基准: {ColorPickerPreferences.FormatPeakModeLabel(peakMode, displayState)}";
            if (_lastPeakText != peakStr)
            {
                _lastPeakText = peakStr;
                PeakModeText.Text = peakStr;
            }
        }

        public void UpdateFormatOnly(ColorValueFormat format)
        {
            _lastFormat = format;
            if (_lastSample == null) return;
            string colorValStr = _lastSample.FormatByMode(format);
            if (_lastColorValText != colorValStr)
            {
                _lastColorValText = colorValStr;
                ColorValueText.Text = colorValStr;
            }
            RenderSwatchIfChanged(force: true);
        }

        public void UpdatePeakModeSample(SampledPixelInfo updatedSample, SdrColorPeakMode peakMode)
        {
            _lastPeakMode = peakMode;
            if (updatedSample != null)
            {
                _lastSample = updatedSample;
            }
            if (_lastSample == null) return;

            string colorValStr = _lastSample.FormatByMode(_lastFormat);
            if (_lastColorValText != colorValStr)
            {
                _lastColorValText = colorValStr;
                ColorValueText.Text = colorValStr;
            }
            string peakStr = $"8位基准: {ColorPickerPreferences.FormatPeakModeLabel(peakMode, _lastDisplayState)}";
            if (_lastPeakText != peakStr)
            {
                _lastPeakText = peakStr;
                PeakModeText.Text = peakStr;
            }
            RenderSwatchIfChanged(force: true);
        }

        private void RenderSwatchIfChanged(bool force = false)
        {
            if (_lastSample == null || SwatchSwapChainPanel == null) return;
            var mode = ResolveFlyoutSwatchMode(_lastFormat);
            float dispSdrWhite = _lastDisplayState?.SdrWhiteLevelInNits ?? 80f;
            float dispMaxLum = _lastDisplayState?.MaxLuminanceInNits ?? 80f;
            bool dispIsHdr = _lastDisplayState?.IsHdrDisplay ?? false;

            if (!force &&
                _hasRenderedSwatchOnce &&
                _lastSwatchMode == mode &&
                _lastSwatchPreviewSdr == _lastPreviewSdrLayer &&
                _lastSwatchIsHdrDisplay == dispIsHdr &&
                System.Math.Abs(_lastSwatchSdrWhite - dispSdrWhite) < 0.5f &&
                System.Math.Abs(_lastSwatchMaxLum - dispMaxLum) < 0.5f)
            {
                bool sameColor = mode == SwatchRenderMode.Sdr8Bit
                    ? (_lastSwatchR8 == _lastSample.R8 && _lastSwatchG8 == _lastSample.G8 &&
                       _lastSwatchB8 == _lastSample.B8 && _lastSwatchA8 == _lastSample.A8)
                    : (System.Math.Abs(_lastSwatchLinR - _lastSample.LinearR) < 1e-5f &&
                       System.Math.Abs(_lastSwatchLinG - _lastSample.LinearG) < 1e-5f &&
                       System.Math.Abs(_lastSwatchLinB - _lastSample.LinearB) < 1e-5f &&
                       System.Math.Abs(_lastSwatchAlpha - _lastSample.Alpha) < 1e-5f);
                if (sameColor)
                    return;
            }

            RenderSwatch();
            _hasRenderedSwatchOnce = true;
            _lastSwatchMode = mode;
            _lastSwatchPreviewSdr = _lastPreviewSdrLayer;
            _lastSwatchLinR = _lastSample.LinearR;
            _lastSwatchLinG = _lastSample.LinearG;
            _lastSwatchLinB = _lastSample.LinearB;
            _lastSwatchAlpha = _lastSample.Alpha;
            _lastSwatchR8 = _lastSample.R8;
            _lastSwatchG8 = _lastSample.G8;
            _lastSwatchB8 = _lastSample.B8;
            _lastSwatchA8 = _lastSample.A8;
            _lastSwatchSdrWhite = dispSdrWhite;
            _lastSwatchMaxLum = dispMaxLum;
            _lastSwatchIsHdrDisplay = dispIsHdr;
        }

        private void RenderSwatch()
        {
            if (_lastSample == null || SwatchSwapChainPanel == null) return;
            if (_swatchRenderer == null)
            {
                _swatchRenderer = new ColorPickerSwatchRenderer(_magnifierRenderer?.Device ?? CanvasDevice.GetSharedDevice());
            }

            try
            {
                _swatchRenderer.RenderToPanel(
                    SwatchSwapChainPanel,
                    _lastSample,
                    _lastColorInfo,
                    _lastDisplayState,
                    _lastPreviewSdrLayer,
                    ResolveFlyoutSwatchMode(_lastFormat));
            }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ColorPickerOverlay 色块渲染失败: {ex.Message}");
            }
        }

        public void UpdateSelectionBoundary(MagnifierSelectionBoundaryOverlay? overlay)
        {
            if (SelectionBoundaryLeft == null || SelectionBoundaryRight == null ||
                SelectionBoundaryTop == null || SelectionBoundaryBottom == null)
            {
                return;
            }

            if (!overlay.HasValue || !overlay.Value.HasAny)
            {
                SelectionBoundaryLeft.Visibility = Windows.UI.Xaml.Visibility.Collapsed;
                SelectionBoundaryRight.Visibility = Windows.UI.Xaml.Visibility.Collapsed;
                SelectionBoundaryTop.Visibility = Windows.UI.Xaml.Visibility.Collapsed;
                SelectionBoundaryBottom.Visibility = Windows.UI.Xaml.Visibility.Collapsed;
                return;
            }

            var b = overlay.Value;
            ApplyBoundaryEdge(SelectionBoundaryLeft, b.HasLeft, b.LeftEdge);
            ApplyBoundaryEdge(SelectionBoundaryRight, b.HasRight, b.RightEdge);
            ApplyBoundaryEdge(SelectionBoundaryTop, b.HasTop, b.TopEdge);
            ApplyBoundaryEdge(SelectionBoundaryBottom, b.HasBottom, b.BottomEdge);
        }

        private static void ApplyBoundaryEdge(Windows.UI.Xaml.Controls.Border edge, bool visible, Windows.Foundation.Rect rect)
        {
            if (!visible || rect.Width <= 0 || rect.Height <= 0)
            {
                edge.Visibility = Windows.UI.Xaml.Visibility.Collapsed;
                return;
            }

            Windows.UI.Xaml.Controls.Canvas.SetLeft(edge, rect.X);
            Windows.UI.Xaml.Controls.Canvas.SetTop(edge, rect.Y);
            edge.Width = rect.Width;
            edge.Height = rect.Height;
            edge.Visibility = Windows.UI.Xaml.Visibility.Visible;
        }

        public void SetClickForDetailHintVisible(bool visible)
        {
            if (ClickDetailHintText == null) return;
            var target = visible ? Windows.UI.Xaml.Visibility.Visible : Windows.UI.Xaml.Visibility.Collapsed;
            if (ClickDetailHintText.Visibility != target)
            {
                ClickDetailHintText.Visibility = target;
            }
        }

        public void DisposeResources()
        {
            _hasRenderedSwatchOnce = false;
            if (_magnifierRenderer != null)
            {
                _magnifierRenderer.DetachPanel(MagnifierSwapChainPanel);
                _magnifierRenderer.Dispose();
                _magnifierRenderer = null;
            }
            if (_swatchRenderer != null)
            {
                _swatchRenderer.DetachPanel(SwatchSwapChainPanel);
                _swatchRenderer.Dispose();
                _swatchRenderer = null;
            }
        }
    }
}

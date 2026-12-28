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

        public ColorPickerOverlay()
        {
            this.InitializeComponent();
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
                    previewSdrLayer);
            }

            RenderSwatch();

            CoordinateText.Text = sample.FormatCoordinateDisplay();
            ColorValueText.Text = sample.FormatByMode(format);
            LuminanceText.Text = sample.FormatLuminanceWithUnit();
            PeakModeText.Text = $"8位基准: {ColorPickerPreferences.FormatPeakModeLabel(peakMode, displayState)}";
        }

        public void UpdateFormatOnly(ColorValueFormat format)
        {
            _lastFormat = format;
            if (_lastSample == null) return;
            ColorValueText.Text = _lastSample.FormatByMode(format);
            RenderSwatch();
        }

        public void UpdatePeakModeSample(SampledPixelInfo updatedSample, SdrColorPeakMode peakMode)
        {
            _lastPeakMode = peakMode;
            if (updatedSample != null)
            {
                _lastSample = updatedSample;
            }
            if (_lastSample == null) return;

            ColorValueText.Text = _lastSample.FormatByMode(_lastFormat);
            PeakModeText.Text = $"8位基准: {ColorPickerPreferences.FormatPeakModeLabel(peakMode, _lastDisplayState)}";
            RenderSwatch();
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

using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace MicroWinUI
{
    public sealed partial class ColorDetailPage : Page
    {
        public event EventHandler<SdrColorPeakMode> PeakModeChanged;

        private CanvasDevice _canvasDevice;
        private ColorPickerSwatchRenderer _hdrSwatchRenderer;
        private ColorPickerSwatchRenderer _sdrSwatchRenderer;
        private readonly TextBlock[] _valueTexts;
        private readonly FontIcon[] _copyIcons;
        private readonly TextBlock[] _copyLabels;
        private readonly string[] _currentValues = new string[7];
        private readonly DispatcherTimer[] _feedbackTimers = new DispatcherTimer[7];

        private SampledPixelInfo _rawSample;
        private SampledPixelInfo _activeSample;
        private ImageColorInfo _lastColorInfo;
        private DisplayColorState _lastDisplayState;
        private SdrColorPeakMode _currentPeakMode = SdrColorPeakMode.SystemSdrWhite;
        private bool _lastPreviewSdrLayer;
        private bool _isSyncingPeakModeUi;

        public ColorDetailPage()
        {
            _isSyncingPeakModeUi = true;
            try
            {
                this.InitializeComponent();
            }
            finally
            {
                _isSyncingPeakModeUi = false;
            }

            _valueTexts = new[] { ValueText0, ValueText1, ValueText2, ValueText3, ValueText4, ValueText5, ValueText6 };
            _copyIcons = new[] { CopyIcon0, CopyIcon1, CopyIcon2, CopyIcon3, CopyIcon4, CopyIcon5, CopyIcon6 };
            _copyLabels = new[] { CopyLabel0, CopyLabel1, CopyLabel2, CopyLabel3, CopyLabel4, CopyLabel5, CopyLabel6 };

            for (int i = 0; i < _feedbackTimers.Length; i++)
            {
                int idx = i;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    _copyIcons[idx].Glyph = "\uE8C8";
                    _copyLabels[idx].Text = "复制";
                };
                _feedbackTimers[i] = timer;
            }
        }

        public void Initialize(CanvasDevice device)
        {
            _canvasDevice = device ?? CanvasDevice.GetSharedDevice();
            if (_hdrSwatchRenderer == null)
                _hdrSwatchRenderer = new ColorPickerSwatchRenderer(_canvasDevice);
            if (_sdrSwatchRenderer == null)
                _sdrSwatchRenderer = new ColorPickerSwatchRenderer(_canvasDevice);
        }

        public void UpdateColor(
            SampledPixelInfo info,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            SdrColorPeakMode peakMode = SdrColorPeakMode.SystemSdrWhite,
            bool previewSdrLayer = false)
        {
            if (info == null) return;

            _rawSample = info;
            _lastColorInfo = colorInfo;
            _lastDisplayState = displayState;
            _currentPeakMode = peakMode;
            _lastPreviewSdrLayer = previewSdrLayer;

            _isSyncingPeakModeUi = true;
            try
            {
                SystemSdrPeakRadio.Content = ColorPickerPreferences.FormatPeakModeLabel(SdrColorPeakMode.SystemSdrWhite, displayState);
                SystemSdrPeakRadio.IsChecked = peakMode == SdrColorPeakMode.SystemSdrWhite;
                Fixed80NitsPeakRadio.IsChecked = peakMode == SdrColorPeakMode.Peak80Nits;
            }
            finally
            {
                _isSyncingPeakModeUi = false;
            }

            RefreshForCurrentPeakMode();
        }

        public void SetPeakMode(SdrColorPeakMode peakMode)
        {
            if (_currentPeakMode == peakMode && _activeSample != null)
                return;

            _currentPeakMode = peakMode;
            _isSyncingPeakModeUi = true;
            try
            {
                SystemSdrPeakRadio.IsChecked = peakMode == SdrColorPeakMode.SystemSdrWhite;
                Fixed80NitsPeakRadio.IsChecked = peakMode == SdrColorPeakMode.Peak80Nits;
            }
            finally
            {
                _isSyncingPeakModeUi = false;
            }

            RefreshForCurrentPeakMode();
        }

        private void RefreshForCurrentPeakMode()
        {
            if (_rawSample == null) return;

            _activeSample = ColorSampler.CreateSampleFromLinearPixel(
                _rawSample.X,
                _rawSample.Y,
                _rawSample.LinearR,
                _rawSample.LinearG,
                _rawSample.LinearB,
                _rawSample.Alpha,
                _lastColorInfo,
                _lastDisplayState,
                _lastPreviewSdrLayer,
                _currentPeakMode);

            _currentValues[0] = _activeSample.FormatCoordinate();
            _currentValues[1] = _activeSample.FormatLuminanceValue();
            _currentValues[2] = _activeSample.FormatRgb8Hex();
            _currentValues[3] = _activeSample.FormatRgb8Decimal();
            _currentValues[4] = _activeSample.FormatRgbFloat32();
            _currentValues[5] = _activeSample.FormatHsv8();
            _currentValues[6] = _activeSample.FormatHsl8();

            for (int i = 0; i < _valueTexts.Length; i++)
            {
                _valueTexts[i].Text = _currentValues[i];
            }

            RenderHdrSwatch();
            RenderSdrSwatch();
        }

        private void PeakModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_isSyncingPeakModeUi || SystemSdrPeakRadio == null || Fixed80NitsPeakRadio == null) return;

            var nextMode = ReferenceEquals(sender, Fixed80NitsPeakRadio) || Fixed80NitsPeakRadio.IsChecked == true
                ? SdrColorPeakMode.Peak80Nits
                : SdrColorPeakMode.SystemSdrWhite;
            if (nextMode == _currentPeakMode) return;

            _currentPeakMode = nextMode;
            ColorPickerPreferences.CurrentPeakMode = nextMode;
            RefreshForCurrentPeakMode();
            PeakModeChanged?.Invoke(this, nextMode);
        }

        private void RenderHdrSwatch()
        {
            if (_activeSample == null || HdrPreviewSwapChainPanel == null) return;
            if (_hdrSwatchRenderer == null)
            {
                _hdrSwatchRenderer = new ColorPickerSwatchRenderer(_canvasDevice ?? CanvasDevice.GetSharedDevice());
            }

            try
            {
                _hdrSwatchRenderer.RenderToPanel(
                    HdrPreviewSwapChainPanel,
                    _activeSample,
                    _lastColorInfo,
                    _lastDisplayState,
                    _lastPreviewSdrLayer,
                    SwatchRenderMode.Hdr);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ColorDetailPage HDR 色块渲染失败: {ex.Message}");
            }
        }

        private void RenderSdrSwatch()
        {
            if (_activeSample == null || SdrPreviewSwapChainPanel == null) return;
            if (_sdrSwatchRenderer == null)
            {
                _sdrSwatchRenderer = new ColorPickerSwatchRenderer(_canvasDevice ?? CanvasDevice.GetSharedDevice());
            }

            try
            {
                _sdrSwatchRenderer.RenderToPanel(
                    SdrPreviewSwapChainPanel,
                    _activeSample,
                    _lastColorInfo,
                    _lastDisplayState,
                    _lastPreviewSdrLayer,
                    SwatchRenderMode.Sdr8Bit);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ColorDetailPage SDR 色块渲染失败: {ex.Message}");
            }
        }

        private void HdrPreviewSwapChainPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            RenderHdrSwatch();
        }

        private void SdrPreviewSwapChainPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            RenderSdrSwatch();
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string tagStr && int.TryParse(tagStr, out int index))
            {
                if (index < 0 || index >= _currentValues.Length) return;
                string text = _currentValues[index];
                if (string.IsNullOrEmpty(text)) return;

                if (ColorDetailWindow.TrySetClipboardText(text))
                {
                    _copyIcons[index].Glyph = "\uE73E";
                    _copyLabels[index].Text = "已复制";
                    _feedbackTimers[index].Stop();
                    _feedbackTimers[index].Start();
                }
            }
        }

        public void DisposeResources()
        {
            for (int i = 0; i < _feedbackTimers.Length; i++)
            {
                _feedbackTimers[i]?.Stop();
            }

            if (_hdrSwatchRenderer != null)
            {
                _hdrSwatchRenderer.DetachPanel(HdrPreviewSwapChainPanel);
                _hdrSwatchRenderer.Dispose();
                _hdrSwatchRenderer = null;
            }

            if (_sdrSwatchRenderer != null)
            {
                _sdrSwatchRenderer.DetachPanel(SdrPreviewSwapChainPanel);
                _sdrSwatchRenderer.Dispose();
                _sdrSwatchRenderer = null;
            }
        }
    }
}

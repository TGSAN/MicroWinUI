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
        private ColorPickerSwatchRenderer _swatchRenderer;
        private readonly TextBlock[] _valueTexts;
        private readonly FontIcon[] _copyIcons;
        private readonly TextBlock[] _copyLabels;
        private readonly string[] _currentValues = new string[7];
        private readonly DispatcherTimer[] _feedbackTimers = new DispatcherTimer[7];

        private SampledPixelInfo _lastSample;
        private ImageColorInfo _lastColorInfo;
        private DisplayColorState _lastDisplayState;
        private bool _lastPreviewSdrLayer;

        public ColorDetailPage()
        {
            this.InitializeComponent();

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
            if (_swatchRenderer != null) return;
            _swatchRenderer = new ColorPickerSwatchRenderer(device);
        }

        public void UpdateColor(
            SampledPixelInfo info,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer = false)
        {
            if (info == null) return;

            _lastSample = info;
            _lastColorInfo = colorInfo;
            _lastDisplayState = displayState;
            _lastPreviewSdrLayer = previewSdrLayer;

            _currentValues[0] = info.FormatCoordinate();
            _currentValues[1] = info.FormatLuminanceValue();
            _currentValues[2] = info.FormatRgb8Hex();
            _currentValues[3] = info.FormatRgb8Decimal();
            _currentValues[4] = info.FormatRgbFloat32();
            _currentValues[5] = info.FormatHsv8();
            _currentValues[6] = info.FormatHsl8();

            for (int i = 0; i < _valueTexts.Length; i++)
            {
                _valueTexts[i].Text = _currentValues[i];
            }

            RenderSwatch();
        }

        private void RenderSwatch()
        {
            if (_lastSample == null) return;
            if (_swatchRenderer == null)
            {
                _swatchRenderer = new ColorPickerSwatchRenderer(CanvasDevice.GetSharedDevice());
            }

            try
            {
                _swatchRenderer.RenderToPanel(
                    PreviewSwapChainPanel,
                    _lastSample,
                    _lastColorInfo,
                    _lastDisplayState,
                    _lastPreviewSdrLayer);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ColorDetailPage 色块渲染失败: {ex.Message}");
            }
        }

        private void PreviewSwapChainPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            RenderSwatch();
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

            if (_swatchRenderer != null)
            {
                _swatchRenderer.DetachPanel(PreviewSwapChainPanel);
                _swatchRenderer.Dispose();
                _swatchRenderer = null;
            }
        }
    }
}

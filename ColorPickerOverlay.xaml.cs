using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using Windows.UI.Xaml.Controls;

namespace MicroWinUI
{
    public sealed partial class ColorPickerOverlay : UserControl
    {
        private ColorPickerMagnifierRenderer _magnifierRenderer;
        private SampledPixelInfo _lastSample;

        public ColorPickerOverlay()
        {
            this.InitializeComponent();
        }

        public void Initialize(CanvasDevice device)
        {
            if (_magnifierRenderer != null) return;
            _magnifierRenderer = new ColorPickerMagnifierRenderer(device);
        }

        public void UpdateSample(
            SampledPixelInfo sample,
            float[] magnifierWorkingLinear15x9,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            ColorValueFormat format,
            bool previewSdrLayer = false)
        {
            if (sample == null) return;
            _lastSample = sample;

            if (_magnifierRenderer == null)
            {
                _magnifierRenderer = new ColorPickerMagnifierRenderer(CanvasDevice.GetSharedDevice());
            }

            if (magnifierWorkingLinear15x9 != null)
            {
                _magnifierRenderer.RenderToPanel(
                    MagnifierSwapChainPanel,
                    magnifierWorkingLinear15x9,
                    colorInfo,
                    displayState,
                    previewSdrLayer);
            }

            CoordinateText.Text = sample.FormatCoordinateDisplay();
            ColorValueText.Text = sample.FormatByMode(format);
            LuminanceText.Text = sample.FormatLuminanceWithUnit();
        }

        public void UpdateFormatOnly(ColorValueFormat format)
        {
            if (_lastSample == null) return;
            ColorValueText.Text = _lastSample.FormatByMode(format);
        }

        public void DisposeResources()
        {
            if (_magnifierRenderer != null)
            {
                _magnifierRenderer.DetachPanel(MagnifierSwapChainPanel);
                _magnifierRenderer.Dispose();
                _magnifierRenderer = null;
            }
        }
    }
}

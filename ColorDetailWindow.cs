using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using MicroWinUICore;
using System;
using System.Drawing;
using System.Windows.Forms;

namespace MicroWinUI
{
    /// <summary>
    /// 取色工具点击后弹出的 TopMost 工具窗口（与主窗口一致采用 Mile.Xaml IslandWindow + UWP ColorDetailPage，支持 HDR 色块预览）
    /// </summary>
    public sealed class ColorDetailWindow : IslandWindow
    {
        public event EventHandler<SdrColorPeakMode> PeakModeChanged;

        private ColorDetailPage _detailPage;

        protected override bool ShowWithoutActivation => true;

        public ColorDetailWindow(CanvasDevice canvasDevice)
        {
            ManageCoreWindowPosition = false;
            Text = "颜色详细信息";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            TopMost = true;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.Manual;
            MinimizeBox = false;
            MaximizeBox = false;
            ClientSize = new Size(472, 492);
            Backdrop = SystemBackdrop.Tabbed;

            _detailPage = new ColorDetailPage();
            _detailPage.Initialize(canvasDevice);
            _detailPage.PeakModeChanged += (s, mode) => PeakModeChanged?.Invoke(this, mode);
            Content = _detailPage;
        }

        public void UpdateColor(
            SampledPixelInfo info,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            SdrColorPeakMode peakMode = SdrColorPeakMode.SystemSdrWhite,
            bool previewSdrLayer = false)
        {
            _detailPage?.UpdateColor(info, colorInfo, displayState, peakMode, previewSdrLayer);
        }

        public void SetPeakMode(SdrColorPeakMode peakMode)
        {
            _detailPage?.SetPeakMode(peakMode);
        }

        public void PositionNearScreenPoint(Point screenPt)
        {
            var wa = Screen.FromPoint(screenPt).WorkingArea;
            int x = screenPt.X + 20;
            int y = screenPt.Y + 20;
            if (x + Width > wa.Right) x = screenPt.X - Width - 20;
            if (y + Height > wa.Bottom) y = screenPt.Y - Height - 20;
            x = Math.Max(wa.Left, Math.Min(x, wa.Right - Width));
            y = Math.Max(wa.Top, Math.Min(y, wa.Bottom - Height));
            Location = new Point(x, y);
        }

        public static bool TrySetClipboardText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Clipboard.SetText(text);
                    return true;
                }
                catch
                {
                    System.Threading.Thread.Sleep(20);
                }
            }
            return false;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _detailPage?.DisposeResources();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_detailPage != null)
                {
                    _detailPage.DisposeResources();
                    Content = null;
                    _detailPage = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}

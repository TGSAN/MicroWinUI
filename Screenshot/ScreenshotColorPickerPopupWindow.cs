using Microsoft.Graphics.Canvas;
using MicroWinUI.Capture;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using MicroWinUICore;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace MicroWinUI.Screenshot
{
    /// <summary>
    /// 跨屏取色悬浮预览窗口（复用 ColorPickerOverlay 与共享 ColorPickerFlyoutPresenterStyle，
    /// TopMost + 无焦点 + 鼠标穿透，支持多屏无缝跟随与自适应尺寸）
    /// </summary>
    public sealed class ScreenshotColorPickerPopupWindow : IslandWindow
    {
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const uint LWA_ALPHA = 0x00000002;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int DWMWCP_ROUND = 2;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        private readonly ColorPickerOverlay _overlay;
        private readonly FlyoutPresenter _presenter;
        private readonly Grid _rootGrid;
        private readonly DisplayMonitorTopology _topology;

        private bool _hasLastCursorPos;
        private Point _lastScreenCursorPos;
        private bool _isAdjustingSize;
        private bool _lastClickDetailHintVisible = true;
        private Windows.Foundation.Size _cachedLogicalSize;
        private bool _logicalSizeDirty = true;
        private double _lastResolvedScale;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public ScreenshotColorPickerPopupWindow(CanvasDevice device, DisplayMonitorTopology topology)
        {
            _topology = topology;
            ManageCoreWindowPosition = false;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.Manual;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            Backdrop = SystemBackdrop.None;

            _overlay = new ColorPickerOverlay();
            _overlay.Initialize(device);

            _presenter = new FlyoutPresenter
            {
                Content = _overlay,
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Top,
                IsHitTestVisible = false
            };

            if (Windows.UI.Xaml.Application.Current?.Resources != null &&
                Windows.UI.Xaml.Application.Current.Resources.TryGetValue("ColorPickerFlyoutPresenterStyle", out object styleObj) &&
                styleObj is Style style)
            {
                _presenter.Style = style;
            }
            else
            {
                _presenter.Padding = new Thickness(10);
                _presenter.MinWidth = 0;
                _presenter.MinHeight = 0;
                _presenter.MaxWidth = 1200;
                _presenter.MaxHeight = 1200;
                _presenter.CornerRadius = new CornerRadius(8);
                ScrollViewer.SetHorizontalScrollBarVisibility(_presenter, ScrollBarVisibility.Disabled);
                ScrollViewer.SetVerticalScrollBarVisibility(_presenter, ScrollBarVisibility.Disabled);
            }

            _overlay.SizeChanged += (s, e) =>
            {
                var metrics = _overlay.GetLayoutMetrics(_lastClickDetailHintVisible);
                if (e.NewSize.Width >= metrics.ExpectedMinOverlayWidth && e.NewSize.Height >= metrics.ExpectedMinOverlayHeight)
                {
                    _logicalSizeDirty = true;
                    if (_hasLastCursorPos && Visible)
                    {
                        ApplyBoundsForCursor(_lastScreenCursorPos, showWindow: false);
                    }
                }
            };

            _presenter.SizeChanged += (s, e) =>
            {
                var metrics = _overlay.GetLayoutMetrics(_lastClickDetailHintVisible);
                if (e.NewSize.Width >= metrics.ExpectedMinOverlayWidth && e.NewSize.Height >= metrics.ExpectedMinOverlayHeight)
                {
                    _cachedLogicalSize = e.NewSize;
                    _logicalSizeDirty = false;
                }
                else
                {
                    // 模板未展开或被小窗口裁剪时绝不缓存假尺寸，防止死锁在 100x100
                    _logicalSizeDirty = true;
                }
                if (_hasLastCursorPos && Visible)
                {
                    ApplyBoundsForCursor(_lastScreenCursorPos, showWindow: false);
                }
            };

            _rootGrid = new Grid
            {
                Background = new SolidColorBrush(Colors.Transparent),
                IsHitTestVisible = false
            };
            _rootGrid.Children.Add(_presenter);

            Content = _rootGrid;
            ClientSize = new Size(248, 366);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                // 分层窗口需显式设置 LWA_ALPHA = 255，配合 WS_EX_TRANSPARENT 在内核命中测试阶段彻底穿透包括 XAML Island 子桥接窗口在内的鼠标事件
                SetLayeredWindowAttributes(Handle, 0, 255, LWA_ALPHA);
            }
            catch { }
            try
            {
                int pref = DWMWCP_ROUND;
                var handle = GCHandle.Alloc(pref, GCHandleType.Pinned);
                try
                {
                    Win32API.DwmSetWindowAttribute(
                        Handle,
                        (uint)Win32API.DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE,
                        handle.AddrOfPinnedObject(),
                        sizeof(int));
                }
                finally
                {
                    handle.Free();
                }
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST)
            {
                m.Result = new IntPtr(HTTRANSPARENT);
                return;
            }
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_hasLastCursorPos)
            {
                ApplyBoundsForCursor(_lastScreenCursorPos, showWindow: false);
                SchedulePostShowRemeasure();
            }
        }

        private void SchedulePostShowRemeasure()
        {
            _ = _rootGrid.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (IsDisposed || !Visible || !_hasLastCursorPos)
                    return;
                _logicalSizeDirty = true;
                ApplyBoundsForCursor(_lastScreenCursorPos, showWindow: false);
            });
        }

        private double ResolveScale(MonitorSliceInfo fallbackMonitor)
        {
            try
            {
                var xr = _presenter.XamlRoot ?? _rootGrid.XamlRoot;
                if (xr != null && xr.RasterizationScale > 0.1)
                    return xr.RasterizationScale;
            }
            catch { }

            if (IsHandleCreated)
            {
                try
                {
                    uint winDpi = GetDpiForWindow(Handle);
                    if (winDpi > 0)
                        return winDpi / 96.0;
                }
                catch { }
            }

            return fallbackMonitor?.DpiScale > 0.1 ? fallbackMonitor.DpiScale : 1.0;
        }

        private Windows.Foundation.Size MeasureDesiredLogicalSize()
        {
            var metrics = _overlay.GetLayoutMetrics(_lastClickDetailHintVisible);
            if (!_logicalSizeDirty &&
                _cachedLogicalSize.Width >= metrics.ExpectedMinOverlayWidth &&
                _cachedLogicalSize.Height >= metrics.ExpectedMinOverlayHeight)
            {
                return _cachedLogicalSize;
            }

            var unconstrained = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
            _overlay.Measure(unconstrained);
            _presenter.Measure(unconstrained);

            var pad = _presenter.Padding;
            var brd = _presenter.BorderThickness;
            double overlayW = _overlay.DesiredSize.Width + pad.Left + pad.Right + brd.Left + brd.Right;
            double overlayH = _overlay.DesiredSize.Height + pad.Top + pad.Bottom + brd.Top + brd.Bottom;
            double w = Math.Max(_presenter.DesiredSize.Width, overlayW);
            double h = Math.Max(_presenter.DesiredSize.Height, overlayH);

            if (w >= metrics.ExpectedMinOverlayWidth && h >= metrics.ExpectedMinOverlayHeight)
            {
                _cachedLogicalSize = new Windows.Foundation.Size(w, h);
                _logicalSizeDirty = false;
                return _cachedLogicalSize;
            }

            // 模板尚未展开时保持脏标记，绝不缓存假尺寸
            _logicalSizeDirty = true;
            return new Windows.Foundation.Size(
                w >= metrics.ExpectedMinOverlayWidth ? w : metrics.FallbackPresenterWidth,
                h >= metrics.ExpectedMinOverlayHeight ? h : metrics.FallbackPresenterHeight);
        }

        private void ApplyBoundsForCursor(Point screenCursorPos, bool showWindow, bool ensureTopMost = false)
        {
            if (_isAdjustingSize || IsDisposed || !IsHandleCreated)
                return;

            _isAdjustingSize = true;
            try
            {
                var mon = _topology?.FindMonitorAtScreenPoint(screenCursorPos.X, screenCursorPos.Y);
                double scale = ResolveScale(mon);
                _lastResolvedScale = scale;
                var metrics = _overlay.GetLayoutMetrics(_lastClickDetailHintVisible);
                var desired = MeasureDesiredLogicalSize();
                int minW = Math.Max(100, (int)Math.Ceiling(metrics.ExpectedMinOverlayWidth * scale));
                int minH = Math.Max(100, (int)Math.Ceiling(metrics.ExpectedMinOverlayHeight * scale));
                int w = Math.Max(minW, (int)Math.Ceiling(desired.Width * scale));
                int h = Math.Max(minH, (int)Math.Ceiling(desired.Height * scale));
                int offset = (int)Math.Round(22 * scale);

                int x = screenCursorPos.X + offset;
                int y = screenCursorPos.Y + offset;
                if (mon != null)
                {
                    if (x + w + 8 > mon.Left + mon.Width) x = screenCursorPos.X - w - offset;
                    if (y + h + 8 > mon.Top + mon.Height) y = screenCursorPos.Y - h - offset;
                    x = Math.Max(mon.Left + 6, Math.Min(x, mon.Left + mon.Width - w - 6));
                    y = Math.Max(mon.Top + 6, Math.Min(y, mon.Top + mon.Height - h - 6));
                }

                if (!showWindow && !ensureTopMost &&
                    Bounds.X == x && Bounds.Y == y && Bounds.Width == w && Bounds.Height == h)
                {
                    return;
                }

                if (ensureTopMost)
                {
                    uint flags = Win32API.SWP_NOACTIVATE;
                    if (showWindow) flags |= Win32API.SWP_SHOWWINDOW;
                    Win32API.SetWindowPos(Handle, Win32API.HWND_TOPMOST, x, y, w, h, flags);
                }
                else
                {
                    uint flags = Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE;
                    if (showWindow) flags |= Win32API.SWP_SHOWWINDOW;
                    Win32API.SetWindowPos(Handle, IntPtr.Zero, x, y, w, h, flags);
                }
            }
            finally
            {
                _isAdjustingSize = false;
            }
        }

        /// <summary>
        /// 高频 PointerMoved 即时轻量更新已可见浮窗坐标（纯 Win32 SWP_NOSIZE 平移，零 XAML 测量与重绘开销），
        /// 使 30Hz/60Hz 低刷新率显示器下浮窗位置依然紧贴硬件光标，而放大镜 GPU 渲染继续按 VSync 帧合并。
        /// </summary>
        public void UpdatePositionFast(Point screenCursorPos)
        {
            _lastScreenCursorPos = screenCursorPos;
            _hasLastCursorPos = true;

            if (_isAdjustingSize || IsDisposed || !IsHandleCreated || !Visible)
                return;

            var curBounds = Bounds;
            int w = curBounds.Width;
            int h = curBounds.Height;
            if (w < 100 || h < 100)
                return;

            var mon = _topology?.FindMonitorAtScreenPoint(screenCursorPos.X, screenCursorPos.Y);
            double scale = _lastResolvedScale > 0.1 ? _lastResolvedScale : (mon?.DpiScale > 0.1 ? mon.DpiScale : 1.0);
            if (mon != null && mon.DpiScale > 0.1 && Math.Abs(mon.DpiScale - scale) > 0.01)
            {
                scale = mon.DpiScale;
            }

            int offset = (int)Math.Round(22 * scale);
            int x = screenCursorPos.X + offset;
            int y = screenCursorPos.Y + offset;
            if (mon != null)
            {
                if (x + w + 8 > mon.Left + mon.Width) x = screenCursorPos.X - w - offset;
                if (y + h + 8 > mon.Top + mon.Height) y = screenCursorPos.Y - h - offset;
                x = Math.Max(mon.Left + 6, Math.Min(x, mon.Left + mon.Width - w - 6));
                y = Math.Max(mon.Top + 6, Math.Min(y, mon.Top + mon.Height - h - 6));
            }

            if (curBounds.X == x && curBounds.Y == y)
                return;

            Win32API.SetWindowPos(
                Handle,
                IntPtr.Zero,
                x, y, 0, 0,
                Win32API.SWP_NOSIZE | Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
        }

        public bool UpdateSampleAndPosition(
            Point screenCursorPos,
            SampledPixelInfo sample,
            float[] linearGrid,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            ColorValueFormat formatMode,
            SdrColorPeakMode peakMode,
            bool previewSdrLayer = false,
            bool showClickForDetailHint = true,
            MagnifierSelectionBoundaryOverlay? selectionBoundary = null)
        {
            _lastScreenCursorPos = screenCursorPos;
            _hasLastCursorPos = true;

            _overlay.SetClickForDetailHintVisible(showClickForDetailHint);

            bool wasVisible = Visible;
            if (!wasVisible)
            {
                var mon = _topology?.FindMonitorAtScreenPoint(screenCursorPos.X, screenCursorPos.Y);
                if (mon != null)
                {
                    int initX = Math.Max(mon.Left + 6, Math.Min(screenCursorPos.X + 24, mon.Left + Math.Max(6, mon.Width - 260)));
                    int initY = Math.Max(mon.Top + 6, Math.Min(screenCursorPos.Y + 24, mon.Top + Math.Max(6, mon.Height - 370)));
                    Location = new Point(initX, initY);
                }
                Show();
            }

            _overlay.UpdateSample(sample, linearGrid, colorInfo, displayState, formatMode, peakMode, previewSdrLayer: previewSdrLayer);
            _overlay.UpdateSelectionBoundary(selectionBoundary);

            if (_lastClickDetailHintVisible != showClickForDetailHint)
            {
                _lastClickDetailHintVisible = showClickForDetailHint;
                _logicalSizeDirty = true;
                try { _presenter.UpdateLayout(); } catch { }
            }

            ApplyBoundsForCursor(screenCursorPos, showWindow: !wasVisible, ensureTopMost: !wasVisible);
            if (!wasVisible)
            {
                SchedulePostShowRemeasure();
            }
            return !wasVisible;
        }

        public void EnsureTopMostNoActivate()
        {
            if (IsDisposed || !IsHandleCreated || !Visible) return;
            Win32API.SetWindowPos(
                Handle,
                Win32API.HWND_TOPMOST,
                0, 0, 0, 0,
                Win32API.SWP_NOMOVE | Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE | Win32API.SWP_SHOWWINDOW);
        }

        public void UpdateFormatOnly(ColorValueFormat formatMode)
        {
            _overlay?.UpdateFormatOnly(formatMode);
        }

        public void UpdatePeakModeSample(SampledPixelInfo sample, SdrColorPeakMode peakMode)
        {
            _overlay?.UpdatePeakModeSample(sample, peakMode);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _overlay?.DisposeResources();
                Content = null;
            }
            base.Dispose(disposing);
        }
    }
}

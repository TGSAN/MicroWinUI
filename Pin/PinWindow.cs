using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Text;
using MicroWinUI.Capture;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace MicroWinUI.Pin
{
    /// <summary>
    /// 仿 Snipaste 置顶贴图窗口（支持真 HDR/SDR 跨屏自适应 Win2D 渲染、文本/色号矢量卡片、缩放、不透明度、旋转翻转、缩略图、阴影/置顶开关与 XAML 右键菜单）
    /// </summary>
    public sealed class PinWindow : IslandWindow
    {
        public event EventHandler<LoadedImageDocument> OpenInEditorRequested;
        public event EventHandler DestroyAllRequested;

        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int DWMWCP_DONOTROUND = 1;
        private const uint DWMWA_NCRENDERING_POLICY = 2;
        private const int DWMNCRP_DISABLED = 1;
        private const int DWMNCRP_ENABLED = 2;
        private const int WM_CONTEXTMENU = 0x007B;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_KEYMENU = 0xF100;

        private readonly PinPayload _payload;
        private readonly CanvasDevice _device;
        private readonly Win2DImageRenderer _renderer;
        private DisplayMonitorTopology _topology;
        private DisplayColorState _currentDisplay;
        private double _currentDpiScale = 1.0;

        private readonly Grid _rootGrid;
        private readonly Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel _swapChainPanel;
        private readonly Border _hudBorder;
        private readonly TextBlock _hudText;
        private readonly DispatcherTimer _hudTimer;
        private readonly MenuFlyout _contextMenu;
        private readonly ToggleMenuFlyoutItem _topMostItem;
        private readonly ToggleMenuFlyoutItem _shadowItem;
        private readonly ToggleMenuFlyoutItem _thumbnailItem;
        private readonly ToggleMenuFlyoutItem _flipHItem;
        private readonly List<(double Opacity, ToggleMenuFlyoutItem Item)> _opacityMenuItems = new List<(double, ToggleMenuFlyoutItem)>();
        private HashSet<IntPtr> _preMenuVisibleHwnds;

        private double _baseWidthPx;
        private double _baseHeightPx;
        private double _zoomFactor = 1.0;
        private double _windowOpacity = 1.0;
        private bool _isTopMost = true;
        private bool _isShadowEnabled = true;
        private bool _isThumbnailMode = false;
        private Rectangle _preThumbnailBounds;
        private double _preThumbnailZoom = 1.0;

        private int _rotationQuarterTurns = 0; // 0, 1, 2, 3 (顺时针 90° 步进)
        private bool _flipHorizontal = false;
        private CanvasRenderTarget _transformedImageCache;
        private int _cachedTransformKey = -1;

        private bool _isDragging;
        private System.Drawing.Point _dragStartCursor;
        private System.Drawing.Point _dragStartLocation;
        private long _lastLeftPressTick;
        private System.Drawing.Point _lastLeftPressScreenPt;
        private bool _hasLastLeftPress;
        private static readonly ImageColorInfo SdrRelativeRenderColorInfo = new ImageColorInfo
        {
            Kind = ColorEncodingKind.ScRgbLinear,
            LuminanceReference = LuminanceReference.SdrRelative,
            IsHdr = false
        };

        private bool _isDisposed;
        private bool _isSaving;
        private bool _isUpdatingMenuChecks;
        private readonly bool _useSdrSwapChain;

        public bool UsesSdrSwapChain => _useSdrSwapChain;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        public PinWindow(
            PinPayload payload,
            CanvasDevice sharedDevice,
            DisplayMonitorTopology topology,
            Rectangle? preferredBoundsPx = null,
            System.Drawing.Point? preferredCenterScreenPt = null)
        {
            _payload = payload ?? throw new ArgumentNullException(nameof(payload));
            _device = sharedDevice ?? Win2DImageRenderer.GetOrCreateSharedDevice();
            _renderer = new Win2DImageRenderer(_device);
            _topology = topology ?? DisplayMonitorTopology.CaptureCurrent();

            ManageCoreWindowPosition = false;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = _isTopMost;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.Manual;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            Backdrop = SystemBackdrop.None;

            _rootGrid = new Grid
            {
                Background = new SolidColorBrush(Colors.Transparent),
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Stretch,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Stretch
            };

            _swapChainPanel = new Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel
            {
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Stretch,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Stretch
            };

            _hudText = new TextBlock
            {
                FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Colors.White)
            };
            _hudBorder = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(204, 24, 24, 24)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(6),
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Top,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Child = _hudText
            };

            _rootGrid.Children.Add(_swapChainPanel);
            _rootGrid.Children.Add(_hudBorder);

            _rootGrid.PointerPressed += RootGrid_PointerPressed;
            _rootGrid.PointerMoved += RootGrid_PointerMoved;
            _rootGrid.PointerReleased += RootGrid_PointerReleased;
            _rootGrid.PointerCanceled += RootGrid_PointerReleased;
            _rootGrid.PointerCaptureLost += (s, e) => { _isDragging = false; };
            _rootGrid.PointerWheelChanged += RootGrid_PointerWheelChanged;
            _rootGrid.RightTapped += (s, e) => e.Handled = true;
            _rootGrid.SizeChanged += (s, e) => RenderNow();

            _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _hudTimer.Tick += (s, e) =>
            {
                _hudTimer.Stop();
                _hudBorder.Visibility = Visibility.Collapsed;
            };

            _contextMenu = BuildContextMenu(out _topMostItem, out _shadowItem, out _thumbnailItem, out _flipHItem);
            this.KeyPreview = true;
            this.KeyDown += PinWindow_KeyDown;

            Content = _rootGrid;

            ComputeInitialGeometry(preferredBoundsPx, preferredCenterScreenPt, out int initX, out int initY, out int initW, out int initH);
            Location = new System.Drawing.Point(initX, initY);
            Size = new System.Drawing.Size(initW, initH);
            UpdateCurrentMonitorDisplay();

            // 无真实 HDR 高光内容的贴图统一走 SDR (BGRA8) 交换链，由 DWM 自动适配各屏 SDR 白点，防止跨屏过曝
            if (_payload.Kind == PinContentKind.Text)
            {
                _useSdrSwapChain = true;
            }
            else if (_payload.Kind == PinContentKind.ColorSwatch)
            {
                _useSdrSwapChain = !(_payload.ColorInfo?.IsHdrColor ?? false);
            }
            else
            {
                var doc = _payload.ImageDocument;
                if (doc == null || !doc.ColorInfo.IsHdr)
                {
                    _useSdrSwapChain = true;
                }
                else
                {
                    float refWhite = ImageEditorPipeline.ResolveSdrReferenceWhiteNits(doc.SdrLayerSettings, _currentDisplay);
                    bool hasHdr = ImageEditorPipeline.ContainsHdrContent(
                        doc.WorkingLinearRgba,
                        doc.ColorInfo.LuminanceReference,
                        refWhite);
                    if (!hasHdr)
                    {
                        _useSdrSwapChain = true;
                        if (doc.ColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits)
                        {
                            ImageEditorPipeline.NormalizeAbsoluteSdrPixelsInPlace(doc.WorkingLinearRgba, refWhite);
                            doc.OriginalFormat = ImageFileFormat.Png;
                            doc.ColorInfo = new ImageColorInfo
                            {
                                Kind = ColorEncodingKind.Srgb,
                                LuminanceReference = LuminanceReference.SdrRelative,
                                IsHdr = false
                            };
                            doc.RebuildGpuBitmap(_device);
                        }
                    }
                    else
                    {
                        _useSdrSwapChain = false;
                    }
                }
            }

            // 贴图仅作只读展示与按需 GPU 回读导出，上传 GPU 后立即释放大块托管 CPU 像素数组
            if (_payload.Kind == PinContentKind.Image && _payload.ImageDocument != null)
            {
                _payload.ImageDocument.ReleaseCpuPixelsKeepGpu(releaseOriginalSdrBase: false);
            }
        }

        private void ComputeInitialGeometry(
            Rectangle? preferredBoundsPx,
            System.Drawing.Point? preferredCenterScreenPt,
            out int x,
            out int y,
            out int w,
            out int h)
        {
            var probePt = preferredBoundsPx.HasValue
                ? new System.Drawing.Point(preferredBoundsPx.Value.Left + preferredBoundsPx.Value.Width / 2, preferredBoundsPx.Value.Top + preferredBoundsPx.Value.Height / 2)
                : (preferredCenterScreenPt ?? Cursor.Position);

            var mon = _topology.FindMonitorAtScreenPoint(probePt.X, probePt.Y) ?? _topology.Monitors[0];
            _currentDpiScale = mon.DpiScale > 0.1 ? mon.DpiScale : 1.0;

            if (_payload.Kind == PinContentKind.Image && _payload.ImageDocument != null)
            {
                _baseWidthPx = Math.Max(16, _payload.ImageDocument.PixelWidth);
                _baseHeightPx = Math.Max(16, _payload.ImageDocument.PixelHeight);
            }
            else if (_payload.Kind == PinContentKind.ColorSwatch)
            {
                _baseWidthPx = Math.Round(240 * _currentDpiScale);
                _baseHeightPx = Math.Round(176 * _currentDpiScale);
            }
            else
            {
                MeasureTextCardBaseSize(_payload.TextContent ?? string.Empty, _currentDpiScale, out _baseWidthPx, out _baseHeightPx);
            }

            if (preferredBoundsPx.HasValue && preferredBoundsPx.Value.Width > 0 && preferredBoundsPx.Value.Height > 0)
            {
                x = preferredBoundsPx.Value.Left;
                y = preferredBoundsPx.Value.Top;
                w = preferredBoundsPx.Value.Width;
                h = preferredBoundsPx.Value.Height;
                _zoomFactor = Math.Max(0.1, Math.Min(8.0, w / Math.Max(1.0, _baseWidthPx)));
                return;
            }

            // 超出屏幕 85% 时自动适度缩小，保证贴图完整可见
            double maxW = mon.Width * 0.85;
            double maxH = mon.Height * 0.85;
            if (_baseWidthPx > maxW || _baseHeightPx > maxH)
            {
                _zoomFactor = Math.Max(0.1, Math.Min(maxW / _baseWidthPx, maxH / _baseHeightPx));
            }
            else
            {
                _zoomFactor = 1.0;
            }

            w = Math.Max(24, (int)Math.Round(_baseWidthPx * _zoomFactor));
            h = Math.Max(24, (int)Math.Round(_baseHeightPx * _zoomFactor));
            x = probePt.X - w / 2;
            y = probePt.Y - h / 2;

            var screen = Screen.FromPoint(probePt);
            var wa = screen.WorkingArea;
            x = Math.Max(wa.Left + 8, Math.Min(x, wa.Right - w - 8));
            y = Math.Max(wa.Top + 8, Math.Min(y, wa.Bottom - h - 8));
        }

        private void MeasureTextCardBaseSize(string text, double dpiScale, out double w, out double h)
        {
            float fontSize = (float)(15.0 * dpiScale);
            float maxTextW = (float)(620.0 * dpiScale);
            float padX = (float)(18.0 * dpiScale);
            float padY = (float)(14.0 * dpiScale);

            try
            {
                using (var tf = new CanvasTextFormat
                {
                    FontFamily = "Microsoft YaHei UI",
                    FontSize = fontSize,
                    WordWrapping = CanvasWordWrapping.Wrap
                })
                using (var layout = new CanvasTextLayout(_device, text, tf, maxTextW, (float)(2000.0 * dpiScale)))
                {
                    double tw = Math.Max(layout.LayoutBounds.Width, layout.LayoutBoundsIncludingTrailingWhitespace.Width);
                    double th = Math.Max(layout.LayoutBounds.Height, layout.LayoutBoundsIncludingTrailingWhitespace.Height);
                    w = Math.Max(140.0 * dpiScale, Math.Ceiling(tw + padX * 2.0));
                    h = Math.Max(56.0 * dpiScale, Math.Ceiling(th + padY * 2.0));
                    return;
                }
            }
            catch
            {
                w = 320 * dpiScale;
                h = 120 * dpiScale;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyShadowChrome();
            ApplyTopMostState();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // IslandForm_Load 会切换 AutoScaleMode=Dpi，此处再次锁定物理像素尺寸
            if (!IsDisposed && IsHandleCreated)
            {
                Win32API.SetWindowPos(
                    Handle,
                    _isTopMost ? Win32API.HWND_TOPMOST : Win32API.HWND_NOTOPMOST,
                    Location.X,
                    Location.Y,
                    Width,
                    Height,
                    Win32API.SWP_SHOWWINDOW);
                ApplyShadowChrome();
            }
            UpdateCurrentMonitorDisplay();
            RenderNow();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CONTEXTMENU)
            {
                return;
            }
            if (m.Msg == WM_SYSCOMMAND && (m.WParam.ToInt64() & 0xFFF0) == SC_KEYMENU)
            {
                return;
            }
            base.WndProc(ref m);
        }

        private void ApplyShadowChrome()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                // 始终保持直角（开启阴影时也不使用 Win11 圆角裁切）
                int pref = DWMWCP_DONOTROUND;
                var prefHandle = GCHandle.Alloc(pref, GCHandleType.Pinned);
                try
                {
                    Win32API.DwmSetWindowAttribute(
                        Handle,
                        (uint)Win32API.DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE,
                        prefHandle.AddrOfPinnedObject(),
                        sizeof(int));
                }
                finally
                {
                    prefHandle.Free();
                }

                int policy = _isShadowEnabled ? DWMNCRP_ENABLED : DWMNCRP_DISABLED;
                var policyHandle = GCHandle.Alloc(policy, GCHandleType.Pinned);
                try
                {
                    Win32API.DwmSetWindowAttribute(
                        Handle,
                        DWMWA_NCRENDERING_POLICY,
                        policyHandle.AddrOfPinnedObject(),
                        sizeof(int));
                }
                finally
                {
                    policyHandle.Free();
                }

                var margins = _isShadowEnabled
                    ? new Win32API.MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = 0, cyBottomHeight = 1 }
                    : new Win32API.MARGINS(0);
                Win32API.DwmExtendFrameIntoClientArea(Handle, in margins);

                Win32API.SetWindowPos(
                    Handle,
                    IntPtr.Zero,
                    0, 0, 0, 0,
                    Win32API.SWP_FRAMECHANGED | Win32API.SWP_NOMOVE | Win32API.SWP_NOSIZE | Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
            }
            catch { }
        }

        private void ApplyTopMostState()
        {
            TopMost = _isTopMost;
            if (IsDisposed || !IsHandleCreated) return;
            Win32API.SetWindowPos(
                Handle,
                _isTopMost ? Win32API.HWND_TOPMOST : Win32API.HWND_NOTOPMOST,
                0, 0, 0, 0,
                Win32API.SWP_NOMOVE | Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE);
        }

        private void UpdateCurrentMonitorDisplay()
        {
            var center = new System.Drawing.Point(Left + Width / 2, Top + Height / 2);
            var mon = _topology?.FindMonitorAtScreenPoint(center.X, center.Y);
            if (mon != null)
            {
                _currentDisplay = mon.ColorState ?? DisplayColorState.CreateSimulatedSdr();
                _currentDpiScale = mon.DpiScale > 0.1 ? mon.DpiScale : 1.0;
            }
            else
            {
                _currentDisplay = DisplayColorState.CreateSimulatedSdr();
                try
                {
                    if (IsHandleCreated)
                    {
                        uint dpi = GetDpiForWindow(Handle);
                        if (dpi > 0) _currentDpiScale = dpi / 96.0;
                    }
                }
                catch { }
            }
        }

        private void ShowHud(string text)
        {
            _hudText.Text = text;
            _hudBorder.Visibility = Visibility.Visible;
            _hudTimer.Stop();
            _hudTimer.Start();
        }

        private void GetEffectiveRotatedBaseSize(out double bw, out double bh)
        {
            if (_rotationQuarterTurns % 2 == 1)
            {
                bw = _baseHeightPx;
                bh = _baseWidthPx;
            }
            else
            {
                bw = _baseWidthPx;
                bh = _baseHeightPx;
            }
        }

        private CanvasBitmap EnsureTransformedImageBitmap()
        {
            var doc = _payload.ImageDocument;
            if (doc == null) return null;

            int key = (_rotationQuarterTurns & 3) | (_flipHorizontal ? 4 : 0);
            if (key == 0)
            {
                return doc.ActiveDisplayGpuBitmap;
            }

            if (_transformedImageCache != null && _cachedTransformKey == key)
            {
                return _transformedImageCache;
            }

            _transformedImageCache?.Dispose();
            _transformedImageCache = null;

            var src = doc.ActiveDisplayGpuBitmap;
            if (src == null) return null;

            int srcW = doc.PixelWidth;
            int srcH = doc.PixelHeight;
            int dstW = (_rotationQuarterTurns % 2 == 1) ? srcH : srcW;
            int dstH = (_rotationQuarterTurns % 2 == 1) ? srcW : srcH;

            var rt = new CanvasRenderTarget(_device, dstW, dstH, 96.0f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
            using (var ds = rt.CreateDrawingSession())
            {
                ds.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0));
                var cx = srcW * 0.5f;
                var cy = srcH * 0.5f;
                var mat = Matrix3x2.CreateTranslation(-cx, -cy);
                if (_flipHorizontal)
                {
                    mat *= Matrix3x2.CreateScale(-1.0f, 1.0f);
                }
                if (_rotationQuarterTurns != 0)
                {
                    float rad = _rotationQuarterTurns * (float)(Math.PI * 0.5);
                    mat *= Matrix3x2.CreateRotation(rad);
                }
                mat *= Matrix3x2.CreateTranslation(dstW * 0.5f, dstH * 0.5f);
                ds.Transform = mat;
                ds.DrawImage(src, 0, 0);
            }

            _transformedImageCache = rt;
            _cachedTransformKey = key;
            return rt;
        }

        private void RenderNow()
        {
            if (_isDisposed || !IsHandleCreated || Width <= 0 || Height <= 0) return;

            double logicalW = _rootGrid.ActualWidth > 0 ? _rootGrid.ActualWidth : (Width / _currentDpiScale);
            double logicalH = _rootGrid.ActualHeight > 0 ? _rootGrid.ActualHeight : (Height / _currentDpiScale);
            if (logicalW <= 0 || logicalH <= 0) return;

            var disp = _currentDisplay ?? DisplayColorState.CreateSimulatedSdr();

            if (_payload.Kind == PinContentKind.Image && _payload.ImageDocument != null)
            {
                var doc = _payload.ImageDocument;
                var bmp = EnsureTransformedImageBitmap();
                if (bmp == null) return;
                var renderColorInfo = (_useSdrSwapChain && doc.ColorInfo.IsHdr) ? SdrRelativeRenderColorInfo : doc.ColorInfo;

                if (_isThumbnailMode)
                {
                    // 缩略图模式居中裁切铺满方形窗口
                    int pxW = Math.Max(16, Width);
                    int pxH = Math.Max(16, Height);
                    double srcW = bmp.SizeInPixels.Width;
                    double srcH = bmp.SizeInPixels.Height;
                    double side = Math.Min(srcW, srcH);
                    var srcRect = new Rect((srcW - side) * 0.5, (srcH - side) * 0.5, side, side);

                    using (var thumbRt = new CanvasRenderTarget(_device, pxW, pxH, 96.0f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
                    {
                        using (var ds = thumbRt.CreateDrawingSession())
                        {
                            ds.Clear(Colors.Transparent);
                            ds.DrawImage(bmp, new Rect(0, 0, pxW, pxH), srcRect);
                        }
                        _renderer.RenderSliceToPanel(
                            _swapChainPanel,
                            thumbRt,
                            renderColorInfo,
                            disp,
                            pxW,
                            pxH,
                            logicalW,
                            logicalH,
                            drawCheckerboard: doc.HasAlpha,
                            syncVBlank: false,
                            forceSdrSwapChain: _useSdrSwapChain);
                    }
                }
                else
                {
                    _renderer.RenderSliceToPanel(
                        _swapChainPanel,
                        bmp,
                        renderColorInfo,
                        disp,
                        Math.Max(1, Width),
                        Math.Max(1, Height),
                        logicalW,
                        logicalH,
                        drawCheckerboard: doc.HasAlpha,
                        syncVBlank: false,
                        forceSdrSwapChain: _useSdrSwapChain);
                }
                return;
            }

            // 色号卡片 / 文本卡片统一走 Win2D FP16 离屏绘制 -> RenderSliceToPanel（HDR 屏支持超亮浮点色号真 HDR 显示）
            RenderCardWithWin2D(disp, logicalW, logicalH);
        }

        private void RenderCardWithWin2D(DisplayColorState disp, double logicalW, double logicalH)
        {
            int pxW = Math.Max(16, Width);
            int pxH = Math.Max(16, Height);
            bool isHdrColorCard = _payload.Kind == PinContentKind.ColorSwatch && (_payload.ColorInfo?.IsHdrColor ?? false);

            var cardColorInfo = isHdrColorCard
                ? new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true
                }
                : new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };

            float uiScale = (isHdrColorCard && disp.IsHdrDisplay && disp.SdrWhiteLevelInNits > 0)
                ? (disp.SdrWhiteLevelInNits / 80.0f)
                : 1.0f;

            using (var rt = new CanvasRenderTarget(_device, pxW, pxH, 96.0f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    if (_payload.Kind == PinContentKind.ColorSwatch && _payload.ColorInfo != null)
                    {
                        DrawColorSwatchCard(ds, _payload.ColorInfo, pxW, pxH, uiScale, isHdrColorCard);
                    }
                    else
                    {
                        DrawTextCard(ds, _payload.TextContent ?? string.Empty, pxW, pxH, uiScale);
                    }
                }

                _renderer.RenderSliceToPanel(
                    _swapChainPanel,
                    rt,
                    cardColorInfo,
                    disp,
                    pxW,
                    pxH,
                    logicalW,
                    logicalH,
                    drawCheckerboard: false,
                    syncVBlank: false,
                    forceSdrSwapChain: _useSdrSwapChain);
            }
        }

        private void DrawColorSwatchCard(CanvasDrawingSession ds, ParsedColorCode info, int pxW, int pxH, float uiScale, bool isHdr)
        {
            var colorVec = isHdr
                ? new Vector4(info.LinearR, info.LinearG, info.LinearB, 1.0f)
                : new Vector4(info.LinearR * uiScale, info.LinearG * uiScale, info.LinearB * uiScale, 1.0f);

            using (var swatchBrush = CanvasSolidColorBrush.CreateHdr(ds, colorVec))
            {
                ds.FillRectangle(new Rect(0, 0, pxW, pxH), swatchBrush);
            }

            if (_isThumbnailMode)
            {
                using (var borderBrush = CanvasSolidColorBrush.CreateHdr(ds, new Vector4(0.5f * uiScale, 0.5f * uiScale, 0.5f * uiScale, 0.45f)))
                {
                    ds.DrawRectangle(new Rect(0.5, 0.5, Math.Max(0, pxW - 1), Math.Max(0, pxH - 1)), borderBrush, 1.0f);
                }
                return;
            }

            float barH = (float)Math.Max(34, pxH * 0.30);
            float barTop = pxH - barH;
            using (var barBrush = CanvasSolidColorBrush.CreateHdr(ds, new Vector4(0.02f * uiScale, 0.02f * uiScale, 0.02f * uiScale, 0.80f)))
            using (var whiteBrush = CanvasSolidColorBrush.CreateHdr(ds, new Vector4(uiScale, uiScale, uiScale, 1.0f)))
            using (var subBrush = CanvasSolidColorBrush.CreateHdr(ds, new Vector4(0.82f * uiScale, 0.82f * uiScale, 0.82f * uiScale, 0.92f)))
            using (var titleFmt = new CanvasTextFormat { FontFamily = "Consolas", FontSize = (float)Math.Max(11, barH * 0.30), FontWeight = FontWeights.SemiBold })
            using (var subFmt = new CanvasTextFormat { FontFamily = "Consolas", FontSize = (float)Math.Max(9.5, barH * 0.21) })
            {
                ds.FillRectangle(new Rect(0, barTop, pxW, barH), barBrush);
                float padX = (float)Math.Max(8, pxW * 0.05);
                string primary = info.IsHdrColor ? info.FloatScRgbText : info.HexText;
                string secondary = info.IsHdrColor
                    ? $"{info.LuminanceNits:0.#} nits · HDR"
                    : $"{info.RgbText}";
                ds.DrawText(primary, padX, barTop + barH * 0.14f, whiteBrush, titleFmt);
                ds.DrawText(secondary, padX, barTop + barH * 0.54f, subBrush, subFmt);
            }
        }

        private void DrawTextCard(CanvasDrawingSession ds, string text, int pxW, int pxH, float uiScale)
        {
            bool dark = ActualTheme == ElementTheme.Dark;
            Vector4 bg = dark
                ? new Vector4(0.025f * uiScale, 0.025f * uiScale, 0.028f * uiScale, 0.97f)
                : new Vector4(0.97f * uiScale, 0.97f * uiScale, 0.98f * uiScale, 0.98f);
            Vector4 border = dark
                ? new Vector4(0.25f * uiScale, 0.25f * uiScale, 0.28f * uiScale, 0.65f)
                : new Vector4(0.15f * uiScale, 0.15f * uiScale, 0.18f * uiScale, 0.25f);
            Vector4 fg = dark
                ? new Vector4(0.95f * uiScale, 0.95f * uiScale, 0.95f * uiScale, 1.0f)
                : new Vector4(0.04f * uiScale, 0.04f * uiScale, 0.05f * uiScale, 1.0f);

            using (var bgBrush = CanvasSolidColorBrush.CreateHdr(ds, bg))
            using (var borderBrush = CanvasSolidColorBrush.CreateHdr(ds, border))
            using (var fgBrush = CanvasSolidColorBrush.CreateHdr(ds, fg))
            {
                ds.FillRectangle(new Rect(0, 0, pxW, pxH), bgBrush);
                ds.DrawRectangle(new Rect(0.5, 0.5, Math.Max(0, pxW - 1), Math.Max(0, pxH - 1)), borderBrush, 1.0f);

                float scale = (float)Math.Max(0.1, _zoomFactor);
                float fontSize = (float)(15.0 * _currentDpiScale * scale);
                float padX = (float)(18.0 * _currentDpiScale * scale);
                float padY = (float)(14.0 * _currentDpiScale * scale);
                float maxW = Math.Max(20.0f, pxW - padX * 2.0f);

                using (var tf = new CanvasTextFormat
                {
                    FontFamily = "Microsoft YaHei UI",
                    FontSize = _isThumbnailMode ? Math.Max(8.0f, (float)(10.0 * _currentDpiScale)) : fontSize,
                    WordWrapping = CanvasWordWrapping.Wrap
                })
                using (var layout = new CanvasTextLayout(ds, text, tf, maxW, Math.Max(20.0f, pxH - padY * 2.0f)))
                {
                    ds.DrawTextLayout(layout, padX, padY, fgBrush);
                }
            }
        }

        private void ApplyZoomAtScreenPoint(double targetZoom, System.Drawing.Point anchorScreenPt)
        {
            if (_isThumbnailMode)
            {
                ToggleThumbnailMode();
            }

            double clamped = Math.Max(0.1, Math.Min(8.0, targetZoom));
            GetEffectiveRotatedBaseSize(out double bw, out double bh);
            int newW = Math.Max(24, (int)Math.Round(bw * clamped));
            int newH = Math.Max(24, (int)Math.Round(bh * clamped));

            double rx = Width > 0 ? (anchorScreenPt.X - Left) / (double)Width : 0.5;
            double ry = Height > 0 ? (anchorScreenPt.Y - Top) / (double)Height : 0.5;
            int newX = (int)Math.Round(anchorScreenPt.X - rx * newW);
            int newY = (int)Math.Round(anchorScreenPt.Y - ry * newH);

            _zoomFactor = clamped;
            Win32API.SetWindowPos(Handle, IntPtr.Zero, newX, newY, newW, newH, Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
            UpdateCurrentMonitorDisplay();
            RenderNow();
            ShowHud($"{(int)Math.Round(_zoomFactor * 100)}%");
        }

        private void SetPinOpacity(double opacity)
        {
            _windowOpacity = Math.Max(0.2, Math.Min(1.0, opacity));
            try { this.Opacity = _windowOpacity; } catch { }
            SyncMenuCheckStates();
            ShowHud($"透明度 {(int)Math.Round(_windowOpacity * 100)}%");
        }

        private void ToggleThumbnailMode()
        {
            if (!_isThumbnailMode)
            {
                _preThumbnailBounds = Bounds;
                _preThumbnailZoom = _zoomFactor;
                _isThumbnailMode = true;
                int side = Math.Max(48, (int)Math.Round(64 * _currentDpiScale));
                int cx = Left + Width / 2;
                int cy = Top + Height / 2;
                Win32API.SetWindowPos(Handle, IntPtr.Zero, cx - side / 2, cy - side / 2, side, side, Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
                ShowHud("缩略图");
            }
            else
            {
                _isThumbnailMode = false;
                _zoomFactor = _preThumbnailZoom;
                Win32API.SetWindowPos(
                    Handle, IntPtr.Zero,
                    _preThumbnailBounds.X, _preThumbnailBounds.Y,
                    Math.Max(24, _preThumbnailBounds.Width), Math.Max(24, _preThumbnailBounds.Height),
                    Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
                ShowHud($"{(int)Math.Round(_zoomFactor * 100)}%");
            }
            SyncMenuCheckStates();
            RenderNow();
        }

        private void RotateQuarterTurns(int delta)
        {
            if (_payload.Kind != PinContentKind.Image) return;
            _rotationQuarterTurns = ((_rotationQuarterTurns + delta) % 4 + 4) % 4;
            _cachedTransformKey = -1;
            if (!_isThumbnailMode)
            {
                int cx = Left + Width / 2;
                int cy = Top + Height / 2;
                GetEffectiveRotatedBaseSize(out double bw, out double bh);
                int newW = Math.Max(24, (int)Math.Round(bw * _zoomFactor));
                int newH = Math.Max(24, (int)Math.Round(bh * _zoomFactor));
                Win32API.SetWindowPos(Handle, IntPtr.Zero, cx - newW / 2, cy - newH / 2, newW, newH, Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
            }
            RenderNow();
        }

        private void ToggleFlipHorizontal()
        {
            if (_payload.Kind != PinContentKind.Image) return;
            _flipHorizontal = !_flipHorizontal;
            _cachedTransformKey = -1;
            SyncMenuCheckStates();
            RenderNow();
        }

        public void SetTopMostEnabled(bool enabled)
        {
            _isTopMost = enabled;
            ApplyTopMostState();
            SyncMenuCheckStates();
            ShowHud(enabled ? "已置顶" : "已取消置顶");
        }

        public void SetShadowEnabled(bool enabled)
        {
            _isShadowEnabled = enabled;
            ApplyShadowChrome();
            SyncMenuCheckStates();
            ShowHud(enabled ? "阴影已开启" : "阴影已关闭");
        }

        private LoadedImageDocument BuildExportableDocumentForCopyOrSave(bool createGpuBitmap = true)
        {
            if (_payload.Kind == PinContentKind.Image && _payload.ImageDocument != null)
            {
                var doc = _payload.ImageDocument;
                var bmp = EnsureTransformedImageBitmap();
                if (bmp == null) return null;

                int w = (int)bmp.SizeInPixels.Width;
                int h = (int)bmp.SizeInPixels.Height;
                float[] lin = ExtractLinearRgbaFromBitmap(bmp, w, h);

                var outDoc = new LoadedImageDocument(
                    doc.OriginalFormat,
                    w,
                    h,
                    lin,
                    doc.ColorInfo.Clone(),
                    createGpuBitmap ? _device : null,
                    calculateLuminanceStats: createGpuBitmap)
                {
                    DpiX = doc.DpiX,
                    DpiY = doc.DpiY,
                    ExifBytes = doc.ExifBytes,
                    HasAlpha = doc.HasAlpha
                };
                if (_rotationQuarterTurns == 0 && !_flipHorizontal && doc.OriginalSdrBaseLinearRgba != null)
                {
                    float[] copy = new float[doc.OriginalSdrBaseLinearRgba.Length];
                    Buffer.BlockCopy(doc.OriginalSdrBaseLinearRgba, 0, copy, 0, copy.Length * sizeof(float));
                    outDoc.SetOriginalSdrBase(copy);
                }
                return outDoc;
            }

            // 文本 / 色号卡片渲染成干净位图导出（HDR 色号保留 HDR！）
            int pxW = Math.Max(16, (int)Math.Round(_baseWidthPx));
            int pxH = Math.Max(16, (int)Math.Round(_baseHeightPx));
            bool isHdrColor = _payload.Kind == PinContentKind.ColorSwatch && (_payload.ColorInfo?.IsHdrColor ?? false);
            var info = isHdrColor
                ? new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true
                }
                : new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };

            using (var rt = new CanvasRenderTarget(_device, pxW, pxH, 96.0f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    if (_payload.Kind == PinContentKind.ColorSwatch && _payload.ColorInfo != null)
                    {
                        DrawColorSwatchCard(ds, _payload.ColorInfo, pxW, pxH, 1.0f, isHdrColor);
                    }
                    else
                    {
                        DrawTextCard(ds, _payload.TextContent ?? string.Empty, pxW, pxH, 1.0f);
                    }
                }
                float[] lin = ExtractLinearRgbaFromBitmap(rt, pxW, pxH);
                return new LoadedImageDocument(
                    isHdrColor ? ImageFileFormat.UltraHdrPng : ImageFileFormat.Png,
                    pxW,
                    pxH,
                    lin,
                    info,
                    createGpuBitmap ? _device : null,
                    calculateLuminanceStats: createGpuBitmap);
            }
        }

        private static float[] ExtractLinearRgbaFromBitmap(CanvasBitmap bmp, int w, int h)
        {
            byte[] fp16Bytes = bmp.GetPixelBytes();
            return ColorMath.UnpackFp16PremulToLinearStraight(fp16Bytes, w, h);
        }

        private async Task CopyImageAsync()
        {
            try
            {
                using (var exportDoc = BuildExportableDocumentForCopyOrSave(createGpuBitmap: false))
                {
                    if (exportDoc == null) return;
                    bool ok = await ImageSaveHelper.CopyDocumentToClipboardAsync(
                        exportDoc,
                        Array.Empty<Windows.UI.Input.Inking.InkStroke>(),
                        Array.Empty<long>(),
                        Array.Empty<VectorAnnotation>(),
                        exportDoc.PixelWidth,
                        exportDoc.PixelHeight,
                        _currentDisplay ?? DisplayColorState.CreateSimulatedSdr(),
                        _device);
                    if (ok) ShowHud("已复制图像");
                }
            }
            catch (Exception ex)
            {
                ShowHud($"复制失败");
                System.Diagnostics.Debug.WriteLine($"贴图复制图像失败: {ex.Message}");
            }
        }

        private void CopyTextOrColor()
        {
            string txt = _payload.Kind == PinContentKind.ColorSwatch
                ? (_payload.ColorInfo?.OriginalText ?? string.Empty)
                : (_payload.TextContent ?? string.Empty);
            if (!string.IsNullOrEmpty(txt))
            {
                ColorDetailWindow.TrySetClipboardText(txt);
                ShowHud(_payload.Kind == PinContentKind.ColorSwatch ? "已复制色号" : "已复制文本");
            }
        }

        private async Task SaveImageAsync()
        {
            if (_isSaving) return;
            _isSaving = true;
            try
            {
                using (var exportDoc = BuildExportableDocumentForCopyOrSave(createGpuBitmap: false))
                {
                    if (exportDoc == null) return;
                    string stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
                    var res = await ImageSaveHelper.SaveDocumentInteractiveAsync(
                        this,
                        exportDoc,
                        Array.Empty<Windows.UI.Input.Inking.InkStroke>(),
                        Array.Empty<long>(),
                        Array.Empty<VectorAnnotation>(),
                        exportDoc.PixelWidth,
                        exportDoc.PixelHeight,
                        _currentDisplay ?? DisplayColorState.CreateSimulatedSdr(),
                        _device,
                        $"Pin_{stamp}");
                    if (res.Saved) ShowHud("已保存");
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"保存贴图失败:\n{ex.Message}", "保存错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _isSaving = false;
            }
        }

        private void OpenInEditor()
        {
            if (_payload.Kind != PinContentKind.Image || _payload.ImageDocument == null) return;
            var exportDoc = BuildExportableDocumentForCopyOrSave(createGpuBitmap: true);
            if (exportDoc != null)
            {
                OpenInEditorRequested?.Invoke(this, exportDoc);
            }
        }

        private MenuFlyout BuildContextMenu(
            out ToggleMenuFlyoutItem topMostItem,
            out ToggleMenuFlyoutItem shadowItem,
            out ToggleMenuFlyoutItem thumbnailItem,
            out ToggleMenuFlyoutItem flipHItem)
        {
            var menu = new MenuFlyout
            {
                ShouldConstrainToRootBounds = false
            };

            var copyImg = new MenuFlyoutItem
            {
                Text = "复制图像",
                Icon = new FontIcon { Glyph = "\uE8C8" },
                KeyboardAcceleratorTextOverride = "Ctrl+C"
            };
            copyImg.Click += async (s, e) => await CopyImageAsync();
            menu.Items.Add(copyImg);

            if (_payload.Kind == PinContentKind.Text || (_payload.Kind == PinContentKind.Image && _payload.HasTextContent))
            {
                var copyTxt = new MenuFlyoutItem
                {
                    Text = "复制文本",
                    Icon = new FontIcon { Glyph = "\uE8C1" }
                };
                copyTxt.Click += (s, e) => CopyTextOrColor();
                menu.Items.Add(copyTxt);
            }

            var saveImg = new MenuFlyoutItem
            {
                Text = "保存图像...",
                Icon = new FontIcon { Glyph = "\uE74E" },
                KeyboardAcceleratorTextOverride = "Ctrl+S"
            };
            saveImg.Click += async (s, e) => await SaveImageAsync();
            menu.Items.Add(saveImg);

            if (_payload.Kind == PinContentKind.Image)
            {
                var editItem = new MenuFlyoutItem
                {
                    Text = "在编辑器中打开",
                    Icon = new FontIcon { Glyph = "\uE70F" }
                };
                editItem.Click += (s, e) => OpenInEditor();
                menu.Items.Add(editItem);
            }

            if (_payload.Kind == PinContentKind.ColorSwatch && _payload.ColorInfo != null)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                foreach (var entry in _payload.ColorInfo.GetCopyFormatEntries())
                {
                    string val = entry.CopyValue;
                    var item = new MenuFlyoutItem
                    {
                        Text = entry.Label
                    };
                    item.Click += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(val))
                        {
                            ColorDetailWindow.TrySetClipboardText(val);
                            ShowHud($"已复制 {val}");
                        }
                    };
                    menu.Items.Add(item);
                }
            }

            menu.Items.Add(new MenuFlyoutSeparator());

            var viewSub = new MenuFlyoutSubItem
            {
                Text = "视图与变换",
                Icon = new FontIcon { Glyph = "\uE7AD" }
            };
            var resetZoom = new MenuFlyoutItem
            {
                Text = "恢复 100% 大小",
                KeyboardAcceleratorTextOverride = "0"
            };
            resetZoom.Click += (s, e) => ApplyZoomAtScreenPoint(1.0, new System.Drawing.Point(Left + Width / 2, Top + Height / 2));
            viewSub.Items.Add(resetZoom);

            thumbnailItem = new ToggleMenuFlyoutItem
            {
                Text = "缩略图模式",
                IsChecked = _isThumbnailMode
            };
            thumbnailItem.Click += (s, e) => ToggleThumbnailMode();
            viewSub.Items.Add(thumbnailItem);

            if (_payload.Kind == PinContentKind.Image)
            {
                viewSub.Items.Add(new MenuFlyoutSeparator());
                var rotR = new MenuFlyoutItem { Text = "向右旋转 90°", KeyboardAcceleratorTextOverride = "2" };
                rotR.Click += (s, e) => RotateQuarterTurns(1);
                var rotL = new MenuFlyoutItem { Text = "向左旋转 90°", KeyboardAcceleratorTextOverride = "1" };
                rotL.Click += (s, e) => RotateQuarterTurns(-1);
                flipHItem = new ToggleMenuFlyoutItem { Text = "水平翻转", IsChecked = _flipHorizontal };
                flipHItem.Click += (s, e) => ToggleFlipHorizontal();
                viewSub.Items.Add(rotR);
                viewSub.Items.Add(rotL);
                viewSub.Items.Add(flipHItem);
            }
            else
            {
                flipHItem = null;
            }
            menu.Items.Add(viewSub);

            var opacitySub = new MenuFlyoutSubItem
            {
                Text = "不透明度",
                Icon = new FontIcon { Glyph = "\uE793" }
            };
            double[] levels = { 1.0, 0.9, 0.75, 0.5, 0.3 };
            _opacityMenuItems.Clear();
            foreach (double lv in levels)
            {
                double captured = lv;
                var item = new ToggleMenuFlyoutItem
                {
                    Text = $"{(int)Math.Round(captured * 100)}%",
                    IsChecked = Math.Abs(_windowOpacity - captured) < 0.02
                };
                item.Click += (s, e) => SetPinOpacity(captured);
                _opacityMenuItems.Add((captured, item));
                opacitySub.Items.Add(item);
            }
            menu.Items.Add(opacitySub);

            menu.Items.Add(new MenuFlyoutSeparator());

            topMostItem = new ToggleMenuFlyoutItem
            {
                Text = "窗口置顶",
                IsChecked = _isTopMost
            };
            topMostItem.Click += (s, e) => SetTopMostEnabled(!_isTopMost);
            menu.Items.Add(topMostItem);

            shadowItem = new ToggleMenuFlyoutItem
            {
                Text = "窗口阴影",
                IsChecked = _isShadowEnabled
            };
            shadowItem.Click += (s, e) => SetShadowEnabled(!_isShadowEnabled);
            menu.Items.Add(shadowItem);

            var destroyAll = new MenuFlyoutItem
            {
                Text = "销毁全部贴图",
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            destroyAll.Click += (s, e) => DestroyAllRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(destroyAll);

            menu.Items.Add(new MenuFlyoutSeparator());

            var closeItem = new MenuFlyoutItem
            {
                Text = "关闭",
                Icon = new FontIcon { Glyph = "\uE711" },
                KeyboardAcceleratorTextOverride = "Esc"
            };
            closeItem.Click += (s, e) => Close();
            menu.Items.Add(closeItem);

            menu.Opening += (s, e) =>
            {
                ResetCursorToArrow();
                SyncMenuCheckStates();
                _preMenuVisibleHwnds = CaptureCurrentThreadVisibleWindows();
            };
            menu.Opened += (s, e) =>
            {
                ClampOpenMenuPopupToWorkArea();
                _ = _rootGrid.Dispatcher.RunAsync(CoreDispatcherPriority.Low, ClampOpenMenuPopupToWorkArea);
            };
            menu.Closed += (s, e) => _preMenuVisibleHwnds = null;

            return menu;
        }

        private void SyncMenuCheckStates()
        {
            if (_isUpdatingMenuChecks) return;
            _isUpdatingMenuChecks = true;
            try
            {
                if (_topMostItem != null) _topMostItem.IsChecked = _isTopMost;
                if (_shadowItem != null) _shadowItem.IsChecked = _isShadowEnabled;
                if (_thumbnailItem != null) _thumbnailItem.IsChecked = _isThumbnailMode;
                if (_flipHItem != null) _flipHItem.IsChecked = _flipHorizontal;
                for (int i = 0; i < _opacityMenuItems.Count; i++)
                {
                    var pair = _opacityMenuItems[i];
                    pair.Item.IsChecked = Math.Abs(_windowOpacity - pair.Opacity) < 0.025;
                }
            }
            finally
            {
                _isUpdatingMenuChecks = false;
            }
        }

        private void ShowContextMenuAtCursor(Windows.Foundation.Point localPt)
        {
            ResetCursorToArrow();
            try
            {
                _contextMenu.ShowAt(_rootGrid, localPt);
            }
            catch
            {
                try { _contextMenu.ShowAt(_rootGrid); } catch { }
            }
        }

        private static HashSet<IntPtr> CaptureCurrentThreadVisibleWindows()
        {
            var result = new HashSet<IntPtr>();
            try
            {
                uint tid = Win32API.GetCurrentThreadId();
                Win32API.EnumThreadWndProc cb = (hWnd, lParam) =>
                {
                    if (Win32API.IsWindowVisible(hWnd)) result.Add(hWnd);
                    return true;
                };
                Win32API.EnumThreadWindows(tid, cb, IntPtr.Zero);
            }
            catch { }
            return result;
        }

        private void ClampOpenMenuPopupToWorkArea()
        {
            if (IsDisposed || _preMenuVisibleHwnds == null) return;
            IntPtr popupHwnd = IntPtr.Zero;
            try
            {
                uint tid = Win32API.GetCurrentThreadId();
                Win32API.EnumThreadWndProc cb = (hWnd, lParam) =>
                {
                    if (hWnd != Handle && Win32API.IsWindowVisible(hWnd) && !_preMenuVisibleHwnds.Contains(hWnd))
                    {
                        popupHwnd = hWnd;
                        return false;
                    }
                    return true;
                };
                Win32API.EnumThreadWindows(tid, cb, IntPtr.Zero);
            }
            catch { }

            if (popupHwnd == IntPtr.Zero || !Win32API.GetWindowRect(popupHwnd, out var rect)) return;

            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int mw = rect.Right - rect.Left;
            int mh = rect.Bottom - rect.Top;
            if (mw <= 0 || mh <= 0) return;

            int nx = Math.Max(wa.Left + 4, Math.Min(rect.Left, Math.Max(wa.Left + 4, wa.Right - mw - 4)));
            int ny = Math.Max(wa.Top + 4, Math.Min(rect.Top, Math.Max(wa.Top + 4, wa.Bottom - mh - 4)));
            if (nx != rect.Left || ny != rect.Top)
            {
                Win32API.SetWindowPos(popupHwnd, Win32API.HWND_TOPMOST, nx, ny, 0, 0, Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE);
            }
        }

        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(_rootGrid);
            if (pt.Properties.IsRightButtonPressed)
            {
                ShowContextMenuAtCursor(pt.Position);
                e.Handled = true;
                return;
            }
            if (pt.Properties.IsMiddleButtonPressed)
            {
                e.Handled = true;
                BeginInvoke((Action)(() => { if (!IsDisposed) Close(); }));
                return;
            }
            if (!pt.Properties.IsLeftButtonPressed) return;

            var screenPt = Cursor.Position;
            long nowTick = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_hasLastLeftPress)
            {
                double elapsedMs = (nowTick - _lastLeftPressTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                int dx = Math.Abs(screenPt.X - _lastLeftPressScreenPt.X);
                int dy = Math.Abs(screenPt.Y - _lastLeftPressScreenPt.Y);
                if (elapsedMs <= SystemInformation.DoubleClickTime && dx <= 6 && dy <= 6)
                {
                    _hasLastLeftPress = false;
                    ToggleThumbnailMode();
                    e.Handled = true;
                    return;
                }
            }

            _hasLastLeftPress = true;
            _lastLeftPressTick = nowTick;
            _lastLeftPressScreenPt = screenPt;

            _isDragging = true;
            _dragStartCursor = screenPt;
            _dragStartLocation = Location;
            _rootGrid.CapturePointer(e.Pointer);
            e.Handled = true;
        }

        private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDragging) return;
            var cur = Cursor.Position;
            int dx = cur.X - _dragStartCursor.X;
            int dy = cur.Y - _dragStartCursor.Y;
            if (dx * dx + dy * dy > 36)
            {
                _hasLastLeftPress = false;
            }

            int nx = _dragStartLocation.X + dx;
            int ny = _dragStartLocation.Y + dy;
            var prevDisplay = _currentDisplay;
            Win32API.SetWindowPos(Handle, IntPtr.Zero, nx, ny, 0, 0, Win32API.SWP_NOSIZE | Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
            UpdateCurrentMonitorDisplay();
            if (!_useSdrSwapChain &&
                (prevDisplay == null || _currentDisplay == null || prevDisplay.IsHdrDisplay != _currentDisplay.IsHdrDisplay ||
                 Math.Abs(prevDisplay.SdrWhiteLevelInNits - _currentDisplay.SdrWhiteLevelInNits) > 1.0f))
            {
                RenderNow();
            }
            e.Handled = true;
        }

        private void RootGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDragging) return;
            _isDragging = false;
            try { _rootGrid.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
        }

        private void RootGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(_rootGrid);
            int delta = pt.Properties.MouseWheelDelta;
            if (delta == 0) return;

            bool ctrlDown = (System.Windows.Forms.Control.ModifierKeys & Keys.Control) == Keys.Control;
            if (ctrlDown)
            {
                double step = delta > 0 ? 0.05 : -0.05;
                SetPinOpacity(_windowOpacity + step);
            }
            else
            {
                bool altDown = (System.Windows.Forms.Control.ModifierKeys & Keys.Alt) == Keys.Alt;
                double step = altDown ? 0.01 : 0.10;
                int dir = delta > 0 ? 1 : -1;
                double nextZoom = Math.Round((_zoomFactor + dir * step) * 100.0) / 100.0;
                ApplyZoomAtScreenPoint(nextZoom, Cursor.Position);
            }
            e.Handled = true;
        }

        private void PinWindow_KeyDown(object sender, System.Windows.Forms.KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Control && e.KeyCode == Keys.C)
            {
                if (_payload.Kind == PinContentKind.Image) _ = CopyImageAsync();
                else CopyTextOrColor();
                e.Handled = true;
            }
            else if (e.Control && e.KeyCode == Keys.S)
            {
                _ = SaveImageAsync();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.D1)
            {
                RotateQuarterTurns(-1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.D2)
            {
                RotateQuarterTurns(1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.D0)
            {
                ApplyZoomAtScreenPoint(1.0, new System.Drawing.Point(Left + Width / 2, Top + Height / 2));
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Oemplus || e.KeyCode == Keys.Add)
            {
                double step = e.Alt ? 0.01 : 0.10;
                double nextZoom = Math.Round((_zoomFactor + step) * 100.0) / 100.0;
                ApplyZoomAtScreenPoint(nextZoom, new System.Drawing.Point(Left + Width / 2, Top + Height / 2));
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.OemMinus || e.KeyCode == Keys.Subtract)
            {
                double step = e.Alt ? 0.01 : 0.10;
                double nextZoom = Math.Round((_zoomFactor - step) * 100.0) / 100.0;
                ApplyZoomAtScreenPoint(nextZoom, new System.Drawing.Point(Left + Width / 2, Top + Height / 2));
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.T)
            {
                SetTopMostEnabled(!_isTopMost);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.S && !e.Control)
            {
                SetShadowEnabled(!_isShadowEnabled);
                e.Handled = true;
            }
        }

        private static void ResetCursorToArrow()
        {
            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null && (cw.PointerCursor == null || cw.PointerCursor.Type != CoreCursorType.Arrow))
                {
                    cw.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0);
                }
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_isDisposed)
            {
                _isDisposed = true;
                _hudTimer?.Stop();
                try { _contextMenu?.Hide(); } catch { }
                _transformedImageCache?.Dispose();
                _transformedImageCache = null;
                _renderer.DetachPanel(_swapChainPanel);
                _renderer.Dispose();
                _payload?.Dispose();
                Content = null;
            }
            base.Dispose(disposing);
        }
    }
}

using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using MicroWinUI.Capture;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace MicroWinUI.Screenshot
{
    /// <summary>
    /// 截图覆盖层绘制状态快照（供每个屏幕窗口在同一 Win2D Session 内同步渲染切片覆盖层）
    /// </summary>
    public sealed class ScreenshotOverlayRenderState
    {
        public bool HasSelection { get; set; }
        public Rect SelectionVirtualPx { get; set; }
        public bool HasHoverSnapTarget { get; set; }
        public Rect HoverSnapRectVirtualPx { get; set; }
        public Rect HoverSnapTargetRectVirtualPx { get; set; }
        public IReadOnlyList<SnapGuideLine> ActiveSnapGuides { get; set; }
        public bool PreviewSdrLayer { get; set; }
        public bool ShowGpuSelectionSizeBadge { get; set; }

        public VectorAnnotation SelectedAnnotation { get; set; }
        public VectorAnnotation HoveredTextAnnotation { get; set; }
        public VectorAnnotation EditingTextAnnotation { get; set; }
        public bool IsResizingText { get; set; }
        public bool TextCaretVisible { get; set; }
        public int TextSelectionStart { get; set; }
        public int TextSelectionLength { get; set; }
        public string DragBadgeText { get; set; }
        public Point DragBadgeVirtualPx { get; set; }
    }

    /// <summary>
    /// 单个物理屏幕对应的全屏无边框置顶 Win2D 切片覆盖窗口。
    /// 直接从全虚拟桌面 FP16 大图切片渲染，并在同一 Win2D 会话内绘制跨屏笔迹、荧光笔 Multiply、矢量标注与选区 UI。
    /// </summary>
    public sealed class ScreenshotScreenWindow : IslandWindow
    {
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_ACTIVATE = 0x0006;
        private const int WM_WINDOWPOSCHANGING = 0x0046;
        private const int WM_CONTEXTMENU = 0x007B;

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        public bool LockZOrderBelowPopups { get; set; } = false;

        public MonitorSliceInfo Monitor { get; }
        public CanvasRenderTarget BaseSliceBitmap { get; private set; }
        public Win2DImageRenderer Renderer { get; }

        private readonly ScreenshotSessionController _controller;
        private readonly CanvasDevice _sharedDevice;
        private readonly Grid _rootGrid;
        private readonly Grid _inputLayer;
        private readonly Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel _swapChainPanel;
        private readonly Windows.UI.Xaml.Controls.TextBox _imeTextBox;
        private FlyoutPresenter _colorPickerPresenter;
        private ColorPickerOverlay _colorPickerOverlay;
        private Windows.Foundation.Size _cachedColorPickerDipSize;
        private bool _colorPickerSizeDirty = true;
        private bool _lastColorPickerClickHint = true;
        private float _lastColorPickerTransX = float.NaN;
        private float _lastColorPickerTransY = float.NaN;
        private System.Drawing.Point _lastColorPickerScreenPt;
        private bool _hasLastColorPickerScreenPt;
        private bool _isSyncingImeText = false;
        private bool _isPointerCaptured = false;
        private bool _isRightButtonCaptured = false;

        // 覆盖层热路径复用对象
        private readonly Vector2[] _handlePtsBuf = new Vector2[8];
        private CanvasTextFormat _hoverBadgeTextFormat;
        private CanvasTextFormat _dragBadgeTextFormat;
        private CanvasStrokeStyle _dashedBoxStrokeStyle;
        private CanvasStrokeStyle _guideDashStrokeStyle;
        private CanvasStrokeStyle _roundCapStrokeStyle;

        // 本地脏屏跳过判定状态（多屏时跳过未变化副屏的整屏 GPU 重绘与 Present）
        private bool _hasRenderedOnce;
        private double _lastLogicalW;
        private double _lastLogicalH;
        private bool _lastPreviewSdrLayer;
        private long _lastDryStrokesVersion = long.MinValue;
        private bool _lastHasSelection;
        private Rect _lastLocalSel;
        private bool _lastShowGpuSelectionSizeBadge;
        private bool _lastHasHoverSnapTarget;
        private Rect _lastLocalHover;
        private Rect _lastHoverBadgeSizeRect;
        private bool _lastHasDragBadge;
        private string _lastDragBadgeText;
        private Point _lastDragBadgePt;
        private bool _lastHadAnyDynamicLayer;

        protected override System.Windows.Forms.CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        public ScreenshotScreenWindow(
            ScreenshotSessionController controller,
            MonitorSliceInfo monitor,
            CanvasRenderTarget baseSliceBitmap,
            CanvasDevice sharedDevice)
        {
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            Monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
            BaseSliceBitmap = baseSliceBitmap ?? throw new ArgumentNullException(nameof(baseSliceBitmap));
            _sharedDevice = sharedDevice ?? Win2DImageRenderer.GetOrCreateSharedDevice();
            Renderer = new Win2DImageRenderer(_sharedDevice);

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

            _imeTextBox = new Windows.UI.Xaml.Controls.TextBox
            {
                Opacity = 0.002,
                IsHitTestVisible = true,
                IsTabStop = true,
                IsEnabled = true,
                UseSystemFocusVisuals = false,
                IsSpellCheckEnabled = false,
                Visibility = Visibility.Collapsed,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                FontSize = 14,
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Top,
                Background = new SolidColorBrush(Colors.Transparent)
            };
            if (Windows.UI.Xaml.Application.Current?.Resources != null &&
                Windows.UI.Xaml.Application.Current.Resources.TryGetValue("InlineEditorTextBoxStyle", out object inlineStyleObj) &&
                inlineStyleObj is Style inlineStyle)
            {
                _imeTextBox.Style = inlineStyle;
            }
            _imeTextBox.TextChanged += ImeTextBox_TextChanged;
            _imeTextBox.SelectionChanged += ImeTextBox_SelectionChanged;
            _imeTextBox.GotFocus += ImeTextBox_GotFocus;
            _imeTextBox.LostFocus += ImeTextBox_LostFocus;

            // 顶层透明命中层接管全部鼠标悬停/点击/边框拖动，确保中层可聚焦 _imeTextBox 既能拿 UWP 焦点又不抢鼠标事件
            _inputLayer = new Grid
            {
                Background = new SolidColorBrush(Colors.Transparent),
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Stretch,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Stretch
            };

            _rootGrid.Children.Add(_swapChainPanel);
            _rootGrid.Children.Add(_imeTextBox);
            _rootGrid.Children.Add(_inputLayer);

            _rootGrid.PointerEntered += RootGrid_PointerEntered;
            _rootGrid.PointerExited += RootGrid_PointerExited;
            _rootGrid.PointerMoved += RootGrid_PointerMoved;
            _rootGrid.PointerPressed += RootGrid_PointerPressed;
            _rootGrid.PointerReleased += RootGrid_PointerReleased;
            _rootGrid.PointerCanceled += RootGrid_PointerCanceled;
            _rootGrid.PointerCaptureLost += RootGrid_PointerCaptureLost;
            _rootGrid.PointerWheelChanged += RootGrid_PointerWheelChanged;
            _rootGrid.RightTapped += (s, e) => e.Handled = true;
            _rootGrid.SizeChanged += (s, e) =>
            {
                _hasRenderedOnce = false;
                _controller.RequestRenderAllScreens();
            };

            Content = _rootGrid;
            Location = new System.Drawing.Point(monitor.Left, monitor.Top);
            Size = new System.Drawing.Size(monitor.Width, monitor.Height);
        }

        public void ShowFullScreen()
        {
            Show();
            Win32API.SetWindowPos(
                Handle,
                Win32API.HWND_TOPMOST,
                Monitor.Left,
                Monitor.Top,
                Monitor.Width,
                Monitor.Height,
                Win32API.SWP_SHOWWINDOW);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // IslandForm_Load 会将 AutoScaleMode 设为 Dpi，此处再次锁定物理像素全屏尺寸
            if (!IsDisposed && IsHandleCreated)
            {
                Win32API.SetWindowPos(
                    Handle,
                    Win32API.HWND_TOPMOST,
                    Monitor.Left,
                    Monitor.Top,
                    Monitor.Width,
                    Monitor.Height,
                    Win32API.SWP_SHOWWINDOW);
            }
        }

        public void EnsureBelowTopmostPopups()
        {
            if (IsDisposed || !IsHandleCreated) return;
            Win32API.SetWindowPos(
                Handle,
                Win32API.HWND_TOPMOST,
                Monitor.Left,
                Monitor.Top,
                Monitor.Width,
                Monitor.Height,
                Win32API.SWP_NOACTIVATE | Win32API.SWP_NOMOVE | Win32API.SWP_NOSIZE);
        }

        public void SetCursorType(CoreCursorType type)
        {
            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null && (cw.PointerCursor == null || cw.PointerCursor.Type != type))
                {
                    cw.PointerCursor = new CoreCursor(type, 0);
                }
            }
            catch { }
        }

        public bool IsImeTextBoxFocused => _imeTextBox.Visibility == Visibility.Visible && _imeTextBox.FocusState != FocusState.Unfocused;

        public void BeginImeEditing(VectorAnnotation textAnn, double uiScale)
        {
            if (textAnn == null) return;
            _isSyncingImeText = true;
            try
            {
                double sx = uiScale > 0 ? uiScale : Monitor.DpiScale;
                _imeTextBox.Width = Math.Max(40, textAnn.Width / sx);
                _imeTextBox.Height = Math.Max(24, textAnn.Height / sx);
                // 视觉文字/描边/光标全部由 Win2D DirectWrite 统一渲染，代理 TextBox 仅负责 IME 输入与选区，
                // 固定轻量 FontSize 避免拖拽或工具栏调字号时触发 RichEdit 重建字体卡顿
                _imeTextBox.Margin = new Thickness(
                    Math.Max(0, (textAnn.X - Monitor.SliceOffsetX) / sx),
                    Math.Max(0, (textAnn.Y - Monitor.SliceOffsetY) / sx),
                    0, 0);
                _imeTextBox.Text = textAnn.Text ?? string.Empty;
                _imeTextBox.Visibility = Visibility.Visible;
                _imeTextBox.SelectionStart = _imeTextBox.Text.Length;
                _imeTextBox.SelectionLength = 0;
            }
            finally
            {
                _isSyncingImeText = false;
            }

            // 同步 + 异步双保险：立即激活 XAML Island 与 _imeTextBox，并在首帧布局完成后兜底确认焦点
            FocusImeTextBoxCore();
            _ = _imeTextBox.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, FocusImeTextBoxCore);
        }

        public void SyncImeTextBounds(VectorAnnotation textAnn, double uiScale)
        {
            if (textAnn == null || _imeTextBox.Visibility != Visibility.Visible) return;
            double sx = uiScale > 0 ? uiScale : Monitor.DpiScale;
            _imeTextBox.Width = Math.Max(40, textAnn.Width / sx);
            _imeTextBox.Height = Math.Max(24, textAnn.Height / sx);
            _imeTextBox.Margin = new Thickness(
                Math.Max(0, (textAnn.X - Monitor.SliceOffsetX) / sx),
                Math.Max(0, (textAnn.Y - Monitor.SliceOffsetY) / sx),
                0, 0);
        }

        public void SetImeSelection(int selectionStart, int selectionLength)
        {
            if (_imeTextBox.Visibility != Visibility.Visible) return;
            _isSyncingImeText = true;
            try
            {
                int len = _imeTextBox.Text?.Length ?? 0;
                int start = Math.Max(0, Math.Min(len, selectionStart));
                int selLen = Math.Max(0, Math.Min(len - start, selectionLength));
                _imeTextBox.SelectionStart = start;
                _imeTextBox.SelectionLength = selLen;
            }
            finally
            {
                _isSyncingImeText = false;
            }
        }

        public void EndImeEditing()
        {
            _isSyncingImeText = true;
            try
            {
                _imeTextBox.Visibility = Visibility.Collapsed;
            }
            finally
            {
                _isSyncingImeText = false;
            }
        }

        public void FocusImeIfVisible()
        {
            if (IsDisposed || _imeTextBox.Visibility != Visibility.Visible)
                return;

            FocusImeTextBoxCore();
            if (_imeTextBox.FocusState == FocusState.Unfocused)
            {
                _ = _imeTextBox.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, FocusImeTextBoxCore);
            }
        }

        private void FocusImeTextBoxCore()
        {
            if (IsDisposed || _imeTextBox.Visibility != Visibility.Visible)
                return;

            FocusXamlIsland();
            _imeTextBox.Focus(FocusState.Programmatic);
            _controller?.EnsureFloatingWindowsOnTop();
        }

        private void ImeTextBox_GotFocus(object sender, RoutedEventArgs e)
        {
            _controller?.OnImeFocusChanged(true);
        }

        private void ImeTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isSyncingImeText) return;
            _controller.OnImeTextChanged(_imeTextBox.Text, _imeTextBox.SelectionStart, _imeTextBox.SelectionLength);
        }

        private void ImeTextBox_SelectionChanged(object sender, RoutedEventArgs e)
        {
            if (_isSyncingImeText) return;
            _controller.OnImeSelectionChanged(_imeTextBox.SelectionStart, _imeTextBox.SelectionLength);
        }

        private void ImeTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            // 对齐独立编辑器 InlineTextBox_LostFocus：失焦仅停止光标闪烁，不擅自提交/删除文字
            _controller?.OnImeFocusChanged(false);
        }

        public void UpdateLiveInkPreview(InkStroke liveStroke, bool isHighlighter, float inkWhiteGain)
        {
            if (liveStroke == null)
            {
                Renderer.ClearLiveInkOverlay();
                return;
            }

            var offset = new Vector2(Monitor.SliceOffsetX, Monitor.SliceOffsetY);
            if (isHighlighter)
            {
                Renderer.UpdateLiveHighlighterMaskForSlice(liveStroke, Monitor.Width, Monitor.Height, offset);
            }
            else
            {
                Renderer.UpdateLiveSourceOverInkMaskForSlice(liveStroke, Monitor.Width, Monitor.Height, offset, inkWhiteGain);
            }
        }

        public void ClearLiveInkPreview()
        {
            Renderer.ClearLiveInkOverlay();
        }

        public bool IsColorPickerOverlayVisible =>
            _colorPickerPresenter != null && _colorPickerPresenter.Visibility == Visibility.Visible;

        private void EnsureColorPickerVisual()
        {
            if (_colorPickerPresenter != null)
                return;

            _colorPickerOverlay = new ColorPickerOverlay
            {
                IsHitTestVisible = false
            };
            _colorPickerOverlay.Initialize(_sharedDevice);

            _colorPickerPresenter = new FlyoutPresenter
            {
                Content = _colorPickerOverlay,
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Top,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };

            if (Windows.UI.Xaml.Application.Current?.Resources != null &&
                Windows.UI.Xaml.Application.Current.Resources.TryGetValue("ColorPickerFlyoutPresenterStyle", out object styleObj) &&
                styleObj is Style style)
            {
                _colorPickerPresenter.Style = style;
            }
            else
            {
                _colorPickerPresenter.Padding = new Thickness(10);
                _colorPickerPresenter.MinWidth = 0;
                _colorPickerPresenter.MinHeight = 0;
                _colorPickerPresenter.MaxWidth = 1200;
                _colorPickerPresenter.MaxHeight = 1200;
                _colorPickerPresenter.CornerRadius = new CornerRadius(8);
                ScrollViewer.SetHorizontalScrollBarVisibility(_colorPickerPresenter, ScrollBarVisibility.Disabled);
                ScrollViewer.SetVerticalScrollBarVisibility(_colorPickerPresenter, ScrollBarVisibility.Disabled);
            }

            try
            {
                var shadow = new ThemeShadow();
                shadow.Receivers.Add(_swapChainPanel);
                _colorPickerPresenter.Shadow = shadow;
                _colorPickerPresenter.Translation = new Vector3(0, 0, 32);
            }
            catch { }

            _colorPickerOverlay.SizeChanged += (s, e) =>
            {
                var metrics = _colorPickerOverlay.GetLayoutMetrics(_lastColorPickerClickHint);
                if (e.NewSize.Width >= metrics.ExpectedMinOverlayWidth && e.NewSize.Height >= metrics.ExpectedMinOverlayHeight)
                {
                    _colorPickerSizeDirty = true;
                    if (_hasLastColorPickerScreenPt && IsColorPickerOverlayVisible)
                    {
                        UpdateColorPickerPositionFast(_lastColorPickerScreenPt, null);
                    }
                }
            };

            _colorPickerPresenter.SizeChanged += (s, e) =>
            {
                var metrics = _colorPickerOverlay.GetLayoutMetrics(_lastColorPickerClickHint);
                if (e.NewSize.Width >= metrics.ExpectedMinOverlayWidth && e.NewSize.Height >= metrics.ExpectedMinOverlayHeight)
                {
                    _cachedColorPickerDipSize = e.NewSize;
                    _colorPickerSizeDirty = false;
                }
                else
                {
                    _colorPickerSizeDirty = true;
                }
                if (_hasLastColorPickerScreenPt && IsColorPickerOverlayVisible)
                {
                    UpdateColorPickerPositionFast(_lastColorPickerScreenPt, null);
                }
            };

            // 插入在透明 _inputLayer 下方，且自身 IsHitTestVisible=false，确保 100% 零成本鼠标穿透
            int inputIdx = _rootGrid.Children.IndexOf(_inputLayer);
            if (inputIdx >= 0)
                _rootGrid.Children.Insert(inputIdx, _colorPickerPresenter);
            else
                _rootGrid.Children.Add(_colorPickerPresenter);
        }

        private double GetEffectiveXamlScale()
        {
            if (_rootGrid.ActualWidth > 10.0 && Monitor.Width > 10)
            {
                double s = Monitor.Width / _rootGrid.ActualWidth;
                if (s > 0.1) return s;
            }
            try
            {
                var xr = _rootGrid.XamlRoot;
                if (xr != null && xr.RasterizationScale > 0.1)
                    return xr.RasterizationScale;
            }
            catch { }
            return Monitor.DpiScale > 0.1 ? Monitor.DpiScale : 1.0;
        }

        private Windows.Foundation.Size MeasureColorPickerDipSize()
        {
            var metrics = _colorPickerOverlay != null
                ? _colorPickerOverlay.GetLayoutMetrics(_lastColorPickerClickHint)
                : ColorPickerMagnifierRenderer.ComputeLayoutMetrics(MicroWinUI.Settings.AppSettingsStore.Instance.GetColorPickerMagnifierScale(), _lastColorPickerClickHint);

            if (!_colorPickerSizeDirty &&
                _cachedColorPickerDipSize.Width >= metrics.ExpectedMinOverlayWidth &&
                _cachedColorPickerDipSize.Height >= metrics.ExpectedMinOverlayHeight)
            {
                return _cachedColorPickerDipSize;
            }

            if (_colorPickerPresenter != null && _colorPickerOverlay != null)
            {
                if (!_colorPickerSizeDirty &&
                    _colorPickerPresenter.ActualWidth >= metrics.ExpectedMinOverlayWidth &&
                    _colorPickerPresenter.ActualHeight >= metrics.ExpectedMinOverlayHeight)
                {
                    _cachedColorPickerDipSize = new Windows.Foundation.Size(
                        _colorPickerPresenter.ActualWidth,
                        _colorPickerPresenter.ActualHeight);
                    return _cachedColorPickerDipSize;
                }

                var inf = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
                _colorPickerOverlay.Measure(inf);
                _colorPickerPresenter.Measure(inf);

                var pad = _colorPickerPresenter.Padding;
                var brd = _colorPickerPresenter.BorderThickness;
                double ow = _colorPickerOverlay.DesiredSize.Width + pad.Left + pad.Right + brd.Left + brd.Right;
                double oh = _colorPickerOverlay.DesiredSize.Height + pad.Top + pad.Bottom + brd.Top + brd.Bottom;
                double w = Math.Max(_colorPickerPresenter.DesiredSize.Width, ow);
                double h = Math.Max(_colorPickerPresenter.DesiredSize.Height, oh);

                if (w >= metrics.ExpectedMinOverlayWidth && h >= metrics.ExpectedMinOverlayHeight)
                {
                    _cachedColorPickerDipSize = new Windows.Foundation.Size(w, h);
                    _colorPickerSizeDirty = false;
                    return _cachedColorPickerDipSize;
                }
            }

            _colorPickerSizeDirty = true;
            return new Windows.Foundation.Size(metrics.FallbackPresenterWidth, metrics.FallbackPresenterHeight);
        }

        private static double ComputeRectOverlapArea(Rect a, Rect b)
        {
            double l = Math.Max(a.Left, b.Left);
            double t = Math.Max(a.Top, b.Top);
            double r = Math.Min(a.Right, b.Right);
            double bt = Math.Min(a.Bottom, b.Bottom);
            return (r > l && bt > t) ? (r - l) * (bt - t) : 0.0;
        }

        /// <summary>
        /// 在同一 XAML Island DirectComposition 视觉树内零布局开销更新取色器 Translation（自动四象限避让屏幕边缘与悬浮工具栏）。
        /// </summary>
        public void UpdateColorPickerPositionFast(
            System.Drawing.Point screenCursorPos,
            IReadOnlyList<System.Drawing.Rectangle> avoidScreenRects)
        {
            _lastColorPickerScreenPt = screenCursorPos;
            _hasLastColorPickerScreenPt = true;

            if (IsDisposed || _colorPickerPresenter == null || _colorPickerPresenter.Visibility != Visibility.Visible)
                return;

            double scale = GetEffectiveXamlScale();
            double hostW = _rootGrid.ActualWidth > 10.0 ? _rootGrid.ActualWidth : (Monitor.Width / scale);
            double hostH = _rootGrid.ActualHeight > 10.0 ? _rootGrid.ActualHeight : (Monitor.Height / scale);
            if (hostW <= 10.0 || hostH <= 10.0)
                return;

            var sz = MeasureColorPickerDipSize();
            double w = sz.Width;
            double h = sz.Height;
            double cx = (screenCursorPos.X - Monitor.Left) / scale;
            double cy = (screenCursorPos.Y - Monitor.Top) / scale;
            const double offset = 22.0;
            const double margin = 6.0;
            double maxX = Math.Max(margin, hostW - w - margin);
            double maxY = Math.Max(margin, hostH - h - margin);

            double bestX = cx + offset;
            double bestY = cy + offset;
            if (bestX + w + 8.0 > hostW) bestX = cx - w - offset;
            if (bestY + h + 8.0 > hostH) bestY = cy - h - offset;
            bestX = Math.Max(margin, Math.Min(bestX, maxX));
            bestY = Math.Max(margin, Math.Min(bestY, maxY));

            if (avoidScreenRects != null && avoidScreenRects.Count > 0)
            {
                double TotalOverlap(Rect candidate)
                {
                    double sum = 0.0;
                    for (int i = 0; i < avoidScreenRects.Count; i++)
                    {
                        var sr = avoidScreenRects[i];
                        if (sr.Width <= 0 || sr.Height <= 0) continue;
                        var dipAvoid = new Rect(
                            (sr.Left - Monitor.Left) / scale,
                            (sr.Top - Monitor.Top) / scale,
                            sr.Width / scale,
                            sr.Height / scale);
                        sum += ComputeRectOverlapArea(candidate, dipAvoid);
                    }
                    return sum;
                }

                double defOverlap = TotalOverlap(new Rect(bestX, bestY, w, h));
                if (defOverlap > 0.5)
                {
                    var cursorGuard = new Rect(cx - 6.0, cy - 6.0, 12.0, 12.0);
                    double minScore = double.MaxValue;
                    for (int c = 0; c < 4; c++)
                    {
                        double rawX = (c < 2) ? (cx + offset) : (cx - w - offset);
                        double rawY = (c % 2 == 0) ? (cy + offset) : (cy - h - offset);
                        double tx = Math.Max(margin, Math.Min(rawX, maxX));
                        double ty = Math.Max(margin, Math.Min(rawY, maxY));
                        var candRect = new Rect(tx, ty, w, h);
                        double score = TotalOverlap(candRect);
                        if (ComputeRectOverlapArea(candRect, cursorGuard) > 0.0)
                        {
                            score += 1e9;
                        }
                        if (score < minScore - 0.5)
                        {
                            minScore = score;
                            bestX = tx;
                            bestY = ty;
                            if (minScore <= 0.5)
                                break;
                        }
                    }
                }
            }

            float fx = (float)Math.Round(bestX * scale) / (float)scale;
            float fy = (float)Math.Round(bestY * scale) / (float)scale;
            if (float.IsNaN(_lastColorPickerTransX) ||
                Math.Abs(_lastColorPickerTransX - fx) >= 0.05f ||
                Math.Abs(_lastColorPickerTransY - fy) >= 0.05f)
            {
                _lastColorPickerTransX = fx;
                _lastColorPickerTransY = fy;
                _colorPickerPresenter.Translation = new Vector3(fx, fy, 32.0f);
            }
        }

        public void UpdateColorPickerOverlay(
            System.Drawing.Point screenCursorPos,
            SampledPixelInfo sample,
            float[] linearGrid,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            ColorValueFormat formatMode,
            SdrColorPeakMode peakMode,
            bool previewSdrLayer,
            bool showClickForDetailHint,
            MagnifierSelectionBoundaryOverlay? selectionBoundary,
            IReadOnlyList<System.Drawing.Rectangle> avoidScreenRects)
        {
            if (IsDisposed) return;
            EnsureColorPickerVisual();

            if (_lastColorPickerClickHint != showClickForDetailHint)
            {
                _lastColorPickerClickHint = showClickForDetailHint;
                _colorPickerSizeDirty = true;
            }
            if (_colorPickerOverlay.SyncMagnifierScaleFromSettings())
            {
                _colorPickerSizeDirty = true;
            }
            _colorPickerOverlay.SetClickForDetailHintVisible(showClickForDetailHint);
            _colorPickerOverlay.UpdateSample(sample, linearGrid, colorInfo, displayState, formatMode, peakMode, previewSdrLayer: previewSdrLayer);
            _colorPickerOverlay.UpdateSelectionBoundary(selectionBoundary);

            bool wasVisible = _colorPickerPresenter.Visibility == Visibility.Visible;
            if (!wasVisible)
            {
                _lastColorPickerTransX = float.NaN;
                _lastColorPickerTransY = float.NaN;
                _colorPickerPresenter.Visibility = Visibility.Visible;
            }

            UpdateColorPickerPositionFast(screenCursorPos, avoidScreenRects);
        }

        public void HideColorPickerOverlay()
        {
            if (_colorPickerPresenter != null && _colorPickerPresenter.Visibility != Visibility.Collapsed)
            {
                _colorPickerPresenter.Visibility = Visibility.Collapsed;
                _lastColorPickerTransX = float.NaN;
                _lastColorPickerTransY = float.NaN;
            }
        }

        public void UpdateColorPickerFormatOnly(ColorValueFormat formatMode)
        {
            _colorPickerOverlay?.UpdateFormatOnly(formatMode);
        }

        /// <summary>
        /// 按单屏显示器能力解析切片渲染色彩描述：HDR 屏保持绝对 scRGB，SDR/WCG 屏采用 SDR 相对亮度避免误触发 ToneMap。
        /// </summary>
        public static ImageColorInfo ResolveSliceColorInfo(DisplayColorState display)
        {
            if (display != null && display.IsHdrDisplay)
            {
                return new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true
                };
            }

            return new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.SdrRelative,
                IsHdr = false
            };
        }

        public void RenderFrame(
            EditorDocumentSession session,
            ScreenshotOverlayRenderState overlayState,
            bool syncVBlank = false)
        {
            if (IsDisposed || BaseSliceBitmap == null || _swapChainPanel == null)
                return;

            double logicalW = _rootGrid.ActualWidth > 0 ? _rootGrid.ActualWidth : (Monitor.Width / Monitor.DpiScale);
            double logicalH = _rootGrid.ActualHeight > 0 ? _rootGrid.ActualHeight : (Monitor.Height / Monitor.DpiScale);
            if (logicalW <= 0 || logicalH <= 0)
                return;

            var offset = new Vector2(Monitor.SliceOffsetX, Monitor.SliceOffsetY);
            bool previewSdrLayer = overlayState != null && overlayState.PreviewSdrLayer;
            bool hasSelection = overlayState != null && overlayState.HasSelection;
            bool showGpuBadge = overlayState != null && overlayState.ShowGpuSelectionSizeBadge;
            bool hasHoverSnap = !hasSelection && overlayState != null && overlayState.HasHoverSnapTarget &&
                                overlayState.HoverSnapRectVirtualPx.Width > 0 && overlayState.HoverSnapRectVirtualPx.Height > 0;
            var monRect = new Rect(0, 0, Monitor.Width, Monitor.Height);

            Rect curLocalSel = Rect.Empty;
            if (hasSelection)
            {
                var ls = new Rect(
                    overlayState.SelectionVirtualPx.X - offset.X,
                    overlayState.SelectionVirtualPx.Y - offset.Y,
                    overlayState.SelectionVirtualPx.Width,
                    overlayState.SelectionVirtualPx.Height);
                // 若整个选区及把手都在本屏之外，归一化为 Rect.Empty 以便副屏跳过重复渲染全屏纯暗罩
                double pad = Math.Max(8.0, 8.0 * Monitor.DpiScale);
                var padded = new Rect(ls.X - pad, ls.Y - pad, ls.Width + pad * 2.0, ls.Height + pad * 2.0);
                var hit = IntersectRect(monRect, padded);
                curLocalSel = (hit.Width > 0 && hit.Height > 0) ? ls : Rect.Empty;
            }

            Rect curLocalHover = Rect.Empty;
            Rect curHoverBadgeSize = Rect.Empty;
            if (hasHoverSnap)
            {
                var lh = new Rect(
                    overlayState.HoverSnapRectVirtualPx.X - offset.X,
                    overlayState.HoverSnapRectVirtualPx.Y - offset.Y,
                    overlayState.HoverSnapRectVirtualPx.Width,
                    overlayState.HoverSnapRectVirtualPx.Height);
                var hit = IntersectRect(monRect, lh);
                if (hit.Width > 0 && hit.Height > 0)
                {
                    curLocalHover = lh;
                    curHoverBadgeSize = (overlayState.HoverSnapTargetRectVirtualPx.Width > 0 && overlayState.HoverSnapTargetRectVirtualPx.Height > 0)
                        ? overlayState.HoverSnapTargetRectVirtualPx
                        : overlayState.HoverSnapRectVirtualPx;
                }
            }

            bool hasDragBadge = overlayState != null && !string.IsNullOrEmpty(overlayState.DragBadgeText);
            string dragBadgeText = hasDragBadge ? overlayState.DragBadgeText : null;
            Point dragBadgePt = hasDragBadge ? overlayState.DragBadgeVirtualPx : default;

            bool hasAnyDynamicLayer =
                Renderer.HasLiveInkOverlay ||
                (overlayState != null && overlayState.ActiveSnapGuides != null && overlayState.ActiveSnapGuides.Count > 0) ||
                (overlayState != null && (overlayState.SelectedAnnotation != null || overlayState.HoveredTextAnnotation != null || overlayState.EditingTextAnnotation != null)) ||
                Win2DImageRenderer.HasVisibleAnnotations(session.VectorAnnotations, session.EditingAnnotationId);

            if (!syncVBlank &&
                _hasRenderedOnce &&
                !hasAnyDynamicLayer &&
                !_lastHadAnyDynamicLayer &&
                Math.Abs(_lastLogicalW - logicalW) < 0.01 &&
                Math.Abs(_lastLogicalH - logicalH) < 0.01 &&
                _lastPreviewSdrLayer == previewSdrLayer &&
                _lastDryStrokesVersion == session.DryStrokesVersion &&
                _lastHasSelection == hasSelection &&
                _lastLocalSel == curLocalSel &&
                _lastShowGpuSelectionSizeBadge == showGpuBadge &&
                _lastHasHoverSnapTarget == hasHoverSnap &&
                _lastLocalHover == curLocalHover &&
                _lastHoverBadgeSizeRect == curHoverBadgeSize &&
                _lastHasDragBadge == hasDragBadge &&
                (!hasDragBadge || (_lastDragBadgeText == dragBadgeText && _lastDragBadgePt == dragBadgePt)))
            {
                return;
            }

            var display = Monitor.ColorState ?? DisplayColorState.CreateSimulatedSdr();
            bool previewSdrOnHdr = previewSdrLayer && display.IsHdrDisplay;
            ImageColorInfo colorInfo;
            CanvasBitmap sourceForComposite;
            float gain;

            if (previewSdrOnHdr)
            {
                var sdrSettings = new UltraHdrSdrLayerSettings
                {
                    ReferenceWhiteMode = SdrReferenceWhiteMode.SystemSdrWhite,
                    PreserveSdrUnchanged = true
                };
                float refWhiteNits = ImageEditorPipeline.ResolveSdrReferenceWhiteNits(sdrSettings, display);
                sourceForComposite = Renderer.RenderUltraHdrSdrBaseOnGpuCached(
                    BaseSliceBitmap,
                    isOriginalSdrSource: false,
                    LuminanceReference.HdrAbsolute80Nits,
                    sdrSettings,
                    refWhiteNits);
                colorInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };
                gain = 1.0f;
            }
            else
            {
                sourceForComposite = BaseSliceBitmap;
                colorInfo = ResolveSliceColorInfo(display);
                gain = ImageEditorPipeline.ComputeInkWhiteGain(colorInfo, display);
            }

            var strokes = session.DryStrokeContainer.GetStrokes();
            CanvasBitmap composited = Renderer.CompositeDryInkOnGpuCached(
                sourceForComposite,
                strokes,
                inkCanvasWidth: 0,
                inkCanvasHeight: 0,
                inkWhiteGain: gain,
                annotations: session.VectorAnnotations,
                editingTextId: session.EditingAnnotationId,
                strokesVersion: session.DryStrokesVersion,
                strokeZOrders: session.DryStrokeZOrders,
                viewportOffsetPx: offset,
                strokeScaleX: 1.0f,
                strokeScaleY: 1.0f);

            Renderer.RenderSliceToPanel(
                _swapChainPanel,
                composited,
                colorInfo,
                display,
                Monitor.Width,
                Monitor.Height,
                logicalW,
                logicalH,
                drawCheckerboard: false,
                syncVBlank: syncVBlank,
                afterRenderOverlay: (ds, destRect, disp, fmt) =>
                {
                    DrawOverlay(ds, destRect, disp, fmt, overlayState, offset);
                });

            _hasRenderedOnce = true;
            _lastLogicalW = logicalW;
            _lastLogicalH = logicalH;
            _lastPreviewSdrLayer = previewSdrLayer;
            _lastDryStrokesVersion = session.DryStrokesVersion;
            _lastHasSelection = hasSelection;
            _lastLocalSel = curLocalSel;
            _lastShowGpuSelectionSizeBadge = showGpuBadge;
            _lastHasHoverSnapTarget = hasHoverSnap;
            _lastLocalHover = curLocalHover;
            _lastHoverBadgeSizeRect = curHoverBadgeSize;
            _lastHasDragBadge = hasDragBadge;
            _lastDragBadgeText = dragBadgeText;
            _lastDragBadgePt = dragBadgePt;
            _lastHadAnyDynamicLayer = hasAnyDynamicLayer;
        }

        private static Color ScaleUiColor(Color srgb, float whiteScale)
        {
            // 当目标 SwapChain 为 BGRA8 时直接返回原色；FP16 HDR 下由调用方通过 Vector4 或亮度缩放处理
            return srgb;
        }

        private static Vector4 ToOverlayVector4(Color c, float whiteScale)
        {
            float a = c.A / 255.0f;
            float r = (float)(ColorMath.SrgbToLinear(c.R / 255.0) * whiteScale);
            float g = (float)(ColorMath.SrgbToLinear(c.G / 255.0) * whiteScale);
            float b = (float)(ColorMath.SrgbToLinear(c.B / 255.0) * whiteScale);
            // CanvasSolidColorBrush.CreateHdr 期望 Straight Alpha，勿预先乘以 a
            return new Vector4(r, g, b, a);
        }

        private void DrawOverlay(
            CanvasDrawingSession ds,
            Rect destRect,
            DisplayColorState display,
            DirectXPixelFormat format,
            ScreenshotOverlayRenderState state,
            Vector2 offset)
        {
            if (state == null) return;

            bool isFp16 = format == DirectXPixelFormat.R16G16B16A16Float;
            float uiWhiteScale = (isFp16 && display != null && display.IsHdrDisplay && display.SdrWhiteLevelInNits > 0)
                ? (display.SdrWhiteLevelInNits / 80.0f)
                : 1.0f;

            double monW = Monitor.Width;
            double monH = Monitor.Height;
            var monRect = new Rect(0, 0, monW, monH);
            Color dimColor = isFp16
                ? Color.FromArgb(140, 0, 0, 0)
                : Color.FromArgb(115, 0, 0, 0);

            double dpiScale = Monitor.DpiScale;
            float strokeW = (float)Math.Max(1.0, 2.0 * dpiScale);

            // 1. 选区外半透明暗罩 + 选区边框 / 把手 / 尺寸标签
            if (state.HasSelection)
            {
                var localSel = new Rect(
                    state.SelectionVirtualPx.X - offset.X,
                    state.SelectionVirtualPx.Y - offset.Y,
                    state.SelectionVirtualPx.Width,
                    state.SelectionVirtualPx.Height);

                var clippedSel = IntersectRect(monRect, localSel);
                if (clippedSel.Width <= 0 || clippedSel.Height <= 0)
                {
                    ds.FillRectangle(monRect, dimColor);
                }
                else
                {
                    // 四块矩形拼接掏空选区（避免复杂 Geometry 分配）
                    if (clippedSel.Top > 0)
                        ds.FillRectangle(new Rect(0, 0, monW, clippedSel.Top), dimColor);
                    if (clippedSel.Bottom < monH)
                        ds.FillRectangle(new Rect(0, clippedSel.Bottom, monW, monH - clippedSel.Bottom), dimColor);
                    if (clippedSel.Left > 0)
                        ds.FillRectangle(new Rect(0, clippedSel.Top, clippedSel.Left, clippedSel.Height), dimColor);
                    if (clippedSel.Right < monW)
                        ds.FillRectangle(new Rect(clippedSel.Right, clippedSel.Top, monW - clippedSel.Right, clippedSel.Height), dimColor);
                }

                // 绘制选区边框（利用 Win2D 自动裁剪，跨屏部分无缝衔接）
                Color accentSrgb = Color.FromArgb(255, 0, 120, 212);
                using (var borderBrush = isFp16
                    ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(accentSrgb, uiWhiteScale))
                    : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, accentSrgb))
                using (var whiteBrush = isFp16
                    ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(Colors.White, uiWhiteScale))
                    : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, Colors.White))
                {
                    ds.DrawRectangle(localSel, borderBrush, strokeW);

                    // 8 个缩放把手
                    float hr = (float)Math.Max(4.0, 4.5 * dpiScale);
                    double mx = localSel.Left + localSel.Width * 0.5;
                    double my = localSel.Top + localSel.Height * 0.5;
                    _handlePtsBuf[0] = new Vector2((float)localSel.Left, (float)localSel.Top);
                    _handlePtsBuf[1] = new Vector2((float)mx, (float)localSel.Top);
                    _handlePtsBuf[2] = new Vector2((float)localSel.Right, (float)localSel.Top);
                    _handlePtsBuf[3] = new Vector2((float)localSel.Right, (float)my);
                    _handlePtsBuf[4] = new Vector2((float)localSel.Right, (float)localSel.Bottom);
                    _handlePtsBuf[5] = new Vector2((float)mx, (float)localSel.Bottom);
                    _handlePtsBuf[6] = new Vector2((float)localSel.Left, (float)localSel.Bottom);
                    _handlePtsBuf[7] = new Vector2((float)localSel.Left, (float)my);
                    float edgeStrokeW = Math.Max(1.2f, (float)dpiScale * 1.4f);
                    for (int i = 0; i < 8; i++)
                    {
                        var hp = _handlePtsBuf[i];
                        if (hp.X + hr < 0 || hp.X - hr > monW || hp.Y + hr < 0 || hp.Y - hr > monH)
                            continue;
                        ds.FillCircle(hp, hr, whiteBrush);
                        ds.DrawCircle(hp, hr, borderBrush, edgeStrokeW);
                    }
                }

                if (state.ShowGpuSelectionSizeBadge &&
                    state.SelectionVirtualPx.Width >= 2.0 &&
                    state.SelectionVirtualPx.Height >= 2.0)
                {
                    bool isTopLeftOwner =
                        state.SelectionVirtualPx.Left >= offset.X && state.SelectionVirtualPx.Left < offset.X + monW &&
                        state.SelectionVirtualPx.Top >= offset.Y && state.SelectionVirtualPx.Top < offset.Y + monH;
                    if (isTopLeftOwner)
                    {
                        DrawHoverSizeBadgeOverlay(ds, state.SelectionVirtualPx, localSel, monW, monH, dpiScale, isFp16, uiWhiteScale);
                    }
                    else if (clippedSel.Width > 0 && clippedSel.Height > 0 &&
                             Math.Abs(clippedSel.Left - localSel.Left) < 1.0 &&
                             Math.Abs(clippedSel.Top - localSel.Top) < 1.0)
                    {
                        DrawHoverSizeBadgeOverlay(ds, state.SelectionVirtualPx, clippedSel, monW, monH, dpiScale, isFp16, uiWhiteScale);
                    }
                }
            }
            else
            {
                // 尚未拉出选区：按检测到的窗口/客户区/整屏高亮挖空轮廓并显示尺寸角标
                if (state.HasHoverSnapTarget && state.HoverSnapRectVirtualPx.Width > 0 && state.HoverSnapRectVirtualPx.Height > 0)
                {
                    var localHover = new Rect(
                        state.HoverSnapRectVirtualPx.X - offset.X,
                        state.HoverSnapRectVirtualPx.Y - offset.Y,
                        state.HoverSnapRectVirtualPx.Width,
                        state.HoverSnapRectVirtualPx.Height);

                    var clippedHover = IntersectRect(monRect, localHover);
                    if (clippedHover.Width <= 0 || clippedHover.Height <= 0)
                    {
                        ds.FillRectangle(monRect, dimColor);
                    }
                    else
                    {
                        if (clippedHover.Top > 0)
                            ds.FillRectangle(new Rect(0, 0, monW, clippedHover.Top), dimColor);
                        if (clippedHover.Bottom < monH)
                            ds.FillRectangle(new Rect(0, clippedHover.Bottom, monW, monH - clippedHover.Bottom), dimColor);
                        if (clippedHover.Left > 0)
                            ds.FillRectangle(new Rect(0, clippedHover.Top, clippedHover.Left, clippedHover.Height), dimColor);
                        if (clippedHover.Right < monW)
                            ds.FillRectangle(new Rect(clippedHover.Right, clippedHover.Top, monW - clippedHover.Right, clippedHover.Height), dimColor);

                        Color accentSrgb = Color.FromArgb(255, 0, 120, 212);
                        float borderW = (float)Math.Max(1.5, 2.5 * dpiScale);
                        double halfW = borderW * 0.5;
                        var drawRect = new Rect(
                            localHover.X + halfW,
                            localHover.Y + halfW,
                            Math.Max(1.0, localHover.Width - borderW),
                            Math.Max(1.0, localHover.Height - borderW));
                        using (var borderBrush = isFp16
                            ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(accentSrgb, uiWhiteScale))
                            : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, accentSrgb))
                        {
                            ds.DrawRectangle(drawRect, borderBrush, borderW);
                        }

                        var badgeSizeRect = (state.HoverSnapTargetRectVirtualPx.Width > 0 && state.HoverSnapTargetRectVirtualPx.Height > 0)
                            ? state.HoverSnapTargetRectVirtualPx
                            : state.HoverSnapRectVirtualPx;
                        bool isTopLeftOwner =
                            state.HoverSnapRectVirtualPx.Left >= offset.X && state.HoverSnapRectVirtualPx.Left < offset.X + monW &&
                            state.HoverSnapRectVirtualPx.Top >= offset.Y && state.HoverSnapRectVirtualPx.Top < offset.Y + monH;
                        if (isTopLeftOwner)
                        {
                            DrawHoverSizeBadgeOverlay(ds, badgeSizeRect, localHover, monW, monH, dpiScale, isFp16, uiWhiteScale);
                        }
                        else
                        {
                            bool topLeftOnAnyScreen =
                                Math.Abs(clippedHover.Left - localHover.Left) < 1.0 &&
                                Math.Abs(clippedHover.Top - localHover.Top) < 1.0;
                            if (topLeftOnAnyScreen)
                            {
                                DrawHoverSizeBadgeOverlay(ds, badgeSizeRect, clippedHover, monW, monH, dpiScale, isFp16, uiWhiteScale);
                            }
                        }
                    }
                }
                else
                {
                    ds.FillRectangle(monRect, dimColor);
                }
            }

            // 1.5 边缘磁吸对齐辅助线（跨屏无缝平移）
            if (state.ActiveSnapGuides != null && state.ActiveSnapGuides.Count > 0)
            {
                Color guideSrgb = Color.FromArgb(235, 0, 210, 255);
                float guideW = (float)Math.Max(1.2, 1.5 * dpiScale);
                if (_guideDashStrokeStyle == null)
                    _guideDashStrokeStyle = new CanvasStrokeStyle { CustomDashStyle = new[] { 5.0f, 3.0f } };
                using (var guideBrush = isFp16
                    ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(guideSrgb, uiWhiteScale))
                    : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, guideSrgb))
                {
                    for (int i = 0; i < state.ActiveSnapGuides.Count; i++)
                    {
                        var g = state.ActiveSnapGuides[i];
                        if (g.IsVertical)
                        {
                            float x = (float)(g.Position - offset.X);
                            if (x < -guideW || x > monW + guideW) continue;
                            float y1 = (float)Math.Max(0, g.Start - offset.Y);
                            float y2 = (float)Math.Min(monH, g.End - offset.Y);
                            if (y2 > y1)
                            {
                                ds.DrawLine(new Vector2(x, y1), new Vector2(x, y2), guideBrush, guideW, _guideDashStrokeStyle);
                            }
                        }
                        else
                        {
                            float y = (float)(g.Position - offset.Y);
                            if (y < -guideW || y > monH + guideW) continue;
                            float x1 = (float)Math.Max(0, g.Start - offset.X);
                            float x2 = (float)Math.Min(monW, g.End - offset.X);
                            if (x2 > x1)
                            {
                                ds.DrawLine(new Vector2(x1, y), new Vector2(x2, y), guideBrush, guideW, _guideDashStrokeStyle);
                            }
                        }
                    }
                }
            }

            // 2. 选中或悬停矢量对象的控制框与把手（分屏无缝平移；同一文字对象去重只绘一次）
            var activeTextTarget = state.EditingTextAnnotation ??
                                   state.HoveredTextAnnotation ??
                                   (state.SelectedAnnotation != null && state.SelectedAnnotation.Kind == AnnotationKind.Text
                                       ? state.SelectedAnnotation
                                       : null);

            if (state.SelectedAnnotation != null && state.SelectedAnnotation.Kind != AnnotationKind.Text)
            {
                DrawSelectedAnnotationHandles(ds, state.SelectedAnnotation, offset, dpiScale, isFp16, uiWhiteScale);
            }

            if (activeTextTarget != null)
            {
                DrawSelectedAnnotationHandles(ds, activeTextTarget, offset, dpiScale, isFp16, uiWhiteScale);
            }

            // 3. WYSIWYG 文字编辑选区与闪烁光标（跨屏无缝对齐；拖拽调字号期间隐藏以消除多余 TextLayout 重建）
            if (!state.IsResizingText && state.EditingTextAnnotation != null)
            {
                DrawTextCaretAndSelectionOverlay(ds, state.EditingTextAnnotation, state, offset, dpiScale, isFp16, uiWhiteScale);
            }

            // 4. 拖拽字号 / 圆角时的微型浮动数值角标（对齐独立编辑器 DragBadgeBorder）
            if (!string.IsNullOrEmpty(state.DragBadgeText))
            {
                DrawDragBadgeOverlay(ds, state.DragBadgeText, state.DragBadgeVirtualPx, offset, monW, monH, dpiScale, isFp16, uiWhiteScale);
            }
        }

        private void DrawSelectedAnnotationHandles(
            CanvasDrawingSession ds,
            VectorAnnotation ann,
            Vector2 offset,
            double dpiScale,
            bool isFp16,
            float uiWhiteScale)
        {
            Color accentSrgb = Color.FromArgb(255, 0, 120, 212);
            if (_dashedBoxStrokeStyle == null)
                _dashedBoxStrokeStyle = new CanvasStrokeStyle { CustomDashStyle = new[] { 4.0f, 3.0f } };
            using (var accentBrush = isFp16
                ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(accentSrgb, uiWhiteScale))
                : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, accentSrgb))
            using (var whiteBrush = isFp16
                ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(Colors.White, uiWhiteScale))
                : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, Colors.White))
            {
                float hr = (float)Math.Max(4.5, 5.0 * dpiScale);
                float edgeW = (float)Math.Max(1.2, 1.5 * dpiScale);

                if (ann.Kind == AnnotationKind.Arrow)
                {
                    Point mid = ann.GetEffectiveMidPoint();
                    _handlePtsBuf[0] = new Vector2((float)(ann.StartX - offset.X), (float)(ann.StartY - offset.Y));
                    _handlePtsBuf[1] = new Vector2((float)(mid.X - offset.X), (float)(mid.Y - offset.Y));
                    _handlePtsBuf[2] = new Vector2((float)(ann.EndX - offset.X), (float)(ann.EndY - offset.Y));
                    for (int i = 0; i < 3; i++)
                    {
                        ds.FillCircle(_handlePtsBuf[i], hr, i == 1 ? accentBrush : whiteBrush);
                        ds.DrawCircle(_handlePtsBuf[i], hr, i == 1 ? whiteBrush : accentBrush, edgeW);
                    }
                    return;
                }

                if (ann.Kind == AnnotationKind.Text)
                {
                    var frame = AnnotationInteractionGeometry.ComputeTextVisualFrame(
                        ann,
                        scaleX: 1.0,
                        scaleY: 1.0,
                        uiHandleScale: dpiScale,
                        contentMinScale: dpiScale);
                    var textBox = new Rect(
                        frame.BorderLeft - offset.X,
                        frame.BorderTop - offset.Y,
                        frame.BorderWidth,
                        frame.BorderHeight);
                    // 文字控制框采用实线边框（对齐独立编辑器 TextControlBorder）
                    ds.DrawRectangle(textBox, accentBrush, edgeW);
                    var brPt = new Vector2((float)textBox.Right, (float)textBox.Bottom);
                    ds.FillCircle(brPt, hr, whiteBrush);
                    ds.DrawCircle(brPt, hr, accentBrush, edgeW);
                    return;
                }

                Rect box = new Rect(ann.X - offset.X, ann.Y - offset.Y, Math.Max(0, ann.Width), Math.Max(0, ann.Height));
                ds.DrawRectangle(box, accentBrush, edgeW, _dashedBoxStrokeStyle);

                double mx = box.Left + box.Width * 0.5;
                double my = box.Top + box.Height * 0.5;
                _handlePtsBuf[0] = new Vector2((float)box.Left, (float)box.Top);
                _handlePtsBuf[1] = new Vector2((float)mx, (float)box.Top);
                _handlePtsBuf[2] = new Vector2((float)box.Right, (float)box.Top);
                _handlePtsBuf[3] = new Vector2((float)box.Right, (float)my);
                _handlePtsBuf[4] = new Vector2((float)box.Right, (float)box.Bottom);
                _handlePtsBuf[5] = new Vector2((float)mx, (float)box.Bottom);
                _handlePtsBuf[6] = new Vector2((float)box.Left, (float)box.Bottom);
                _handlePtsBuf[7] = new Vector2((float)box.Left, (float)my);
                for (int i = 0; i < 8; i++)
                {
                    ds.FillCircle(_handlePtsBuf[i], hr, whiteBrush);
                    ds.DrawCircle(_handlePtsBuf[i], hr, accentBrush, edgeW);
                }

                if (ann.Kind == AnnotationKind.Rectangle)
                {
                    DrawRectCornerArcs(ds, box, dpiScale, accentBrush, whiteBrush);
                }
            }
        }

        private void DrawRectCornerArcs(
            CanvasDrawingSession ds,
            Rect box,
            double dpiScale,
            Microsoft.Graphics.Canvas.Brushes.ICanvasBrush accentBrush,
            Microsoft.Graphics.Canvas.Brushes.ICanvasBrush whiteBrush)
        {
            float s = (float)Math.Max(0.5, dpiScale);
            float r = 12.0f * s;
            float outerW = 4.5f * s;
            float innerW = 2.2f * s;

            // 严格对齐 AnnotationOverlayControl.xaml CornerArcTL/TR/BR/BL（半径 12s，框左上偏移 -28s / +8s）
            var arcs = new (float ox, float oy, float sx, float sy, float ex, float ey)[]
            {
                ((float)box.Left  - 28.0f * s, (float)box.Top    - 28.0f * s,  4.0f * s, 16.0f * s, 16.0f * s,  4.0f * s), // TL
                ((float)box.Right +  8.0f * s, (float)box.Top    - 28.0f * s,  4.0f * s,  4.0f * s, 16.0f * s, 16.0f * s), // TR
                ((float)box.Right +  8.0f * s, (float)box.Bottom +  8.0f * s, 16.0f * s,  4.0f * s,  4.0f * s, 16.0f * s), // BR
                ((float)box.Left  - 28.0f * s, (float)box.Bottom +  8.0f * s, 16.0f * s, 16.0f * s,  4.0f * s,  4.0f * s)  // BL
            };

            if (_roundCapStrokeStyle == null)
            {
                _roundCapStrokeStyle = new CanvasStrokeStyle
                {
                    StartCap = CanvasCapStyle.Round,
                    EndCap = CanvasCapStyle.Round
                };
            }

            for (int i = 0; i < arcs.Length; i++)
            {
                var a = arcs[i];
                using (var pb = new CanvasPathBuilder(ds.Device))
                {
                    pb.BeginFigure(new Vector2(a.ox + a.sx, a.oy + a.sy));
                    pb.AddArc(
                        new Vector2(a.ox + a.ex, a.oy + a.ey),
                        r,
                        r,
                        0.0f,
                        CanvasSweepDirection.Clockwise,
                        CanvasArcSize.Small);
                    pb.EndFigure(CanvasFigureLoop.Open);
                    using (var geom = CanvasGeometry.CreatePath(pb))
                    {
                        ds.DrawGeometry(geom, whiteBrush, outerW, _roundCapStrokeStyle);
                        ds.DrawGeometry(geom, accentBrush, innerW, _roundCapStrokeStyle);
                    }
                }
            }
        }

        private static void DrawTextCaretAndSelectionOverlay(
            CanvasDrawingSession ds,
            VectorAnnotation textAnn,
            ScreenshotOverlayRenderState state,
            Vector2 offset,
            double dpiScale,
            bool isFp16,
            float uiWhiteScale)
        {
            float maxW = (float)Math.Max(24.0, textAnn.Width > 1.0 ? textAnn.Width + 4.0 : 4096.0);
            var layoutResult = VectorAnnotationRenderer.ComputeTextCaretAndSelection(
                ds.Device,
                textAnn,
                state.TextSelectionStart,
                state.TextSelectionLength,
                maxW);

            double baseX = textAnn.X - offset.X;
            double baseY = textAnn.Y - offset.Y;

            if (layoutResult.SelectionRects.Count > 0)
            {
                Color selSrgb = Color.FromArgb(90, 0, 120, 212);
                using (var selBrush = isFp16
                    ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(selSrgb, uiWhiteScale))
                    : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, selSrgb))
                {
                    for (int i = 0; i < layoutResult.SelectionRects.Count; i++)
                    {
                        var r = layoutResult.SelectionRects[i];
                        ds.FillRectangle(new Rect(baseX + r.X, baseY + r.Y, r.Width, r.Height), selBrush);
                    }
                }
            }

            if (state.TextCaretVisible && state.TextSelectionLength == 0)
            {
                Color accentSrgb = Color.FromArgb(255, 0, 120, 212);
                using (var caretBrush = isFp16
                    ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(accentSrgb, uiWhiteScale))
                    : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, accentSrgb))
                using (var whiteOutline = isFp16
                    ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(Colors.White, uiWhiteScale))
                    : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, Colors.White))
                {
                    var caretRect = layoutResult.CaretRect;
                    float caretW = (float)Math.Max(1.8, 2.0 * dpiScale);
                    float caretH = (float)Math.Max(12.0, caretRect.Height);
                    float caretX = (float)(baseX + caretRect.X - caretW * 0.5);
                    float caretY = (float)(baseY + caretRect.Y);
                    float rad = caretW * 0.5f;
                    ds.FillRoundedRectangle(caretX, caretY, caretW, caretH, rad, rad, caretBrush);
                    ds.DrawRoundedRectangle(caretX, caretY, caretW, caretH, rad, rad, whiteOutline, (float)Math.Max(0.5, 0.5 * dpiScale));
                }
            }
        }

        private void DrawHoverSizeBadgeOverlay(
            CanvasDrawingSession ds,
            Rect virtualRect,
            Rect localRect,
            double monW,
            double monH,
            double dpiScale,
            bool isFp16,
            float uiWhiteScale)
        {
            string text = $"{(int)Math.Round(virtualRect.Width)} × {(int)Math.Round(virtualRect.Height)}";
            if (_hoverBadgeTextFormat == null)
            {
                _hoverBadgeTextFormat = new CanvasTextFormat { FontFamily = "Consolas", FontSize = (float)Math.Max(11.0, 11.5 * dpiScale) };
            }
            using (var layout = new CanvasTextLayout(ds, text, _hoverBadgeTextFormat, 220, 40))
            using (var whiteBrush = isFp16
                ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(Colors.White, uiWhiteScale))
                : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, Colors.White))
            {
                float padX = (float)(7.0 * dpiScale);
                float padY = (float)(3.0 * dpiScale);
                float bw = (float)layout.LayoutBoundsIncludingTrailingWhitespace.Width + padX * 2.0f;
                float bh = (float)Math.Max(18.0 * dpiScale, layout.LayoutBoundsIncludingTrailingWhitespace.Height + padY * 2.0f);
                float gap = (float)(6.0 * dpiScale);

                double bx = localRect.Left;
                double by = localRect.Top - bh - gap;
                if (by < 4.0)
                {
                    by = localRect.Top + gap;
                    bx = localRect.Left + gap;
                }
                bx = Math.Max(4.0, Math.Min(monW - bw - 4.0, bx));
                by = Math.Max(4.0, Math.Min(monH - bh - 4.0, by));

                Color badgeBg = Color.FromArgb(204, 24, 24, 24);
                float rad = (float)(5.0 * dpiScale);
                ds.FillRoundedRectangle((float)bx, (float)by, bw, bh, rad, rad, badgeBg);
                ds.DrawTextLayout(layout, (float)bx + padX, (float)by + padY, whiteBrush);
            }
        }

        private void DrawDragBadgeOverlay(
            CanvasDrawingSession ds,
            string badgeText,
            Point badgeVirtualPx,
            Vector2 offset,
            double monW,
            double monH,
            double dpiScale,
            bool isFp16,
            float uiWhiteScale)
        {
            if (_dragBadgeTextFormat == null)
            {
                _dragBadgeTextFormat = new CanvasTextFormat { FontFamily = "Consolas", FontSize = (float)Math.Max(11.0, 11.0 * dpiScale) };
            }
            using (var layout = new CanvasTextLayout(ds, badgeText, _dragBadgeTextFormat, 220, 40))
            using (var whiteBrush = isFp16
                ? Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds, ToOverlayVector4(Colors.White, uiWhiteScale))
                : new Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush(ds, Colors.White))
            {
                float padX = (float)(6.0 * dpiScale);
                float padY = (float)(2.0 * dpiScale);
                float bw = (float)layout.LayoutBoundsIncludingTrailingWhitespace.Width + padX * 2.0f;
                float bh = (float)Math.Max(16.0 * dpiScale, layout.LayoutBoundsIncludingTrailingWhitespace.Height + padY * 2.0f);
                double bx = badgeVirtualPx.X - offset.X + 12.0 * dpiScale;
                double by = badgeVirtualPx.Y - offset.Y - 26.0 * dpiScale;
                bx = Math.Max(4.0, Math.Min(monW - bw - 4.0, bx));
                by = Math.Max(4.0, Math.Min(monH - bh - 4.0, by));

                Color badgeBg = Color.FromArgb(204, 26, 26, 26);
                float rad = (float)(4.0 * dpiScale);
                ds.FillRoundedRectangle((float)bx, (float)by, bw, bh, rad, rad, badgeBg);
                ds.DrawTextLayout(layout, (float)bx + padX, (float)by + padY, whiteBrush);
            }
        }

        private static Rect IntersectRect(Rect a, Rect b)
        {
            double l = Math.Max(a.Left, b.Left);
            double t = Math.Max(a.Top, b.Top);
            double r = Math.Min(a.Right, b.Right);
            double bt = Math.Min(a.Bottom, b.Bottom);
            return (r > l && bt > t) ? new Rect(l, t, r - l, bt - t) : new Rect(0, 0, 0, 0);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CONTEXTMENU)
            {
                return;
            }
            if (m.Msg == WM_WINDOWPOSCHANGING && LockZOrderBelowPopups && m.LParam != IntPtr.Zero)
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
                wp.flags |= Win32API.SWP_NOZORDER;
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
            else if (m.Msg == WM_ACTIVATE && (m.WParam.ToInt64() & 0xFFFF) != 0 && LockZOrderBelowPopups)
            {
                _controller?.EnsureFloatingWindowsOnTop();
            }
            base.WndProc(ref m);
        }

        private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _controller.OnScreenPointerMoved(this);
        }

        private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _controller.OnScreenPointerExited(this);
            if (!_isPointerCaptured && !_isRightButtonCaptured)
            {
                SetCursorType(CoreCursorType.Arrow);
            }
        }

        private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            _controller.OnScreenPointerMoved(this);
        }

        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(_rootGrid);
            if (pt.Properties.IsRightButtonPressed)
            {
                // 吞掉整个右键按下->抬起周期，在抬起并完成消费后再延迟取消截图，避免 WM_RBUTTONUP / WM_CONTEXTMENU 透传给下层窗口
                if (!_isPointerCaptured)
                {
                    _isRightButtonCaptured = true;
                    _rootGrid.CapturePointer(e.Pointer);
                }
                e.Handled = true;
                return;
            }
            if (!pt.Properties.IsLeftButtonPressed)
                return;

            _isPointerCaptured = true;
            _rootGrid.CapturePointer(e.Pointer);
            _controller.OnScreenPointerPressed(this, pt.Properties.Pressure);
            e.Handled = true;
        }

        private void RootGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isRightButtonCaptured)
            {
                var pt = e.GetCurrentPoint(_rootGrid);
                if (pt.Properties.PointerUpdateKind == Windows.UI.Input.PointerUpdateKind.RightButtonReleased ||
                    !pt.Properties.IsRightButtonPressed)
                {
                    _isRightButtonCaptured = false;
                    try { _rootGrid.ReleasePointerCapture(e.Pointer); } catch { }
                    e.Handled = true;
                    if (IsHandleCreated && !IsDisposed)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (!IsDisposed)
                            {
                                _controller.OnScreenRightClicked();
                            }
                        }));
                    }
                    return;
                }
            }

            if (!_isPointerCaptured) return;
            _isPointerCaptured = false;
            try { _rootGrid.ReleasePointerCapture(e.Pointer); } catch { }
            _controller.OnScreenPointerReleased(this);
            e.Handled = true;
        }

        private void RootGrid_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (_isRightButtonCaptured)
            {
                _isRightButtonCaptured = false;
                try { _rootGrid.ReleasePointerCapture(e.Pointer); } catch { }
                e.Handled = true;
                return;
            }
            if (!_isPointerCaptured) return;
            _isPointerCaptured = false;
            try { _rootGrid.ReleasePointerCapture(e.Pointer); } catch { }
            _controller.OnScreenPointerReleased(this);
            e.Handled = true;
        }

        private void RootGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(_rootGrid);
            _controller.OnScreenPointerWheel(this, pt.Properties.MouseWheelDelta);
            e.Handled = true;
        }

        private void RootGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (_isRightButtonCaptured)
            {
                _isRightButtonCaptured = false;
                return;
            }
            if (!_isPointerCaptured) return;
            _isPointerCaptured = false;
            _controller.OnScreenPointerReleased(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                LockZOrderBelowPopups = false;
                SetCursorType(CoreCursorType.Arrow);
                _hoverBadgeTextFormat?.Dispose();
                _hoverBadgeTextFormat = null;
                _dragBadgeTextFormat?.Dispose();
                _dragBadgeTextFormat = null;
                _dashedBoxStrokeStyle?.Dispose();
                _dashedBoxStrokeStyle = null;
                _guideDashStrokeStyle?.Dispose();
                _guideDashStrokeStyle = null;
                _roundCapStrokeStyle?.Dispose();
                _roundCapStrokeStyle = null;
                _colorPickerOverlay?.DisposeResources();
                _colorPickerOverlay = null;
                _colorPickerPresenter = null;
                Renderer.DetachPanel(_swapChainPanel);
                Renderer.Dispose();
                BaseSliceBitmap?.Dispose();
                BaseSliceBitmap = null;
                Content = null;
            }
            base.Dispose(disposing);
        }
    }
}

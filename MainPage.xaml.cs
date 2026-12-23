using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics.Display;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace MicroWinUI
{
    [ComImport]
    [Guid("3E68D4BD-7135-4D10-8018-9FB6D9F33FA1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IInitializeWithWindow
    {
        void Initialize(IntPtr hwnd);
    }

    public sealed partial class MainPage : Page
    {
        private readonly IslandWindow _coreWindowHost;
        private readonly Win2DImageRenderer _renderer;
        private LoadedImageDocument _document;
        private DisplayColorState _displayState;
        private DisplayInformation _displayInfo;
        private readonly string _initialFilePath;

        // Custom Drying：将干笔迹（含荧光笔）统一合成到 Win2D HDR SwapChain，彻底避免 XAML Backdrop 荧光笔白框过曝
        private readonly InkSynchronizer _inkSynchronizer;
        private readonly InkStrokeContainer _dryStrokeContainer = new InkStrokeContainer();
        private bool _isCurrentToolHighlighter = false;
        private bool _isEraserMode = false;
        private bool _isUpdatingWetAttributes = false;
        private Color _highlighterBaseColor = Colors.Yellow;
        private Windows.Foundation.Point? _lastErasePoint;
        private double _currentLogicalWidth = 0;
        private double _currentLogicalHeight = 0;
        private bool _isUpdatingSdrLayerUi = false;

        // 纯 GPU 实时荧光笔拖拽 + CompositionTarget.Rendering 帧合并（零 CPU 回读/上传）
        private bool _isDrawingLiveHighlighter = false;
        private bool _liveHighlighterDirty = false;
        private bool _isLiveHighlighterRenderingHooked = false;
        private readonly List<InkPoint> _liveHighlighterPoints = new List<InkPoint>();
        private InkDrawingAttributes _liveHighlighterTemplateAttrs = null;

        // 缓存的 SDR 层底图 GPU 纹理（仅在开启「预览 SDR 层」或参数变动时重建）
        private CanvasBitmap _cachedSdrBaseGpuBitmap = null;

        private bool _isHandMode = false;
        private Windows.Foundation.Point? _lastDragPoint;
        // 惯性滚动相关字段
        private Vector2 _velocity;
        private DateTime _lastMoveTime;
        private bool _isInertiaRendering;
        private const double Friction = 0.88;
        private const double VelocityThreshold = 0.1;

        public MainPage(IslandWindow coreWindowHost, string initialFilePath = null)
        {
            _coreWindowHost = coreWindowHost;
            _initialFilePath = initialFilePath;
            _renderer = new Win2DImageRenderer(CanvasDevice.GetSharedDevice());
            _displayState = new DisplayColorState();

            coreWindowHost.Backdrop = IslandWindow.SystemBackdrop.Tabbed;
            this.InitializeComponent();

            // 必须在 Loaded 之前激活 Custom Drying
            inkCanvas.InkPresenter.InputDeviceTypes = CoreInputDeviceTypes.Mouse | CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Touch;
            _inkSynchronizer = inkCanvas.InkPresenter.ActivateCustomDrying();
            inkCanvas.InkPresenter.StrokesCollected += InkPresenter_StrokesCollected;
            inkCanvas.InkPresenter.StrokeInput.StrokeStarted += StrokeInput_StrokeStarted;
            inkCanvas.InkPresenter.UnprocessedInput.PointerPressed += UnprocessedInput_PointerPressed;
            inkCanvas.InkPresenter.UnprocessedInput.PointerMoved += UnprocessedInput_PointerMoved;
            inkCanvas.InkPresenter.UnprocessedInput.PointerReleased += UnprocessedInput_PointerReleased;
            inkCanvas.InkPresenter.UnprocessedInput.PointerLost += UnprocessedInput_PointerLost;

            Loaded += MainPage_Loaded;
            Unloaded += MainPage_Unloaded;
        }

        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            AttachDisplayEvents();
            RefreshDisplayStateAndRender();
            EnableHandMode();

            if (!string.IsNullOrEmpty(_initialFilePath) && File.Exists(_initialFilePath))
            {
                await OpenImageFromPathAsync(_initialFilePath);
            }
        }

        private void MainPage_Unloaded(object sender, RoutedEventArgs e)
        {
            StopInertia();
            StopLiveHighlighterRendering();
            DetachDisplayEvents();
            inkCanvas.InkPresenter.StrokesCollected -= InkPresenter_StrokesCollected;
            inkCanvas.InkPresenter.StrokeInput.StrokeStarted -= StrokeInput_StrokeStarted;
            inkCanvas.InkPresenter.UnprocessedInput.PointerPressed -= UnprocessedInput_PointerPressed;
            inkCanvas.InkPresenter.UnprocessedInput.PointerMoved -= UnprocessedInput_PointerMoved;
            inkCanvas.InkPresenter.UnprocessedInput.PointerReleased -= UnprocessedInput_PointerReleased;
            inkCanvas.InkPresenter.UnprocessedInput.PointerLost -= UnprocessedInput_PointerLost;
            _cachedSdrBaseGpuBitmap?.Dispose();
            _cachedSdrBaseGpuBitmap = null;
            _renderer.DetachPanel(DisplayCanvasPanel);
            _document?.Dispose();
            _document = null;
            _renderer.Dispose();
        }

        #region Custom Drying 与防 HDR 荧光笔白框

        private InkDrawingAttributes CaptureCurrentHighlighterAttributes()
        {
            var baseAttrs = inkCanvas.InkPresenter.CopyDefaultDrawingAttributes();
            var attrs = new InkDrawingAttributes
            {
                DrawAsHighlighter = true,
                PenTip = PenTipShape.Rectangle,
                IgnorePressure = baseAttrs.IgnorePressure,
                FitToCurve = baseAttrs.FitToCurve,
                PenTipTransform = baseAttrs.PenTipTransform,
                Size = baseAttrs.Size
            };

            Color color = _highlighterBaseColor;
            if (MainInkToolbar.ActiveTool is InkToolbarHighlighterButton hlBtn)
            {
                if (hlBtn.SelectedBrush is SolidColorBrush scb)
                {
                    color = Color.FromArgb(255, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                else
                {
                    color = Color.FromArgb(255, baseAttrs.Color.R, baseAttrs.Color.G, baseAttrs.Color.B);
                }

                double w = hlBtn.SelectedStrokeWidth;
                if (w > 0)
                {
                    attrs.Size = new Windows.Foundation.Size(w, w * 2.0);
                }
            }
            else
            {
                color = Color.FromArgb(255, baseAttrs.Color.R, baseAttrs.Color.G, baseAttrs.Color.B);
            }

            _highlighterBaseColor = color;
            attrs.Color = color;
            return attrs;
        }

        private void SyncWetInkAttributesForHdr()
        {
            if (_isUpdatingWetAttributes) return;
            _isUpdatingWetAttributes = true;
            try
            {
                if (MainInkToolbar.ActiveTool is InkToolbarHighlighterButton)
                {
                    _isCurrentToolHighlighter = true;
                    // 荧光笔改为通过 UnprocessedInput + Win2D 局部脏矩形实时自绘，
                    // 松开前即展示 100% 最终透明 Multiply 效果且零 HDR 白框
                    _liveHighlighterTemplateAttrs = CaptureCurrentHighlighterAttributes();
                    if (!_isEraserMode)
                    {
                        inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.None;
                    }
                }
                else
                {
                    _isCurrentToolHighlighter = false;
                }
            }
            finally
            {
                _isUpdatingWetAttributes = false;
            }
        }

        private void MainInkToolbar_InkDrawingAttributesChanged(InkToolbar sender, object args)
        {
            SyncWetInkAttributesForHdr();
        }

        private void StrokeInput_StrokeStarted(InkStrokeInput sender, PointerEventArgs args)
        {
            // 若用户刚在属性弹层切换了颜色/粗细，确保落笔前湿墨水仍处于安全模式
            SyncWetInkAttributesForHdr();
        }

        private void InkPresenter_StrokesCollected(InkPresenter sender, InkStrokesCollectedEventArgs args)
        {
            IReadOnlyList<InkStroke> wetStrokes = null;
            try
            {
                wetStrokes = _inkSynchronizer.BeginDry();
                if (wetStrokes != null && wetStrokes.Count > 0)
                {
                    var clonedList = new List<InkStroke>(wetStrokes.Count);
                    foreach (var s in wetStrokes)
                    {
                        var clone = s.Clone();
                        if (_isCurrentToolHighlighter)
                        {
                            var attr = clone.DrawingAttributes;
                            attr.DrawAsHighlighter = true;
                            attr.Color = _highlighterBaseColor;
                            clone.DrawingAttributes = attr;
                        }
                        clonedList.Add(clone);
                    }
                    _dryStrokeContainer.AddStrokes(clonedList);
                }
            }
            finally
            {
                _inkSynchronizer.EndDry();
            }

            RebuildCompositedDisplayAndRender();
        }

        private void MainInkToolbar_EraseAllClicked(InkToolbar sender, object args)
        {
            _dryStrokeContainer.Clear();
            RebuildCompositedDisplayAndRender();
        }

        private void UnprocessedInput_PointerPressed(InkUnprocessedInput sender, PointerEventArgs args)
        {
            if (_document == null) return;

            if (_isCurrentToolHighlighter && !_isEraserMode)
            {
                BeginLiveHighlighterStroke(args.CurrentPoint);
                args.Handled = true;
                return;
            }

            if (_isEraserMode)
            {
                _lastErasePoint = args.CurrentPoint.Position;
                TryEraseSegment(_lastErasePoint.Value, _lastErasePoint.Value);
                args.Handled = true;
            }
        }

        private void UnprocessedInput_PointerMoved(InkUnprocessedInput sender, PointerEventArgs args)
        {
            if (_document == null) return;

            if (_isDrawingLiveHighlighter)
            {
                UpdateLiveHighlighterStroke(args.CurrentPoint);
                args.Handled = true;
                return;
            }

            if (_isEraserMode && _lastErasePoint.HasValue)
            {
                var cur = args.CurrentPoint.Position;
                TryEraseSegment(_lastErasePoint.Value, cur);
                _lastErasePoint = cur;
                args.Handled = true;
            }
        }

        private void UnprocessedInput_PointerReleased(InkUnprocessedInput sender, PointerEventArgs args)
        {
            if (_isDrawingLiveHighlighter)
            {
                CommitLiveHighlighterStroke(args.CurrentPoint);
                args.Handled = true;
                return;
            }

            if (_isEraserMode)
            {
                _lastErasePoint = null;
                args.Handled = true;
            }
        }

        private void UnprocessedInput_PointerLost(InkUnprocessedInput sender, PointerEventArgs args)
        {
            if (_isDrawingLiveHighlighter)
            {
                CommitLiveHighlighterStroke(null);
                args.Handled = true;
            }
            _lastErasePoint = null;
        }

        private void BeginLiveHighlighterStroke(Windows.UI.Input.PointerPoint pointerPoint)
        {
            _liveHighlighterTemplateAttrs = CaptureCurrentHighlighterAttributes();
            _liveHighlighterPoints.Clear();
            float pressure = pointerPoint.Properties.Pressure > 0 ? pointerPoint.Properties.Pressure : 0.5f;
            _liveHighlighterPoints.Add(new InkPoint(pointerPoint.Position, pressure));
            _isDrawingLiveHighlighter = true;
            _liveHighlighterDirty = true;
            StartLiveHighlighterRendering();
        }

        private void UpdateLiveHighlighterStroke(Windows.UI.Input.PointerPoint pointerPoint)
        {
            var pos = pointerPoint.Position;
            if (_liveHighlighterPoints.Count > 0)
            {
                var prev = _liveHighlighterPoints[_liveHighlighterPoints.Count - 1].Position;
                double dx = pos.X - prev.X;
                double dy = pos.Y - prev.Y;
                if (dx * dx + dy * dy < 0.25) return; // 过滤 <0.5 DIP 微抖动点
            }

            // 仅记录坐标并置脏标志，由 CompositionTarget.Rendering 每 VSync 帧合并渲染 1 次
            float pressure = pointerPoint.Properties.Pressure > 0 ? pointerPoint.Properties.Pressure : 0.5f;
            _liveHighlighterPoints.Add(new InkPoint(pos, pressure));
            _liveHighlighterDirty = true;
        }

        private void CommitLiveHighlighterStroke(Windows.UI.Input.PointerPoint pointerPoint)
        {
            StopLiveHighlighterRendering();

            if (pointerPoint != null)
            {
                var pos = pointerPoint.Position;
                float pressure = pointerPoint.Properties.Pressure > 0 ? pointerPoint.Properties.Pressure : 0.5f;
                if (_liveHighlighterPoints.Count == 0 ||
                    Math.Abs(_liveHighlighterPoints[_liveHighlighterPoints.Count - 1].Position.X - pos.X) > 0.1 ||
                    Math.Abs(_liveHighlighterPoints[_liveHighlighterPoints.Count - 1].Position.Y - pos.Y) > 0.1)
                {
                    _liveHighlighterPoints.Add(new InkPoint(pos, pressure));
                }
            }

            try
            {
                if (_document != null && _liveHighlighterPoints.Count > 0)
                {
                    var finalStroke = BuildLiveHighlighterStroke();
                    _dryStrokeContainer.AddStroke(finalStroke);
                }
            }
            finally
            {
                _isDrawingLiveHighlighter = false;
                _liveHighlighterDirty = false;
                _liveHighlighterPoints.Clear();
                _renderer.ClearLiveHighlighterMask();
            }

            // 纯 GPU 零回读将新落笔迹并入干笔迹预览纹理，零闪烁无缝衔接
            RebuildCompositedDisplayAndRender();
        }

        private void StartLiveHighlighterRendering()
        {
            if (!_isLiveHighlighterRenderingHooked)
            {
                CompositionTarget.Rendering += OnLiveHighlighterRendering;
                _isLiveHighlighterRenderingHooked = true;
            }
        }

        private void StopLiveHighlighterRendering()
        {
            if (_isLiveHighlighterRenderingHooked)
            {
                CompositionTarget.Rendering -= OnLiveHighlighterRendering;
                _isLiveHighlighterRenderingHooked = false;
            }
        }

        private void OnLiveHighlighterRendering(object sender, object e)
        {
            if (!_isDrawingLiveHighlighter || !_liveHighlighterDirty || _document == null || _liveHighlighterPoints.Count == 0)
                return;

            _liveHighlighterDirty = false;

            double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
            double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;
            if (inkW <= 0 || inkH <= 0) return;

            var stroke = BuildLiveHighlighterStroke();
            _renderer.UpdateLiveHighlighterMask(stroke, inkW, inkH, _document);
            _renderer.RenderToPanel(DisplayCanvasPanel, _document, _displayState, inkW, inkH, syncVBlank: false);
        }

        private InkStroke BuildLiveHighlighterStroke()
        {
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(_liveHighlighterTemplateAttrs ?? CaptureCurrentHighlighterAttributes());

            if (_liveHighlighterPoints.Count == 1)
            {
                var p0 = _liveHighlighterPoints[0];
                var p1 = new InkPoint(new Windows.Foundation.Point(p0.Position.X + 0.1, p0.Position.Y), p0.Pressure);
                return builder.CreateStrokeFromInkPoints(new[] { p0, p1 }, Matrix3x2.Identity);
            }

            return builder.CreateStrokeFromInkPoints(_liveHighlighterPoints, Matrix3x2.Identity);
        }

        private void TryEraseSegment(Windows.Foundation.Point p0, Windows.Foundation.Point p1)
        {
            _dryStrokeContainer.SelectWithLine(p0, p1);
            var deletedRect = _dryStrokeContainer.DeleteSelected();
            if (!deletedRect.IsEmpty && (deletedRect.Width > 0 || deletedRect.Height > 0))
            {
                RebuildCompositedDisplayAndRender();
            }
        }

        private void InvalidateCachedSdrBase()
        {
            _cachedSdrBaseGpuBitmap?.Dispose();
            _cachedSdrBaseGpuBitmap = null;
        }

        private CanvasBitmap EnsureCachedSdrBaseGpuBitmap()
        {
            if (_cachedSdrBaseGpuBitmap != null)
                return _cachedSdrBaseGpuBitmap;

            float[] sdrBase = ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(_document, _document.SdrLayerSettings);
            byte[] fp16 = ColorMath.PackLinearStraightToFp16Premul(sdrBase, _document.PixelWidth, _document.PixelHeight);
            _cachedSdrBaseGpuBitmap = CanvasBitmap.CreateFromBytes(
                _renderer.Device,
                fp16,
                _document.PixelWidth,
                _document.PixelHeight,
                Windows.Graphics.DirectX.DirectXPixelFormat.R16G16B16A16Float,
                96.0f,
                CanvasAlphaMode.Premultiplied);
            return _cachedSdrBaseGpuBitmap;
        }

        private void RebuildCompositedDisplayAndRender()
        {
            if (_document == null) return;

            var strokes = _dryStrokeContainer.GetStrokes();
            double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
            double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;

            if (_document.PreviewSdrLayer)
            {
                // 纯 GPU 在缓存的 SDR 底图上以 SDR 原色 (gain=1.0) 叠加干笔迹
                var sdrBaseBmp = EnsureCachedSdrBaseGpuBitmap();
                var gpuPreview = Win2DImageRenderer.CompositeDryInkOnGpu(
                    _renderer.Device, sdrBaseBmp, strokes, inkW, inkH, inkWhiteGain: 1.0f);
                _document.SetPreviewGpuBitmap(gpuPreview);
            }
            else if (strokes.Count == 0)
            {
                _document.SetPreviewGpuBitmap(null);
            }
            else
            {
                // 纯 GPU 在 HDR 原图上合成干笔迹（零 CPU 回读/上传）
                float gain = ImageEditorPipeline.ComputeInkWhiteGain(_document.ColorInfo, _displayState);
                var gpuPreview = Win2DImageRenderer.CompositeDryInkOnGpu(
                    _renderer.Device, _document.WorkingGpuBitmap, strokes, inkW, inkH, gain);
                _document.SetPreviewGpuBitmap(gpuPreview);
            }

            RenderCurrentDocument();
        }

        private void SyncSdrLayerUiFromDocument()
        {
            _isUpdatingSdrLayerUi = true;
            try
            {
                bool isHdr = _document != null && _document.ColorInfo.IsHdr;
                SdrLayerButton.Visibility = isHdr ? Visibility.Visible : Visibility.Collapsed;
                if (!isHdr || _document == null) return;

                var s = _document.SdrLayerSettings;
                bool hasOriginal = _document.OriginalSdrBaseLinearRgba != null;
                PreviewSdrLayerToggle.IsOn = _document.PreviewSdrLayer;
                UseOriginalSdrCheckBox.IsEnabled = hasOriginal;
                UseOriginalSdrCheckBox.IsChecked = hasOriginal && s.UseOriginalSdrBase;
                SdrExposureSlider.Value = s.ExposureEv;
                SdrContrastSlider.Value = s.Contrast;
                SdrSaturationSlider.Value = s.Saturation;
                SdrKneeSlider.Value = s.HighlightRollOffKnee;
                SdrKneeSlider.IsEnabled = !(hasOriginal && s.UseOriginalSdrBase);

                UpdateSdrLayerValueLabels();
            }
            finally
            {
                _isUpdatingSdrLayerUi = false;
            }
        }

        private void UpdateSdrLayerValueLabels()
        {
            SdrExposureValueText.Text = $"{SdrExposureSlider.Value:+0.00;-0.00;0.00}";
            SdrContrastValueText.Text = $"{SdrContrastSlider.Value:0.00}";
            SdrSaturationValueText.Text = $"{SdrSaturationSlider.Value:0.00}";
            SdrKneeValueText.Text = $"{SdrKneeSlider.Value:0.00}";
        }

        private void ApplySdrLayerUiToDocument()
        {
            if (_isUpdatingSdrLayerUi || _document == null) return;
            var s = _document.SdrLayerSettings;
            bool hasOriginal = _document.OriginalSdrBaseLinearRgba != null;
            s.UseOriginalSdrBase = hasOriginal && (UseOriginalSdrCheckBox.IsChecked == true);
            s.ExposureEv = (float)SdrExposureSlider.Value;
            s.Contrast = (float)SdrContrastSlider.Value;
            s.Saturation = (float)SdrSaturationSlider.Value;
            s.HighlightRollOffKnee = (float)SdrKneeSlider.Value;
            SdrKneeSlider.IsEnabled = !s.UseOriginalSdrBase;
            UpdateSdrLayerValueLabels();

            if (_document.PreviewSdrLayer)
            {
                InvalidateCachedSdrBase();
                RebuildCompositedDisplayAndRender();
            }
            else
            {
                InvalidateCachedSdrBase();
            }
        }

        private void PreviewSdrLayerToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingSdrLayerUi || _document == null) return;
            _document.PreviewSdrLayer = PreviewSdrLayerToggle.IsOn;
            if (_document.PreviewSdrLayer) InvalidateCachedSdrBase();
            RebuildCompositedDisplayAndRender();
            UpdateStatusText();
        }

        private void SdrLayerSetting_Changed(object sender, RoutedEventArgs e)
        {
            ApplySdrLayerUiToDocument();
        }

        private void SdrLayerSlider_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            ApplySdrLayerUiToDocument();
        }

        private void ResetSdrLayerButton_Click(object sender, RoutedEventArgs e)
        {
            if (_document == null) return;
            _document.SdrLayerSettings.Reset();
            InvalidateCachedSdrBase();
            SyncSdrLayerUiFromDocument();
            if (_document.PreviewSdrLayer)
            {
                RebuildCompositedDisplayAndRender();
            }
        }

        #endregion

        #region 显示器与布局同步

        private void AttachDisplayEvents()
        {
            try
            {
                _displayInfo = DisplayInformation.GetForCurrentView();
                if (_displayInfo != null)
                {
                    _displayInfo.AdvancedColorInfoChanged += DisplayInfo_Changed;
                    _displayInfo.DpiChanged += DisplayInfo_Changed;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"订阅 DisplayInformation 事件失败: {ex.Message}");
            }
        }

        private void DetachDisplayEvents()
        {
            if (_displayInfo != null)
            {
                _displayInfo.AdvancedColorInfoChanged -= DisplayInfo_Changed;
                _displayInfo.DpiChanged -= DisplayInfo_Changed;
                _displayInfo = null;
            }
        }

        private void DisplayInfo_Changed(DisplayInformation sender, object args)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                RefreshDisplayStateAndRender();
                UpdateLayoutSizeFromDocument();
            });
        }

        private void DisplayCanvasPanel_CompositionScaleChanged(SwapChainPanel sender, object args)
        {
            RenderCurrentDocument();
        }

        private double GetEffectiveRasterizationScale()
        {
            if (this.XamlRoot != null && this.XamlRoot.RasterizationScale > 0)
                return this.XamlRoot.RasterizationScale;
            if (_displayState.RawPixelsPerViewPixel > 0)
                return _displayState.RawPixelsPerViewPixel;
            return 1.0;
        }

        private void RefreshDisplayStateAndRender()
        {
            _displayState = DisplayColorState.FromCurrentView();
            DisplayStatusText.Text = _displayState.ToDisplayString();
            RebuildCompositedDisplayAndRender();
        }

        private void UpdateLayoutSizeFromDocument()
        {
            if (_document == null) return;
            double scaleFactor = GetEffectiveRasterizationScale();
            double logicalW = Math.Max(1.0, _document.PixelWidth / scaleFactor);
            double logicalH = Math.Max(1.0, _document.PixelHeight / scaleFactor);

            double oldW = _currentLogicalWidth;
            double oldH = _currentLogicalHeight;
            _currentLogicalWidth = logicalW;
            _currentLogicalHeight = logicalH;

            // 同步 ImageGrid、CanvasSwapChainPanel 与 InkCanvas 的逻辑尺寸，确保滚动范围和坐标 100% 一致
            ImageGrid.Width = logicalW;
            ImageGrid.Height = logicalH;
            DisplayCanvasPanel.Width = logicalW;
            DisplayCanvasPanel.Height = logicalH;
            inkCanvas.Width = logicalW;
            inkCanvas.Height = logicalH;
            cropControl.Width = logicalW;
            cropControl.Height = logicalH;

            // 如果跨显示器 DPI 变化导致逻辑尺寸改变，按比例缩放已有干笔迹坐标
            if (oldW > 0 && oldH > 0 && (Math.Abs(logicalW - oldW) > 0.5 || Math.Abs(logicalH - oldH) > 0.5))
            {
                var strokes = _dryStrokeContainer.GetStrokes();
                if (strokes.Count > 0)
                {
                    var scaleMat = Matrix3x2.CreateScale((float)(logicalW / oldW), (float)(logicalH / oldH));
                    foreach (var stroke in strokes)
                    {
                        stroke.PointTransform = Matrix3x2.Multiply(stroke.PointTransform, scaleMat);
                    }
                    RebuildCompositedDisplayAndRender();
                    return;
                }
            }

            RenderCurrentDocument();
        }

        private void RenderCurrentDocument()
        {
            if (_document == null) return;
            double w = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
            double h = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
            if (w <= 0 || h <= 0) return;

            try
            {
                _renderer.RenderToPanel(DisplayCanvasPanel, _document, _displayState, w, h);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Win2D 渲染失败: {ex.Message}");
            }
        }

        private void UpdateStatusText()
        {
            if (_document == null)
            {
                ImageStatusText.Text = "未打开图像（支持 JXR / PNG / Ultra HDR PNG / JPEG / Ultra HDR JPEG / JXL）";
                return;
            }

            string fmt = ImageCodecService.GetFormatDisplayName(_document.OriginalFormat);
            string colorDesc = _document.ColorInfo.DisplaySummary;
            string extra = _document.ColorInfo.IsHdr
                ? $" | 峰值约 {_document.ColorInfo.EstimatedMaxLuminanceNits:F0} nits"
                : string.Empty;
            string sdrTag = _document.PreviewSdrLayer ? " | [预览 SDR 层]" : string.Empty;
            ImageStatusText.Text = $"{fmt} | {_document.PixelWidth}×{_document.PixelHeight} | {colorDesc}{extra}{sdrTag}";
        }

        #endregion

        #region 打开与保存

        private async void OpenButton_Click(object sender, RoutedEventArgs e)
        {
            await OpenImageAsync();
        }

        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            await SaveImageAsync();
        }

        private async Task OpenImageAsync()
        {
            try
            {
                var picker = new FileOpenPicker();
                ((IInitializeWithWindow)(object)picker).Initialize(_coreWindowHost.Handle);

                picker.ViewMode = PickerViewMode.Thumbnail;
                picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
                picker.FileTypeFilter.Add(".jxr");
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".jxl");

                StorageFile file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    var doc = await ImageCodecService.LoadFromFileAsync(file, _renderer.Device);
                    SetActiveDocument(doc);
                }
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("打开图像失败", ex.Message);
            }
        }

        public async Task OpenImageFromPathAsync(string path)
        {
            try
            {
                var doc = await ImageCodecService.LoadFromPathAsync(path, _renderer.Device);
                SetActiveDocument(doc);
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("打开图像失败", ex.Message);
            }
        }

        private void SetActiveDocument(LoadedImageDocument doc)
        {
            StopLiveHighlighterRendering();
            _renderer.ClearLiveHighlighterMask();
            InvalidateCachedSdrBase();
            var old = _document;
            _document = doc;
            old?.Dispose();

            _dryStrokeContainer.Clear();
            _currentLogicalWidth = 0;
            _currentLogicalHeight = 0;

            _displayState = DisplayColorState.FromCurrentView();
            DisplayStatusText.Text = _displayState.ToDisplayString();

            SyncSdrLayerUiFromDocument();
            UpdateLayoutSizeFromDocument();
            UpdateStatusText();

            // 重置滚动位置和缩放，避免残留偏移导致局部不可见
            MainScrollViewer.ChangeView(0, 0, 1.0f, true);

            SaveButton.IsEnabled = true;
            MainInkToolbar.IsEnabled = true;
            EnableHandMode();
        }

        private async Task SaveImageAsync()
        {
            if (_document == null) return;

            try
            {
                var options = ImageCodecService.BuildSaveFormatOptions(_document.OriginalFormat, _document.ColorInfo.IsHdr);
                string suggestedBase = !string.IsNullOrEmpty(_document.SourceFilePath)
                    ? Path.GetFileNameWithoutExtension(_document.SourceFilePath) + "_edited"
                    : "EditedImage";

                string initialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!string.IsNullOrEmpty(_document.SourceFilePath))
                {
                    string srcDir = Path.GetDirectoryName(_document.SourceFilePath);
                    if (!string.IsNullOrEmpty(srcDir) && Directory.Exists(srcDir))
                    {
                        initialDir = srcDir;
                    }
                }

                string savePath;
                int filterIndex;
                using (var dialog = new System.Windows.Forms.SaveFileDialog())
                {
                    dialog.Title = "保存图像";
                    dialog.Filter = ImageCodecService.BuildSaveDialogFilter(options);
                    dialog.FilterIndex = 1;
                    dialog.AddExtension = true;
                    dialog.OverwritePrompt = true;
                    dialog.FileName = suggestedBase;
                    dialog.InitialDirectory = initialDir;

                    if (dialog.ShowDialog(_coreWindowHost) != System.Windows.Forms.DialogResult.OK)
                        return;

                    savePath = dialog.FileName;
                    filterIndex = dialog.FilterIndex;
                }

                ImageFileFormat targetFormat = ImageCodecService.ResolveSelectedSaveFormat(
                    options, filterIndex, savePath, _document.OriginalFormat);

                // 使用干笔迹容器（含荧光笔），与 PreviewGpuBitmap 预览 100% 一致
                var strokes = _dryStrokeContainer.GetStrokes();
                double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
                double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;
                float[] composited = ImageEditorPipeline.CompositeInkToLinearRgba(
                    _document,
                    strokes,
                    inkW,
                    inkH,
                    _displayState,
                    _renderer.Device);

                // 仅在目标为 Ultra HDR JPEG / Ultra HDR PNG 时单独构建 SDR 层（Ink 以严格 SDR 原色叠加且应用 SDR 独立调节）
                float[] explicitSdrBase = null;
                if (targetFormat == ImageFileFormat.UltraHdrJpeg ||
                    (targetFormat == ImageFileFormat.Jpeg && _document.ColorInfo.IsHdr) ||
                    targetFormat == ImageFileFormat.UltraHdrPng)
                {
                    explicitSdrBase = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(
                        _document,
                        strokes,
                        inkW,
                        inkH,
                        _renderer.Device);
                }

                await ImageCodecService.SaveToPathAsync(
                    savePath,
                    composited,
                    _document.PixelWidth,
                    _document.PixelHeight,
                    _document.ColorInfo,
                    targetFormat,
                    _document.DpiX,
                    _document.DpiY,
                    _document.ExifBytes,
                    _renderer.Device,
                    jxlLossless: true,
                    explicitSdrBaseLinearRgba: explicitSdrBase);

                ImageStatusText.Text = $"已保存: {Path.GetFileName(savePath)} ({ImageCodecService.GetFormatDisplayName(targetFormat)} | {_document.ColorInfo.DisplaySummary})";
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("保存图像失败", ex.Message);
            }
        }

        private async Task ShowErrorDialogAsync(string title, string message)
        {
            System.Diagnostics.Debug.WriteLine($"{title}: {message}");
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = message,
                    CloseButtonText = "确定",
                    XamlRoot = this.XamlRoot
                };
                await dialog.ShowAsync();
            }
            catch
            {
                // 若 XamlRoot 尚未就绪，降级为调试日志
            }
        }

        #endregion

        #region 裁剪与工具切换

        private void CropButton_Click(object sender, RoutedEventArgs e)
        {
            if (_document == null) return;

            CropButton.IsChecked = true;
            HandToolButton.IsChecked = false;
            MainInkToolbar.ActiveTool = null;

            double w = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
            double h = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
            cropControl.Visibility = Visibility.Visible;
            cropControl.Initialize(w, h);
        }

        private void CropControl_SelectionChanged(object sender, bool hasSelection)
        {
            CropButtonPanel.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CropControl_CropCancelled(object sender, EventArgs e)
        {
            cropControl.Visibility = Visibility.Collapsed;
            CropButtonPanel.Visibility = Visibility.Collapsed;
            CropButton.IsChecked = false;
        }

        private void CropControl_CropConfirmed(object sender, Windows.Foundation.Rect uiCropRect)
        {
            try
            {
                cropControl.Visibility = Visibility.Collapsed;
                CropButtonPanel.Visibility = Visibility.Collapsed;
                CropButton.IsChecked = false;
                EnableHandMode();

                if (_document == null) return;

                double uiW = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
                double uiH = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
                if (uiW <= 0 || uiH <= 0) return;

                double scaleX = _document.PixelWidth / uiW;
                double scaleY = _document.PixelHeight / uiH;
                var pixelRect = new Windows.Foundation.Rect(
                    Math.Round(uiCropRect.X * scaleX),
                    Math.Round(uiCropRect.Y * scaleY),
                    Math.Round(uiCropRect.Width * scaleX),
                    Math.Round(uiCropRect.Height * scaleY));

                // 精确像素裁切
                InvalidateCachedSdrBase();
                ImageEditorPipeline.Crop(_document, pixelRect, _renderer.Device);

                // 按精确像素换算后的逻辑尺寸更新所有叠加层，防止 0.5px 累积偏移
                double newLogicalW = _document.PixelWidth / scaleX;
                double newLogicalH = _document.PixelHeight / scaleY;
                double translateX = -pixelRect.X / scaleX;
                double translateY = -pixelRect.Y / scaleY;

                var strokes = _dryStrokeContainer.GetStrokes();
                if (strokes.Count > 0)
                {
                    var translation = Matrix3x2.CreateTranslation((float)translateX, (float)translateY);
                    foreach (var stroke in strokes)
                    {
                        stroke.PointTransform = Matrix3x2.Multiply(stroke.PointTransform, translation);
                    }
                }

                _currentLogicalWidth = newLogicalW;
                _currentLogicalHeight = newLogicalH;
                ImageGrid.Width = newLogicalW;
                ImageGrid.Height = newLogicalH;
                DisplayCanvasPanel.Width = newLogicalW;
                DisplayCanvasPanel.Height = newLogicalH;
                inkCanvas.Width = newLogicalW;
                inkCanvas.Height = newLogicalH;
                cropControl.Width = newLogicalW;
                cropControl.Height = newLogicalH;

                RebuildCompositedDisplayAndRender();
                UpdateStatusText();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Crop Error: {ex.Message}");
            }
        }

        private void ConfirmCrop_Click(object sender, RoutedEventArgs e)
        {
            cropControl.Confirm();
        }

        private void CancelCrop_Click(object sender, RoutedEventArgs e)
        {
            cropControl.Cancel();
            EnableHandMode();
        }

        private void EnableHandMode()
        {
            if (cropControl.Visibility == Visibility.Visible)
            {
                cropControl.Cancel();
            }

            _isHandMode = true;
            _isEraserMode = false;
            _isCurrentToolHighlighter = false;
            _isDrawingLiveHighlighter = false;
            _liveHighlighterDirty = false;
            StopLiveHighlighterRendering();
            _renderer.ClearLiveHighlighterMask();
            _liveHighlighterPoints.Clear();
            _lastErasePoint = null;
            inkCanvas.InkPresenter.IsInputEnabled = false;

            HandToolButton.IsChecked = true;
            CropButton.IsChecked = false;
            MainInkToolbar.ActiveTool = null;
        }

        private void EnableInkMode()
        {
            if (cropControl.Visibility == Visibility.Visible)
            {
                cropControl.Cancel();
            }

            _isHandMode = false;
            _lastErasePoint = null;
            inkCanvas.InkPresenter.IsInputEnabled = true;

            if (MainInkToolbar.ActiveTool is InkToolbarEraserButton)
            {
                _isEraserMode = true;
                _isCurrentToolHighlighter = false;
                inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.None;
            }
            else if (MainInkToolbar.ActiveTool is InkToolbarHighlighterButton)
            {
                _isEraserMode = false;
                _isCurrentToolHighlighter = true;
                inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.None;
                SyncWetInkAttributesForHdr();
            }
            else
            {
                _isEraserMode = false;
                _isCurrentToolHighlighter = false;
                inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.Inking;
            }

            HandToolButton.IsChecked = false;
            CropButton.IsChecked = false;
        }

        private void HandToolButton_Click(object sender, RoutedEventArgs e)
        {
            HandToolButton.IsChecked = true;
            EnableHandMode();
        }

        private void InkToolbar_ActiveToolChanged(InkToolbar sender, object args)
        {
            if (sender.ActiveTool != null)
            {
                EnableInkMode();
            }
        }

        #endregion

        #region 抓手拖拽与惯性滚动

        private void MainScrollViewer_PointerPressed(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (_isHandMode)
            {
                StopInertia();

                _lastDragPoint = e.GetCurrentPoint(MainScrollViewer).Position;
                _velocity = Vector2.Zero;
                _lastMoveTime = DateTime.Now;

                (sender as UIElement).CapturePointer(e.Pointer);
                e.Handled = true;
            }
        }

        private void MainScrollViewer_PointerMoved(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (_isHandMode && _lastDragPoint.HasValue)
            {
                var currentPoint = e.GetCurrentPoint(MainScrollViewer).Position;
                var currentTime = DateTime.Now;

                double deltaX = currentPoint.X - _lastDragPoint.Value.X;
                double deltaY = currentPoint.Y - _lastDragPoint.Value.Y;

                double dt = (currentTime - _lastMoveTime).TotalMilliseconds;
                if (dt > 0)
                {
                    _velocity = new Vector2((float)(deltaX / dt), (float)(deltaY / dt));
                }

                MainScrollViewer.ChangeView(MainScrollViewer.HorizontalOffset - deltaX, MainScrollViewer.VerticalOffset - deltaY, null, true);

                _lastDragPoint = currentPoint;
                _lastMoveTime = currentTime;
                e.Handled = true;
            }
        }

        private void MainScrollViewer_PointerReleased(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (_isHandMode)
            {
                _lastDragPoint = null;
                (sender as UIElement).ReleasePointerCapture(e.Pointer);
                e.Handled = true;

                if ((DateTime.Now - _lastMoveTime).TotalMilliseconds > 50)
                {
                    _velocity = Vector2.Zero;
                }

                if (_velocity.LengthSquared() > VelocityThreshold * VelocityThreshold)
                {
                    StartInertia();
                }
            }
        }

        private void StartInertia()
        {
            if (!_isInertiaRendering)
            {
                CompositionTarget.Rendering += OnCompositionTargetRendering;
                _isInertiaRendering = true;
            }
        }

        private void StopInertia()
        {
            if (_isInertiaRendering)
            {
                CompositionTarget.Rendering -= OnCompositionTargetRendering;
                _isInertiaRendering = false;
            }
        }

        private void OnCompositionTargetRendering(object sender, object e)
        {
            double dt = 16.6;
            double dX = _velocity.X * dt;
            double dY = _velocity.Y * dt;

            MainScrollViewer.ChangeView(MainScrollViewer.HorizontalOffset - dX, MainScrollViewer.VerticalOffset - dY, null, true);

            _velocity *= (float)Friction;
            if (_velocity.LengthSquared() < 0.001)
            {
                StopInertia();
            }
        }

        #endregion

        public bool IsCheckedNegation(bool? value) => !(value == true);
    }
}

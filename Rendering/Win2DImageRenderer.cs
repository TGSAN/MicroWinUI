using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using MicroWinUI.Imaging;
using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Display;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// Win2D 自绘 HDR/WCG/SDR 图像渲染器（支持纯 GPU 零回读实时荧光笔 Multiply 与干墨水合成）
    /// </summary>
    public sealed class Win2DImageRenderer : IDisposable
    {
        private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut(1.0f);

        private readonly CanvasDevice _device;
        private CanvasSwapChain _swapChain;
        private DirectXPixelFormat _currentSwapChainFormat;
        private int _currentPixelWidth;
        private int _currentPixelHeight;

        private enum LiveInkOverlayMode
        {
            None,
            HighlighterMultiply,
            SourceOverLinear
        }

        // 纯 GPU 实时荧光笔 / 铅笔掩膜（复用，仅在尺寸变更时重建）
        private CanvasRenderTarget _liveMaskRt;
        private int _liveMaskW;
        private int _liveMaskH;
        private LiveInkOverlayMode _liveOverlayMode = LiveInkOverlayMode.None;
        private float _liveOverlayWhiteGain = 1.0f;

        // 可复用的干墨水/矢量标注 GPU 合成缓冲（静态底图缓存 + 矢量局部脏区合成，消除拖拽缩放时全图重绘）
        private CanvasRenderTarget _dryOutputRt;
        private CanvasRenderTarget _dryStaticBaseRt;
        private CanvasRenderTarget _dryPingPongRt;
        private CanvasRenderTarget _dryScratchBgra;
        private int _dryCacheW;
        private int _dryCacheH;

        private CanvasBitmap _cachedStaticBaseSource;
        private long _cachedStaticStrokeVersion = long.MinValue;
        private float _cachedStaticGain = float.NaN;
        private double _cachedStaticInkW = double.NaN;
        private double _cachedStaticInkH = double.NaN;
        private long _dryStaticBaseStamp = 0;

        private bool _dryOutputInitialized = false;
        private CanvasBitmap _dryOutputStaticRef = null;
        private long _dryOutputStaticStamp = -1;
        private Rect? _lastVectorDirtyRect = null;

        private bool _disposed;

        public CanvasDevice Device => _device;
        public CanvasSwapChain SwapChain => _swapChain;

        public Win2DImageRenderer(CanvasDevice device = null)
        {
            _device = device ?? CanvasDevice.GetSharedDevice();
        }

        private static float[] BuildSrgbToLinearLut(float gain)
        {
            float[] lut = new float[256];
            for (int i = 0; i < 256; i++)
            {
                lut[i] = (float)(ColorMath.SrgbToLinear(i / 255.0) * gain);
            }
            return lut;
        }

        /// <summary>
        /// 为目标显示器色彩状态选择最佳 SwapChain 像素格式
        /// </summary>
        public DirectXPixelFormat SelectTargetPixelFormat(DisplayColorState display)
        {
            if (display != null && display.UsesFp16SwapChain &&
                _device.IsPixelFormatSupported(DirectXPixelFormat.R16G16B16A16Float))
            {
                return DirectXPixelFormat.R16G16B16A16Float;
            }
            return DirectXPixelFormat.B8G8R8A8UIntNormalized;
        }

        /// <summary>
        /// 计算 SwapChain 的 DXGI 缩放矩阵。
        /// 注意：SwapChainPanel 已自动应用 CompositionScale（DPI × ZoomFactor），
        /// 因此 TransformMatrix 只需将 SwapChain 物理像素映射到面板逻辑尺寸，绝不能再乘 CompositionScaleX/Y！
        /// </summary>
        public static Matrix3x2 ComputeSwapChainTransform(
            double logicalWidth,
            double logicalHeight,
            int swapChainPixelWidth,
            int swapChainPixelHeight)
        {
            float scaleX = (float)(logicalWidth / Math.Max(1, swapChainPixelWidth));
            float scaleY = (float)(logicalHeight / Math.Max(1, swapChainPixelHeight));
            return Matrix3x2.CreateScale(scaleX, scaleY);
        }

        /// <summary>
        /// 纯 GPU 更新实时荧光笔白底 sRGB 滤光掩膜（零 GetPixelBytes / 零 SetPixelBytes）
        /// </summary>
        public void UpdateLiveHighlighterMask(
            InkStroke liveStroke,
            double inkCanvasWidth,
            double inkCanvasHeight,
            LoadedImageDocument document)
        {
            if (_disposed || liveStroke == null || document == null)
                return;

            int maxDim = Math.Min((int)_device.MaximumBitmapSizeInPixels, 8192);
            ComputeTargetSize(document.PixelWidth, document.PixelHeight, maxDim, out int targetPxW, out int targetPxH);

            if (_liveMaskRt == null || _liveMaskW != targetPxW || _liveMaskH != targetPxH)
            {
                _liveMaskRt?.Dispose();
                _liveMaskRt = new CanvasRenderTarget(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    CanvasAlphaMode.Premultiplied);
                _liveMaskW = targetPxW;
                _liveMaskH = targetPxH;
            }

            var clone = liveStroke.Clone();
            var attr = clone.DrawingAttributes;
            attr.DrawAsHighlighter = false;
            attr.Color = Color.FromArgb(255, attr.Color.R, attr.Color.G, attr.Color.B);
            clone.DrawingAttributes = attr;

            float scaleX = inkCanvasWidth > 0 ? (float)(targetPxW / inkCanvasWidth) : 1.0f;
            float scaleY = inkCanvasHeight > 0 ? (float)(targetPxH / inkCanvasHeight) : 1.0f;

            using (var ds = _liveMaskRt.CreateDrawingSession())
            {
                // 透明底绘制不透明纯色荧光笔，配合 UnPremul -> sRGB->Linear -> Premul -> (C - A + 1)
                // 得到物理精确的线性滤光图 M = 1 - sa + sa * H_lin（连抗锯齿边缘都与 CPU 路径 100% 一致）
                ds.Clear(Colors.Transparent);
                if (!float.IsNaN(scaleX) && !float.IsNaN(scaleY) && !float.IsInfinity(scaleX) && !float.IsInfinity(scaleY))
                {
                    ds.Transform = Matrix3x2.CreateScale(scaleX, scaleY);
                }
                ds.DrawInk(new[] { clone });
            }

            _liveOverlayMode = LiveInkOverlayMode.HighlighterMultiply;
        }

        /// <summary>
        /// 纯 GPU 更新实时普通/铅笔笔迹 sRGB 掩膜（保持原始 DrawingAttributes，零 CPU 回读/上传）。
        /// 在 RenderToSession 中按线性 Source-Over 与底图精确合成，确保绘制时、松手后与保存输出 100% 一致。
        /// </summary>
        public void UpdateLiveSourceOverInkMask(
            InkStroke liveStroke,
            double inkCanvasWidth,
            double inkCanvasHeight,
            LoadedImageDocument document,
            float inkWhiteGain)
        {
            if (_disposed || liveStroke == null || document == null)
                return;

            int maxDim = Math.Min((int)_device.MaximumBitmapSizeInPixels, 8192);
            ComputeTargetSize(document.PixelWidth, document.PixelHeight, maxDim, out int targetPxW, out int targetPxH);

            if (_liveMaskRt == null || _liveMaskW != targetPxW || _liveMaskH != targetPxH)
            {
                _liveMaskRt?.Dispose();
                _liveMaskRt = new CanvasRenderTarget(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    CanvasAlphaMode.Premultiplied);
                _liveMaskW = targetPxW;
                _liveMaskH = targetPxH;
            }

            float scaleX = inkCanvasWidth > 0 ? (float)(targetPxW / inkCanvasWidth) : 1.0f;
            float scaleY = inkCanvasHeight > 0 ? (float)(targetPxH / inkCanvasHeight) : 1.0f;

            using (var ds = _liveMaskRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                if (!float.IsNaN(scaleX) && !float.IsNaN(scaleY) && !float.IsInfinity(scaleX) && !float.IsInfinity(scaleY))
                {
                    ds.Transform = Matrix3x2.CreateScale(scaleX, scaleY);
                }
                ds.DrawInk(new[] { liveStroke });
            }

            _liveOverlayWhiteGain = inkWhiteGain;
            _liveOverlayMode = LiveInkOverlayMode.SourceOverLinear;
        }

        /// <summary>
        /// 清除实时荧光笔叠加滤光掩膜
        /// </summary>
        public void ClearLiveHighlighterMask()
        {
            ClearLiveInkOverlay();
        }

        /// <summary>
        /// 清除实时 GPU 笔迹叠加层（荧光笔 Multiply 与铅笔线性 Source-Over 共用）
        /// </summary>
        public void ClearLiveInkOverlay()
        {
            _liveOverlayMode = LiveInkOverlayMode.None;
        }

        private static void ComputeTargetSize(int srcW, int srcH, int maxDim, out int targetW, out int targetH)
        {
            targetW = Math.Max(1, Math.Min(srcW, maxDim));
            targetH = Math.Max(1, Math.Min(srcH, maxDim));
            if (srcW > maxDim || srcH > maxDim)
            {
                double scale = Math.Min((double)maxDim / srcW, (double)maxDim / srcH);
                targetW = Math.Max(1, (int)Math.Round(srcW * scale));
                targetH = Math.Max(1, (int)Math.Round(srcH * scale));
            }
        }

        /// <summary>
        /// 根据文档像素尺寸、UI 逻辑尺寸、DPI 与显示器色彩状态更新并绘制 CanvasSwapChainPanel
        /// </summary>
        public void RenderToPanel(
            CanvasSwapChainPanel panel,
            LoadedImageDocument document,
            DisplayColorState display,
            double logicalWidth,
            double logicalHeight,
            bool syncVBlank = true)
        {
            var displayBitmap = document?.ActiveDisplayGpuBitmap;
            if (_disposed || panel == null || document == null || displayBitmap == null)
                return;

            if (logicalWidth <= 0 || logicalHeight <= 0)
                return;

            DirectXPixelFormat targetFormat = SelectTargetPixelFormat(display);

            int maxDim = Math.Min((int)_device.MaximumBitmapSizeInPixels, 8192);
            ComputeTargetSize(document.PixelWidth, document.PixelHeight, maxDim, out int targetPxW, out int targetPxH);

            if (_swapChain == null ||
                _currentSwapChainFormat != targetFormat ||
                _currentPixelWidth != targetPxW ||
                _currentPixelHeight != targetPxH)
            {
                var old = _swapChain;
                _swapChain = new CanvasSwapChain(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    targetFormat,
                    2,
                    CanvasAlphaMode.Premultiplied);
                _currentSwapChainFormat = targetFormat;
                _currentPixelWidth = targetPxW;
                _currentPixelHeight = targetPxH;
                panel.SwapChain = _swapChain;
                old?.Dispose();
            }

            // 将 SwapChain 物理像素映射到面板逻辑尺寸（SwapChainPanel 会自动叠加 CompositionScale）
            _swapChain.TransformMatrix = ComputeSwapChainTransform(logicalWidth, logicalHeight, targetPxW, targetPxH);

            // 若处于“预览 SDR 层”模式，使用临时 SDR 相对亮度描述渲染，不修改原文档 ColorInfo
            var renderColorInfo = document.ColorInfo;
            if (document.PreviewSdrLayer)
            {
                renderColorInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };
            }

            using (var ds = _swapChain.CreateDrawingSession(Colors.Transparent))
            {
                RenderToSession(
                    ds,
                    displayBitmap,
                    renderColorInfo,
                    display,
                    targetFormat,
                    new Rect(0, 0, targetPxW, targetPxH),
                    drawCheckerboard: document.HasAlpha,
                    liveHighlighterMaskBgra: _liveOverlayMode == LiveInkOverlayMode.HighlighterMultiply ? _liveMaskRt : null,
                    liveSourceOverInkBgra: _liveOverlayMode == LiveInkOverlayMode.SourceOverLinear ? _liveMaskRt : null,
                    liveSourceOverWhiteGain: _liveOverlayWhiteGain);
            }

            if (syncVBlank)
                _swapChain.Present();
            else
                _swapChain.Present(0);
        }

        /// <summary>
        /// 纯 GPU 干墨水与矢量标注合成（零 CPU 像素回读/上传）。
        /// 同时精确支持普通笔迹（Source-Over + SDR 白点增益）、荧光笔（线性 Multiply，保留 HDR > 1.0 亮度）及矢量标注。
        /// 返回的 CanvasRenderTarget 由调用方负责托管与释放。
        /// </summary>
        public static CanvasRenderTarget CompositeDryInkOnGpu(
            CanvasDevice device,
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain)
        {
            return CompositeDryInkOnGpu(device, baseBitmap, strokes, inkCanvasWidth, inkCanvasHeight, inkWhiteGain, null, null);
        }

        /// <summary>
        /// 复用渲染器内部显存缓冲执行纯 GPU 干墨水与矢量标注合成（静态底图缓存 + 矢量局部脏区合成）。
        /// 返回的纹理所有权归 Win2DImageRenderer 所有，调用方不得 Dispose（传入 SetPreviewGpuBitmap 时设 takeOwnership: false）。
        /// </summary>
        public CanvasBitmap CompositeDryInkOnGpuCached(
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            IReadOnlyList<VectorAnnotation> annotations = null,
            Guid? editingTextId = null,
            long strokesVersion = -1)
        {
            if (_disposed || baseBitmap == null) return baseBitmap;

            int width = (int)baseBitmap.SizeInPixels.Width;
            int height = (int)baseBitmap.SizeInPixels.Height;

            bool hasStrokes = strokes != null && strokes.Count > 0;
            bool hasVisibleAnnotations = HasVisibleAnnotations(annotations, editingTextId);
            if (!hasStrokes && !hasVisibleAnnotations)
            {
                _dryOutputInitialized = false;
                _dryOutputStaticRef = null;
                _lastVectorDirtyRect = null;
                return baseBitmap;
            }

            EnsureDryCacheTargets(width, height);

            // 1. 解析或更新静态底图缓存（baseBitmap + 干墨水笔迹）
            CanvasBitmap staticSource;
            if (!hasStrokes)
            {
                if (!ReferenceEquals(_cachedStaticBaseSource, baseBitmap))
                {
                    _cachedStaticBaseSource = baseBitmap;
                    _dryStaticBaseStamp++;
                }
                staticSource = baseBitmap;
            }
            else
            {
                bool canReuseStatic =
                    strokesVersion >= 0 &&
                    _dryStaticBaseRt != null &&
                    ReferenceEquals(_cachedStaticBaseSource, baseBitmap) &&
                    _cachedStaticStrokeVersion == strokesVersion &&
                    Math.Abs(_cachedStaticGain - inkWhiteGain) < 1e-4f &&
                    Math.Abs(_cachedStaticInkW - inkCanvasWidth) < 0.01 &&
                    Math.Abs(_cachedStaticInkH - inkCanvasHeight) < 0.01;

                if (!canReuseStatic)
                {
                    if (_dryStaticBaseRt == null)
                    {
                        _dryStaticBaseRt = new CanvasRenderTarget(
                            _device, width, height, 96.0f,
                            DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
                    }

                    CompositeDryInkCore(
                        _device,
                        baseBitmap,
                        strokes,
                        inkCanvasWidth,
                        inkCanvasHeight,
                        inkWhiteGain,
                        annotations: null,
                        editingTextId: null,
                        ref _dryStaticBaseRt,
                        ref _dryPingPongRt,
                        _dryScratchBgra,
                        disposeIntermediatesOnFailure: false);

                    _cachedStaticBaseSource = baseBitmap;
                    _cachedStaticStrokeVersion = strokesVersion;
                    _cachedStaticGain = inkWhiteGain;
                    _cachedStaticInkW = inkCanvasWidth;
                    _cachedStaticInkH = inkCanvasHeight;
                    _dryStaticBaseStamp++;
                    _dryOutputInitialized = false;
                    _lastVectorDirtyRect = null;
                }

                staticSource = _dryStaticBaseRt;
            }

            // 2. 只有干笔迹无可见矢量标注时直接返回静态层
            if (!hasVisibleAnnotations)
            {
                _dryOutputInitialized = false;
                _dryOutputStaticRef = null;
                _lastVectorDirtyRect = null;
                return staticSource;
            }

            // 3. 合成矢量标注：静态层未变且脏区面积 < 65% 时走极速局部脏区合成
            float[] penLut = Math.Abs(inkWhiteGain - 1.0f) < 1e-4f
                ? SrgbToLinearLut
                : BuildSrgbToLinearLut(inkWhiteGain);

            Rect? curVecBounds = ComputeVisibleAnnotationsDirtyRect(annotations, editingTextId, width, height);
            bool canIncremental =
                _dryOutputInitialized &&
                ReferenceEquals(_dryOutputStaticRef, staticSource) &&
                _dryOutputStaticStamp == _dryStaticBaseStamp;

            if (canIncremental)
            {
                Rect? merged = UnionRect(_lastVectorDirtyRect, curVecBounds);
                if (!merged.HasValue)
                    return _dryOutputRt;

                Rect dirty = ClampAndSnapRect(merged.Value, width, height);
                if (dirty.Width > 0 && dirty.Height > 0 && (dirty.Width * dirty.Height) < (width * height * 0.65))
                {
                    using (var dsOut = _dryOutputRt.CreateDrawingSession())
                    {
                        dsOut.DrawImage(staticSource, dirty, dirty);
                    }

                    if (curVecBounds.HasValue)
                    {
                        using (var dsVec = _dryScratchBgra.CreateDrawingSession())
                        {
                            dsVec.Blend = CanvasBlend.Copy;
                            dsVec.FillRectangle(dirty, Colors.Transparent);
                            dsVec.Blend = CanvasBlend.SourceOver;
                            dsVec.Transform = Matrix3x2.Identity;
                            using (dsVec.CreateLayer(1.0f, dirty))
                            {
                                VectorAnnotationRenderer.DrawAnnotations(dsVec, annotations, editingTextId);
                            }
                        }

                        using (var crop = new CropEffect { Source = _dryScratchBgra, SourceRectangle = dirty })
                        using (var table = new TableTransferEffect
                        {
                            Source = crop,
                            RedTable = penLut,
                            GreenTable = penLut,
                            BlueTable = penLut,
                            ClampOutput = false,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        })
                        using (var dsOut = _dryOutputRt.CreateDrawingSession())
                        {
                            dsOut.DrawImage(table, dirty, dirty);
                        }
                    }

                    _lastVectorDirtyRect = curVecBounds;
                    return _dryOutputRt;
                }
            }

            // 全图回退路径（首次、静态层变更或脏区面积 >= 65%）
            using (var dsOut = _dryOutputRt.CreateDrawingSession())
            {
                dsOut.Clear(Colors.Transparent);
                dsOut.DrawImage(staticSource);
            }

            using (var dsVec = _dryScratchBgra.CreateDrawingSession())
            {
                dsVec.Clear(Colors.Transparent);
                dsVec.Transform = Matrix3x2.Identity;
                VectorAnnotationRenderer.DrawAnnotations(dsVec, annotations, editingTextId);
            }

            using (var table = new TableTransferEffect
            {
                Source = _dryScratchBgra,
                RedTable = penLut,
                GreenTable = penLut,
                BlueTable = penLut,
                ClampOutput = false,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            })
            using (var dsOut = _dryOutputRt.CreateDrawingSession())
            {
                dsOut.DrawImage(table);
            }

            _dryOutputInitialized = true;
            _dryOutputStaticRef = staticSource;
            _dryOutputStaticStamp = _dryStaticBaseStamp;
            _lastVectorDirtyRect = curVecBounds;
            return _dryOutputRt;
        }

        /// <summary>
        /// 使干墨水/矢量缓存失效（在底图原地变更、重置文档等场景调用）
        /// </summary>
        public void InvalidateDryCache()
        {
            _dryOutputInitialized = false;
            _dryOutputStaticRef = null;
            _lastVectorDirtyRect = null;
            _cachedStaticBaseSource = null;
            _cachedStaticStrokeVersion = long.MinValue;
            _dryStaticBaseStamp++;
        }

        private static Rect? ComputeVisibleAnnotationsDirtyRect(
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? editingTextId,
            int width,
            int height)
        {
            if (annotations == null || annotations.Count == 0)
                return null;

            Rect? union = null;
            for (int i = 0; i < annotations.Count; i++)
            {
                var item = annotations[i];
                if (item == null) continue;

                if (editingTextId.HasValue && item.Id == editingTextId.Value)
                {
                    if (!(item.Kind == AnnotationKind.Text && !string.IsNullOrEmpty(item.Text)))
                    {
                        continue;
                    }
                }

                Rect b = item.GetBounds();
                double pad;
                switch (item.Kind)
                {
                    case AnnotationKind.Rectangle:
                    case AnnotationKind.Ellipse:
                        pad = item.StrokeThickness + 10.0;
                        break;
                    case AnnotationKind.Arrow:
                        pad = Math.Max(item.StrokeThickness * 6.0, 56.0);
                        break;
                    case AnnotationKind.Text:
                        pad = Math.Max(item.FontSize * 0.75, item.TextOutlineThickness * 4.0) + 28.0;
                        break;
                    default:
                        pad = 16.0;
                        break;
                }

                var expanded = new Rect(
                    b.Left - pad,
                    b.Top - pad,
                    b.Width + pad * 2.0,
                    b.Height + pad * 2.0);
                union = UnionRect(union, expanded);
            }

            if (!union.HasValue)
                return null;

            Rect clamped = ClampAndSnapRect(union.Value, width, height);
            return (clamped.Width > 0 && clamped.Height > 0) ? clamped : (Rect?)null;
        }

        private static Rect? UnionRect(Rect? a, Rect? b)
        {
            if (!a.HasValue) return b;
            if (!b.HasValue) return a;
            double left = Math.Min(a.Value.Left, b.Value.Left);
            double top = Math.Min(a.Value.Top, b.Value.Top);
            double right = Math.Max(a.Value.Right, b.Value.Right);
            double bottom = Math.Max(a.Value.Bottom, b.Value.Bottom);
            return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
        }

        private static Rect ClampAndSnapRect(Rect rect, int width, int height)
        {
            double left = Math.Max(0.0, Math.Floor(rect.Left));
            double top = Math.Max(0.0, Math.Floor(rect.Top));
            double right = Math.Min(width, Math.Ceiling(rect.Right));
            double bottom = Math.Min(height, Math.Ceiling(rect.Bottom));
            if (right <= left || bottom <= top)
                return new Rect(0, 0, 0, 0);
            return new Rect(left, top, right - left, bottom - top);
        }

        private void EnsureDryCacheTargets(int width, int height)
        {
            if (_dryOutputRt != null && _dryScratchBgra != null && _dryCacheW == width && _dryCacheH == height)
                return;

            DisposeDryCacheTargets();
            _dryOutputRt = new CanvasRenderTarget(
                _device, width, height, 96.0f,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
            _dryScratchBgra = new CanvasRenderTarget(
                _device, width, height, 96.0f,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
            _dryCacheW = width;
            _dryCacheH = height;
        }

        private void DisposeDryCacheTargets()
        {
            _dryOutputRt?.Dispose();
            _dryOutputRt = null;
            _dryStaticBaseRt?.Dispose();
            _dryStaticBaseRt = null;
            _dryPingPongRt?.Dispose();
            _dryPingPongRt = null;
            _dryScratchBgra?.Dispose();
            _dryScratchBgra = null;
            _dryCacheW = 0;
            _dryCacheH = 0;

            _cachedStaticBaseSource = null;
            _cachedStaticStrokeVersion = long.MinValue;
            _cachedStaticGain = float.NaN;
            _cachedStaticInkW = double.NaN;
            _cachedStaticInkH = double.NaN;
            _dryOutputInitialized = false;
            _dryOutputStaticRef = null;
            _dryOutputStaticStamp = -1;
            _lastVectorDirtyRect = null;
        }

        public static bool HasVisibleAnnotations(IReadOnlyList<VectorAnnotation> annotations, Guid? editingTextId = null)
        {
            if (annotations == null) return false;
            for (int i = 0; i < annotations.Count; i++)
            {
                var a = annotations[i];
                if (a == null) continue;
                if (editingTextId.HasValue && a.Id == editingTextId.Value)
                {
                    if (a.Kind == AnnotationKind.Text && !string.IsNullOrEmpty(a.Text))
                    {
                        return true;
                    }
                    continue;
                }
                return true;
            }
            return false;
        }

        /// <summary>
        /// 纯 GPU 干墨水与矢量标注合成（支持编辑态文字实时描边渲染）。
        /// </summary>
        public static CanvasRenderTarget CompositeDryInkOnGpu(
            CanvasDevice device,
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? excludeAnnotationId = null)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (baseBitmap == null) throw new ArgumentNullException(nameof(baseBitmap));

            int width = (int)baseBitmap.SizeInPixels.Width;
            int height = (int)baseBitmap.SizeInPixels.Height;

            var curRt = new CanvasRenderTarget(
                device, width, height, 96.0f,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);

            bool hasStrokes = strokes != null && strokes.Count > 0;
            bool hasVisibleAnnotations = HasVisibleAnnotations(annotations, excludeAnnotationId);

            if (!hasStrokes && !hasVisibleAnnotations)
            {
                using (var ds = curRt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    ds.DrawImage(baseBitmap);
                }
                return curRt;
            }

            var scratchBgra = new CanvasRenderTarget(
                device, width, height, 96.0f,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
            CanvasRenderTarget pingPongRt = null;

            try
            {
                return CompositeDryInkCore(
                    device,
                    baseBitmap,
                    strokes,
                    inkCanvasWidth,
                    inkCanvasHeight,
                    inkWhiteGain,
                    annotations,
                    excludeAnnotationId,
                    ref curRt,
                    ref pingPongRt,
                    scratchBgra,
                    disposeIntermediatesOnFailure: true);
            }
            finally
            {
                scratchBgra.Dispose();
                pingPongRt?.Dispose();
            }
        }

        private static CanvasRenderTarget CompositeDryInkCore(
            CanvasDevice device,
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? editingTextId,
            ref CanvasRenderTarget curRt,
            ref CanvasRenderTarget pingPongRt,
            CanvasRenderTarget scratchBgra,
            bool disposeIntermediatesOnFailure)
        {
            int width = (int)baseBitmap.SizeInPixels.Width;
            int height = (int)baseBitmap.SizeInPixels.Height;

            try
            {
                using (var ds = curRt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    ds.DrawImage(baseBitmap);
                }

                bool hasStrokes = strokes != null && strokes.Count > 0;
                bool hasVisibleAnnotations = HasVisibleAnnotations(annotations, editingTextId);

                if (!hasStrokes && !hasVisibleAnnotations)
                    return curRt;

                Matrix3x2 transform = Matrix3x2.Identity;
                if (inkCanvasWidth > 0 && inkCanvasHeight > 0)
                {
                    float sx = (float)(width / inkCanvasWidth);
                    float sy = (float)(height / inkCanvasHeight);
                    if (!float.IsNaN(sx) && !float.IsNaN(sy) && !float.IsInfinity(sx) && !float.IsInfinity(sy))
                        transform = Matrix3x2.CreateScale(sx, sy);
                }

                float[] penLut = Math.Abs(inkWhiteGain - 1.0f) < 1e-4f
                    ? SrgbToLinearLut
                    : BuildSrgbToLinearLut(inkWhiteGain);

                if (hasStrokes)
                {
                    var batch = new List<InkStroke>();
                    int index = 0;

                    while (index < strokes.Count)
                    {
                        var first = strokes[index];
                        bool isHighlighter = first.DrawingAttributes.DrawAsHighlighter;
                        Color hlColor = first.DrawingAttributes.Color;
                        batch.Clear();

                        if (isHighlighter)
                        {
                            while (index < strokes.Count &&
                                   strokes[index].DrawingAttributes.DrawAsHighlighter &&
                                   strokes[index].DrawingAttributes.Color.R == hlColor.R &&
                                   strokes[index].DrawingAttributes.Color.G == hlColor.G &&
                                   strokes[index].DrawingAttributes.Color.B == hlColor.B)
                            {
                                var clone = strokes[index].Clone();
                                var attr = clone.DrawingAttributes;
                                attr.DrawAsHighlighter = false;
                                attr.Color = Color.FromArgb(255, attr.Color.R, attr.Color.G, attr.Color.B);
                                clone.DrawingAttributes = attr;
                                batch.Add(clone);
                                index++;
                            }

                            using (var dsMask = scratchBgra.CreateDrawingSession())
                            {
                                dsMask.Clear(Colors.Transparent);
                                dsMask.Transform = transform;
                                dsMask.DrawInk(batch);
                            }

                            if (pingPongRt == null)
                            {
                                pingPongRt = new CanvasRenderTarget(
                                    device, width, height, 96.0f,
                                    DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
                            }

                            var hlDisposables = new List<IDisposable>();
                            try
                            {
                                ICanvasImage linearFilter = BuildLinearHighlighterFilterEffect(scratchBgra, hlDisposables);
                                var mul = new ArithmeticCompositeEffect
                                {
                                    Source1 = curRt,
                                    Source2 = linearFilter,
                                    MultiplyAmount = 1.0f,
                                    Source1Amount = 0.0f,
                                    Source2Amount = 0.0f,
                                    Offset = 0.0f,
                                    ClampOutput = false,
                                    BufferPrecision = CanvasBufferPrecision.Precision16Float
                                };
                                hlDisposables.Add(mul);

                                using (var dsNext = pingPongRt.CreateDrawingSession())
                                {
                                    dsNext.Clear(Colors.Transparent);
                                    dsNext.DrawImage(mul);
                                }
                            }
                            finally
                            {
                                for (int d = hlDisposables.Count - 1; d >= 0; d--) hlDisposables[d].Dispose();
                            }

                            var tmp = curRt;
                            curRt = pingPongRt;
                            pingPongRt = tmp;
                        }
                        else
                        {
                            while (index < strokes.Count && !strokes[index].DrawingAttributes.DrawAsHighlighter)
                            {
                                batch.Add(strokes[index]);
                                index++;
                            }

                            using (var dsInk = scratchBgra.CreateDrawingSession())
                            {
                                dsInk.Clear(Colors.Transparent);
                                dsInk.Transform = transform;
                                dsInk.DrawInk(batch);
                            }

                            using (var table = new TableTransferEffect
                            {
                                Source = scratchBgra,
                                RedTable = penLut,
                                GreenTable = penLut,
                                BlueTable = penLut,
                                ClampOutput = false,
                                BufferPrecision = CanvasBufferPrecision.Precision16Float
                            })
                            using (var dsOut = curRt.CreateDrawingSession())
                            {
                                dsOut.DrawImage(table);
                            }
                        }
                    }
                }

                // 在纯 GPU 上叠加矢量标注（矩形 / 椭圆 / 文字及编辑态外描边 / 箭头与线段）
                if (hasVisibleAnnotations)
                {
                    using (var dsVec = scratchBgra.CreateDrawingSession())
                    {
                        dsVec.Clear(Colors.Transparent);
                        dsVec.Transform = Matrix3x2.Identity;
                        VectorAnnotationRenderer.DrawAnnotations(dsVec, annotations, editingTextId);
                    }

                    using (var table = new TableTransferEffect
                    {
                        Source = scratchBgra,
                        RedTable = penLut,
                        GreenTable = penLut,
                        BlueTable = penLut,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    })
                    using (var dsOut = curRt.CreateDrawingSession())
                    {
                        dsOut.DrawImage(table);
                    }
                }

                return curRt;
            }
            catch
            {
                if (disposeIntermediatesOnFailure)
                {
                    curRt?.Dispose();
                    curRt = null;
                }
                throw;
            }
        }

        /// <summary>
        /// 清理 SwapChain 与复用滤光掩膜（如卸载页面时）
        /// </summary>
        public void DetachPanel(CanvasSwapChainPanel panel)
        {
            if (panel != null)
            {
                panel.SwapChain = null;
            }
            _swapChain?.Dispose();
            _swapChain = null;
            DisposeDryCacheTargets();
            _liveMaskRt?.Dispose();
            _liveMaskRt = null;
            _liveMaskW = 0;
            _liveMaskH = 0;
            _liveOverlayMode = LiveInkOverlayMode.None;
            _currentPixelWidth = 0;
            _currentPixelHeight = 0;
        }

        /// <summary>
        /// 核心 3×3 色彩管理渲染管线：同时用于 SwapChain 在线渲染与 RenderTarget 离线定量测试
        /// </summary>
        public static void RenderToSession(
            CanvasDrawingSession ds,
            CanvasBitmap workingBitmap,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            DirectXPixelFormat targetFormat,
            Rect destRect,
            bool drawCheckerboard = false,
            CanvasBitmap liveHighlighterMaskBgra = null,
            CanvasBitmap liveSourceOverInkBgra = null,
            float liveSourceOverWhiteGain = 1.0f)
        {
            if (ds == null || workingBitmap == null) return;
            colorInfo ??= new ImageColorInfo();
            display ??= DisplayColorState.CreateSimulatedSdr();

            bool isFp16Target = targetFormat == DirectXPixelFormat.R16G16B16A16Float;

            if (drawCheckerboard)
            {
                DrawCheckerboard(ds, destRect, display, isFp16Target);
            }

            var disposables = new List<IDisposable>();
            try
            {
                ICanvasImage current = workingBitmap;

                // 纯 GPU 实时荧光笔滤光合成（在 ToneMap/色彩管理之前完成，完整保留 HDR > 1.0 高光）
                if (liveHighlighterMaskBgra != null)
                {
                    ICanvasImage maskSource = liveHighlighterMaskBgra;
                    float bmpW = (float)workingBitmap.SizeInPixels.Width;
                    float bmpH = (float)workingBitmap.SizeInPixels.Height;
                    float maskW = (float)liveHighlighterMaskBgra.SizeInPixels.Width;
                    float maskH = (float)liveHighlighterMaskBgra.SizeInPixels.Height;

                    if (Math.Abs(bmpW - maskW) > 0.5f || Math.Abs(bmpH - maskH) > 0.5f)
                    {
                        var scaledMask = new ScaleEffect
                        {
                            Source = maskSource,
                            Scale = new Vector2(bmpW / maskW, bmpH / maskH),
                            InterpolationMode = CanvasImageInterpolation.Linear
                        };
                        disposables.Add(scaledMask);
                        maskSource = scaledMask;
                    }

                    ICanvasImage linearMask = BuildLinearHighlighterFilterEffect(maskSource, disposables);

                    var mul = new ArithmeticCompositeEffect
                    {
                        Source1 = current,
                        Source2 = linearMask,
                        MultiplyAmount = 1.0f,
                        Source1Amount = 0.0f,
                        Source2Amount = 0.0f,
                        Offset = 0.0f,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(mul);
                    current = mul;
                }
                else if (liveSourceOverInkBgra != null)
                {
                    ICanvasImage inkMask = liveSourceOverInkBgra;
                    float bmpW = (float)workingBitmap.SizeInPixels.Width;
                    float bmpH = (float)workingBitmap.SizeInPixels.Height;
                    float maskW = (float)liveSourceOverInkBgra.SizeInPixels.Width;
                    float maskH = (float)liveSourceOverInkBgra.SizeInPixels.Height;

                    if (Math.Abs(bmpW - maskW) > 0.5f || Math.Abs(bmpH - maskH) > 0.5f)
                    {
                        var scaledMask = new ScaleEffect
                        {
                            Source = inkMask,
                            Scale = new Vector2(bmpW / maskW, bmpH / maskH),
                            InterpolationMode = CanvasImageInterpolation.Linear
                        };
                        disposables.Add(scaledMask);
                        inkMask = scaledMask;
                    }

                    float[] penLut = Math.Abs(liveSourceOverWhiteGain - 1.0f) < 1e-4f
                        ? SrgbToLinearLut
                        : BuildSrgbToLinearLut(liveSourceOverWhiteGain);

                    // TableTransferEffect 原生接收并输出 Premultiplied Alpha，直接映射 sRGB -> Linear * gain
                    var linearInk = new TableTransferEffect
                    {
                        Source = inkMask,
                        RedTable = penLut,
                        GreenTable = penLut,
                        BlueTable = penLut,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    // AlphaMode = Straight 使矩阵直接作用于预乘通道，生成 (1 - a, 1 - a, 1 - a, 1 - a)
                    var invAlpha = new ColorMatrixEffect
                    {
                        Source = linearInk,
                        ColorMatrix = new Matrix5x4
                        {
                            M41 = -1.0f, M42 = -1.0f, M43 = -1.0f, M44 = -1.0f,
                            M51 = 1.0f, M52 = 1.0f, M53 = 1.0f, M54 = 1.0f
                        },
                        ClampOutput = false,
                        AlphaMode = CanvasAlphaMode.Straight,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var bgScaled = new ArithmeticCompositeEffect
                    {
                        Source1 = current,
                        Source2 = invAlpha,
                        MultiplyAmount = 1.0f,
                        Source1Amount = 0.0f,
                        Source2Amount = 0.0f,
                        Offset = 0.0f,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var composited = new ArithmeticCompositeEffect
                    {
                        Source1 = linearInk,
                        Source2 = bgScaled,
                        MultiplyAmount = 0.0f,
                        Source1Amount = 1.0f,
                        Source2Amount = 1.0f,
                        Offset = 0.0f,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(linearInk);
                    disposables.Add(invAlpha);
                    disposables.Add(bgScaled);
                    disposables.Add(composited);
                    current = composited;
                }

                var lumRef = colorInfo.LuminanceReference;
                float sdrWhite = display.SdrWhiteLevelInNits > 0 ? display.SdrWhiteLevelInNits : 80.0f;
                float maxLum = display.MaxLuminanceInNits > 0 ? display.MaxLuminanceInNits : 80.0f;

                if (display.ColorKind == AdvancedColorKind.HighDynamicRange && isFp16Target)
                {
                    if (lumRef == LuminanceReference.SdrRelative)
                    {
                        current = ApplyWhiteLevelScale(current, 80.0f, sdrWhite, disposables);
                    }
                    else if (lumRef == LuminanceReference.HdrRelative)
                    {
                        current = ApplyWhiteLevelScale(current, 80.0f, sdrWhite, disposables);
                        float effectiveMaxNits = Math.Max(1.0f, colorInfo.EstimatedMaxHeadroom) * sdrWhite;
                        if (effectiveMaxNits > maxLum * 1.01f && maxLum >= 80.0f)
                        {
                            current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Hdr, effectiveMaxNits, maxLum, disposables);
                        }
                    }
                    else // HdrAbsolute80Nits
                    {
                        if (colorInfo.EstimatedMaxLuminanceNits > maxLum * 1.01f && maxLum >= 80.0f)
                        {
                            current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Hdr, colorInfo.EstimatedMaxLuminanceNits, maxLum, disposables);
                        }
                    }
                }
                else if (display.ColorKind == AdvancedColorKind.WideColorGamut && isFp16Target)
                {
                    if (lumRef == LuminanceReference.HdrAbsolute80Nits)
                    {
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, Math.Max(80.0f, colorInfo.EstimatedMaxLuminanceNits), 80.0f, disposables);
                    }
                    else if (lumRef == LuminanceReference.HdrRelative)
                    {
                        float inputMax = Math.Max(80.0f, colorInfo.EstimatedMaxHeadroom * 80.0f);
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, inputMax, 80.0f, disposables);
                    }
                }
                else
                {
                    if (lumRef == LuminanceReference.HdrAbsolute80Nits)
                    {
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, Math.Max(80.0f, colorInfo.EstimatedMaxLuminanceNits), 80.0f, disposables);
                    }
                    else if (lumRef == LuminanceReference.HdrRelative)
                    {
                        float inputMax = Math.Max(80.0f, colorInfo.EstimatedMaxHeadroom * 80.0f);
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, inputMax, 80.0f, disposables);
                    }

                    if (!isFp16Target)
                    {
                        var cm = new ColorManagementEffect
                        {
                            Source = current,
                            SourceColorProfile = new ColorManagementProfile(CanvasColorSpace.ScRgb),
                            OutputColorProfile = new ColorManagementProfile(CanvasColorSpace.Srgb),
                            AlphaMode = CanvasAlphaMode.Premultiplied,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float,
                            Quality = ColorManagementEffectQuality.Normal
                        };
                        disposables.Add(cm.SourceColorProfile);
                        disposables.Add(cm.OutputColorProfile);
                        disposables.Add(cm);
                        current = cm;
                    }
                }

                var srcRect = new Rect(0, 0, workingBitmap.Size.Width, workingBitmap.Size.Height);
                var interp = (Math.Abs(destRect.Width - srcRect.Width) < 0.5 && Math.Abs(destRect.Height - srcRect.Height) < 0.5)
                    ? CanvasImageInterpolation.NearestNeighbor
                    : CanvasImageInterpolation.Linear;

                ds.DrawImage(current, destRect, srcRect, 1.0f, interp);
            }
            finally
            {
                for (int i = disposables.Count - 1; i >= 0; i--)
                {
                    disposables[i].Dispose();
                }
            }
        }

        /// <summary>
        /// 将透明底预乘纯色荧光笔掩膜 (sa * H_srgb, sa) 转换为物理精确的线性滤光图 M = 1 - sa + sa * H_lin（Alpha = 1）。
        /// TableTransferEffect 原生按 Premultiplied Alpha 执行内部反预乘/再预乘；
        /// 后续 ColorMatrixEffect 设 AlphaMode = Straight 以直接对预乘输入做矩阵变换。
        /// </summary>
        private static ICanvasImage BuildLinearHighlighterFilterEffect(ICanvasImage premulBgraMask, List<IDisposable> disposables)
        {
            var table = new TableTransferEffect
            {
                Source = premulBgraMask,
                RedTable = SrgbToLinearLut,
                GreenTable = SrgbToLinearLut,
                BlueTable = SrgbToLinearLut,
                ClampOutput = false,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            // 线性滤光变换: outRGB = srcRGB - srcA + 1, outA = 1
            var toFilter = new ColorMatrixEffect
            {
                Source = table,
                ColorMatrix = new Matrix5x4
                {
                    M11 = 1.0f,
                    M22 = 1.0f,
                    M33 = 1.0f,
                    M41 = -1.0f, M42 = -1.0f, M43 = -1.0f,
                    M44 = 0.0f,
                    M51 = 1.0f, M52 = 1.0f, M53 = 1.0f, M54 = 1.0f
                },
                ClampOutput = false,
                AlphaMode = CanvasAlphaMode.Straight,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            disposables.Add(table);
            disposables.Add(toFilter);
            return toFilter;
        }

        private static ICanvasImage ApplyWhiteLevelScale(
            ICanvasImage source,
            float inputWhiteNits,
            float outputWhiteNits,
            List<IDisposable> disposables)
        {
            if (Math.Abs(outputWhiteNits - inputWhiteNits) < 0.5f)
                return source;

            float gain = outputWhiteNits / inputWhiteNits;
            var cm = new ColorMatrixEffect
            {
                Source = source,
                ColorMatrix = new Matrix5x4
                {
                    M11 = gain,
                    M22 = gain,
                    M33 = gain,
                    M44 = 1.0f
                },
                ClampOutput = false,
                AlphaMode = CanvasAlphaMode.Premultiplied,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            disposables.Add(cm);
            return cm;
        }

        private static ICanvasImage ApplyHdrToneMap(
            ICanvasImage source,
            HdrToneMapEffectDisplayMode mode,
            float inputMaxNits,
            float outputMaxNits,
            List<IDisposable> disposables)
        {
            if (HdrToneMapEffect.IsSupported)
            {
                var tm = new HdrToneMapEffect
                {
                    Source = source,
                    DisplayMode = mode,
                    InputMaxLuminance = Math.Max(80.0f, inputMaxNits),
                    OutputMaxLuminance = Math.Max(80.0f, outputMaxNits),
                    BufferPrecision = CanvasBufferPrecision.Precision16Float
                };
                disposables.Add(tm);
                return tm;
            }

            float gain = Math.Min(1.0f, outputMaxNits / Math.Max(80.0f, inputMaxNits));
            var cm = new ColorMatrixEffect
            {
                Source = source,
                ColorMatrix = new Matrix5x4
                {
                    M11 = gain,
                    M22 = gain,
                    M33 = gain,
                    M44 = 1.0f
                },
                ClampOutput = mode == HdrToneMapEffectDisplayMode.Sdr,
                AlphaMode = CanvasAlphaMode.Premultiplied,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            disposables.Add(cm);
            return cm;
        }

        private static void DrawCheckerboard(CanvasDrawingSession ds, Rect rect, DisplayColorState display, bool isFp16)
        {
            const float tile = 16.0f;
            var light = Color.FromArgb(255, 224, 224, 224);
            var dark = Color.FromArgb(255, 192, 192, 192);

            ds.FillRectangle(rect, light);
            int cols = (int)Math.Ceiling(rect.Width / tile);
            int rows = (int)Math.Ceiling(rect.Height / tile);
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if ((r + c) % 2 == 1)
                    {
                        double x = rect.X + c * tile;
                        double y = rect.Y + r * tile;
                        double w = Math.Min(tile, rect.Right - x);
                        double h = Math.Min(tile, rect.Bottom - y);
                        ds.FillRectangle((float)x, (float)y, (float)w, (float)h, dark);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DisposeDryCacheTargets();
            _liveMaskRt?.Dispose();
            _liveMaskRt = null;
            _swapChain?.Dispose();
            _swapChain = null;
        }
    }
}

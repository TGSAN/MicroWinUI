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

        // 纯 GPU 实时荧光笔白底 sRGB 滤光图（复用，仅在尺寸变更时重建）
        private CanvasRenderTarget _liveMaskRt;
        private int _liveMaskW;
        private int _liveMaskH;
        private bool _hasLiveHighlighterMask;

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

            _hasLiveHighlighterMask = true;
        }

        /// <summary>
        /// 清除实时荧光笔叠加滤光掩膜
        /// </summary>
        public void ClearLiveHighlighterMask()
        {
            _hasLiveHighlighterMask = false;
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
                    liveHighlighterMaskBgra: _hasLiveHighlighterMask ? _liveMaskRt : null);
            }

            if (syncVBlank)
                _swapChain.Present();
            else
                _swapChain.Present(0);
        }

        /// <summary>
        /// 纯 GPU 干墨水合成（零 CPU 像素回读/上传）。
        /// 同时精确支持普通笔迹（Source-Over + SDR 白点增益）与荧光笔（线性 Multiply，保留 HDR > 1.0 亮度）。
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
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (baseBitmap == null) throw new ArgumentNullException(nameof(baseBitmap));

            int width = (int)baseBitmap.SizeInPixels.Width;
            int height = (int)baseBitmap.SizeInPixels.Height;

            var curRt = new CanvasRenderTarget(
                device, width, height, 96.0f,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);

            using (var ds = curRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                ds.DrawImage(baseBitmap);
            }

            if (strokes == null || strokes.Count == 0)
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

            CanvasRenderTarget scratchBgra = new CanvasRenderTarget(
                device, width, height, 96.0f,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
            CanvasRenderTarget pingPongRt = null;

            try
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

                        using (var unpremul = new UnPremultiplyEffect { Source = scratchBgra })
                        using (var table = new TableTransferEffect
                        {
                            Source = unpremul,
                            RedTable = penLut,
                            GreenTable = penLut,
                            BlueTable = penLut,
                            ClampOutput = false,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        })
                        using (var premul = new PremultiplyEffect { Source = table })
                        using (var dsOut = curRt.CreateDrawingSession())
                        {
                            dsOut.DrawImage(premul);
                        }
                    }
                }

                return curRt;
            }
            catch
            {
                curRt.Dispose();
                throw;
            }
            finally
            {
                scratchBgra.Dispose();
                pingPongRt?.Dispose();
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
            _liveMaskRt?.Dispose();
            _liveMaskRt = null;
            _liveMaskW = 0;
            _liveMaskH = 0;
            _hasLiveHighlighterMask = false;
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
            CanvasBitmap liveHighlighterMaskBgra = null)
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
        /// 抗锯齿边缘与 CPU 32-bit 浮点 Multiply 完全一致。
        /// </summary>
        private static ICanvasImage BuildLinearHighlighterFilterEffect(ICanvasImage premulBgraMask, List<IDisposable> disposables)
        {
            var unpremul = new UnPremultiplyEffect { Source = premulBgraMask };
            var table = new TableTransferEffect
            {
                Source = unpremul,
                RedTable = SrgbToLinearLut,
                GreenTable = SrgbToLinearLut,
                BlueTable = SrgbToLinearLut,
                ClampOutput = false,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            var premul = new PremultiplyEffect { Source = table };
            // 线性滤光变换: outRGB = srcRGB - srcA + 1, outA = 1
            var toFilter = new ColorMatrixEffect
            {
                Source = premul,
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
                AlphaMode = CanvasAlphaMode.Premultiplied,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            disposables.Add(unpremul);
            disposables.Add(table);
            disposables.Add(premul);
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
            _liveMaskRt?.Dispose();
            _liveMaskRt = null;
            _swapChain?.Dispose();
            _swapChain = null;
        }
    }
}

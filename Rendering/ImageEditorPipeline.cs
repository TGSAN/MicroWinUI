using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 图像无损浮点编辑管线：精确像素裁切与线性光空间 Ink 笔迹合成
    /// </summary>
    public static class ImageEditorPipeline
    {
        /// <summary>
        /// 对工作空间 32-bit 浮点像素执行精确无损裁切，同步重建 GPU 纹理与亮度元数据
        /// </summary>
        public static void Crop(LoadedImageDocument doc, Rect pixelRect, CanvasDevice device)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            int srcW = doc.PixelWidth;
            int srcH = doc.PixelHeight;
            int x = Math.Max(0, Math.Min(srcW - 1, (int)Math.Round(pixelRect.X)));
            int y = Math.Max(0, Math.Min(srcH - 1, (int)Math.Round(pixelRect.Y)));
            int w = Math.Max(1, Math.Min(srcW - x, (int)Math.Round(pixelRect.Width)));
            int h = Math.Max(1, Math.Min(srcH - y, (int)Math.Round(pixelRect.Height)));

            float[] src = doc.WorkingLinearRgba;
            float[] dst = new float[w * h * 4];
            int rowFloats = w * 4;

            for (int row = 0; row < h; row++)
            {
                int srcOff = ((y + row) * srcW + x) * 4;
                int dstOff = row * rowFloats;
                Buffer.BlockCopy(src, srcOff * sizeof(float), dst, dstOff * sizeof(float), rowFloats * sizeof(float));
            }

            if (doc.OriginalSdrBaseLinearRgba != null && doc.OriginalSdrBaseLinearRgba.Length == srcW * srcH * 4)
            {
                float[] sdrSrc = doc.OriginalSdrBaseLinearRgba;
                float[] sdrDst = new float[w * h * 4];
                for (int row = 0; row < h; row++)
                {
                    int srcOff = ((y + row) * srcW + x) * 4;
                    int dstOff = row * rowFloats;
                    Buffer.BlockCopy(sdrSrc, srcOff * sizeof(float), sdrDst, dstOff * sizeof(float), rowFloats * sizeof(float));
                }
                doc.UpdateWorkingPixels(dst, w, h, device);
                doc.SetOriginalSdrBase(sdrDst);
            }
            else
            {
                doc.UpdateWorkingPixels(dst, w, h, device);
                doc.SetOriginalSdrBase(null);
            }
        }

        private const int SdrLutSize = 4096;
        private static readonly float[] LinearToSrgbLut = BuildLinearToSrgbLut();
        private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();

        private static float[] BuildLinearToSrgbLut()
        {
            float[] lut = new float[SdrLutSize];
            double invMax = 1.0 / (SdrLutSize - 1);
            for (int i = 0; i < SdrLutSize; i++)
            {
                lut[i] = (float)ColorMath.LinearToSrgb(i * invMax);
            }
            return lut;
        }

        private static float[] BuildSrgbToLinearLut()
        {
            float[] lut = new float[SdrLutSize];
            double invMax = 1.0 / (SdrLutSize - 1);
            for (int i = 0; i < SdrLutSize; i++)
            {
                lut[i] = (float)ColorMath.SrgbToLinear(i * invMax);
            }
            return lut;
        }

        private static double SampleLut(float[] lut, double value01)
        {
            if (value01 <= 0.0) return lut[0];
            if (value01 >= 1.0) return lut[SdrLutSize - 1];
            double fIdx = value01 * (SdrLutSize - 1);
            int idx = (int)fIdx;
            double frac = fIdx - idx;
            return lut[idx] + (lut[idx + 1] - lut[idx]) * frac;
        }

        /// <summary>
        /// 检测线性光 RGBA 缓冲中是否包含超过 SDR 白点上限的真实 HDR 高光内容（忽略全透明像素）。
        /// </summary>
        public static bool ContainsHdrContent(
            float[] linearStraightRgba,
            LuminanceReference lumRef,
            float sdrReferenceWhiteNits = 203.0f,
            float toleranceRatio = 0.015f)
        {
            if (linearStraightRgba == null || linearStraightRgba.Length < 4 || lumRef == LuminanceReference.SdrRelative)
                return false;

            float sdrLimit;
            if (lumRef == LuminanceReference.HdrAbsolute80Nits)
            {
                float safeWhite = sdrReferenceWhiteNits > 10.0f
                    ? sdrReferenceWhiteNits
                    : (float)ColorMath.ScRgbWhiteNits;
                sdrLimit = safeWhite / (float)ColorMath.ScRgbWhiteNits;
            }
            else
            {
                sdrLimit = 1.0f;
            }

            float threshold = sdrLimit * (1.0f + Math.Max(0.0f, toleranceRatio));
            int len = linearStraightRgba.Length;
            for (int i = 0; i + 3 < len; i += 4)
            {
                float a = linearStraightRgba[i + 3];
                if (a <= 1e-4f || float.IsNaN(a))
                    continue;

                float r = linearStraightRgba[i];
                float g = linearStraightRgba[i + 1];
                float b = linearStraightRgba[i + 2];
                if ((!float.IsNaN(r) && !float.IsInfinity(r) && r > threshold) ||
                    (!float.IsNaN(g) && !float.IsInfinity(g) && g > threshold) ||
                    (!float.IsNaN(b) && !float.IsInfinity(b) && b > threshold))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 将已判定为无 HDR 高光的绝对亮度像素缓冲（1.0 = 80 nits）原地归一化至标准 SDR [0, 1]（保留 Alpha）。
        /// </summary>
        public static void NormalizeAbsoluteSdrPixelsInPlace(float[] linearStraightRgba, float sdrReferenceWhiteNits)
        {
            if (linearStraightRgba == null || linearStraightRgba.Length < 4)
                return;

            float safeWhite = sdrReferenceWhiteNits > 10.0f
                ? sdrReferenceWhiteNits
                : (float)ColorMath.ScRgbWhiteNits;
            float invScale = (float)(ColorMath.ScRgbWhiteNits / safeWhite);
            int pixelCount = linearStraightRgba.Length / 4;

            void NormalizeRange(int startPixel, int endPixel)
            {
                for (int p = startPixel; p < endPixel; p++)
                {
                    int i = p * 4;
                    linearStraightRgba[i] = ColorMath.Clamp01(linearStraightRgba[i] * invScale);
                    linearStraightRgba[i + 1] = ColorMath.Clamp01(linearStraightRgba[i + 1] * invScale);
                    linearStraightRgba[i + 2] = ColorMath.Clamp01(linearStraightRgba[i + 2] * invScale);
                }
            }

            if (pixelCount >= 65536)
            {
                const int chunk = 16384;
                int numChunks = (pixelCount + chunk - 1) / chunk;
                Parallel.For(0, numChunks, c =>
                {
                    int s = c * chunk;
                    int e = Math.Min(pixelCount, s + chunk);
                    NormalizeRange(s, e);
                });
            }
            else
            {
                NormalizeRange(0, pixelCount);
            }
        }

        /// <summary>
        /// 解析当前 SDR 层重算所使用的参考白点（nits）。
        /// SystemSdrWhite 模式优先跟随当前 HDR 显示器系统 SDR 内容亮度，非 HDR 或无效值回退 203 nits。
        /// </summary>
        public static float ResolveSdrReferenceWhiteNits(UltraHdrSdrLayerSettings settings, DisplayColorState displayState)
        {
            if ((settings?.ReferenceWhiteMode ?? SdrReferenceWhiteMode.SystemSdrWhite) == SdrReferenceWhiteMode.SystemSdrWhite &&
                displayState != null &&
                displayState.IsHdrDisplay &&
                displayState.SdrWhiteLevelInNits > 10.0f)
            {
                return displayState.SdrWhiteLevelInNits;
            }
            return (float)ColorMath.DefaultSdrReferenceWhiteNits;
        }

        /// <summary>
        /// 根据文档与 UltraHdrSdrLayerSettings 生成独立 SDR Base 层（BT.709 线性光，Straight Alpha，范围 [0..1]）。
        /// 不会修改 doc.WorkingLinearRgba（HDR 层）。
        /// </summary>
        public static float[] BuildUltraHdrSdrBaseLinearRgba(
            LoadedImageDocument doc,
            UltraHdrSdrLayerSettings settings,
            DisplayColorState displayState = null)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            settings ??= new UltraHdrSdrLayerSettings();

            int width = doc.PixelWidth;
            int height = doc.PixelHeight;
            int pixelCount = width * height;
            float[] dst = new float[pixelCount * 4];

            bool useOriginal = settings.UseOriginalSdrBase &&
                               doc.OriginalSdrBaseLinearRgba != null &&
                               doc.OriginalSdrBaseLinearRgba.Length == dst.Length;

            bool hasExposure = Math.Abs(settings.ExposureEv) >= 1e-4f;
            bool hasContrast = Math.Abs(settings.Contrast - 1.0f) >= 1e-4f;
            bool hasSaturation = Math.Abs(settings.Saturation - 1.0f) >= 1e-4f;

            if (useOriginal)
            {
                Buffer.BlockCopy(doc.OriginalSdrBaseLinearRgba, 0, dst, 0, dst.Length * sizeof(float));
                if (!hasExposure && !hasContrast && !hasSaturation)
                    return dst;
            }

            double refWhiteNits = ResolveSdrReferenceWhiteNits(settings, displayState);
            double toRelative = doc.ColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits
                ? ColorMath.ScRgbWhiteNits / refWhiteNits
                : 1.0;
            bool preserveSdr = settings.PreserveSdrUnchanged || settings.HighlightRollOffKnee >= 0.999f;
            double knee = settings.HighlightRollOffKnee;
            float[] src = doc.WorkingLinearRgba;
            double expGain = hasExposure ? Math.Pow(2.0, settings.ExposureEv) : 1.0;
            double contrast = settings.Contrast;
            double sat = settings.Saturation;

            void ProcessRow(int row)
            {
                int rowStart = row * width * 4;
                int rowEnd = rowStart + width * 4;
                for (int i = rowStart; i < rowEnd; i += 4)
                {
                    double r, g, b;
                    if (useOriginal)
                    {
                        r = dst[i];
                        g = dst[i + 1];
                        b = dst[i + 2];
                    }
                    else if (preserveSdr)
                    {
                        // 保护 SDR 区间 [0, 1] 1:1 恒等不变（类似 macOS 截图，超出 1.0 直接硬截切，纯白保持 255）
                        r = ColorMath.Clamp01(src[i] * toRelative);
                        g = ColorMath.Clamp01(src[i + 1] * toRelative);
                        b = ColorMath.Clamp01(src[i + 2] * toRelative);
                        dst[i + 3] = ColorMath.Clamp01(src[i + 3]);
                    }
                    else
                    {
                        double r0 = Math.Max(0.0, src[i] * toRelative);
                        double g0 = Math.Max(0.0, src[i + 1] * toRelative);
                        double b0 = Math.Max(0.0, src[i + 2] * toRelative);
                        ColorMath.ToneMapHighlightRollOff(r0, g0, b0, knee, out r, out g, out b);
                        dst[i + 3] = ColorMath.Clamp01(src[i + 3]);
                    }

                    if (hasExposure || hasContrast || hasSaturation)
                    {
                        r = Math.Max(0.0, r * expGain);
                        g = Math.Max(0.0, g * expGain);
                        b = Math.Max(0.0, b * expGain);

                        if (hasContrast)
                        {
                            double sr = SampleLut(LinearToSrgbLut, Math.Min(1.0, r));
                            double sg = SampleLut(LinearToSrgbLut, Math.Min(1.0, g));
                            double sb = SampleLut(LinearToSrgbLut, Math.Min(1.0, b));
                            sr = ColorMath.Clamp01((sr - 0.5) * contrast + 0.5);
                            sg = ColorMath.Clamp01((sg - 0.5) * contrast + 0.5);
                            sb = ColorMath.Clamp01((sb - 0.5) * contrast + 0.5);
                            r = SampleLut(SrgbToLinearLut, sr);
                            g = SampleLut(SrgbToLinearLut, sg);
                            b = SampleLut(SrgbToLinearLut, sb);
                        }

                        if (hasSaturation)
                        {
                            double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                            r = Math.Max(0.0, lum + (r - lum) * sat);
                            g = Math.Max(0.0, lum + (g - lum) * sat);
                            b = Math.Max(0.0, lum + (b - lum) * sat);
                        }

                        if (r > 1.0 || g > 1.0 || b > 1.0)
                        {
                            ColorMath.ToneMapHighlightRollOff(r, g, b, 0.90, out r, out g, out b);
                        }
                    }

                    dst[i] = (float)ColorMath.Clamp01(r);
                    dst[i + 1] = (float)ColorMath.Clamp01(g);
                    dst[i + 2] = (float)ColorMath.Clamp01(b);
                }
            }

            if (pixelCount >= 65536)
            {
                Parallel.For(0, height, ProcessRow);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    ProcessRow(row);
                }
            }

            return dst;
        }

        /// <summary>
        /// 构建 Ultra HDR 最终 SDR 层（先调节 SDR 底图，再以严格 SDR 原色 inkWhiteGain = 1.0f 叠加 Ink 笔迹、荧光笔与矢量标注，
        /// 完全不经过 ToneMap 压暗发灰！）。
        /// </summary>
        public static float[] CompositeUltraHdrSdrLayerRgba(
            LoadedImageDocument doc,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            CanvasDevice device)
        {
            return CompositeUltraHdrSdrLayerRgba(doc, strokes, inkCanvasWidth, inkCanvasHeight, device, null);
        }

        public static float[] CompositeUltraHdrSdrLayerRgba(
            LoadedImageDocument doc,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            CanvasDevice device,
            IReadOnlyList<VectorAnnotation> annotations,
            DisplayColorState displayState = null,
            IReadOnlyList<long> strokeZOrders = null)
        {
            float[] sdrBase = BuildUltraHdrSdrBaseLinearRgba(doc, doc.SdrLayerSettings, displayState);
            return CompositeInkOnBaseLinearRgba(
                sdrBase,
                doc.PixelWidth,
                doc.PixelHeight,
                strokes,
                inkCanvasWidth,
                inkCanvasHeight,
                inkWhiteGain: 1.0f,
                device,
                annotations,
                strokeZOrders);
        }

        /// <summary>
        /// 将 InkStroke 列表与矢量标注按绘制顺序精确合成到工作空间 32-bit 浮点线性光 RGBA（Straight Alpha）。
        /// 同时正确支持普通笔迹（Source-Over）、荧光笔（DrawAsHighlighter = true，线性 Multiply，不消失且保留 HDR 亮度）与矢量标注。
        /// 若无笔迹与标注则直接返回原图克隆，确保零修改 100% 精准保真。
        /// </summary>
        public static float[] CompositeInkToLinearRgba(
            LoadedImageDocument doc,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            DisplayColorState displayState,
            CanvasDevice device)
        {
            return CompositeInkToLinearRgba(doc, strokes, inkCanvasWidth, inkCanvasHeight, displayState, device, null);
        }

        public static float[] CompositeInkToLinearRgba(
            LoadedImageDocument doc,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            DisplayColorState displayState,
            CanvasDevice device,
            IReadOnlyList<VectorAnnotation> annotations,
            IReadOnlyList<long> strokeZOrders = null)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            displayState ??= DisplayColorState.CreateSimulatedSdr();
            float gain = ComputeInkWhiteGain(doc.ColorInfo, displayState);

            return CompositeInkOnBaseLinearRgba(
                doc.WorkingLinearRgba,
                doc.PixelWidth,
                doc.PixelHeight,
                strokes,
                inkCanvasWidth,
                inkCanvasHeight,
                gain,
                device,
                annotations,
                strokeZOrders);
        }

        /// <summary>
        /// 将 InkStroke 列表与矢量标注按绘制顺序精确合成到任意 32-bit 浮点线性光 RGBA 底图（不修改原数组）。
        /// </summary>
        public static float[] CompositeInkOnBaseLinearRgba(
            float[] baseLinearStraightRgba,
            int width,
            int height,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            CanvasDevice device)
        {
            return CompositeInkOnBaseLinearRgba(
                baseLinearStraightRgba,
                width,
                height,
                strokes,
                inkCanvasWidth,
                inkCanvasHeight,
                inkWhiteGain,
                device,
                null);
        }

        public static float[] CompositeInkOnBaseLinearRgba(
            float[] baseLinearStraightRgba,
            int width,
            int height,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            CanvasDevice device,
            IReadOnlyList<VectorAnnotation> annotations,
            IReadOnlyList<long> strokeZOrders = null)
        {
            if (baseLinearStraightRgba == null) throw new ArgumentNullException(nameof(baseLinearStraightRgba));

            float[] result = new float[baseLinearStraightRgba.Length];
            Buffer.BlockCopy(baseLinearStraightRgba, 0, result, 0, baseLinearStraightRgba.Length * sizeof(float));

            var batches = LayerOrderHelper.BuildBatches(strokes, strokeZOrders, annotations);
            if (batches.Count == 0)
                return result;

            int pixelCount = width * height;
            float gain = inkWhiteGain;

            Matrix3x2 transform = Matrix3x2.Identity;
            if (inkCanvasWidth > 0 && inkCanvasHeight > 0)
            {
                float scaleX = (float)(width / inkCanvasWidth);
                float scaleY = (float)(height / inkCanvasHeight);
                if (!float.IsNaN(scaleX) && !float.IsNaN(scaleY) &&
                    !float.IsInfinity(scaleX) && !float.IsInfinity(scaleY))
                {
                    transform = Matrix3x2.CreateScale(scaleX, scaleY);
                }
            }

            using (var inkRt = new CanvasRenderTarget(
                device,
                width,
                height,
                96.0f,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                CanvasAlphaMode.Premultiplied))
            {
                var hlClones = new List<InkStroke>();

                for (int b = 0; b < batches.Count; b++)
                {
                    var batch = batches[b];
                    if (batch.Kind == CompositeBatchKind.HighlighterStrokes)
                    {
                        hlClones.Clear();
                        for (int i = 0; i < batch.Strokes.Count; i++)
                        {
                            var clone = batch.Strokes[i].Clone();
                            var attr = clone.DrawingAttributes;
                            attr.DrawAsHighlighter = false;
                            // 荧光笔在透明离屏层中改为不透明纯色绘制（避免 Direct2D Multiply × 透明背景归零消失）
                            attr.Color = Color.FromArgb(255, attr.Color.R, attr.Color.G, attr.Color.B);
                            clone.DrawingAttributes = attr;
                            hlClones.Add(clone);
                        }

                        using (var ds = inkRt.CreateDrawingSession())
                        {
                            ds.Clear(Colors.Transparent);
                            ds.Transform = transform;
                            ds.DrawInk(hlClones);
                        }

                        byte[] hlBgra = inkRt.GetPixelBytes();
                        CompositeHighlighterOverlayOnLinearRgba(result, hlBgra, pixelCount, gain);
                    }
                    else if (batch.Kind == CompositeBatchKind.NormalStrokes)
                    {
                        using (var ds = inkRt.CreateDrawingSession())
                        {
                            ds.Clear(Colors.Transparent);
                            ds.Transform = transform;
                            ds.DrawInk(batch.Strokes);
                        }

                        byte[] inkBgra = inkRt.GetPixelBytes();
                        CompositeBgra8OverlayOnLinearRgba(result, inkBgra, pixelCount, gain);
                    }
                    else
                    {
                        // 合成矢量标注（坐标已为图像像素坐标系，Transform = Identity）
                        using (var ds = inkRt.CreateDrawingSession())
                        {
                            ds.Clear(Colors.Transparent);
                            ds.Transform = Matrix3x2.Identity;
                            VectorAnnotationRenderer.DrawAnnotations(ds, batch.Annotations);
                        }

                        byte[] vecBgra = inkRt.GetPixelBytes();
                        CompositeBgra8OverlayOnLinearRgba(result, vecBgra, pixelCount, gain);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// 仅在指定脏矩形区域内将单条荧光笔以物理线性 Multiply 合成到基准底图子区域上。
        /// 用于荧光笔拖拽过程中（松开前）的实时透明 HDR/SDR 预览，数学与全图保存路径 100% 一致。
        /// </summary>
        public static float[] CompositeHighlighterStrokeRegion(
            float[] baseLinearStraightRgba,
            int imageWidth,
            int imageHeight,
            InkStroke highlighterStroke,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            int dirtyLeft,
            int dirtyTop,
            int dirtyWidth,
            int dirtyHeight,
            CanvasDevice device)
        {
            if (baseLinearStraightRgba == null) throw new ArgumentNullException(nameof(baseLinearStraightRgba));
            if (highlighterStroke == null) throw new ArgumentNullException(nameof(highlighterStroke));
            if (dirtyWidth <= 0 || dirtyHeight <= 0) return Array.Empty<float>();

            int rowFloats = dirtyWidth * 4;
            float[] subResult = new float[dirtyWidth * dirtyHeight * 4];
            for (int row = 0; row < dirtyHeight; row++)
            {
                int srcOff = ((dirtyTop + row) * imageWidth + dirtyLeft) * 4;
                int dstOff = row * rowFloats;
                Buffer.BlockCopy(baseLinearStraightRgba, srcOff * sizeof(float), subResult, dstOff * sizeof(float), rowFloats * sizeof(float));
            }

            float scaleX = 1.0f;
            float scaleY = 1.0f;
            if (inkCanvasWidth > 0 && inkCanvasHeight > 0)
            {
                float sx = (float)(imageWidth / inkCanvasWidth);
                float sy = (float)(imageHeight / inkCanvasHeight);
                if (!float.IsNaN(sx) && !float.IsNaN(sy) && !float.IsInfinity(sx) && !float.IsInfinity(sy))
                {
                    scaleX = sx;
                    scaleY = sy;
                }
            }

            var clone = highlighterStroke.Clone();
            var attr = clone.DrawingAttributes;
            attr.DrawAsHighlighter = false;
            attr.Color = Color.FromArgb(255, attr.Color.R, attr.Color.G, attr.Color.B);
            clone.DrawingAttributes = attr;

            using (var rt = new CanvasRenderTarget(
                device,
                dirtyWidth,
                dirtyHeight,
                96.0f,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    // 严格先按 UI->像素 缩放，再平移到脏矩形左上角
                    ds.Transform = Matrix3x2.CreateScale(scaleX, scaleY) * Matrix3x2.CreateTranslation(-dirtyLeft, -dirtyTop);
                    ds.DrawInk(new[] { clone });
                }

                byte[] hlBgra = rt.GetPixelBytes();
                CompositeHighlighterOverlayOnLinearRgba(subResult, hlBgra, dirtyWidth * dirtyHeight, inkWhiteGain);
            }

            return subResult;
        }

        /// <summary>
        /// 将离屏纯色荧光笔掩膜（BGRA8 Premultiplied，Alpha 为覆盖率）按物理线性 Multiply（正片叠底）
        /// 合成到 32-bit 浮点线性光 RGBA（Straight Alpha）上。
        /// 完整保留 HDR > 1.0 高光亮度，不截断、不过曝、透明底上也保持可见。
        /// </summary>
        public static void CompositeHighlighterOverlayOnLinearRgba(
            float[] dstLinearStraightRgba,
            byte[] overlayBgra8Premul,
            int pixelCount,
            float inkWhiteGain)
        {
            // 无量纲滤光系数查找表 [0, 1]（不乘 inkWhiteGain）
            float[] filterLut = new float[256];
            for (int i = 0; i < 256; i++)
            {
                filterLut[i] = (float)ColorMath.SrgbToLinear(i / 255.0);
            }

            for (int p = 0; p < pixelCount; p++)
            {
                int i = p * 4;
                byte aByte = overlayBgra8Premul[i + 3];
                if (aByte == 0) continue;

                float sa = aByte / 255.0f;
                int srByte, sgByte, sbByte;
                if (aByte == 255)
                {
                    sbByte = overlayBgra8Premul[i];
                    sgByte = overlayBgra8Premul[i + 1];
                    srByte = overlayBgra8Premul[i + 2];
                }
                else
                {
                    float invA = 255.0f / aByte;
                    sbByte = Math.Max(0, Math.Min(255, (int)Math.Round(overlayBgra8Premul[i] * invA)));
                    sgByte = Math.Max(0, Math.Min(255, (int)Math.Round(overlayBgra8Premul[i + 1] * invA)));
                    srByte = Math.Max(0, Math.Min(255, (int)Math.Round(overlayBgra8Premul[i + 2] * invA)));
                }

                float hr = filterLut[srByte];
                float hg = filterLut[sgByte];
                float hb = filterLut[sbByte];

                float da = dstLinearStraightRgba[i + 3];
                if (da >= 0.999f)
                {
                    // 不透明底图：线性滤光 C_out = C_d * ((1 - sa) + sa * h)
                    float invSa = 1.0f - sa;
                    dstLinearStraightRgba[i] = dstLinearStraightRgba[i] * (invSa + sa * hr);
                    dstLinearStraightRgba[i + 1] = dstLinearStraightRgba[i + 1] * (invSa + sa * hg);
                    dstLinearStraightRgba[i + 2] = dstLinearStraightRgba[i + 2] * (invSa + sa * hb);
                }
                else
                {
                    // W3C Porter-Duff Multiply（透明底上保留荧光笔自身颜色，避免归零消失）
                    float outA = sa + da * (1.0f - sa);
                    if (outA > 1e-6f)
                    {
                        float dr = dstLinearStraightRgba[i];
                        float dg = dstLinearStraightRgba[i + 1];
                        float db = dstLinearStraightRgba[i + 2];
                        float sOnly = sa * (1.0f - da) * inkWhiteGain;
                        float dOnly = da * (1.0f - sa);
                        float both = sa * da;
                        float invOutA = 1.0f / outA;

                        dstLinearStraightRgba[i] = (sOnly * hr + dOnly * dr + both * (dr * hr)) * invOutA;
                        dstLinearStraightRgba[i + 1] = (sOnly * hg + dOnly * dg + both * (dg * hg)) * invOutA;
                        dstLinearStraightRgba[i + 2] = (sOnly * hb + dOnly * db + both * (db * hb)) * invOutA;
                        dstLinearStraightRgba[i + 3] = outA;
                    }
                }
            }
        }

        /// <summary>
        /// 将预乘 BGRA8 sRGB 叠加层（如笔迹/标注）以精确 Porter-Duff Source-Over 合成到 32-bit 浮点线性光 RGBA（Straight Alpha）
        /// 同样可直接被自动化测试调用以验证无 UI 环境下的半透明抗锯齿与 HDR 白点增益数学！
        /// </summary>
        public static void CompositeBgra8OverlayOnLinearRgba(
            float[] dstLinearStraightRgba,
            byte[] overlayBgra8Premul,
            int pixelCount,
            float inkWhiteGain)
        {
            // 预计算 sRGB [0..255] -> 线性光 * inkWhiteGain 查找表
            float[] lut = new float[256];
            for (int i = 0; i < 256; i++)
            {
                lut[i] = (float)(ColorMath.SrgbToLinear(i / 255.0) * inkWhiteGain);
            }

            for (int p = 0; p < pixelCount; p++)
            {
                int i = p * 4;
                byte aByte = overlayBgra8Premul[i + 3];
                if (aByte == 0) continue;

                float sa = aByte / 255.0f;
                // 先反预乘恢复真实 sRGB 通道值，再进行精确 sRGB->Linear 转换（消除抗锯齿边缘非线性误差）
                int srByte, sgByte, sbByte;
                if (aByte == 255)
                {
                    sbByte = overlayBgra8Premul[i];
                    sgByte = overlayBgra8Premul[i + 1];
                    srByte = overlayBgra8Premul[i + 2];
                }
                else
                {
                    float invA = 255.0f / aByte;
                    sbByte = Math.Max(0, Math.Min(255, (int)Math.Round(overlayBgra8Premul[i] * invA)));
                    sgByte = Math.Max(0, Math.Min(255, (int)Math.Round(overlayBgra8Premul[i + 1] * invA)));
                    srByte = Math.Max(0, Math.Min(255, (int)Math.Round(overlayBgra8Premul[i + 2] * invA)));
                }

                float sr = lut[srByte];
                float sg = lut[sgByte];
                float sb = lut[sbByte];

                float da = dstLinearStraightRgba[i + 3];
                float outA = sa + da * (1.0f - sa);

                if (outA > 1e-6f)
                {
                    float dr = dstLinearStraightRgba[i];
                    float dg = dstLinearStraightRgba[i + 1];
                    float db = dstLinearStraightRgba[i + 2];

                    // Straight Alpha Source-Over: C_out = (C_s * a_s + C_d * a_d * (1 - a_s)) / a_out
                    float dWeight = da * (1.0f - sa);
                    float invOutA = 1.0f / outA;
                    dstLinearStraightRgba[i] = (sr * sa + dr * dWeight) * invOutA;
                    dstLinearStraightRgba[i + 1] = (sg * sa + dg * dWeight) * invOutA;
                    dstLinearStraightRgba[i + 2] = (sb * sa + db * dWeight) * invOutA;
                    dstLinearStraightRgba[i + 3] = outA;
                }
            }
        }

        /// <summary>
        /// 按目标图像亮度基准计算 sRGB 笔迹的白点增益
        /// </summary>
        public static float ComputeInkWhiteGain(ImageColorInfo colorInfo, DisplayColorState displayState)
        {
            if (colorInfo == null || colorInfo.LuminanceReference != LuminanceReference.HdrAbsolute80Nits)
                return 1.0f;

            float sdrWhiteNits = (displayState != null && displayState.IsHdrDisplay && displayState.SdrWhiteLevelInNits > 0)
                ? displayState.SdrWhiteLevelInNits
                : (float)ColorMath.DefaultSdrReferenceWhiteNits;

            return sdrWhiteNits / (float)ColorMath.ScRgbWhiteNits;
        }
    }
}

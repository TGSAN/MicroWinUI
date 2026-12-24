using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using MicroWinUI.Imaging;
using System;
using System.Numerics;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 取色器 15×9 放大镜真 HDR / WCG / SDR 自绘渲染器。
    /// 复用 Win2DImageRenderer.RenderToSession 色彩管理与 ToneMap 管线，
    /// 在 HDR 显示器上通过 FP16 SwapChainPanel 真实呈现 > 80 nits 的高光像素与广色域色彩。
    /// </summary>
    public sealed class ColorPickerMagnifierRenderer : IDisposable
    {
        public const int CellSize = 14;
        public const int GridLine = 1;
        public const int Step = CellSize + GridLine; // 15 DIP
        public const int CanvasWidth = ColorSampler.MagnifierCols * Step + GridLine;   // 226
        public const int CanvasHeight = ColorSampler.MagnifierRows * Step + GridLine;  // 136

        private readonly CanvasDevice _device;
        private CanvasBitmap _src15x9Bmp;
        private CanvasRenderTarget _managed15x9Rt;
        private CanvasSwapChain _swapChain;
        private DirectXPixelFormat _currentFormat;
        private bool _disposed;

        public CanvasDevice Device => _device;

        public ColorPickerMagnifierRenderer(CanvasDevice device = null)
        {
            _device = device ?? CanvasDevice.GetSharedDevice();
        }

        /// <summary>
        /// 为目标显示器选择放大镜 SwapChain 像素格式（HDR/WCG 使用 FP16，SDR 使用 BGRA8）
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

        private static ImageColorInfo ResolveEffectiveColorInfo(ImageColorInfo colorInfo, bool previewSdrLayer)
        {
            if (previewSdrLayer)
            {
                return new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };
            }
            return colorInfo ?? new ImageColorInfo();
        }

        /// <summary>
        /// 将已完成色彩管理/ToneMap 的 15×9 纹理按 1:1 正方形像素格绘制到输出会话，
        /// 保留 1 DIP 透明缝隙透出底层 #808080 灰色分隔线。
        /// </summary>
        public static void DrawManagedMagnifierCells(
            CanvasDrawingSession ds,
            CanvasBitmap managed15x9)
        {
            if (ds == null || managed15x9 == null) return;

            ds.Clear(Colors.Transparent);
            for (int row = 0; row < ColorSampler.MagnifierRows; row++)
            {
                for (int col = 0; col < ColorSampler.MagnifierCols; col++)
                {
                    var dest = new Rect(GridLine + col * Step, GridLine + row * Step, CellSize, CellSize);
                    var src = new Rect(col, row, 1, 1);
                    ds.DrawImage(managed15x9, dest, src, 1.0f, CanvasImageInterpolation.NearestNeighbor);
                }
            }
        }

        /// <summary>
        /// 离线渲染放大镜 226×136 输出（供 MicroWinUI.SelfTest 定量验证 HDR 高光与透明分隔线）。
        /// 返回的 CanvasRenderTarget 由调用方释放。
        /// </summary>
        public static CanvasRenderTarget RenderMagnifierOffline(
            CanvasDevice device,
            float[] workingLinear15x9,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            DirectXPixelFormat targetFormat,
            bool previewSdrLayer = false)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (workingLinear15x9 == null) throw new ArgumentNullException(nameof(workingLinear15x9));

            int cols = ColorSampler.MagnifierCols;
            int rows = ColorSampler.MagnifierRows;
            byte[] fp16Bytes = ColorMath.PackLinearStraightToFp16Premul(workingLinear15x9, cols, rows);
            var effectiveInfo = ResolveEffectiveColorInfo(colorInfo, previewSdrLayer);

            using (var srcBmp = CanvasBitmap.CreateFromBytes(
                device, fp16Bytes, cols, rows,
                DirectXPixelFormat.R16G16B16A16Float, 96.0f, CanvasAlphaMode.Premultiplied))
            using (var managedRt = new CanvasRenderTarget(
                device, cols, rows, 96.0f, targetFormat, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = managedRt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    Win2DImageRenderer.RenderToSession(
                        ds, srcBmp, effectiveInfo, display, targetFormat,
                        new Rect(0, 0, cols, rows), drawCheckerboard: false);
                }

                var outputRt = new CanvasRenderTarget(
                    device, CanvasWidth, CanvasHeight, 96.0f, targetFormat, CanvasAlphaMode.Premultiplied);
                using (var dsOut = outputRt.CreateDrawingSession())
                {
                    DrawManagedMagnifierCells(dsOut, managedRt);
                }
                return outputRt;
            }
        }

        /// <summary>
        /// 将 15×9 线性工作空间缓冲以真 HDR（FP16）/ SDR（BGRA8）绘制到放大镜 CanvasSwapChainPanel
        /// </summary>
        public void RenderToPanel(
            CanvasSwapChainPanel panel,
            float[] workingLinear15x9,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            bool previewSdrLayer = false)
        {
            if (_disposed || panel == null || workingLinear15x9 == null)
                return;

            int cols = ColorSampler.MagnifierCols;
            int rows = ColorSampler.MagnifierRows;
            DirectXPixelFormat targetFormat = SelectTargetPixelFormat(display);

            byte[] fp16Bytes = ColorMath.PackLinearStraightToFp16Premul(workingLinear15x9, cols, rows);
            if (_src15x9Bmp == null)
            {
                _src15x9Bmp = CanvasBitmap.CreateFromBytes(
                    _device, fp16Bytes, cols, rows,
                    DirectXPixelFormat.R16G16B16A16Float, 96.0f, CanvasAlphaMode.Premultiplied);
            }
            else
            {
                _src15x9Bmp.SetPixelBytes(fp16Bytes);
            }

            if (_managed15x9Rt == null || _swapChain == null || _currentFormat != targetFormat)
            {
                var oldManaged = _managed15x9Rt;
                var oldSc = _swapChain;

                _managed15x9Rt = new CanvasRenderTarget(
                    _device, cols, rows, 96.0f, targetFormat, CanvasAlphaMode.Premultiplied);
                _swapChain = new CanvasSwapChain(
                    _device, CanvasWidth, CanvasHeight, 96.0f, targetFormat, 2, CanvasAlphaMode.Premultiplied);
                _currentFormat = targetFormat;
                panel.SwapChain = _swapChain;

                oldManaged?.Dispose();
                oldSc?.Dispose();
            }

            _swapChain.TransformMatrix = Matrix3x2.Identity;

            var effectiveInfo = ResolveEffectiveColorInfo(colorInfo, previewSdrLayer);
            using (var ds = _managed15x9Rt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                Win2DImageRenderer.RenderToSession(
                    ds, _src15x9Bmp, effectiveInfo, display, targetFormat,
                    new Rect(0, 0, cols, rows), drawCheckerboard: false);
            }

            using (var dsOut = _swapChain.CreateDrawingSession(Colors.Transparent))
            {
                DrawManagedMagnifierCells(dsOut, _managed15x9Rt);
            }

            _swapChain.Present(0);
        }

        public void DetachPanel(CanvasSwapChainPanel panel)
        {
            if (panel != null)
            {
                panel.SwapChain = null;
            }
            _swapChain?.Dispose();
            _swapChain = null;
            _managed15x9Rt?.Dispose();
            _managed15x9Rt = null;
            _src15x9Bmp?.Dispose();
            _src15x9Bmp = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _swapChain?.Dispose();
            _swapChain = null;
            _managed15x9Rt?.Dispose();
            _managed15x9Rt = null;
            _src15x9Bmp?.Dispose();
            _src15x9Bmp = null;
        }
    }

    /// <summary>
    /// 颜色详细信息窗口顶部色块预览真 HDR / WCG / SDR 自绘渲染器。
    /// 复用 Win2DImageRenderer.RenderToSession 管线，支持半透明棋盘格与 HDR 高光准确显示。
    /// </summary>
    public sealed class ColorPickerSwatchRenderer : IDisposable
    {
        private readonly CanvasDevice _device;
        private CanvasBitmap _srcBmp;
        private int _srcW;
        private int _srcH;
        private CanvasSwapChain _swapChain;
        private DirectXPixelFormat _currentFormat;
        private int _scW;
        private int _scH;
        private bool _disposed;

        public ColorPickerSwatchRenderer(CanvasDevice device = null)
        {
            _device = device ?? CanvasDevice.GetSharedDevice();
        }

        public DirectXPixelFormat SelectTargetPixelFormat(DisplayColorState display)
        {
            if (display != null && display.UsesFp16SwapChain &&
                _device.IsPixelFormatSupported(DirectXPixelFormat.R16G16B16A16Float))
            {
                return DirectXPixelFormat.R16G16B16A16Float;
            }
            return DirectXPixelFormat.B8G8R8A8UIntNormalized;
        }

        private static ImageColorInfo ResolveEffectiveColorInfo(ImageColorInfo colorInfo, bool previewSdrLayer)
        {
            if (previewSdrLayer)
            {
                return new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };
            }
            return colorInfo ?? new ImageColorInfo();
        }

        /// <summary>
        /// 构建顶部颜色预览框的工作空间线性浮点像素缓冲（半透明自动合成 8px 棋盘格，不透明完整保留 HDR 值）。
        /// </summary>
        public static float[] BuildSwatchWorkingLinearBuffer(
            SampledPixelInfo sample,
            int width,
            int height,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            bool previewSdrLayer = false)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            var buf = new float[w * h * 4];
            if (sample == null)
                return buf;

            float lr = sample.LinearR;
            float lg = sample.LinearG;
            float lb = sample.LinearB;
            float la = (float)ColorMath.Clamp01(sample.Alpha);

            if (la >= 0.9999f)
            {
                for (int i = 0; i < buf.Length; i += 4)
                {
                    buf[i] = lr;
                    buf[i + 1] = lg;
                    buf[i + 2] = lb;
                    buf[i + 3] = 1.0f;
                }
                return buf;
            }

            ColorSampler.ComputeScales(colorInfo, display, previewSdrLayer, out _, out double workingToSdrUnitScale);
            double sdrUnitToWorking = workingToSdrUnitScale > 1e-6 ? (1.0 / workingToSdrUnitScale) : 1.0;
            float bgLight = (float)(ColorMath.SrgbToLinear(228.0 / 255.0) * sdrUnitToWorking);
            float bgDark = (float)(ColorMath.SrgbToLinear(192.0 / 255.0) * sdrUnitToWorking);
            float invA = 1.0f - la;

            const int tile = 8;
            for (int y = 0; y < h; y++)
            {
                int ty = y / tile;
                for (int x = 0; x < w; x++)
                {
                    float bg = ((x / tile) + ty) % 2 == 0 ? bgLight : bgDark;
                    int idx = (y * w + x) * 4;
                    buf[idx] = lr * la + bg * invA;
                    buf[idx + 1] = lg * la + bg * invA;
                    buf[idx + 2] = lb * la + bg * invA;
                    buf[idx + 3] = 1.0f;
                }
            }
            return buf;
        }

        /// <summary>
        /// 离线渲染顶部色块预览（供 MicroWinUI.SelfTest 定量验证 HDR 高光、棋盘格与 ToneMap）。
        /// </summary>
        public static CanvasRenderTarget RenderSwatchOffline(
            CanvasDevice device,
            SampledPixelInfo sample,
            int width,
            int height,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            DirectXPixelFormat targetFormat,
            bool previewSdrLayer = false)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (sample == null) throw new ArgumentNullException(nameof(sample));

            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            float[] linBuf = BuildSwatchWorkingLinearBuffer(sample, w, h, colorInfo, display, previewSdrLayer);
            byte[] fp16Bytes = ColorMath.PackLinearStraightToFp16Premul(linBuf, w, h);
            var effectiveInfo = ResolveEffectiveColorInfo(colorInfo, previewSdrLayer);

            using (var srcBmp = CanvasBitmap.CreateFromBytes(
                device, fp16Bytes, w, h,
                DirectXPixelFormat.R16G16B16A16Float, 96.0f, CanvasAlphaMode.Premultiplied))
            {
                var rt = new CanvasRenderTarget(device, w, h, 96.0f, targetFormat, CanvasAlphaMode.Premultiplied);
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    Win2DImageRenderer.RenderToSession(
                        ds, srcBmp, effectiveInfo, display, targetFormat,
                        new Rect(0, 0, w, h), drawCheckerboard: false);
                }
                return rt;
            }
        }

        /// <summary>
        /// 将采样颜色渲染到颜色详情窗口顶部 CanvasSwapChainPanel（支持 HDR FP16 / SDR BGRA8）。
        /// </summary>
        public void RenderToPanel(
            CanvasSwapChainPanel panel,
            SampledPixelInfo sample,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            bool previewSdrLayer = false)
        {
            if (_disposed || panel == null || sample == null)
                return;

            double logicalW = panel.ActualWidth > 1 ? panel.ActualWidth : 420.0;
            double logicalH = panel.ActualHeight > 1 ? panel.ActualHeight : 56.0;

            bool opaque = sample.Alpha >= 0.9999f;
            int srcW = opaque ? 1 : Math.Max(16, Math.Min(1024, (int)Math.Ceiling(logicalW)));
            int srcH = opaque ? 1 : Math.Max(16, Math.Min(256, (int)Math.Ceiling(logicalH)));
            int scW = opaque ? 1 : srcW;
            int scH = opaque ? 1 : srcH;

            DirectXPixelFormat targetFormat = SelectTargetPixelFormat(display);

            float[] linBuf = BuildSwatchWorkingLinearBuffer(sample, srcW, srcH, colorInfo, display, previewSdrLayer);
            byte[] fp16Bytes = ColorMath.PackLinearStraightToFp16Premul(linBuf, srcW, srcH);

            if (_srcBmp == null || _srcW != srcW || _srcH != srcH)
            {
                _srcBmp?.Dispose();
                _srcBmp = CanvasBitmap.CreateFromBytes(
                    _device, fp16Bytes, srcW, srcH,
                    DirectXPixelFormat.R16G16B16A16Float, 96.0f, CanvasAlphaMode.Premultiplied);
                _srcW = srcW;
                _srcH = srcH;
            }
            else
            {
                _srcBmp.SetPixelBytes(fp16Bytes);
            }

            if (_swapChain == null || _currentFormat != targetFormat || _scW != scW || _scH != scH)
            {
                var oldSc = _swapChain;
                _swapChain = new CanvasSwapChain(
                    _device, scW, scH, 96.0f, targetFormat, 2, CanvasAlphaMode.Premultiplied);
                _currentFormat = targetFormat;
                _scW = scW;
                _scH = scH;
                panel.SwapChain = _swapChain;
                oldSc?.Dispose();
            }

            _swapChain.TransformMatrix = Win2DImageRenderer.ComputeSwapChainTransform(logicalW, logicalH, scW, scH);

            var effectiveInfo = ResolveEffectiveColorInfo(colorInfo, previewSdrLayer);
            using (var ds = _swapChain.CreateDrawingSession(Colors.Transparent))
            {
                Win2DImageRenderer.RenderToSession(
                    ds, _srcBmp, effectiveInfo, display, targetFormat,
                    new Rect(0, 0, scW, scH), drawCheckerboard: false);
            }

            _swapChain.Present(0);
        }

        public void DetachPanel(CanvasSwapChainPanel panel)
        {
            if (panel != null)
            {
                panel.SwapChain = null;
            }
            _swapChain?.Dispose();
            _swapChain = null;
            _srcBmp?.Dispose();
            _srcBmp = null;
            _srcW = 0;
            _srcH = 0;
            _scW = 0;
            _scH = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _swapChain?.Dispose();
            _swapChain = null;
            _srcBmp?.Dispose();
            _srcBmp = null;
        }
    }
}

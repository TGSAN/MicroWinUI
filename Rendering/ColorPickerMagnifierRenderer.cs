using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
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
    /// 取色器 15×9 放大镜内选区像素边界高亮覆盖几何（坐标为 226×136 Canvas DIP）
    /// </summary>
    public struct MagnifierSelectionBoundaryOverlay
    {
        public bool HasLeft;
        public Rect LeftEdge;
        public bool HasRight;
        public Rect RightEdge;
        public bool HasTop;
        public Rect TopEdge;
        public bool HasBottom;
        public Rect BottomEdge;

        public bool HasAny => HasLeft || HasRight || HasTop || HasBottom;
    }

    /// <summary>
    /// 取色器在不同放大镜倍率下的动态排版与尺寸度量
    /// </summary>
    public struct ColorPickerLayoutMetrics
    {
        public int CellSize;
        public int Step;
        public int CanvasWidth;
        public int CanvasHeight;
        public int CenterBorderLeft;
        public int CenterBorderTop;
        public int CenterBorderSize;
        public double SwatchHeight;
        public double StackSpacing;
        public double MainFontSize;
        public double SubFontSize;
        public double HintLineHeight;
        public double ExpectedMinOverlayWidth;
        public double ExpectedMinOverlayHeight;
        public double FallbackPresenterWidth;
        public double FallbackPresenterHeight;
    }

    /// <summary>
    /// 取色器 15×9 放大镜真 HDR / WCG / SDR 自绘渲染器。
    /// 复用 Win2DImageRenderer.RenderToSession 色彩管理与 ToneMap 管线，
    /// 在 HDR 显示器上通过 FP16 SwapChainPanel 真实呈现 > 80 nits 的高光像素与广色域色彩。
    /// </summary>
    public sealed class ColorPickerMagnifierRenderer : IDisposable
    {
        public const int CellSize = 14;
        public const int MinCellSize = 8;
        public const int MaxCellSize = 24;
        public const int GridLine = 1;
        public const int Step = CellSize + GridLine; // 15 DIP
        public const int CanvasWidth = ColorSampler.MagnifierCols * Step + GridLine;   // 226
        public const int CanvasHeight = ColorSampler.MagnifierRows * Step + GridLine;  // 136

        public static int ClampCellSize(int cellSize)
        {
            if (cellSize == 0) return CellSize;
            if (cellSize < MinCellSize) return MinCellSize;
            if (cellSize > MaxCellSize) return MaxCellSize;
            return cellSize;
        }

        public static int ComputeStep(int cellSize) => ClampCellSize(cellSize) + GridLine;

        public static int ComputeCanvasWidth(int cellSize) =>
            ColorSampler.MagnifierCols * ComputeStep(cellSize) + GridLine;

        public static int ComputeCanvasHeight(int cellSize) =>
            ColorSampler.MagnifierRows * ComputeStep(cellSize) + GridLine;

        public static ColorPickerLayoutMetrics ComputeLayoutMetrics(int cellSize, bool includeClickDetailHint = true)
        {
            int cs = ClampCellSize(cellSize);
            int step = cs + GridLine;
            int canvasW = ColorSampler.MagnifierCols * step + GridLine;
            int canvasH = ColorSampler.MagnifierRows * step + GridLine;

            const double FullTextReferenceWidth = 196.0;
            double ratio = canvasW >= FullTextReferenceWidth ? 1.0 : (canvasW / FullTextReferenceWidth);

            double mainFont;
            double subFont;
            double hintLineH;
            double spacing;
            double swatchH;
            if (ratio >= 0.999)
            {
                mainFont = 12.0;
                subFont = 11.0;
                hintLineH = 16.0;
                spacing = 6.0;
                swatchH = 24.0;
            }
            else
            {
                mainFont = Math.Round(12.0 * ratio, 1);
                subFont = Math.Round(11.0 * ratio, 1);
                hintLineH = Math.Round(16.0 * ratio, 1);
                spacing = Math.Max(3.5, Math.Round(6.0 * ratio, 1));
                swatchH = Math.Max(16.0, Math.Round(24.0 * ratio));
            }

            double estTextH = spacing * 5.0 + mainFont * 4.4 + subFont * 1.5 + hintLineH * (includeClickDetailHint ? 5.0 : 4.0);

            return new ColorPickerLayoutMetrics
            {
                CellSize = cs,
                Step = step,
                CanvasWidth = canvasW,
                CanvasHeight = canvasH,
                CenterBorderLeft = ColorSampler.MagnifierCenterCol * step,
                CenterBorderTop = ColorSampler.MagnifierCenterRow * step,
                CenterBorderSize = cs + 2 * GridLine,
                SwatchHeight = swatchH,
                StackSpacing = spacing,
                MainFontSize = mainFont,
                SubFontSize = subFont,
                HintLineHeight = hintLineH,
                ExpectedMinOverlayWidth = canvasW - 2.0,
                ExpectedMinOverlayHeight = canvasH + swatchH + estTextH * 0.72,
                FallbackPresenterWidth = canvasW + 22.0,
                FallbackPresenterHeight = Math.Round(canvasH + swatchH + estTextH + 22.0)
            };
        }

        /// <summary>
        /// 按与 EditorDocumentSession.ExportSubRegion 一致的整数像素裁剪规则解析选区半开区间 [selL, selR) × [selT, selB)。
        /// </summary>
        public static bool ResolveSelectionPixelBounds(
            Rect selectionVirtualPx,
            int imageWidth,
            int imageHeight,
            out int selL,
            out int selT,
            out int selR,
            out int selB)
        {
            if (imageWidth <= 0 || imageHeight <= 0 || selectionVirtualPx.Width <= 0 || selectionVirtualPx.Height <= 0)
            {
                selL = selT = selR = selB = 0;
                return false;
            }

            selL = Math.Max(0, Math.Min(imageWidth - 1, (int)Math.Round(selectionVirtualPx.X)));
            selT = Math.Max(0, Math.Min(imageHeight - 1, (int)Math.Round(selectionVirtualPx.Y)));
            int selW = Math.Max(1, Math.Min(imageWidth - selL, (int)Math.Round(selectionVirtualPx.Width)));
            int selH = Math.Max(1, Math.Min(imageHeight - selT, (int)Math.Round(selectionVirtualPx.Height)));
            selR = selL + selW;
            selB = selT + selH;
            return true;
        }

        /// <summary>
        /// 计算调整选区大小/拉出选区时放大镜的采样中心像素，保证中心像素始终严格落在选区内并贴合活动边界或角落。
        /// </summary>
        public static void ComputeSelectionResizeSamplePixel(
            int pointerPx,
            int pointerPy,
            Rect selectionVirtualPx,
            int imageWidth,
            int imageHeight,
            bool pinLeftEdge,
            bool pinRightEdge,
            bool pinTopEdge,
            bool pinBottomEdge,
            out int samplePx,
            out int samplePy)
        {
            if (!ResolveSelectionPixelBounds(selectionVirtualPx, imageWidth, imageHeight, out int selL, out int selT, out int selR, out int selB))
            {
                samplePx = Math.Max(0, Math.Min(Math.Max(0, imageWidth - 1), pointerPx));
                samplePy = Math.Max(0, Math.Min(Math.Max(0, imageHeight - 1), pointerPy));
                return;
            }

            if (pinLeftEdge && !pinRightEdge)
                samplePx = selL;
            else if (pinRightEdge && !pinLeftEdge)
                samplePx = selR - 1;
            else
                samplePx = Math.Max(selL, Math.Min(selR - 1, pointerPx));

            if (pinTopEdge && !pinBottomEdge)
                samplePy = selT;
            else if (pinBottomEdge && !pinTopEdge)
                samplePy = selB - 1;
            else
                samplePy = Math.Max(selT, Math.Min(selB - 1, pointerPy));
        }

        /// <summary>
        /// 按与 EditorDocumentSession.ExportSubRegion 一致的整数像素边界，计算放大镜网格中的强调色选区边界矩形。
        /// </summary>
        public static MagnifierSelectionBoundaryOverlay ComputeSelectionBoundaryOverlay(
            int centerPx,
            int centerPy,
            Rect selectionVirtualPx,
            int imageWidth,
            int imageHeight,
            double lineThickness = 2.0,
            int cellSize = CellSize)
        {
            var result = new MagnifierSelectionBoundaryOverlay();
            if (!ResolveSelectionPixelBounds(selectionVirtualPx, imageWidth, imageHeight, out int selL, out int selT, out int selR, out int selB))
                return result;

            int cs = ClampCellSize(cellSize);
            int step = cs + GridLine;
            int canvasW = ColorSampler.MagnifierCols * step + GridLine;
            int canvasH = ColorSampler.MagnifierRows * step + GridLine;

            int originX = centerPx - ColorSampler.MagnifierCenterCol;
            int originY = centerPy - ColorSampler.MagnifierCenterRow;

            double xL = (selL - originX) * step;
            double xR = (selR - originX) * step;
            double yT = (selT - originY) * step;
            double yB = (selB - originY) * step;

            double t = Math.Max(1.0, lineThickness);
            double halfPad = (t - GridLine) * 0.5;

            double spanX0 = Math.Max(0.0, Math.Min(canvasW, xL - halfPad));
            double spanX1 = Math.Max(0.0, Math.Min(canvasW, xR + GridLine + halfPad));
            double spanY0 = Math.Max(0.0, Math.Min(canvasH, yT - halfPad));
            double spanY1 = Math.Max(0.0, Math.Min(canvasH, yB + GridLine + halfPad));

            if (spanX1 <= spanX0 || spanY1 <= spanY0)
                return result;

            if (xL >= 0 && xL <= canvasW - GridLine)
            {
                double lx = Math.Max(0.0, Math.Min(canvasW - t, xL - halfPad));
                result.LeftEdge = new Rect(lx, spanY0, t, spanY1 - spanY0);
                result.HasLeft = true;
            }
            if (xR >= 0 && xR <= canvasW - GridLine)
            {
                double rx = Math.Max(0.0, Math.Min(canvasW - t, xR - halfPad));
                result.RightEdge = new Rect(rx, spanY0, t, spanY1 - spanY0);
                result.HasRight = true;
            }
            if (yT >= 0 && yT <= canvasH - GridLine)
            {
                double ty = Math.Max(0.0, Math.Min(canvasH - t, yT - halfPad));
                result.TopEdge = new Rect(spanX0, ty, spanX1 - spanX0, t);
                result.HasTop = true;
            }
            if (yB >= 0 && yB <= canvasH - GridLine)
            {
                double by = Math.Max(0.0, Math.Min(canvasH - t, yB - halfPad));
                result.BottomEdge = new Rect(spanX0, by, spanX1 - spanX0, t);
                result.HasBottom = true;
            }

            return result;
        }

        private readonly CanvasDevice _device;
        private CanvasBitmap _src15x9Bmp;
        private CanvasRenderTarget _managed15x9Rt;
        private CanvasSwapChain _swapChain;
        private DirectXPixelFormat _currentFormat;
        private int _currentCellSize;
        private byte[] _fp16Buf;
        private ColorManagementProfile _scRgbProfile;
        private ColorManagementProfile _srgbProfile;
        private bool _disposed;

        private static readonly object GridGeomLock = new object();
        private static CanvasDevice _cachedCellsGeomDevice;
        private static int _cachedCellsGeomCellSize;
        private static CanvasGeometry _cachedCellsGeometry;

        private static CanvasGeometry GetOrCreateCellsGeometry(CanvasDevice device, int cellSize)
        {
            int cs = ClampCellSize(cellSize);
            int step = cs + GridLine;
            lock (GridGeomLock)
            {
                if (_cachedCellsGeometry != null &&
                    ReferenceEquals(_cachedCellsGeomDevice, device) &&
                    _cachedCellsGeomCellSize == cs)
                {
                    return _cachedCellsGeometry;
                }

                _cachedCellsGeometry?.Dispose();
                var rects = new CanvasGeometry[ColorSampler.MagnifierRows * ColorSampler.MagnifierCols];
                int idx = 0;
                for (int row = 0; row < ColorSampler.MagnifierRows; row++)
                {
                    for (int col = 0; col < ColorSampler.MagnifierCols; col++)
                    {
                        rects[idx++] = CanvasGeometry.CreateRectangle(
                            device,
                            new Rect(GridLine + col * step, GridLine + row * step, cs, cs));
                    }
                }
                _cachedCellsGeometry = CanvasGeometry.CreateGroup(device, rects);
                for (int i = 0; i < rects.Length; i++)
                {
                    rects[i].Dispose();
                }
                _cachedCellsGeomDevice = device;
                _cachedCellsGeomCellSize = cs;
                return _cachedCellsGeometry;
            }
        }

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
            CanvasBitmap managed15x9,
            int cellSize = CellSize)
        {
            if (ds == null || managed15x9 == null) return;

            int cs = ClampCellSize(cellSize);
            int step = cs + GridLine;
            ds.Clear(Colors.Transparent);
            var cellsGeom = GetOrCreateCellsGeometry(ds.Device, cs);
            using (ds.CreateLayer(1.0f, cellsGeom))
            {
                ds.DrawImage(
                    managed15x9,
                    new Rect(0, 0, ColorSampler.MagnifierCols * step, ColorSampler.MagnifierRows * step),
                    new Rect(0, 0, ColorSampler.MagnifierCols, ColorSampler.MagnifierRows),
                    1.0f,
                    CanvasImageInterpolation.NearestNeighbor);
            }
        }

        /// <summary>
        /// 离线渲染放大镜输出（供 MicroWinUI.SelfTest 定量验证 HDR 高光与透明分隔线）。
        /// 返回的 CanvasRenderTarget 由调用方释放。
        /// </summary>
        public static CanvasRenderTarget RenderMagnifierOffline(
            CanvasDevice device,
            float[] workingLinear15x9,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            DirectXPixelFormat targetFormat,
            bool previewSdrLayer = false,
            int cellSize = CellSize)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (workingLinear15x9 == null) throw new ArgumentNullException(nameof(workingLinear15x9));

            int cs = ClampCellSize(cellSize);
            int canvasW = ComputeCanvasWidth(cs);
            int canvasH = ComputeCanvasHeight(cs);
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
                    device, canvasW, canvasH, 96.0f, targetFormat, CanvasAlphaMode.Premultiplied);
                using (var dsOut = outputRt.CreateDrawingSession())
                {
                    DrawManagedMagnifierCells(dsOut, managedRt, cs);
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
            bool previewSdrLayer = false,
            int cellSize = CellSize)
        {
            if (_disposed || panel == null || workingLinear15x9 == null)
                return;

            int cs = ClampCellSize(cellSize);
            int canvasW = ComputeCanvasWidth(cs);
            int canvasH = ComputeCanvasHeight(cs);
            int cols = ColorSampler.MagnifierCols;
            int rows = ColorSampler.MagnifierRows;
            DirectXPixelFormat targetFormat = SelectTargetPixelFormat(display);

            int requiredBytes = cols * rows * 8;
            if (_fp16Buf == null || _fp16Buf.Length != requiredBytes)
            {
                _fp16Buf = new byte[requiredBytes];
            }
            ColorMath.PackLinearStraightToFp16Premul(workingLinear15x9, cols, rows, _fp16Buf);
            if (_src15x9Bmp == null)
            {
                _src15x9Bmp = CanvasBitmap.CreateFromBytes(
                    _device, _fp16Buf, cols, rows,
                    DirectXPixelFormat.R16G16B16A16Float, 96.0f, CanvasAlphaMode.Premultiplied);
            }
            else
            {
                _src15x9Bmp.SetPixelBytes(_fp16Buf);
            }

            if (_managed15x9Rt == null || _swapChain == null || _currentFormat != targetFormat || _currentCellSize != cs)
            {
                var oldManaged = _managed15x9Rt;
                var oldSc = _swapChain;

                _managed15x9Rt = new CanvasRenderTarget(
                    _device, cols, rows, 96.0f, targetFormat, CanvasAlphaMode.Premultiplied);
                _swapChain = new CanvasSwapChain(
                    _device, canvasW, canvasH, 96.0f, targetFormat, 2, CanvasAlphaMode.Premultiplied);
                _currentFormat = targetFormat;
                _currentCellSize = cs;
                panel.SwapChain = _swapChain;

                oldManaged?.Dispose();
                oldSc?.Dispose();
            }

            _swapChain.TransformMatrix = Matrix3x2.Identity;

            bool needProfiles = targetFormat != DirectXPixelFormat.R16G16B16A16Float;
            if (needProfiles)
            {
                if (_scRgbProfile == null) _scRgbProfile = new ColorManagementProfile(CanvasColorSpace.ScRgb);
                if (_srgbProfile == null) _srgbProfile = new ColorManagementProfile(CanvasColorSpace.Srgb);
            }

            var effectiveInfo = ResolveEffectiveColorInfo(colorInfo, previewSdrLayer);
            using (var ds = _managed15x9Rt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                Win2DImageRenderer.RenderToSession(
                    ds, _src15x9Bmp, effectiveInfo, display, targetFormat,
                    new Rect(0, 0, cols, rows), drawCheckerboard: false,
                    cachedScRgbProfile: needProfiles ? _scRgbProfile : null,
                    cachedSrgbProfile: needProfiles ? _srgbProfile : null);
            }

            using (var dsOut = _swapChain.CreateDrawingSession(Colors.Transparent))
            {
                DrawManagedMagnifierCells(dsOut, _managed15x9Rt, cs);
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
            _currentCellSize = 0;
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
            _scRgbProfile?.Dispose();
            _scRgbProfile = null;
            _srgbProfile?.Dispose();
            _srgbProfile = null;
            _currentCellSize = 0;
        }
    }

    /// <summary>
    /// 色块预览渲染模式（HDR FP16 真实高光 vs 纯 SDR 8-bit BGRA8）
    /// </summary>
    public enum SwatchRenderMode
    {
        /// <summary>HDR 渲染（HDR/WCG 屏使用 FP16 SwapChain 呈现真实高光与广色域，SDR 屏自动 ToneMap）</summary>
        Hdr = 0,
        /// <summary>纯 SDR 8 位渲染（始终使用 BGRA8 sRGB 呈现当前 8 位取色模式对应的 SDR 颜色与半透明棋盘格）</summary>
        Sdr8Bit = 1
    }

    /// <summary>
    /// 颜色预览色块真 HDR / 纯 SDR 8-bit 自绘渲染器。
    /// 支持 Flyout 预览块按格式动态切换 HDR/SDR，以及颜色详情窗口左右双预览块独立渲染。
    /// </summary>
    public sealed class ColorPickerSwatchRenderer : IDisposable
    {
        private readonly CanvasDevice _device;
        private CanvasBitmap _srcBmp;
        private DirectXPixelFormat _srcFormat;
        private int _srcW;
        private int _srcH;
        private CanvasSwapChain _swapChain;
        private DirectXPixelFormat _currentFormat;
        private int _scW;
        private int _scH;
        private ColorManagementProfile _scRgbProfile;
        private ColorManagementProfile _srgbProfile;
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
        /// 构建纯 SDR 8 位色块预览的 BGRA8 像素缓冲（不透明精确输出 (B8,G8,R8,255)，半透明在线性 sRGB 空间合成 8px 棋盘格）。
        /// </summary>
        public static byte[] BuildSdr8SwatchBgraBytes(SampledPixelInfo sample, int width, int height)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            var bytes = new byte[w * h * 4];
            if (sample == null)
            {
                for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 255;
                return bytes;
            }

            byte r8 = sample.R8;
            byte g8 = sample.G8;
            byte b8 = sample.B8;
            float la = (float)ColorMath.Clamp01(sample.Alpha);

            if (la >= 0.9999f)
            {
                for (int i = 0; i < bytes.Length; i += 4)
                {
                    bytes[i] = b8;
                    bytes[i + 1] = g8;
                    bytes[i + 2] = r8;
                    bytes[i + 3] = 255;
                }
                return bytes;
            }

            double sr = ColorMath.SrgbToLinear(r8 / 255.0);
            double sg = ColorMath.SrgbToLinear(g8 / 255.0);
            double sb = ColorMath.SrgbToLinear(b8 / 255.0);
            double bgLight = ColorMath.SrgbToLinear(228.0 / 255.0);
            double bgDark = ColorMath.SrgbToLinear(192.0 / 255.0);
            double invA = 1.0 - la;

            byte lightR = ColorSampler.LinearToSrgbByte(sr * la + bgLight * invA);
            byte lightG = ColorSampler.LinearToSrgbByte(sg * la + bgLight * invA);
            byte lightB = ColorSampler.LinearToSrgbByte(sb * la + bgLight * invA);
            byte darkR = ColorSampler.LinearToSrgbByte(sr * la + bgDark * invA);
            byte darkG = ColorSampler.LinearToSrgbByte(sg * la + bgDark * invA);
            byte darkB = ColorSampler.LinearToSrgbByte(sb * la + bgDark * invA);

            const int tile = 8;
            for (int y = 0; y < h; y++)
            {
                int ty = y / tile;
                for (int x = 0; x < w; x++)
                {
                    bool isLight = ((x / tile) + ty) % 2 == 0;
                    int idx = (y * w + x) * 4;
                    bytes[idx] = isLight ? lightB : darkB;
                    bytes[idx + 1] = isLight ? lightG : darkG;
                    bytes[idx + 2] = isLight ? lightR : darkR;
                    bytes[idx + 3] = 255;
                }
            }
            return bytes;
        }

        /// <summary>
        /// 离线渲染顶部色块预览（供 MicroWinUI.SelfTest 定量验证 HDR 高光、SDR 8 位模式、棋盘格与 ToneMap）。
        /// </summary>
        public static CanvasRenderTarget RenderSwatchOffline(
            CanvasDevice device,
            SampledPixelInfo sample,
            int width,
            int height,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            DirectXPixelFormat targetFormat,
            bool previewSdrLayer = false,
            SwatchRenderMode renderMode = SwatchRenderMode.Hdr)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (sample == null) throw new ArgumentNullException(nameof(sample));

            int w = Math.Max(1, width);
            int h = Math.Max(1, height);

            if (renderMode == SwatchRenderMode.Sdr8Bit)
            {
                byte[] bgraBytes = BuildSdr8SwatchBgraBytes(sample, w, h);
                using (var srcBmp = CanvasBitmap.CreateFromBytes(
                    device, bgraBytes, w, h,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized, 96.0f, CanvasAlphaMode.Premultiplied))
                {
                    var rt = new CanvasRenderTarget(
                        device, w, h, 96.0f,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
                    using (var ds = rt.CreateDrawingSession())
                    {
                        ds.Clear(Colors.Transparent);
                        ds.DrawImage(srcBmp);
                    }
                    return rt;
                }
            }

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
        /// 将采样颜色渲染到 CanvasSwapChainPanel（支持 HDR FP16 与纯 SDR 8-bit BGRA8 动态切换）。
        /// </summary>
        public void RenderToPanel(
            CanvasSwapChainPanel panel,
            SampledPixelInfo sample,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            bool previewSdrLayer = false,
            SwatchRenderMode renderMode = SwatchRenderMode.Hdr)
        {
            if (_disposed || panel == null || sample == null)
                return;

            double logicalW = panel.ActualWidth > 1
                ? panel.ActualWidth
                : (!double.IsNaN(panel.Width) && panel.Width > 1 ? panel.Width : 224.0);
            double logicalH = panel.ActualHeight > 1
                ? panel.ActualHeight
                : (!double.IsNaN(panel.Height) && panel.Height > 1 ? panel.Height : 54.0);

            bool opaque = sample.Alpha >= 0.9999f;
            int srcW = opaque ? 1 : Math.Max(16, Math.Min(1024, (int)Math.Ceiling(logicalW)));
            int srcH = opaque ? 1 : Math.Max(16, Math.Min(256, (int)Math.Ceiling(logicalH)));
            int scW = opaque ? 1 : srcW;
            int scH = opaque ? 1 : srcH;

            bool isSdr8Mode = renderMode == SwatchRenderMode.Sdr8Bit;
            DirectXPixelFormat targetFormat = isSdr8Mode
                ? DirectXPixelFormat.B8G8R8A8UIntNormalized
                : SelectTargetPixelFormat(display);
            DirectXPixelFormat srcBmpFormat = isSdr8Mode
                ? DirectXPixelFormat.B8G8R8A8UIntNormalized
                : DirectXPixelFormat.R16G16B16A16Float;

            byte[] pixelBytes = isSdr8Mode
                ? BuildSdr8SwatchBgraBytes(sample, srcW, srcH)
                : ColorMath.PackLinearStraightToFp16Premul(
                    BuildSwatchWorkingLinearBuffer(sample, srcW, srcH, colorInfo, display, previewSdrLayer),
                    srcW, srcH);

            if (_srcBmp == null || _srcW != srcW || _srcH != srcH || _srcFormat != srcBmpFormat)
            {
                _srcBmp?.Dispose();
                _srcBmp = CanvasBitmap.CreateFromBytes(
                    _device, pixelBytes, srcW, srcH,
                    srcBmpFormat, 96.0f, CanvasAlphaMode.Premultiplied);
                _srcW = srcW;
                _srcH = srcH;
                _srcFormat = srcBmpFormat;
            }
            else
            {
                _srcBmp.SetPixelBytes(pixelBytes);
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

            if (isSdr8Mode)
            {
                using (var ds = _swapChain.CreateDrawingSession(Colors.Transparent))
                {
                    ds.DrawImage(_srcBmp, new Rect(0, 0, scW, scH), new Rect(0, 0, srcW, srcH), 1.0f, CanvasImageInterpolation.NearestNeighbor);
                }
            }
            else
            {
                bool needProfiles = targetFormat != DirectXPixelFormat.R16G16B16A16Float;
                if (needProfiles)
                {
                    if (_scRgbProfile == null) _scRgbProfile = new ColorManagementProfile(CanvasColorSpace.ScRgb);
                    if (_srgbProfile == null) _srgbProfile = new ColorManagementProfile(CanvasColorSpace.Srgb);
                }
                var effectiveInfo = ResolveEffectiveColorInfo(colorInfo, previewSdrLayer);
                using (var ds = _swapChain.CreateDrawingSession(Colors.Transparent))
                {
                    Win2DImageRenderer.RenderToSession(
                        ds, _srcBmp, effectiveInfo, display, targetFormat,
                        new Rect(0, 0, scW, scH), drawCheckerboard: false,
                        cachedScRgbProfile: needProfiles ? _scRgbProfile : null,
                        cachedSrgbProfile: needProfiles ? _srgbProfile : null);
                }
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
            _scRgbProfile?.Dispose();
            _scRgbProfile = null;
            _srgbProfile?.Dispose();
            _srgbProfile = null;
        }
    }
}

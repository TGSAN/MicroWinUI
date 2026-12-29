using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using MicroWinUI.Imaging;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace MicroWinUI.Capture
{
    /// <summary>
    /// 使用 WGC CreateForMonitor(IntPtr.Zero) 抓取的全虚拟桌面 FP16 快照及其多屏拓扑
    /// </summary>
    public sealed class CapturedVirtualDesktop : IDisposable
    {
        public CanvasDevice Device { get; }
        public CanvasRenderTarget FullVirtualFp16Bitmap { get; private set; }
        public DisplayMonitorTopology Topology { get; }
        public int PixelWidth { get; }
        public int PixelHeight { get; }

        private byte[] _rawFp16Bytes;
        private LoadedImageDocument _lazyFullDocument;

        public CapturedVirtualDesktop(
            CanvasDevice device,
            CanvasRenderTarget fullVirtualFp16Bitmap,
            DisplayMonitorTopology topology)
        {
            Device = device ?? throw new ArgumentNullException(nameof(device));
            FullVirtualFp16Bitmap = fullVirtualFp16Bitmap ?? throw new ArgumentNullException(nameof(fullVirtualFp16Bitmap));
            Topology = topology ?? DisplayMonitorTopology.CaptureCurrent();
            PixelWidth = (int)fullVirtualFp16Bitmap.SizeInPixels.Width;
            PixelHeight = (int)fullVirtualFp16Bitmap.SizeInPixels.Height;
        }

        /// <summary>
        /// 懒加载紧凑 FP16 预乘原始字节缓冲（较全屏 float[] 节省 50% 内存且免去整屏解包耗时）
        /// </summary>
        public byte[] EnsureRawFp16Bytes()
        {
            if (_rawFp16Bytes != null)
                return _rawFp16Bytes;

            if (FullVirtualFp16Bitmap == null)
                throw new ObjectDisposedException(nameof(CapturedVirtualDesktop), "全屏 FP16 GPU 纹理已释放且未缓存原始 FP16 字节缓冲。");

            _rawFp16Bytes = FullVirtualFp16Bitmap.GetPixelBytes();
            return _rawFp16Bytes;
        }

        /// <summary>
        /// 单屏且全尺寸匹配时直接将全屏 FP16 GPU 纹理所有权移交屏幕窗口（零额外显存分配与 GPU 拷贝）；
        /// 多屏或偏移切片则从全屏大图按偏移裁出单屏底图纹理。
        /// </summary>
        public CanvasRenderTarget DetachOrCreateMonitorSliceBitmap(MonitorSliceInfo monitor)
        {
            if (monitor == null)
                throw new ArgumentNullException(nameof(monitor));

            if (Topology.Monitors.Count == 1 &&
                FullVirtualFp16Bitmap != null &&
                monitor.SliceOffsetX == 0 &&
                monitor.SliceOffsetY == 0 &&
                monitor.Width == PixelWidth &&
                monitor.Height == PixelHeight)
            {
                EnsureRawFp16Bytes();
                var owned = FullVirtualFp16Bitmap;
                FullVirtualFp16Bitmap = null;
                return owned;
            }

            return CreateMonitorSliceBitmap(monitor);
        }

        /// <summary>
        /// 按显示器在虚拟桌面中的切片偏移从全屏 FP16 大图 GPU 零拷贝裁出单屏底图纹理
        /// </summary>
        public CanvasRenderTarget CreateMonitorSliceBitmap(MonitorSliceInfo monitor)
        {
            if (FullVirtualFp16Bitmap == null || monitor == null)
                throw new ArgumentNullException();

            var sliceRt = new CanvasRenderTarget(
                Device,
                monitor.Width,
                monitor.Height,
                96.0f,
                DirectXPixelFormat.R16G16B16A16Float,
                CanvasAlphaMode.Premultiplied);

            double srcLeft = Math.Max(0, monitor.SliceOffsetX);
            double srcTop = Math.Max(0, monitor.SliceOffsetY);
            double srcRight = Math.Min(PixelWidth, monitor.SliceOffsetX + monitor.Width);
            double srcBottom = Math.Min(PixelHeight, monitor.SliceOffsetY + monitor.Height);

            using (var ds = sliceRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                if (srcRight > srcLeft && srcBottom > srcTop)
                {
                    var srcRect = new Rect(srcLeft, srcTop, srcRight - srcLeft, srcBottom - srcTop);
                    var dstRect = new Rect(srcLeft - monitor.SliceOffsetX, srcTop - monitor.SliceOffsetY, srcRect.Width, srcRect.Height);
                    ds.DrawImage(FullVirtualFp16Bitmap, dstRect, srcRect, 1.0f, CanvasImageInterpolation.NearestNeighbor);
                }
            }

            return sliceRt;
        }

        /// <summary>
        /// 懒加载全虚拟桌面 32-bit 浮点线性光文档（仅用于 CPU 取色与子区域切割，不创建冗余全屏 GPU 纹理）
        /// </summary>
        public LoadedImageDocument EnsureFullLinearDocument()
        {
            if (_lazyFullDocument != null)
                return _lazyFullDocument;

            byte[] fp16Bytes = EnsureRawFp16Bytes();
            float[] linearStraight = ColorMath.UnpackFp16PremulToLinearStraight(fp16Bytes, PixelWidth, PixelHeight);
            _lazyFullDocument = new LoadedImageDocument(
                ImageFileFormat.Jxr,
                PixelWidth,
                PixelHeight,
                linearStraight,
                new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true
                },
                device: null,
                calculateLuminanceStats: false);
            return _lazyFullDocument;
        }

        /// <summary>
        /// 在所有屏幕切片与 CPU 缓冲（紧凑 FP16 或线性文档）均已就绪后，释放不再需要的全屏 FP16 GPU 纹理以降低显存与内存峰值
        /// </summary>
        public void ReleaseFullGpuBitmapIfCpuCached()
        {
            if ((_rawFp16Bytes != null || _lazyFullDocument != null) && FullVirtualFp16Bitmap != null)
            {
                FullVirtualFp16Bitmap.Dispose();
                FullVirtualFp16Bitmap = null;
            }
        }

        /// <summary>
        /// 兼容旧调用方：释放全屏 FP16 GPU 纹理（若 CPU 侧紧凑 FP16 或线性文档已缓存）
        /// </summary>
        public void ReleaseFullGpuBitmapIfLinearCached()
        {
            ReleaseFullGpuBitmapIfCpuCached();
        }

        public void Dispose()
        {
            _lazyFullDocument?.Dispose();
            _lazyFullDocument = null;
            _rawFp16Bytes = null;
            FullVirtualFp16Bitmap?.Dispose();
            FullVirtualFp16Bitmap = null;
        }
    }

    /// <summary>
    /// 通过 Windows.Graphics.Capture CreateForMonitor(IntPtr.Zero) 静默抓取全虚拟桌面 FP16 HDR 大图
    /// </summary>
    public static class WgcFullScreenCapturer
    {
        private static readonly Guid GraphicsCaptureItemGuid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut(1024);

        private static float[] BuildSrgbToLinearLut(int count)
        {
            var lut = new float[count];
            double inv = 1.0 / (count - 1);
            for (int i = 0; i < count; i++)
            {
                lut[i] = (float)ColorMath.SrgbToLinear(i * inv);
            }
            return lut;
        }

        /// <summary>
        /// 将 SDR B8G8R8A8 位图精确转换为 1.0 = 80 nits 的线性 scRGB FP16 纹理，
        /// 并强制 Alpha = 1.0（兼容部分 Win10 驱动将 BGRA8 保留字节填 0 的行为）。
        /// </summary>
        public static CanvasRenderTarget ConvertSdrBgraBitmapToLinearFp16(CanvasDevice device, CanvasBitmap sdrBgraBitmap)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (sdrBgraBitmap == null) throw new ArgumentNullException(nameof(sdrBgraBitmap));

            int w = Math.Max(1, (int)sdrBgraBitmap.SizeInPixels.Width);
            int h = Math.Max(1, (int)sdrBgraBitmap.SizeInPixels.Height);
            var targetRt = new CanvasRenderTarget(
                device,
                w,
                h,
                96.0f,
                DirectXPixelFormat.R16G16B16A16Float,
                CanvasAlphaMode.Premultiplied);

            using (var ds = targetRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                ds.Blend = CanvasBlend.Copy;
                DrawSdrBgraToLinearFp16(ds, sdrBgraBitmap, new Rect(0, 0, w, h), new Rect(0, 0, w, h));
            }
            return targetRt;
        }

        private static void DrawSdrBgraToLinearFp16(CanvasDrawingSession ds, CanvasBitmap sdrBgraBitmap, Rect dstRect, Rect srcRect)
        {
            // 第一级：Straight 模式直接将输入 RGB 原样保留并强制 Alpha = 1.0
            using (var forceOpaque = new ColorMatrixEffect
            {
                Source = sdrBgraBitmap,
                ColorMatrix = new Matrix5x4
                {
                    M11 = 1.0f,
                    M22 = 1.0f,
                    M33 = 1.0f,
                    M44 = 0.0f,
                    M54 = 1.0f
                },
                AlphaMode = CanvasAlphaMode.Straight,
                ClampOutput = true,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            })
            // 第二级：精确 sRGB -> Linear（纯白严格 1.0 = 80 nits）
            using (var toLinear = new TableTransferEffect
            {
                Source = forceOpaque,
                RedTable = SrgbToLinearLut,
                GreenTable = SrgbToLinearLut,
                BlueTable = SrgbToLinearLut,
                AlphaDisable = true,
                ClampOutput = false,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            })
            {
                ds.DrawImage(toLinear, dstRect, srcRect, 1.0f, CanvasImageInterpolation.NearestNeighbor);
            }
        }

        [ComImport]
        [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [ComVisible(true)]
        private interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
            IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
        }

        private static GraphicsCaptureItem CreateItemForMonitor(IntPtr hMonitor)
        {
            var interop = (IGraphicsCaptureItemInterop)WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            IntPtr itemPointer = interop.CreateForMonitor(hMonitor, GraphicsCaptureItemGuid);
            try
            {
                return Marshal.GetObjectForIUnknown(itemPointer) as GraphicsCaptureItem;
            }
            finally
            {
                if (itemPointer != IntPtr.Zero)
                {
                    Marshal.Release(itemPointer);
                }
            }
        }

        private static async Task<CanvasRenderTarget> CaptureSingleItemFrameAsync(
            CanvasDevice device,
            GraphicsCaptureItem item,
            DirectXPixelFormat captureFormat,
            int timeoutMs)
        {
            var size = item.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                throw new InvalidOperationException($"WGC 返回无效捕获尺寸: {size.Width}x{size.Height}");
            }

            var tcs = new TaskCompletionSource<CanvasRenderTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
            int handled = 0;

            using (var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                captureFormat,
                1,
                size))
            using (var session = framePool.CreateCaptureSession(item))
            {
                try { session.IsCursorCaptureEnabled = false; } catch { }
                try
                {
                    // 兼容 19041 SDK 契约包，在 Windows 11 上反射关闭捕获黄框
                    var borderProp = session.GetType().GetProperty("IsBorderRequired");
                    if (borderProp != null && borderProp.CanWrite)
                    {
                        borderProp.SetValue(session, false);
                    }
                }
                catch { }

                framePool.FrameArrived += (s, a) =>
                {
                    if (Interlocked.Exchange(ref handled, 1) != 0)
                        return;

                    try
                    {
                        using (var frame = s.TryGetNextFrame())
                        {
                            if (frame == null)
                            {
                                tcs.TrySetException(new InvalidOperationException("WGC TryGetNextFrame 返回 null。"));
                                return;
                            }

                            using (var srcBmp = CanvasBitmap.CreateFromDirect3D11Surface(device, frame.Surface))
                            {
                                CanvasRenderTarget fullRt;
                                if (captureFormat == DirectXPixelFormat.B8G8R8A8UIntNormalized)
                                {
                                    // SDR 屏幕通过 BGRA8 捕获并转换为 1.0 = 80 nits 线性 FP16，避免 DWM 默认放大至 160 nits 过曝
                                    fullRt = ConvertSdrBgraBitmapToLinearFp16(device, srcBmp);
                                }
                                else
                                {
                                    int w = (int)srcBmp.SizeInPixels.Width;
                                    int h = (int)srcBmp.SizeInPixels.Height;
                                    fullRt = new CanvasRenderTarget(
                                        device,
                                        w,
                                        h,
                                        96.0f,
                                        DirectXPixelFormat.R16G16B16A16Float,
                                        CanvasAlphaMode.Premultiplied);
                                    using (var ds = fullRt.CreateDrawingSession())
                                    {
                                        ds.Clear(Colors.Transparent);
                                        ds.DrawImage(srcBmp);
                                    }
                                }
                                tcs.TrySetResult(fullRt);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                };

                session.StartCapture();

                var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
                if (!ReferenceEquals(completed, tcs.Task))
                {
                    Interlocked.Exchange(ref handled, 1);
                    throw new TimeoutException($"WGC 首帧捕获超时（>{timeoutMs} ms）。");
                }

                return await tcs.Task.ConfigureAwait(false);
            }
        }

        private static async Task<CapturedVirtualDesktop> CaptureMonitorsIndividuallyAsync(
            CanvasDevice device,
            DisplayMonitorTopology topology,
            int timeoutMs)
        {
            var fullRt = new CanvasRenderTarget(
                device,
                Math.Max(1, topology.VirtualWidth),
                Math.Max(1, topology.VirtualHeight),
                96.0f,
                DirectXPixelFormat.R16G16B16A16Float,
                CanvasAlphaMode.Premultiplied);

            int capturedCount = 0;
            Exception lastError = null;

            using (var ds = fullRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
            }

            for (int i = 0; i < topology.Monitors.Count; i++)
            {
                var mon = topology.Monitors[i];
                if (mon == null || mon.HMonitor == IntPtr.Zero)
                    continue;

                try
                {
                    var item = CreateItemForMonitor(mon.HMonitor);
                    if (item == null) continue;

                    bool isHdrMon = mon.ColorState != null && mon.ColorState.IsHdrDisplay;
                    var fmt = isHdrMon
                        ? DirectXPixelFormat.R16G16B16A16Float
                        : DirectXPixelFormat.B8G8R8A8UIntNormalized;

                    using (var monRt = await CaptureSingleItemFrameAsync(device, item, fmt, timeoutMs).ConfigureAwait(false))
                    using (var ds = fullRt.CreateDrawingSession())
                    {
                        ds.Blend = CanvasBlend.Copy;
                        var srcRect = new Rect(0, 0, monRt.SizeInPixels.Width, monRt.SizeInPixels.Height);
                        var dstRect = new Rect(mon.SliceOffsetX, mon.SliceOffsetY, mon.Width, mon.Height);
                        ds.DrawImage(monRt, dstRect, srcRect, 1.0f, CanvasImageInterpolation.NearestNeighbor);
                        capturedCount++;
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            if (capturedCount == 0)
            {
                fullRt.Dispose();
                throw new InvalidOperationException("逐屏 WGC 捕获兜底失败。", lastError);
            }

            return new CapturedVirtualDesktop(device, fullRt, topology);
        }

        public static async Task<CapturedVirtualDesktop> CaptureAllMonitorsAsync(CanvasDevice sharedDevice = null, int timeoutMs = 4000)
        {
            var device = sharedDevice ?? CanvasDevice.GetSharedDevice();
            var topology = DisplayMonitorTopology.CaptureCurrent();

            bool hasAnyHdrMonitor = topology.Monitors.Exists(m => m.ColorState != null && m.ColorState.IsHdrDisplay);
            var primaryFormat = hasAnyHdrMonitor
                ? DirectXPixelFormat.R16G16B16A16Float
                : DirectXPixelFormat.B8G8R8A8UIntNormalized;

            Exception primaryEx = null;
            try
            {
                var item = CreateItemForMonitor(IntPtr.Zero);
                if (item != null)
                {
                    var capturedRt = await CaptureSingleItemFrameAsync(device, item, primaryFormat, timeoutMs).ConfigureAwait(false);

                    // 混合多屏环境：全屏 FP16 保留了 HDR 屏高光与空洞填充；并发对各 SDR 屏单独用 BGRA8 补抓覆盖，避免 160 nits 过曝
                    if (hasAnyHdrMonitor)
                    {
                        var sdrTasks = new System.Collections.Generic.List<Task<(MonitorSliceInfo Mon, CanvasRenderTarget Rt)>>();
                        for (int i = 0; i < topology.Monitors.Count; i++)
                        {
                            var mon = topology.Monitors[i];
                            if (mon == null || mon.HMonitor == IntPtr.Zero) continue;
                            if (mon.ColorState != null && mon.ColorState.IsHdrDisplay) continue;

                            sdrTasks.Add(Task.Run(async () =>
                            {
                                try
                                {
                                    var monItem = CreateItemForMonitor(mon.HMonitor);
                                    if (monItem == null) return (mon, (CanvasRenderTarget)null);
                                    var rt = await CaptureSingleItemFrameAsync(device, monItem, DirectXPixelFormat.B8G8R8A8UIntNormalized, timeoutMs).ConfigureAwait(false);
                                    return (mon, rt);
                                }
                                catch (Exception monEx)
                                {
                                    System.Diagnostics.Debug.WriteLine($"混合多屏 SDR 补抓失败 ({mon.DeviceName}): {monEx.Message}");
                                    return (mon, (CanvasRenderTarget)null);
                                }
                            }));
                        }

                        if (sdrTasks.Count > 0)
                        {
                            var results = await Task.WhenAll(sdrTasks).ConfigureAwait(false);
                            using (var ds = capturedRt.CreateDrawingSession())
                            {
                                ds.Blend = CanvasBlend.Copy;
                                for (int r = 0; r < results.Length; r++)
                                {
                                    var mon = results[r].Mon;
                                    using (var sdrMonRt = results[r].Rt)
                                    {
                                        if (sdrMonRt == null) continue;
                                        var srcRect = new Rect(0, 0, sdrMonRt.SizeInPixels.Width, sdrMonRt.SizeInPixels.Height);
                                        var dstRect = new Rect(mon.SliceOffsetX, mon.SliceOffsetY, mon.Width, mon.Height);
                                        ds.DrawImage(sdrMonRt, dstRect, srcRect, 1.0f, CanvasImageInterpolation.NearestNeighbor);
                                    }
                                }
                            }
                        }
                    }

                    return new CapturedVirtualDesktop(device, capturedRt, topology);
                }
                primaryEx = new InvalidOperationException("WGC CreateForMonitor(IntPtr.Zero) 返回空捕获项。");
            }
            catch (Exception ex)
            {
                primaryEx = ex;
            }

            // 兼容旧版 Windows 10：若 CreateForMonitor(IntPtr.Zero) 不受支持或失败，自动回退为逐屏 HMONITOR 捕获并拼接
            if (topology.Monitors.Count > 0)
            {
                try
                {
                    return await CaptureMonitorsIndividuallyAsync(device, topology, timeoutMs).ConfigureAwait(false);
                }
                catch (Exception fallbackEx)
                {
                    throw new AggregateException("WGC 全虚拟桌面捕获与逐屏兜底捕获均失败。", primaryEx, fallbackEx);
                }
            }

            throw primaryEx ?? new InvalidOperationException("WGC 全虚拟桌面捕获失败。");
        }
    }
}

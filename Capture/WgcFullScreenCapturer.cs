using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using System;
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
        /// 懒加载全虚拟桌面 32-bit 浮点线性光文档（仅在取色/保存/剪贴板/导入编辑器时从 GPU 回读一次）
        /// </summary>
        public LoadedImageDocument EnsureFullLinearDocument()
        {
            if (_lazyFullDocument != null)
                return _lazyFullDocument;

            byte[] fp16Bytes = FullVirtualFp16Bitmap.GetPixelBytes();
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
                Device);
            return _lazyFullDocument;
        }

        public void Dispose()
        {
            _lazyFullDocument?.Dispose();
            _lazyFullDocument = null;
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

        [ComImport]
        [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [ComVisible(true)]
        private interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
            IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
        }

        private static GraphicsCaptureItem CreateItemForAllMonitors()
        {
            var interop = (IGraphicsCaptureItemInterop)WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            IntPtr itemPointer = interop.CreateForMonitor(IntPtr.Zero, GraphicsCaptureItemGuid);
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

        public static async Task<CapturedVirtualDesktop> CaptureAllMonitorsAsync(CanvasDevice sharedDevice = null, int timeoutMs = 4000)
        {
            var device = sharedDevice ?? CanvasDevice.GetSharedDevice();
            var topology = DisplayMonitorTopology.CaptureCurrent();

            var item = CreateItemForAllMonitors();
            if (item == null)
            {
                throw new InvalidOperationException("WGC CreateForMonitor(IntPtr.Zero) 返回空捕获项。");
            }

            var size = item.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                throw new InvalidOperationException($"WGC 返回无效全屏尺寸: {size.Width}x{size.Height}");
            }

            var tcs = new TaskCompletionSource<CanvasRenderTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
            int handled = 0;

            using (var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.R16G16B16A16Float,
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
                                int w = (int)srcBmp.SizeInPixels.Width;
                                int h = (int)srcBmp.SizeInPixels.Height;
                                var fullRt = new CanvasRenderTarget(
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
                    throw new TimeoutException($"WGC 全虚拟桌面首帧捕获超时（>{timeoutMs} ms）。");
                }

                var capturedRt = await tcs.Task.ConfigureAwait(false);
                return new CapturedVirtualDesktop(device, capturedRt, topology);
            }
        }
    }
}

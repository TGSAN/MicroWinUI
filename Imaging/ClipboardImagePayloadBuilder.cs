using Microsoft.Graphics.Canvas;
using MicroWinUI.Rendering;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// 纯内存多格式剪贴板图像载荷（可被 SelfTest 直接引用测试）
    /// </summary>
    public sealed class ClipboardImagePayloads
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public bool IsHdr { get; set; }
        public byte[] SdrBgraPixels { get; set; }
        public byte[] PngBytes { get; set; }
        public byte[] JpegBytes { get; set; }
    }

    /// <summary>
    /// 负责构建纯内存多格式剪贴板图像载荷：
    /// - 始终包含 8-bit SDR BGRA 像素（用于 CF_DIB / Bitmap 兜底兼容）；
    /// - HDR 图像始终编码 Ultra HDR PNG（GainMap）；SDR 图像编码标准带 Alpha PNG；
    /// - 可选附带纯内存 Ultra HDR JPEG（JFIF / image/jpeg）。
    /// </summary>
    public static class ClipboardImagePayloadBuilder
    {
        public static async Task<ClipboardImagePayloads> BuildAsync(
            LoadedImageDocument document,
            IReadOnlyList<InkStroke> strokes,
            IReadOnlyList<long> strokeZOrders,
            IReadOnlyList<VectorAnnotation> annotations,
            double inkLogicalWidth,
            double inkLogicalHeight,
            DisplayColorState displayState,
            CanvasDevice device,
            bool includeUltraHdrJpeg)
        {
            if (document == null)
                throw new ArgumentNullException(nameof(document));

            bool isHdr = document.ColorInfo?.IsHdr ?? false;
            int w = document.PixelWidth;
            int h = document.PixelHeight;
            bool hasEdits = LayerOrderHelper.BuildBatches(strokes, strokeZOrders, annotations).Count > 0;

            float[] sdrLinear;
            float[] hdrLinear = null;

            if (isHdr)
            {
                if (hasEdits)
                {
                    sdrLinear = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(
                        document,
                        strokes,
                        inkLogicalWidth,
                        inkLogicalHeight,
                        device,
                        annotations,
                        displayState,
                        strokeZOrders);

                    hdrLinear = ImageEditorPipeline.CompositeInkToLinearRgba(
                        document,
                        strokes,
                        inkLogicalWidth,
                        inkLogicalHeight,
                        displayState,
                        device,
                        annotations,
                        strokeZOrders);
                }
                else
                {
                    hdrLinear = document.WorkingLinearRgba;
                    sdrLinear = await Task.Run(() =>
                        ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(document, document.SdrLayerSettings, displayState))
                        .ConfigureAwait(false);
                }
            }
            else
            {
                sdrLinear = hasEdits
                    ? ImageEditorPipeline.CompositeInkToLinearRgba(
                        document,
                        strokes,
                        inkLogicalWidth,
                        inkLogicalHeight,
                        displayState,
                        device,
                        annotations,
                        strokeZOrders)
                    : document.WorkingLinearRgba;
            }

            if (isHdr)
            {
                // 与生成 sdrLinear 使用完全一致的参考白点，防止非 203 nits 的 HDR 屏（如 160 nits）反算出负增益导致纯白变灰
                double refWhiteNits = ImageEditorPipeline.ResolveSdrReferenceWhiteNits(document.SdrLayerSettings, displayState);

                // 仅计算一次 Gain Map，然后并发执行 SDR BGRA 转换、Ultra HDR PNG 与可选 Ultra HDR JPEG 编码
                var gmResult = await Task.Run(() => GainMapHelper.BuildSdrAndGainMap(
                    hdrLinear, w, h, document.ColorInfo, device, sdrLinear, refWhiteNits)).ConfigureAwait(false);

                var bgraTask = Task.Run(() => ConvertLinearToSdrBgra(sdrLinear, w, h));
                var pngTask = Task.Run(() => PngMetadataCodec.EncodeAsync(
                    hdrLinear,
                    w,
                    h,
                    document.ColorInfo,
                    document.DpiX,
                    document.DpiY,
                    document.ExifBytes,
                    device,
                    forceUltraHdr: true,
                    explicitSdrBaseLinearRgba: sdrLinear,
                    precomputedGainMap: gmResult,
                    sdrReferenceWhiteNits: refWhiteNits));

                Task<byte[]> jpgTask = includeUltraHdrJpeg
                    ? Task.Run(() => UltraHdrJpegCodec.EncodeAsync(
                        hdrLinear,
                        w,
                        h,
                        document.ColorInfo,
                        document.DpiX,
                        document.DpiY,
                        document.ExifBytes,
                        device,
                        forceUltraHdr: true,
                        explicitSdrBaseLinearRgba: sdrLinear,
                        precomputedGainMap: gmResult,
                        sdrReferenceWhiteNits: refWhiteNits))
                    : null;

                if (jpgTask != null)
                {
                    await Task.WhenAll(bgraTask, pngTask, jpgTask).ConfigureAwait(false);
                }
                else
                {
                    await Task.WhenAll(bgraTask, pngTask).ConfigureAwait(false);
                }

                return new ClipboardImagePayloads
                {
                    Width = w,
                    Height = h,
                    IsHdr = true,
                    SdrBgraPixels = bgraTask.Result,
                    PngBytes = pngTask.Result,
                    JpegBytes = jpgTask?.Result
                };
            }
            else
            {
                var bgraTask = Task.Run(() => ConvertLinearToSdrBgra(sdrLinear, w, h));
                var pngTask = Task.Run(() => PngMetadataCodec.EncodeAsync(
                    sdrLinear,
                    w,
                    h,
                    document.ColorInfo,
                    document.DpiX,
                    document.DpiY,
                    document.ExifBytes,
                    device,
                    forceUltraHdr: false));
                await Task.WhenAll(bgraTask, pngTask).ConfigureAwait(false);

                return new ClipboardImagePayloads
                {
                    Width = w,
                    Height = h,
                    IsHdr = false,
                    SdrBgraPixels = bgraTask.Result,
                    PngBytes = pngTask.Result,
                    JpegBytes = null
                };
            }
        }

        public static byte[] ConvertLinearToSdrBgra(float[] sdrLinear, int width, int height)
        {
            int pixelCount = width * height;
            byte[] bgra = new byte[pixelCount * 4];

            void ConvertRow(int row)
            {
                int start = row * width * 4;
                int end = start + width * 4;
                for (int i = start; i < end; i += 4)
                {
                    int r = (int)(ColorMath.LinearToSrgbFast(ColorMath.Clamp01(sdrLinear[i])) * 255.0 + 0.5);
                    int g = (int)(ColorMath.LinearToSrgbFast(ColorMath.Clamp01(sdrLinear[i + 1])) * 255.0 + 0.5);
                    int b = (int)(ColorMath.LinearToSrgbFast(ColorMath.Clamp01(sdrLinear[i + 2])) * 255.0 + 0.5);
                    int a = (int)(ColorMath.Clamp01(sdrLinear[i + 3]) * 255.0 + 0.5);
                    bgra[i] = (byte)(b <= 0 ? 0 : (b >= 255 ? 255 : b));
                    bgra[i + 1] = (byte)(g <= 0 ? 0 : (g >= 255 ? 255 : g));
                    bgra[i + 2] = (byte)(r <= 0 ? 0 : (r >= 255 ? 255 : r));
                    bgra[i + 3] = (byte)(a <= 0 ? 0 : (a >= 255 ? 255 : a));
                }
            }

            if (pixelCount >= 65536)
            {
                Parallel.For(0, height, ConvertRow);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    ConvertRow(row);
                }
            }
            return bgra;
        }
    }
}

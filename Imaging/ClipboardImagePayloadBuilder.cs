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

            float[] sdrLinear;
            float[] hdrLinear = null;

            if (isHdr)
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
                sdrLinear = ImageEditorPipeline.CompositeInkToLinearRgba(
                    document,
                    strokes,
                    inkLogicalWidth,
                    inkLogicalHeight,
                    displayState,
                    device,
                    annotations,
                    strokeZOrders);
            }

            byte[] bgra = ConvertLinearToSdrBgra(sdrLinear, w, h);

            byte[] pngBytes;
            byte[] jpegBytes = null;

            if (isHdr)
            {
                pngBytes = await ImageCodecService.EncodeToBytesAsync(
                    hdrLinear,
                    w,
                    h,
                    document.ColorInfo,
                    ImageFileFormat.UltraHdrPng,
                    document.DpiX,
                    document.DpiY,
                    document.ExifBytes,
                    device,
                    jxlLossless: true,
                    explicitSdrBaseLinearRgba: sdrLinear);

                if (includeUltraHdrJpeg)
                {
                    jpegBytes = await ImageCodecService.EncodeToBytesAsync(
                        hdrLinear,
                        w,
                        h,
                        document.ColorInfo,
                        ImageFileFormat.UltraHdrJpeg,
                        document.DpiX,
                        document.DpiY,
                        document.ExifBytes,
                        device,
                        jxlLossless: true,
                        explicitSdrBaseLinearRgba: sdrLinear);
                }
            }
            else
            {
                pngBytes = await ImageCodecService.EncodeToBytesAsync(
                    sdrLinear,
                    w,
                    h,
                    document.ColorInfo,
                    ImageFileFormat.Png,
                    document.DpiX,
                    document.DpiY,
                    document.ExifBytes,
                    device,
                    jxlLossless: true);
            }

            return new ClipboardImagePayloads
            {
                Width = w,
                Height = h,
                IsHdr = isHdr,
                SdrBgraPixels = bgra,
                PngBytes = pngBytes,
                JpegBytes = jpegBytes
            };
        }

        public static byte[] ConvertLinearToSdrBgra(float[] sdrLinear, int width, int height)
        {
            byte[] bgra = new byte[width * height * 4];
            for (int i = 0; i < width * height * 4; i += 4)
            {
                byte r = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.LinearToSrgb(ColorMath.Clamp01(sdrLinear[i])) * 255.0)));
                byte g = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.LinearToSrgb(ColorMath.Clamp01(sdrLinear[i + 1])) * 255.0)));
                byte b = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.LinearToSrgb(ColorMath.Clamp01(sdrLinear[i + 2])) * 255.0)));
                byte a = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.Clamp01(sdrLinear[i + 3]) * 255.0)));
                bgra[i] = b;
                bgra[i + 1] = g;
                bgra[i + 2] = r;
                bgra[i + 3] = a;
            }
            return bgra;
        }
    }
}

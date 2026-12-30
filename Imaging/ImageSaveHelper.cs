using Microsoft.Graphics.Canvas;
using MicroWinUI.Rendering;
using MicroWinUI.Settings;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// 共享保存对话框与剪贴板图像导出助手（独立编辑器与跨屏截图编辑器共用）
    /// </summary>
    public static class ImageSaveHelper
    {
        public sealed class SaveResult
        {
            public bool Saved { get; set; }
            public string FilePath { get; set; }
            public ImageFileFormat TargetFormat { get; set; }
        }

        public static async Task<SaveResult> SaveDocumentInteractiveAsync(
            IWin32Window owner,
            LoadedImageDocument document,
            IReadOnlyList<InkStroke> strokes,
            IReadOnlyList<long> strokeZOrders,
            IReadOnlyList<VectorAnnotation> annotations,
            double inkLogicalWidth,
            double inkLogicalHeight,
            DisplayColorState displayState,
            CanvasDevice device,
            string suggestedBaseName = null)
        {
            if (document == null)
                return new SaveResult { Saved = false };

            var options = ImageCodecService.BuildSaveFormatOptions(document.OriginalFormat, document.ColorInfo.IsHdr);
            string suggestedBase = !string.IsNullOrEmpty(suggestedBaseName)
                ? suggestedBaseName
                : (!string.IsNullOrEmpty(document.SourceFilePath)
                    ? Path.GetFileNameWithoutExtension(document.SourceFilePath) + "_edited"
                    : "EditedImage");

            string initialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (!string.IsNullOrEmpty(document.SourceFilePath))
            {
                string srcDir = Path.GetDirectoryName(document.SourceFilePath);
                if (!string.IsNullOrEmpty(srcDir) && Directory.Exists(srcDir))
                {
                    initialDir = srcDir;
                }
            }

            string savePath;
            int filterIndex;
            using (var dialog = new SaveFileDialog())
            {
                dialog.Title = "保存图像";
                dialog.Filter = ImageCodecService.BuildSaveDialogFilter(options);
                dialog.FilterIndex = 1;
                dialog.AddExtension = true;
                dialog.OverwritePrompt = true;
                dialog.FileName = suggestedBase;
                dialog.InitialDirectory = initialDir;

                if (dialog.ShowDialog(owner) != DialogResult.OK)
                    return new SaveResult { Saved = false };

                savePath = dialog.FileName;
                filterIndex = dialog.FilterIndex;
            }

            ImageFileFormat targetFormat = ImageCodecService.ResolveSelectedSaveFormat(
                options, filterIndex, savePath, document.OriginalFormat);

            float[] composited = ImageEditorPipeline.CompositeInkToLinearRgba(
                document,
                strokes,
                inkLogicalWidth,
                inkLogicalHeight,
                displayState,
                device,
                annotations,
                strokeZOrders);

            float[] explicitSdrBase = null;
            if (targetFormat == ImageFileFormat.UltraHdrJpeg ||
                (targetFormat == ImageFileFormat.Jpeg && document.ColorInfo.IsHdr) ||
                targetFormat == ImageFileFormat.UltraHdrPng)
            {
                explicitSdrBase = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(
                    document,
                    strokes,
                    inkLogicalWidth,
                    inkLogicalHeight,
                    device,
                    annotations,
                    displayState,
                    strokeZOrders);
            }

            double refWhiteNits = ImageEditorPipeline.ResolveSdrReferenceWhiteNits(document.SdrLayerSettings, displayState);

            await ImageCodecService.SaveToPathAsync(
                savePath,
                composited,
                document.PixelWidth,
                document.PixelHeight,
                document.ColorInfo,
                targetFormat,
                document.DpiX,
                document.DpiY,
                document.ExifBytes,
                device,
                jxlLossless: true,
                explicitSdrBaseLinearRgba: explicitSdrBase,
                sdrReferenceWhiteNits: refWhiteNits);

            return new SaveResult
            {
                Saved = true,
                FilePath = savePath,
                TargetFormat = targetFormat
            };
        }

        /// <summary>
        /// 将合成后的图像以纯内存多格式写入系统剪贴板：
        /// - 始终写入 8-bit SDR Bitmap（兜底兼容）与 "PNG"（HDR 图为 Ultra HDR PNG，SDR 图为带 Alpha PNG）；
        /// - 开启设置或指定 override 时，对 HDR 图像额外写入纯内存 Ultra HDR JPEG（"JFIF" 与 "image/jpeg"）。
        /// </summary>
        public static async Task<bool> CopyDocumentToClipboardAsync(
            LoadedImageDocument document,
            IReadOnlyList<InkStroke> strokes,
            IReadOnlyList<long> strokeZOrders,
            IReadOnlyList<VectorAnnotation> annotations,
            double inkLogicalWidth,
            double inkLogicalHeight,
            DisplayColorState displayState,
            CanvasDevice device,
            bool? includeUltraHdrJpegOverride = null)
        {
            if (document == null) return false;

            bool includeJpeg = includeUltraHdrJpegOverride ??
                               AppSettingsStore.Instance.GetSettingsSnapshot().ClipboardIncludeUltraHdrJpeg;

            var payloads = await ClipboardImagePayloadBuilder.BuildAsync(
                document,
                strokes,
                strokeZOrders,
                annotations,
                inkLogicalWidth,
                inkLogicalHeight,
                displayState,
                device,
                includeUltraHdrJpeg: includeJpeg);

            return SetClipboardFromPayloads(payloads);
        }

        public static bool SetClipboardFromPayloads(ClipboardImagePayloads payloads)
        {
            if (payloads == null || payloads.SdrBgraPixels == null || payloads.Width <= 0 || payloads.Height <= 0)
                return false;

            int w = payloads.Width;
            int h = payloads.Height;
            byte[] bgra = payloads.SdrBgraPixels;

            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                var rect = new Rectangle(0, 0, w, h);
                var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    if (data.Stride == w * 4)
                    {
                        Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
                    }
                    else
                    {
                        for (int row = 0; row < h; row++)
                        {
                            Marshal.Copy(bgra, row * w * 4, IntPtr.Add(data.Scan0, row * data.Stride), w * 4);
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }

                MemoryStream pngStream = null;
                MemoryStream jfifStream = null;
                MemoryStream jpegMimeStream = null;
                try
                {
                    if (payloads.PngBytes != null && payloads.PngBytes.Length > 0)
                    {
                        pngStream = new MemoryStream(payloads.PngBytes, writable: false);
                    }
                    else
                    {
                        pngStream = new MemoryStream();
                        bmp.Save(pngStream, ImageFormat.Png);
                        pngStream.Position = 0;
                    }

                    if (payloads.JpegBytes != null && payloads.JpegBytes.Length > 0)
                    {
                        jfifStream = new MemoryStream(payloads.JpegBytes, writable: false);
                        jpegMimeStream = new MemoryStream(payloads.JpegBytes, writable: false);
                    }

                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            pngStream.Position = 0;
                            if (jfifStream != null) jfifStream.Position = 0;
                            if (jpegMimeStream != null) jpegMimeStream.Position = 0;

                            var dataObj = new DataObject();
                            dataObj.SetImage(bmp);
                            dataObj.SetData("PNG", false, pngStream);
                            if (jfifStream != null)
                            {
                                dataObj.SetData("JFIF", false, jfifStream);
                                dataObj.SetData("image/jpeg", false, jpegMimeStream);
                            }
                            Clipboard.SetDataObject(dataObj, true);
                            return true;
                        }
                        catch
                        {
                            System.Threading.Thread.Sleep(20);
                        }
                    }
                }
                finally
                {
                    pngStream?.Dispose();
                    jfifStream?.Dispose();
                    jpegMimeStream?.Dispose();
                }
            }

            return false;
        }

        /// <summary>
        /// 兼容同步调用入口（仅写 8-bit SDR Bitmap + 标准 PNG；推荐优先使用 CopyDocumentToClipboardAsync）。
        /// </summary>
        public static bool CopyDocumentToClipboard(
            LoadedImageDocument document,
            IReadOnlyList<InkStroke> strokes,
            IReadOnlyList<long> strokeZOrders,
            IReadOnlyList<VectorAnnotation> annotations,
            double inkLogicalWidth,
            double inkLogicalHeight,
            DisplayColorState displayState,
            CanvasDevice device)
        {
            if (document == null) return false;

            float[] sdrLinear = document.ColorInfo.IsHdr
                ? ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(
                    document, strokes, inkLogicalWidth, inkLogicalHeight, device, annotations, displayState, strokeZOrders)
                : ImageEditorPipeline.CompositeInkToLinearRgba(
                    document, strokes, inkLogicalWidth, inkLogicalHeight, displayState, device, annotations, strokeZOrders);

            var payloads = new ClipboardImagePayloads
            {
                Width = document.PixelWidth,
                Height = document.PixelHeight,
                IsHdr = document.ColorInfo.IsHdr,
                SdrBgraPixels = ClipboardImagePayloadBuilder.ConvertLinearToSdrBgra(sdrLinear, document.PixelWidth, document.PixelHeight)
            };
            return SetClipboardFromPayloads(payloads);
        }
    }
}

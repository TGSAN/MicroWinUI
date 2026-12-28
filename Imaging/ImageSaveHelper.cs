using Microsoft.Graphics.Canvas;
using MicroWinUI.Rendering;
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
                explicitSdrBaseLinearRgba: explicitSdrBase);

            return new SaveResult
            {
                Saved = true,
                FilePath = savePath,
                TargetFormat = targetFormat
            };
        }

        /// <summary>
        /// 将合成后的 32-bit 浮点线性图像按 HDR/SDR 目标语义精确写入系统剪贴板（同时写入标准 Bitmap 与带 Alpha 的 PNG 格式）。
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

            float[] sdrLinear;
            if (document.ColorInfo.IsHdr)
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

            int w = document.PixelWidth;
            int h = document.PixelHeight;
            byte[] bgra = new byte[w * h * 4];
            for (int i = 0; i < w * h * 4; i += 4)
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

                using (var pngStream = new MemoryStream())
                {
                    bmp.Save(pngStream, ImageFormat.Png);
                    pngStream.Position = 0;

                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            var dataObj = new DataObject();
                            dataObj.SetImage(bmp);
                            dataObj.SetData("PNG", false, pngStream);
                            Clipboard.SetDataObject(dataObj, true);
                            return true;
                        }
                        catch
                        {
                            System.Threading.Thread.Sleep(20);
                        }
                    }
                }
            }

            return false;
        }
    }
}

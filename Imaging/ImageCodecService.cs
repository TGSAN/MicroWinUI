using Microsoft.Graphics.Canvas;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// 统一图像编解码调度服务：按文件头魔数自动识别格式并保真读写
    /// </summary>
    public static class ImageCodecService
    {
        public static ImageFileFormat DetectFormat(byte[] data, string fileNameOrPath = null)
        {
            if (PngMetadataCodec.IsPng(data)) return ImageFileFormat.Png;
            if (JxrMetadataCodec.IsJxr(data)) return ImageFileFormat.Jxr;
            if (UltraHdrJpegCodec.IsJpeg(data)) return ImageFileFormat.Jpeg;
            if (JxlCodec.IsJxl(data)) return ImageFileFormat.Jxl;

            if (!string.IsNullOrEmpty(fileNameOrPath))
            {
                string ext = Path.GetExtension(fileNameOrPath).ToLowerInvariant();
                return ext switch
                {
                    ".png" => ImageFileFormat.Png,
                    ".jxr" => ImageFileFormat.Jxr,
                    ".wdp" => ImageFileFormat.Jxr,
                    ".hdp" => ImageFileFormat.Jxr,
                    ".jpg" => ImageFileFormat.Jpeg,
                    ".jpeg" => ImageFileFormat.Jpeg,
                    ".jxl" => ImageFileFormat.Jxl,
                    _ => ImageFileFormat.Unknown
                };
            }

            return ImageFileFormat.Unknown;
        }

        public static async Task<LoadedImageDocument> LoadFromFileAsync(StorageFile file, CanvasDevice device)
        {
            byte[] bytes;
            using (var stream = await file.OpenReadAsync())
            {
                bytes = new byte[stream.Size];
                using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                {
                    await reader.LoadAsync((uint)stream.Size);
                    reader.ReadBytes(bytes);
                }
            }

            var doc = await LoadFromBytesAsync(bytes, device, file.Name);
            doc.SourceFilePath = file.Path;
            return doc;
        }

        public static async Task<LoadedImageDocument> LoadFromPathAsync(string path, CanvasDevice device)
        {
            byte[] bytes = File.ReadAllBytes(path);
            var doc = await LoadFromBytesAsync(bytes, device, path);
            doc.SourceFilePath = path;
            return doc;
        }

        public static async Task<LoadedImageDocument> LoadFromBytesAsync(byte[] bytes, CanvasDevice device, string fileNameHint = null)
        {
            var format = DetectFormat(bytes, fileNameHint);
            switch (format)
            {
                case ImageFileFormat.Png:
                    return await PngMetadataCodec.DecodeAsync(bytes, device);
                case ImageFileFormat.Jxr:
                    return await JxrMetadataCodec.DecodeAsync(bytes, device);
                case ImageFileFormat.Jpeg:
                case ImageFileFormat.UltraHdrJpeg:
                    return await UltraHdrJpegCodec.DecodeAsync(bytes, device);
                case ImageFileFormat.Jxl:
                    return await JxlCodec.DecodeAsync(bytes, device);
                default:
                    throw new NotSupportedException($"不支持的图像格式: {fileNameHint ?? "未知"}");
            }
        }

        public static async Task<byte[]> EncodeToBytesAsync(
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo sourceColorInfo,
            ImageFileFormat targetFormat,
            float dpiX,
            float dpiY,
            byte[] exifBytes,
            CanvasDevice device,
            bool jxlLossless = true,
            float[] explicitSdrBaseLinearRgba = null,
            double sdrReferenceWhiteNits = ColorMath.DefaultSdrReferenceWhiteNits)
        {
            switch (targetFormat)
            {
                case ImageFileFormat.Png:
                case ImageFileFormat.UltraHdrPng:
                    return await PngMetadataCodec.EncodeAsync(
                        workingLinearStraightRgba, width, height, sourceColorInfo, dpiX, dpiY, exifBytes, device,
                        forceUltraHdr: targetFormat == ImageFileFormat.UltraHdrPng,
                        explicitSdrBaseLinearRgba: explicitSdrBaseLinearRgba,
                        sdrReferenceWhiteNits: sdrReferenceWhiteNits);

                case ImageFileFormat.Jxr:
                    return await JxrMetadataCodec.EncodeAsync(
                        workingLinearStraightRgba, width, height, sourceColorInfo, device);

                case ImageFileFormat.Jpeg:
                case ImageFileFormat.UltraHdrJpeg:
                    return await UltraHdrJpegCodec.EncodeAsync(
                        workingLinearStraightRgba, width, height, sourceColorInfo, dpiX, dpiY, exifBytes, device,
                        forceUltraHdr: targetFormat == ImageFileFormat.UltraHdrJpeg || (sourceColorInfo?.IsHdr ?? false),
                        explicitSdrBaseLinearRgba: explicitSdrBaseLinearRgba,
                        sdrReferenceWhiteNits: sdrReferenceWhiteNits);

                case ImageFileFormat.Jxl:
                    return await JxlCodec.EncodeAsync(
                        workingLinearStraightRgba, width, height, sourceColorInfo, device,
                        lossless: jxlLossless, distance: jxlLossless ? 0f : 0.5f);

                default:
                    throw new NotSupportedException($"不支持导出格式: {targetFormat}");
            }
        }

        public static async Task SaveToFileAsync(
            StorageFile file,
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo sourceColorInfo,
            ImageFileFormat targetFormat,
            float dpiX,
            float dpiY,
            byte[] exifBytes,
            CanvasDevice device,
            bool jxlLossless = true,
            float[] explicitSdrBaseLinearRgba = null,
            double sdrReferenceWhiteNits = ColorMath.DefaultSdrReferenceWhiteNits)
        {
            byte[] bytes = await EncodeToBytesAsync(
                workingLinearStraightRgba, width, height, sourceColorInfo, targetFormat, dpiX, dpiY, exifBytes, device, jxlLossless, explicitSdrBaseLinearRgba, sdrReferenceWhiteNits);

            using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
            {
                stream.Size = 0;
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                }
            }
        }

        /// <summary>
        /// 保存对话框格式选项定义（支持同一扩展名下区分不同编码，如 cICP HDR PNG 与 Ultra HDR GainMap PNG）
        /// </summary>
        public sealed class SaveFormatOption
        {
            public ImageFileFormat Format { get; }
            public string DisplayName { get; }
            public string FilterPattern { get; }
            public string[] Extensions { get; }

            public SaveFormatOption(ImageFileFormat format, string displayName, string filterPattern, params string[] extensions)
            {
                Format = format;
                DisplayName = displayName;
                FilterPattern = filterPattern;
                Extensions = extensions;
            }
        }

        /// <summary>
        /// 构建保存对话框的格式下拉选项列表（原格式优先排在首位，不重复）
        /// </summary>
        public static List<SaveFormatOption> BuildSaveFormatOptions(ImageFileFormat originalFormat, bool isHdr)
        {
            var catalog = isHdr
                ? new[]
                {
                    new SaveFormatOption(ImageFileFormat.Png, "PNG (HDR cICP 16-bit)", "*.png", ".png"),
                    new SaveFormatOption(ImageFileFormat.UltraHdrPng, "Ultra HDR PNG (GainMap / SDR 层)", "*.png", ".png"),
                    new SaveFormatOption(ImageFileFormat.UltraHdrJpeg, "Ultra HDR JPEG (GainMap)", "*.jpg;*.jpeg", ".jpg", ".jpeg"),
                    new SaveFormatOption(ImageFileFormat.Jxr, "JPEG XR (HDR)", "*.jxr", ".jxr"),
                    new SaveFormatOption(ImageFileFormat.Jxl, "JPEG XL (HDR)", "*.jxl", ".jxl")
                }
                : new[]
                {
                    new SaveFormatOption(ImageFileFormat.Png, "PNG", "*.png", ".png"),
                    new SaveFormatOption(ImageFileFormat.Jpeg, "JPEG", "*.jpg;*.jpeg", ".jpg", ".jpeg"),
                    new SaveFormatOption(ImageFileFormat.Jxr, "JPEG XR", "*.jxr", ".jxr"),
                    new SaveFormatOption(ImageFileFormat.Jxl, "JPEG XL", "*.jxl", ".jxl")
                };

            ImageFileFormat preferred = originalFormat;
            if (isHdr)
            {
                if (preferred == ImageFileFormat.Jpeg) preferred = ImageFileFormat.UltraHdrJpeg;
                else if (preferred == ImageFileFormat.Unknown) preferred = ImageFileFormat.Jxr;
            }
            else
            {
                if (preferred == ImageFileFormat.UltraHdrPng) preferred = ImageFileFormat.Png;
                else if (preferred == ImageFileFormat.UltraHdrJpeg) preferred = ImageFileFormat.Jpeg;
                else if (preferred == ImageFileFormat.Unknown) preferred = ImageFileFormat.Png;
            }

            var result = new List<SaveFormatOption>(catalog.Length);
            var first = catalog.FirstOrDefault(o => o.Format == preferred);
            if (first != null) result.Add(first);
            foreach (var opt in catalog)
            {
                if (!result.Contains(opt)) result.Add(opt);
            }
            return result;
        }

        /// <summary>
        /// 将保存格式选项列表拼接为 WinForms SaveFileDialog.Filter 字符串
        /// </summary>
        public static string BuildSaveDialogFilter(IReadOnlyList<SaveFormatOption> options)
        {
            if (options == null || options.Count == 0)
                return "所有文件 (*.*)|*.*";

            return string.Join("|", options.Select(o => $"{o.DisplayName} ({o.FilterPattern})|{o.FilterPattern}"));
        }

        /// <summary>
        /// 根据保存对话框选中的 FilterIndex（1-based）与最终文件路径解析目标格式（支持精确区分两个 .png 选项）
        /// </summary>
        public static ImageFileFormat ResolveSelectedSaveFormat(
            IReadOnlyList<SaveFormatOption> options,
            int filterIndex1Based,
            string filePath,
            ImageFileFormat fallbackFormat)
        {
            string ext = Path.GetExtension(filePath ?? string.Empty).ToLowerInvariant();
            if (options != null && filterIndex1Based >= 1 && filterIndex1Based <= options.Count)
            {
                var chosen = options[filterIndex1Based - 1];
                if (string.IsNullOrEmpty(ext) ||
                    chosen.Extensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
                {
                    return chosen.Format;
                }
            }

            if (options != null && !string.IsNullOrEmpty(ext))
            {
                var matched = options.FirstOrDefault(o =>
                    o.Extensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)));
                if (matched != null) return matched.Format;
            }

            return fallbackFormat;
        }

        public static async Task SaveToPathAsync(
            string filePath,
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo sourceColorInfo,
            ImageFileFormat targetFormat,
            float dpiX,
            float dpiY,
            byte[] exifBytes,
            CanvasDevice device,
            bool jxlLossless = true,
            float[] explicitSdrBaseLinearRgba = null,
            double sdrReferenceWhiteNits = ColorMath.DefaultSdrReferenceWhiteNits)
        {
            byte[] bytes = await EncodeToBytesAsync(
                workingLinearStraightRgba, width, height, sourceColorInfo, targetFormat, dpiX, dpiY, exifBytes, device, jxlLossless, explicitSdrBaseLinearRgba, sdrReferenceWhiteNits);
            File.WriteAllBytes(filePath, bytes);
        }

        public static string GetFormatExtension(ImageFileFormat format)
        {
            return format switch
            {
                ImageFileFormat.Jxr => ".jxr",
                ImageFileFormat.Png => ".png",
                ImageFileFormat.UltraHdrPng => ".png",
                ImageFileFormat.Jpeg => ".jpg",
                ImageFileFormat.UltraHdrJpeg => ".jpg",
                ImageFileFormat.Jxl => ".jxl",
                _ => ".jxr"
            };
        }

        public static string GetFormatDisplayName(ImageFileFormat format)
        {
            return format switch
            {
                ImageFileFormat.Jxr => "JPEG XR",
                ImageFileFormat.Png => "PNG",
                ImageFileFormat.UltraHdrPng => "Ultra HDR PNG",
                ImageFileFormat.Jpeg => "JPEG",
                ImageFileFormat.UltraHdrJpeg => "Ultra HDR JPEG",
                ImageFileFormat.Jxl => "JPEG XL",
                _ => "未知"
            };
        }
    }
}

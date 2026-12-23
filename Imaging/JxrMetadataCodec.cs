using Microsoft.Graphics.Canvas;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Buffer = System.Buffer;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// JPEG XR (.jxr / .wdp) 元数据解析、ICC 注入与 HDR/SDR 编解码器
    /// </summary>
    public static class JxrMetadataCodec
    {
        private const ushort TagPixelFormat = 0xBC01;
        private const ushort TagIccProfile = 0x8773;
        private const ushort TypeUndefined = 7;

        // 常见 WIC JPEG XR 像素格式 GUID 集合
        private static readonly HashSet<Guid> FloatPixelFormats = new HashSet<Guid>
        {
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93a"), // 64bppRGBAHalf
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93b"), // 48bppRGBHalf
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc919"), // 128bppRGBAFloat
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc91a"), // 128bppPRGBAFloat
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc918"), // 96bppRGBFloat
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93e"), // 32bppGrayHalf
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc911"), // 32bppGrayFloat
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc940"), // 64bppRGBFixedPoint
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc941"), // 128bppRGBAFixedPoint
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc942"), // 128bppRGBFixedPoint
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc91d"), // 64bppRGBAFixedPoint
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc91e"), // 64bppRGBFixedPoint -> scRGB
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc943"), // 64bppPRGBAHalf
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc91c"), // 48bppRGBFixedPoint
        };

        private static readonly HashSet<Guid> AlphaPixelFormats = new HashSet<Guid>
        {
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90f"), // 32bppBGRA
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc910"), // 32bppPBGRA
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc916"), // 64bppRGBA
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc917"), // 64bppPRGBA
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93a"), // 64bppRGBAHalf
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc943"), // 64bppPRGBAHalf
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc919"), // 128bppRGBAFloat
            new Guid("6fddc324-4e03-4bfe-b185-3d77768dc91a"), // 128bppPRGBAFloat
        };

        public static bool IsJxr(byte[] data)
        {
            // JPEG XR 文件头: 'I' 'I' 0xBC 0x01
            return data != null && data.Length >= 8 &&
                   data[0] == 0x49 && data[1] == 0x49 &&
                   data[2] == 0xBC && data[3] == 0x01;
        }

        public static void ParseMetadata(byte[] jxrBytes, out Guid? pixelFormatGuid, out byte[] iccProfileBytes)
        {
            pixelFormatGuid = null;
            iccProfileBytes = null;
            if (!IsJxr(jxrBytes)) return;

            uint ifdOffset = ReadLeU32(jxrBytes, 4);
            if (ifdOffset + 2 > jxrBytes.Length) return;

            ushort count = ReadLeU16(jxrBytes, (int)ifdOffset);
            int entryPos = (int)ifdOffset + 2;

            for (int i = 0; i < count && entryPos + 12 <= jxrBytes.Length; i++, entryPos += 12)
            {
                ushort tag = ReadLeU16(jxrBytes, entryPos);
                uint dataCount = ReadLeU32(jxrBytes, entryPos + 4);
                uint valOrOff = ReadLeU32(jxrBytes, entryPos + 8);

                if (tag == TagPixelFormat && dataCount == 16 && valOrOff + 16 <= jxrBytes.Length)
                {
                    byte[] gBytes = new byte[16];
                    Buffer.BlockCopy(jxrBytes, (int)valOrOff, gBytes, 0, 16);
                    pixelFormatGuid = new Guid(gBytes);
                }
                else if (tag == TagIccProfile && dataCount > 0 && valOrOff + dataCount <= jxrBytes.Length)
                {
                    iccProfileBytes = new byte[dataCount];
                    Buffer.BlockCopy(jxrBytes, (int)valOrOff, iccProfileBytes, 0, (int)dataCount);
                }
            }
        }

        /// <summary>
        /// 将 ICC Profile (tag 0x8773) 安全注入 JPEG XR 的 IFD0。
        /// 策略：在文件末尾追加新的 IFD0 和 ICC 数据，仅修改文件头偏移 4..7 的 IFD0 指针，
        /// 绝对不移动任何已有图像流数据，确保所有内部 WDP offset 100% 有效！
        /// </summary>
        public static byte[] InjectIccProfile(byte[] jxrBytes, byte[] iccBytes)
        {
            if (!IsJxr(jxrBytes) || iccBytes == null || iccBytes.Length == 0)
                return jxrBytes;

            uint oldIfdOffset = ReadLeU32(jxrBytes, 4);
            if (oldIfdOffset + 2 > jxrBytes.Length) return jxrBytes;

            ushort oldCount = ReadLeU16(jxrBytes, (int)oldIfdOffset);
            int entryPos = (int)oldIfdOffset + 2;
            var entries = new List<byte[]>();

            for (int i = 0; i < oldCount && entryPos + 12 <= jxrBytes.Length; i++, entryPos += 12)
            {
                ushort tag = ReadLeU16(jxrBytes, entryPos);
                if (tag == TagIccProfile) continue; // 替换已有 ICC
                byte[] e = new byte[12];
                Buffer.BlockCopy(jxrBytes, entryPos, e, 0, 12);
                entries.Add(e);
            }

            // 计算新 IFD0 位置（偶数对齐）
            int alignedEnd = jxrBytes.Length;
            int pad = (alignedEnd % 2 == 0) ? 0 : 1;
            uint newIfdOffset = (uint)(alignedEnd + pad);
            int newCount = entries.Count + 1;
            uint iccDataOffset = newIfdOffset + 2 + (uint)(newCount * 12) + 4;

            byte[] iccEntry = new byte[12];
            WriteLeU16(iccEntry, 0, TagIccProfile);
            WriteLeU16(iccEntry, 2, TypeUndefined);
            WriteLeU32(iccEntry, 4, (uint)iccBytes.Length);
            WriteLeU32(iccEntry, 8, iccDataOffset);

            // TIFF 规范要求 IFD 条目按 tag 升序排列
            entries.Add(iccEntry);
            entries.Sort((a, b) => ReadLeU16(a, 0).CompareTo(ReadLeU16(b, 0)));

            byte[] result = new byte[iccDataOffset + iccBytes.Length];
            Buffer.BlockCopy(jxrBytes, 0, result, 0, jxrBytes.Length);
            WriteLeU32(result, 4, newIfdOffset);

            int wp = (int)newIfdOffset;
            WriteLeU16(result, wp, (ushort)newCount);
            wp += 2;
            foreach (var e in entries)
            {
                Buffer.BlockCopy(e, 0, result, wp, 12);
                wp += 12;
            }
            WriteLeU32(result, wp, 0); // next IFD = 0
            wp += 4;
            Buffer.BlockCopy(iccBytes, 0, result, wp, iccBytes.Length);

            return result;
        }

        public static async Task<LoadedImageDocument> DecodeAsync(byte[] jxrBytes, CanvasDevice device)
        {
            ParseMetadata(jxrBytes, out Guid? pixelFormatGuid, out byte[] iccBytes);
            ParsedIccProfile parsedIcc = iccBytes != null ? IccProfileParser.Parse(iccBytes) : null;

            bool isFloatByGuid = pixelFormatGuid.HasValue && FloatPixelFormats.Contains(pixelFormatGuid.Value);
            bool hasAlpha = pixelFormatGuid.HasValue && AlphaPixelFormats.Contains(pixelFormatGuid.Value);

            var colorInfo = new ImageColorInfo
            {
                JxrPixelFormatGuid = pixelFormatGuid,
                IccProfileBytes = iccBytes,
                IccProfileDescription = parsedIcc?.Description
            };

            using (var ras = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(jxrBytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                }
                ras.Seek(0);

                // 对浮点/HDR JXR 直接使用 Win2D CanvasBitmap.LoadAsync 保持 FP16 原始值
                // 对 8-bit/16-bit 整数 JXR 使用 UWP BitmapDecoder + DoNotColorManage 避免 WIC 自动色转
                if (isFloatByGuid)
                {
                    using (var bmp = await CanvasBitmap.LoadAsync(device, ras, 96f, CanvasAlphaMode.Premultiplied))
                    {
                        int width = (int)bmp.SizeInPixels.Width;
                        int height = (int)bmp.SizeInPixels.Height;
                        float[] workingLinear;

                        if (bmp.Format == DirectXPixelFormat.R16G16B16A16Float)
                        {
                            byte[] raw = bmp.GetPixelBytes();
                            workingLinear = ColorMath.UnpackFp16PremulToLinearStraight(raw, width, height);
                            colorInfo.BitDepth = 16;
                            colorInfo.IsFloatingPoint = true;
                        }
                        else
                        {
                            // 若硬件/WIC 返回 BGRA8
                            byte[] raw = bmp.GetPixelBytes();
                            workingLinear = UnpackBgra8PremulToSrgbStraight(raw, width, height);
                            colorInfo.BitDepth = 8;
                            colorInfo.IsFloatingPoint = false;
                        }

                        // 若原 JXR 有非 scRGB 的自定义 ICC，先将其转入工作空间 scRGB
                        if (parsedIcc != null && !parsedIcc.IsLikelyLinear)
                        {
                            workingLinear = IccProfileParser.ConvertIccRgbaToWorkingScRgb(workingLinear, width, height, parsedIcc, device);
                            colorInfo.Kind = ColorEncodingKind.IccProfile;
                            colorInfo.IsHdr = parsedIcc.IsLikelyHdr || HasHdrValues(workingLinear);
                        }
                        else
                        {
                            colorInfo.Kind = iccBytes != null && !string.IsNullOrEmpty(parsedIcc?.Description)
                                ? ColorEncodingKind.IccProfile
                                : ColorEncodingKind.ScRgbLinear;
                            colorInfo.IsHdr = true;
                        }

                        colorInfo.LuminanceReference = colorInfo.IsHdr
                            ? LuminanceReference.HdrAbsolute80Nits
                            : LuminanceReference.SdrRelative;

                        return new LoadedImageDocument(ImageFileFormat.Jxr, width, height, workingLinear, colorInfo, device)
                        {
                            HasAlpha = hasAlpha
                        };
                    }
                }
                else
                {
                    ras.Seek(0);
                    var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegXRDecoderId, ras);
                    int width = (int)decoder.PixelWidth;
                    int height = (int)decoder.PixelHeight;
                    float dpiX = decoder.DpiX > 0 ? (float)decoder.DpiX : 96f;
                    float dpiY = decoder.DpiY > 0 ? (float)decoder.DpiY : 96f;

                    var pixelData = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Rgba16,
                        BitmapAlphaMode.Straight,
                        new BitmapTransform(),
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.DoNotColorManage);

                    byte[] raw16 = pixelData.DetachPixelData();
                    int pixelCount = width * height;
                    float[] srcRgba = new float[pixelCount * 4];
                    for (int p = 0; p < pixelCount; p++)
                    {
                        int si = p * 8;
                        int di = p * 4;
                        srcRgba[di] = (raw16[si] | (raw16[si + 1] << 8)) / 65535.0f;
                        srcRgba[di + 1] = (raw16[si + 2] | (raw16[si + 3] << 8)) / 65535.0f;
                        srcRgba[di + 2] = (raw16[si + 4] | (raw16[si + 5] << 8)) / 65535.0f;
                        srcRgba[di + 3] = (raw16[si + 6] | (raw16[si + 7] << 8)) / 65535.0f;
                    }

                    // 判断是否是 8-bit 还是 16-bit
                    bool is16Bit = pixelFormatGuid.HasValue &&
                                   (pixelFormatGuid.Value.ToString().EndsWith("15") ||
                                    pixelFormatGuid.Value.ToString().EndsWith("16") ||
                                    pixelFormatGuid.Value.ToString().EndsWith("17") ||
                                    pixelFormatGuid.Value.ToString().EndsWith("0b"));
                    colorInfo.BitDepth = is16Bit ? 16 : 8;
                    colorInfo.IsFloatingPoint = false;

                    float[] workingLinear;
                    if (parsedIcc != null)
                    {
                        colorInfo.Kind = ColorEncodingKind.IccProfile;
                        colorInfo.IsHdr = parsedIcc.IsLikelyHdr;
                        workingLinear = IccProfileParser.ConvertIccRgbaToWorkingScRgb(srcRgba, width, height, parsedIcc, device);
                    }
                    else
                    {
                        colorInfo.Kind = ColorEncodingKind.Srgb;
                        colorInfo.IsHdr = false;
                        workingLinear = ColorMath.ConvertCicpRgbaToWorkingScRgb(srcRgba, pixelCount, CicpColorSpace.Srgb);
                    }

                    colorInfo.LuminanceReference = colorInfo.IsHdr
                        ? LuminanceReference.HdrAbsolute80Nits
                        : LuminanceReference.SdrRelative;

                    return new LoadedImageDocument(ImageFileFormat.Jxr, width, height, workingLinear, colorInfo, device)
                    {
                        DpiX = dpiX,
                        DpiY = dpiY,
                        HasAlpha = hasAlpha
                    };
                }
            }
        }

        public static async Task<byte[]> EncodeAsync(
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo sourceColorInfo,
            CanvasDevice device)
        {
            var colorInfo = sourceColorInfo ?? new ImageColorInfo();
            int pixelCount = width * height;
            bool saveAsHdr = colorInfo.IsHdr;
            byte[] rawJxr;

            if (saveAsHdr)
            {
                float[] outLinear;
                if (colorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits)
                {
                    outLinear = (float[])workingLinearStraightRgba.Clone();
                }
                else
                {
                    // 相对 HDR（如 Ultra HDR 另存为 JXR）或 SDR：按 BT.2408 203/80 缩放至 scRGB 绝对亮度
                    float scale = (float)(ColorMath.DefaultSdrReferenceWhiteNits / ColorMath.ScRgbWhiteNits);
                    outLinear = new float[pixelCount * 4];
                    for (int i = 0; i < pixelCount * 4; i += 4)
                    {
                        outLinear[i] = workingLinearStraightRgba[i] * scale;
                        outLinear[i + 1] = workingLinearStraightRgba[i + 1] * scale;
                        outLinear[i + 2] = workingLinearStraightRgba[i + 2] * scale;
                        outLinear[i + 3] = workingLinearStraightRgba[i + 3];
                    }
                }

                // 若原图有自定义非 scRGB 的 HDR ICC，则保持原色彩空间编码；
                // 若源 ICC 是 SDR ICC（例如 Ultra HDR JPEG 的 Display P3 主图 ICC），保存到 HDR JXR 时必须输出标准 scRGB Linear，
                // 绝不能把 SDR ICC 注入 HDR FP16 JXR，否则会导致颜色与亮度严重错乱！
                bool preserveHdrIcc = false;
                if (colorInfo.Kind == ColorEncodingKind.IccProfile && colorInfo.IccProfileBytes != null && colorInfo.GainMap == null)
                {
                    var parsed = IccProfileParser.Parse(colorInfo.IccProfileBytes);
                    if (parsed != null && parsed.IsLikelyHdr)
                    {
                        preserveHdrIcc = true;
                        if (!parsed.IsLikelyLinear)
                        {
                            outLinear = IccProfileParser.ConvertWorkingScRgbToIccRgba(
                                outLinear, width, height, parsed, LuminanceReference.HdrAbsolute80Nits, device, clampOutput: false);
                        }
                    }
                }

                byte[] fp16Premul = ColorMath.PackLinearStraightToFp16Premul(outLinear, width, height);
                using (var bmp = CanvasBitmap.CreateFromBytes(
                    device, fp16Premul, width, height,
                    DirectXPixelFormat.R16G16B16A16Float, 96f, CanvasAlphaMode.Premultiplied))
                using (var rt = new CanvasRenderTarget(
                    device, width, height, 96f,
                    DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
                using (var ras = new InMemoryRandomAccessStream())
                {
                    using (var ds = rt.CreateDrawingSession())
                    {
                        ds.Clear(Windows.UI.Colors.Transparent);
                        ds.DrawImage(bmp);
                    }
                    await rt.SaveAsync(ras, CanvasBitmapFileFormat.JpegXR, 1.0f);
                    rawJxr = await ReadStreamBytesAsync(ras);
                }

                if (preserveHdrIcc)
                {
                    rawJxr = InjectIccProfile(rawJxr, colorInfo.IccProfileBytes);
                }
                return rawJxr;
            }
            else
            {
                // SDR JXR：逆转换到原 ICC（若有）或 sRGB，使用 BGRA8/RGBA16 编码
                float[] encodedRgba;
                if (colorInfo.Kind == ColorEncodingKind.IccProfile && colorInfo.IccProfileBytes != null)
                {
                    var parsed = IccProfileParser.Parse(colorInfo.IccProfileBytes);
                    encodedRgba = IccProfileParser.ConvertWorkingScRgbToIccRgba(
                        workingLinearStraightRgba, width, height, parsed, colorInfo.LuminanceReference, device, clampOutput: true);
                }
                else
                {
                    encodedRgba = ColorMath.ConvertWorkingScRgbToCicpRgba(
                        workingLinearStraightRgba, pixelCount, CicpColorSpace.Srgb, colorInfo.LuminanceReference, clampOutput: true);
                }

                byte[] bgra8 = new byte[pixelCount * 4];
                for (int p = 0; p < pixelCount; p++)
                {
                    int i = p * 4;
                    bgra8[i] = (byte)Math.Max(0, Math.Min(255, Math.Round(encodedRgba[i + 2] * 255.0f)));
                    bgra8[i + 1] = (byte)Math.Max(0, Math.Min(255, Math.Round(encodedRgba[i + 1] * 255.0f)));
                    bgra8[i + 2] = (byte)Math.Max(0, Math.Min(255, Math.Round(encodedRgba[i] * 255.0f)));
                    bgra8[i + 3] = (byte)Math.Max(0, Math.Min(255, Math.Round(encodedRgba[i + 3] * 255.0f)));
                }

                using (var ras = new InMemoryRandomAccessStream())
                {
                    var props = new BitmapPropertySet
                    {
                        { "Lossless", new BitmapTypedValue(true, Windows.Foundation.PropertyType.Boolean) }
                    };
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegXREncoderId, ras, props);
                    encoder.SetPixelData(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Straight,
                        (uint)width,
                        (uint)height,
                        96f,
                        96f,
                        bgra8);
                    await encoder.FlushAsync();
                    rawJxr = await ReadStreamBytesAsync(ras);
                }
            }

            if (colorInfo.IccProfileBytes != null && colorInfo.IccProfileBytes.Length >= 128)
            {
                rawJxr = InjectIccProfile(rawJxr, colorInfo.IccProfileBytes);
            }

            return rawJxr;
        }

        private static bool HasHdrValues(float[] linearRgba)
        {
            for (int i = 0; i < linearRgba.Length; i += 4)
            {
                if (linearRgba[i] > 1.05f || linearRgba[i + 1] > 1.05f || linearRgba[i + 2] > 1.05f)
                    return true;
            }
            return false;
        }

        private static float[] UnpackBgra8PremulToSrgbStraight(byte[] bgra, int width, int height)
        {
            int pixelCount = width * height;
            float[] dst = new float[pixelCount * 4];
            for (int p = 0; p < pixelCount; p++)
            {
                int i = p * 4;
                float a = bgra[i + 3] / 255.0f;
                float r = bgra[i + 2] / 255.0f;
                float g = bgra[i + 1] / 255.0f;
                float b = bgra[i] / 255.0f;
                if (a > 1e-6f && a < 1.0f)
                {
                    r /= a; g /= a; b /= a;
                }
                dst[i] = r;
                dst[i + 1] = g;
                dst[i + 2] = b;
                dst[i + 3] = a;
            }
            return dst;
        }

        private static async Task<byte[]> ReadStreamBytesAsync(IRandomAccessStream ras)
        {
            ras.Seek(0);
            byte[] buf = new byte[ras.Size];
            using (var reader = new DataReader(ras.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)ras.Size);
                reader.ReadBytes(buf);
            }
            return buf;
        }

        private static ushort ReadLeU16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
        private static uint ReadLeU32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        private static void WriteLeU16(byte[] b, int o, ushort v) { b[o] = (byte)(v & 0xFF); b[o + 1] = (byte)(v >> 8); }
        private static void WriteLeU32(byte[] b, int o, uint v) { b[o] = (byte)(v & 0xFF); b[o + 1] = (byte)((v >> 8) & 0xFF); b[o + 2] = (byte)((v >> 16) & 0xFF); b[o + 3] = (byte)((v >> 24) & 0xFF); }
    }
}

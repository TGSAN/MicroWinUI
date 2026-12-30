using Microsoft.Graphics.Canvas;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Buffer = System.Buffer;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// PNG 元数据块与 HDR/广色域/SDR 编解码器（支持 W3C PNG 3rd Edition: cICP / mDCV / cLLI + iCCP / sRGB / gAMA / cHRM / pHYs / eXIf）
    /// </summary>
    public static class PngMetadataCodec
    {
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private static readonly HashSet<string> ColorChunks = new HashSet<string>(StringComparer.Ordinal)
        {
            "cICP", "iCCP", "sRGB", "gAMA", "cHRM", "mDCV", "cLLI", "pHYs", "eXIf",
            "gmAP", "gdAT", "gMAP", "gDAT"
        };

        private static readonly uint[] CrcTable = BuildCrcTable();

        public sealed class PngChunk
        {
            public string Type;
            public byte[] Data;
        }

        public static bool IsPng(byte[] data)
        {
            if (data == null || data.Length < 8) return false;
            for (int i = 0; i < 8; i++)
                if (data[i] != PngSignature[i]) return false;
            return true;
        }

        public static List<PngChunk> ReadChunks(byte[] pngBytes)
        {
            if (!IsPng(pngBytes))
                throw new InvalidDataException("无效的 PNG 文件签名");

            var list = new List<PngChunk>();
            int pos = 8;
            while (pos + 12 <= pngBytes.Length)
            {
                uint len = ReadBeU32(pngBytes, pos);
                string type = Encoding.ASCII.GetString(pngBytes, pos + 4, 4);
                pos += 8;
                if (pos + len + 4 > pngBytes.Length) break;
                byte[] data = new byte[len];
                if (len > 0) Buffer.BlockCopy(pngBytes, pos, data, 0, (int)len);
                pos += (int)len + 4; // 跳过 CRC
                list.Add(new PngChunk { Type = type, Data = data });
                if (type == "IEND") break;
            }
            return list;
        }

        public static byte[] InjectChunks(
            byte[] pngBytes,
            IEnumerable<PngChunk> chunksToInject,
            bool stripExistingColorChunks = true,
            IEnumerable<PngChunk> trailingChunksAfterIdat = null)
        {
            var originalChunks = ReadChunks(pngBytes);
            using (var ms = new MemoryStream(pngBytes.Length + 4096))
            {
                ms.Write(PngSignature, 0, 8);
                bool injected = false;
                bool trailingInjected = false;

                foreach (var chunk in originalChunks)
                {
                    if (stripExistingColorChunks && ColorChunks.Contains(chunk.Type))
                        continue;

                    if (!injected && (chunk.Type == "PLTE" || chunk.Type == "IDAT"))
                    {
                        if (chunksToInject != null)
                        {
                            foreach (var extra in chunksToInject)
                            {
                                WriteChunk(ms, extra.Type, extra.Data);
                            }
                        }
                        injected = true;
                    }

                    if (!trailingInjected && trailingChunksAfterIdat != null && chunk.Type == "IEND")
                    {
                        foreach (var tail in trailingChunksAfterIdat)
                        {
                            WriteChunk(ms, tail.Type, tail.Data);
                        }
                        trailingInjected = true;
                    }

                    WriteChunk(ms, chunk.Type, chunk.Data);
                }
                return ms.ToArray();
            }
        }

        private static void WriteChunk(Stream stream, string type, byte[] data)
        {
            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            data ??= Array.Empty<byte>();
            byte[] lenBytes = BeU32((uint)data.Length);
            stream.Write(lenBytes, 0, 4);
            stream.Write(typeBytes, 0, 4);
            if (data.Length > 0) stream.Write(data, 0, data.Length);
            uint crc = ComputeCrc(typeBytes, data);
            byte[] crcBytes = BeU32(crc);
            stream.Write(crcBytes, 0, 4);
        }

        public static async Task<LoadedImageDocument> DecodeAsync(byte[] pngBytes, CanvasDevice device)
        {
            var chunks = ReadChunks(pngBytes);
            var colorInfo = new ImageColorInfo();
            int ihdrWidth = 0, ihdrHeight = 0;
            byte ihdrBitDepth = 8;
            byte ihdrColorType = 6;
            float dpiX = 96f, dpiY = 96f;
            byte[] exifBytes = null;
            byte[] outerGmapBytes = null;
            byte[] gmPngBytes = null;

            bool hasCicp = false, hasIccp = false, hasSrgb = false, hasGama = false, hasChrm = false;

            using (var gdatStream = new MemoryStream())
            {
                foreach (var c in chunks)
                {
                    switch (c.Type)
                    {
                        case "IHDR":
                            if (c.Data.Length >= 13)
                            {
                                ihdrWidth = (int)ReadBeU32(c.Data, 0);
                                ihdrHeight = (int)ReadBeU32(c.Data, 4);
                                ihdrBitDepth = c.Data[8];
                                ihdrColorType = c.Data[9];
                            }
                            break;
                        case "cICP":
                            if (c.Data.Length == 4)
                            {
                                colorInfo.Cicp = new CicpColorSpace(c.Data[0], c.Data[1], c.Data[2], c.Data[3]);
                                hasCicp = true;
                            }
                            break;
                        case "iCCP":
                            var icc = DecodeIccpChunk(c.Data);
                            if (icc != null && icc.Length >= 128)
                            {
                                colorInfo.IccProfileBytes = icc;
                                hasIccp = true;
                            }
                            break;
                        case "sRGB":
                            if (c.Data.Length >= 1)
                            {
                                colorInfo.HasSrgbIntentChunk = true;
                                colorInfo.SrgbIntent = c.Data[0];
                                hasSrgb = true;
                            }
                            break;
                        case "gAMA":
                            if (c.Data.Length == 4)
                            {
                                uint g = ReadBeU32(c.Data, 0);
                                if (g > 0)
                                {
                                    colorInfo.PngGamma = g / 100000.0;
                                    hasGama = true;
                                }
                            }
                            break;
                        case "cHRM":
                            if (c.Data.Length == 32)
                            {
                                double[] chrm = new double[8];
                                for (int i = 0; i < 8; i++)
                                    chrm[i] = ReadBeU32(c.Data, i * 4) / 100000.0;
                                colorInfo.PngChrm = chrm;
                                hasChrm = true;
                            }
                            break;
                        case "mDCV":
                            if (c.Data.Length == 24)
                                colorInfo.MasteringDisplay = MasteringDisplayInfo.FromPngMdcvBytes(c.Data);
                            break;
                        case "cLLI":
                            if (c.Data.Length == 8)
                                colorInfo.ContentLightLevel = ContentLightLevelInfo.FromPngClliBytes(c.Data);
                            break;
                        case "pHYs":
                            if (c.Data.Length == 9 && c.Data[8] == 1)
                            {
                                uint ppmX = ReadBeU32(c.Data, 0);
                                uint ppmY = ReadBeU32(c.Data, 4);
                                if (ppmX > 0) dpiX = (float)(ppmX * 0.0254);
                                if (ppmY > 0) dpiY = (float)(ppmY * 0.0254);
                            }
                            break;
                        case "eXIf":
                            if (c.Data.Length > 0)
                            {
                                exifBytes = new byte[c.Data.Length];
                                Buffer.BlockCopy(c.Data, 0, exifBytes, 0, c.Data.Length);
                            }
                            break;
                        case "gmAP":
                        case "gMAP":
                            if (c.Data.Length > 0)
                            {
                                outerGmapBytes = new byte[c.Data.Length];
                                Buffer.BlockCopy(c.Data, 0, outerGmapBytes, 0, c.Data.Length);
                            }
                            break;
                        case "gdAT":
                        case "gDAT":
                            if (c.Data.Length > 0)
                            {
                                gdatStream.Write(c.Data, 0, c.Data.Length);
                            }
                            break;
                    }
                }

                if (gdatStream.Length > 8)
                {
                    gmPngBytes = gdatStream.ToArray();
                }
            }

            // 解析内嵌 Ultra HDR Gain Map PNG（Android 16 / Skia gmAP + gdAT 规范）
            GainMapMetadata gainMapMeta = null;
            float[] gmRgba = null;
            int gmW = 0, gmH = 0;

            if (gmPngBytes != null && IsPng(gmPngBytes))
            {
                byte gmBitDepth = 8;
                byte[] innerGmapBytes = null;
                byte[] innerIccBytes = null;

                var gmChunks = ReadChunks(gmPngBytes);
                foreach (var gc in gmChunks)
                {
                    switch (gc.Type)
                    {
                        case "IHDR":
                            if (gc.Data.Length >= 9) gmBitDepth = gc.Data[8];
                            break;
                        case "gmAP":
                        case "gMAP":
                            if (gc.Data.Length > 0) innerGmapBytes = gc.Data;
                            break;
                        case "iCCP":
                            var icc = DecodeIccpChunk(gc.Data);
                            if (icc != null && icc.Length >= 128) innerIccBytes = icc;
                            break;
                    }
                }

                gainMapMeta = GainMapHelper.ParseIso21496Payload(innerGmapBytes)
                              ?? GainMapHelper.ParseIso21496Payload(outerGmapBytes);

                if (gainMapMeta != null)
                {
                    if (innerIccBytes != null && innerIccBytes.Length >= 128)
                    {
                        gainMapMeta.AlternateColorIcc = innerIccBytes;
                    }

                    (gmRgba, gmW, gmH, _, _) = await DecodePngPixelsAsync(gmPngBytes, gmBitDepth == 16);
                    gainMapMeta.GainMapWidth = gmW;
                    gainMapMeta.GainMapHeight = gmH;
                }
            }

            colorInfo.BitDepth = ihdrBitDepth == 16 ? 16 : 8;
            bool hasAlpha = ihdrColorType == 4 || ihdrColorType == 6;

            // 解析 ICC 详情（若有）
            ParsedIccProfile parsedIcc = hasIccp ? IccProfileParser.Parse(colorInfo.IccProfileBytes) : null;
            if (parsedIcc != null)
            {
                colorInfo.IccProfileDescription = parsedIcc.Description;
            }

            // 按 W3C PNG Third Edition 规范决定优先级: cICP > iCCP > sRGB > gAMA+cHRM > sRGB
            if (hasCicp)
            {
                colorInfo.Kind = ColorEncodingKind.Cicp;
                colorInfo.IsHdr = colorInfo.Cicp.Value.IsHdrTransfer;
                colorInfo.LuminanceReference = colorInfo.IsHdr
                    ? LuminanceReference.HdrAbsolute80Nits
                    : LuminanceReference.SdrRelative;
            }
            else if (hasIccp)
            {
                if (parsedIcc != null && parsedIcc.Cicp.HasValue)
                {
                    colorInfo.Kind = ColorEncodingKind.Cicp;
                    colorInfo.Cicp = parsedIcc.Cicp;
                    colorInfo.IsHdr = parsedIcc.Cicp.Value.IsHdrTransfer;
                    colorInfo.LuminanceReference = colorInfo.IsHdr
                        ? LuminanceReference.HdrAbsolute80Nits
                        : LuminanceReference.SdrRelative;
                }
                else
                {
                    colorInfo.Kind = ColorEncodingKind.IccProfile;
                    colorInfo.IsHdr = parsedIcc?.IsLikelyHdr ?? false;
                    colorInfo.LuminanceReference = colorInfo.IsHdr
                        ? LuminanceReference.HdrAbsolute80Nits
                        : LuminanceReference.SdrRelative;
                }
            }
            else if (hasSrgb)
            {
                colorInfo.Kind = ColorEncodingKind.Srgb;
                colorInfo.IsHdr = false;
                colorInfo.LuminanceReference = LuminanceReference.SdrRelative;
            }
            else if (hasGama || hasChrm)
            {
                colorInfo.Kind = ColorEncodingKind.PngGammaChrm;
                colorInfo.IsHdr = false;
                colorInfo.LuminanceReference = LuminanceReference.SdrRelative;
            }
            else
            {
                colorInfo.Kind = ColorEncodingKind.Srgb;
                colorInfo.IsHdr = false;
                colorInfo.LuminanceReference = LuminanceReference.SdrRelative;
            }

            // 使用 UWP BitmapDecoder 解码并严禁自动色彩管理（DoNotColorManage）
            bool use16Bit = ihdrBitDepth == 16;
            var (srcFloatRgba, width, height, decDpiX, decDpiY) = await DecodePngPixelsAsync(pngBytes, use16Bit);
            if (dpiX <= 0 && decDpiX > 0) dpiX = decDpiX;
            if (dpiY <= 0 && decDpiY > 0) dpiY = decDpiY;

            // 转换到工作空间线性 scRGB（若含 Gain Map 则同时保留原始 SDR 基础层并合成 HDR 工作像素）
            int totalPixels = width * height;
            bool isUltraHdrPng = gainMapMeta != null && gmRgba != null;
            float[] workingLinear;
            float[] originalSdrBaseWorking = null;

            if (isUltraHdrPng)
            {
                if (gainMapMeta.UseBaseColorSpace &&
                    colorInfo.Kind == ColorEncodingKind.IccProfile &&
                    parsedIcc != null &&
                    parsedIcc.IsMatrixShaper &&
                    !parsedIcc.HasLut)
                {
                    float[] baseLinearInBaseSpace = GainMapHelper.DecodeTrcOnly(srcFloatRgba, totalPixels, parsedIcc);
                    originalSdrBaseWorking = GainMapHelper.TransformMatrixRgba(baseLinearInBaseSpace, totalPixels, parsedIcc.ToBt709);
                    float[] hdrInBaseSpace = GainMapHelper.ApplyGainMap(baseLinearInBaseSpace, width, height, gmRgba, gmW, gmH, gainMapMeta);
                    workingLinear = GainMapHelper.TransformMatrixRgba(hdrInBaseSpace, totalPixels, parsedIcc.ToBt709);
                }
                else
                {
                    if (colorInfo.Kind == ColorEncodingKind.Cicp && colorInfo.Cicp.HasValue)
                    {
                        double hlgPeak = colorInfo.MasteringDisplay.HasValue && colorInfo.MasteringDisplay.Value.MaxLuminanceNits > 0
                            ? colorInfo.MasteringDisplay.Value.MaxLuminanceNits
                            : 1000.0;
                        originalSdrBaseWorking = ColorMath.ConvertCicpRgbaToWorkingScRgb(srcFloatRgba, totalPixels, colorInfo.Cicp.Value, hlgPeak);
                    }
                    else if (colorInfo.Kind == ColorEncodingKind.IccProfile && parsedIcc != null)
                    {
                        originalSdrBaseWorking = IccProfileParser.ConvertIccRgbaToWorkingScRgb(srcFloatRgba, width, height, parsedIcc, device);
                    }
                    else if (colorInfo.Kind == ColorEncodingKind.PngGammaChrm)
                    {
                        originalSdrBaseWorking = ConvertPngGammaChrmToWorking(srcFloatRgba, totalPixels, colorInfo.PngGamma, colorInfo.PngChrm);
                    }
                    else
                    {
                        originalSdrBaseWorking = ColorMath.ConvertCicpRgbaToWorkingScRgb(srcFloatRgba, totalPixels, CicpColorSpace.Srgb);
                    }

                    workingLinear = GainMapHelper.ApplyGainMap(originalSdrBaseWorking, width, height, gmRgba, gmW, gmH, gainMapMeta);
                }

                colorInfo.GainMap = gainMapMeta;
                colorInfo.IsHdr = true;
                colorInfo.LuminanceReference = LuminanceReference.HdrRelative;
            }
            else if (colorInfo.Kind == ColorEncodingKind.Cicp && colorInfo.Cicp.HasValue)
            {
                double hlgPeak = colorInfo.MasteringDisplay.HasValue && colorInfo.MasteringDisplay.Value.MaxLuminanceNits > 0
                    ? colorInfo.MasteringDisplay.Value.MaxLuminanceNits
                    : 1000.0;
                workingLinear = ColorMath.ConvertCicpRgbaToWorkingScRgb(srcFloatRgba, totalPixels, colorInfo.Cicp.Value, hlgPeak);
            }
            else if (colorInfo.Kind == ColorEncodingKind.IccProfile && parsedIcc != null)
            {
                workingLinear = IccProfileParser.ConvertIccRgbaToWorkingScRgb(srcFloatRgba, width, height, parsedIcc, device);
            }
            else if (colorInfo.Kind == ColorEncodingKind.PngGammaChrm)
            {
                workingLinear = ConvertPngGammaChrmToWorking(srcFloatRgba, totalPixels, colorInfo.PngGamma, colorInfo.PngChrm);
            }
            else
            {
                workingLinear = ColorMath.ConvertCicpRgbaToWorkingScRgb(srcFloatRgba, totalPixels, CicpColorSpace.Srgb);
            }

            var doc = new LoadedImageDocument(
                isUltraHdrPng ? ImageFileFormat.UltraHdrPng : ImageFileFormat.Png,
                width,
                height,
                workingLinear,
                colorInfo,
                device)
            {
                DpiX = dpiX > 0 ? dpiX : 96f,
                DpiY = dpiY > 0 ? dpiY : 96f,
                HasAlpha = hasAlpha,
                ExifBytes = exifBytes
            };
            if (originalSdrBaseWorking != null)
            {
                doc.SetOriginalSdrBase(originalSdrBaseWorking);
            }
            return doc;
        }

        public static async Task<byte[]> EncodeAsync(
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo sourceColorInfo,
            float dpiX,
            float dpiY,
            byte[] exifBytes,
            CanvasDevice device,
            bool forceUltraHdr = false,
            float[] explicitSdrBaseLinearRgba = null,
            GainMapHelper.EncodedGainMapResult precomputedGainMap = null,
            double sdrReferenceWhiteNits = ColorMath.DefaultSdrReferenceWhiteNits)
        {
            int pixelCount = width * height;
            var targetColor = sourceColorInfo ?? new ImageColorInfo();
            var chunksToInject = new List<PngChunk>();

            bool saveAsUltraHdrPng = forceUltraHdr || (explicitSdrBaseLinearRgba != null && targetColor.IsHdr);
            if (saveAsUltraHdrPng)
            {
                var gmResult = precomputedGainMap ?? GainMapHelper.BuildSdrAndGainMap(
                    workingLinearStraightRgba, width, height, targetColor, device, explicitSdrBaseLinearRgba, sdrReferenceWhiteNits);

                if (gmResult.EffectivePrimaryIcc != null && gmResult.EffectivePrimaryIcc.RawBytes != null)
                {
                    chunksToInject.Add(new PngChunk
                    {
                        Type = "iCCP",
                        Data = EncodeIccpChunk(gmResult.EffectivePrimaryIcc.Description ?? "ICC Profile", gmResult.EffectivePrimaryIcc.RawBytes)
                    });
                }
                else
                {
                    chunksToInject.Add(new PngChunk
                    {
                        Type = "sRGB",
                        Data = new[] { targetColor.HasSrgbIntentChunk ? targetColor.SrgbIntent : (byte)0 }
                    });
                }

                if (dpiX > 0 && dpiY > 0 && (Math.Abs(dpiX - 96f) > 0.5f || Math.Abs(dpiY - 96f) > 0.5f))
                {
                    byte[] phys = new byte[9];
                    WriteBeU32(phys, 0, (uint)Math.Round(dpiX / 0.0254));
                    WriteBeU32(phys, 4, (uint)Math.Round(dpiY / 0.0254));
                    phys[8] = 1;
                    chunksToInject.Add(new PngChunk { Type = "pHYs", Data = phys });
                }

                if (exifBytes != null && exifBytes.Length > 0)
                {
                    chunksToInject.Add(new PngChunk { Type = "eXIf", Data = exifBytes });
                }

                // 并行编码外层 8-bit SDR PNG 与内嵌 8-bit Gain Map PNG（无损）
                var primaryTask = EncodePngPixelsAsync(gmResult.SdrEncodedRgba, width, height, use16Bit: false, dpiX, dpiY);
                var gainMapTask = EncodePngPixelsAsync(gmResult.GainMapRgba, width, height, use16Bit: false, dpiX: 96f, dpiY: 96f);
                await Task.WhenAll(primaryTask, gainMapTask).ConfigureAwait(false);
                byte[] rawPrimaryPng = primaryTask.Result;
                byte[] rawGainMapPng = gainMapTask.Result;
                byte[] fullIsoPayload = UltraHdrJpegCodec.SerializeIso21496Metadata(gmResult.Metadata, versionOnly: false);
                byte[] finalGainMapPng = InjectChunks(
                    rawGainMapPng,
                    new[] { new PngChunk { Type = "gmAP", Data = fullIsoPayload } },
                    stripExistingColorChunks: true);

                // 外层 IDAT 之后注入 4 字节 gmAP 版本头与完整 gdAT 内嵌 PNG
                byte[] versionOnlyPayload = UltraHdrJpegCodec.SerializeIso21496Metadata(gmResult.Metadata, versionOnly: true);
                var trailingChunks = new[]
                {
                    new PngChunk { Type = "gmAP", Data = versionOnlyPayload },
                    new PngChunk { Type = "gdAT", Data = finalGainMapPng }
                };

                return InjectChunks(rawPrimaryPng, chunksToInject, stripExistingColorChunks: true, trailingChunksAfterIdat: trailingChunks);
            }

            bool saveAsHdr = targetColor.IsHdr;
            bool use16Bit = saveAsHdr || targetColor.BitDepth >= 16;
            float[] encodedFloat;

            if (saveAsHdr)
            {
                // 若源本身已是 HDR CICP（PQ 或 HLG），保持原 CICP；否则（如 HDR JXR / Ultra HDR 另存为 PNG）编码为 BT.2020 PQ 16-bit
                CicpColorSpace outCicp = (targetColor.Kind == ColorEncodingKind.Cicp &&
                                          targetColor.Cicp.HasValue &&
                                          targetColor.Cicp.Value.IsHdrTransfer)
                    ? targetColor.Cicp.Value
                    : CicpColorSpace.Bt2020Pq;

                double hlgPeak = targetColor.MasteringDisplay.HasValue && targetColor.MasteringDisplay.Value.MaxLuminanceNits > 0
                    ? targetColor.MasteringDisplay.Value.MaxLuminanceNits
                    : 1000.0;

                encodedFloat = ColorMath.ConvertWorkingScRgbToCicpRgba(
                    workingLinearStraightRgba, pixelCount, outCicp, targetColor.LuminanceReference, hlgPeak, clampOutput: true);

                chunksToInject.Add(new PngChunk
                {
                    Type = "cICP",
                    Data = new[] { outCicp.ColorPrimaries, outCicp.TransferCharacteristics, (byte)0, outCicp.VideoFullRangeFlag }
                });

                // 计算实际像素的 MaxCLL / MaxFALL（nits）
                double maxNits = 0.0, sumNits = 0.0;
                double scaleToNits = targetColor.LuminanceReference == LuminanceReference.HdrAbsolute80Nits
                    ? ColorMath.ScRgbWhiteNits
                    : ColorMath.DefaultSdrReferenceWhiteNits;
                for (int i = 0; i < pixelCount * 4; i += 4)
                {
                    double r = Math.Max(0.0, workingLinearStraightRgba[i]) * scaleToNits;
                    double g = Math.Max(0.0, workingLinearStraightRgba[i + 1]) * scaleToNits;
                    double b = Math.Max(0.0, workingLinearStraightRgba[i + 2]) * scaleToNits;
                    double mc = Math.Max(r, Math.Max(g, b));
                    if (mc > maxNits) maxNits = mc;
                    sumNits += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                }
                var clli = new ContentLightLevelInfo
                {
                    MaxCllNits = (float)Math.Max(0.0, maxNits),
                    MaxFallNits = (float)Math.Max(0.0, sumNits / pixelCount)
                };

                var mdcv = targetColor.MasteringDisplay ?? MasteringDisplayInfo.CreateDefaultBt2020(
                    (float)Math.Max(1000.0, Math.Ceiling(maxNits / 100.0) * 100.0), 0.0001f);

                chunksToInject.Add(new PngChunk { Type = "mDCV", Data = mdcv.ToPngMdcvBytes() });
                chunksToInject.Add(new PngChunk { Type = "cLLI", Data = clli.ToPngClliBytes() });
            }
            else if (targetColor.Kind == ColorEncodingKind.Cicp && targetColor.Cicp.HasValue)
            {
                var outCicp = targetColor.Cicp.Value;
                encodedFloat = ColorMath.ConvertWorkingScRgbToCicpRgba(
                    workingLinearStraightRgba, pixelCount, outCicp, targetColor.LuminanceReference, clampOutput: true);
                chunksToInject.Add(new PngChunk
                {
                    Type = "cICP",
                    Data = new[] { outCicp.ColorPrimaries, outCicp.TransferCharacteristics, (byte)0, outCicp.VideoFullRangeFlag }
                });
            }
            else if (targetColor.Kind == ColorEncodingKind.IccProfile && targetColor.IccProfileBytes != null && targetColor.IccProfileBytes.Length >= 128)
            {
                var parsed = IccProfileParser.Parse(targetColor.IccProfileBytes);
                encodedFloat = IccProfileParser.ConvertWorkingScRgbToIccRgba(
                    workingLinearStraightRgba, width, height, parsed, targetColor.LuminanceReference, device, clampOutput: true);
                chunksToInject.Add(new PngChunk
                {
                    Type = "iCCP",
                    Data = EncodeIccpChunk(parsed?.Description ?? "ICC Profile", targetColor.IccProfileBytes)
                });
            }
            else if (targetColor.Kind == ColorEncodingKind.PngGammaChrm)
            {
                encodedFloat = ConvertWorkingToPngGammaChrm(workingLinearStraightRgba, pixelCount, targetColor.PngGamma, targetColor.PngChrm);
                if (targetColor.PngGamma.HasValue)
                {
                    chunksToInject.Add(new PngChunk { Type = "gAMA", Data = BeU32((uint)Math.Round(targetColor.PngGamma.Value * 100000.0)) });
                }
                if (targetColor.PngChrm != null && targetColor.PngChrm.Length == 8)
                {
                    byte[] chrmData = new byte[32];
                    for (int i = 0; i < 8; i++)
                        WriteBeU32(chrmData, i * 4, (uint)Math.Round(targetColor.PngChrm[i] * 100000.0));
                    chunksToInject.Add(new PngChunk { Type = "cHRM", Data = chrmData });
                }
            }
            else
            {
                encodedFloat = ColorMath.ConvertWorkingScRgbToCicpRgba(
                    workingLinearStraightRgba, pixelCount, CicpColorSpace.Srgb, targetColor.LuminanceReference, clampOutput: true);
                chunksToInject.Add(new PngChunk
                {
                    Type = "sRGB",
                    Data = new[] { targetColor.HasSrgbIntentChunk ? targetColor.SrgbIntent : (byte)0 }
                });
            }

            if (dpiX > 0 && dpiY > 0 && (Math.Abs(dpiX - 96f) > 0.5f || Math.Abs(dpiY - 96f) > 0.5f))
            {
                byte[] phys = new byte[9];
                WriteBeU32(phys, 0, (uint)Math.Round(dpiX / 0.0254));
                WriteBeU32(phys, 4, (uint)Math.Round(dpiY / 0.0254));
                phys[8] = 1;
                chunksToInject.Add(new PngChunk { Type = "pHYs", Data = phys });
            }

            if (exifBytes != null && exifBytes.Length > 0)
            {
                chunksToInject.Add(new PngChunk { Type = "eXIf", Data = exifBytes });
            }

            // 量化像素并交给 UWP BitmapEncoder 编码
            byte[] rawPng = await EncodePngPixelsAsync(encodedFloat, width, height, use16Bit, dpiX, dpiY);
            return InjectChunks(rawPng, chunksToInject, stripExistingColorChunks: true);
        }

        private static async Task<(float[] Rgba, int Width, int Height, float DpiX, float DpiY)> DecodePngPixelsAsync(byte[] pngBytes, bool use16Bit)
        {
            using (var ras = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(pngBytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                }
                ras.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, ras);
                int width = (int)decoder.PixelWidth;
                int height = (int)decoder.PixelHeight;
                float dpiX = decoder.DpiX > 0 ? (float)decoder.DpiX : 0f;
                float dpiY = decoder.DpiY > 0 ? (float)decoder.DpiY : 0f;

                var requestedFormat = use16Bit ? BitmapPixelFormat.Rgba16 : BitmapPixelFormat.Rgba8;
                var pixelData = await decoder.GetPixelDataAsync(
                    requestedFormat,
                    BitmapAlphaMode.Straight,
                    new BitmapTransform(),
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                byte[] rawPixels = pixelData.DetachPixelData();
                int pixelCount = width * height;
                float[] srcFloatRgba = new float[pixelCount * 4];

                if (use16Bit)
                {
                    for (int p = 0; p < pixelCount; p++)
                    {
                        int si = p * 8;
                        int di = p * 4;
                        srcFloatRgba[di] = (rawPixels[si] | (rawPixels[si + 1] << 8)) / 65535.0f;
                        srcFloatRgba[di + 1] = (rawPixels[si + 2] | (rawPixels[si + 3] << 8)) / 65535.0f;
                        srcFloatRgba[di + 2] = (rawPixels[si + 4] | (rawPixels[si + 5] << 8)) / 65535.0f;
                        srcFloatRgba[di + 3] = (rawPixels[si + 6] | (rawPixels[si + 7] << 8)) / 65535.0f;
                    }
                }
                else
                {
                    for (int p = 0; p < pixelCount; p++)
                    {
                        int i = p * 4;
                        srcFloatRgba[i] = rawPixels[i] / 255.0f;
                        srcFloatRgba[i + 1] = rawPixels[i + 1] / 255.0f;
                        srcFloatRgba[i + 2] = rawPixels[i + 2] / 255.0f;
                        srcFloatRgba[i + 3] = rawPixels[i + 3] / 255.0f;
                    }
                }

                return (srcFloatRgba, width, height, dpiX, dpiY);
            }
        }

        private static async Task<byte[]> EncodePngPixelsAsync(
            float[] encodedFloat,
            int width,
            int height,
            bool use16Bit,
            float dpiX,
            float dpiY)
        {
            int pixelCount = width * height;
            byte[] encodedBytes;
            BitmapPixelFormat pixelFormat;
            if (use16Bit)
            {
                pixelFormat = BitmapPixelFormat.Rgba16;
                encodedBytes = new byte[pixelCount * 8];
                void QuantizeRow16(int row)
                {
                    int pStart = row * width;
                    int pEnd = pStart + width;
                    for (int p = pStart; p < pEnd; p++)
                    {
                        int si = p * 4;
                        int di = p * 8;
                        ushort r = (ushort)Math.Max(0, Math.Min(65535, Math.Round(encodedFloat[si] * 65535.0f)));
                        ushort g = (ushort)Math.Max(0, Math.Min(65535, Math.Round(encodedFloat[si + 1] * 65535.0f)));
                        ushort b = (ushort)Math.Max(0, Math.Min(65535, Math.Round(encodedFloat[si + 2] * 65535.0f)));
                        ushort a = (ushort)Math.Max(0, Math.Min(65535, Math.Round(encodedFloat[si + 3] * 65535.0f)));
                        encodedBytes[di] = (byte)(r & 0xFF); encodedBytes[di + 1] = (byte)(r >> 8);
                        encodedBytes[di + 2] = (byte)(g & 0xFF); encodedBytes[di + 3] = (byte)(g >> 8);
                        encodedBytes[di + 4] = (byte)(b & 0xFF); encodedBytes[di + 5] = (byte)(b >> 8);
                        encodedBytes[di + 6] = (byte)(a & 0xFF); encodedBytes[di + 7] = (byte)(a >> 8);
                    }
                }
                if (pixelCount >= 65536)
                {
                    Parallel.For(0, height, QuantizeRow16);
                }
                else
                {
                    for (int row = 0; row < height; row++) QuantizeRow16(row);
                }
            }
            else
            {
                pixelFormat = BitmapPixelFormat.Rgba8;
                encodedBytes = new byte[pixelCount * 4];
                void QuantizeRow8(int row)
                {
                    int start = row * width * 4;
                    int end = start + width * 4;
                    for (int i = start; i < end; i++)
                    {
                        float v = encodedFloat[i] * 255.0f;
                        int q = (int)(v + 0.5f);
                        encodedBytes[i] = (byte)(q <= 0 ? 0 : (q >= 255 ? 255 : q));
                    }
                }
                if (pixelCount >= 65536)
                {
                    Parallel.For(0, height, QuantizeRow8);
                }
                else
                {
                    for (int row = 0; row < height; row++) QuantizeRow8(row);
                }
            }

            using (var ras = new InMemoryRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
                encoder.SetPixelData(
                    pixelFormat,
                    BitmapAlphaMode.Straight,
                    (uint)width,
                    (uint)height,
                    dpiX > 0 ? dpiX : 96f,
                    dpiY > 0 ? dpiY : 96f,
                    encodedBytes);
                await encoder.FlushAsync();

                ras.Seek(0);
                byte[] rawPng = new byte[ras.Size];
                using (var reader = new DataReader(ras.GetInputStreamAt(0)))
                {
                    await reader.LoadAsync((uint)ras.Size);
                    reader.ReadBytes(rawPng);
                }
                return rawPng;
            }
        }

        private static float[] ConvertPngGammaChrmToWorking(float[] src, int pixelCount, double? gamma, double[] chrm)
        {
            float[] dst = new float[pixelCount * 4];
            double decodeGamma = gamma.HasValue && gamma.Value > 1e-6 ? 1.0 / gamma.Value : 2.2;
            Matrix3x3D mat = Matrix3x3D.Identity;
            if (chrm != null && chrm.Length == 8)
            {
                mat = ColorMath.ComputePrimariesToBt709(
                    chrm[2], chrm[3], chrm[4], chrm[5], chrm[6], chrm[7], chrm[0], chrm[1]);
            }

            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                double r = gamma.HasValue ? ColorMath.GammaToLinear(src[i], decodeGamma) : ColorMath.SrgbToLinear(src[i]);
                double g = gamma.HasValue ? ColorMath.GammaToLinear(src[i + 1], decodeGamma) : ColorMath.SrgbToLinear(src[i + 1]);
                double b = gamma.HasValue ? ColorMath.GammaToLinear(src[i + 2], decodeGamma) : ColorMath.SrgbToLinear(src[i + 2]);
                mat.Transform(r, g, b, out double or_, out double og, out double ob);
                dst[i] = (float)or_;
                dst[i + 1] = (float)og;
                dst[i + 2] = (float)ob;
                dst[i + 3] = src[i + 3];
            }
            return dst;
        }

        private static float[] ConvertWorkingToPngGammaChrm(float[] src, int pixelCount, double? gamma, double[] chrm)
        {
            float[] dst = new float[pixelCount * 4];
            double decodeGamma = gamma.HasValue && gamma.Value > 1e-6 ? 1.0 / gamma.Value : 2.2;
            Matrix3x3D mat = Matrix3x3D.Identity;
            if (chrm != null && chrm.Length == 8)
            {
                mat = ColorMath.ComputePrimariesToBt709(
                    chrm[2], chrm[3], chrm[4], chrm[5], chrm[6], chrm[7], chrm[0], chrm[1]).Invert();
            }

            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                mat.Transform(src[i], src[i + 1], src[i + 2], out double r, out double g, out double b);
                double er = gamma.HasValue ? ColorMath.LinearToGamma(r, decodeGamma) : ColorMath.LinearToSrgb(r);
                double eg = gamma.HasValue ? ColorMath.LinearToGamma(g, decodeGamma) : ColorMath.LinearToSrgb(g);
                double eb = gamma.HasValue ? ColorMath.LinearToGamma(b, decodeGamma) : ColorMath.LinearToSrgb(b);
                dst[i] = (float)ColorMath.Clamp01(er);
                dst[i + 1] = (float)ColorMath.Clamp01(eg);
                dst[i + 2] = (float)ColorMath.Clamp01(eb);
                dst[i + 3] = ColorMath.Clamp01(src[i + 3]);
            }
            return dst;
        }

        private static byte[] DecodeIccpChunk(byte[] data)
        {
            if (data == null || data.Length < 4) return null;
            int nul = Array.IndexOf(data, (byte)0);
            if (nul < 0 || nul + 2 >= data.Length) return null;
            if (data[nul + 1] != 0) return null; // 仅支持 deflate (0)
            int zlibStart = nul + 2;
            int zlibLen = data.Length - zlibStart;
            if (zlibLen < 6) return null;

            // 跳过 2 字节 zlib 头与 4 字节 adler32 尾
            using (var input = new MemoryStream(data, zlibStart + 2, zlibLen - 6))
            using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                deflate.CopyTo(output);
                return output.ToArray();
            }
        }

        private static byte[] EncodeIccpChunk(string profileName, byte[] iccBytes)
        {
            string safeName = string.IsNullOrWhiteSpace(profileName) ? "ICC Profile" : profileName.Trim();
            if (safeName.Length > 79) safeName = safeName.Substring(0, 79);
            byte[] nameBytes = Encoding.GetEncoding("ISO-8859-1").GetBytes(safeName);

            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    deflate.Write(iccBytes, 0, iccBytes.Length);
                }
                compressed = ms.ToArray();
            }

            uint adler = ComputeAdler32(iccBytes);
            using (var outMs = new MemoryStream())
            {
                outMs.Write(nameBytes, 0, nameBytes.Length);
                outMs.WriteByte(0); // null terminator
                outMs.WriteByte(0); // compression method: deflate
                outMs.WriteByte(0x78); // zlib header CMF
                outMs.WriteByte(0x9C); // zlib header FLG
                outMs.Write(compressed, 0, compressed.Length);
                byte[] adlerBytes = BeU32(adler);
                outMs.Write(adlerBytes, 0, 4);
                return outMs.ToArray();
            }
        }

        private static uint ComputeAdler32(byte[] data)
        {
            uint a = 1, b = 0;
            const uint mod = 65521;
            for (int i = 0; i < data.Length; i++)
            {
                a = (a + data[i]) % mod;
                b = (b + a) % mod;
            }
            return (b << 16) | a;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        private static uint ComputeCrc(byte[] type, byte[] data)
        {
            uint c = 0xFFFFFFFFu;
            for (int i = 0; i < type.Length; i++)
                c = CrcTable[(c ^ type[i]) & 0xFF] ^ (c >> 8);
            for (int i = 0; i < data.Length; i++)
                c = CrcTable[(c ^ data[i]) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }

        private static uint ReadBeU32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        private static void WriteBeU32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)(v & 0xFF); }
        private static byte[] BeU32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)(v & 0xFF) };
    }
}

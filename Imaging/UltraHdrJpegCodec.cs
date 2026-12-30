using Microsoft.Graphics.Canvas;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Buffer = System.Buffer;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// SDR JPEG 与 Ultra HDR JPEG (ISO 21496-1 APP2 + XMP hdrgm + MPF) 编解码器
    /// </summary>
    public static class UltraHdrJpegCodec
    {
        private static readonly byte[] IccSig = Encoding.ASCII.GetBytes("ICC_PROFILE\0");
        private static readonly byte[] ExifSig = Encoding.ASCII.GetBytes("Exif\0\0");
        private static readonly byte[] XmpSig = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
        private static readonly byte[] MpfSig = Encoding.ASCII.GetBytes("MPF\0");
        private static readonly byte[] Iso21496Sig = Encoding.ASCII.GetBytes("urn:iso:std:iso:ts:21496:-1\0");

        public static bool IsJpeg(byte[] data)
        {
            return data != null && data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
        }

        private sealed class JpegSegment
        {
            public byte Marker;
            public byte[] Payload;
        }

        public static async Task<LoadedImageDocument> DecodeAsync(byte[] jpegBytes, CanvasDevice device)
        {
            if (!IsJpeg(jpegBytes))
                throw new InvalidDataException("无效的 JPEG 文件签名");

            ParseJpegContainer(
                jpegBytes,
                out byte[] primaryJpeg,
                out byte[] secondaryJpeg,
                out byte[] iccBytes,
                out byte[] exifBytes,
                out string primaryXmp,
                out byte[] primaryIso21496);

            GainMapMetadata gainMapMeta = null;
            byte[] secondaryIso21496 = null;
            string secondaryXmp = null;

            if (secondaryJpeg != null && secondaryJpeg.Length > 4)
            {
                ParseJpegContainer(
                    secondaryJpeg,
                    out _,
                    out _,
                    out byte[] secIcc,
                    out _,
                    out secondaryXmp,
                    out secondaryIso21496);

                if (secondaryIso21496 != null)
                {
                    gainMapMeta = ParseIso21496Metadata(secondaryIso21496);
                }

                if (gainMapMeta == null && !string.IsNullOrEmpty(secondaryXmp))
                {
                    gainMapMeta = ParseXmpHdrgmMetadata(secondaryXmp);
                }

                if (gainMapMeta == null && primaryIso21496 != null && primaryIso21496.Length > 4)
                {
                    gainMapMeta = ParseIso21496Metadata(primaryIso21496);
                }

                if (gainMapMeta == null && !string.IsNullOrEmpty(primaryXmp))
                {
                    gainMapMeta = ParseXmpHdrgmMetadata(primaryXmp);
                }

                if (gainMapMeta != null && secIcc != null && secIcc.Length >= 128)
                {
                    gainMapMeta.AlternateColorIcc = secIcc;
                }
            }

            ParsedIccProfile parsedIcc = iccBytes != null ? IccProfileParser.Parse(iccBytes) : null;
            var colorInfo = new ImageColorInfo
            {
                BitDepth = 8,
                IsFloatingPoint = false,
                IccProfileBytes = iccBytes,
                IccProfileDescription = parsedIcc?.Description,
                Kind = parsedIcc != null ? ColorEncodingKind.IccProfile : ColorEncodingKind.Srgb
            };

            // 解码 Primary JPEG（禁用 WIC 自动色彩管理，保持原始编码值）
            var (baseRgba, width, height, dpiX, dpiY) = await DecodeJpegPixelsStraightRgbaAsync(primaryJpeg);

            bool isUltraHdr = secondaryJpeg != null && gainMapMeta != null;
            float[] workingLinear;
            float[] originalSdrBaseWorking = null;

            if (isUltraHdr)
            {
                var (gmRgba, gmW, gmH, _, _) = await DecodeJpegPixelsStraightRgbaAsync(secondaryJpeg);
                gainMapMeta.GainMapWidth = gmW;
                gainMapMeta.GainMapHeight = gmH;

                // 当 UseBaseColorSpace == true 且主图携带广色域 Matrix+TRC ICC（如 Display P3）时，
                // 严格在主图线性色域下应用 GainMap，避免 BT.709 负分量钳位引起广色域高光偏色
                if (gainMapMeta.UseBaseColorSpace && parsedIcc != null && parsedIcc.IsMatrixShaper && !parsedIcc.HasLut)
                {
                    float[] baseLinearInBaseSpace = GainMapHelper.DecodeTrcOnly(baseRgba, width * height, parsedIcc);
                    originalSdrBaseWorking = GainMapHelper.TransformMatrixRgba(baseLinearInBaseSpace, width * height, parsedIcc.ToBt709);
                    float[] hdrInBaseSpace = GainMapHelper.ApplyGainMap(baseLinearInBaseSpace, width, height, gmRgba, gmW, gmH, gainMapMeta);
                    workingLinear = GainMapHelper.TransformMatrixRgba(hdrInBaseSpace, width * height, parsedIcc.ToBt709);
                }
                else
                {
                    float[] baseLinearInWorking = parsedIcc != null
                        ? IccProfileParser.ConvertIccRgbaToWorkingScRgb(baseRgba, width, height, parsedIcc, device)
                        : ColorMath.ConvertCicpRgbaToWorkingScRgb(baseRgba, width * height, CicpColorSpace.Srgb);
                    originalSdrBaseWorking = baseLinearInWorking;
                    workingLinear = GainMapHelper.ApplyGainMap(baseLinearInWorking, width, height, gmRgba, gmW, gmH, gainMapMeta);
                }

                colorInfo.GainMap = gainMapMeta;
                colorInfo.IsHdr = true;
                colorInfo.LuminanceReference = LuminanceReference.HdrRelative;
            }
            else
            {
                workingLinear = parsedIcc != null
                    ? IccProfileParser.ConvertIccRgbaToWorkingScRgb(baseRgba, width, height, parsedIcc, device)
                    : ColorMath.ConvertCicpRgbaToWorkingScRgb(baseRgba, width * height, CicpColorSpace.Srgb);
                colorInfo.IsHdr = false;
                colorInfo.LuminanceReference = LuminanceReference.SdrRelative;
            }

            var doc = new LoadedImageDocument(
                isUltraHdr ? ImageFileFormat.UltraHdrJpeg : ImageFileFormat.Jpeg,
                width,
                height,
                workingLinear,
                colorInfo,
                device)
            {
                DpiX = dpiX > 0 ? dpiX : 96f,
                DpiY = dpiY > 0 ? dpiY : 96f,
                HasAlpha = false,
                ExifBytes = exifBytes,
                RawXmpBytes = !string.IsNullOrEmpty(primaryXmp) ? Encoding.UTF8.GetBytes(primaryXmp) : null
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
            var colorInfo = sourceColorInfo ?? new ImageColorInfo();
            bool saveAsUltraHdr = forceUltraHdr || colorInfo.IsHdr || colorInfo.GainMap != null;
            int pixelCount = width * height;

            ParsedIccProfile primaryIcc = (colorInfo.IccProfileBytes != null && colorInfo.IccProfileBytes.Length >= 128)
                ? IccProfileParser.Parse(colorInfo.IccProfileBytes)
                : null;
            // 如果源 ICC 是 HDR/线性，不适合作为 SDR Primary JPEG 的 ICC，改用标准 sRGB
            if (primaryIcc != null && (primaryIcc.IsLikelyHdr || primaryIcc.IsLikelyLinear))
            {
                primaryIcc = null;
            }
            byte[] outPrimaryIccBytes = primaryIcc?.RawBytes;

            if (!saveAsUltraHdr)
            {
                float[] encodedSdr = primaryIcc != null
                    ? IccProfileParser.ConvertWorkingScRgbToIccRgba(workingLinearStraightRgba, width, height, primaryIcc, colorInfo.LuminanceReference, device, clampOutput: true)
                    : ColorMath.ConvertWorkingScRgbToCicpRgba(workingLinearStraightRgba, pixelCount, CicpColorSpace.Srgb, colorInfo.LuminanceReference, clampOutput: true);

                byte[] sdrJpeg = await EncodeJpegPixelsAsync(encodedSdr, width, height, dpiX, dpiY, 1.0f);
                var extraSegs = new List<JpegSegment>();
                if (exifBytes != null && exifBytes.Length > 0)
                    extraSegs.Add(BuildApp1Exif(exifBytes));
                if (outPrimaryIccBytes != null)
                    extraSegs.AddRange(BuildApp2IccSegments(outPrimaryIccBytes));
                return InjectSegments(sdrJpeg, extraSegs);
            }

            // 构建 SDR 底图编码像素、Gain Map 像素及 ISO 21496-1 元数据（共享 GainMapHelper）
            var gmResult = precomputedGainMap ?? GainMapHelper.BuildSdrAndGainMap(
                workingLinearStraightRgba, width, height, colorInfo, device, explicitSdrBaseLinearRgba, sdrReferenceWhiteNits);
            var outMeta = gmResult.Metadata;
            outPrimaryIccBytes = gmResult.EffectivePrimaryIcc?.RawBytes;

            var primaryTask = EncodeJpegPixelsAsync(gmResult.SdrEncodedRgba, width, height, dpiX, dpiY, 1.0f);
            var secondaryTask = EncodeJpegPixelsAsync(gmResult.GainMapRgba, width, height, 96f, 96f, 1.0f);
            await Task.WhenAll(primaryTask, secondaryTask).ConfigureAwait(false);
            byte[] primaryBaseJpeg = primaryTask.Result;
            byte[] secondaryBaseJpeg = secondaryTask.Result;

            // 4. 给 Secondary Gain Map 注入 XMP hdrgm:* 与 ISO 21496-1 APP2
            byte[] secIsoPayload = SerializeIso21496Metadata(outMeta, versionOnly: false);
            string secXmp = BuildSecondaryXmp(outMeta);
            var secSegs = new List<JpegSegment>
            {
                BuildApp1Xmp(secXmp),
                BuildApp2Iso21496(secIsoPayload)
            };
            byte[] secondaryFinalJpeg = InjectSegments(secondaryBaseJpeg, secSegs);

            // 5. 给 Primary SDR 注入 EXIF、ICC、Primary XMP、ISO 21496-1 版本头 与 MPF APP2
            byte[] primIsoPayload = SerializeIso21496Metadata(outMeta, versionOnly: true);
            string primXmp = BuildPrimaryXmp(secondaryFinalJpeg.Length);

            var primPrefixSegs = new List<JpegSegment>();
            if (exifBytes != null && exifBytes.Length > 0)
                primPrefixSegs.Add(BuildApp1Exif(exifBytes));
            if (outPrimaryIccBytes != null)
                primPrefixSegs.AddRange(BuildApp2IccSegments(outPrimaryIccBytes));
            primPrefixSegs.Add(BuildApp1Xmp(primXmp));
            primPrefixSegs.Add(BuildApp2Iso21496(primIsoPayload));

            // 先用占位 MPF 构建 Primary，精确计算 MPF TIFF 头位置与 Secondary 偏移
            byte[] placeholderMpf = BuildApp2Mpf(primarySize: 0, secondarySize: (uint)secondaryFinalJpeg.Length, secondaryOffsetFromTiffHeader: 0);
            var allPrimSegs = new List<JpegSegment>(primPrefixSegs)
            {
                new JpegSegment { Marker = 0xE2, Payload = placeholderMpf }
            };

            byte[] primaryWithPlaceholder = InjectSegments(primaryBaseJpeg, allPrimSegs);
            int primarySize = primaryWithPlaceholder.Length;
            int mpfTiffHeaderOffset = FindMpfTiffHeaderOffset(primaryWithPlaceholder);
            if (mpfTiffHeaderOffset < 0)
                throw new InvalidOperationException("定位 MPF TIFF 头失败");

            // Secondary 紧跟在 Primary 之后，相对于 MPF TIFF 头的偏移 = primarySize - mpfTiffHeaderOffset
            uint secOffsetFromTiff = (uint)(primarySize - mpfTiffHeaderOffset);
            byte[] realMpf = BuildApp2Mpf((uint)primarySize, (uint)secondaryFinalJpeg.Length, secOffsetFromTiff);
            if (realMpf.Length != placeholderMpf.Length)
                throw new InvalidOperationException("MPF 长度发生变化");

            // 直接覆写占位 MPF 负载
            Buffer.BlockCopy(realMpf, 0, primaryWithPlaceholder, mpfTiffHeaderOffset - MpfSig.Length, realMpf.Length);

            byte[] finalBytes = new byte[primaryWithPlaceholder.Length + secondaryFinalJpeg.Length];
            Buffer.BlockCopy(primaryWithPlaceholder, 0, finalBytes, 0, primaryWithPlaceholder.Length);
            Buffer.BlockCopy(secondaryFinalJpeg, 0, finalBytes, primaryWithPlaceholder.Length, secondaryFinalJpeg.Length);
            return finalBytes;
        }

        #region ISO 21496-1 二进制元数据解析与序列化

        public static GainMapMetadata ParseIso21496Metadata(byte[] data)
        {
            // 版本头仅 4 字节（Primary），完整元数据至少 4 + 1 + 16 + 40 = 61 字节
            if (data == null || data.Length < 61) return null;
            int pos = 0;
            ushort minVer = ReadBeU16(data, pos); pos += 2;
            ushort writerVer = ReadBeU16(data, pos); pos += 2;
            if (minVer > 0) return null;

            byte flags = data[pos++];
            bool isMultiChannel = (flags & 0x80) != 0;
            bool useBaseColorSpace = (flags & 0x40) != 0;

            double baseHeadroom = ReadBeRationalU(data, ref pos);
            double altHeadroom = ReadBeRationalU(data, ref pos);

            int channels = isMultiChannel ? 3 : 1;
            if (pos + channels * 40 > data.Length) return null;

            var meta = new GainMapMetadata
            {
                IsMultiChannel = isMultiChannel,
                UseBaseColorSpace = useBaseColorSpace,
                BaseRenditionIsHdr = baseHeadroom > altHeadroom,
                HdrCapacityMin = Math.Min(baseHeadroom, altHeadroom),
                HdrCapacityMax = Math.Max(baseHeadroom, altHeadroom)
            };

            for (int c = 0; c < channels; c++)
            {
                meta.GainMapMin[c] = ReadBeRationalS(data, ref pos);
                meta.GainMapMax[c] = ReadBeRationalS(data, ref pos);
                meta.Gamma[c] = ReadBeRationalU(data, ref pos);
                meta.OffsetSdr[c] = ReadBeRationalS(data, ref pos);
                meta.OffsetHdr[c] = ReadBeRationalS(data, ref pos);
            }

            if (!isMultiChannel)
            {
                meta.GainMapMin[1] = meta.GainMapMin[2] = meta.GainMapMin[0];
                meta.GainMapMax[1] = meta.GainMapMax[2] = meta.GainMapMax[0];
                meta.Gamma[1] = meta.Gamma[2] = meta.Gamma[0];
                meta.OffsetSdr[1] = meta.OffsetSdr[2] = meta.OffsetSdr[0];
                meta.OffsetHdr[1] = meta.OffsetHdr[2] = meta.OffsetHdr[0];
            }

            return meta;
        }

        public static byte[] SerializeIso21496Metadata(GainMapMetadata meta, bool versionOnly)
        {
            using (var ms = new MemoryStream())
            {
                WriteBeU16(ms, 0); // minimum_version
                WriteBeU16(ms, 0); // writer_version
                if (versionOnly) return ms.ToArray();

                byte flags = 0;
                if (meta.IsMultiChannel) flags |= 0x80;
                if (meta.UseBaseColorSpace) flags |= 0x40;
                ms.WriteByte(flags);

                const uint denom = 1000000;
                double baseHead = meta.BaseRenditionIsHdr ? meta.HdrCapacityMax : meta.HdrCapacityMin;
                double altHead = meta.BaseRenditionIsHdr ? meta.HdrCapacityMin : meta.HdrCapacityMax;
                WriteBeRationalU(ms, baseHead, denom);
                WriteBeRationalU(ms, altHead, denom);

                int channels = meta.IsMultiChannel ? 3 : 1;
                for (int c = 0; c < channels; c++)
                {
                    WriteBeRationalS(ms, meta.GainMapMin[c], denom);
                    WriteBeRationalS(ms, meta.GainMapMax[c], denom);
                    WriteBeRationalU(ms, Math.Max(0.0001, meta.Gamma[c]), denom);
                    WriteBeRationalS(ms, meta.OffsetSdr[c], denom);
                    WriteBeRationalS(ms, meta.OffsetHdr[c], denom);
                }

                return ms.ToArray();
            }
        }

        #endregion

        #region XMP hdrgm:* 解析与构建

        private static GainMapMetadata ParseXmpHdrgmMetadata(string xmpXml)
        {
            try
            {
                var doc = XDocument.Parse(xmpXml);
                XNamespace hdrgm = "http://ns.adobe.com/hdr-gain-map/1.0/";
                XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

                var desc = doc.Descendants(rdf + "Description").FirstOrDefault(d =>
                    d.Attribute(hdrgm + "Version") != null ||
                    d.Attribute(hdrgm + "GainMapMax") != null ||
                    d.Element(hdrgm + "GainMapMax") != null);

                if (desc == null) return null;
                if (desc.Attribute(hdrgm + "GainMapMax") == null && desc.Element(hdrgm + "GainMapMax") == null)
                    return null;

                var meta = new GainMapMetadata();
                if (TryReadHdrgmValues(desc, hdrgm + "GainMapMin", rdf, out var gMin, out bool mcMin))
                {
                    meta.GainMapMin = gMin;
                    meta.IsMultiChannel |= mcMin;
                }
                if (TryReadHdrgmValues(desc, hdrgm + "GainMapMax", rdf, out var gMax, out bool mcMax))
                {
                    meta.GainMapMax = gMax;
                    meta.IsMultiChannel |= mcMax;
                }
                if (TryReadHdrgmValues(desc, hdrgm + "Gamma", rdf, out var gamma, out bool mcGam))
                {
                    meta.Gamma = gamma;
                    meta.IsMultiChannel |= mcGam;
                }
                if (TryReadHdrgmValues(desc, hdrgm + "OffsetSDR", rdf, out var oSdr, out bool mcOs))
                {
                    meta.OffsetSdr = oSdr;
                    meta.IsMultiChannel |= mcOs;
                }
                if (TryReadHdrgmValues(desc, hdrgm + "OffsetHDR", rdf, out var oHdr, out bool mcOh))
                {
                    meta.OffsetHdr = oHdr;
                    meta.IsMultiChannel |= mcOh;
                }
                if (TryReadHdrgmDouble(desc, hdrgm + "HDRCapacityMin", out double hcMin))
                    meta.HdrCapacityMin = hcMin;
                if (TryReadHdrgmDouble(desc, hdrgm + "HDRCapacityMax", out double hcMax))
                    meta.HdrCapacityMax = hcMax;

                var baseHdrAttr = desc.Attribute(hdrgm + "BaseRenditionIsHDR")?.Value ?? desc.Element(hdrgm + "BaseRenditionIsHDR")?.Value;
                if (string.Equals(baseHdrAttr, "True", StringComparison.OrdinalIgnoreCase))
                    meta.BaseRenditionIsHdr = true;

                return meta;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryReadHdrgmDouble(XElement desc, XName name, out double val)
        {
            val = 0;
            string s = desc.Attribute(name)?.Value ?? desc.Element(name)?.Value;
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
        }

        private static bool TryReadHdrgmValues(XElement desc, XName name, XNamespace rdf, out double[] values, out bool isMultiChannel)
        {
            values = new double[3];
            isMultiChannel = false;

            var attr = desc.Attribute(name);
            if (attr != null && double.TryParse(attr.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double sv))
            {
                values[0] = values[1] = values[2] = sv;
                return true;
            }

            var elem = desc.Element(name);
            if (elem != null)
            {
                var seq = elem.Element(rdf + "Seq");
                if (seq != null)
                {
                    var items = seq.Elements(rdf + "li").ToList();
                    if (items.Count >= 3)
                    {
                        for (int i = 0; i < 3; i++)
                            double.TryParse(items[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]);
                        isMultiChannel = true;
                        return true;
                    }
                    if (items.Count == 1 && double.TryParse(items[0].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v1))
                    {
                        values[0] = values[1] = values[2] = v1;
                        return true;
                    }
                }
                if (double.TryParse(elem.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ev))
                {
                    values[0] = values[1] = values[2] = ev;
                    return true;
                }
            }

            return false;
        }

        private static string BuildPrimaryXmp(int secondaryLength)
        {
            return $@"<?xpacket begin=""&#xFEFF;"" id=""W5M0MpCehiHzreSzNTczkc9d""?>
<x:xmpmeta xmlns:x=""adobe:ns:meta/"" x:xmptk=""Adobe XMP Core 5.1.0-jc003"">
  <rdf:RDF xmlns:rdf=""http://www.w3.org/1999/02/22-rdf-syntax-ns#"">
    <rdf:Description rdf:about=""""
        xmlns:hdrgm=""http://ns.adobe.com/hdr-gain-map/1.0/""
        xmlns:Container=""http://ns.google.com/photos/1.0/container/""
        xmlns:Item=""http://ns.google.com/photos/1.0/container/item/""
        hdrgm:Version=""1.0"">
      <Container:Directory>
        <rdf:Seq>
          <rdf:li rdf:parseType=""Resource"">
            <Container:Item Item:Semantic=""Primary"" Item:Mime=""image/jpeg""/>
          </rdf:li>
          <rdf:li rdf:parseType=""Resource"">
            <Container:Item Item:Semantic=""GainMap"" Item:Mime=""image/jpeg"" Item:Length=""{secondaryLength}""/>
          </rdf:li>
        </rdf:Seq>
      </Container:Directory>
    </rdf:Description>
  </rdf:RDF>
</x:xmpmeta>
<?xpacket end=""w""?>";
        }

        private static string BuildSecondaryXmp(GainMapMetadata meta)
        {
            string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
            if (!meta.IsMultiChannel)
            {
                return $@"<?xpacket begin=""&#xFEFF;"" id=""W5M0MpCehiHzreSzNTczkc9d""?>
<x:xmpmeta xmlns:x=""adobe:ns:meta/"" x:xmptk=""Adobe XMP Core 5.1.0-jc003"">
  <rdf:RDF xmlns:rdf=""http://www.w3.org/1999/02/22-rdf-syntax-ns#"">
    <rdf:Description rdf:about=""""
        xmlns:hdrgm=""http://ns.adobe.com/hdr-gain-map/1.0/""
        hdrgm:Version=""1.0""
        hdrgm:GainMapMin=""{F(meta.GainMapMin[0])}""
        hdrgm:GainMapMax=""{F(meta.GainMapMax[0])}""
        hdrgm:Gamma=""{F(meta.Gamma[0])}""
        hdrgm:OffsetSDR=""{F(meta.OffsetSdr[0])}""
        hdrgm:OffsetHDR=""{F(meta.OffsetHdr[0])}""
        hdrgm:HDRCapacityMin=""{F(meta.HdrCapacityMin)}""
        hdrgm:HDRCapacityMax=""{F(meta.HdrCapacityMax)}""
        hdrgm:BaseRenditionIsHDR=""{(meta.BaseRenditionIsHdr ? "True" : "False")}""/>
  </rdf:RDF>
</x:xmpmeta>
<?xpacket end=""w""?>";
            }

            return $@"<?xpacket begin=""&#xFEFF;"" id=""W5M0MpCehiHzreSzNTczkc9d""?>
<x:xmpmeta xmlns:x=""adobe:ns:meta/"" x:xmptk=""Adobe XMP Core 5.1.0-jc003"">
  <rdf:RDF xmlns:rdf=""http://www.w3.org/1999/02/22-rdf-syntax-ns#"">
    <rdf:Description rdf:about=""""
        xmlns:hdrgm=""http://ns.adobe.com/hdr-gain-map/1.0/""
        hdrgm:Version=""1.0""
        hdrgm:HDRCapacityMin=""{F(meta.HdrCapacityMin)}""
        hdrgm:HDRCapacityMax=""{F(meta.HdrCapacityMax)}""
        hdrgm:BaseRenditionIsHDR=""{(meta.BaseRenditionIsHdr ? "True" : "False")}"">
      <hdrgm:GainMapMin><rdf:Seq><rdf:li>{F(meta.GainMapMin[0])}</rdf:li><rdf:li>{F(meta.GainMapMin[1])}</rdf:li><rdf:li>{F(meta.GainMapMin[2])}</rdf:li></rdf:Seq></hdrgm:GainMapMin>
      <hdrgm:GainMapMax><rdf:Seq><rdf:li>{F(meta.GainMapMax[0])}</rdf:li><rdf:li>{F(meta.GainMapMax[1])}</rdf:li><rdf:li>{F(meta.GainMapMax[2])}</rdf:li></rdf:Seq></hdrgm:GainMapMax>
      <hdrgm:Gamma><rdf:Seq><rdf:li>{F(meta.Gamma[0])}</rdf:li><rdf:li>{F(meta.Gamma[1])}</rdf:li><rdf:li>{F(meta.Gamma[2])}</rdf:li></rdf:Seq></hdrgm:Gamma>
      <hdrgm:OffsetSDR><rdf:Seq><rdf:li>{F(meta.OffsetSdr[0])}</rdf:li><rdf:li>{F(meta.OffsetSdr[1])}</rdf:li><rdf:li>{F(meta.OffsetSdr[2])}</rdf:li></rdf:Seq></hdrgm:OffsetSDR>
      <hdrgm:OffsetHDR><rdf:Seq><rdf:li>{F(meta.OffsetHdr[0])}</rdf:li><rdf:li>{F(meta.OffsetHdr[1])}</rdf:li><rdf:li>{F(meta.OffsetHdr[2])}</rdf:li></rdf:Seq></hdrgm:OffsetHDR>
    </rdf:Description>
  </rdf:RDF>
</x:xmpmeta>
<?xpacket end=""w""?>";
        }

        #endregion

        #region JPEG Marker 容器解析与段构建

        private static void ParseJpegContainer(
            byte[] data,
            out byte[] primaryJpeg,
            out byte[] secondaryJpeg,
            out byte[] iccBytes,
            out byte[] exifBytes,
            out string xmpXml,
            out byte[] iso21496)
        {
            primaryJpeg = data;
            secondaryJpeg = null;
            iccBytes = null;
            exifBytes = null;
            xmpXml = null;
            iso21496 = null;

            var iccChunks = new SortedDictionary<int, byte[]>();
            int mpfSecondaryOffset = -1;
            int mpfSecondaryLength = -1;

            int pos = 2;
            int primaryEnd = data.Length;

            while (pos + 1 < data.Length)
            {
                if (data[pos] != 0xFF) break;
                while (pos < data.Length && data[pos] == 0xFF) pos++;
                if (pos >= data.Length) break;
                byte marker = data[pos++];

                if (marker == 0xD9) // EOI
                {
                    primaryEnd = pos;
                    break;
                }
                if (marker == 0xDA) // SOS
                {
                    // 在 SOS 后寻找 Primary 的 EOI（跳过 FF 00 转义和 RST）
                    int scanPos = pos;
                    while (scanPos + 1 < data.Length)
                    {
                        if (data[scanPos] == 0xFF)
                        {
                            byte next = data[scanPos + 1];
                            if (next == 0xD9)
                            {
                                primaryEnd = scanPos + 2;
                                break;
                            }
                            if (next == 0x00 || (next >= 0xD0 && next <= 0xD7) || next == 0xFF)
                            {
                                scanPos += (next == 0xFF ? 1 : 2);
                                continue;
                            }
                        }
                        scanPos++;
                    }
                    break;
                }

                if (pos + 2 > data.Length) break;
                int segLen = ReadBeU16(data, pos);
                int payloadStart = pos + 2;
                int payloadLen = segLen - 2;
                if (payloadLen < 0 || payloadStart + payloadLen > data.Length) break;

                if (marker == 0xE1)
                {
                    if (StartsWith(data, payloadStart, payloadLen, ExifSig))
                    {
                        exifBytes = new byte[payloadLen - ExifSig.Length];
                        Buffer.BlockCopy(data, payloadStart + ExifSig.Length, exifBytes, 0, exifBytes.Length);
                    }
                    else if (StartsWith(data, payloadStart, payloadLen, XmpSig))
                    {
                        xmpXml = Encoding.UTF8.GetString(data, payloadStart + XmpSig.Length, payloadLen - XmpSig.Length).TrimEnd('\0');
                    }
                }
                else if (marker == 0xE2)
                {
                    if (StartsWith(data, payloadStart, payloadLen, IccSig) && payloadLen >= IccSig.Length + 2)
                    {
                        int seqNo = data[payloadStart + IccSig.Length];
                        int chunkOff = payloadStart + IccSig.Length + 2;
                        int chunkLen = payloadLen - IccSig.Length - 2;
                        var chunk = new byte[chunkLen];
                        Buffer.BlockCopy(data, chunkOff, chunk, 0, chunkLen);
                        iccChunks[seqNo] = chunk;
                    }
                    else if (StartsWith(data, payloadStart, payloadLen, Iso21496Sig))
                    {
                        iso21496 = new byte[payloadLen - Iso21496Sig.Length];
                        Buffer.BlockCopy(data, payloadStart + Iso21496Sig.Length, iso21496, 0, iso21496.Length);
                    }
                    else if (StartsWith(data, payloadStart, payloadLen, MpfSig))
                    {
                        int tiffStart = payloadStart + MpfSig.Length;
                        int tiffLen = payloadLen - MpfSig.Length;
                        TryParseMpfSecondary(data, tiffStart, tiffLen, out mpfSecondaryOffset, out mpfSecondaryLength);
                    }
                }

                pos = payloadStart + payloadLen;
            }

            if (iccChunks.Count > 0)
            {
                using (var ms = new MemoryStream())
                {
                    foreach (var kv in iccChunks)
                        ms.Write(kv.Value, 0, kv.Value.Length);
                    iccBytes = ms.ToArray();
                }
            }

            if (primaryEnd < data.Length)
            {
                primaryJpeg = new byte[primaryEnd];
                Buffer.BlockCopy(data, 0, primaryJpeg, 0, primaryEnd);
            }

            if (mpfSecondaryOffset > 0 && mpfSecondaryLength > 0 && mpfSecondaryOffset + mpfSecondaryLength <= data.Length)
            {
                secondaryJpeg = new byte[mpfSecondaryLength];
                Buffer.BlockCopy(data, mpfSecondaryOffset, secondaryJpeg, 0, mpfSecondaryLength);
            }
            else if (primaryEnd < data.Length - 4 && data[primaryEnd] == 0xFF && data[primaryEnd + 1] == 0xD8)
            {
                // 容错：直接截取紧跟在 Primary EOI 后的 Secondary JPEG
                secondaryJpeg = new byte[data.Length - primaryEnd];
                Buffer.BlockCopy(data, primaryEnd, secondaryJpeg, 0, secondaryJpeg.Length);
            }
        }

        private static void TryParseMpfSecondary(byte[] data, int tiffStart, int tiffLen, out int secOffset, out int secLength)
        {
            secOffset = -1;
            secLength = -1;
            if (tiffLen < 8) return;

            bool bigEndian = data[tiffStart] == 'M' && data[tiffStart + 1] == 'M';
            Func<int, ushort> r16 = o => bigEndian
                ? (ushort)((data[o] << 8) | data[o + 1])
                : (ushort)(data[o] | (data[o + 1] << 8));
            Func<int, uint> r32 = o => bigEndian
                ? ((uint)data[o] << 24) | ((uint)data[o + 1] << 16) | ((uint)data[o + 2] << 8) | data[o + 3]
                : (uint)(data[o] | (data[o + 1] << 8) | (data[o + 2] << 16) | (data[o + 3] << 24));

            uint ifdOff = r32(tiffStart + 4);
            int ifdPos = tiffStart + (int)ifdOff;
            if (ifdPos + 2 > tiffStart + tiffLen) return;
            ushort count = r16(ifdPos);
            int ep = ifdPos + 2;

            uint numImages = 0;
            int mpEntryOffset = -1;
            for (int i = 0; i < count && ep + 12 <= tiffStart + tiffLen; i++, ep += 12)
            {
                ushort tag = r16(ep);
                if (tag == 0xB001) numImages = r32(ep + 8);
                else if (tag == 0xB002) mpEntryOffset = tiffStart + (int)r32(ep + 8);
            }

            if (numImages >= 2 && mpEntryOffset > 0 && mpEntryOffset + 32 <= tiffStart + tiffLen)
            {
                // 第 2 个 MP Entry (index = 1, 偏移 +16): attr(4), size(4), dataOffset(4), dep(4)
                int e1 = mpEntryOffset + 16;
                uint size = r32(e1 + 4);
                uint dataOff = r32(e1 + 8);
                int absOff = tiffStart + (int)dataOff;
                if (size > 0 && absOff > 0 && absOff + size <= data.Length)
                {
                    secOffset = absOff;
                    secLength = (int)size;
                }
            }
        }

        private static int FindMpfTiffHeaderOffset(byte[] jpeg)
        {
            int pos = 2;
            while (pos + 4 < jpeg.Length && jpeg[pos] == 0xFF)
            {
                byte marker = jpeg[pos + 1];
                if (marker == 0xDA || marker == 0xD9) break;
                int segLen = ReadBeU16(jpeg, pos + 2);
                int payloadStart = pos + 4;
                int payloadLen = segLen - 2;
                if (marker == 0xE2 && StartsWith(jpeg, payloadStart, payloadLen, MpfSig))
                {
                    return payloadStart + MpfSig.Length;
                }
                pos = payloadStart + payloadLen;
            }
            return -1;
        }

        private static byte[] InjectSegments(byte[] jpeg, List<JpegSegment> newSegments)
        {
            using (var ms = new MemoryStream(jpeg.Length + 8192))
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(0xD8);

                // 先保留原有 APP0 (JFIF)，跳过旧的 ICC / XMP / ISO21496 / MPF / EXIF 避免冲突
                int pos = 2;
                bool inserted = false;
                while (pos + 4 < jpeg.Length && jpeg[pos] == 0xFF)
                {
                    byte marker = jpeg[pos + 1];
                    if (marker == 0xDA || marker == 0xD9)
                    {
                        if (!inserted)
                        {
                            WriteSegments(ms, newSegments);
                            inserted = true;
                        }
                        ms.Write(jpeg, pos, jpeg.Length - pos);
                        return ms.ToArray();
                    }

                    int segLen = ReadBeU16(jpeg, pos + 2);
                    int payloadStart = pos + 4;
                    int payloadLen = segLen - 2;
                    if (payloadStart + payloadLen > jpeg.Length) break;

                    bool skip = false;
                    if (marker == 0xE1 && (StartsWith(jpeg, payloadStart, payloadLen, ExifSig) || StartsWith(jpeg, payloadStart, payloadLen, XmpSig)))
                        skip = true;
                    else if (marker == 0xE2 && (StartsWith(jpeg, payloadStart, payloadLen, IccSig) || StartsWith(jpeg, payloadStart, payloadLen, Iso21496Sig) || StartsWith(jpeg, payloadStart, payloadLen, MpfSig)))
                        skip = true;

                    if (!skip)
                    {
                        ms.Write(jpeg, pos, segLen + 2);
                    }

                    if (!inserted && marker == 0xE0)
                    {
                        WriteSegments(ms, newSegments);
                        inserted = true;
                    }

                    pos = payloadStart + payloadLen;
                }

                if (!inserted) WriteSegments(ms, newSegments);
                if (pos < jpeg.Length) ms.Write(jpeg, pos, jpeg.Length - pos);
                return ms.ToArray();
            }
        }

        private static void WriteSegments(Stream ms, List<JpegSegment> segments)
        {
            foreach (var seg in segments)
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(seg.Marker);
                WriteBeU16(ms, (ushort)(seg.Payload.Length + 2));
                ms.Write(seg.Payload, 0, seg.Payload.Length);
            }
        }

        private static JpegSegment BuildApp1Exif(byte[] exif)
        {
            byte[] payload = new byte[ExifSig.Length + exif.Length];
            Buffer.BlockCopy(ExifSig, 0, payload, 0, ExifSig.Length);
            Buffer.BlockCopy(exif, 0, payload, ExifSig.Length, exif.Length);
            return new JpegSegment { Marker = 0xE1, Payload = payload };
        }

        private static JpegSegment BuildApp1Xmp(string xml)
        {
            byte[] xmlBytes = Encoding.UTF8.GetBytes(xml);
            byte[] payload = new byte[XmpSig.Length + xmlBytes.Length];
            Buffer.BlockCopy(XmpSig, 0, payload, 0, XmpSig.Length);
            Buffer.BlockCopy(xmlBytes, 0, payload, XmpSig.Length, xmlBytes.Length);
            return new JpegSegment { Marker = 0xE1, Payload = payload };
        }

        private static JpegSegment BuildApp2Iso21496(byte[] isoBytes)
        {
            byte[] payload = new byte[Iso21496Sig.Length + isoBytes.Length];
            Buffer.BlockCopy(Iso21496Sig, 0, payload, 0, Iso21496Sig.Length);
            Buffer.BlockCopy(isoBytes, 0, payload, Iso21496Sig.Length, isoBytes.Length);
            return new JpegSegment { Marker = 0xE2, Payload = payload };
        }

        private static List<JpegSegment> BuildApp2IccSegments(byte[] iccBytes)
        {
            const int maxChunkSize = 65533 - 14; // 65535 - 2(len) - 12(sig) - 2(seq/cnt)
            int totalChunks = (iccBytes.Length + maxChunkSize - 1) / maxChunkSize;
            var segs = new List<JpegSegment>(totalChunks);
            for (int i = 0; i < totalChunks; i++)
            {
                int off = i * maxChunkSize;
                int len = Math.Min(maxChunkSize, iccBytes.Length - off);
                byte[] payload = new byte[IccSig.Length + 2 + len];
                Buffer.BlockCopy(IccSig, 0, payload, 0, IccSig.Length);
                payload[IccSig.Length] = (byte)(i + 1);
                payload[IccSig.Length + 1] = (byte)totalChunks;
                Buffer.BlockCopy(iccBytes, off, payload, IccSig.Length + 2, len);
                segs.Add(new JpegSegment { Marker = 0xE2, Payload = payload });
            }
            return segs;
        }

        private static byte[] BuildApp2Mpf(uint primarySize, uint secondarySize, uint secondaryOffsetFromTiffHeader)
        {
            using (var ms = new MemoryStream())
            {
                ms.Write(MpfSig, 0, MpfSig.Length);
                // Big-endian TIFF Header
                ms.WriteByte((byte)'M'); ms.WriteByte((byte)'M');
                WriteBeU16(ms, 0x002A);
                WriteBeU32(ms, 8); // IFD0 offset = 8

                // IFD0: 3 entries (Version 0xB000, NumberOfImages 0xB001, MPEntry 0xB002)
                WriteBeU16(ms, 3);
                // 0xB000: MPFVersion = "0100"
                WriteBeU16(ms, 0xB000); WriteBeU16(ms, 7); WriteBeU32(ms, 4);
                ms.Write(Encoding.ASCII.GetBytes("0100"), 0, 4);
                // 0xB001: NumberOfImages = 2
                WriteBeU16(ms, 0xB001); WriteBeU16(ms, 4); WriteBeU32(ms, 1); WriteBeU32(ms, 2);
                // 0xB002: MPEntry (2 * 16 = 32 bytes at offset 8 + 2 + 36 + 4 = 50)
                WriteBeU16(ms, 0xB002); WriteBeU16(ms, 7); WriteBeU32(ms, 32); WriteBeU32(ms, 50);
                // Next IFD = 0
                WriteBeU32(ms, 0);

                // MP Entry 0: Primary Image
                WriteBeU32(ms, 0x00030000); // Baseline Primary Image
                WriteBeU32(ms, primarySize);
                WriteBeU32(ms, 0); // offset 0
                WriteBeU32(ms, 0);

                // MP Entry 1: Secondary Gain Map Image
                WriteBeU32(ms, 0x00000000);
                WriteBeU32(ms, secondarySize);
                WriteBeU32(ms, secondaryOffsetFromTiffHeader);
                WriteBeU32(ms, 0);

                return ms.ToArray();
            }
        }

        #endregion

        #region UWP BitmapDecoder / BitmapEncoder 辅助

        private static async Task<(float[] Rgba, int Width, int Height, float DpiX, float DpiY)> DecodeJpegPixelsStraightRgbaAsync(byte[] jpegBytes)
        {
            using (var ras = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(jpegBytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                }
                ras.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, ras);
                int w = (int)decoder.PixelWidth;
                int h = (int)decoder.PixelHeight;
                float dpiX = decoder.DpiX > 0 ? (float)decoder.DpiX : 96f;
                float dpiY = decoder.DpiY > 0 ? (float)decoder.DpiY : 96f;

                var pd = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Rgba8,
                    BitmapAlphaMode.Ignore,
                    new BitmapTransform(),
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                byte[] raw = pd.DetachPixelData();
                int count = w * h;
                float[] rgba = new float[count * 4];
                for (int p = 0; p < count; p++)
                {
                    int i = p * 4;
                    rgba[i] = raw[i] / 255.0f;
                    rgba[i + 1] = raw[i + 1] / 255.0f;
                    rgba[i + 2] = raw[i + 2] / 255.0f;
                    rgba[i + 3] = 1.0f;
                }
                return (rgba, w, h, dpiX, dpiY);
            }
        }

        private static async Task<byte[]> EncodeJpegPixelsAsync(float[] rgba, int width, int height, float dpiX, float dpiY, float quality)
        {
            int count = width * height;
            byte[] rgba8 = new byte[count * 4];
            void QuantizeJpegRow(int row)
            {
                int pStart = row * width;
                int pEnd = pStart + width;
                for (int p = pStart; p < pEnd; p++)
                {
                    int i = p * 4;
                    int r = (int)(rgba[i] * 255.0f + 0.5f);
                    int g = (int)(rgba[i + 1] * 255.0f + 0.5f);
                    int b = (int)(rgba[i + 2] * 255.0f + 0.5f);
                    rgba8[i] = (byte)(r <= 0 ? 0 : (r >= 255 ? 255 : r));
                    rgba8[i + 1] = (byte)(g <= 0 ? 0 : (g >= 255 ? 255 : g));
                    rgba8[i + 2] = (byte)(b <= 0 ? 0 : (b >= 255 ? 255 : b));
                    rgba8[i + 3] = 255;
                }
            }
            if (count >= 65536)
            {
                Parallel.For(0, height, QuantizeJpegRow);
            }
            else
            {
                for (int row = 0; row < height; row++) QuantizeJpegRow(row);
            }

            var props = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(quality, Windows.Foundation.PropertyType.Single) }
            };

            using (var ras = new InMemoryRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, props);
                encoder.SetPixelData(
                    BitmapPixelFormat.Rgba8,
                    BitmapAlphaMode.Ignore,
                    (uint)width,
                    (uint)height,
                    dpiX > 0 ? dpiX : 96f,
                    dpiY > 0 ? dpiY : 96f,
                    rgba8);
                await encoder.FlushAsync();

                ras.Seek(0);
                byte[] buf = new byte[ras.Size];
                using (var reader = new DataReader(ras.GetInputStreamAt(0)))
                {
                    await reader.LoadAsync((uint)ras.Size);
                    reader.ReadBytes(buf);
                }
                return buf;
            }
        }

        #endregion

        #region 字节辅助

        private static bool StartsWith(byte[] data, int offset, int length, byte[] prefix)
        {
            if (length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++)
                if (data[offset + i] != prefix[i]) return false;
            return true;
        }

        private static ushort ReadBeU16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
        private static uint ReadBeU32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        private static double ReadBeRationalU(byte[] b, ref int pos)
        {
            uint n = ReadBeU32(b, pos); pos += 4;
            uint d = ReadBeU32(b, pos); pos += 4;
            return d > 0 ? (double)n / d : 0.0;
        }
        private static double ReadBeRationalS(byte[] b, ref int pos)
        {
            int n = (int)ReadBeU32(b, pos); pos += 4;
            uint d = ReadBeU32(b, pos); pos += 4;
            return d > 0 ? (double)n / d : 0.0;
        }

        private static void WriteBeU16(Stream ms, ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }
        private static void WriteBeU32(Stream ms, uint v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)((v >> 16) & 0xFF)); ms.WriteByte((byte)((v >> 8) & 0xFF)); ms.WriteByte((byte)(v & 0xFF)); }
        private static void WriteBeRationalU(Stream ms, double value, uint denom)
        {
            uint n = (uint)Math.Max(0, Math.Min(uint.MaxValue, Math.Round(value * denom)));
            WriteBeU32(ms, n);
            WriteBeU32(ms, denom);
        }
        private static void WriteBeRationalS(Stream ms, double value, uint denom)
        {
            int n = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, Math.Round(value * denom)));
            WriteBeU32(ms, (uint)n);
            WriteBeU32(ms, denom);
        }

        #endregion
    }
}

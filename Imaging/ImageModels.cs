using Microsoft.Graphics.Canvas;
using System;
using System.Globalization;
using Windows.Graphics.DirectX;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// 支持的图像容器格式
    /// </summary>
    public enum ImageFileFormat
    {
        Unknown,
        Jxr,
        Png,
        UltraHdrPng,
        Jpeg,
        UltraHdrJpeg,
        Jxl
    }

    /// <summary>
    /// 工作空间线性 scRGB 像素的亮度参考基准
    /// </summary>
    public enum LuminanceReference
    {
        /// <summary>
        /// 普通 SDR 图像：工作空间 1.0 对应显示器 SDR 参考白点
        /// </summary>
        SdrRelative,

        /// <summary>
        /// Ultra HDR GainMap 图像：工作空间 1.0 对应 SDR 参考白点，大于 1.0 为高光倍率 (Headroom)
        /// </summary>
        HdrRelative,

        /// <summary>
        /// 绝对亮度 HDR 图像（scRGB JXR / PQ PNG / HLG PNG / HDR JXL）：工作空间 1.0 = 80 nits
        /// </summary>
        HdrAbsolute80Nits
    }

    /// <summary>
    /// 源图像的色彩编码描述方式
    /// </summary>
    public enum ColorEncodingKind
    {
        Srgb,
        ScRgbLinear,
        Cicp,
        IccProfile,
        PngGammaChrm
    }

    /// <summary>
    /// ITU-T H.273 / CICP 色彩描述四元组
    /// </summary>
    public struct CicpColorSpace : IEquatable<CicpColorSpace>
    {
        public byte ColorPrimaries;
        public byte TransferCharacteristics;
        public byte MatrixCoefficients;
        public byte VideoFullRangeFlag;

        public CicpColorSpace(byte primaries, byte transfer, byte matrix = 0, byte fullRange = 1)
        {
            ColorPrimaries = primaries;
            TransferCharacteristics = transfer;
            MatrixCoefficients = matrix;
            VideoFullRangeFlag = fullRange;
        }

        public bool IsHdrTransfer => TransferCharacteristics == 16 || TransferCharacteristics == 18;

        public string ToDisplayString()
        {
            string prim = ColorPrimaries switch
            {
                1 => "BT.709",
                5 => "BT.601-625",
                6 => "BT.601-525",
                9 => "BT.2020",
                11 => "DCI-P3",
                12 => "Display P3",
                _ => $"Primaries({ColorPrimaries})"
            };

            string trc = TransferCharacteristics switch
            {
                1 => "BT.709",
                4 => "Gamma 2.2",
                5 => "Gamma 2.8",
                6 => "BT.601",
                8 => "Linear",
                13 => "sRGB",
                14 => "BT.2020-10",
                15 => "BT.2020-12",
                16 => "PQ (ST 2084)",
                17 => "ST 428",
                18 => "HLG (BT.2100)",
                _ => $"Transfer({TransferCharacteristics})"
            };

            return $"{prim} {trc}";
        }

        public bool Equals(CicpColorSpace other) =>
            ColorPrimaries == other.ColorPrimaries &&
            TransferCharacteristics == other.TransferCharacteristics &&
            MatrixCoefficients == other.MatrixCoefficients &&
            VideoFullRangeFlag == other.VideoFullRangeFlag;

        public override bool Equals(object obj) => obj is CicpColorSpace other && Equals(other);

        public override int GetHashCode() =>
            (ColorPrimaries << 24) | (TransferCharacteristics << 16) | (MatrixCoefficients << 8) | VideoFullRangeFlag;

        public static CicpColorSpace Bt2020Pq => new CicpColorSpace(9, 16, 0, 1);
        public static CicpColorSpace Bt2020Hlg => new CicpColorSpace(9, 18, 0, 1);
        public static CicpColorSpace DisplayP3Srgb => new CicpColorSpace(12, 13, 0, 1);
        public static CicpColorSpace Srgb => new CicpColorSpace(1, 13, 0, 1);
    }

    /// <summary>
    /// SMPTE ST 2086 主显示色彩体积元数据 (PNG mDCV)
    /// </summary>
    public struct MasteringDisplayInfo
    {
        public float RedX, RedY;
        public float GreenX, GreenY;
        public float BlueX, BlueY;
        public float WhiteX, WhiteY;
        public float MaxLuminanceNits;
        public float MinLuminanceNits;
        public byte[] RawBytes;

        /// <summary>
        /// 构造标准 BT.2020 D65 主显示信息
        /// </summary>
        public static MasteringDisplayInfo CreateDefaultBt2020(float maxNits = 1000f, float minNits = 0.0001f)
        {
            var info = new MasteringDisplayInfo
            {
                RedX = 0.708f, RedY = 0.292f,
                GreenX = 0.170f, GreenY = 0.797f,
                BlueX = 0.131f, BlueY = 0.046f,
                WhiteX = 0.3127f, WhiteY = 0.3290f,
                MaxLuminanceNits = maxNits,
                MinLuminanceNits = minNits
            };
            info.RawBytes = info.ToPngMdcvBytes();
            return info;
        }

        public byte[] ToPngMdcvBytes()
        {
            if (RawBytes != null && RawBytes.Length == 24)
            {
                var copy = new byte[24];
                Buffer.BlockCopy(RawBytes, 0, copy, 0, 24);
                return copy;
            }

            byte[] data = new byte[24];
            // W3C PNG 3rd Edition mDCV: 按 G, B, R 还是 R, G, B?
            // 注意: PNG mDCV 规定顺序为 Red(0), Green(1), Blue(2) — 不同于 HEVC/SEI 的 G,B,R
            WriteBeU16(data, 0, ClampU16(Math.Round(RedX * 50000.0)));
            WriteBeU16(data, 2, ClampU16(Math.Round(RedY * 50000.0)));
            WriteBeU16(data, 4, ClampU16(Math.Round(GreenX * 50000.0)));
            WriteBeU16(data, 6, ClampU16(Math.Round(GreenY * 50000.0)));
            WriteBeU16(data, 8, ClampU16(Math.Round(BlueX * 50000.0)));
            WriteBeU16(data, 10, ClampU16(Math.Round(BlueY * 50000.0)));
            WriteBeU16(data, 12, ClampU16(Math.Round(WhiteX * 50000.0)));
            WriteBeU16(data, 14, ClampU16(Math.Round(WhiteY * 50000.0)));
            WriteBeU32(data, 16, ClampU32(Math.Round(MaxLuminanceNits * 10000.0)));
            WriteBeU32(data, 20, ClampU32(Math.Round(MinLuminanceNits * 10000.0)));
            return data;
        }

        public static MasteringDisplayInfo FromPngMdcvBytes(byte[] data)
        {
            if (data == null || data.Length != 24)
                throw new ArgumentException("PNG mDCV 数据长度必须为 24 字节");

            var copy = new byte[24];
            Buffer.BlockCopy(data, 0, copy, 0, 24);
            return new MasteringDisplayInfo
            {
                RedX = ReadBeU16(data, 0) / 50000.0f,
                RedY = ReadBeU16(data, 2) / 50000.0f,
                GreenX = ReadBeU16(data, 4) / 50000.0f,
                GreenY = ReadBeU16(data, 6) / 50000.0f,
                BlueX = ReadBeU16(data, 8) / 50000.0f,
                BlueY = ReadBeU16(data, 10) / 50000.0f,
                WhiteX = ReadBeU16(data, 12) / 50000.0f,
                WhiteY = ReadBeU16(data, 14) / 50000.0f,
                MaxLuminanceNits = ReadBeU32(data, 16) / 10000.0f,
                MinLuminanceNits = ReadBeU32(data, 20) / 10000.0f,
                RawBytes = copy
            };
        }

        private static ushort ClampU16(double v) => (ushort)Math.Max(0, Math.Min(65535, v));
        private static uint ClampU32(double v) => (uint)Math.Max(0, Math.Min(uint.MaxValue, v));
        private static ushort ReadBeU16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
        private static uint ReadBeU32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        private static void WriteBeU16(byte[] b, int o, ushort v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)(v & 0xFF); }
        private static void WriteBeU32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)(v & 0xFF); }
    }

    /// <summary>
    /// 内容亮度级信息元数据 (PNG cLLI，按 W3C PNG 3rd Edition 规范以 0.0001 cd/m² 为单位编码)
    /// </summary>
    public struct ContentLightLevelInfo
    {
        public float MaxCllNits;
        public float MaxFallNits;

        public byte[] ToPngClliBytes()
        {
            byte[] data = new byte[8];
            uint maxCll = (uint)Math.Max(0, Math.Min(uint.MaxValue, Math.Round(MaxCllNits * 10000.0)));
            uint maxFall = (uint)Math.Max(0, Math.Min(uint.MaxValue, Math.Round(MaxFallNits * 10000.0)));
            data[0] = (byte)(maxCll >> 24);
            data[1] = (byte)(maxCll >> 16);
            data[2] = (byte)(maxCll >> 8);
            data[3] = (byte)(maxCll & 0xFF);
            data[4] = (byte)(maxFall >> 24);
            data[5] = (byte)(maxFall >> 16);
            data[6] = (byte)(maxFall >> 8);
            data[7] = (byte)(maxFall & 0xFF);
            return data;
        }

        public static ContentLightLevelInfo FromPngClliBytes(byte[] data)
        {
            if (data == null || data.Length != 8)
                throw new ArgumentException("PNG cLLI 数据长度必须为 8 字节");

            uint maxCll = ((uint)data[0] << 24) | ((uint)data[1] << 16) | ((uint)data[2] << 8) | data[3];
            uint maxFall = ((uint)data[4] << 24) | ((uint)data[5] << 16) | ((uint)data[6] << 8) | data[7];
            return new ContentLightLevelInfo
            {
                MaxCllNits = maxCll / 10000.0f,
                MaxFallNits = maxFall / 10000.0f
            };
        }
    }

    /// <summary>
    /// Ultra HDR / ISO 21496-1 Gain Map 元数据
    /// </summary>
    public class GainMapMetadata
    {
        public double[] GainMapMin { get; set; } = new[] { 0.0, 0.0, 0.0 };
        public double[] GainMapMax { get; set; } = new[] { 1.0, 1.0, 1.0 };
        public double[] Gamma { get; set; } = new[] { 1.0, 1.0, 1.0 };
        public double[] OffsetSdr { get; set; } = new[] { 1.0 / 64.0, 1.0 / 64.0, 1.0 / 64.0 };
        public double[] OffsetHdr { get; set; } = new[] { 1.0 / 64.0, 1.0 / 64.0, 1.0 / 64.0 };
        public double HdrCapacityMin { get; set; } = 0.0;
        public double HdrCapacityMax { get; set; } = 1.0;
        public bool BaseRenditionIsHdr { get; set; } = false;
        public bool UseBaseColorSpace { get; set; } = true;
        public bool IsMultiChannel { get; set; } = false;
        public int GainMapWidth { get; set; }
        public int GainMapHeight { get; set; }
        public byte[] AlternateColorIcc { get; set; }

        public GainMapMetadata Clone()
        {
            return new GainMapMetadata
            {
                GainMapMin = (double[])GainMapMin.Clone(),
                GainMapMax = (double[])GainMapMax.Clone(),
                Gamma = (double[])Gamma.Clone(),
                OffsetSdr = (double[])OffsetSdr.Clone(),
                OffsetHdr = (double[])OffsetHdr.Clone(),
                HdrCapacityMin = HdrCapacityMin,
                HdrCapacityMax = HdrCapacityMax,
                BaseRenditionIsHdr = BaseRenditionIsHdr,
                UseBaseColorSpace = UseBaseColorSpace,
                IsMultiChannel = IsMultiChannel,
                GainMapWidth = GainMapWidth,
                GainMapHeight = GainMapHeight,
                AlternateColorIcc = AlternateColorIcc != null ? (byte[])AlternateColorIcc.Clone() : null
            };
        }
    }

    /// <summary>
    /// 源 JXL 文件的编码与色彩描述参数，用于保真回写
    /// </summary>
    public class JxlSourceMetadata
    {
        public uint BitsPerSample { get; set; } = 8;
        public uint ExponentBitsPerSample { get; set; } = 0;
        public float IntensityTarget { get; set; } = 0f;
        public float MinNits { get; set; } = 0f;
        public bool UsesOriginalProfile { get; set; } = false;
        public bool RelativeToMaxDisplay { get; set; } = false;
        public float LinearBelow { get; set; } = 0f;
        public bool HasAlpha { get; set; } = false;
        public bool AlphaPremultiplied { get; set; } = false;
        public uint AlphaBits { get; set; } = 0;
        public uint AlphaExponentBits { get; set; } = 0;
        public bool HasEncodedColorProfile { get; set; } = false;
        public int ColorSpace { get; set; }
        public int WhitePoint { get; set; }
        public double[] WhitePointXy { get; set; } = new double[2];
        public int Primaries { get; set; }
        public double[] PrimariesRedXy { get; set; } = new double[2];
        public double[] PrimariesGreenXy { get; set; } = new double[2];
        public double[] PrimariesBlueXy { get; set; } = new double[2];
        public int TransferFunction { get; set; }
        public double Gamma { get; set; }
        public int RenderingIntent { get; set; }
        public byte[] RawExifBytes { get; set; }
        public byte[] RawXmpBytes { get; set; }
        public byte[] RawGainMapBox { get; set; }

        public JxlSourceMetadata Clone()
        {
            return new JxlSourceMetadata
            {
                BitsPerSample = BitsPerSample,
                ExponentBitsPerSample = ExponentBitsPerSample,
                IntensityTarget = IntensityTarget,
                MinNits = MinNits,
                UsesOriginalProfile = UsesOriginalProfile,
                RelativeToMaxDisplay = RelativeToMaxDisplay,
                LinearBelow = LinearBelow,
                HasAlpha = HasAlpha,
                AlphaPremultiplied = AlphaPremultiplied,
                AlphaBits = AlphaBits,
                AlphaExponentBits = AlphaExponentBits,
                HasEncodedColorProfile = HasEncodedColorProfile,
                ColorSpace = ColorSpace,
                WhitePoint = WhitePoint,
                WhitePointXy = (double[])WhitePointXy.Clone(),
                Primaries = Primaries,
                PrimariesRedXy = (double[])PrimariesRedXy.Clone(),
                PrimariesGreenXy = (double[])PrimariesGreenXy.Clone(),
                PrimariesBlueXy = (double[])PrimariesBlueXy.Clone(),
                TransferFunction = TransferFunction,
                Gamma = Gamma,
                RenderingIntent = RenderingIntent,
                RawExifBytes = RawExifBytes != null ? (byte[])RawExifBytes.Clone() : null,
                RawXmpBytes = RawXmpBytes != null ? (byte[])RawXmpBytes.Clone() : null,
                RawGainMapBox = RawGainMapBox != null ? (byte[])RawGainMapBox.Clone() : null
            };
        }
    }

    /// <summary>
    /// 从 HDR 重算 SDR 基础层时的参考白点基准
    /// </summary>
    public enum SdrReferenceWhiteMode
    {
        /// <summary>跟随当前 Windows HDR 显示器系统 SDR 内容亮度（非 HDR 屏回退 203 nits）</summary>
        SystemSdrWhite = 0,
        /// <summary>固定使用 ITU-R BT.2408 标准 203 nits</summary>
        Standard203Nits = 1
    }

    /// <summary>
    /// Ultra HDR 独立 SDR 层显示效果调节参数（仅作用于 SDR Base 层，HDR 层保持不变）
    /// </summary>
    public sealed class UltraHdrSdrLayerSettings
    {
        /// <summary>
        /// 是否优先基于原图自带的 SDR Base 层进行调节（仅 Ultra HDR 原图有效）
        /// </summary>
        public bool UseOriginalSdrBase { get; set; } = true;

        /// <summary>
        /// 从 HDR 重算 SDR 层时的参考白点基准（默认跟随系统 SDR 内容亮度）
        /// </summary>
        public SdrReferenceWhiteMode ReferenceWhiteMode { get; set; } = SdrReferenceWhiteMode.SystemSdrWhite;

        /// <summary>
        /// 是否保护 SDR 区间 [0, 1] 1:1 恒等不变（类似 macOS 截图，超出 1.0 直接截切，纯白保持 255）
        /// </summary>
        public bool PreserveSdrUnchanged { get; set; } = true;

        /// <summary>
        /// SDR 层曝光偏移 (EV)，范围建议 -2.0 ~ +2.0
        /// </summary>
        public float ExposureEv { get; set; } = 0.0f;

        /// <summary>
        /// SDR 层对比度（sRGB 感官中灰 0.5 枢轴），范围建议 0.5 ~ 1.5
        /// </summary>
        public float Contrast { get; set; } = 1.0f;

        /// <summary>
        /// SDR 层饱和度（BT.709 亮度线性插值），范围建议 0.0 ~ 2.0
        /// </summary>
        public float Saturation { get; set; } = 1.0f;

        /// <summary>
        /// 从 HDR 重算 SDR 层时的高光滚降膝点，范围建议 0.50 ~ 1.00
        /// </summary>
        public float HighlightRollOffKnee { get; set; } = 0.95f;

        public bool IsDefaultAdjustment =>
            ReferenceWhiteMode == SdrReferenceWhiteMode.SystemSdrWhite &&
            PreserveSdrUnchanged &&
            Math.Abs(ExposureEv) < 1e-4f &&
            Math.Abs(Contrast - 1.0f) < 1e-4f &&
            Math.Abs(Saturation - 1.0f) < 1e-4f &&
            Math.Abs(HighlightRollOffKnee - 0.95f) < 1e-4f;

        public UltraHdrSdrLayerSettings Clone() => new UltraHdrSdrLayerSettings
        {
            UseOriginalSdrBase = UseOriginalSdrBase,
            ReferenceWhiteMode = ReferenceWhiteMode,
            PreserveSdrUnchanged = PreserveSdrUnchanged,
            ExposureEv = ExposureEv,
            Contrast = Contrast,
            Saturation = Saturation,
            HighlightRollOffKnee = HighlightRollOffKnee
        };

        public void Reset()
        {
            UseOriginalSdrBase = true;
            ReferenceWhiteMode = SdrReferenceWhiteMode.SystemSdrWhite;
            PreserveSdrUnchanged = true;
            ExposureEv = 0.0f;
            Contrast = 1.0f;
            Saturation = 1.0f;
            HighlightRollOffKnee = 0.95f;
        }
    }

    /// <summary>
    /// 图像完整色彩与动态范围元数据
    /// </summary>
    public class ImageColorInfo
    {
        public ColorEncodingKind Kind { get; set; } = ColorEncodingKind.Srgb;
        public LuminanceReference LuminanceReference { get; set; } = LuminanceReference.SdrRelative;
        public bool IsHdr { get; set; } = false;
        public int BitDepth { get; set; } = 8;
        public bool IsFloatingPoint { get; set; } = false;
        public CicpColorSpace? Cicp { get; set; }
        public byte[] IccProfileBytes { get; set; }
        public string IccProfileDescription { get; set; }
        public bool HasSrgbIntentChunk { get; set; }
        public byte SrgbIntent { get; set; }
        public double? PngGamma { get; set; }
        /// <summary>
        /// wx, wy, rx, ry, gx, gy, bx, by
        /// </summary>
        public double[] PngChrm { get; set; }
        public MasteringDisplayInfo? MasteringDisplay { get; set; }
        public ContentLightLevelInfo? ContentLightLevel { get; set; }
        public GainMapMetadata GainMap { get; set; }
        public JxlSourceMetadata JxlMetadata { get; set; }
        /// <summary>
        /// JXR 源像素格式 GUID
        /// </summary>
        public Guid? JxrPixelFormatGuid { get; set; }
        /// <summary>
        /// 由像素扫描与元数据共同估算的峰值亮度（nits），用于 HDR Tone Mapping
        /// </summary>
        public float EstimatedMaxLuminanceNits { get; set; } = 80f;
        /// <summary>
        /// 对于 Ultra HDR GainMap 图像，估算的最大高光倍率 (Headroom, linear)
        /// </summary>
        public float EstimatedMaxHeadroom { get; set; } = 1.0f;

        /// <summary>
        /// 人类可读的色彩空间与位深摘要
        /// </summary>
        public string DisplaySummary
        {
            get
            {
                string space;
                if (GainMap != null)
                {
                    string baseDesc = !string.IsNullOrEmpty(IccProfileDescription)
                        ? IccProfileDescription
                        : (Cicp.HasValue ? Cicp.Value.ToDisplayString() : "sRGB");
                    space = $"Ultra HDR GainMap ({baseDesc})";
                }
                else
                {
                    space = Kind switch
                    {
                        ColorEncodingKind.ScRgbLinear => "scRGB Linear",
                        ColorEncodingKind.Cicp when Cicp.HasValue => Cicp.Value.ToDisplayString(),
                        ColorEncodingKind.IccProfile => !string.IsNullOrEmpty(IccProfileDescription) ? $"{IccProfileDescription} (ICC)" : "ICC Profile",
                        ColorEncodingKind.PngGammaChrm => PngGamma.HasValue
                            ? string.Format(CultureInfo.InvariantCulture, "Gamma {0:F2} + cHRM", 1.0 / PngGamma.Value)
                            : "Custom cHRM",
                        _ => "sRGB"
                    };
                }

                string depth = IsFloatingPoint ? $"FP{BitDepth}" : $"{BitDepth}-bit";
                string dr = IsHdr ? "HDR" : "SDR";
                return $"{space} ({dr} {depth})";
            }
        }

        public ImageColorInfo Clone()
        {
            return new ImageColorInfo
            {
                Kind = Kind,
                LuminanceReference = LuminanceReference,
                IsHdr = IsHdr,
                BitDepth = BitDepth,
                IsFloatingPoint = IsFloatingPoint,
                Cicp = Cicp,
                IccProfileBytes = IccProfileBytes != null ? (byte[])IccProfileBytes.Clone() : null,
                IccProfileDescription = IccProfileDescription,
                HasSrgbIntentChunk = HasSrgbIntentChunk,
                SrgbIntent = SrgbIntent,
                PngGamma = PngGamma,
                PngChrm = PngChrm != null ? (double[])PngChrm.Clone() : null,
                MasteringDisplay = MasteringDisplay,
                ContentLightLevel = ContentLightLevel,
                GainMap = GainMap?.Clone(),
                JxlMetadata = JxlMetadata?.Clone(),
                JxrPixelFormatGuid = JxrPixelFormatGuid,
                EstimatedMaxLuminanceNits = EstimatedMaxLuminanceNits,
                EstimatedMaxHeadroom = EstimatedMaxHeadroom
            };
        }
    }

    /// <summary>
    /// 已加载到工作空间的图像文档。
    /// 工作空间像素统一为 Straight Alpha、32-bit float RGBA、BT.709/scRGB 线性光。
    /// </summary>
    public sealed class LoadedImageDocument : IDisposable
    {
        public ImageFileFormat OriginalFormat { get; set; }
        public string SourceFilePath { get; set; }
        public int PixelWidth { get; private set; }
        public int PixelHeight { get; private set; }
        public float DpiX { get; set; } = 96f;
        public float DpiY { get; set; } = 96f;
        public bool HasAlpha { get; set; }
        public ImageColorInfo ColorInfo { get; set; } = new ImageColorInfo();
        public byte[] ExifBytes { get; set; }
        public byte[] RawXmpBytes { get; set; }

        /// <summary>
        /// 32-bit float Straight Alpha RGBA，BT.709/scRGB 线性光，长度 = PixelWidth * PixelHeight * 4
        /// </summary>
        public float[] WorkingLinearRgba { get; private set; }

        /// <summary>
        /// Ultra HDR 原图自带的 SDR Base 层像素（BT.709 线性光，Straight Alpha）；非 Ultra HDR 原图为 null
        /// </summary>
        public float[] OriginalSdrBaseLinearRgba { get; private set; }

        /// <summary>
        /// Ultra HDR 独立 SDR 层显示效果调节参数
        /// </summary>
        public UltraHdrSdrLayerSettings SdrLayerSettings { get; set; } = new UltraHdrSdrLayerSettings();

        /// <summary>
        /// 是否在画布上临时预览 SDR 层（仅影响显示，不改变工作空间 HDR 像素）
        /// </summary>
        public bool PreviewSdrLayer { get; set; } = false;

        /// <summary>
        /// 设置或清空原图自带的 SDR Base 层像素（BT.709 线性光，Straight Alpha）
        /// </summary>
        public void SetOriginalSdrBase(float[] sdrLinearStraightRgba)
        {
            if (sdrLinearStraightRgba != null && sdrLinearStraightRgba.Length != PixelWidth * PixelHeight * 4)
                throw new ArgumentException($"SDR 基础层像素数组长度不匹配: 期望 {PixelWidth * PixelHeight * 4}，实际 {sdrLinearStraightRgba.Length}");
            OriginalSdrBaseLinearRgba = sdrLinearStraightRgba;
        }

        /// <summary>
        /// Win2D GPU 原图纹理（R16G16B16A16Float, Premultiplied Alpha, 96 DPI）
        /// </summary>
        public CanvasBitmap WorkingGpuBitmap { get; private set; }

        /// <summary>
        /// 干笔迹（含荧光笔）合成后的 HDR/SDR 预览纹理；无笔迹时为 null
        /// </summary>
        public CanvasBitmap PreviewGpuBitmap { get; private set; }

        private bool _ownsPreviewGpuBitmap = true;

        /// <summary>
        /// 当前应显示在画布上的 GPU 纹理（有笔迹合成预览时优先使用 PreviewGpuBitmap）
        /// </summary>
        public CanvasBitmap ActiveDisplayGpuBitmap => PreviewGpuBitmap ?? WorkingGpuBitmap;

        private bool _disposed;

        public LoadedImageDocument(
            ImageFileFormat format,
            int width,
            int height,
            float[] linearStraightRgba,
            ImageColorInfo colorInfo,
            CanvasDevice device,
            bool calculateLuminanceStats = true)
        {
            OriginalFormat = format;
            ColorInfo = colorInfo ?? new ImageColorInfo();
            UpdateWorkingPixels(linearStraightRgba, width, height, device, calculateLuminanceStats);
        }

        /// <summary>
        /// 更新工作空间像素缓冲、重建 GPU 纹理并可选重算峰值亮度/MaxCLL/MaxFALL
        /// </summary>
        public void UpdateWorkingPixels(
            float[] linearStraightRgba,
            int width,
            int height,
            CanvasDevice device,
            bool calculateLuminanceStats = true)
        {
            if (linearStraightRgba == null) throw new ArgumentNullException(nameof(linearStraightRgba));
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException("图像尺寸必须大于 0");
            if (linearStraightRgba.Length != width * height * 4)
                throw new ArgumentException($"像素数组长度不匹配: 期望 {width * height * 4}，实际 {linearStraightRgba.Length}");

            WorkingLinearRgba = linearStraightRgba;
            PixelWidth = width;
            PixelHeight = height;

            // 原图像素变动时清理旧预览合成纹理
            if (_ownsPreviewGpuBitmap) PreviewGpuBitmap?.Dispose();
            PreviewGpuBitmap = null;
            _ownsPreviewGpuBitmap = true;

            if (calculateLuminanceStats)
            {
                RecalculateLuminanceStats();
            }

            if (device != null)
            {
                RebuildGpuBitmap(device);
            }
        }

        /// <summary>
        /// 依据当前工作空间线性像素重建 Win2D FP16 Premultiplied 纹理
        /// </summary>
        public void RebuildGpuBitmap(CanvasDevice device)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            var oldBitmap = WorkingGpuBitmap;

            byte[] fp16Premul = ColorMath.PackLinearStraightToFp16Premul(WorkingLinearRgba, PixelWidth, PixelHeight);
            WorkingGpuBitmap = CanvasBitmap.CreateFromBytes(
                device,
                fp16Premul,
                PixelWidth,
                PixelHeight,
                DirectXPixelFormat.R16G16B16A16Float,
                96.0f,
                CanvasAlphaMode.Premultiplied);

            oldBitmap?.Dispose();
        }

        /// <summary>
        /// 从工作空间线性像素重新计算峰值亮度、Headroom、MaxCLL 和 MaxFALL
        /// </summary>
        public void RecalculateLuminanceStats()
        {
            if (WorkingLinearRgba == null || PixelWidth <= 0 || PixelHeight <= 0)
                return;

            double maxChannel = 0.0;
            double sumY = 0.0;
            int pixelCount = PixelWidth * PixelHeight;
            float[] px = WorkingLinearRgba;

            for (int i = 0; i < px.Length; i += 4)
            {
                float r = px[i];
                float g = px[i + 1];
                float b = px[i + 2];
                double cMax = Math.Max(r, Math.Max(g, b));
                if (cMax > maxChannel) maxChannel = cMax;
                double y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                if (y > 0) sumY += y;
            }

            if (ColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits)
            {
                float maxNits = (float)Math.Max(80.0, maxChannel * 80.0);
                float fallNits = (float)Math.Max(0.0, (sumY / pixelCount) * 80.0);
                ColorInfo.EstimatedMaxLuminanceNits = maxNits;
                ColorInfo.ContentLightLevel = new ContentLightLevelInfo
                {
                    MaxCllNits = maxNits,
                    MaxFallNits = fallNits
                };
            }
            else if (ColorInfo.LuminanceReference == LuminanceReference.HdrRelative)
            {
                float maxHeadroom = (float)Math.Max(1.0, maxChannel);
                ColorInfo.EstimatedMaxHeadroom = maxHeadroom;
                ColorInfo.EstimatedMaxLuminanceNits = maxHeadroom * 203.0f;
            }
            else
            {
                ColorInfo.EstimatedMaxHeadroom = 1.0f;
                ColorInfo.EstimatedMaxLuminanceNits = 80.0f;
            }
        }

        /// <summary>
        /// 更新干笔迹合成后的预览 GPU 纹理；传入 null 表示恢复显示原图 WorkingGpuBitmap
        /// </summary>
        public void UpdatePreviewBitmap(float[] compositedLinearStraightRgba, CanvasDevice device)
        {
            if (compositedLinearStraightRgba == null || device == null)
            {
                SetPreviewGpuBitmap(null);
                return;
            }

            if (compositedLinearStraightRgba.Length != PixelWidth * PixelHeight * 4)
                throw new ArgumentException($"预览像素数组长度不匹配: 期望 {PixelWidth * PixelHeight * 4}，实际 {compositedLinearStraightRgba.Length}");

            byte[] fp16Premul = ColorMath.PackLinearStraightToFp16Premul(compositedLinearStraightRgba, PixelWidth, PixelHeight);
            var bmp = CanvasBitmap.CreateFromBytes(
                device,
                fp16Premul,
                PixelWidth,
                PixelHeight,
                DirectXPixelFormat.R16G16B16A16Float,
                96.0f,
                CanvasAlphaMode.Premultiplied);
            SetPreviewGpuBitmap(bmp);
        }

        /// <summary>
        /// 设置预览纹理；takeOwnership=true 时由文档接管并在替换/释放时 Dispose，false 时由调用方（如渲染器缓存）负责生命周期
        /// </summary>
        public void SetPreviewGpuBitmap(CanvasBitmap gpuBitmap, bool takeOwnership = true)
        {
            var oldPreview = PreviewGpuBitmap;
            bool oldOwned = _ownsPreviewGpuBitmap;
            if (ReferenceEquals(oldPreview, gpuBitmap))
            {
                _ownsPreviewGpuBitmap = takeOwnership;
                return;
            }
            PreviewGpuBitmap = gpuBitmap;
            _ownsPreviewGpuBitmap = takeOwnership;
            if (oldOwned) oldPreview?.Dispose();
        }

        /// <summary>
        /// 确保存在可局部更新的 PreviewGpuBitmap（用于实时荧光笔拖拽增量渲染）
        /// </summary>
        public void EnsurePreviewBitmap(float[] initialLinearStraightRgba, CanvasDevice device)
        {
            if (PreviewGpuBitmap != null) return;
            UpdatePreviewBitmap(initialLinearStraightRgba, device);
        }

        /// <summary>
        /// 局部更新 PreviewGpuBitmap 的指定像素矩形区域（零整图上传开销）
        /// </summary>
        public void UpdatePreviewRegion(float[] regionLinearStraightRgba, int left, int top, int width, int height)
        {
            if (PreviewGpuBitmap == null)
                throw new InvalidOperationException("PreviewGpuBitmap 尚未初始化");
            if (width <= 0 || height <= 0) return;
            if (left < 0 || top < 0 || left + width > PixelWidth || top + height > PixelHeight)
                throw new ArgumentOutOfRangeException("局部更新区域超出图像范围");
            if (regionLinearStraightRgba == null || regionLinearStraightRgba.Length != width * height * 4)
                throw new ArgumentException("局部区域像素数组长度不匹配");

            byte[] subFp16 = ColorMath.PackLinearStraightToFp16Premul(regionLinearStraightRgba, width, height);
            PreviewGpuBitmap.SetPixelBytes(subFp16, left, top, width, height);
        }

        /// <summary>
        /// 释放托管 CPU 像素数组以大幅降低常驻内存，仅保留 GPU FP16 纹理用于显示与按需回读（适用于只读展示的贴图窗口）。
        /// </summary>
        public void ReleaseCpuPixelsKeepGpu(bool releaseOriginalSdrBase = false)
        {
            if (WorkingGpuBitmap == null) return;
            WorkingLinearRgba = null;
            if (releaseOriginalSdrBase)
            {
                OriginalSdrBaseLinearRgba = null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsPreviewGpuBitmap) PreviewGpuBitmap?.Dispose();
            PreviewGpuBitmap = null;
            _ownsPreviewGpuBitmap = true;
            WorkingGpuBitmap?.Dispose();
            WorkingGpuBitmap = null;
            WorkingLinearRgba = null;
            OriginalSdrBaseLinearRgba = null;
            ExifBytes = null;
        }
    }
}

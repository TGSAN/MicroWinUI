using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using System;
using System.Collections.Generic;
using System.Text;
using Windows.Graphics.DirectX;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// ICC 曲线抽象（支持 curv 与 para）
    /// </summary>
    public sealed class IccToneCurve
    {
        private readonly double[] _lut;
        private readonly double _gamma;
        private readonly int _paraType;
        private readonly double[] _para;

        private IccToneCurve(double gamma, double[] lut = null, int paraType = -1, double[] para = null)
        {
            _gamma = gamma;
            _lut = lut;
            _paraType = paraType;
            _para = para;
        }

        public bool IsIdentity => _lut == null && _para == null && Math.Abs(_gamma - 1.0) < 1e-6;

        public static IccToneCurve Identity => new IccToneCurve(1.0);
        public static IccToneCurve FromGamma(double gamma) => new IccToneCurve(gamma);
        public static IccToneCurve FromLut(double[] lut) => new IccToneCurve(1.0, lut);
        public static IccToneCurve FromParametric(int type, double[] p) => new IccToneCurve(1.0, null, type, p);

        /// <summary>
        /// 正向 TRC：编码值 [0..1] -> 线性值 [0..1]（对超过范围的值做符号扩展）
        /// </summary>
        public double Evaluate(double v)
        {
            if (IsIdentity) return v;
            double sign = v < 0 ? -1.0 : 1.0;
            double x = Math.Abs(v);

            if (_lut != null)
            {
                if (x >= 1.0) return sign * _lut[_lut.Length - 1];
                double pos = x * (_lut.Length - 1);
                int idx = (int)pos;
                if (idx >= _lut.Length - 1) return sign * _lut[_lut.Length - 1];
                double frac = pos - idx;
                return sign * (_lut[idx] * (1.0 - frac) + _lut[idx + 1] * frac);
            }

            if (_para != null)
            {
                return sign * EvalPara(_paraType, _para, x);
            }

            return sign * Math.Pow(x, _gamma);
        }

        /// <summary>
        /// 反向 TRC：线性值 [0..1] -> 编码值 [0..1]
        /// </summary>
        public double EvaluateInverse(double y)
        {
            if (IsIdentity) return y;
            double sign = y < 0 ? -1.0 : 1.0;
            double target = Math.Abs(y);

            if (_lut != null)
            {
                int n = _lut.Length;
                if (target <= _lut[0]) return 0.0;
                if (target >= _lut[n - 1]) return sign;
                int lo = 0, hi = n - 1;
                while (lo + 1 < hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (_lut[mid] <= target) lo = mid;
                    else hi = mid;
                }
                double span = _lut[hi] - _lut[lo];
                double t = span > 1e-12 ? (lo + (target - _lut[lo]) / span) / (n - 1) : (double)lo / (n - 1);
                return sign * t;
            }

            if (_para != null)
            {
                return sign * EvalParaInverse(_paraType, _para, target);
            }

            return sign * Math.Pow(target, 1.0 / _gamma);
        }

        private static double EvalPara(int type, double[] p, double x)
        {
            switch (type)
            {
                case 0: // Y = X^g
                    return Math.Pow(x, p[0]);
                case 1: // Y = (aX + b)^g if X >= -b/a else 0
                {
                    double g = p[0], a = p[1], b = p[2];
                    return x >= -b / a ? Math.Pow(Math.Max(0, a * x + b), g) : 0.0;
                }
                case 2: // Y = (aX + b)^g + c if X >= -b/a else c
                {
                    double g = p[0], a = p[1], b = p[2], c = p[3];
                    return x >= -b / a ? Math.Pow(Math.Max(0, a * x + b), g) + c : c;
                }
                case 3: // Y = (aX + b)^g if X >= d else cX
                {
                    double g = p[0], a = p[1], b = p[2], c = p[3], d = p[4];
                    return x >= d ? Math.Pow(Math.Max(0, a * x + b), g) : c * x;
                }
                case 4: // Y = (aX + b)^g + e if X >= d else cX + f
                {
                    double g = p[0], a = p[1], b = p[2], c = p[3], d = p[4], e = p[5], f = p[6];
                    return x >= d ? Math.Pow(Math.Max(0, a * x + b), g) + e : c * x + f;
                }
                default:
                    return x;
            }
        }

        private static double EvalParaInverse(int type, double[] p, double y)
        {
            switch (type)
            {
                case 0:
                    return Math.Pow(y, 1.0 / p[0]);
                case 1:
                {
                    double g = p[0], a = p[1], b = p[2];
                    return y <= 0 ? 0.0 : (Math.Pow(y, 1.0 / g) - b) / a;
                }
                case 2:
                {
                    double g = p[0], a = p[1], b = p[2], c = p[3];
                    return y <= c ? 0.0 : (Math.Pow(y - c, 1.0 / g) - b) / a;
                }
                case 3:
                {
                    double g = p[0], a = p[1], b = p[2], c = p[3], d = p[4];
                    double threshold = c * d;
                    if (y < threshold) return Math.Abs(c) > 1e-12 ? y / c : 0.0;
                    return (Math.Pow(Math.Max(0, y), 1.0 / g) - b) / a;
                }
                case 4:
                {
                    double g = p[0], a = p[1], b = p[2], c = p[3], d = p[4], e = p[5], f = p[6];
                    double threshold = c * d + f;
                    if (y < threshold) return Math.Abs(c) > 1e-12 ? (y - f) / c : 0.0;
                    return (Math.Pow(Math.Max(0, y - e), 1.0 / g) - b) / a;
                }
                default:
                    return y;
            }
        }
    }

    /// <summary>
    /// 解析后的 ICC 色彩配置文件信息
    /// </summary>
    public sealed class ParsedIccProfile
    {
        public byte[] RawBytes { get; set; }
        public string Description { get; set; }
        public string ColorSpaceSignature { get; set; }
        public string PcsSignature { get; set; }
        public CicpColorSpace? Cicp { get; set; }
        public bool IsMatrixShaper { get; set; }
        public bool HasLut { get; set; }
        public bool IsLikelyHdr { get; set; }
        public bool IsLikelyLinear { get; set; }
        public Matrix3x3D ToBt709 { get; set; } = Matrix3x3D.Identity;
        public Matrix3x3D FromBt709 { get; set; } = Matrix3x3D.Identity;
        public IccToneCurve RedTrc { get; set; }
        public IccToneCurve GreenTrc { get; set; }
        public IccToneCurve BlueTrc { get; set; }
    }

    /// <summary>
    /// 纯 C# ICC v2/v4 解析器与高精度转换器（Matrix+TRC 走双精度 CPU，CLUT 走 Win2D ColorManagementEffect）
    /// </summary>
    public static class IccProfileParser
    {
        public static ParsedIccProfile Parse(byte[] iccBytes)
        {
            if (iccBytes == null || iccBytes.Length < 132)
                return null;

            var profile = new ParsedIccProfile
            {
                RawBytes = iccBytes,
                ColorSpaceSignature = Encoding.ASCII.GetString(iccBytes, 16, 4),
                PcsSignature = Encoding.ASCII.GetString(iccBytes, 20, 4)
            };

            uint tagCount = ReadBeU32(iccBytes, 128);
            var tags = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);
            int pos = 132;
            for (uint i = 0; i < tagCount && pos + 12 <= iccBytes.Length; i++, pos += 12)
            {
                string sig = Encoding.ASCII.GetString(iccBytes, pos, 4);
                int offset = (int)ReadBeU32(iccBytes, pos + 4);
                int length = (int)ReadBeU32(iccBytes, pos + 8);
                if (offset >= 0 && length >= 0 && offset + length <= iccBytes.Length)
                {
                    tags[sig] = (offset, length);
                }
            }

            if (tags.TryGetValue("desc", out var descTag))
                profile.Description = ParseDescriptionTag(iccBytes, descTag.Offset, descTag.Length);

            if (tags.TryGetValue("cicp", out var cicpTag) && cicpTag.Length >= 12)
            {
                string typeSig = Encoding.ASCII.GetString(iccBytes, cicpTag.Offset, 4);
                if (typeSig == "cicp")
                {
                    byte cp = iccBytes[cicpTag.Offset + 8];
                    byte tc = iccBytes[cicpTag.Offset + 9];
                    byte mc = iccBytes[cicpTag.Offset + 10];
                    byte fr = iccBytes[cicpTag.Offset + 11];
                    profile.Cicp = new CicpColorSpace(cp, tc, mc, fr);
                    profile.IsLikelyHdr = profile.Cicp.Value.IsHdrTransfer;
                }
            }

            profile.HasLut = tags.ContainsKey("A2B0") || tags.ContainsKey("B2A0");

            if (!string.IsNullOrEmpty(profile.Description))
            {
                string lower = profile.Description.ToLowerInvariant();
                if (lower.Contains("2084") || lower.Contains("pq") || lower.Contains("hlg") || lower.Contains("hdr"))
                    profile.IsLikelyHdr = true;
                if (lower.Contains("scrgb") || lower.Contains("linear"))
                    profile.IsLikelyLinear = true;
            }

            // 解析 Matrix+TRC RGB Profile（仅当 PCS 为 XYZ 且不含强制 LUT 时优先使用双精度直算）
            if (profile.ColorSpaceSignature == "RGB " &&
                profile.PcsSignature == "XYZ " &&
                tags.TryGetValue("rXYZ", out var rXyzTag) &&
                tags.TryGetValue("gXYZ", out var gXyzTag) &&
                tags.TryGetValue("bXYZ", out var bXyzTag) &&
                tags.TryGetValue("rTRC", out var rTrcTag) &&
                tags.TryGetValue("gTRC", out var gTrcTag) &&
                tags.TryGetValue("bTRC", out var bTrcTag))
            {
                var rXyz = ParseXyzTag(iccBytes, rXyzTag.Offset, rXyzTag.Length);
                var gXyz = ParseXyzTag(iccBytes, gXyzTag.Offset, gXyzTag.Length);
                var bXyz = ParseXyzTag(iccBytes, bXyzTag.Offset, bXyzTag.Length);
                var rTrc = ParseTrcTag(iccBytes, rTrcTag.Offset, rTrcTag.Length);
                var gTrc = ParseTrcTag(iccBytes, gTrcTag.Offset, gTrcTag.Length);
                var bTrc = ParseTrcTag(iccBytes, bTrcTag.Offset, bTrcTag.Length);

                if (rXyz != null && gXyz != null && bXyz != null &&
                    rTrc != null && gTrc != null && bTrc != null)
                {
                    // ICC v2/v4 的 rXYZ/gXYZ/bXYZ 默认已适应至 D50 PCS；通过 Bradford 转回 D65，再转到 BT.709
                    var rgbToXyzD50 = new Matrix3x3D(
                        rXyz[0], gXyz[0], bXyz[0],
                        rXyz[1], gXyz[1], bXyz[1],
                        rXyz[2], gXyz[2], bXyz[2]);
                    var toBt709 = ColorMath.XyzToBt709 * ColorMath.BradfordD50ToD65 * rgbToXyzD50;
                    profile.ToBt709 = toBt709;
                    profile.FromBt709 = toBt709.Invert();
                    profile.RedTrc = rTrc;
                    profile.GreenTrc = gTrc;
                    profile.BlueTrc = bTrc;
                    profile.IsMatrixShaper = true;
                    if (rTrc.IsIdentity && gTrc.IsIdentity && bTrc.IsIdentity)
                        profile.IsLikelyLinear = true;
                }
            }

            return profile;
        }

        /// <summary>
        /// 将 ICC 编码的 Straight Alpha RGBA 浮点缓冲 [0..1] 转换为工作空间 scRGB 线性光
        /// </summary>
        public static float[] ConvertIccRgbaToWorkingScRgb(
            float[] srcRgba,
            int width,
            int height,
            ParsedIccProfile profile,
            CanvasDevice device)
        {
            int pixelCount = width * height;
            if (profile == null)
                return ConvertFallbackSrgbToLinear(srcRgba, pixelCount);

            if (profile.Cicp.HasValue)
            {
                return ColorMath.ConvertCicpRgbaToWorkingScRgb(srcRgba, pixelCount, profile.Cicp.Value);
            }

            if (profile.IsMatrixShaper && !profile.HasLut)
            {
                float[] dst = new float[pixelCount * 4];
                var mat = profile.ToBt709;
                var rTrc = profile.RedTrc;
                var gTrc = profile.GreenTrc;
                var bTrc = profile.BlueTrc;

                for (int i = 0; i < pixelCount * 4; i += 4)
                {
                    double r = rTrc.Evaluate(srcRgba[i]);
                    double g = gTrc.Evaluate(srcRgba[i + 1]);
                    double b = bTrc.Evaluate(srcRgba[i + 2]);
                    mat.Transform(r, g, b, out double or_, out double og, out double ob);
                    dst[i] = (float)or_;
                    dst[i + 1] = (float)og;
                    dst[i + 2] = (float)ob;
                    dst[i + 3] = srcRgba[i + 3];
                }
                return dst;
            }

            // 复杂 CLUT ICC Profile：尝试 Win2D ColorManagementEffect GPU 转换
            if (device != null && profile.RawBytes != null &&
                ColorManagementProfile.IsSupported(ColorManagementProfileType.Icc, device))
            {
                try
                {
                    return ConvertWithWin2dColorManagement(srcRgba, width, height, profile.RawBytes, toScRgb: true, device);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"ICC GPU 转换失败，回退至 Matrix/sRGB: {ex.Message}");
                }
            }

            return ConvertFallbackSrgbToLinear(srcRgba, pixelCount);
        }

        /// <summary>
        /// 将工作空间 scRGB 线性光转换为目标 ICC 编码的 Straight Alpha RGBA 浮点缓冲 [0..1]
        /// </summary>
        public static float[] ConvertWorkingScRgbToIccRgba(
            float[] workingRgba,
            int width,
            int height,
            ParsedIccProfile profile,
            LuminanceReference srcRef,
            CanvasDevice device,
            bool clampOutput = true)
        {
            int pixelCount = width * height;
            if (profile == null)
            {
                return ColorMath.ConvertWorkingScRgbToCicpRgba(workingRgba, pixelCount, CicpColorSpace.Srgb, srcRef, clampOutput: clampOutput);
            }

            if (profile.Cicp.HasValue)
            {
                return ColorMath.ConvertWorkingScRgbToCicpRgba(workingRgba, pixelCount, profile.Cicp.Value, srcRef, clampOutput: clampOutput);
            }

            if (profile.IsMatrixShaper && !profile.HasLut)
            {
                float[] dst = new float[pixelCount * 4];
                var mat = profile.FromBt709;
                var rTrc = profile.RedTrc;
                var gTrc = profile.GreenTrc;
                var bTrc = profile.BlueTrc;
                bool needToneMap = srcRef == LuminanceReference.HdrAbsolute80Nits && !profile.IsLikelyHdr;
                float invWhite = (float)(ColorMath.ScRgbWhiteNits / ColorMath.DefaultSdrReferenceWhiteNits);

                for (int i = 0; i < pixelCount * 4; i += 4)
                {
                    double r = workingRgba[i];
                    double g = workingRgba[i + 1];
                    double b = workingRgba[i + 2];
                    if (needToneMap)
                    {
                        ColorMath.ToneMapHighlightRollOff(r * invWhite, g * invWhite, b * invWhite, out r, out g, out b);
                    }
                    mat.Transform(r, g, b, out double lr, out double lg, out double lb);
                    double er = rTrc.EvaluateInverse(lr);
                    double eg = gTrc.EvaluateInverse(lg);
                    double eb = bTrc.EvaluateInverse(lb);
                    if (clampOutput)
                    {
                        er = ColorMath.Clamp01(er);
                        eg = ColorMath.Clamp01(eg);
                        eb = ColorMath.Clamp01(eb);
                    }
                    dst[i] = (float)er;
                    dst[i + 1] = (float)eg;
                    dst[i + 2] = (float)eb;
                    dst[i + 3] = ColorMath.Clamp01(workingRgba[i + 3]);
                }
                return dst;
            }

            if (device != null && profile.RawBytes != null &&
                ColorManagementProfile.IsSupported(ColorManagementProfileType.Icc, device))
            {
                try
                {
                    return ConvertWithWin2dColorManagement(workingRgba, width, height, profile.RawBytes, toScRgb: false, device);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"ICC GPU 逆转换失败，回退至 sRGB: {ex.Message}");
                }
            }

            return ColorMath.ConvertWorkingScRgbToCicpRgba(workingRgba, pixelCount, CicpColorSpace.Srgb, srcRef, clampOutput: clampOutput);
        }

        private static float[] ConvertWithWin2dColorManagement(
            float[] srcStraightRgba,
            int width,
            int height,
            byte[] iccBytes,
            bool toScRgb,
            CanvasDevice device)
        {
            byte[] fp16Premul = ColorMath.PackLinearStraightToFp16Premul(srcStraightRgba, width, height);
            using (var srcBmp = CanvasBitmap.CreateFromBytes(
                device, fp16Premul, width, height,
                DirectXPixelFormat.R16G16B16A16Float, 96f, CanvasAlphaMode.Premultiplied))
            using (var iccProfile = ColorManagementProfile.CreateCustom(iccBytes))
            using (var scRgbProfile = new ColorManagementProfile(CanvasColorSpace.ScRgb))
            using (var effect = new ColorManagementEffect
            {
                Source = srcBmp,
                SourceColorProfile = toScRgb ? iccProfile : scRgbProfile,
                OutputColorProfile = toScRgb ? scRgbProfile : iccProfile,
                AlphaMode = CanvasAlphaMode.Premultiplied,
                BufferPrecision = CanvasBufferPrecision.Precision32Float,
                Quality = ColorManagementEffect.IsBestQualitySupported(device)
                    ? ColorManagementEffectQuality.Best
                    : ColorManagementEffectQuality.Normal
            })
            using (var rt = new CanvasRenderTarget(
                device, width, height, 96f,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Windows.UI.Colors.Transparent);
                    ds.DrawImage(effect);
                }
                byte[] outBytes = rt.GetPixelBytes();
                return ColorMath.UnpackFp16PremulToLinearStraight(outBytes, width, height);
            }
        }

        private static float[] ConvertFallbackSrgbToLinear(float[] srcRgba, int pixelCount)
        {
            float[] dst = new float[pixelCount * 4];
            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                dst[i] = (float)ColorMath.SrgbToLinear(srcRgba[i]);
                dst[i + 1] = (float)ColorMath.SrgbToLinear(srcRgba[i + 1]);
                dst[i + 2] = (float)ColorMath.SrgbToLinear(srcRgba[i + 2]);
                dst[i + 3] = srcRgba[i + 3];
            }
            return dst;
        }

        private static string ParseDescriptionTag(byte[] data, int offset, int length)
        {
            if (length < 12) return null;
            string typeSig = Encoding.ASCII.GetString(data, offset, 4);
            if (typeSig == "desc")
            {
                int strLen = (int)ReadBeU32(data, offset + 8);
                if (strLen > 0 && offset + 12 + strLen <= data.Length)
                {
                    return Encoding.ASCII.GetString(data, offset + 12, strLen).TrimEnd('\0').Trim();
                }
            }
            else if (typeSig == "mluc" && length >= 28)
            {
                uint recordCount = ReadBeU32(data, offset + 8);
                if (recordCount > 0)
                {
                    int strLen = (int)ReadBeU32(data, offset + 20);
                    int strOff = (int)ReadBeU32(data, offset + 24);
                    if (strLen > 0 && offset + strOff + strLen <= data.Length)
                    {
                        return Encoding.BigEndianUnicode.GetString(data, offset + strOff, strLen).TrimEnd('\0').Trim();
                    }
                }
            }
            return null;
        }

        private static double[] ParseXyzTag(byte[] data, int offset, int length)
        {
            if (length < 20) return null;
            string typeSig = Encoding.ASCII.GetString(data, offset, 4);
            if (typeSig != "XYZ ") return null;
            return new[]
            {
                ReadS15Fixed16(data, offset + 8),
                ReadS15Fixed16(data, offset + 12),
                ReadS15Fixed16(data, offset + 16)
            };
        }

        private static IccToneCurve ParseTrcTag(byte[] data, int offset, int length)
        {
            if (length < 12) return null;
            string typeSig = Encoding.ASCII.GetString(data, offset, 4);
            if (typeSig == "curv")
            {
                uint count = ReadBeU32(data, offset + 8);
                if (count == 0) return IccToneCurve.Identity;
                if (count == 1 && length >= 14)
                {
                    double gamma = ReadBeU16(data, offset + 12) / 256.0;
                    return IccToneCurve.FromGamma(gamma);
                }
                if (count >= 2 && offset + 12 + count * 2 <= data.Length)
                {
                    double[] lut = new double[count];
                    for (int i = 0; i < count; i++)
                    {
                        lut[i] = ReadBeU16(data, offset + 12 + i * 2) / 65535.0;
                    }
                    return IccToneCurve.FromLut(lut);
                }
            }
            else if (typeSig == "para" && length >= 16)
            {
                int funcType = ReadBeU16(data, offset + 8);
                int paramCount = funcType switch
                {
                    0 => 1,
                    1 => 3,
                    2 => 4,
                    3 => 5,
                    4 => 7,
                    _ => 0
                };
                if (paramCount > 0 && length >= 12 + paramCount * 4)
                {
                    double[] p = new double[paramCount];
                    for (int i = 0; i < paramCount; i++)
                    {
                        p[i] = ReadS15Fixed16(data, offset + 12 + i * 4);
                    }
                    return IccToneCurve.FromParametric(funcType, p);
                }
            }
            return null;
        }

        /// <summary>
        /// 构造标准 sRGB / Display P3 / Adobe RGB ICC v2 Matrix+TRC Profile（可用于测试与标准 ICC 写入）
        /// </summary>
        public static byte[] BuildMatrixTrcIccProfile(
            string description,
            double rx, double ry,
            double gx, double gy,
            double bx, double by,
            double wx, double wy,
            double? pureGamma = null,
            double[] parametricSrgb = null,
            CicpColorSpace? cicp = null)
        {
            var rgbToXyz = ColorMath.ComputeRgbToXyz(rx, ry, gx, gy, bx, by, wx, wy);
            var adapt = ColorMath.ComputeBradfordAdaptation(ColorMath.XyToXyz(wx, wy), ColorMath.D50Xyz);
            var d50 = adapt * rgbToXyz;

            byte[] descTag = BuildTextDescriptionTag(description);
            byte[] wtptTag = BuildXyzTag(ColorMath.D50Xyz[0], ColorMath.D50Xyz[1], ColorMath.D50Xyz[2]);
            byte[] rXyzTag = BuildXyzTag(d50.M00, d50.M10, d50.M20);
            byte[] gXyzTag = BuildXyzTag(d50.M01, d50.M11, d50.M21);
            byte[] bXyzTag = BuildXyzTag(d50.M02, d50.M12, d50.M22);
            byte[] trcTag = parametricSrgb != null
                ? BuildParaTag(3, parametricSrgb)
                : BuildCurvGammaTag(pureGamma ?? 2.2);
            byte[] cicpTag = cicp.HasValue
                ? new byte[] { (byte)'c', (byte)'i', (byte)'c', (byte)'p', 0, 0, 0, 0, cicp.Value.ColorPrimaries, cicp.Value.TransferCharacteristics, cicp.Value.MatrixCoefficients, cicp.Value.VideoFullRangeFlag }
                : null;

            var entries = new List<(string Sig, byte[] Data)>
            {
                ("desc", descTag),
                ("wtpt", wtptTag),
                ("rXYZ", rXyzTag),
                ("gXYZ", gXyzTag),
                ("bXYZ", bXyzTag),
                ("rTRC", trcTag),
                ("gTRC", trcTag),
                ("bTRC", trcTag)
            };
            if (cicpTag != null) entries.Add(("cicp", cicpTag));

            int headerAndTableSize = 128 + 4 + entries.Count * 12;
            int dataOffset = headerAndTableSize;
            var body = new List<byte>();
            var table = new List<byte>();
            var offsets = new Dictionary<byte[], int>();

            foreach (var (sig, data) in entries)
            {
                if (!offsets.TryGetValue(data, out int off))
                {
                    while ((body.Count % 4) != 0) body.Add(0);
                    off = dataOffset + body.Count;
                    offsets[data] = off;
                    body.AddRange(data);
                }
                table.AddRange(Encoding.ASCII.GetBytes(sig));
                table.AddRange(BeU32((uint)off));
                table.AddRange(BeU32((uint)data.Length));
            }
            while ((body.Count % 4) != 0) body.Add(0);

            int totalSize = headerAndTableSize + body.Count;
            byte[] icc = new byte[totalSize];
            WriteBeU32(icc, 0, (uint)totalSize);
            icc[8] = cicp.HasValue ? (byte)4 : (byte)2; // version major
            icc[9] = cicp.HasValue ? (byte)0x40 : (byte)0x20;
            Encoding.ASCII.GetBytes("mntr").CopyTo(icc, 12);
            Encoding.ASCII.GetBytes("RGB ").CopyTo(icc, 16);
            Encoding.ASCII.GetBytes("XYZ ").CopyTo(icc, 20);
            Encoding.ASCII.GetBytes("acsp").CopyTo(icc, 36);
            // D50 illuminant
            WriteS15Fixed16(icc, 68, ColorMath.D50Xyz[0]);
            WriteS15Fixed16(icc, 72, ColorMath.D50Xyz[1]);
            WriteS15Fixed16(icc, 76, ColorMath.D50Xyz[2]);
            WriteBeU32(icc, 128, (uint)entries.Count);
            table.CopyTo(icc, 132);
            body.CopyTo(icc, headerAndTableSize);
            return icc;
        }

        public static byte[] BuildDisplayP3IccProfile() => BuildMatrixTrcIccProfile(
            "Display P3", 0.680, 0.320, 0.265, 0.690, 0.150, 0.060, ColorMath.D65X, ColorMath.D65Y,
            parametricSrgb: new[] { 2.4, 1.0 / 1.055, 0.055 / 1.055, 1.0 / 12.92, 0.04045 });

        public static byte[] BuildAdobeRgbIccProfile() => BuildMatrixTrcIccProfile(
            "Adobe RGB (1998)", 0.640, 0.330, 0.210, 0.710, 0.150, 0.060, ColorMath.D65X, ColorMath.D65Y,
            pureGamma: 2.2);

        public static byte[] BuildSrgbIccProfile() => BuildMatrixTrcIccProfile(
            "sRGB IEC61966-2.1", 0.640, 0.330, 0.300, 0.600, 0.150, 0.060, ColorMath.D65X, ColorMath.D65Y,
            parametricSrgb: new[] { 2.4, 1.0 / 1.055, 0.055 / 1.055, 1.0 / 12.92, 0.04045 });

        private static byte[] BuildTextDescriptionTag(string text)
        {
            byte[] ascii = Encoding.ASCII.GetBytes(text + "\0");
            byte[] tag = new byte[12 + ascii.Length + 8];
            Encoding.ASCII.GetBytes("desc").CopyTo(tag, 0);
            WriteBeU32(tag, 8, (uint)ascii.Length);
            ascii.CopyTo(tag, 12);
            return tag;
        }

        private static byte[] BuildXyzTag(double x, double y, double z)
        {
            byte[] tag = new byte[20];
            Encoding.ASCII.GetBytes("XYZ ").CopyTo(tag, 0);
            WriteS15Fixed16(tag, 8, x);
            WriteS15Fixed16(tag, 12, y);
            WriteS15Fixed16(tag, 16, z);
            return tag;
        }

        private static byte[] BuildCurvGammaTag(double gamma)
        {
            byte[] tag = new byte[14];
            Encoding.ASCII.GetBytes("curv").CopyTo(tag, 0);
            WriteBeU32(tag, 8, 1);
            ushort fixed88 = (ushort)Math.Round(gamma * 256.0);
            tag[12] = (byte)(fixed88 >> 8);
            tag[13] = (byte)(fixed88 & 0xFF);
            return tag;
        }

        private static byte[] BuildParaTag(int type, double[] p)
        {
            byte[] tag = new byte[12 + p.Length * 4];
            Encoding.ASCII.GetBytes("para").CopyTo(tag, 0);
            tag[8] = (byte)(type >> 8);
            tag[9] = (byte)(type & 0xFF);
            for (int i = 0; i < p.Length; i++)
                WriteS15Fixed16(tag, 12 + i * 4, p[i]);
            return tag;
        }

        private static ushort ReadBeU16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
        private static uint ReadBeU32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        private static double ReadS15Fixed16(byte[] b, int o) => (int)ReadBeU32(b, o) / 65536.0;
        private static void WriteBeU32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)(v & 0xFF); }
        private static void WriteS15Fixed16(byte[] b, int o, double v) => WriteBeU32(b, o, (uint)(int)Math.Round(v * 65536.0));
        private static byte[] BeU32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)(v & 0xFF) };
    }
}

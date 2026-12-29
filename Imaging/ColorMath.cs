using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// 3x3 双精度矩阵（行优先）
    /// </summary>
    public readonly struct Matrix3x3D
    {
        public readonly double M00, M01, M02;
        public readonly double M10, M11, M12;
        public readonly double M20, M21, M22;

        public Matrix3x3D(
            double m00, double m01, double m02,
            double m10, double m11, double m12,
            double m20, double m21, double m22)
        {
            M00 = m00; M01 = m01; M02 = m02;
            M10 = m10; M11 = m11; M12 = m12;
            M20 = m20; M21 = m21; M22 = m22;
        }

        public static Matrix3x3D Identity => new Matrix3x3D(1, 0, 0, 0, 1, 0, 0, 0, 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Transform(double x, double y, double z, out double ox, out double oy, out double oz)
        {
            ox = M00 * x + M01 * y + M02 * z;
            oy = M10 * x + M11 * y + M12 * z;
            oz = M20 * x + M21 * y + M22 * z;
        }

        public static Matrix3x3D operator *(Matrix3x3D a, Matrix3x3D b)
        {
            return new Matrix3x3D(
                a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20,
                a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21,
                a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22,
                a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20,
                a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21,
                a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22,
                a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20,
                a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21,
                a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22);
        }

        public Matrix3x3D Invert()
        {
            double c00 = M11 * M22 - M12 * M21;
            double c01 = M12 * M20 - M10 * M22;
            double c02 = M10 * M21 - M11 * M20;
            double det = M00 * c00 + M01 * c01 + M02 * c02;
            if (Math.Abs(det) < 1e-18)
                throw new InvalidOperationException("矩阵奇异，无法求逆");

            double invDet = 1.0 / det;
            return new Matrix3x3D(
                c00 * invDet, (M02 * M21 - M01 * M22) * invDet, (M01 * M12 - M02 * M11) * invDet,
                c01 * invDet, (M00 * M22 - M02 * M20) * invDet, (M02 * M10 - M00 * M12) * invDet,
                c02 * invDet, (M01 * M20 - M00 * M21) * invDet, (M00 * M11 - M01 * M10) * invDet);
        }
    }

    /// <summary>
    /// 精确双精度色彩空间矩阵、传递函数、FP16编解码与保色ToneMapping工具
    /// </summary>
    public static class ColorMath
    {
        // 参考白点 (CIE xy)
        public const double D65X = 0.3127, D65Y = 0.3290;
        public const double D50X = 0.34567, D50Y = 0.35850;
        public const double DciX = 0.314, DciY = 0.351;
        public const double EX = 1.0 / 3.0, EY = 1.0 / 3.0;

        // scRGB 与物理亮度换算常数：scRGB 1.0 = 80 nits，PQ 1.0 = 10000 nits
        public const double ScRgbWhiteNits = 80.0;
        public const double PqMaxNits = 10000.0;
        public const double PqToScRgbScale = PqMaxNits / ScRgbWhiteNits; // 125.0
        public const double DefaultSdrReferenceWhiteNits = 203.0; // ITU-R BT.2408

        // Bradford 色适应矩阵
        private static readonly Matrix3x3D BradfordM = new Matrix3x3D(
             0.8951,  0.2664, -0.1614,
            -0.7502,  1.7135,  0.0367,
             0.0389, -0.0685,  1.0296);

        private static readonly Matrix3x3D BradfordMInv = BradfordM.Invert();

        // 标准 D65 与 D50 XYZ 白点
        public static readonly double[] D65Xyz = XyToXyz(D65X, D65Y);
        public static readonly double[] D50Xyz = XyToXyz(D50X, D50Y);
        public static readonly Matrix3x3D BradfordD50ToD65 = ComputeBradfordAdaptation(D50Xyz, D65Xyz);
        public static readonly Matrix3x3D BradfordD65ToD50 = ComputeBradfordAdaptation(D65Xyz, D50Xyz);

        // 精确预计算常用原色矩阵
        public static readonly Matrix3x3D Bt709ToXyz = ComputeRgbToXyz(0.640, 0.330, 0.300, 0.600, 0.150, 0.060, D65X, D65Y);
        public static readonly Matrix3x3D XyzToBt709 = Bt709ToXyz.Invert();

        public static readonly Matrix3x3D Bt2020ToXyz = ComputeRgbToXyz(0.708, 0.292, 0.170, 0.797, 0.131, 0.046, D65X, D65Y);
        public static readonly Matrix3x3D XyzToBt2020 = Bt2020ToXyz.Invert();

        public static readonly Matrix3x3D DisplayP3ToXyz = ComputeRgbToXyz(0.680, 0.320, 0.265, 0.690, 0.150, 0.060, D65X, D65Y);
        public static readonly Matrix3x3D XyzToDisplayP3 = DisplayP3ToXyz.Invert();

        public static readonly Matrix3x3D DciP3ToBt709 = ComputePrimariesToBt709(0.680, 0.320, 0.265, 0.690, 0.150, 0.060, DciX, DciY);
        public static readonly Matrix3x3D Bt709ToDciP3 = DciP3ToBt709.Invert();

        public static readonly Matrix3x3D Bt2020ToBt709 = XyzToBt709 * Bt2020ToXyz;
        public static readonly Matrix3x3D Bt709ToBt2020 = XyzToBt2020 * Bt709ToXyz;

        public static readonly Matrix3x3D DisplayP3ToBt709 = XyzToBt709 * DisplayP3ToXyz;
        public static readonly Matrix3x3D Bt709ToDisplayP3 = XyzToDisplayP3 * Bt709ToXyz;

        public static readonly Matrix3x3D Bt601_525ToBt709 = ComputePrimariesToBt709(0.630, 0.340, 0.310, 0.595, 0.155, 0.070, D65X, D65Y);
        public static readonly Matrix3x3D Bt709ToBt601_525 = Bt601_525ToBt709.Invert();

        public static readonly Matrix3x3D Bt601_625ToBt709 = ComputePrimariesToBt709(0.640, 0.330, 0.290, 0.600, 0.150, 0.060, D65X, D65Y);
        public static readonly Matrix3x3D Bt709ToBt601_625 = Bt601_625ToBt709.Invert();

        public static readonly Matrix3x3D AdobeRgbToBt709 = ComputePrimariesToBt709(0.640, 0.330, 0.210, 0.710, 0.150, 0.060, D65X, D65Y);
        public static readonly Matrix3x3D Bt709ToAdobeRgb = AdobeRgbToBt709.Invert();

        public static double[] XyToXyz(double x, double y)
        {
            if (Math.Abs(y) < 1e-12) return new[] { 0.0, 0.0, 0.0 };
            return new[] { x / y, 1.0, (1.0 - x - y) / y };
        }

        public static Matrix3x3D ComputeRgbToXyz(
            double rx, double ry,
            double gx, double gy,
            double bx, double by,
            double wx, double wy)
        {
            var r = XyToXyz(rx, ry);
            var g = XyToXyz(gx, gy);
            var b = XyToXyz(bx, by);
            var w = XyToXyz(wx, wy);

            var m = new Matrix3x3D(
                r[0], g[0], b[0],
                r[1], g[1], b[1],
                r[2], g[2], b[2]);
            var mInv = m.Invert();
            mInv.Transform(w[0], w[1], w[2], out double sr, out double sg, out double sb);

            return new Matrix3x3D(
                sr * r[0], sg * g[0], sb * b[0],
                sr * r[1], sg * g[1], sb * b[1],
                sr * r[2], sg * g[2], sb * b[2]);
        }

        public static Matrix3x3D ComputeBradfordAdaptation(double[] srcWhiteXyz, double[] dstWhiteXyz)
        {
            BradfordM.Transform(srcWhiteXyz[0], srcWhiteXyz[1], srcWhiteXyz[2], out double s0, out double s1, out double s2);
            BradfordM.Transform(dstWhiteXyz[0], dstWhiteXyz[1], dstWhiteXyz[2], out double d0, out double d1, out double d2);

            var scale = new Matrix3x3D(
                Math.Abs(s0) > 1e-12 ? d0 / s0 : 1.0, 0, 0,
                0, Math.Abs(s1) > 1e-12 ? d1 / s1 : 1.0, 0,
                0, 0, Math.Abs(s2) > 1e-12 ? d2 / s2 : 1.0);

            return BradfordMInv * scale * BradfordM;
        }

        public static Matrix3x3D ComputePrimariesToBt709(
            double rx, double ry,
            double gx, double gy,
            double bx, double by,
            double wx, double wy)
        {
            var rgbToXyz = ComputeRgbToXyz(rx, ry, gx, gy, bx, by, wx, wy);
            bool isD65 = Math.Abs(wx - D65X) < 1e-4 && Math.Abs(wy - D65Y) < 1e-4;
            if (isD65)
            {
                return XyzToBt709 * rgbToXyz;
            }
            var adapt = ComputeBradfordAdaptation(XyToXyz(wx, wy), D65Xyz);
            return XyzToBt709 * adapt * rgbToXyz;
        }

        public static Matrix3x3D GetCicpPrimariesToBt709(byte primaries)
        {
            return primaries switch
            {
                1 => Matrix3x3D.Identity,
                5 => Bt601_625ToBt709,
                6 => Bt601_525ToBt709,
                9 => Bt2020ToBt709,
                11 => DciP3ToBt709,
                12 => DisplayP3ToBt709,
                _ => Matrix3x3D.Identity
            };
        }

        public static Matrix3x3D GetBt709ToCicpPrimaries(byte primaries)
        {
            return primaries switch
            {
                1 => Matrix3x3D.Identity,
                5 => Bt709ToBt601_625,
                6 => Bt709ToBt601_525,
                9 => Bt709ToBt2020,
                11 => Bt709ToDciP3,
                12 => Bt709ToDisplayP3,
                _ => Matrix3x3D.Identity
            };
        }

        public static void GetCicpLumaCoeffs(byte primaries, out double lr, out double lg, out double lb)
        {
            switch (primaries)
            {
                case 9: // BT.2020
                    lr = 0.2627; lg = 0.6780; lb = 0.0593;
                    break;
                case 11: // DCI-P3
                case 12: // Display P3
                    lr = 0.2289746; lg = 0.6917385; lb = 0.0792869;
                    break;
                default: // BT.709
                    lr = 0.2126; lg = 0.7152; lb = 0.0722;
                    break;
            }
        }

        #region 精确互逆传递函数

        /// <summary>
        /// sRGB EOTF（支持负值与超1.0扩展范围）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double SrgbToLinear(double v)
        {
            double sign = v < 0 ? -1.0 : 1.0;
            double a = Math.Abs(v);
            double res = a <= 0.04045 ? a / 12.92 : Math.Pow((a + 0.055) / 1.055, 2.4);
            return sign * res;
        }

        private const int LinearToSrgbLutSize = 4096;
        private static readonly float[] LinearToSrgbLut = BuildLinearToSrgbLut();
        private static readonly float[] HalfToFloatLut = BuildHalfToFloatLut();

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatUInt32Union
        {
            [FieldOffset(0)] public float FloatValue;
            [FieldOffset(0)] public uint UIntValue;
        }

        private static float[] BuildLinearToSrgbLut()
        {
            var lut = new float[LinearToSrgbLutSize];
            double invMax = 1.0 / (LinearToSrgbLutSize - 1);
            for (int i = 0; i < LinearToSrgbLutSize; i++)
            {
                lut[i] = (float)LinearToSrgb(i * invMax);
            }
            return lut;
        }

        private static float[] BuildHalfToFloatLut()
        {
            var lut = new float[65536];
            for (int i = 0; i < 65536; i++)
            {
                lut[i] = ComputeHalfToFloatCore((ushort)i);
            }
            return lut;
        }

        /// <summary>
        /// 快速 sRGB OETF（[0, 1] 走 4096 项线性插值 LUT，范围外回退精确公式）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double LinearToSrgbFast(double v)
        {
            if (v <= 0.0) return v == 0.0 ? 0.0 : LinearToSrgb(v);
            if (v >= 1.0) return v == 1.0 ? 1.0 : LinearToSrgb(v);
            double fIdx = v * (LinearToSrgbLutSize - 1);
            int idx = (int)fIdx;
            double frac = fIdx - idx;
            return LinearToSrgbLut[idx] + (LinearToSrgbLut[idx + 1] - LinearToSrgbLut[idx]) * frac;
        }

        /// <summary>
        /// sRGB OETF（支持负值与超1.0扩展范围）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double LinearToSrgb(double v)
        {
            double sign = v < 0 ? -1.0 : 1.0;
            double a = Math.Abs(v);
            double res = a <= 0.0031308 ? a * 12.92 : 1.055 * Math.Pow(a, 1.0 / 2.4) - 0.055;
            return sign * res;
        }

        // SMPTE ST 2084 (PQ) 常数
        private const double PqM1 = 2610.0 / 16384.0;
        private const double PqM2 = 2523.0 / 4096.0 * 128.0;
        private const double PqC1 = 3424.0 / 4096.0;
        private const double PqC2 = 2413.0 / 4096.0 * 32.0;
        private const double PqC3 = 2392.0 / 4096.0 * 32.0;

        /// <summary>
        /// PQ (ST 2084) EOTF: [0, 1] -> 线性归一化 [0, 1]（1.0 = 10000 nits）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double PqToLinearNormalized(double v)
        {
            if (v <= 0.0) return 0.0;
            if (v >= 1.0) return 1.0;
            double vp = Math.Pow(v, 1.0 / PqM2);
            double num = Math.Max(vp - PqC1, 0.0);
            double den = PqC2 - PqC3 * vp;
            if (den <= 0.0) return 1.0;
            return Math.Pow(num / den, 1.0 / PqM1);
        }

        /// <summary>
        /// PQ (ST 2084) 逆 EOTF: 线性归一化 [0, 1]（1.0 = 10000 nits）-> [0, 1]
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double LinearNormalizedToPq(double l)
        {
            if (l <= 0.0) return 0.0;
            if (l >= 1.0) return 1.0;
            double lp = Math.Pow(l, PqM1);
            return Math.Pow((PqC1 + PqC2 * lp) / (1.0 + PqC3 * lp), PqM2);
        }

        // HLG (BT.2100) 常数
        private const double HlgA = 0.17883277;
        private const double HlgB = 1.0 - 4.0 * HlgA;
        private const double HlgC = 0.55991073; // 0.5 - HlgA * ln(4 * HlgA)

        /// <summary>
        /// HLG Inverse OETF: 信号 [0, 1] -> 相对场景光 [0, 1]
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double HlgInverseOetf(double e)
        {
            if (e <= 0.0) return 0.0;
            if (e >= 1.0) return 1.0;
            if (e <= 0.5) return (e * e) / 3.0;
            return (Math.Exp((e - HlgC) / HlgA) + HlgB) / 12.0;
        }

        /// <summary>
        /// HLG OETF: 相对场景光 [0, 1] -> 信号 [0, 1]
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double HlgOetf(double s)
        {
            if (s <= 0.0) return 0.0;
            if (s >= 1.0) return 1.0;
            if (s <= 1.0 / 12.0) return Math.Sqrt(3.0 * s);
            return HlgA * Math.Log(12.0 * s - HlgB) + HlgC;
        }

        /// <summary>
        /// BT.709 / BT.601 / BT.2020 EOTF（逆 OETF）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Bt709ToLinear(double v)
        {
            double sign = v < 0 ? -1.0 : 1.0;
            double a = Math.Abs(v);
            double res = a < 0.081 ? a / 4.5 : Math.Pow((a + 0.099) / 1.099, 1.0 / 0.45);
            return sign * res;
        }

        /// <summary>
        /// BT.709 / BT.601 / BT.2020 OETF
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double LinearToBt709(double l)
        {
            double sign = l < 0 ? -1.0 : 1.0;
            double a = Math.Abs(l);
            double res = a < 0.018 ? a * 4.5 : 1.099 * Math.Pow(a, 0.45) - 0.099;
            return sign * res;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GammaToLinear(double v, double gamma)
        {
            double sign = v < 0 ? -1.0 : 1.0;
            return sign * Math.Pow(Math.Abs(v), gamma);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double LinearToGamma(double l, double gamma)
        {
            double sign = l < 0 ? -1.0 : 1.0;
            return sign * Math.Pow(Math.Abs(l), 1.0 / gamma);
        }

        public static double CicpToLinear(double v, byte transfer)
        {
            return transfer switch
            {
                1 => Bt709ToLinear(v),
                4 => GammaToLinear(v, 2.2),
                5 => GammaToLinear(v, 2.8),
                6 => Bt709ToLinear(v),
                8 => v,
                13 => SrgbToLinear(v),
                14 => Bt709ToLinear(v),
                15 => Bt709ToLinear(v),
                16 => PqToLinearNormalized(v),
                17 => GammaToLinear(v, 2.6) * (48.0 / 52.37),
                18 => HlgInverseOetf(v),
                _ => SrgbToLinear(v)
            };
        }

        public static double LinearToCicp(double l, byte transfer)
        {
            return transfer switch
            {
                1 => LinearToBt709(l),
                4 => LinearToGamma(l, 2.2),
                5 => LinearToGamma(l, 2.8),
                6 => LinearToBt709(l),
                8 => l,
                13 => LinearToSrgb(l),
                14 => LinearToBt709(l),
                15 => LinearToBt709(l),
                16 => LinearNormalizedToPq(l),
                17 => LinearToGamma(l * (52.37 / 48.0), 2.6),
                18 => HlgOetf(l),
                _ => LinearToSrgb(l)
            };
        }

        #endregion

        #region CICP 像素数组批量转换

        /// <summary>
        /// 将指定 CICP 编码的 Straight Alpha RGBA 浮点缓冲 [0..1] 转换为工作空间 scRGB 线性光（Straight Alpha）
        /// </summary>
        public static float[] ConvertCicpRgbaToWorkingScRgb(
            float[] srcRgba,
            int pixelCount,
            CicpColorSpace cicp,
            double hlgPeakNits = 1000.0)
        {
            float[] dst = new float[pixelCount * 4];
            Matrix3x3D mat = GetCicpPrimariesToBt709(cicp.ColorPrimaries);
            bool isPq = cicp.TransferCharacteristics == 16;
            bool isHlg = cicp.TransferCharacteristics == 18;
            double hlgGamma = 1.2 + 0.42 * Math.Log10(Math.Max(hlgPeakNits, 100.0) / 1000.0);
            GetCicpLumaCoeffs(cicp.ColorPrimaries, out double lr, out double lg, out double lb);

            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                double r = CicpToLinear(srcRgba[i], cicp.TransferCharacteristics);
                double g = CicpToLinear(srcRgba[i + 1], cicp.TransferCharacteristics);
                double b = CicpToLinear(srcRgba[i + 2], cicp.TransferCharacteristics);

                if (isPq)
                {
                    // PQ 1.0 = 10000 nits -> scRGB 1.0 = 80 nits
                    r *= PqToScRgbScale;
                    g *= PqToScRgbScale;
                    b *= PqToScRgbScale;
                }
                else if (isHlg)
                {
                    // BT.2100 HLG OOTF: F_D = L_W * Y_S^(gamma - 1) * E
                    double ys = Math.Max(0.0, lr * r + lg * g + lb * b);
                    double gain = ys > 1e-12 ? (hlgPeakNits / ScRgbWhiteNits) * Math.Pow(ys, hlgGamma - 1.0) : 0.0;
                    r *= gain;
                    g *= gain;
                    b *= gain;
                }

                mat.Transform(r, g, b, out double or_, out double og, out double ob);
                dst[i] = (float)or_;
                dst[i + 1] = (float)og;
                dst[i + 2] = (float)ob;
                dst[i + 3] = srcRgba[i + 3];
            }

            return dst;
        }

        /// <summary>
        /// 将工作空间 scRGB 线性光（Straight Alpha）转换为指定 CICP 编码的 Straight Alpha RGBA 浮点缓冲 [0..1]
        /// </summary>
        public static float[] ConvertWorkingScRgbToCicpRgba(
            float[] workingRgba,
            int pixelCount,
            CicpColorSpace cicp,
            LuminanceReference srcRef,
            double hlgPeakNits = 1000.0,
            bool clampOutput = true)
        {
            float[] dst = new float[pixelCount * 4];
            // 最常见标准 sRGB 线性 -> sRGB 快速通道（免矩阵乘法 + 4096 LUT + 多核并行）
            if (cicp.ColorPrimaries == 1 && cicp.TransferCharacteristics == 13 && srcRef != LuminanceReference.HdrAbsolute80Nits)
            {
                void ConvertSrgbSlice(int startPixel, int endPixel)
                {
                    for (int p = startPixel; p < endPixel; p++)
                    {
                        int i = p * 4;
                        double er = LinearToSrgbFast(workingRgba[i]);
                        double eg = LinearToSrgbFast(workingRgba[i + 1]);
                        double eb = LinearToSrgbFast(workingRgba[i + 2]);
                        if (clampOutput)
                        {
                            er = Clamp01(er);
                            eg = Clamp01(eg);
                            eb = Clamp01(eb);
                        }
                        dst[i] = (float)er;
                        dst[i + 1] = (float)eg;
                        dst[i + 2] = (float)eb;
                        dst[i + 3] = Clamp01(workingRgba[i + 3]);
                    }
                }

                if (pixelCount >= 65536)
                {
                    const int chunk = 16384;
                    int chunks = (pixelCount + chunk - 1) / chunk;
                    Parallel.For(0, chunks, c =>
                    {
                        int s = c * chunk;
                        int e = Math.Min(pixelCount, s + chunk);
                        ConvertSrgbSlice(s, e);
                    });
                }
                else
                {
                    ConvertSrgbSlice(0, pixelCount);
                }
                return dst;
            }

            Matrix3x3D mat = GetBt709ToCicpPrimaries(cicp.ColorPrimaries);
            bool isPq = cicp.TransferCharacteristics == 16;
            bool isHlg = cicp.TransferCharacteristics == 18;
            double hlgGamma = 1.2 + 0.42 * Math.Log10(Math.Max(hlgPeakNits, 100.0) / 1000.0);
            GetCicpLumaCoeffs(cicp.ColorPrimaries, out double lr, out double lg, out double lb);

            // 如果源是相对白点（SDR / UltraHDR）而目标是绝对亮度 HDR (PQ/HLG)，按 ITU-R BT.2408 203 nits 缩放
            double inputScale = 1.0;
            if ((isPq || isHlg) && srcRef != LuminanceReference.HdrAbsolute80Nits)
            {
                inputScale = DefaultSdrReferenceWhiteNits / ScRgbWhiteNits;
            }
            else if (!isPq && !isHlg && srcRef == LuminanceReference.HdrAbsolute80Nits)
            {
                // 从绝对 HDR 转换到 SDR 目标时执行保色 Tone Mapping（缩放至 203 nits 白点后压缩）
                float invWhite = (float)(ScRgbWhiteNits / DefaultSdrReferenceWhiteNits);
                for (int i = 0; i < pixelCount * 4; i += 4)
                {
                    double r0 = workingRgba[i] * invWhite;
                    double g0 = workingRgba[i + 1] * invWhite;
                    double b0 = workingRgba[i + 2] * invWhite;
                    ToneMapHighlightRollOff(r0, g0, b0, out double tr, out double tg, out double tb);
                    mat.Transform(tr, tg, tb, out double cr, out double cg, out double cb);
                    double er = LinearToCicp(cr, cicp.TransferCharacteristics);
                    double eg = LinearToCicp(cg, cicp.TransferCharacteristics);
                    double eb = LinearToCicp(cb, cicp.TransferCharacteristics);
                    if (clampOutput)
                    {
                        er = Clamp01(er);
                        eg = Clamp01(eg);
                        eb = Clamp01(eb);
                    }
                    dst[i] = (float)er;
                    dst[i + 1] = (float)eg;
                    dst[i + 2] = (float)eb;
                    dst[i + 3] = Clamp01(workingRgba[i + 3]);
                }
                return dst;
            }

            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                double r = workingRgba[i] * inputScale;
                double g = workingRgba[i + 1] * inputScale;
                double b = workingRgba[i + 2] * inputScale;

                mat.Transform(r, g, b, out double tr, out double tg, out double tb);

                if (isPq)
                {
                    tr = Math.Max(0.0, tr) / PqToScRgbScale;
                    tg = Math.Max(0.0, tg) / PqToScRgbScale;
                    tb = Math.Max(0.0, tb) / PqToScRgbScale;
                }
                else if (isHlg)
                {
                    // 逆 HLG OOTF: Y_D = L_D / L_W = (Y_scRGB * 80) / hlgPeakNits
                    double rNorm = Math.Max(0.0, tr) * (ScRgbWhiteNits / hlgPeakNits);
                    double gNorm = Math.Max(0.0, tg) * (ScRgbWhiteNits / hlgPeakNits);
                    double bNorm = Math.Max(0.0, tb) * (ScRgbWhiteNits / hlgPeakNits);
                    double yd = lr * rNorm + lg * gNorm + lb * bNorm;
                    if (yd > 1e-12)
                    {
                        double invGain = Math.Pow(yd, (1.0 - hlgGamma) / hlgGamma);
                        tr = rNorm * invGain;
                        tg = gNorm * invGain;
                        tb = bNorm * invGain;
                    }
                    else
                    {
                        tr = tg = tb = 0.0;
                    }
                }

                double er = LinearToCicp(tr, cicp.TransferCharacteristics);
                double eg = LinearToCicp(tg, cicp.TransferCharacteristics);
                double eb = LinearToCicp(tb, cicp.TransferCharacteristics);
                if (clampOutput)
                {
                    er = Clamp01(er);
                    eg = Clamp01(eg);
                    eb = Clamp01(eb);
                }
                dst[i] = (float)er;
                dst[i + 1] = (float)eg;
                dst[i + 2] = (float)eb;
                dst[i + 3] = Clamp01(workingRgba[i + 3]);
            }

            return dst;
        }

        #endregion

        #region 保色高光压缩 Tone Mapping

        /// <summary>
        /// 保色 HDR -> SDR Highlight Roll-off 曲线（默认 knee = 0.85）。
        /// 对亮度 Y &lt;= knee 严格线性 1:1；Y &gt; knee 平滑 C1 压缩到 [knee, 1.0]。
        /// </summary>
        public static void ToneMapHighlightRollOff(double r, double g, double b, out double outR, out double outG, out double outB)
        {
            ToneMapHighlightRollOff(r, g, b, 0.85, out outR, out outG, out outB);
        }

        /// <summary>
        /// 保色 HDR -> SDR Highlight Roll-off 曲线（支持自定义滚降膝点 knee ∈ [0.1, 0.99]）。
        /// </summary>
        public static void ToneMapHighlightRollOff(double r, double g, double b, double knee, out double outR, out double outG, out double outB)
        {
            r = Math.Max(0.0, r);
            g = Math.Max(0.0, g);
            b = Math.Max(0.0, b);

            knee = Math.Max(0.1, Math.Min(0.99, knee));
            double headroom = 1.0 - knee;

            double maxC = Math.Max(r, Math.Max(g, b));
            if (maxC <= knee)
            {
                outR = r;
                outG = g;
                outB = b;
                return;
            }

            double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            // 用平滑双曲曲线压缩超出 knee 的部分，保证在 knee 处值与一阶导数均为 1
            double excess = maxC - knee;
            double mappedMax = knee + headroom * (excess / (excess + headroom));
            double scale = mappedMax / maxC;

            double sr = r * scale;
            double sg = g * scale;
            double sb = b * scale;

            // 在极高光区域轻度向亮度靠拢，避免过度色偏
            double desat = Math.Min(0.35, excess / (excess + 4.0));
            double mappedLum = 0.2126 * sr + 0.7152 * sg + 0.0722 * sb;
            if (lum > 1.0)
            {
                sr = sr * (1.0 - desat) + mappedLum * desat;
                sg = sg * (1.0 - desat) + mappedLum * desat;
                sb = sb * (1.0 - desat) + mappedLum * desat;
            }

            outR = Clamp01(sr);
            outG = Clamp01(sg);
            outB = Clamp01(sb);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Clamp01(double v) => v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Clamp01(float v) => v < 0.0f ? 0.0f : (v > 1.0f ? 1.0f : v);

        #endregion

        #region IEEE 754 FP16 <-> FP32 精确转换与打包

        /// <summary>
        /// 单精度浮点转半精度浮点（IEEE 754 binary16，支持正规数、次正规数、负值与安全饱和）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort FloatToHalf(float value)
        {
            if (float.IsNaN(value)) return 0;
            if (value > 65504.0f) value = 65504.0f;
            if (value < -65504.0f) value = -65504.0f;

            uint f = FloatToUInt32Bits(value);
            uint sign = (f >> 16) & 0x8000u;
            int exp = (int)((f >> 23) & 0xFFu) - 127 + 15;
            uint mant = f & 0x7FFFFFu;

            if (exp <= 0)
            {
                if (exp < -10) return (ushort)sign;
                mant |= 0x800000u;
                int shift = 14 - exp;
                uint halfMant = mant >> shift;
                // 最近偶数舍入
                if (((mant >> (shift - 1)) & 1u) != 0 && ((mant & ((1u << (shift - 1)) - 1u)) != 0 || (halfMant & 1u) != 0))
                    halfMant++;
                return (ushort)(sign | halfMant);
            }
            if (exp >= 31)
            {
                return (ushort)(sign | 0x7BFFu);
            }

            uint rounded = mant + 0x00000FFFu + ((mant >> 13) & 1u);
            if ((rounded & 0x800000u) != 0)
            {
                rounded = 0;
                exp++;
                if (exp >= 31) return (ushort)(sign | 0x7BFFu);
            }
            return (ushort)(sign | ((uint)exp << 10) | (rounded >> 13));
        }

        /// <summary>
        /// 半精度浮点转单精度浮点（IEEE 754 binary16，65536 项静态 LUT O(1) 查表）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float HalfToFloat(ushort half)
        {
            return HalfToFloatLut[half];
        }

        private static float ComputeHalfToFloatCore(ushort half)
        {
            uint sign = (uint)(half & 0x8000) << 16;
            int exp = (half >> 10) & 0x1F;
            uint mant = (uint)(half & 0x03FF);

            if (exp == 0)
            {
                if (mant == 0) return UInt32BitsToFloat(sign);
                // 次正规数归一化
                while ((mant & 0x0400) == 0)
                {
                    mant <<= 1;
                    exp--;
                }
                exp++;
                mant &= ~0x0400u;
            }
            else if (exp == 31)
            {
                return mant == 0
                    ? UInt32BitsToFloat(sign | 0x7F800000u)
                    : 0f;
            }

            uint fExp = (uint)(exp + (127 - 15)) << 23;
            return UInt32BitsToFloat(sign | fExp | (mant << 13));
        }

        public static byte[] PackLinearStraightToFp16Premul(float[] linearStraightRgba, int width, int height)
        {
            byte[] bytes = new byte[width * height * 8];
            PackLinearStraightToFp16Premul(linearStraightRgba, width, height, bytes);
            return bytes;
        }

        public static void PackLinearStraightToFp16Premul(float[] linearStraightRgba, int width, int height, byte[] bytes)
        {
            int pixelCount = width * height;

            void PackRow(int row)
            {
                int rowStart = row * width;
                int rowEnd = rowStart + width;
                for (int p = rowStart; p < rowEnd; p++)
                {
                    int si = p * 4;
                    int di = p * 8;
                    float a = Clamp01(linearStraightRgba[si + 3]);
                    ushort hr = FloatToHalf(linearStraightRgba[si] * a);
                    ushort hg = FloatToHalf(linearStraightRgba[si + 1] * a);
                    ushort hb = FloatToHalf(linearStraightRgba[si + 2] * a);
                    ushort ha = FloatToHalf(a);
                    bytes[di] = (byte)(hr & 0xFF); bytes[di + 1] = (byte)(hr >> 8);
                    bytes[di + 2] = (byte)(hg & 0xFF); bytes[di + 3] = (byte)(hg >> 8);
                    bytes[di + 4] = (byte)(hb & 0xFF); bytes[di + 5] = (byte)(hb >> 8);
                    bytes[di + 6] = (byte)(ha & 0xFF); bytes[di + 7] = (byte)(ha >> 8);
                }
            }

            if (pixelCount >= 131072)
            {
                System.Threading.Tasks.Parallel.For(0, height, PackRow);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    PackRow(row);
                }
            }
        }

        public static float[] UnpackFp16PremulToLinearStraight(byte[] fp16Bytes, int width, int height)
        {
            return UnpackFp16PremulRegionToLinearStraight(fp16Bytes, width, height, 0, 0, width, height);
        }

        /// <summary>
        /// 仅从紧凑 FP16 预乘缓冲中解包并反预乘指定矩形区域到线性光 Straight Alpha float[]，
        /// 避免为了导出选区而整张全屏解包产生 132–265 MB 临时 LOH 分配。
        /// </summary>
        public static float[] UnpackFp16PremulRegionToLinearStraight(
            byte[] fp16Bytes,
            int srcWidth,
            int srcHeight,
            int cropX,
            int cropY,
            int cropWidth,
            int cropHeight)
        {
            if (fp16Bytes == null) throw new ArgumentNullException(nameof(fp16Bytes));
            if (srcWidth <= 0 || srcHeight <= 0) throw new ArgumentOutOfRangeException(nameof(srcWidth));
            if (cropX < 0 || cropY < 0 || cropWidth <= 0 || cropHeight <= 0 ||
                cropX + cropWidth > srcWidth || cropY + cropHeight > srcHeight)
                throw new ArgumentOutOfRangeException(nameof(cropWidth), "裁剪区域超出 FP16 源图像边界");
            if (fp16Bytes.Length < srcWidth * srcHeight * 8)
                throw new ArgumentException("FP16 缓冲长度不足", nameof(fp16Bytes));

            int pixelCount = cropWidth * cropHeight;
            float[] dst = new float[pixelCount * 4];
            var lut = HalfToFloatLut;

            void UnpackRow(int row)
            {
                int srcRowBase = ((cropY + row) * srcWidth + cropX) * 8;
                int dstRowBase = row * cropWidth * 4;
                for (int col = 0; col < cropWidth; col++)
                {
                    int si = srcRowBase + col * 8;
                    int di = dstRowBase + col * 4;
                    float r = lut[fp16Bytes[si] | (fp16Bytes[si + 1] << 8)];
                    float g = lut[fp16Bytes[si + 2] | (fp16Bytes[si + 3] << 8)];
                    float b = lut[fp16Bytes[si + 4] | (fp16Bytes[si + 5] << 8)];
                    float a = lut[fp16Bytes[si + 6] | (fp16Bytes[si + 7] << 8)];
                    if (a > 1e-6f && a < 1.0f)
                    {
                        float invA = 1.0f / a;
                        dst[di] = r * invA;
                        dst[di + 1] = g * invA;
                        dst[di + 2] = b * invA;
                    }
                    else
                    {
                        dst[di] = a <= 1e-6f ? 0f : r;
                        dst[di + 1] = a <= 1e-6f ? 0f : g;
                        dst[di + 2] = a <= 1e-6f ? 0f : b;
                    }
                    dst[di + 3] = Clamp01(a);
                }
            }

            if (pixelCount >= 65536)
            {
                Parallel.For(0, cropHeight, UnpackRow);
            }
            else
            {
                for (int row = 0; row < cropHeight; row++)
                {
                    UnpackRow(row);
                }
            }
            return dst;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint FloatToUInt32Bits(float value)
        {
            var u = new FloatUInt32Union { FloatValue = value };
            return u.UIntValue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float UInt32BitsToFloat(uint bits)
        {
            var u = new FloatUInt32Union { UIntValue = bits };
            return u.FloatValue;
        }

        #endregion
    }
}

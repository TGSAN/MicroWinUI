using Microsoft.Graphics.Canvas;
using System;
using System.Text;
using System.Threading.Tasks;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// 与容器无关的 ISO 21496-1 Gain Map 核心编解码辅助类（供 Ultra HDR JPEG 与 Ultra HDR PNG 共享）
    /// </summary>
    public static class GainMapHelper
    {
        public static readonly byte[] Iso21496UrnSig = Encoding.ASCII.GetBytes("urn:iso:std:iso:ts:21496:-1\0");

        /// <summary>
        /// Gain Map 编码预处理结果
        /// </summary>
        public sealed class EncodedGainMapResult
        {
            public float[] SdrEncodedRgba { get; set; }
            public float[] GainMapRgba { get; set; }
            public GainMapMetadata Metadata { get; set; }
            public ParsedIccProfile EffectivePrimaryIcc { get; set; }
        }

        /// <summary>
        /// 解析 ISO 21496-1 二进制元数据负载（自动兼容可选的 urn:iso:std:iso:ts:21496:-1\0 前缀）
        /// </summary>
        public static GainMapMetadata ParseIso21496Payload(byte[] data)
        {
            if (data == null || data.Length == 0) return null;

            byte[] payload = data;
            if (data.Length > Iso21496UrnSig.Length && StartsWith(data, Iso21496UrnSig))
            {
                int rem = data.Length - Iso21496UrnSig.Length;
                payload = new byte[rem];
                Buffer.BlockCopy(data, Iso21496UrnSig.Length, payload, 0, rem);
            }

            return UltraHdrJpegCodec.ParseIso21496Metadata(payload);
        }

        private static bool StartsWith(byte[] data, byte[] prefix)
        {
            if (data.Length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (data[i] != prefix[i]) return false;
            }
            return true;
        }

        /// <summary>
        /// 构建 SDR 编码像素、Gain Map 像素及 ISO 21496-1 元数据（完整保留 Alpha，并防止透明像素污染增益范围）
        /// </summary>
        public static EncodedGainMapResult BuildSdrAndGainMap(
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo colorInfo,
            CanvasDevice device,
            float[] explicitSdrBaseLinearRgba = null,
            double sdrReferenceWhiteNits = ColorMath.DefaultSdrReferenceWhiteNits)
        {
            int pixelCount = width * height;
            colorInfo ??= new ImageColorInfo();

            ParsedIccProfile primaryIcc = (colorInfo.IccProfileBytes != null && colorInfo.IccProfileBytes.Length >= 128)
                ? IccProfileParser.Parse(colorInfo.IccProfileBytes)
                : null;
            // 如果源 ICC 是 HDR/线性，不适合作为 SDR Primary 的 ICC，改用标准 sRGB
            if (primaryIcc != null && (primaryIcc.IsLikelyHdr || primaryIcc.IsLikelyLinear))
            {
                primaryIcc = null;
            }

            // 1. 将工作空间 HDR 像素转为相对 SDR 白点标度 (1.0 = SDR 纸白，必须与生成 SDR Base 所用参考白点严格一致)
            double safeRefWhite = sdrReferenceWhiteNits > 10.0
                ? sdrReferenceWhiteNits
                : ColorMath.DefaultSdrReferenceWhiteNits;
            double toRelative = colorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits
                ? ColorMath.ScRgbWhiteNits / safeRefWhite
                : 1.0;

            bool workInBaseSpace = primaryIcc != null && primaryIcc.IsMatrixShaper && !primaryIcc.HasLut;
            bool hasExplicitSdr = explicitSdrBaseLinearRgba != null && explicitSdrBaseLinearRgba.Length == pixelCount * 4;
            float[] hdrRel = new float[pixelCount * 4];
            float[] sdrLin = new float[pixelCount * 4];

            void BuildRow(int row)
            {
                int rowStart = row * width * 4;
                int rowEnd = rowStart + width * 4;
                for (int i = rowStart; i < rowEnd; i += 4)
                {
                    double r = workingLinearStraightRgba[i] * toRelative;
                    double g = workingLinearStraightRgba[i + 1] * toRelative;
                    double b = workingLinearStraightRgba[i + 2] * toRelative;

                    if (workInBaseSpace)
                    {
                        primaryIcc.FromBt709.Transform(r, g, b, out r, out g, out b);
                    }

                    r = Math.Max(0.0, r);
                    g = Math.Max(0.0, g);
                    b = Math.Max(0.0, b);

                    float alpha = ColorMath.Clamp01(hasExplicitSdr ? explicitSdrBaseLinearRgba[i + 3] : workingLinearStraightRgba[i + 3]);

                    hdrRel[i] = (float)r;
                    hdrRel[i + 1] = (float)g;
                    hdrRel[i + 2] = (float)b;
                    hdrRel[i + 3] = alpha;

                    if (hasExplicitSdr)
                    {
                        double er = explicitSdrBaseLinearRgba[i];
                        double eg = explicitSdrBaseLinearRgba[i + 1];
                        double eb = explicitSdrBaseLinearRgba[i + 2];
                        if (workInBaseSpace)
                        {
                            primaryIcc.FromBt709.Transform(er, eg, eb, out er, out eg, out eb);
                        }
                        sdrLin[i] = (float)ColorMath.Clamp01(er);
                        sdrLin[i + 1] = (float)ColorMath.Clamp01(eg);
                        sdrLin[i + 2] = (float)ColorMath.Clamp01(eb);
                        sdrLin[i + 3] = alpha;
                    }
                    else
                    {
                        ColorMath.ToneMapHighlightRollOff(r, g, b, out double sr, out double sg, out double sb);
                        sdrLin[i] = (float)sr;
                        sdrLin[i + 1] = (float)sg;
                        sdrLin[i + 2] = (float)sb;
                        sdrLin[i + 3] = alpha;
                    }
                }
            }

            if (pixelCount >= 65536)
            {
                Parallel.For(0, height, BuildRow);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    BuildRow(row);
                }
            }

            // 2. 在目标 Primary 色域编码 SDR Base（保留 Alpha）
            float[] sdrEncoded;
            if (workInBaseSpace)
            {
                sdrEncoded = EncodeTrcOnly(sdrLin, pixelCount, primaryIcc);
            }
            else if (primaryIcc != null)
            {
                sdrEncoded = IccProfileParser.ConvertWorkingScRgbToIccRgba(sdrLin, width, height, primaryIcc, LuminanceReference.SdrRelative, device, clampOutput: true);
            }
            else
            {
                sdrEncoded = ColorMath.ConvertWorkingScRgbToCicpRgba(sdrLin, pixelCount, CicpColorSpace.Srgb, LuminanceReference.SdrRelative, clampOutput: true);
            }

            // 确保编码后的 Alpha 与 sdrLin 完全一致
            for (int i = 3; i < pixelCount * 4; i += 4)
            {
                sdrEncoded[i] = sdrLin[i];
            }

            // 3. 反算 Gain Map（log2((hdr + offset) / (sdr + offset))），单遍多核并行消除双重 Math.Log
            const double offset = 1.0 / 64.0;
            const double InvLn2 = 1.44269504088896340736;
            bool useMultiChannel = colorInfo.GainMap?.IsMultiChannel ?? false;
            float[] logBoosts = new float[pixelCount * 3];
            double[] minLog = { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            double[] maxLog = { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
            double globalMaxDiff = 0.0;
            object reduceLock = new object();

            void ComputeLogRowRange(int startRow, int endRow, bool trackChannelDiff)
            {
                double lMin0 = double.PositiveInfinity, lMin1 = double.PositiveInfinity, lMin2 = double.PositiveInfinity;
                double lMax0 = double.NegativeInfinity, lMax1 = double.NegativeInfinity, lMax2 = double.NegativeInfinity;
                double lMaxDiff = 0.0;

                for (int row = startRow; row < endRow; row++)
                {
                    int pStart = row * width;
                    int pEnd = pStart + width;
                    for (int p = pStart; p < pEnd; p++)
                    {
                        int i = p * 4;
                        int li = p * 3;
                        if (sdrLin[i + 3] <= 1e-4f)
                        {
                            logBoosts[li] = logBoosts[li + 1] = logBoosts[li + 2] = 0f;
                            continue;
                        }

                        double lr = Math.Log((hdrRel[i] + offset) / (sdrLin[i] + offset)) * InvLn2;
                        double lg = Math.Log((hdrRel[i + 1] + offset) / (sdrLin[i + 1] + offset)) * InvLn2;
                        double lb = Math.Log((hdrRel[i + 2] + offset) / (sdrLin[i + 2] + offset)) * InvLn2;

                        logBoosts[li] = (float)lr;
                        logBoosts[li + 1] = (float)lg;
                        logBoosts[li + 2] = (float)lb;

                        if (lr < lMin0) lMin0 = lr; if (lr > lMax0) lMax0 = lr;
                        if (lg < lMin1) lMin1 = lg; if (lg > lMax1) lMax1 = lg;
                        if (lb < lMin2) lMin2 = lb; if (lb > lMax2) lMax2 = lb;

                        if (trackChannelDiff)
                        {
                            double diff = Math.Max(Math.Abs(lr - lg), Math.Max(Math.Abs(lg - lb), Math.Abs(lr - lb)));
                            if (diff > lMaxDiff) lMaxDiff = diff;
                        }
                    }
                }

                lock (reduceLock)
                {
                    if (lMin0 < minLog[0]) minLog[0] = lMin0; if (lMax0 > maxLog[0]) maxLog[0] = lMax0;
                    if (lMin1 < minLog[1]) minLog[1] = lMin1; if (lMax1 > maxLog[1]) maxLog[1] = lMax1;
                    if (lMin2 < minLog[2]) minLog[2] = lMin2; if (lMax2 > maxLog[2]) maxLog[2] = lMax2;
                    if (lMaxDiff > globalMaxDiff) globalMaxDiff = lMaxDiff;
                }
            }

            if (pixelCount >= 65536)
            {
                const int rowsPerChunk = 64;
                int chunks = (height + rowsPerChunk - 1) / rowsPerChunk;
                Parallel.For(0, chunks, c =>
                {
                    int r0 = c * rowsPerChunk;
                    int r1 = Math.Min(height, r0 + rowsPerChunk);
                    ComputeLogRowRange(r0, r1, !useMultiChannel);
                });
            }
            else
            {
                ComputeLogRowRange(0, height, !useMultiChannel);
            }

            if (!useMultiChannel)
            {
                if (globalMaxDiff > 0.05)
                {
                    // 已直接填充 3 通道 logBoosts 与 minLog/maxLog，零重算！
                    useMultiChannel = true;
                }
                else
                {
                    // 单通道亮度增益足够时，覆盖为统一亮度对数增益
                    double sMin = double.PositiveInfinity;
                    double sMax = double.NegativeInfinity;
                    object sLock = new object();

                    void ComputeLumaRowRange(int startRow, int endRow)
                    {
                        double lMin = double.PositiveInfinity;
                        double lMax = double.NegativeInfinity;
                        for (int row = startRow; row < endRow; row++)
                        {
                            int pStart = row * width;
                            int pEnd = pStart + width;
                            for (int p = pStart; p < pEnd; p++)
                            {
                                int i = p * 4;
                                int li = p * 3;
                                if (sdrLin[i + 3] <= 1e-4f)
                                {
                                    logBoosts[li] = logBoosts[li + 1] = logBoosts[li + 2] = 0f;
                                    continue;
                                }
                                double hy = Math.Max(0.0, 0.2126 * hdrRel[i] + 0.7152 * hdrRel[i + 1] + 0.0722 * hdrRel[i + 2]);
                                double sy = Math.Max(0.0, 0.2126 * sdrLin[i] + 0.7152 * sdrLin[i + 1] + 0.0722 * sdrLin[i + 2]);
                                double lb = Math.Log((hy + offset) / (sy + offset)) * InvLn2;
                                logBoosts[li] = logBoosts[li + 1] = logBoosts[li + 2] = (float)lb;
                                if (lb < lMin) lMin = lb;
                                if (lb > lMax) lMax = lb;
                            }
                        }
                        lock (sLock)
                        {
                            if (lMin < sMin) sMin = lMin;
                            if (lMax > sMax) sMax = lMax;
                        }
                    }

                    if (pixelCount >= 65536)
                    {
                        const int rowsPerChunk = 64;
                        int chunks = (height + rowsPerChunk - 1) / rowsPerChunk;
                        Parallel.For(0, chunks, c =>
                        {
                            int r0 = c * rowsPerChunk;
                            int r1 = Math.Min(height, r0 + rowsPerChunk);
                            ComputeLumaRowRange(r0, r1);
                        });
                    }
                    else
                    {
                        ComputeLumaRowRange(0, height);
                    }
                    minLog[0] = minLog[1] = minLog[2] = sMin;
                    maxLog[0] = maxLog[1] = maxLog[2] = sMax;
                }
            }

            // 保护范围避免除零（若整图全透明则安全回退到 [0.0, 0.01]）
            for (int c = 0; c < 3; c++)
            {
                if (double.IsInfinity(minLog[c]) || double.IsNaN(minLog[c])) minLog[c] = 0.0;
                if (double.IsInfinity(maxLog[c]) || double.IsNaN(maxLog[c])) maxLog[c] = 0.0;
                if (maxLog[c] - minLog[c] < 1e-4)
                {
                    maxLog[c] = minLog[c] + 0.01;
                }
            }

            double hdrCapMin = 0.0;
            double hdrCapMax = Math.Max(0.01, Math.Max(maxLog[0], Math.Max(maxLog[1], maxLog[2])));

            var outMeta = new GainMapMetadata
            {
                GainMapMin = minLog,
                GainMapMax = maxLog,
                Gamma = new[] { 1.0, 1.0, 1.0 },
                OffsetSdr = new[] { offset, offset, offset },
                OffsetHdr = new[] { offset, offset, offset },
                HdrCapacityMin = hdrCapMin,
                HdrCapacityMax = hdrCapMax,
                BaseRenditionIsHdr = false,
                UseBaseColorSpace = true,
                IsMultiChannel = useMultiChannel,
                GainMapWidth = width,
                GainMapHeight = height
            };

            float[] gmRgba = new float[pixelCount * 4];
            double invRange0 = 1.0 / (maxLog[0] - minLog[0]);
            double invRange1 = 1.0 / (maxLog[1] - minLog[1]);
            double invRange2 = 1.0 / (maxLog[2] - minLog[2]);
            double mn0 = minLog[0], mn1 = minLog[1], mn2 = minLog[2];

            void NormalizeRow(int row)
            {
                int pStart = row * width;
                int pEnd = pStart + width;
                for (int p = pStart; p < pEnd; p++)
                {
                    int si = p * 3;
                    int di = p * 4;
                    gmRgba[di] = (float)ColorMath.Clamp01((logBoosts[si] - mn0) * invRange0);
                    gmRgba[di + 1] = (float)ColorMath.Clamp01((logBoosts[si + 1] - mn1) * invRange1);
                    gmRgba[di + 2] = (float)ColorMath.Clamp01((logBoosts[si + 2] - mn2) * invRange2);
                    gmRgba[di + 3] = 1.0f;
                }
            }

            if (pixelCount >= 65536)
            {
                Parallel.For(0, height, NormalizeRow);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    NormalizeRow(row);
                }
            }

            return new EncodedGainMapResult
            {
                SdrEncodedRgba = sdrEncoded,
                GainMapRgba = gmRgba,
                Metadata = outMeta,
                EffectivePrimaryIcc = primaryIcc
            };
        }

        /// <summary>
        /// 将 Gain Map 应用于线性光 SDR 基础层，重建 HDR 像素（保留 Alpha 通道）
        /// </summary>
        public static float[] ApplyGainMap(
            float[] baseLinearRgba,
            int width,
            int height,
            float[] gmRgba,
            int gmW,
            int gmH,
            GainMapMetadata meta)
        {
            int pixelCount = width * height;
            float[] dst = new float[pixelCount * 4];

            double gMin0 = meta.GainMapMin[0], gMin1 = meta.GainMapMin[1], gMin2 = meta.GainMapMin[2];
            double gMax0 = meta.GainMapMax[0], gMax1 = meta.GainMapMax[1], gMax2 = meta.GainMapMax[2];
            double gam0 = meta.Gamma[0] > 1e-6 ? 1.0 / meta.Gamma[0] : 1.0;
            double gam1 = meta.Gamma[1] > 1e-6 ? 1.0 / meta.Gamma[1] : 1.0;
            double gam2 = meta.Gamma[2] > 1e-6 ? 1.0 / meta.Gamma[2] : 1.0;
            double os0 = meta.OffsetSdr[0], os1 = meta.OffsetSdr[1], os2 = meta.OffsetSdr[2];
            double oh0 = meta.OffsetHdr[0], oh1 = meta.OffsetHdr[1], oh2 = meta.OffsetHdr[2];
            double dir = meta.BaseRenditionIsHdr ? -1.0 : 1.0;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int p = y * width + x;
                    int i = p * 4;

                    double g0, g1, g2;
                    if (gmW == width && gmH == height)
                    {
                        g0 = gmRgba[i];
                        g1 = meta.IsMultiChannel ? gmRgba[i + 1] : g0;
                        g2 = meta.IsMultiChannel ? gmRgba[i + 2] : g0;
                    }
                    else
                    {
                        double fx = (x + 0.5) * gmW / width - 0.5;
                        double fy = (y + 0.5) * gmH / height - 0.5;
                        SampleBilinear(gmRgba, gmW, gmH, fx, fy, out g0, out g1, out g2);
                        if (!meta.IsMultiChannel) { g1 = g0; g2 = g0; }
                    }

                    double lr0 = Math.Pow(ColorMath.Clamp01(g0), gam0);
                    double lr1 = Math.Pow(ColorMath.Clamp01(g1), gam1);
                    double lr2 = Math.Pow(ColorMath.Clamp01(g2), gam2);

                    double lb0 = (gMin0 * (1.0 - lr0) + gMax0 * lr0) * dir;
                    double lb1 = (gMin1 * (1.0 - lr1) + gMax1 * lr1) * dir;
                    double lb2 = (gMin2 * (1.0 - lr2) + gMax2 * lr2) * dir;

                    dst[i] = (float)Math.Max(0.0, (Math.Max(0.0, baseLinearRgba[i]) + os0) * Math.Pow(2.0, lb0) - oh0);
                    dst[i + 1] = (float)Math.Max(0.0, (Math.Max(0.0, baseLinearRgba[i + 1]) + os1) * Math.Pow(2.0, lb1) - oh1);
                    dst[i + 2] = (float)Math.Max(0.0, (Math.Max(0.0, baseLinearRgba[i + 2]) + os2) * Math.Pow(2.0, lb2) - oh2);
                    dst[i + 3] = baseLinearRgba[i + 3];
                }
            }

            return dst;
        }

        public static float[] DecodeTrcOnly(float[] src, int pixelCount, ParsedIccProfile profile)
        {
            float[] dst = new float[pixelCount * 4];
            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                dst[i] = (float)profile.RedTrc.Evaluate(src[i]);
                dst[i + 1] = (float)profile.GreenTrc.Evaluate(src[i + 1]);
                dst[i + 2] = (float)profile.BlueTrc.Evaluate(src[i + 2]);
                dst[i + 3] = src[i + 3];
            }
            return dst;
        }

        public static float[] EncodeTrcOnly(float[] src, int pixelCount, ParsedIccProfile profile)
        {
            float[] dst = new float[pixelCount * 4];
            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                dst[i] = (float)ColorMath.Clamp01(profile.RedTrc.EvaluateInverse(src[i]));
                dst[i + 1] = (float)ColorMath.Clamp01(profile.GreenTrc.EvaluateInverse(src[i + 1]));
                dst[i + 2] = (float)ColorMath.Clamp01(profile.BlueTrc.EvaluateInverse(src[i + 2]));
                dst[i + 3] = ColorMath.Clamp01(src[i + 3]);
            }
            return dst;
        }

        public static float[] TransformMatrixRgba(float[] src, int pixelCount, Matrix3x3D mat)
        {
            float[] dst = new float[pixelCount * 4];
            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                mat.Transform(src[i], src[i + 1], src[i + 2], out double r, out double g, out double b);
                dst[i] = (float)r;
                dst[i + 1] = (float)g;
                dst[i + 2] = (float)b;
                dst[i + 3] = src[i + 3];
            }
            return dst;
        }

        private static void SampleBilinear(float[] img, int w, int h, double fx, double fy, out double r, out double g, out double b)
        {
            fx = Math.Max(0, Math.Min(w - 1, fx));
            fy = Math.Max(0, Math.Min(h - 1, fy));
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            int x1 = Math.Min(w - 1, x0 + 1), y1 = Math.Min(h - 1, y0 + 1);
            double tx = fx - x0, ty = fy - y0;

            int i00 = (y0 * w + x0) * 4;
            int i10 = (y0 * w + x1) * 4;
            int i01 = (y1 * w + x0) * 4;
            int i11 = (y1 * w + x1) * 4;

            r = Lerp(Lerp(img[i00], img[i10], tx), Lerp(img[i01], img[i11], tx), ty);
            g = Lerp(Lerp(img[i00 + 1], img[i10 + 1], tx), Lerp(img[i01 + 1], img[i11 + 1], tx), ty);
            b = Lerp(Lerp(img[i00 + 2], img[i10 + 2], tx), Lerp(img[i01 + 2], img[i11 + 2], tx), ty);
        }

        private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    }
}

using Microsoft.Graphics.Canvas;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using static MicroWinUI.Imaging.LibJxlNative;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// JPEG XL (.jxl) SDR / 广色域 ICC / HDR (PQ / HLG / Linear Float) 编解码器
    /// 基于 PhotoSauce.NativeCodecs.Libjxl 内置的 libjxl 0.11.x 原生库
    /// </summary>
    public static class JxlCodec
    {
        public static bool IsJxl(byte[] data)
        {
            if (data == null || data.Length < 2) return false;
            try
            {
                var sig = JxlSignatureCheck(data, (UIntPtr)Math.Min(data.Length, 16));
                return sig == JxlSignature.Codestream || sig == JxlSignature.Container;
            }
            catch
            {
                // 纯字节兜底检查: 裸码流 FF 0A 或 ISOBMFF 容器签名
                if (data[0] == 0xFF && data[1] == 0x0A) return true;
                if (data.Length >= 12 &&
                    data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x00 && data[3] == 0x0C &&
                    data[4] == (byte)'J' && data[5] == (byte)'X' && data[6] == (byte)'L' && data[7] == (byte)' ' &&
                    data[8] == 0x0D && data[9] == 0x0A && data[10] == 0x87 && data[11] == 0x0A)
                    return true;
                return false;
            }
        }

        public static Task<LoadedImageDocument> DecodeAsync(byte[] jxlBytes, CanvasDevice device)
        {
            return Task.Run(() => DecodeCore(jxlBytes, device));
        }

        private static LoadedImageDocument DecodeCore(byte[] jxlBytes, CanvasDevice device)
        {
            if (jxlBytes == null || jxlBytes.Length == 0)
                throw new InvalidDataException("JXL 数据为空");

            IntPtr dec = JxlDecoderCreate(IntPtr.Zero);
            if (dec == IntPtr.Zero)
                throw new InvalidOperationException("创建 JxlDecoder 失败");

            GCHandle inputHandle = default;
            GCHandle outputHandle = default;

            try
            {
                int events = (int)(JxlDecoderStatus.BasicInfo | JxlDecoderStatus.ColorEncoding | JxlDecoderStatus.FullImage);
                if (JxlDecoderSubscribeEvents(dec, events) != JxlDecoderStatus.Success)
                    throw new InvalidOperationException("JxlDecoderSubscribeEvents 失败");

                // 自动处理 EXIF 方向，不让 libjxl 预乘保持 Straight Alpha
                JxlDecoderSetKeepOrientation(dec, 0);
                JxlDecoderSetUnpremultiplyAlpha(dec, 1);

                inputHandle = GCHandle.Alloc(jxlBytes, GCHandleType.Pinned);
                if (JxlDecoderSetInput(dec, inputHandle.AddrOfPinnedObject(), (UIntPtr)jxlBytes.Length) != JxlDecoderStatus.Success)
                    throw new InvalidOperationException("JxlDecoderSetInput 失败");
                JxlDecoderCloseInput(dec);

                JxlBasicInfo basicInfo = default;
                bool hasBasicInfo = false;
                bool hasEncodedProfile = false;
                JxlColorEncoding encodedProfile = default;
                byte[] iccBytes = null;
                float[] decodedRgba = null;
                JxlPixelFormat outFormat = new JxlPixelFormat
                {
                    NumChannels = 4,
                    DataType = JxlDataType.Float,
                    Endianness = JxlEndianness.NativeEndian,
                    Align = UIntPtr.Zero
                };

                while (true)
                {
                    var status = JxlDecoderProcessInput(dec);
                    if (status == JxlDecoderStatus.Error)
                        throw new InvalidDataException("libjxl 解码失败");
                    if (status == JxlDecoderStatus.NeedMoreInput)
                        throw new InvalidDataException("JXL 数据不完整");
                    if (status == JxlDecoderStatus.BasicInfo)
                    {
                        if (JxlDecoderGetBasicInfo(dec, out basicInfo) != JxlDecoderStatus.Success)
                            throw new InvalidDataException("读取 JXL BasicInfo 失败");
                        hasBasicInfo = true;
                    }
                    else if (status == JxlDecoderStatus.ColorEncoding)
                    {
                        // 优先获取原始编码的色彩空间（精确 CICP/PQ/HLG/Linear/P3/sRGB）
                        var encRes = JxlDecoderGetColorAsEncodedProfile(dec, JxlColorProfileTarget.Original, out encodedProfile);
                        if (encRes == JxlDecoderStatus.Success)
                        {
                            hasEncodedProfile = true;
                        }
                        else
                        {
                            // 若原图携带自定义 ICC Profile，读取完整 ICC 字节
                            if (JxlDecoderGetICCProfileSize(dec, JxlColorProfileTarget.Original, out UIntPtr iccSize) == JxlDecoderStatus.Success &&
                                (ulong)iccSize > 0)
                            {
                                iccBytes = new byte[(int)(ulong)iccSize];
                                if (JxlDecoderGetColorAsICCProfile(dec, JxlColorProfileTarget.Original, iccBytes, iccSize) != JxlDecoderStatus.Success)
                                    iccBytes = null;
                            }
                        }

                        // 若未保留原始色彩空间（XYB 有损编码）且 Original 无 encoded profile，检查 Data 目标是否有编码描述
                        if (hasEncodedProfile)
                        {
                            JxlDecoderSetPreferredColorProfile(dec, ref encodedProfile);
                        }
                        else if (basicInfo.UsesOriginalProfile == 0 &&
                                 JxlDecoderGetColorAsEncodedProfile(dec, JxlColorProfileTarget.Data, out JxlColorEncoding dataEnc) == JxlDecoderStatus.Success)
                        {
                            // 仅在没有原始 ICC 时采用 Data 编码；若有原始 ICC 则优先通过 PreferredColorProfile/Data 保持一致
                            if (iccBytes == null)
                            {
                                encodedProfile = dataEnc;
                                hasEncodedProfile = true;
                                JxlDecoderSetPreferredColorProfile(dec, ref encodedProfile);
                            }
                        }
                    }
                    else if (status == JxlDecoderStatus.NeedImageOutBuffer)
                    {
                        if (JxlDecoderImageOutBufferSize(dec, ref outFormat, out UIntPtr bufSize) != JxlDecoderStatus.Success)
                            throw new InvalidOperationException("JxlDecoderImageOutBufferSize 失败");
                        int floatCount = (int)((ulong)bufSize / sizeof(float));
                        decodedRgba = new float[floatCount];
                        outputHandle = GCHandle.Alloc(decodedRgba, GCHandleType.Pinned);
                        if (JxlDecoderSetImageOutBuffer(dec, ref outFormat, outputHandle.AddrOfPinnedObject(), bufSize) != JxlDecoderStatus.Success)
                            throw new InvalidOperationException("JxlDecoderSetImageOutBuffer 失败");
                    }
                    else if (status == JxlDecoderStatus.FullImage)
                    {
                        // 完整第一帧已解码
                        break;
                    }
                    else if (status == JxlDecoderStatus.Success)
                    {
                        break;
                    }
                }

                if (!hasBasicInfo || decodedRgba == null)
                    throw new InvalidDataException("未能解码出 JXL 图像数据");

                int width = (int)basicInfo.XSize;
                int height = (int)basicInfo.YSize;
                int pixelCount = width * height;

                var jxlMeta = new JxlSourceMetadata
                {
                    BitsPerSample = basicInfo.BitsPerSample,
                    ExponentBitsPerSample = basicInfo.ExponentBitsPerSample,
                    IntensityTarget = basicInfo.IntensityTarget,
                    MinNits = basicInfo.MinNits,
                    UsesOriginalProfile = basicInfo.UsesOriginalProfile != 0,
                    RelativeToMaxDisplay = basicInfo.RelativeToMaxDisplay != 0,
                    LinearBelow = basicInfo.LinearBelow,
                    HasAlpha = basicInfo.AlphaBits > 0,
                    AlphaPremultiplied = basicInfo.AlphaPremultiplied != 0,
                    AlphaBits = basicInfo.AlphaBits,
                    AlphaExponentBits = basicInfo.AlphaExponentBits,
                    HasEncodedColorProfile = hasEncodedProfile
                };

                var colorInfo = new ImageColorInfo
                {
                    BitDepth = (int)basicInfo.BitsPerSample,
                    IsFloatingPoint = basicInfo.ExponentBitsPerSample > 0,
                    JxlMetadata = jxlMeta,
                    IccProfileBytes = iccBytes
                };

                float[] workingLinear;
                if (hasEncodedProfile)
                {
                    jxlMeta.ColorSpace = (int)encodedProfile.ColorSpace;
                    jxlMeta.WhitePoint = (int)encodedProfile.WhitePoint;
                    jxlMeta.WhitePointXy = new[] { encodedProfile.WhitePointXy0, encodedProfile.WhitePointXy1 };
                    jxlMeta.Primaries = (int)encodedProfile.Primaries;
                    jxlMeta.PrimariesRedXy = new[] { encodedProfile.PrimariesRedXy0, encodedProfile.PrimariesRedXy1 };
                    jxlMeta.PrimariesGreenXy = new[] { encodedProfile.PrimariesGreenXy0, encodedProfile.PrimariesGreenXy1 };
                    jxlMeta.PrimariesBlueXy = new[] { encodedProfile.PrimariesBlueXy0, encodedProfile.PrimariesBlueXy1 };
                    jxlMeta.TransferFunction = (int)encodedProfile.TransferFunction;
                    jxlMeta.Gamma = encodedProfile.Gamma;
                    jxlMeta.RenderingIntent = (int)encodedProfile.RenderingIntent;

                    workingLinear = ConvertJxlEncodedToWorking(decodedRgba, pixelCount, encodedProfile, basicInfo, colorInfo);
                }
                else if (iccBytes != null && iccBytes.Length >= 128)
                {
                    var parsedIcc = IccProfileParser.Parse(iccBytes);
                    colorInfo.IccProfileDescription = parsedIcc?.Description;
                    if (parsedIcc != null && parsedIcc.Cicp.HasValue)
                    {
                        colorInfo.Kind = ColorEncodingKind.Cicp;
                        colorInfo.Cicp = parsedIcc.Cicp;
                        colorInfo.IsHdr = parsedIcc.Cicp.Value.IsHdrTransfer;
                        colorInfo.LuminanceReference = colorInfo.IsHdr
                            ? LuminanceReference.HdrAbsolute80Nits
                            : LuminanceReference.SdrRelative;
                        double hlgPeak = basicInfo.IntensityTarget > 0 ? basicInfo.IntensityTarget : 1000.0;
                        workingLinear = ColorMath.ConvertCicpRgbaToWorkingScRgb(decodedRgba, pixelCount, parsedIcc.Cicp.Value, hlgPeak);
                    }
                    else
                    {
                        colorInfo.Kind = ColorEncodingKind.IccProfile;
                        colorInfo.IsHdr = (parsedIcc?.IsLikelyHdr ?? false) || basicInfo.IntensityTarget > 260f;
                        colorInfo.LuminanceReference = colorInfo.IsHdr
                            ? LuminanceReference.HdrAbsolute80Nits
                            : LuminanceReference.SdrRelative;
                        workingLinear = IccProfileParser.ConvertIccRgbaToWorkingScRgb(decodedRgba, width, height, parsedIcc, device);
                    }
                }
                else
                {
                    // 默认 sRGB
                    colorInfo.Kind = ColorEncodingKind.Srgb;
                    colorInfo.IsHdr = false;
                    colorInfo.LuminanceReference = LuminanceReference.SdrRelative;
                    workingLinear = ColorMath.ConvertCicpRgbaToWorkingScRgb(decodedRgba, pixelCount, CicpColorSpace.Srgb);
                }

                // 如果 libjxl 返回的 Alpha 是预乘的（即使请求了 unpremultiply），此处再安全兜底一次
                // 注意：我们已经调用了 JxlDecoderSetUnpremultiplyAlpha(dec, 1)，正常情况已是 Straight Alpha。

                return new LoadedImageDocument(ImageFileFormat.Jxl, width, height, workingLinear, colorInfo, device)
                {
                    HasAlpha = basicInfo.AlphaBits > 0
                };
            }
            finally
            {
                if (outputHandle.IsAllocated) outputHandle.Free();
                if (inputHandle.IsAllocated) inputHandle.Free();
                JxlDecoderDestroy(dec);
            }
        }

        public static Task<byte[]> EncodeAsync(
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo sourceColorInfo,
            CanvasDevice device,
            bool lossless = false,
            float distance = 0.5f)
        {
            return Task.Run(() => EncodeCore(workingLinearStraightRgba, width, height, sourceColorInfo, device, lossless, distance));
        }

        private static byte[] EncodeCore(
            float[] workingLinearStraightRgba,
            int width,
            int height,
            ImageColorInfo sourceColorInfo,
            CanvasDevice device,
            bool lossless,
            float distance)
        {
            var colorInfo = sourceColorInfo ?? new ImageColorInfo();
            int pixelCount = width * height;
            var jxlMeta = colorInfo.JxlMetadata;

            // 决定输出色彩编码模式：
            // 1. 源本身是 JXL 且有 EncodedProfile -> 严格保持源编码（PQ/HLG/Linear/P3/sRGB/Gamma）
            // 2. 源有自定义 ICC -> 严格保持自定义 ICC（并设 uses_original_profile = 1）
            // 3. 跨格式保存 HDR -> 默认输出 BT.2020 PQ 16-bit（intensity_target = 10000 nits）
            // 4. 跨格式保存 SDR CICP -> 映射为对应的 JxlColorEncoding
            // 5. 默认 SDR sRGB 8-bit
            bool useIccProfile = false;
            byte[] outIccBytes = null;
            JxlColorEncoding outEnc = default;
            uint bitsPerSample = 8;
            uint exponentBits = 0;
            float intensityTarget = 255.0f;
            float minNits = 0.0f;
            bool usesOriginalProfile = lossless;
            float[] encodeFloatRgba;

            if (jxlMeta != null && jxlMeta.HasEncodedColorProfile)
            {
                outEnc = new JxlColorEncoding
                {
                    ColorSpace = (JxlColorSpace)jxlMeta.ColorSpace,
                    WhitePoint = (JxlWhitePoint)jxlMeta.WhitePoint,
                    WhitePointXy0 = jxlMeta.WhitePointXy[0],
                    WhitePointXy1 = jxlMeta.WhitePointXy[1],
                    Primaries = (JxlPrimaries)jxlMeta.Primaries,
                    PrimariesRedXy0 = jxlMeta.PrimariesRedXy[0],
                    PrimariesRedXy1 = jxlMeta.PrimariesRedXy[1],
                    PrimariesGreenXy0 = jxlMeta.PrimariesGreenXy[0],
                    PrimariesGreenXy1 = jxlMeta.PrimariesGreenXy[1],
                    PrimariesBlueXy0 = jxlMeta.PrimariesBlueXy[0],
                    PrimariesBlueXy1 = jxlMeta.PrimariesBlueXy[1],
                    TransferFunction = (JxlTransferFunction)jxlMeta.TransferFunction,
                    Gamma = jxlMeta.Gamma,
                    RenderingIntent = (JxlRenderingIntent)jxlMeta.RenderingIntent
                };
                bitsPerSample = jxlMeta.BitsPerSample > 0 ? jxlMeta.BitsPerSample : (uint)(colorInfo.IsHdr ? 16 : 8);
                exponentBits = jxlMeta.ExponentBitsPerSample;
                intensityTarget = jxlMeta.IntensityTarget > 0 ? jxlMeta.IntensityTarget : (outEnc.TransferFunction == JxlTransferFunction.Pq ? 10000f : 255f);
                minNits = jxlMeta.MinNits;
                usesOriginalProfile = jxlMeta.UsesOriginalProfile || lossless;
                encodeFloatRgba = ConvertWorkingToJxlEncoded(workingLinearStraightRgba, pixelCount, outEnc, colorInfo.LuminanceReference, intensityTarget);
            }
            else if (colorInfo.Kind == ColorEncodingKind.IccProfile && colorInfo.IccProfileBytes != null && colorInfo.IccProfileBytes.Length >= 128)
            {
                useIccProfile = true;
                outIccBytes = colorInfo.IccProfileBytes;
                usesOriginalProfile = true; // libjxl 规范：使用自定义 ICC 时推荐/要求 uses_original_profile = 1
                var parsed = IccProfileParser.Parse(outIccBytes);
                bitsPerSample = (uint)Math.Max(8, colorInfo.BitDepth);
                exponentBits = colorInfo.IsFloatingPoint ? (uint)(colorInfo.BitDepth == 32 ? 8 : 5) : 0;
                intensityTarget = colorInfo.IsHdr ? Math.Max(1000f, colorInfo.EstimatedMaxLuminanceNits) : 255f;
                encodeFloatRgba = IccProfileParser.ConvertWorkingScRgbToIccRgba(
                    workingLinearStraightRgba, width, height, parsed, colorInfo.LuminanceReference, device,
                    clampOutput: !colorInfo.IsFloatingPoint);
            }
            else if (colorInfo.IsHdr)
            {
                // 保持 HDR CICP（PQ 或 HLG），否则跨格式 HDR 默认输出 BT.2020 PQ 16-bit
                CicpColorSpace cicp = (colorInfo.Kind == ColorEncodingKind.Cicp && colorInfo.Cicp.HasValue && colorInfo.Cicp.Value.IsHdrTransfer)
                    ? colorInfo.Cicp.Value
                    : CicpColorSpace.Bt2020Pq;

                outEnc = CicpToJxlColorEncoding(cicp);
                bitsPerSample = 16;
                exponentBits = 0;
                intensityTarget = cicp.TransferCharacteristics == 16
                    ? 10000.0f
                    : (colorInfo.MasteringDisplay.HasValue && colorInfo.MasteringDisplay.Value.MaxLuminanceNits > 0
                        ? colorInfo.MasteringDisplay.Value.MaxLuminanceNits
                        : 1000.0f);
                encodeFloatRgba = ColorMath.ConvertWorkingScRgbToCicpRgba(
                    workingLinearStraightRgba, pixelCount, cicp, colorInfo.LuminanceReference, intensityTarget, clampOutput: true);
            }
            else if (colorInfo.Kind == ColorEncodingKind.Cicp && colorInfo.Cicp.HasValue)
            {
                outEnc = CicpToJxlColorEncoding(colorInfo.Cicp.Value);
                bitsPerSample = (uint)(colorInfo.BitDepth >= 16 ? 16 : 8);
                intensityTarget = 255.0f;
                encodeFloatRgba = ColorMath.ConvertWorkingScRgbToCicpRgba(
                    workingLinearStraightRgba, pixelCount, colorInfo.Cicp.Value, colorInfo.LuminanceReference, clampOutput: true);
            }
            else
            {
                outEnc = CicpToJxlColorEncoding(CicpColorSpace.Srgb);
                bitsPerSample = (uint)(colorInfo.BitDepth >= 16 ? 16 : 8);
                intensityTarget = 255.0f;
                encodeFloatRgba = ColorMath.ConvertWorkingScRgbToCicpRgba(
                    workingLinearStraightRgba, pixelCount, CicpColorSpace.Srgb, colorInfo.LuminanceReference, clampOutput: true);
            }

            // 注意：libjxl 中 float 编码只允许 bits_per_sample=32/exp=8 或 16/exp=5
            if (exponentBits > 0)
            {
                if (bitsPerSample <= 16) { bitsPerSample = 16; exponentBits = 5; }
                else { bitsPerSample = 32; exponentBits = 8; }
            }

            // 决定最终无损/有损与 uses_original_profile 策略：
            // 1. 浮点 (exponentBits > 0): libjxl 不支持 SetFrameLossless(1) 配合浮点输入，改用 VarDCT/XYB 近无损 (distance=0.01 或指定 distance)
            // 2. 自定义 ICC: 保持 uses_original_profile = 1 以避免无 CMS 的 libjxl 构建丢失 ICC 色彩配置
            bool effectiveLossless = lossless || distance <= 0f;
            float effectiveDistance = distance;
            if (exponentBits > 0)
            {
                if (effectiveLossless)
                {
                    effectiveLossless = false;
                    effectiveDistance = 0.001f;
                }
                usesOriginalProfile = false;
            }
            else if (useIccProfile)
            {
                usesOriginalProfile = true;
            }

            // 注意：libjxl 规范：JxlEncoderSetFrameLossless(1) 必须配合 UsesOriginalProfile = 1
            if (effectiveLossless)
            {
                usesOriginalProfile = true;
            }

            bool hasAlpha = jxlMeta?.HasAlpha ?? HasAnyTransparency(workingLinearStraightRgba);

            IntPtr enc = JxlEncoderCreate(IntPtr.Zero);
            if (enc == IntPtr.Zero)
                throw new InvalidOperationException("创建 JxlEncoder 失败");

            GCHandle pixelHandle = default;
            try
            {
                JxlEncoderInitBasicInfo(out JxlBasicInfo info);
                info.XSize = (uint)width;
                info.YSize = (uint)height;
                info.BitsPerSample = bitsPerSample;
                info.ExponentBitsPerSample = exponentBits;
                info.IntensityTarget = intensityTarget;
                info.MinNits = minNits;
                info.UsesOriginalProfile = usesOriginalProfile ? 1 : 0;
                info.NumColorChannels = 3;
                if (hasAlpha)
                {
                    info.NumExtraChannels = 1;
                    info.AlphaBits = exponentBits > 0 ? bitsPerSample : Math.Min(bitsPerSample, 16u);
                    info.AlphaExponentBits = exponentBits;
                    info.AlphaPremultiplied = 0; // Straight Alpha
                }

                // 浮点或 >12-bit 整数必须使用 level 10（或让 libjxl 自动决定），强制设为 5 会触发 API_USAGE (129)
                if (exponentBits > 0 || bitsPerSample > 12)
                {
                    JxlEncoderSetCodestreamLevel(enc, 10);
                }

                if (JxlEncoderSetBasicInfo(enc, ref info) != JxlEncoderStatus.Success)
                    throw new InvalidOperationException($"JxlEncoderSetBasicInfo 失败，错误码: {JxlEncoderGetError(enc)} (bits={info.BitsPerSample}, exp={info.ExponentBitsPerSample}, orient={info.Orientation}, target={info.IntensityTarget}, origProf={info.UsesOriginalProfile})");

                if (useIccProfile)
                {
                    if (JxlEncoderSetICCProfile(enc, outIccBytes, (UIntPtr)outIccBytes.Length) != JxlEncoderStatus.Success)
                        throw new InvalidOperationException($"JxlEncoderSetICCProfile 失败，错误码: {JxlEncoderGetError(enc)}");
                }
                else
                {
                    if (JxlEncoderSetColorEncoding(enc, ref outEnc) != JxlEncoderStatus.Success)
                        throw new InvalidOperationException($"JxlEncoderSetColorEncoding 失败，错误码: {JxlEncoderGetError(enc)}");
                }

                IntPtr frameSettings = JxlEncoderFrameSettingsCreate(enc, IntPtr.Zero);
                if (frameSettings == IntPtr.Zero)
                    throw new InvalidOperationException("JxlEncoderFrameSettingsCreate 失败");

                // 合理速度/质量权衡
                JxlEncoderFrameSettingsSetOption(frameSettings, JxlEncoderFrameSettingId.Effort, 5);

                if (effectiveLossless)
                {
                    JxlEncoderSetFrameLossless(frameSettings, 1);
                }
                else
                {
                    JxlEncoderSetFrameLossless(frameSettings, 0);
                    JxlEncoderSetFrameDistance(frameSettings, effectiveDistance);
                }

                // 若输出不包含 Alpha，将 RGBA 紧凑打包为 RGB 3 通道
                uint channels = hasAlpha ? 4u : 3u;
                float[] packedInput;
                if (hasAlpha)
                {
                    packedInput = encodeFloatRgba;
                }
                else
                {
                    packedInput = new float[pixelCount * 3];
                    for (int p = 0; p < pixelCount; p++)
                    {
                        packedInput[p * 3] = encodeFloatRgba[p * 4];
                        packedInput[p * 3 + 1] = encodeFloatRgba[p * 4 + 1];
                        packedInput[p * 3 + 2] = encodeFloatRgba[p * 4 + 2];
                    }
                }

                // 对整数无损模式，使用 UInt16/UInt8 输入避免 libjxl 浮点->整数舍入拒绝；
                // 对 FP16 浮点无损/高质量模式，直接传入 JxlDataType.Float16 避免 libjxl 0.11 拒绝 Float->FP16 无损
                JxlPixelFormat pixelFormat;
                if (exponentBits == 5 && bitsPerSample == 16)
                {
                    ushort[] f16 = new ushort[packedInput.Length];
                    for (int i = 0; i < packedInput.Length; i++)
                        f16[i] = ColorMath.FloatToHalf(packedInput[i]);
                    pixelHandle = GCHandle.Alloc(f16, GCHandleType.Pinned);
                    pixelFormat = new JxlPixelFormat
                    {
                        NumChannels = channels,
                        DataType = JxlDataType.Float16,
                        Endianness = JxlEndianness.NativeEndian,
                        Align = UIntPtr.Zero
                    };
                    if (JxlEncoderAddImageFrame(frameSettings, ref pixelFormat, pixelHandle.AddrOfPinnedObject(), (UIntPtr)(f16.Length * sizeof(ushort))) != JxlEncoderStatus.Success)
                        throw new InvalidOperationException($"JxlEncoderAddImageFrame(f16) 失败，错误码: {JxlEncoderGetError(enc)}");
                }
                else if (exponentBits == 0 && (lossless || bitsPerSample == 16))
                {
                    if (bitsPerSample <= 8)
                    {
                        byte[] u8 = new byte[packedInput.Length];
                        for (int i = 0; i < packedInput.Length; i++)
                            u8[i] = (byte)Math.Max(0, Math.Min(255, Math.Round(packedInput[i] * 255.0f)));
                        pixelHandle = GCHandle.Alloc(u8, GCHandleType.Pinned);
                        pixelFormat = new JxlPixelFormat
                        {
                            NumChannels = channels,
                            DataType = JxlDataType.UInt8,
                            Endianness = JxlEndianness.NativeEndian,
                            Align = UIntPtr.Zero
                        };
                        if (JxlEncoderAddImageFrame(frameSettings, ref pixelFormat, pixelHandle.AddrOfPinnedObject(), (UIntPtr)u8.Length) != JxlEncoderStatus.Success)
                            throw new InvalidOperationException($"JxlEncoderAddImageFrame(u8) 失败，错误码: {JxlEncoderGetError(enc)}");
                    }
                    else
                    {
                        ushort[] u16 = new ushort[packedInput.Length];
                        for (int i = 0; i < packedInput.Length; i++)
                            u16[i] = (ushort)Math.Max(0, Math.Min(65535, Math.Round(packedInput[i] * 65535.0f)));
                        pixelHandle = GCHandle.Alloc(u16, GCHandleType.Pinned);
                        pixelFormat = new JxlPixelFormat
                        {
                            NumChannels = channels,
                            DataType = JxlDataType.UInt16,
                            Endianness = JxlEndianness.NativeEndian,
                            Align = UIntPtr.Zero
                        };
                        if (JxlEncoderAddImageFrame(frameSettings, ref pixelFormat, pixelHandle.AddrOfPinnedObject(), (UIntPtr)(u16.Length * sizeof(ushort))) != JxlEncoderStatus.Success)
                            throw new InvalidOperationException($"JxlEncoderAddImageFrame(u16) 失败，错误码: {JxlEncoderGetError(enc)}");
                    }
                }
                else
                {
                    pixelHandle = GCHandle.Alloc(packedInput, GCHandleType.Pinned);
                    pixelFormat = new JxlPixelFormat
                    {
                        NumChannels = channels,
                        DataType = JxlDataType.Float,
                        Endianness = JxlEndianness.NativeEndian,
                        Align = UIntPtr.Zero
                    };
                    if (JxlEncoderAddImageFrame(frameSettings, ref pixelFormat, pixelHandle.AddrOfPinnedObject(), (UIntPtr)(packedInput.Length * sizeof(float))) != JxlEncoderStatus.Success)
                        throw new InvalidOperationException($"JxlEncoderAddImageFrame(f32) 失败，错误码: {JxlEncoderGetError(enc)}");
                }

                JxlEncoderCloseInput(enc);

                // 循环读取编码输出
                using (var ms = new MemoryStream())
                {
                    byte[] chunk = new byte[65536];
                    var chunkHandle = GCHandle.Alloc(chunk, GCHandleType.Pinned);
                    try
                    {
                        while (true)
                        {
                            IntPtr nextOut = chunkHandle.AddrOfPinnedObject();
                            UIntPtr availOut = (UIntPtr)chunk.Length;
                            var status = JxlEncoderProcessOutput(enc, ref nextOut, ref availOut);
                            int written = chunk.Length - (int)(ulong)availOut;
                            if (written > 0) ms.Write(chunk, 0, written);

                            if (status == JxlEncoderStatus.Success)
                                break;
                            if (status == JxlEncoderStatus.NeedMoreOutput)
                                continue;
                            throw new InvalidOperationException($"JxlEncoderProcessOutput 失败: {status}, 错误码: {JxlEncoderGetError(enc)}");
                        }
                    }
                    finally
                    {
                        chunkHandle.Free();
                    }
                    return ms.ToArray();
                }
            }
            finally
            {
                if (pixelHandle.IsAllocated) pixelHandle.Free();
                JxlEncoderDestroy(enc);
            }
        }

        private static float[] ConvertJxlEncodedToWorking(
            float[] srcRgba,
            int pixelCount,
            JxlColorEncoding enc,
            JxlBasicInfo basicInfo,
            ImageColorInfo colorInfo)
        {
            Matrix3x3D toBt709 = GetJxlPrimariesToBt709(enc);
            double hlgPeak = basicInfo.IntensityTarget > 0 ? basicInfo.IntensityTarget : 1000.0;
            byte cicpPrim = enc.Primaries switch
            {
                JxlPrimaries.Bt2100 => 9,
                JxlPrimaries.P3 => 12,
                _ => 1
            };
            ColorMath.GetCicpLumaCoeffs(cicpPrim, out double lr, out double lg, out double lb);

            byte cicpTrc = enc.TransferFunction switch
            {
                JxlTransferFunction.Bt709 => 1,
                JxlTransferFunction.Linear => 8,
                JxlTransferFunction.Srgb => 13,
                JxlTransferFunction.Pq => 16,
                JxlTransferFunction.Dci => 17,
                JxlTransferFunction.Hlg => 18,
                _ => 13
            };
            colorInfo.Kind = ColorEncodingKind.Cicp;
            colorInfo.Cicp = new CicpColorSpace(cicpPrim, cicpTrc, 0, 1);

            bool isPq = enc.TransferFunction == JxlTransferFunction.Pq;
            bool isHlg = enc.TransferFunction == JxlTransferFunction.Hlg;
            bool isLinear = enc.TransferFunction == JxlTransferFunction.Linear;
            bool isGamma = enc.TransferFunction == JxlTransferFunction.Gamma;

            // libjxl 的 gamma 字段通常存编码指数 (< 1，例如 1/2.2 ≈ 0.4545) 或解码指数 (> 1，例如 2.2)
            double decodeGamma = 2.2;
            if (isGamma && enc.Gamma > 1e-6)
            {
                decodeGamma = enc.Gamma < 1.0 ? 1.0 / enc.Gamma : enc.Gamma;
            }

            // Linear 浮点图判断是否 HDR
            bool isLinearHdr = false;
            if (isLinear)
            {
                if (basicInfo.IntensityTarget > 260f || basicInfo.ExponentBitsPerSample > 0)
                {
                    for (int i = 0; i < pixelCount * 4; i += 4)
                    {
                        if (srcRgba[i] > 1.05f || srcRgba[i + 1] > 1.05f || srcRgba[i + 2] > 1.05f)
                        {
                            isLinearHdr = true;
                            break;
                        }
                    }
                    if (!isLinearHdr && basicInfo.IntensityTarget > 260f)
                        isLinearHdr = true;
                }
            }

            colorInfo.IsHdr = isPq || isHlg || isLinearHdr;
            colorInfo.LuminanceReference = colorInfo.IsHdr
                ? LuminanceReference.HdrAbsolute80Nits
                : LuminanceReference.SdrRelative;

            double linearScale = 1.0;
            if (isPq)
            {
                linearScale = ColorMath.PqToScRgbScale; // 125.0
            }
            else if (isLinearHdr)
            {
                double refNits = basicInfo.IntensityTarget > 0 ? basicInfo.IntensityTarget : ColorMath.ScRgbWhiteNits;
                linearScale = refNits / ColorMath.ScRgbWhiteNits;
            }

            double hlgGamma = 1.2 + 0.42 * Math.Log10(Math.Max(hlgPeak, 100.0) / 1000.0);
            float[] dst = new float[pixelCount * 4];

            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                double r, g, b;
                if (isGamma)
                {
                    r = ColorMath.GammaToLinear(srcRgba[i], decodeGamma);
                    g = ColorMath.GammaToLinear(srcRgba[i + 1], decodeGamma);
                    b = ColorMath.GammaToLinear(srcRgba[i + 2], decodeGamma);
                }
                else
                {
                    r = ColorMath.CicpToLinear(srcRgba[i], cicpTrc);
                    g = ColorMath.CicpToLinear(srcRgba[i + 1], cicpTrc);
                    b = ColorMath.CicpToLinear(srcRgba[i + 2], cicpTrc);
                }

                if (isHlg)
                {
                    double ys = Math.Max(0.0, lr * r + lg * g + lb * b);
                    double gain = ys > 1e-12 ? (hlgPeak / ColorMath.ScRgbWhiteNits) * Math.Pow(ys, hlgGamma - 1.0) : 0.0;
                    r *= gain;
                    g *= gain;
                    b *= gain;
                }
                else if (linearScale != 1.0)
                {
                    r *= linearScale;
                    g *= linearScale;
                    b *= linearScale;
                }

                toBt709.Transform(r, g, b, out double or_, out double og, out double ob);
                dst[i] = (float)or_;
                dst[i + 1] = (float)og;
                dst[i + 2] = (float)ob;
                dst[i + 3] = srcRgba[i + 3];
            }

            return dst;
        }

        private static float[] ConvertWorkingToJxlEncoded(
            float[] srcRgba,
            int pixelCount,
            JxlColorEncoding enc,
            LuminanceReference srcRef,
            float intensityTarget)
        {
            Matrix3x3D fromBt709 = GetJxlPrimariesToBt709(enc).Invert();
            bool isPq = enc.TransferFunction == JxlTransferFunction.Pq;
            bool isHlg = enc.TransferFunction == JxlTransferFunction.Hlg;
            bool isLinear = enc.TransferFunction == JxlTransferFunction.Linear;
            bool isGamma = enc.TransferFunction == JxlTransferFunction.Gamma;
            double decodeGamma = (isGamma && enc.Gamma > 1e-6) ? (enc.Gamma < 1.0 ? 1.0 / enc.Gamma : enc.Gamma) : 2.2;
            double hlgPeak = intensityTarget > 0 ? intensityTarget : 1000.0;
            double hlgGamma = 1.2 + 0.42 * Math.Log10(Math.Max(hlgPeak, 100.0) / 1000.0);

            byte cicpPrim = enc.Primaries switch
            {
                JxlPrimaries.Bt2100 => 9,
                JxlPrimaries.P3 => 12,
                _ => 1
            };
            ColorMath.GetCicpLumaCoeffs(cicpPrim, out double lr, out double lg, out double lb);

            byte cicpTrc = enc.TransferFunction switch
            {
                JxlTransferFunction.Bt709 => 1,
                JxlTransferFunction.Linear => 8,
                JxlTransferFunction.Srgb => 13,
                JxlTransferFunction.Pq => 16,
                JxlTransferFunction.Dci => 17,
                JxlTransferFunction.Hlg => 18,
                _ => 13
            };

            bool isLinearHdrTarget = isLinear && intensityTarget > 260f;
            double scale = 1.0;
            if (isPq)
            {
                double srcToNits = srcRef == LuminanceReference.HdrAbsolute80Nits ? ColorMath.ScRgbWhiteNits : ColorMath.DefaultSdrReferenceWhiteNits;
                scale = srcToNits / ColorMath.PqMaxNits;
            }
            else if (isLinearHdrTarget)
            {
                double srcToNits = srcRef == LuminanceReference.HdrAbsolute80Nits ? ColorMath.ScRgbWhiteNits : ColorMath.DefaultSdrReferenceWhiteNits;
                scale = srcToNits / intensityTarget;
            }

            float[] dst = new float[pixelCount * 4];
            for (int i = 0; i < pixelCount * 4; i += 4)
            {
                double r = srcRgba[i];
                double g = srcRgba[i + 1];
                double b = srcRgba[i + 2];

                fromBt709.Transform(r, g, b, out double tr, out double tg, out double tb);

                if (isHlg)
                {
                    double srcToNits = srcRef == LuminanceReference.HdrAbsolute80Nits ? ColorMath.ScRgbWhiteNits : ColorMath.DefaultSdrReferenceWhiteNits;
                    double rn = Math.Max(0.0, tr) * (srcToNits / hlgPeak);
                    double gn = Math.Max(0.0, tg) * (srcToNits / hlgPeak);
                    double bn = Math.Max(0.0, tb) * (srcToNits / hlgPeak);
                    double yd = lr * rn + lg * gn + lb * bn;
                    if (yd > 1e-12)
                    {
                        double invGain = Math.Pow(yd, (1.0 - hlgGamma) / hlgGamma);
                        tr = rn * invGain;
                        tg = gn * invGain;
                        tb = bn * invGain;
                    }
                    else
                    {
                        tr = tg = tb = 0.0;
                    }
                }
                else
                {
                    tr *= scale;
                    tg *= scale;
                    tb *= scale;
                }

                if (isGamma)
                {
                    dst[i] = (float)ColorMath.Clamp01(ColorMath.LinearToGamma(tr, decodeGamma));
                    dst[i + 1] = (float)ColorMath.Clamp01(ColorMath.LinearToGamma(tg, decodeGamma));
                    dst[i + 2] = (float)ColorMath.Clamp01(ColorMath.LinearToGamma(tb, decodeGamma));
                }
                else if (isLinearHdrTarget)
                {
                    dst[i] = (float)tr;
                    dst[i + 1] = (float)tg;
                    dst[i + 2] = (float)tb;
                }
                else
                {
                    dst[i] = (float)ColorMath.Clamp01(ColorMath.LinearToCicp(tr, cicpTrc));
                    dst[i + 1] = (float)ColorMath.Clamp01(ColorMath.LinearToCicp(tg, cicpTrc));
                    dst[i + 2] = (float)ColorMath.Clamp01(ColorMath.LinearToCicp(tb, cicpTrc));
                }
                dst[i + 3] = ColorMath.Clamp01(srcRgba[i + 3]);
            }

            return dst;
        }

        private static Matrix3x3D GetJxlPrimariesToBt709(JxlColorEncoding enc)
        {
            double wx = ColorMath.D65X, wy = ColorMath.D65Y;
            if (enc.WhitePoint == JxlWhitePoint.Custom) { wx = enc.WhitePointXy0; wy = enc.WhitePointXy1; }
            else if (enc.WhitePoint == JxlWhitePoint.Dci) { wx = ColorMath.DciX; wy = ColorMath.DciY; }
            else if (enc.WhitePoint == JxlWhitePoint.E) { wx = ColorMath.EX; wy = ColorMath.EY; }

            switch (enc.Primaries)
            {
                case JxlPrimaries.Srgb:
                    return enc.WhitePoint == JxlWhitePoint.D65
                        ? Matrix3x3D.Identity
                        : ColorMath.ComputePrimariesToBt709(0.64, 0.33, 0.30, 0.60, 0.15, 0.06, wx, wy);
                case JxlPrimaries.Bt2100:
                    return ColorMath.Bt2020ToBt709;
                case JxlPrimaries.P3:
                    return enc.WhitePoint == JxlWhitePoint.Dci
                        ? ColorMath.DciP3ToBt709
                        : ColorMath.DisplayP3ToBt709;
                case JxlPrimaries.Custom:
                    return ColorMath.ComputePrimariesToBt709(
                        enc.PrimariesRedXy0, enc.PrimariesRedXy1,
                        enc.PrimariesGreenXy0, enc.PrimariesGreenXy1,
                        enc.PrimariesBlueXy0, enc.PrimariesBlueXy1,
                        wx, wy);
                default:
                    return Matrix3x3D.Identity;
            }
        }

        private static JxlColorEncoding CicpToJxlColorEncoding(CicpColorSpace cicp)
        {
            var enc = new JxlColorEncoding
            {
                ColorSpace = JxlColorSpace.Rgb,
                WhitePoint = cicp.ColorPrimaries == 11 ? JxlWhitePoint.Dci : JxlWhitePoint.D65,
                Primaries = cicp.ColorPrimaries switch
                {
                    9 => JxlPrimaries.Bt2100,
                    11 => JxlPrimaries.P3,
                    12 => JxlPrimaries.P3,
                    _ => JxlPrimaries.Srgb
                },
                TransferFunction = cicp.TransferCharacteristics switch
                {
                    1 => JxlTransferFunction.Bt709,
                    8 => JxlTransferFunction.Linear,
                    13 => JxlTransferFunction.Srgb,
                    16 => JxlTransferFunction.Pq,
                    17 => JxlTransferFunction.Dci,
                    18 => JxlTransferFunction.Hlg,
                    _ => JxlTransferFunction.Srgb
                },
                RenderingIntent = JxlRenderingIntent.Relative
            };
            return enc;
        }

        private static bool HasAnyTransparency(float[] rgba)
        {
            for (int i = 3; i < rgba.Length; i += 4)
            {
                if (rgba[i] < 0.999f) return true;
            }
            return false;
        }
    }
}

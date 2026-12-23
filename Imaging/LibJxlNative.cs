using System;
using System.Runtime.InteropServices;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// libjxl 0.11.x 原生 C API P/Invoke 绑定（对应 jxl.dll）
    /// </summary>
    internal static class LibJxlNative
    {
        private const string DllName = "jxl.dll";

        #region 枚举

        public enum JxlSignature
        {
            NotEnoughBytes = 0,
            Invalid = 1,
            Codestream = 2,
            Container = 3
        }

        public enum JxlDataType
        {
            Float = 0,
            UInt8 = 2,
            UInt16 = 3,
            Float16 = 5
        }

        public enum JxlEndianness
        {
            NativeEndian = 0,
            LittleEndian = 1,
            BigEndian = 2
        }

        public enum JxlOrientation
        {
            Identity = 1,
            FlipHorizontal = 2,
            Rotate180 = 3,
            FlipVertical = 4,
            Transpose = 5,
            Rotate90Cw = 6,
            AntiTranspose = 7,
            Rotate90Ccw = 8
        }

        public enum JxlColorSpace
        {
            Rgb = 0,
            Gray = 1,
            Xyb = 2,
            Unknown = 3
        }

        public enum JxlWhitePoint
        {
            D65 = 1,
            Custom = 2,
            E = 10,
            Dci = 11
        }

        public enum JxlPrimaries
        {
            Srgb = 1,
            Custom = 2,
            Bt2100 = 9,
            P3 = 11
        }

        public enum JxlTransferFunction
        {
            Bt709 = 1,
            Unknown = 2,
            Linear = 8,
            Srgb = 13,
            Pq = 16,
            Dci = 17,
            Hlg = 18,
            Gamma = 65535
        }

        public enum JxlRenderingIntent
        {
            Perceptual = 0,
            Relative = 1,
            Saturation = 2,
            Absolute = 3
        }

        public enum JxlColorProfileTarget
        {
            Original = 0,
            Data = 1
        }

        public enum JxlDecoderStatus
        {
            Success = 0,
            Error = 1,
            NeedMoreInput = 2,
            NeedPreviewOutBuffer = 3,
            NeedImageOutBuffer = 5,
            JpegNeedMoreOutput = 6,
            BoxNeedMoreOutput = 7,
            BasicInfo = 0x40,
            ColorEncoding = 0x100,
            PreviewImage = 0x200,
            Frame = 0x400,
            FullImage = 0x1000,
            JpegReconstruction = 0x2000,
            Box = 0x4000,
            FrameProgression = 0x8000
        }

        public enum JxlEncoderStatus
        {
            Success = 0,
            Error = 1,
            NeedMoreOutput = 2,
            NotSupported = 3
        }

        public enum JxlBitDepthType
        {
            FromPixelFormat = 0,
            FromCodestream = 1,
            Custom = 2
        }

        public enum JxlEncoderFrameSettingId
        {
            Effort = 0,
            DecodingSpeed = 1,
            Resampling = 2,
            ExtraChannelResampling = 3,
            AlreadyDownsampled = 4,
            PhotonNoise = 5,
            Noise = 6,
            Dots = 7,
            Patches = 8,
            Epf = 9,
            Gaborish = 10,
            Modular = 11,
            KeepInvisible = 12,
            GroupOrder = 13,
            GroupOrderCenterX = 14,
            GroupOrderCenterY = 15,
            Responsive = 16,
            ProgressiveAc = 17,
            QProgressiveAc = 18,
            ProgressiveDc = 19,
            ChannelColorsGlobalPercent = 20,
            ChannelColorsGroupPercent = 21,
            PaletteColors = 22,
            LossyPalette = 23,
            ColorTransform = 24,
            ModularColorSpace = 25,
            ModularGroupSize = 26,
            ModularPredictor = 27,
            ModularMaTreeLearningPercent = 28,
            ModularNbPrevChannels = 29,
            JpegReconCfl = 30,
            FrameIndexBox = 31,
            BrotliEffort = 32,
            JpegCompressBoxes = 33,
            Buffering = 34,
            JpegKeepExif = 35,
            JpegKeepXmp = 36,
            JpegKeepJumbf = 37,
            UseFullImageHeuristics = 38,
            DisablePerceptualHeuristics = 39
        }

        #endregion

        #region 结构体（严格匹配 libjxl 0.11.x x64 ABI 布局）

        [StructLayout(LayoutKind.Sequential)]
        public struct JxlPixelFormat
        {
            public uint NumChannels;
            public JxlDataType DataType;
            public JxlEndianness Endianness;
            public UIntPtr Align;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JxlPreviewHeader
        {
            public uint XSize;
            public uint YSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JxlAnimationHeader
        {
            public uint TpsNumerator;
            public uint TpsDenominator;
            public uint NumLoops;
            public int HaveTimecodes;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JxlBasicInfo
        {
            public int HaveContainer;
            public uint XSize;
            public uint YSize;
            public uint BitsPerSample;
            public uint ExponentBitsPerSample;
            public float IntensityTarget;
            public float MinNits;
            public int RelativeToMaxDisplay;
            public float LinearBelow;
            public int UsesOriginalProfile;
            public int HavePreview;
            public int HaveAnimation;
            public JxlOrientation Orientation;
            public uint NumColorChannels;
            public uint NumExtraChannels;
            public uint AlphaBits;
            public uint AlphaExponentBits;
            public int AlphaPremultiplied;
            public JxlPreviewHeader Preview;
            public JxlAnimationHeader Animation;
            public uint IntrinsicXSize;
            public uint IntrinsicYSize;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)]
            public byte[] Padding;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JxlColorEncoding
        {
            public JxlColorSpace ColorSpace;
            public JxlWhitePoint WhitePoint;
            public double WhitePointXy0;
            public double WhitePointXy1;
            public JxlPrimaries Primaries;
            public double PrimariesRedXy0;
            public double PrimariesRedXy1;
            public double PrimariesGreenXy0;
            public double PrimariesGreenXy1;
            public double PrimariesBlueXy0;
            public double PrimariesBlueXy1;
            public JxlTransferFunction TransferFunction;
            public double Gamma;
            public JxlRenderingIntent RenderingIntent;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JxlBitDepth
        {
            public JxlBitDepthType Type;
            public uint BitsPerSample;
            public uint ExponentBitsPerSample;
        }

        #endregion

        #region 通用与解码器 P/Invoke

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint JxlDecoderVersion();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlSignature JxlSignatureCheck(byte[] buf, UIntPtr len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr JxlDecoderCreate(IntPtr memoryManager);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void JxlDecoderDestroy(IntPtr dec);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderSubscribeEvents(IntPtr dec, int eventsWanted);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderSetInput(IntPtr dec, IntPtr data, UIntPtr size);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void JxlDecoderCloseInput(IntPtr dec);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderProcessInput(IntPtr dec);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderGetBasicInfo(IntPtr dec, out JxlBasicInfo info);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderGetColorAsEncodedProfile(
            IntPtr dec,
            JxlColorProfileTarget target,
            out JxlColorEncoding colorEncoding);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderGetICCProfileSize(
            IntPtr dec,
            JxlColorProfileTarget target,
            out UIntPtr size);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderGetColorAsICCProfile(
            IntPtr dec,
            JxlColorProfileTarget target,
            byte[] iccProfile,
            UIntPtr size);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderImageOutBufferSize(
            IntPtr dec,
            ref JxlPixelFormat format,
            out UIntPtr size);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderSetImageOutBuffer(
            IntPtr dec,
            ref JxlPixelFormat format,
            IntPtr buffer,
            UIntPtr size);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderSetUnpremultiplyAlpha(IntPtr dec, int unpremultiplyAlpha);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderSetKeepOrientation(IntPtr dec, int keepOrientation);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlDecoderStatus JxlDecoderSetPreferredColorProfile(IntPtr dec, ref JxlColorEncoding colorEncoding);

        #endregion

        #region 编码器 P/Invoke

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint JxlEncoderVersion();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr JxlEncoderCreate(IntPtr memoryManager);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void JxlEncoderDestroy(IntPtr enc);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int JxlEncoderGetError(IntPtr enc);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void JxlEncoderInitBasicInfo(out JxlBasicInfo info);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderSetBasicInfo(IntPtr enc, ref JxlBasicInfo info);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderSetColorEncoding(IntPtr enc, ref JxlColorEncoding color);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderSetICCProfile(IntPtr enc, byte[] iccProfile, UIntPtr size);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr JxlEncoderFrameSettingsCreate(IntPtr enc, IntPtr source);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderSetFrameLossless(IntPtr frameSettings, int lossless);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderSetFrameDistance(IntPtr frameSettings, float distance);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderSetFrameBitDepth(IntPtr frameSettings, ref JxlBitDepth bitDepth);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderFrameSettingsSetOption(
            IntPtr frameSettings,
            JxlEncoderFrameSettingId option,
            long value);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderAddImageFrame(
            IntPtr frameSettings,
            ref JxlPixelFormat pixelFormat,
            IntPtr buffer,
            UIntPtr size);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderUseContainer(IntPtr enc, int useContainer);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderSetCodestreamLevel(IntPtr enc, int level);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void JxlEncoderCloseInput(IntPtr enc);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern JxlEncoderStatus JxlEncoderProcessOutput(IntPtr enc, ref IntPtr nextOut, ref UIntPtr availOut);

        #endregion
    }
}

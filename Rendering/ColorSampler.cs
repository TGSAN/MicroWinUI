using MicroWinUI.Imaging;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Windows.System;
using Windows.UI;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 取色工具颜色值显示格式（按 Shift 依序轮换）
    /// </summary>
    public enum ColorValueFormat
    {
        /// <summary>十进制 8 位 RGB，例如 rgb(0,128,255)</summary>
        DecimalRgb8 = 0,
        /// <summary>十六进制 8 位 RGB，例如 #0080FF</summary>
        HexRgb8 = 1,
        /// <summary>浮点 32 位 RGB（scRGB 线性，1.0 = 80 nits），例如 0.0,1.0,2.0</summary>
        Float32Rgb = 2
    }

    /// <summary>
    /// 8 位 SDR 颜色取色峰值基准模式（按 Tab 切换）
    /// </summary>
    public enum SdrColorPeakMode
    {
        /// <summary>基于当前系统 SDR 内容亮度作为 8 位颜色峰值（默认）</summary>
        SystemSdrWhite = 0,
        /// <summary>固定以 80 nits 作为 8 位颜色峰值</summary>
        Peak80Nits = 1
    }

    /// <summary>
    /// 取色工具颜色格式偏好持久化（记住上次切换的格式作为下次默认格式）
    /// </summary>
    public static class ColorPickerPreferences
    {
        private static readonly object SyncRoot = new object();
        private static bool _loaded = false;
        private static ColorValueFormat _currentFormat = ColorValueFormat.DecimalRgb8;
        private static SdrColorPeakMode _currentPeakMode = SdrColorPeakMode.SystemSdrWhite;

        private static string GetSettingsFilePath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData))
                return null;
            return Path.Combine(localAppData, "MicroWinUI", "color_picker_format.txt");
        }

        public static ColorValueFormat CurrentFormat
        {
            get
            {
                lock (SyncRoot)
                {
                    if (!_loaded)
                    {
                        _loaded = true;
                        TryLoadFromDisk();
                    }
                    return _currentFormat;
                }
            }
            set
            {
                lock (SyncRoot)
                {
                    _loaded = true;
                    _currentFormat = value;
                    TrySaveToDisk(value);
                }
            }
        }

        public static ColorValueFormat CycleNext()
        {
            lock (SyncRoot)
            {
                if (!_loaded)
                {
                    _loaded = true;
                    TryLoadFromDisk();
                }

                _currentFormat = GetNextFormat(_currentFormat);
                TrySaveToDisk(_currentFormat);
                return _currentFormat;
            }
        }

        public static ColorValueFormat GetNextFormat(ColorValueFormat current)
        {
            return current switch
            {
                ColorValueFormat.DecimalRgb8 => ColorValueFormat.HexRgb8,
                ColorValueFormat.HexRgb8 => ColorValueFormat.Float32Rgb,
                ColorValueFormat.Float32Rgb => ColorValueFormat.DecimalRgb8,
                _ => ColorValueFormat.DecimalRgb8
            };
        }

        /// <summary>
        /// 当前 8 位取色峰值基准模式（每次启动默认基于当前系统 SDR 内容亮度）
        /// </summary>
        public static SdrColorPeakMode CurrentPeakMode
        {
            get
            {
                lock (SyncRoot)
                {
                    return _currentPeakMode;
                }
            }
            set
            {
                lock (SyncRoot)
                {
                    _currentPeakMode = value;
                }
            }
        }

        public static SdrColorPeakMode CycleNextPeakMode()
        {
            lock (SyncRoot)
            {
                _currentPeakMode = GetNextPeakMode(_currentPeakMode);
                return _currentPeakMode;
            }
        }

        public static SdrColorPeakMode GetNextPeakMode(SdrColorPeakMode current)
        {
            return current == SdrColorPeakMode.SystemSdrWhite
                ? SdrColorPeakMode.Peak80Nits
                : SdrColorPeakMode.SystemSdrWhite;
        }

        public static float GetEffectiveSystemSdrWhiteNits(DisplayColorState displayState)
        {
            if (displayState != null && displayState.IsHdrDisplay && displayState.SdrWhiteLevelInNits > 0)
            {
                return displayState.SdrWhiteLevelInNits;
            }
            return (float)ColorMath.ScRgbWhiteNits;
        }

        public static string FormatPeakModeLabel(SdrColorPeakMode mode, DisplayColorState displayState)
        {
            if (mode == SdrColorPeakMode.Peak80Nits)
                return "80 尼特峰值 (80 nits)";

            float sdrNits = GetEffectiveSystemSdrWhiteNits(displayState);
            return $"系统 SDR 亮度 ({sdrNits:F0} nits)";
        }

        private static void TryLoadFromDisk()
        {
            try
            {
                string path = GetSettingsFilePath();
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    string text = File.ReadAllText(path).Trim();
                    if (Enum.TryParse(text, out ColorValueFormat parsed) && Enum.IsDefined(typeof(ColorValueFormat), parsed))
                    {
                        _currentFormat = parsed;
                    }
                }
            }
            catch
            {
                // 静默忽略读取异常（如受限环境）
            }
        }

        private static void TrySaveToDisk(ColorValueFormat format)
        {
            try
            {
                string path = GetSettingsFilePath();
                if (string.IsNullOrEmpty(path)) return;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(path, format.ToString());
            }
            catch
            {
                // 静默忽略写入异常
            }
        }
    }

    /// <summary>
    /// 单个取色采样点的完整色彩与亮度信息
    /// </summary>
    public sealed class SampledPixelInfo
    {
        public int X { get; set; }
        public int Y { get; set; }

        /// <summary>工作空间线性光 RGBA（Straight Alpha）</summary>
        public float LinearR { get; set; }
        public float LinearG { get; set; }
        public float LinearB { get; set; }
        public float Alpha { get; set; }

        /// <summary>32 位浮点 RGB（scRGB 线性，1.0 = 80 nits 基准）</summary>
        public float Float32R { get; set; }
        public float Float32G { get; set; }
        public float Float32B { get; set; }

        /// <summary>物理亮度（单位：nits）</summary>
        public double LuminanceNits { get; set; }

        /// <summary>8 位 sRGB 分量</summary>
        public byte R8 { get; set; }
        public byte G8 { get; set; }
        public byte B8 { get; set; }
        public byte A8 { get; set; }

        /// <summary>十进制 8 位 HSV（H: 0~360, S: 0~100, V: 0~100）</summary>
        public int HsvH { get; set; }
        public int HsvS { get; set; }
        public int HsvV { get; set; }

        /// <summary>十进制 8 位 HSL（H: 0~360, S: 0~100, L: 0~100）</summary>
        public int HslH { get; set; }
        public int HslS { get; set; }
        public int HslL { get; set; }

        /// <summary>计算 8 位颜色所采用的峰值基准模式</summary>
        public SdrColorPeakMode PeakMode { get; set; } = SdrColorPeakMode.SystemSdrWhite;

        public Color PreviewColor => Color.FromArgb(A8, R8, G8, B8);

        public string FormatCoordinate() => $"{X}, {Y}";

        public string FormatCoordinateDisplay() => $"({X}, {Y})";

        /// <summary>纯数值亮度（不含单位，用于 Ctrl+C 和表格复制）</summary>
        public string FormatLuminanceValue()
        {
            double v = Math.Max(0.0, LuminanceNits);
            if (double.IsNaN(v) || double.IsInfinity(v)) v = 0.0;
            double rounded = Math.Round(v, 2);
            if (Math.Abs(rounded) < 1e-6) rounded = 0.0;
            return rounded.ToString("0.0#", CultureInfo.InvariantCulture);
        }

        public string FormatLuminanceWithUnit() => $"{FormatLuminanceValue()} nits";

        public string FormatRgb8Decimal() => $"rgb({R8},{G8},{B8})";

        public string FormatRgb8Hex() => $"#{R8:X2}{G8:X2}{B8:X2}";

        public string FormatRgbFloat32() =>
            $"{FormatFloat32Component(Float32R)},{FormatFloat32Component(Float32G)},{FormatFloat32Component(Float32B)}";

        public string FormatHsv8() => $"hsv({HsvH},{HsvS}%,{HsvV}%)";

        public string FormatHsl8() => $"hsl({HslH},{HslS}%,{HslL}%)";

        public string FormatByMode(ColorValueFormat format)
        {
            return format switch
            {
                ColorValueFormat.DecimalRgb8 => FormatRgb8Decimal(),
                ColorValueFormat.HexRgb8 => FormatRgb8Hex(),
                ColorValueFormat.Float32Rgb => FormatRgbFloat32(),
                _ => FormatRgb8Decimal()
            };
        }

        public static string FormatFloat32Component(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return "0.0";
            double rounded = Math.Round(value, 4);
            if (Math.Abs(rounded) < 1e-6)
                return "0.0";
            return rounded.ToString("0.0###", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// 像素取色器核心采样与色彩转换引擎（支持 SDR / Ultra HDR / 绝对亮度 HDR）
    /// </summary>
    public static class ColorSampler
    {
        public const int MagnifierCols = 15;
        public const int MagnifierRows = 9;
        public const int MagnifierCenterCol = 7; // 1-based 第 8 列
        public const int MagnifierCenterRow = 4; // 1-based 第 5 行

        /// <summary>
        /// 计算工作空间像素到 80-nits 基准 scRGB 与 8-bit sRGB 归一化的缩放系数（默认采用系统 SDR 内容亮度峰值）
        /// </summary>
        public static void ComputeScales(
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer,
            out double workingToScRgb80Scale,
            out double workingToSdrUnitScale)
        {
            ComputeScales(
                colorInfo,
                displayState,
                previewSdrLayer,
                SdrColorPeakMode.SystemSdrWhite,
                out workingToScRgb80Scale,
                out workingToSdrUnitScale);
        }

        /// <summary>
        /// 按指定 8 位峰值基准模式计算工作空间像素到 80-nits 基准 scRGB 与 8-bit sRGB 归一化的缩放系数
        /// </summary>
        public static void ComputeScales(
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer,
            SdrColorPeakMode peakMode,
            out double workingToScRgb80Scale,
            out double workingToSdrUnitScale)
        {
            colorInfo ??= new ImageColorInfo();
            displayState ??= DisplayColorState.CreateSimulatedSdr();

            float systemSdrWhite = ColorPickerPreferences.GetEffectiveSystemSdrWhiteNits(displayState);

            if (previewSdrLayer || colorInfo.LuminanceReference == LuminanceReference.SdrRelative)
            {
                // SDR 层或普通 SDR 图像：工作空间 1.0 = 当前显示器 SDR 白电平
                workingToScRgb80Scale = systemSdrWhite / ColorMath.ScRgbWhiteNits;
                workingToSdrUnitScale = peakMode == SdrColorPeakMode.Peak80Nits
                    ? workingToScRgb80Scale
                    : 1.0;
            }
            else if (colorInfo.LuminanceReference == LuminanceReference.HdrRelative)
            {
                // Ultra HDR GainMap：工作空间 1.0 = SDR 白点（HDR 屏取 SdrWhiteLevelInNits，SDR 屏按 BT.2408 203 nits）
                double effectiveSdrWhite = displayState.IsHdrDisplay && displayState.SdrWhiteLevelInNits > 0
                    ? displayState.SdrWhiteLevelInNits
                    : ColorMath.DefaultSdrReferenceWhiteNits;
                workingToScRgb80Scale = effectiveSdrWhite / ColorMath.ScRgbWhiteNits;
                workingToSdrUnitScale = peakMode == SdrColorPeakMode.Peak80Nits
                    ? workingToScRgb80Scale
                    : 1.0;
            }
            else
            {
                // 绝对亮度 HDR (HdrAbsolute80Nits)：工作空间本身 1.0 = 80 nits
                workingToScRgb80Scale = 1.0;
                workingToSdrUnitScale = peakMode == SdrColorPeakMode.Peak80Nits
                    ? 1.0
                    : (ColorMath.ScRgbWhiteNits / systemSdrWhite);
            }
        }

        /// <summary>
        /// 根据单个工作空间线性像素值与指定 8 位峰值基准模式生成完整采样信息（支持详情窗/Flyout 实时切换模式重算）
        /// </summary>
        public static SampledPixelInfo CreateSampleFromLinearPixel(
            int x,
            int y,
            float linearR,
            float linearG,
            float linearB,
            float alpha,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer = false,
            SdrColorPeakMode peakMode = SdrColorPeakMode.SystemSdrWhite)
        {
            float la = (float)ColorMath.Clamp01(alpha);
            ComputeScales(colorInfo, displayState, previewSdrLayer, peakMode, out double toScRgb, out double toSdrUnit);

            float f32R = (float)(linearR * toScRgb);
            float f32G = (float)(linearG * toScRgb);
            float f32B = (float)(linearB * toScRgb);

            double scLuma = 0.2126 * f32R + 0.7152 * f32G + 0.0722 * f32B;
            double luminanceNits = Math.Max(0.0, scLuma * ColorMath.ScRgbWhiteNits);

            byte r8 = LinearToSrgbByte(linearR * toSdrUnit);
            byte g8 = LinearToSrgbByte(linearG * toSdrUnit);
            byte b8 = LinearToSrgbByte(linearB * toSdrUnit);
            byte a8 = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(la * 255.0)));

            Rgb8ToHsv(r8, g8, b8, out int hsvH, out int hsvS, out int hsvV);
            Rgb8ToHsl(r8, g8, b8, out int hslH, out int hslS, out int hslL);

            return new SampledPixelInfo
            {
                X = x,
                Y = y,
                LinearR = linearR,
                LinearG = linearG,
                LinearB = linearB,
                Alpha = la,
                Float32R = f32R,
                Float32G = f32G,
                Float32B = f32B,
                LuminanceNits = luminanceNits,
                R8 = r8,
                G8 = g8,
                B8 = b8,
                A8 = a8,
                HsvH = hsvH,
                HsvS = hsvS,
                HsvV = hsvV,
                HslH = hslH,
                HslS = hslS,
                HslL = hslL,
                PeakMode = peakMode
            };
        }

        /// <summary>
        /// 从线性光 RGBA 浮点缓冲采样指定像素 (x, y)
        /// </summary>
        public static SampledPixelInfo SamplePixel(
            float[] linearStraightRgba,
            int width,
            int height,
            int x,
            int y,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer = false,
            SdrColorPeakMode peakMode = SdrColorPeakMode.SystemSdrWhite)
        {
            if (linearStraightRgba == null) throw new ArgumentNullException(nameof(linearStraightRgba));
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));

            int cx = Math.Max(0, Math.Min(width - 1, x));
            int cy = Math.Max(0, Math.Min(height - 1, y));
            int idx = (cy * width + cx) * 4;

            return CreateSampleFromLinearPixel(
                cx,
                cy,
                linearStraightRgba[idx],
                linearStraightRgba[idx + 1],
                linearStraightRgba[idx + 2],
                linearStraightRgba[idx + 3],
                colorInfo,
                displayState,
                previewSdrLayer,
                peakMode);
        }

        /// <summary>
        /// 采样以 (centerX, centerY) 为中心的 15×9 放大预览网格（共 135 个元素，按行优先）。
        /// 越界单元格返回 null。
        /// </summary>
        public static Color?[] SampleMagnifierGrid(
            float[] linearStraightRgba,
            int width,
            int height,
            int centerX,
            int centerY,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer = false)
        {
            var grid = new Color?[MagnifierCols * MagnifierRows];
            if (linearStraightRgba == null || width <= 0 || height <= 0)
                return grid;

            ComputeScales(colorInfo, displayState, previewSdrLayer, out _, out double toSdrUnit);

            for (int row = 0; row < MagnifierRows; row++)
            {
                int py = centerY + (row - MagnifierCenterRow);
                for (int col = 0; col < MagnifierCols; col++)
                {
                    int px = centerX + (col - MagnifierCenterCol);
                    int cellIdx = row * MagnifierCols + col;
                    if (px < 0 || px >= width || py < 0 || py >= height)
                    {
                        grid[cellIdx] = null;
                        continue;
                    }

                    int srcIdx = (py * width + px) * 4;
                    double r = linearStraightRgba[srcIdx] * toSdrUnit;
                    double g = linearStraightRgba[srcIdx + 1] * toSdrUnit;
                    double b = linearStraightRgba[srcIdx + 2] * toSdrUnit;
                    double a = ColorMath.Clamp01(linearStraightRgba[srcIdx + 3]);

                    // 对超出 1.0 的 HDR 高光柔和滚降以便在 8-bit 放大镜格子中保留层次感
                    if (r > 1.0 || g > 1.0 || b > 1.0)
                    {
                        ColorMath.ToneMapHighlightRollOff(r, g, b, 0.85, out r, out g, out b);
                    }

                    byte r8 = LinearToSrgbByte(r);
                    byte g8 = LinearToSrgbByte(g);
                    byte b8 = LinearToSrgbByte(b);
                    byte a8 = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(a * 255.0)));
                    grid[cellIdx] = Color.FromArgb(a8, r8, g8, b8);
                }
            }

            return grid;
        }

        /// <summary>
        /// 构建以 (centerX, centerY) 为中心的 15×9 线性浮点工作空间像素缓冲（共 135×4 个 float，行优先）。
        /// 完整保留 HDR > 1.0 高光与广色域负分量；越界格与半透明像素在工作空间按当前显示器 SDR 白电平精准合成灰阶棋盘格。
        /// </summary>
        public static float[] BuildMagnifierWorkingLinearBuffer(
            float[] linearStraightRgba,
            int width,
            int height,
            int centerX,
            int centerY,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer = false)
        {
            var result = new float[MagnifierCols * MagnifierRows * 4];
            if (linearStraightRgba == null || width <= 0 || height <= 0)
                return result;

            ComputeScales(colorInfo, displayState, previewSdrLayer, out _, out double workingToSdrUnitScale);
            double sdrUnitToWorking = workingToSdrUnitScale > 1e-6 ? (1.0 / workingToSdrUnitScale) : 1.0;

            for (int row = 0; row < MagnifierRows; row++)
            {
                int sy = centerY + (row - MagnifierCenterRow);
                for (int col = 0; col < MagnifierCols; col++)
                {
                    int sx = centerX + (col - MagnifierCenterCol);
                    int dstIdx = (row * MagnifierCols + col) * 4;

                    if (sx < 0 || sx >= width || sy < 0 || sy >= height)
                    {
                        byte v = ((row + col) % 2 == 0) ? (byte)52 : (byte)68;
                        float g = (float)(ColorMath.SrgbToLinear(v / 255.0) * sdrUnitToWorking);
                        result[dstIdx] = g;
                        result[dstIdx + 1] = g;
                        result[dstIdx + 2] = g;
                        result[dstIdx + 3] = 1.0f;
                        continue;
                    }

                    int srcIdx = (sy * width + sx) * 4;
                    float lr = linearStraightRgba[srcIdx];
                    float lg = linearStraightRgba[srcIdx + 1];
                    float lb = linearStraightRgba[srcIdx + 2];
                    float la = (float)ColorMath.Clamp01(linearStraightRgba[srcIdx + 3]);

                    if (la >= 0.9999f)
                    {
                        result[dstIdx] = lr;
                        result[dstIdx + 1] = lg;
                        result[dstIdx + 2] = lb;
                        result[dstIdx + 3] = 1.0f;
                    }
                    else
                    {
                        byte v = ((row + col) % 2 == 0) ? (byte)224 : (byte)192;
                        float bg = (float)(ColorMath.SrgbToLinear(v / 255.0) * sdrUnitToWorking);
                        float invA = 1.0f - la;
                        result[dstIdx] = lr * la + bg * invA;
                        result[dstIdx + 1] = lg * la + bg * invA;
                        result[dstIdx + 2] = lb * la + bg * invA;
                        result[dstIdx + 3] = 1.0f;
                    }
                }
            }

            return result;
        }

        private static float ComputeSdrPreviewToRelativeScale(DisplayColorState displayState)
        {
            float refWhite = (displayState != null && displayState.IsHdrDisplay && displayState.SdrWhiteLevelInNits > 0)
                ? displayState.SdrWhiteLevelInNits
                : (float)ColorMath.DefaultSdrReferenceWhiteNits;
            return (float)(ColorMath.ScRgbWhiteNits / refWhite);
        }

        private static void ReadFp16PremulPixelToLinearStraight(
            byte[] fp16Bytes,
            int width,
            int x,
            int y,
            bool previewSdrLayer,
            float sdrToRelScale,
            out float r,
            out float g,
            out float b,
            out float a)
        {
            int si = (y * width + x) * 8;
            float pr = ColorMath.HalfToFloat((ushort)(fp16Bytes[si] | (fp16Bytes[si + 1] << 8)));
            float pg = ColorMath.HalfToFloat((ushort)(fp16Bytes[si + 2] | (fp16Bytes[si + 3] << 8)));
            float pb = ColorMath.HalfToFloat((ushort)(fp16Bytes[si + 4] | (fp16Bytes[si + 5] << 8)));
            float pa = ColorMath.HalfToFloat((ushort)(fp16Bytes[si + 6] | (fp16Bytes[si + 7] << 8)));

            if (pa > 1e-6f && pa < 1.0f)
            {
                float invA = 1.0f / pa;
                r = pr * invA;
                g = pg * invA;
                b = pb * invA;
            }
            else
            {
                r = pa <= 1e-6f ? 0f : pr;
                g = pa <= 1e-6f ? 0f : pg;
                b = pa <= 1e-6f ? 0f : pb;
            }
            a = ColorMath.Clamp01(pa);

            if (previewSdrLayer)
            {
                r = ColorMath.Clamp01(r * sdrToRelScale);
                g = ColorMath.Clamp01(g * sdrToRelScale);
                b = ColorMath.Clamp01(b * sdrToRelScale);
            }
        }

        /// <summary>
        /// 直接从紧凑 FP16 预乘字节缓冲采样单个像素（支持在线 SDR 层预览变换，零全图解包与零 SDR 大数组分配）。
        /// </summary>
        public static SampledPixelInfo SamplePixelFromFp16(
            byte[] fp16PremulBytes,
            int width,
            int height,
            int x,
            int y,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer = false,
            SdrColorPeakMode peakMode = SdrColorPeakMode.SystemSdrWhite)
        {
            if (fp16PremulBytes == null) throw new ArgumentNullException(nameof(fp16PremulBytes));
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (fp16PremulBytes.Length < width * height * 8) throw new ArgumentException("FP16 缓冲长度不足", nameof(fp16PremulBytes));

            int cx = Math.Max(0, Math.Min(width - 1, x));
            int cy = Math.Max(0, Math.Min(height - 1, y));
            float sdrToRel = previewSdrLayer ? ComputeSdrPreviewToRelativeScale(displayState) : 1.0f;

            ReadFp16PremulPixelToLinearStraight(
                fp16PremulBytes, width, cx, cy, previewSdrLayer, sdrToRel,
                out float lr, out float lg, out float lb, out float la);

            return CreateSampleFromLinearPixel(
                cx, cy, lr, lg, lb, la,
                colorInfo, displayState, previewSdrLayer, peakMode);
        }

        /// <summary>
        /// 直接从紧凑 FP16 预乘字节缓冲构建 15×9 放大镜线性工作空间像素缓冲（支持复用目标缓冲实现零托管分配）。
        /// </summary>
        public static float[] BuildMagnifierWorkingLinearBufferFromFp16(
            byte[] fp16PremulBytes,
            int width,
            int height,
            int centerX,
            int centerY,
            ImageColorInfo colorInfo,
            DisplayColorState displayState,
            bool previewSdrLayer = false,
            float[] reuseBuffer = null)
        {
            const int requiredLen = MagnifierCols * MagnifierRows * 4;
            float[] result = (reuseBuffer != null && reuseBuffer.Length == requiredLen)
                ? reuseBuffer
                : new float[requiredLen];

            if (fp16PremulBytes == null || width <= 0 || height <= 0 || fp16PremulBytes.Length < width * height * 8)
                return result;

            ComputeScales(colorInfo, displayState, previewSdrLayer, out _, out double workingToSdrUnitScale);
            double sdrUnitToWorking = workingToSdrUnitScale > 1e-6 ? (1.0 / workingToSdrUnitScale) : 1.0;
            float sdrToRel = previewSdrLayer ? ComputeSdrPreviewToRelativeScale(displayState) : 1.0f;

            for (int row = 0; row < MagnifierRows; row++)
            {
                int sy = centerY + (row - MagnifierCenterRow);
                for (int col = 0; col < MagnifierCols; col++)
                {
                    int sx = centerX + (col - MagnifierCenterCol);
                    int dstIdx = (row * MagnifierCols + col) * 4;

                    if (sx < 0 || sx >= width || sy < 0 || sy >= height)
                    {
                        byte v = ((row + col) % 2 == 0) ? (byte)52 : (byte)68;
                        float g = (float)(ColorMath.SrgbToLinear(v / 255.0) * sdrUnitToWorking);
                        result[dstIdx] = g;
                        result[dstIdx + 1] = g;
                        result[dstIdx + 2] = g;
                        result[dstIdx + 3] = 1.0f;
                        continue;
                    }

                    ReadFp16PremulPixelToLinearStraight(
                        fp16PremulBytes, width, sx, sy, previewSdrLayer, sdrToRel,
                        out float lr, out float lg, out float lb, out float la);

                    if (la >= 0.9999f)
                    {
                        result[dstIdx] = lr;
                        result[dstIdx + 1] = lg;
                        result[dstIdx + 2] = lb;
                        result[dstIdx + 3] = 1.0f;
                    }
                    else
                    {
                        byte v = ((row + col) % 2 == 0) ? (byte)224 : (byte)192;
                        float bg = (float)(ColorMath.SrgbToLinear(v / 255.0) * sdrUnitToWorking);
                        float invA = 1.0f - la;
                        result[dstIdx] = lr * la + bg * invA;
                        result[dstIdx + 1] = lg * la + bg * invA;
                        result[dstIdx + 2] = lb * la + bg * invA;
                        result[dstIdx + 3] = 1.0f;
                    }
                }
            }

            return result;
        }

        public static byte LinearToSrgbByte(double linear)
        {
            double clamped = ColorMath.Clamp01(linear);
            double srgb = ColorMath.LinearToSrgb(clamped);
            return (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.Clamp01(srgb) * 255.0)));
        }

        public static void Rgb8ToHsv(byte r8, byte g8, byte b8, out int h, out int s, out int v)
        {
            double r = r8 / 255.0;
            double g = g8 / 255.0;
            double b = b8 / 255.0;

            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;

            double hue = 0.0;
            if (delta > 1e-9)
            {
                if (max == r)
                    hue = 60.0 * (((g - b) / delta) % 6.0);
                else if (max == g)
                    hue = 60.0 * (((b - r) / delta) + 2.0);
                else
                    hue = 60.0 * (((r - g) / delta) + 4.0);
            }
            if (hue < 0.0) hue += 360.0;

            double sat = max > 1e-9 ? (delta / max) : 0.0;
            double val = max;

            h = (int)Math.Round(hue) % 360;
            s = (int)Math.Round(sat * 100.0);
            v = (int)Math.Round(val * 100.0);
        }

        public static void Rgb8ToHsl(byte r8, byte g8, byte b8, out int h, out int s, out int l)
        {
            double r = r8 / 255.0;
            double g = g8 / 255.0;
            double b = b8 / 255.0;

            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;

            double hue = 0.0;
            if (delta > 1e-9)
            {
                if (max == r)
                    hue = 60.0 * (((g - b) / delta) % 6.0);
                else if (max == g)
                    hue = 60.0 * (((b - r) / delta) + 2.0);
                else
                    hue = 60.0 * (((r - g) / delta) + 4.0);
            }
            if (hue < 0.0) hue += 360.0;

            double light = (max + min) * 0.5;
            double sat = 0.0;
            if (delta > 1e-9)
            {
                double denom = 1.0 - Math.Abs(2.0 * light - 1.0);
                sat = denom > 1e-9 ? delta / denom : 0.0;
            }

            h = (int)Math.Round(hue) % 360;
            s = (int)Math.Round(ColorMath.Clamp01(sat) * 100.0);
            l = (int)Math.Round(ColorMath.Clamp01(light) * 100.0);
        }
    }

    /// <summary>
    /// 跨多事件源（IMessageFilter / PreviewKeyDown / CoreWindow.KeyDown）快捷键去重与防长按连发辅助器。
    /// 使用 64 位单调时钟（Stopwatch），避免 32 位 TickCount 回绕，同时支持修饰键区分与 KeyUp 立即重置。
    /// </summary>
    public sealed class ShortcutKeyDeduplicator
    {
        private readonly Func<long> _clockMs;
        private readonly long _dedupeWindowMs;
        private VirtualKey _lastKey = VirtualKey.None;
        private bool _lastCtrlDown = false;
        private bool _lastShiftDown = false;
        private long _lastHandledMs = long.MinValue / 4;

        public ShortcutKeyDeduplicator(long dedupeWindowMs = 40, Func<long> clockMs = null)
        {
            _dedupeWindowMs = Math.Max(0, dedupeWindowMs);
            if (clockMs != null)
            {
                _clockMs = clockMs;
            }
            else
            {
                var sw = Stopwatch.StartNew();
                _clockMs = () => sw.ElapsedMilliseconds;
            }
        }

        public static VirtualKey NormalizeKey(VirtualKey key)
        {
            if (key == VirtualKey.LeftShift || key == VirtualKey.RightShift)
                return VirtualKey.Shift;
            return key;
        }

        public bool IsDuplicate(VirtualKey key, bool ctrlDown, bool shiftDown = false)
        {
            VirtualKey normalized = NormalizeKey(key);
            if (_lastKey == VirtualKey.None || normalized != _lastKey || ctrlDown != _lastCtrlDown || shiftDown != _lastShiftDown)
                return false;

            long elapsed = _clockMs() - _lastHandledMs;
            return elapsed >= 0 && elapsed < _dedupeWindowMs;
        }

        public void RecordHandled(VirtualKey key, bool ctrlDown, bool shiftDown = false)
        {
            _lastKey = NormalizeKey(key);
            _lastCtrlDown = ctrlDown;
            _lastShiftDown = shiftDown;
            _lastHandledMs = _clockMs();
        }

        public void NotifyKeyUp(VirtualKey key)
        {
            VirtualKey normalized = NormalizeKey(key);
            if (_lastKey != VirtualKey.None && normalized == _lastKey)
            {
                _lastKey = VirtualKey.None;
            }
        }

        public void Reset()
        {
            _lastKey = VirtualKey.None;
            _lastCtrlDown = false;
            _lastHandledMs = long.MinValue / 4;
        }
    }
}

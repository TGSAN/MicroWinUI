using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Windows.UI;

namespace MicroWinUI.Imaging
{
    /// <summary>
    /// 色号右键菜单中的单个复制项
    /// </summary>
    public sealed class ColorCopyFormatEntry
    {
        public string Label { get; set; } = string.Empty;
        public string CopyValue { get; set; } = string.Empty;
    }

    /// <summary>
    /// 解析后的色号信息（兼容 8-bit SDR 色号与 32-bit scRGB HDR 浮点色号）
    /// </summary>
    public sealed class ParsedColorCode
    {
        public string OriginalText { get; set; } = string.Empty;
        public Color SdrColor { get; set; }
        public float LinearR { get; set; }
        public float LinearG { get; set; }
        public float LinearB { get; set; }
        public float Alpha { get; set; } = 1.0f;
        public bool IsHdrColor { get; set; }
        public float LuminanceNits { get; set; }

        public string HexText { get; set; } = string.Empty;
        public string RgbText { get; set; } = string.Empty;
        public string HslText { get; set; } = string.Empty;
        public string FloatScRgbText { get; set; } = string.Empty;

        public string RgbCsvText { get; set; } = string.Empty;
        public string RgbFloatNormalizedText { get; set; } = string.Empty;
        public string HsvCsvText { get; set; } = string.Empty;
        public string HslCsvText { get; set; } = string.Empty;
        public string Cmyk255CsvText { get; set; } = string.Empty;
        public string HexNoHashText { get; set; } = string.Empty;
        public string HexWithHashText { get; set; } = string.Empty;

        public List<ColorCopyFormatEntry> GetCopyFormatEntries()
        {
            var entries = new List<ColorCopyFormatEntry>(IsHdrColor ? 9 : 7);
            if (IsHdrColor)
            {
                string lumText = $"{LuminanceNits.ToString("0.#", CultureInfo.InvariantCulture)} nits";
                entries.Add(new ColorCopyFormatEntry
                {
                    Label = $"复制 scRGB: {FloatScRgbText}",
                    CopyValue = FloatScRgbText
                });
                entries.Add(new ColorCopyFormatEntry
                {
                    Label = $"复制亮度: {lumText}",
                    CopyValue = lumText
                });
            }

            entries.Add(new ColorCopyFormatEntry { Label = $"复制 RGB: {RgbCsvText}", CopyValue = RgbCsvText });
            entries.Add(new ColorCopyFormatEntry { Label = $"复制 RGB: {RgbFloatNormalizedText}", CopyValue = RgbFloatNormalizedText });
            entries.Add(new ColorCopyFormatEntry { Label = $"复制 HSV: {HsvCsvText}", CopyValue = HsvCsvText });
            entries.Add(new ColorCopyFormatEntry { Label = $"复制 HSL: {HslCsvText}", CopyValue = HslCsvText });
            entries.Add(new ColorCopyFormatEntry { Label = $"复制 CMYK: {Cmyk255CsvText}", CopyValue = Cmyk255CsvText });
            entries.Add(new ColorCopyFormatEntry { Label = $"复制 HEX:  {HexNoHashText}", CopyValue = HexNoHashText });
            entries.Add(new ColorCopyFormatEntry { Label = $"复制 HEX:  {HexWithHashText}", CopyValue = HexWithHashText });
            return entries;
        }
    }

    /// <summary>
    /// 剪贴板色号识别器（供贴图功能自动识别 HEX / RGB / RGBA / HSL / HSV / scRGB 浮点色号，可被 SelfTest 直接引用）
    /// </summary>
    public static class ColorCodeParser
    {
        private static readonly Regex HexRegex = new Regex(
            @"^(?:#|0[xX])([0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$",
            RegexOptions.Compiled);

        private static readonly Regex FuncRegex = new Regex(
            @"^(rgba?|hsla?|hsva?)\s*\(\s*([^\(\)]+)\s*\)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex TupleRegex = new Regex(
            @"^([+-]?\d+(?:\.\d+)?)\s*[,，]\s*([+-]?\d+(?:\.\d+)?)\s*[,，]\s*([+-]?\d+(?:\.\d+)?)$",
            RegexOptions.Compiled);

        public static bool TryParse(string rawText, out ParsedColorCode result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(rawText))
                return false;

            string text = rawText.Trim();
            if (text.Length > 64 || text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0)
                return false;

            // 1. HEX (#RGB, #RGBA, #RRGGBB, #AARRGGBB, 0xRRGGBB)
            var hexMatch = HexRegex.Match(text);
            if (hexMatch.Success)
            {
                string hex = hexMatch.Groups[1].Value;
                byte a = 255, r = 0, g = 0, b = 0;
                if (hex.Length == 3)
                {
                    r = ParseHexNibble(hex[0]);
                    g = ParseHexNibble(hex[1]);
                    b = ParseHexNibble(hex[2]);
                }
                else if (hex.Length == 4)
                {
                    r = ParseHexNibble(hex[0]);
                    g = ParseHexNibble(hex[1]);
                    b = ParseHexNibble(hex[2]);
                    a = ParseHexNibble(hex[3]);
                }
                else if (hex.Length == 6)
                {
                    r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }
                else if (hex.Length == 8)
                {
                    a = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    r = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    g = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    b = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }
                result = BuildFromSdr(text, a, r, g, b);
                return true;
            }

            // 2. 函数式 rgb/rgba/hsl/hsla/hsv/hsva(...)
            var funcMatch = FuncRegex.Match(text);
            if (funcMatch.Success)
            {
                string kind = funcMatch.Groups[1].Value.ToLowerInvariant();
                string[] parts = funcMatch.Groups[2].Value.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || parts.Length > 4)
                    return false;

                for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();

                float a = 1.0f;
                if (parts.Length == 4)
                {
                    if (!TryParseAlpha(parts[3], out a))
                        return false;
                }

                if (kind == "rgb" || kind == "rgba")
                {
                    if (!TryParseByteOrPercent(parts[0], out byte r) ||
                        !TryParseByteOrPercent(parts[1], out byte g) ||
                        !TryParseByteOrPercent(parts[2], out byte b))
                        return false;
                    result = BuildFromSdr(text, (byte)Math.Round(a * 255.0f), r, g, b);
                    return true;
                }

                if (kind == "hsl" || kind == "hsla")
                {
                    if (!TryParseFloat(parts[0], out double h) ||
                        !TryParsePercentOrUnit(parts[1], out double s) ||
                        !TryParsePercentOrUnit(parts[2], out double l))
                        return false;
                    HslToRgb(h, s, l, out byte r, out byte g, out byte b);
                    result = BuildFromSdr(text, (byte)Math.Round(a * 255.0f), r, g, b);
                    return true;
                }

                if (kind == "hsv" || kind == "hsva")
                {
                    if (!TryParseFloat(parts[0], out double h) ||
                        !TryParsePercentOrUnit(parts[1], out double s) ||
                        !TryParsePercentOrUnit(parts[2], out double v))
                        return false;
                    HsvToRgb(h, s, v, out byte r, out byte g, out byte b);
                    result = BuildFromSdr(text, (byte)Math.Round(a * 255.0f), r, g, b);
                    return true;
                }
                return false;
            }

            // 3. 逗号三元组：整数 "r, g, b" 或 32-bit scRGB 浮点 "r, g, b"（支持 > 1.0 HDR）
            var tupleMatch = TupleRegex.Match(text);
            if (tupleMatch.Success)
            {
                string s0 = tupleMatch.Groups[1].Value;
                string s1 = tupleMatch.Groups[2].Value;
                string s2 = tupleMatch.Groups[3].Value;
                bool hasDecimal = s0.IndexOf('.') >= 0 || s1.IndexOf('.') >= 0 || s2.IndexOf('.') >= 0;

                if (!TryParseFloat(s0, out double v0) ||
                    !TryParseFloat(s1, out double v1) ||
                    !TryParseFloat(s2, out double v2))
                    return false;

                if (hasDecimal)
                {
                    // 仅接受非负、合理范围的 scRGB 浮点色号（避免误判版本号或坐标）
                    if (v0 < 0 || v1 < 0 || v2 < 0 || v0 > 125.0 || v1 > 125.0 || v2 > 125.0)
                        return false;

                    result = BuildFromLinearScRgb(text, (float)v0, (float)v1, (float)v2, 1.0f);
                    return true;
                }

                if (v0 >= 0 && v0 <= 255 && v1 >= 0 && v1 <= 255 && v2 >= 0 && v2 <= 255)
                {
                    result = BuildFromSdr(text, 255, (byte)Math.Round(v0), (byte)Math.Round(v1), (byte)Math.Round(v2));
                    return true;
                }
            }

            return false;
        }

        private static ParsedColorCode BuildFromSdr(string original, byte a, byte r, byte g, byte b)
        {
            float lr = (float)ColorMath.SrgbToLinear(r / 255.0);
            float lg = (float)ColorMath.SrgbToLinear(g / 255.0);
            float lb = (float)ColorMath.SrgbToLinear(b / 255.0);
            float lumY = (float)(0.2126 * lr + 0.7152 * lg + 0.0722 * lb);
            RgbToHsl(r, g, b, out double h, out double s, out double l);

            string hex = a == 255
                ? string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", r, g, b)
                : string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}{3:X2}", a, r, g, b);

            var info = new ParsedColorCode
            {
                OriginalText = original,
                SdrColor = Color.FromArgb(a, r, g, b),
                LinearR = lr,
                LinearG = lg,
                LinearB = lb,
                Alpha = a / 255.0f,
                IsHdrColor = false,
                LuminanceNits = lumY * 80.0f,
                HexText = hex,
                RgbText = string.Format(CultureInfo.InvariantCulture, "rgb({0}, {1}, {2})", r, g, b),
                HslText = string.Format(CultureInfo.InvariantCulture, "hsl({0:0}, {1:0}%, {2:0}%)", h, s * 100.0, l * 100.0),
                FloatScRgbText = FormatScRgbTriplet(lr, lg, lb)
            };
            PopulateDerivedFormats(info, a, r, g, b);
            return info;
        }

        private static ParsedColorCode BuildFromLinearScRgb(string original, float lr, float lg, float lb, float alpha)
        {
            bool isHdr = lr > 1.0001f || lg > 1.0001f || lb > 1.0001f;
            float lumY = 0.2126f * lr + 0.7152f * lg + 0.0722f * lb;

            byte r = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.LinearToSrgb(ColorMath.Clamp01(lr)) * 255.0)));
            byte g = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.LinearToSrgb(ColorMath.Clamp01(lg)) * 255.0)));
            byte b = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.LinearToSrgb(ColorMath.Clamp01(lb)) * 255.0)));
            byte a = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ColorMath.Clamp01(alpha) * 255.0)));
            RgbToHsl(r, g, b, out double h, out double s, out double l);

            var info = new ParsedColorCode
            {
                OriginalText = original,
                SdrColor = Color.FromArgb(a, r, g, b),
                LinearR = lr,
                LinearG = lg,
                LinearB = lb,
                Alpha = alpha,
                IsHdrColor = isHdr,
                LuminanceNits = lumY * 80.0f,
                HexText = string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", r, g, b),
                RgbText = string.Format(CultureInfo.InvariantCulture, "rgb({0}, {1}, {2})", r, g, b),
                HslText = string.Format(CultureInfo.InvariantCulture, "hsl({0:0}, {1:0}%, {2:0}%)", h, s * 100.0, l * 100.0),
                FloatScRgbText = FormatScRgbTriplet(lr, lg, lb)
            };
            PopulateDerivedFormats(info, a, r, g, b);
            return info;
        }

        private static void PopulateDerivedFormats(ParsedColorCode info, byte a, byte r, byte g, byte b)
        {
            info.RgbCsvText = string.Format(CultureInfo.InvariantCulture, "{0},{1},{2}", r, g, b);
            info.RgbFloatNormalizedText = string.Format(CultureInfo.InvariantCulture, "{0:0.000},{1:0.000},{2:0.000}", r / 255.0, g / 255.0, b / 255.0);

            RgbToHsl(r, g, b, out double hL, out double sL, out double lL);
            int hlInt = ((int)Math.Round(hL)) % 360;
            info.HslCsvText = string.Format(CultureInfo.InvariantCulture, "{0},{1},{2}", hlInt, (int)Math.Round(sL * 100.0), (int)Math.Round(lL * 100.0));

            RgbToHsv(r, g, b, out double hV, out double sV, out double vV);
            int hvInt = ((int)Math.Round(hV)) % 360;
            info.HsvCsvText = string.Format(CultureInfo.InvariantCulture, "{0},{1},{2}", hvInt, (int)Math.Round(sV * 100.0), (int)Math.Round(vV * 100.0));

            RgbToCmyk255(r, g, b, out int c255, out int m255, out int y255, out int k255);
            info.Cmyk255CsvText = string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}", c255, m255, y255, k255);

            info.HexNoHashText = a == 255
                ? string.Format(CultureInfo.InvariantCulture, "{0:X2}{1:X2}{2:X2}", r, g, b)
                : string.Format(CultureInfo.InvariantCulture, "{0:X2}{1:X2}{2:X2}{3:X2}", a, r, g, b);
            info.HexWithHashText = "#" + info.HexNoHashText;
            info.HexText = info.HexWithHashText;
        }

        private static void RgbToHsv(byte r8, byte g8, byte b8, out double h, out double s, out double v)
        {
            double rf = r8 / 255.0, gf = g8 / 255.0, bf = b8 / 255.0;
            double max = Math.Max(rf, Math.Max(gf, bf));
            double min = Math.Min(rf, Math.Min(gf, bf));
            double d = max - min;
            v = max;
            s = max < 1e-6 ? 0.0 : d / max;
            if (d < 1e-6)
            {
                h = 0;
                return;
            }
            if (Math.Abs(max - rf) < 1e-6) h = ((gf - bf) / d + (gf < bf ? 6.0 : 0.0)) * 60.0;
            else if (Math.Abs(max - gf) < 1e-6) h = ((bf - rf) / d + 2.0) * 60.0;
            else h = ((rf - gf) / d + 4.0) * 60.0;
        }

        private static void RgbToCmyk255(byte r8, byte g8, byte b8, out int c255, out int m255, out int y255, out int k255)
        {
            double rf = r8 / 255.0, gf = g8 / 255.0, bf = b8 / 255.0;
            double max = Math.Max(rf, Math.Max(gf, bf));
            if (max < 1e-6)
            {
                c255 = 0;
                m255 = 0;
                y255 = 0;
                k255 = 255;
                return;
            }
            double k = 1.0 - max;
            c255 = (int)Math.Round(((max - rf) / max) * 255.0);
            m255 = (int)Math.Round(((max - gf) / max) * 255.0);
            y255 = (int)Math.Round(((max - bf) / max) * 255.0);
            k255 = (int)Math.Round(k * 255.0);
        }

        private static string FormatScRgbTriplet(float r, float g, float b)
        {
            string fmt(float v)
            {
                string s = v.ToString("0.0###", CultureInfo.InvariantCulture);
                return s;
            }
            return fmt(r) + ", " + fmt(g) + ", " + fmt(b);
        }

        private static byte ParseHexNibble(char ch)
        {
            int n = byte.Parse(ch.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return (byte)(n * 17);
        }

        private static bool TryParseFloat(string s, out double value)
        {
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                   !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool TryParseAlpha(string s, out float alpha)
        {
            alpha = 1.0f;
            if (s.EndsWith("%"))
            {
                if (!TryParseFloat(s.Substring(0, s.Length - 1), out double pct)) return false;
                if (pct < 0 || pct > 100) return false;
                alpha = (float)(pct / 100.0);
                return true;
            }
            if (!TryParseFloat(s, out double v)) return false;
            if (v < 0 || v > 1.0) return false;
            alpha = (float)v;
            return true;
        }

        private static bool TryParseByteOrPercent(string s, out byte value)
        {
            value = 0;
            if (s.EndsWith("%"))
            {
                if (!TryParseFloat(s.Substring(0, s.Length - 1), out double pct)) return false;
                if (pct < 0 || pct > 100) return false;
                value = (byte)Math.Round(pct * 2.55);
                return true;
            }
            if (!TryParseFloat(s, out double v)) return false;
            if (v < 0 || v > 255) return false;
            value = (byte)Math.Round(v);
            return true;
        }

        private static bool TryParsePercentOrUnit(string s, out double value)
        {
            value = 0;
            if (s.EndsWith("%"))
            {
                if (!TryParseFloat(s.Substring(0, s.Length - 1), out double pct)) return false;
                if (pct < 0 || pct > 100) return false;
                value = pct / 100.0;
                return true;
            }
            if (!TryParseFloat(s, out double v)) return false;
            if (v >= 0 && v <= 1.0) { value = v; return true; }
            if (v >= 0 && v <= 100.0) { value = v / 100.0; return true; }
            return false;
        }

        private static void RgbToHsl(byte r8, byte g8, byte b8, out double h, out double s, out double l)
        {
            double r = r8 / 255.0, g = g8 / 255.0, b = b8 / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double d = max - min;
            l = (max + min) * 0.5;
            if (d < 1e-6)
            {
                h = 0;
                s = 0;
                return;
            }
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
            if (Math.Abs(max - r) < 1e-6) h = ((g - b) / d + (g < b ? 6.0 : 0.0)) * 60.0;
            else if (Math.Abs(max - g) < 1e-6) h = ((b - r) / d + 2.0) * 60.0;
            else h = ((r - g) / d + 4.0) * 60.0;
        }

        private static void HslToRgb(double hDeg, double s, double l, out byte r, out byte g, out byte b)
        {
            double h = ((hDeg % 360.0) + 360.0) % 360.0;
            double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
            double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
            double m = l - c * 0.5;
            double r1 = 0, g1 = 0, b1 = 0;
            if (h < 60) { r1 = c; g1 = x; }
            else if (h < 120) { r1 = x; g1 = c; }
            else if (h < 180) { g1 = c; b1 = x; }
            else if (h < 240) { g1 = x; b1 = c; }
            else if (h < 300) { r1 = x; b1 = c; }
            else { r1 = c; b1 = x; }
            r = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((r1 + m) * 255.0)));
            g = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((g1 + m) * 255.0)));
            b = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((b1 + m) * 255.0)));
        }

        private static void HsvToRgb(double hDeg, double s, double v, out byte r, out byte g, out byte b)
        {
            double h = ((hDeg % 360.0) + 360.0) % 360.0;
            double c = v * s;
            double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
            double m = v - c;
            double r1 = 0, g1 = 0, b1 = 0;
            if (h < 60) { r1 = c; g1 = x; }
            else if (h < 120) { r1 = x; g1 = c; }
            else if (h < 180) { g1 = c; b1 = x; }
            else if (h < 240) { g1 = x; b1 = c; }
            else if (h < 300) { r1 = x; b1 = c; }
            else { r1 = c; b1 = x; }
            r = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((r1 + m) * 255.0)));
            g = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((g1 + m) * 255.0)));
            b = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((b1 + m) * 255.0)));
        }
    }
}

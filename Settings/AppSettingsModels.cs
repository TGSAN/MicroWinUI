using MicroWinUI.Rendering;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Serialization;
using Windows.UI;

namespace MicroWinUI.Settings
{
    public enum HotkeyAction
    {
        Screenshot,
        Pin
    }

    public enum HotkeyConflictKind
    {
        None,
        Invalid,
        InternalApp,
        SystemReserved,
        ExternalOccupied
    }

    public sealed class HotkeyConflictInfo
    {
        public HotkeyConflictKind Kind { get; set; } = HotkeyConflictKind.None;
        public string Message { get; set; } = string.Empty;
        public bool HasConflict => Kind != HotkeyConflictKind.None;

        public static HotkeyConflictInfo Ok() => new HotkeyConflictInfo { Kind = HotkeyConflictKind.None, Message = string.Empty };
    }

    public enum KeyCapKind
    {
        Text,
        WindowsLogo,
        ShiftArrow
    }

    public sealed class KeyCapToken
    {
        public KeyCapKind Kind { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    /// <summary>
    /// 全局快捷键绑定定义（序列化为 settings.json 中的 { "modifiers": [...], "key": "..." }）
    /// </summary>
    [DataContract]
    public sealed class HotkeyBinding
    {
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;
        public const uint MOD_NOREPEAT = 0x4000;

        private List<string> _modifiers = new List<string>();
        private string _key = string.Empty;

        [DataMember(Name = "modifiers", Order = 1)]
        public List<string> Modifiers
        {
            get => _modifiers ?? (_modifiers = new List<string>());
            set => _modifiers = NormalizeModifiers(value);
        }

        [DataMember(Name = "key", Order = 2)]
        public string Key
        {
            get => _key ?? string.Empty;
            set => _key = NormalizeKeyName(value);
        }

        [IgnoreDataMember]
        public bool Win
        {
            get => HasModifierName("Win");
            set => SetModifierName("Win", value);
        }

        [IgnoreDataMember]
        public bool Ctrl
        {
            get => HasModifierName("Ctrl");
            set => SetModifierName("Ctrl", value);
        }

        [IgnoreDataMember]
        public bool Alt
        {
            get => HasModifierName("Alt");
            set => SetModifierName("Alt", value);
        }

        [IgnoreDataMember]
        public bool Shift
        {
            get => HasModifierName("Shift");
            set => SetModifierName("Shift", value);
        }

        [IgnoreDataMember]
        public int VirtualKeyCode => KeyNameToVirtualKey(Key);

        [IgnoreDataMember]
        public bool IsEmpty => string.IsNullOrWhiteSpace(Key) || VirtualKeyCode == 0;

        [IgnoreDataMember]
        public bool HasModifier => Win || Ctrl || Alt || Shift;

        [IgnoreDataMember]
        public bool IsValidCombination
        {
            get
            {
                int vk = VirtualKeyCode;
                if (vk == 0 || IsModifierVirtualKey(vk)) return false;
                return HasModifier || IsStandaloneFunctionKey(vk);
            }
        }

        public static HotkeyBinding CreateDefaultScreenshot() => new HotkeyBinding
        {
            Modifiers = new List<string> { "Ctrl", "Alt" },
            Key = "A"
        };

        public static HotkeyBinding CreateDefaultPin() => new HotkeyBinding
        {
            Modifiers = new List<string> { "Ctrl", "Alt" },
            Key = "T"
        };

        public static HotkeyBinding CreateEmpty() => new HotkeyBinding
        {
            Modifiers = new List<string>(),
            Key = string.Empty
        };

        public static HotkeyBinding FromKeys(bool win, bool ctrl, bool alt, bool shift, int virtualKey)
        {
            var mods = new List<string>(4);
            if (win) mods.Add("Win");
            if (ctrl) mods.Add("Ctrl");
            if (alt) mods.Add("Alt");
            if (shift) mods.Add("Shift");

            return new HotkeyBinding
            {
                Modifiers = mods,
                Key = IsModifierVirtualKey(virtualKey) ? string.Empty : VirtualKeyToKeyName(virtualKey)
            };
        }

        public HotkeyBinding Clone()
        {
            return new HotkeyBinding
            {
                Modifiers = NormalizeModifiers(Modifiers),
                Key = Key
            };
        }

        public bool EqualsBinding(HotkeyBinding other)
        {
            if (other == null) return IsEmpty;
            if (IsEmpty && other.IsEmpty) return true;
            return Win == other.Win &&
                   Ctrl == other.Ctrl &&
                   Alt == other.Alt &&
                   Shift == other.Shift &&
                   VirtualKeyCode == other.VirtualKeyCode;
        }

        public uint ToWin32Modifiers()
        {
            uint mods = MOD_NOREPEAT;
            if (Alt) mods |= MOD_ALT;
            if (Ctrl) mods |= MOD_CONTROL;
            if (Shift) mods |= MOD_SHIFT;
            if (Win) mods |= MOD_WIN;
            return mods;
        }

        public List<KeyCapToken> GetKeyCapTokens()
        {
            var list = new List<KeyCapToken>(5);
            if (Win) list.Add(new KeyCapToken { Kind = KeyCapKind.WindowsLogo, Label = "Win" });
            if (Ctrl) list.Add(new KeyCapToken { Kind = KeyCapKind.Text, Label = "Ctrl" });
            if (Alt) list.Add(new KeyCapToken { Kind = KeyCapKind.Text, Label = "Alt" });
            if (Shift) list.Add(new KeyCapToken { Kind = KeyCapKind.ShiftArrow, Label = "Shift" });
            if (!IsEmpty) list.Add(new KeyCapToken { Kind = KeyCapKind.Text, Label = FormatKeyDisplayLabel(Key) });
            return list;
        }

        public string ToDisplayString()
        {
            if (IsEmpty) return "未设置";
            var parts = new List<string>(5);
            if (Win) parts.Add("Win");
            if (Ctrl) parts.Add("Ctrl");
            if (Alt) parts.Add("Alt");
            if (Shift) parts.Add("Shift");
            parts.Add(FormatKeyDisplayLabel(Key));
            return string.Join(" + ", parts);
        }

        public string ToMenuAcceleratorText()
        {
            if (IsEmpty || !IsValidCombination) return string.Empty;
            var parts = new List<string>(5);
            if (Win) parts.Add("Win");
            if (Ctrl) parts.Add("Ctrl");
            if (Alt) parts.Add("Alt");
            if (Shift) parts.Add("Shift");
            parts.Add(FormatKeyDisplayLabel(Key));
            return string.Join("+", parts);
        }

        public static bool IsModifierVirtualKey(int vk)
        {
            return vk == 0x10 || vk == 0xA0 || vk == 0xA1 || // Shift
                   vk == 0x11 || vk == 0xA2 || vk == 0xA3 || // Ctrl
                   vk == 0x12 || vk == 0xA4 || vk == 0xA5 || // Alt
                   vk == 0x5B || vk == 0x5C;                 // Win
        }

        public static bool IsStandaloneFunctionKey(int vk)
        {
            return (vk >= 0x70 && vk <= 0x87) || vk == 0x2C; // F1-F24, PrintScreen
        }

        public static bool IsKnownSystemReservedHotkey(HotkeyBinding binding)
        {
            if (binding == null || binding.IsEmpty) return false;
            int vk = binding.VirtualKeyCode;

            // Win + 常用系统保留键
            if (binding.Win && !binding.Ctrl && !binding.Alt && !binding.Shift)
            {
                switch (vk)
                {
                    case 'L':
                    case 'D':
                    case 'E':
                    case 'R':
                    case 'S':
                    case 'V':
                    case 'I':
                    case 'A':
                    case 'X':
                    case 'K':
                    case 'P':
                    case 'U':
                    case 'Q':
                    case 'M':
                    case 'G':
                    case 'H':
                    case 'W':
                    case 'Z':
                    case 0x09: // Tab
                    case 0x20: // Space
                        return true;
                }
            }

            // Win + Shift + S (系统截图)
            if (binding.Win && binding.Shift && !binding.Ctrl && !binding.Alt && vk == 'S')
                return true;

            // Ctrl + Shift + Esc (任务管理器)
            if (binding.Ctrl && binding.Shift && !binding.Alt && !binding.Win && vk == 0x1B)
                return true;

            // Alt + Tab / Alt + F4
            if (binding.Alt && !binding.Ctrl && !binding.Shift && !binding.Win && (vk == 0x09 || vk == 0x73))
                return true;

            // Ctrl + Alt + Delete
            if (binding.Ctrl && binding.Alt && !binding.Shift && !binding.Win && vk == 0x2E)
                return true;

            // Win + Ctrl + D (新建虚拟桌面) / Win + Ctrl + F4
            if (binding.Win && binding.Ctrl && !binding.Alt && !binding.Shift && (vk == 'D' || vk == 0x73))
                return true;

            return false;
        }

        private bool HasModifierName(string name)
        {
            var mods = Modifiers;
            for (int i = 0; i < mods.Count; i++)
            {
                if (string.Equals(mods[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private void SetModifierName(string name, bool enabled)
        {
            var list = NormalizeModifiers(Modifiers);
            list.RemoveAll(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase));
            if (enabled) list.Add(name);
            _modifiers = NormalizeModifiers(list);
        }

        private static List<string> NormalizeModifiers(List<string> raw)
        {
            bool win = false, ctrl = false, alt = false, shift = false;
            if (raw != null)
            {
                for (int i = 0; i < raw.Count; i++)
                {
                    string s = raw[i]?.Trim();
                    if (string.IsNullOrEmpty(s)) continue;
                    if (string.Equals(s, "Win", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s, "Windows", StringComparison.OrdinalIgnoreCase)) win = true;
                    else if (string.Equals(s, "Ctrl", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(s, "Control", StringComparison.OrdinalIgnoreCase)) ctrl = true;
                    else if (string.Equals(s, "Alt", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(s, "Menu", StringComparison.OrdinalIgnoreCase)) alt = true;
                    else if (string.Equals(s, "Shift", StringComparison.OrdinalIgnoreCase)) shift = true;
                }
            }

            var ordered = new List<string>(4);
            if (win) ordered.Add("Win");
            if (ctrl) ordered.Add("Ctrl");
            if (alt) ordered.Add("Alt");
            if (shift) ordered.Add("Shift");
            return ordered;
        }

        private static string NormalizeKeyName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            int vk = KeyNameToVirtualKey(s);
            return vk != 0 ? VirtualKeyToKeyName(vk) : string.Empty;
        }

        public static string FormatKeyDisplayLabel(string keyName)
        {
            if (string.IsNullOrEmpty(keyName)) return string.Empty;
            switch (keyName)
            {
                case "PrintScreen": return "PrtSc";
                case "PageUp": return "PgUp";
                case "PageDown": return "PgDn";
                case "Insert": return "Ins";
                case "Delete": return "Del";
                case "Escape": return "Esc";
                case "OemTilde": return "`";
                case "OemMinus": return "-";
                case "OemPlus": return "=";
                case "OemOpenBrackets": return "[";
                case "OemCloseBrackets": return "]";
                case "OemBackslash": return "\\";
                case "OemSemicolon": return ";";
                case "OemQuotes": return "'";
                case "OemComma": return ",";
                case "OemPeriod": return ".";
                case "OemQuestion": return "/";
                default: return keyName;
            }
        }

        public static int KeyNameToVirtualKey(string keyName)
        {
            if (string.IsNullOrWhiteSpace(keyName)) return 0;
            string s = keyName.Trim();

            if (s.Length == 1)
            {
                char c = char.ToUpperInvariant(s[0]);
                if (c >= 'A' && c <= 'Z') return c;
                if (c >= '0' && c <= '9') return c;
            }

            if (s.Length >= 2 && (s[0] == 'F' || s[0] == 'f') &&
                int.TryParse(s.Substring(1), out int fNum) && fNum >= 1 && fNum <= 24)
            {
                return 0x6F + fNum;
            }

            if (s.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase) && s.Length == 7 &&
                s[6] >= '0' && s[6] <= '9')
            {
                return 0x60 + (s[6] - '0');
            }

            switch (s.ToUpperInvariant())
            {
                case "PRINTSCREEN":
                case "PRTSC":
                case "SNAPSHOT": return 0x2C;
                case "INSERT":
                case "INS": return 0x2D;
                case "DELETE":
                case "DEL": return 0x2E;
                case "HOME": return 0x24;
                case "END": return 0x23;
                case "PAGEUP":
                case "PGUP": return 0x21;
                case "PAGEDOWN":
                case "PGDN": return 0x22;
                case "SPACE": return 0x20;
                case "TAB": return 0x09;
                case "ENTER":
                case "RETURN": return 0x0D;
                case "BACKSPACE":
                case "BACK": return 0x08;
                case "ESCAPE":
                case "ESC": return 0x1B;
                case "UP": return 0x26;
                case "DOWN": return 0x28;
                case "LEFT": return 0x25;
                case "RIGHT": return 0x27;
                case "OEMTILDE":
                case "`": return 0xC0;
                case "OEMMINUS":
                case "-": return 0xBD;
                case "OEMPLUS":
                case "=": return 0xBB;
                case "OEMOPENBRACKETS":
                case "[": return 0xDB;
                case "OEMCLOSEBRACKETS":
                case "]": return 0xDD;
                case "OEMBACKSLASH":
                case "\\": return 0xDC;
                case "OEMSEMICOLON":
                case ";": return 0xBA;
                case "OEMQUOTES":
                case "'": return 0xDE;
                case "OEMCOMMA":
                case ",": return 0xBC;
                case "OEMPERIOD":
                case ".": return 0xBE;
                case "OEMQUESTION":
                case "/": return 0xBF;
                case "MULTIPLY": return 0x6A;
                case "ADD": return 0x6B;
                case "SUBTRACT": return 0x6D;
                case "DECIMAL": return 0x6E;
                case "DIVIDE": return 0x6F;
                default: return 0;
            }
        }

        public static string VirtualKeyToKeyName(int vk)
        {
            if (vk >= 'A' && vk <= 'Z') return ((char)vk).ToString();
            if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F).ToString(CultureInfo.InvariantCulture);
            if (vk >= 0x60 && vk <= 0x69) return "NumPad" + (vk - 0x60).ToString(CultureInfo.InvariantCulture);

            switch (vk)
            {
                case 0x2C: return "PrintScreen";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "PageUp";
                case 0x22: return "PageDown";
                case 0x20: return "Space";
                case 0x09: return "Tab";
                case 0x0D: return "Enter";
                case 0x08: return "Backspace";
                case 0x1B: return "Escape";
                case 0x26: return "Up";
                case 0x28: return "Down";
                case 0x25: return "Left";
                case 0x27: return "Right";
                case 0xC0: return "OemTilde";
                case 0xBD: return "OemMinus";
                case 0xBB: return "OemPlus";
                case 0xDB: return "OemOpenBrackets";
                case 0xDD: return "OemCloseBrackets";
                case 0xDC: return "OemBackslash";
                case 0xBA: return "OemSemicolon";
                case 0xDE: return "OemQuotes";
                case 0xBC: return "OemComma";
                case 0xBE: return "OemPeriod";
                case 0xBF: return "OemQuestion";
                case 0x6A: return "Multiply";
                case 0x6B: return "Add";
                case 0x6D: return "Subtract";
                case 0x6E: return "Decimal";
                case 0x6F: return "Divide";
                default: return string.Empty;
            }
        }
    }

    /// <summary>
    /// 跨屏截图时归一化 SDR 白点值基准模式
    /// </summary>
    public enum CrossScreenSdrWhiteNormalizationMode
    {
        PrimaryMonitorSdrWhite = 0,
        Bt2408_203Nits = 1,
        ScRgb80Nits = 2,
        None = 3
    }

    /// <summary>
    /// 用户显式设置项（对应 settings.json 的 settings 字段）
    /// </summary>
    [DataContract]
    public sealed class AppUserSettings
    {
        public const int DefaultColorPickerMagnifierScale = 10;
        public const int MinColorPickerMagnifierScale = 8;
        public const int MaxColorPickerMagnifierScale = 24;

        [DataMember(Name = "screenshotHotkey", Order = 1)]
        public HotkeyBinding ScreenshotHotkey { get; set; } = HotkeyBinding.CreateDefaultScreenshot();

        [DataMember(Name = "pinHotkey", Order = 2)]
        public HotkeyBinding PinHotkey { get; set; } = HotkeyBinding.CreateDefaultPin();

        [DataMember(Name = "clipboardIncludeUltraHdrJpeg", Order = 3)]
        public bool ClipboardIncludeUltraHdrJpeg { get; set; } = false;

        [DataMember(Name = "crossScreenSdrWhiteNormalization", Order = 4)]
        public string CrossScreenSdrWhiteNormalization { get; set; } = "primary";

        [DataMember(Name = "crossScreenNormalizeHdrMonitors", Order = 5)]
        public bool CrossScreenNormalizeHdrMonitors { get; set; } = false;

        [DataMember(Name = "colorPickerMagnifierScale", Order = 6)]
        public int ColorPickerMagnifierScale { get; set; } = DefaultColorPickerMagnifierScale;

        public static int ClampColorPickerMagnifierScale(int scale)
        {
            if (scale == 0) return DefaultColorPickerMagnifierScale;
            if (scale < MinColorPickerMagnifierScale) return MinColorPickerMagnifierScale;
            if (scale > MaxColorPickerMagnifierScale) return MaxColorPickerMagnifierScale;
            return scale;
        }

        [IgnoreDataMember]
        public CrossScreenSdrWhiteNormalizationMode CrossScreenSdrWhiteNormalizationMode
        {
            get => ParseNormalizationMode(CrossScreenSdrWhiteNormalization);
            set => CrossScreenSdrWhiteNormalization = ModeToConfigString(value);
        }

        public static string ModeToConfigString(CrossScreenSdrWhiteNormalizationMode mode)
        {
            switch (mode)
            {
                case CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits:
                    return "bt2408";
                case CrossScreenSdrWhiteNormalizationMode.ScRgb80Nits:
                    return "scrgb80";
                case CrossScreenSdrWhiteNormalizationMode.None:
                    return "none";
                default:
                    return "primary";
            }
        }

        public static CrossScreenSdrWhiteNormalizationMode ParseNormalizationMode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "bt2408":
                    return CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits;
                case "scrgb80":
                    return CrossScreenSdrWhiteNormalizationMode.ScRgb80Nits;
                case "none":
                    return CrossScreenSdrWhiteNormalizationMode.None;
                default:
                    return CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite;
            }
        }

        public static AppUserSettings CreateDefault() => new AppUserSettings
        {
            ScreenshotHotkey = HotkeyBinding.CreateDefaultScreenshot(),
            PinHotkey = HotkeyBinding.CreateDefaultPin(),
            ClipboardIncludeUltraHdrJpeg = false,
            CrossScreenSdrWhiteNormalization = "primary",
            CrossScreenNormalizeHdrMonitors = false,
            ColorPickerMagnifierScale = DefaultColorPickerMagnifierScale
        };

        public AppUserSettings Clone() => new AppUserSettings
        {
            ScreenshotHotkey = (ScreenshotHotkey ?? HotkeyBinding.CreateDefaultScreenshot()).Clone(),
            PinHotkey = (PinHotkey ?? HotkeyBinding.CreateDefaultPin()).Clone(),
            ClipboardIncludeUltraHdrJpeg = ClipboardIncludeUltraHdrJpeg,
            CrossScreenSdrWhiteNormalization = ModeToConfigString(ParseNormalizationMode(CrossScreenSdrWhiteNormalization)),
            CrossScreenNormalizeHdrMonitors = CrossScreenNormalizeHdrMonitors,
            ColorPickerMagnifierScale = ClampColorPickerMagnifierScale(ColorPickerMagnifierScale)
        };

        public void EnsureDefaults()
        {
            if (ScreenshotHotkey == null) ScreenshotHotkey = HotkeyBinding.CreateDefaultScreenshot();
            if (PinHotkey == null) PinHotkey = HotkeyBinding.CreateDefaultPin();
            CrossScreenSdrWhiteNormalization = ModeToConfigString(ParseNormalizationMode(CrossScreenSdrWhiteNormalization));
            ColorPickerMagnifierScale = ClampColorPickerMagnifierScale(ColorPickerMagnifierScale);
        }
    }

    [DataContract]
    public sealed class RectangleToolStatus
    {
        [DataMember(Name = "strokeColor", Order = 1)]
        public string StrokeColor { get; set; } = "#FFFF3B30";

        [DataMember(Name = "strokeThickness", Order = 2)]
        public float StrokeThickness { get; set; } = 4.0f;

        [DataMember(Name = "fillColor", Order = 3)]
        public string FillColor { get; set; } = null; // null 表示无填充

        [DataMember(Name = "cornerRadiusRatio", Order = 4)]
        public float CornerRadiusRatio { get; set; } = 0.0f;

        public RectangleToolStatus Clone() => new RectangleToolStatus
        {
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness,
            FillColor = FillColor,
            CornerRadiusRatio = CornerRadiusRatio
        };
    }

    [DataContract]
    public sealed class EllipseToolStatus
    {
        [DataMember(Name = "strokeColor", Order = 1)]
        public string StrokeColor { get; set; } = "#FFFF3B30";

        [DataMember(Name = "strokeThickness", Order = 2)]
        public float StrokeThickness { get; set; } = 4.0f;

        [DataMember(Name = "fillColor", Order = 3)]
        public string FillColor { get; set; } = null; // null 表示无填充

        public EllipseToolStatus Clone() => new EllipseToolStatus
        {
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness,
            FillColor = FillColor
        };
    }

    [DataContract]
    public sealed class TextToolStatus
    {
        [DataMember(Name = "fontFamily", Order = 1)]
        public string FontFamily { get; set; } = "Microsoft YaHei UI";

        [DataMember(Name = "fontSize", Order = 2)]
        public float FontSize { get; set; } = 32.0f;

        [DataMember(Name = "color", Order = 3)]
        public string Color { get; set; } = "#FFFF3B30";

        [DataMember(Name = "isBold", Order = 4)]
        public bool IsBold { get; set; } = false;

        [DataMember(Name = "isItalic", Order = 5)]
        public bool IsItalic { get; set; } = false;

        [DataMember(Name = "outlineColor", Order = 6)]
        public string OutlineColor { get; set; } = null; // null 表示无描边

        [DataMember(Name = "outlineThickness", Order = 7)]
        public float OutlineThickness { get; set; } = 2.0f;

        public TextToolStatus Clone() => new TextToolStatus
        {
            FontFamily = FontFamily,
            FontSize = FontSize,
            Color = Color,
            IsBold = IsBold,
            IsItalic = IsItalic,
            OutlineColor = OutlineColor,
            OutlineThickness = OutlineThickness
        };
    }

    [DataContract]
    public sealed class ArrowToolStatus
    {
        [DataMember(Name = "color", Order = 1)]
        public string Color { get; set; } = "#FFFF3B30";

        [DataMember(Name = "thickness", Order = 2)]
        public float Thickness { get; set; } = 4.0f;

        [DataMember(Name = "headStyle", Order = 3)]
        public string HeadStyle { get; set; } = ArrowHeadStyle.FilledTriangle.ToString();

        [DataMember(Name = "direction", Order = 4)]
        public string Direction { get; set; } = ArrowDirection.Single.ToString();

        [DataMember(Name = "isRounded", Order = 5)]
        public bool IsRounded { get; set; } = true;

        public ArrowToolStatus Clone() => new ArrowToolStatus
        {
            Color = Color,
            Thickness = Thickness,
            HeadStyle = HeadStyle,
            Direction = Direction,
            IsRounded = IsRounded
        };
    }

    [DataContract]
    public sealed class BallpointToolStatus
    {
        [DataMember(Name = "color", Order = 1)]
        public string Color { get; set; } = "#FFFF3B30";

        [DataMember(Name = "size", Order = 2)]
        public double Size { get; set; } = 4.0;

        public BallpointToolStatus Clone() => new BallpointToolStatus
        {
            Color = Color,
            Size = Size
        };
    }

    [DataContract]
    public sealed class PencilToolStatus
    {
        [DataMember(Name = "color", Order = 1)]
        public string Color { get; set; } = "#FF000000";

        [DataMember(Name = "size", Order = 2)]
        public double Size { get; set; } = 6.0;

        [DataMember(Name = "opacity", Order = 3)]
        public double Opacity { get; set; } = 0.5;

        public PencilToolStatus Clone() => new PencilToolStatus
        {
            Color = Color,
            Size = Size,
            Opacity = Opacity
        };
    }

    [DataContract]
    public sealed class HighlighterToolStatus
    {
        [DataMember(Name = "color", Order = 1)]
        public string Color { get; set; } = "#FFFFCC00";

        [DataMember(Name = "width", Order = 2)]
        public double Width { get; set; } = 16.0;

        public HighlighterToolStatus Clone() => new HighlighterToolStatus
        {
            Color = Color,
            Width = Width
        };
    }

    /// <summary>
    /// 全部 7 种标注/绘制工具的记忆状态（对应 settings.json 的 status 字段）
    /// </summary>
    [DataContract]
    public sealed class ToolStatusData
    {
        [DataMember(Name = "rectangle", Order = 1)]
        public RectangleToolStatus Rectangle { get; set; } = new RectangleToolStatus();

        [DataMember(Name = "ellipse", Order = 2)]
        public EllipseToolStatus Ellipse { get; set; } = new EllipseToolStatus();

        [DataMember(Name = "text", Order = 3)]
        public TextToolStatus Text { get; set; } = new TextToolStatus();

        [DataMember(Name = "arrow", Order = 4)]
        public ArrowToolStatus Arrow { get; set; } = new ArrowToolStatus();

        [DataMember(Name = "ballpoint", Order = 5)]
        public BallpointToolStatus Ballpoint { get; set; } = new BallpointToolStatus();

        [DataMember(Name = "pencil", Order = 6)]
        public PencilToolStatus Pencil { get; set; } = new PencilToolStatus();

        [DataMember(Name = "highlighter", Order = 7)]
        public HighlighterToolStatus Highlighter { get; set; } = new HighlighterToolStatus();

        public static ToolStatusData CreateDefault() => FromToolSettingsModel(new ToolSettingsModel());

        public void EnsureDefaults()
        {
            if (Rectangle == null) Rectangle = new RectangleToolStatus();
            if (Ellipse == null) Ellipse = new EllipseToolStatus();
            if (Text == null) Text = new TextToolStatus();
            if (Arrow == null) Arrow = new ArrowToolStatus();
            if (Ballpoint == null) Ballpoint = new BallpointToolStatus();
            if (Pencil == null) Pencil = new PencilToolStatus();
            if (Highlighter == null) Highlighter = new HighlighterToolStatus();
        }

        public ToolStatusData Clone()
        {
            EnsureDefaults();
            return new ToolStatusData
            {
                Rectangle = Rectangle.Clone(),
                Ellipse = Ellipse.Clone(),
                Text = Text.Clone(),
                Arrow = Arrow.Clone(),
                Ballpoint = Ballpoint.Clone(),
                Pencil = Pencil.Clone(),
                Highlighter = Highlighter.Clone()
            };
        }

        public static ToolStatusData FromToolSettingsModel(ToolSettingsModel model)
        {
            if (model == null) model = new ToolSettingsModel();
            return new ToolStatusData
            {
                Rectangle = new RectangleToolStatus
                {
                    StrokeColor = ColorToHex(model.RectColor),
                    StrokeThickness = model.RectThickness,
                    FillColor = model.RectFilled ? ColorToHex(model.RectFillColor) : null,
                    CornerRadiusRatio = model.RectCornerRatio
                },
                Ellipse = new EllipseToolStatus
                {
                    StrokeColor = ColorToHex(model.EllipseColor),
                    StrokeThickness = model.EllipseThickness,
                    FillColor = model.EllipseFilled ? ColorToHex(model.EllipseFillColor) : null
                },
                Text = new TextToolStatus
                {
                    FontFamily = string.IsNullOrWhiteSpace(model.TextFontFamily) ? "Microsoft YaHei UI" : model.TextFontFamily,
                    FontSize = model.TextFontSize,
                    Color = ColorToHex(model.TextColor),
                    IsBold = model.TextBold,
                    IsItalic = model.TextItalic,
                    OutlineColor = model.TextHasOutline ? ColorToHex(model.TextOutlineColor) : null,
                    OutlineThickness = model.TextOutlineThickness
                },
                Arrow = new ArrowToolStatus
                {
                    Color = ColorToHex(model.ArrowColor),
                    Thickness = model.ArrowThickness,
                    HeadStyle = model.ArrowHeadStyle.ToString(),
                    Direction = model.ArrowDirection.ToString(),
                    IsRounded = model.ArrowRounded
                },
                Ballpoint = new BallpointToolStatus
                {
                    Color = ColorToHex(model.BallpointColor),
                    Size = model.BallpointSize
                },
                Pencil = new PencilToolStatus
                {
                    Color = ColorToHex(model.PencilColor),
                    Size = model.PencilSize,
                    Opacity = model.PencilOpacity
                },
                Highlighter = new HighlighterToolStatus
                {
                    Color = ColorToHex(model.HighlighterColor),
                    Width = model.HighlighterWidth
                }
            };
        }

        public void ApplyToToolSettingsModel(ToolSettingsModel model)
        {
            if (model == null) return;
            EnsureDefaults();
            var def = new ToolSettingsModel();

            model.RectColor = ParseHexOrDefault(Rectangle.StrokeColor, def.RectColor);
            model.RectThickness = Clamp(Rectangle.StrokeThickness, 1.0f, 32.0f, def.RectThickness);
            model.RectCornerRatio = Clamp(Rectangle.CornerRadiusRatio, 0.0f, 1.0f, def.RectCornerRatio);
            if (!string.IsNullOrWhiteSpace(Rectangle.FillColor) && TryParseHexColor(Rectangle.FillColor, out var rectFill))
            {
                model.RectFilled = true;
                model.RectFillColor = rectFill;
            }
            else
            {
                model.RectFilled = false;
                model.RectFillColor = def.RectFillColor;
            }

            model.EllipseColor = ParseHexOrDefault(Ellipse.StrokeColor, def.EllipseColor);
            model.EllipseThickness = Clamp(Ellipse.StrokeThickness, 1.0f, 32.0f, def.EllipseThickness);
            if (!string.IsNullOrWhiteSpace(Ellipse.FillColor) && TryParseHexColor(Ellipse.FillColor, out var ellipseFill))
            {
                model.EllipseFilled = true;
                model.EllipseFillColor = ellipseFill;
            }
            else
            {
                model.EllipseFilled = false;
                model.EllipseFillColor = def.EllipseFillColor;
            }

            model.TextFontFamily = string.IsNullOrWhiteSpace(Text.FontFamily) ? def.TextFontFamily : Text.FontFamily;
            model.TextFontSize = Clamp(Text.FontSize, 8.0f, 400.0f, def.TextFontSize);
            model.TextColor = ParseHexOrDefault(Text.Color, def.TextColor);
            model.TextBold = Text.IsBold;
            model.TextItalic = Text.IsItalic;
            model.TextOutlineThickness = Clamp(Text.OutlineThickness, 1.0f, 12.0f, def.TextOutlineThickness);
            if (!string.IsNullOrWhiteSpace(Text.OutlineColor) && TryParseHexColor(Text.OutlineColor, out var textOutline))
            {
                model.TextHasOutline = true;
                model.TextOutlineColor = textOutline;
            }
            else
            {
                model.TextHasOutline = false;
                model.TextOutlineColor = def.TextOutlineColor;
            }

            model.ArrowColor = ParseHexOrDefault(Arrow.Color, def.ArrowColor);
            model.ArrowThickness = Clamp(Arrow.Thickness, 1.0f, 32.0f, def.ArrowThickness);
            model.ArrowHeadStyle = Enum.TryParse(Arrow.HeadStyle, true, out ArrowHeadStyle hs) ? hs : def.ArrowHeadStyle;
            model.ArrowDirection = Enum.TryParse(Arrow.Direction, true, out ArrowDirection dir) ? dir : def.ArrowDirection;
            model.ArrowRounded = Arrow.IsRounded;

            model.BallpointColor = ParseHexOrDefault(Ballpoint.Color, def.BallpointColor);
            model.BallpointSize = Clamp(Ballpoint.Size, 1.0, 64.0, def.BallpointSize);

            model.PencilColor = ParseHexOrDefault(Pencil.Color, def.PencilColor);
            model.PencilSize = Clamp(Pencil.Size, 1.0, 64.0, def.PencilSize);
            model.PencilOpacity = Clamp(Pencil.Opacity, 0.05, 1.0, def.PencilOpacity);

            model.HighlighterColor = ParseHexOrDefault(Highlighter.Color, def.HighlighterColor);
            model.HighlighterWidth = Clamp(Highlighter.Width, 2.0, 64.0, def.HighlighterWidth);
        }

        public static string ColorToHex(Color c)
        {
            return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}{3:X2}", c.A, c.R, c.G, c.B);
        }

        public static bool TryParseHexColor(string hex, out Color color)
        {
            color = Colors.Transparent;
            if (string.IsNullOrWhiteSpace(hex)) return false;
            string s = hex.Trim();
            if (s.StartsWith("#")) s = s.Substring(1);
            if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            {
                color = Color.FromArgb(255, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
                return true;
            }
            if (s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
            {
                color = Color.FromArgb((byte)((argb >> 24) & 0xFF), (byte)((argb >> 16) & 0xFF), (byte)((argb >> 8) & 0xFF), (byte)(argb & 0xFF));
                return true;
            }
            return false;
        }

        private static Color ParseHexOrDefault(string hex, Color fallback)
        {
            return TryParseHexColor(hex, out var c) ? c : fallback;
        }

        private static float Clamp(float v, float min, float max, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static double Clamp(double v, double min, double max, double fallback)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }

    /// <summary>
    /// settings.json 根文档结构（包含 settings 与 status 两大顶层字段）
    /// </summary>
    [DataContract]
    public sealed class AppSettingsDocument
    {
        [DataMember(Name = "settings", Order = 1)]
        public AppUserSettings Settings { get; set; } = AppUserSettings.CreateDefault();

        [DataMember(Name = "status", Order = 2)]
        public ToolStatusData Status { get; set; } = ToolStatusData.CreateDefault();

        public void EnsureDefaults()
        {
            if (Settings == null) Settings = AppUserSettings.CreateDefault();
            else Settings.EnsureDefaults();

            if (Status == null) Status = ToolStatusData.CreateDefault();
            else Status.EnsureDefaults();
        }
    }
}

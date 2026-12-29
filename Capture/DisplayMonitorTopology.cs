using MicroWinUI.Rendering;
using MicroWinUI.Settings;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics.Display;

namespace MicroWinUI.Capture
{
    /// <summary>
    /// 单个物理显示器在全虚拟桌面物理像素坐标系中的切片信息及真实 HDR/SDR 色彩状态
    /// </summary>
    public sealed class MonitorSliceInfo
    {
        public IntPtr HMonitor { get; set; }
        public string DeviceName { get; set; } = string.Empty;
        public bool IsPrimary { get; set; }

        // 屏幕在 Windows 虚拟桌面中的绝对物理像素矩形
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        // 相对于虚拟桌面最小外接矩形左上角 (VirtualLeft, VirtualTop) 的切片偏移（即全屏 WGC 大图坐标）
        public int SliceOffsetX { get; set; }
        public int SliceOffsetY { get; set; }

        public uint DpiX { get; set; } = 96;
        public double DpiScale => DpiX > 0 ? DpiX / 96.0 : 1.0;

        public DisplayColorState ColorState { get; set; } = DisplayColorState.CreateSimulatedSdr();

        public Rect VirtualPixelRect => new Rect(SliceOffsetX, SliceOffsetY, Width, Height);
        public Rect ScreenPixelRect => new Rect(Left, Top, Width, Height);
    }

    /// <summary>
    /// 选区与多屏拓扑的交叉分析结果
    /// </summary>
    public sealed class SelectionDisplayAnalysis
    {
        public bool IsPureSdrRegion { get; set; } = true;
        public bool TouchesMultipleMonitors { get; set; } = false;
        public bool TouchesHdrMonitor { get; set; } = false;
        public MonitorSliceInfo PrimaryMatchedMonitor { get; set; }
        public DisplayColorState EffectiveDisplayState { get; set; } = DisplayColorState.CreateSimulatedSdr();
    }

    /// <summary>
    /// 跨屏归一化时单个显示器切片对应的线性增益系数
    /// </summary>
    public sealed class MonitorLinearScaleRegion
    {
        public MonitorSliceInfo Monitor { get; set; }
        public float Scale { get; set; }
    }

    /// <summary>
    /// 跨屏截图 SDR 白点归一化执行计划
    /// </summary>
    public sealed class CrossScreenNormalizationPlan
    {
        public bool IsApplied { get; set; }
        public float TargetSdrWhiteNits { get; set; }
        public bool UseStandard203SdrLayerReference { get; set; }
        public bool NormalizedHdrMonitors { get; set; }
        public List<MonitorLinearScaleRegion> Regions { get; } = new List<MonitorLinearScaleRegion>();
    }

    /// <summary>
    /// 多显示器物理像素布局与按 HMONITOR 精确探测的 HDR/WCG/SDR 色彩拓扑
    /// </summary>
    public sealed class DisplayMonitorTopology
    {
        public List<MonitorSliceInfo> Monitors { get; } = new List<MonitorSliceInfo>();
        public int VirtualLeft { get; set; }
        public int VirtualTop { get; set; }
        public int VirtualWidth { get; set; }
        public int VirtualHeight { get; set; }

        public MonitorSliceInfo FindMonitorAtVirtualPixel(double vx, double vy)
        {
            for (int i = 0; i < Monitors.Count; i++)
            {
                var m = Monitors[i];
                if (vx >= m.SliceOffsetX && vx < m.SliceOffsetX + m.Width &&
                    vy >= m.SliceOffsetY && vy < m.SliceOffsetY + m.Height)
                {
                    return m;
                }
            }
            return Monitors.Count > 0 ? Monitors[0] : null;
        }

        public MonitorSliceInfo FindMonitorAtScreenPoint(int sx, int sy)
        {
            for (int i = 0; i < Monitors.Count; i++)
            {
                var m = Monitors[i];
                if (sx >= m.Left && sx < m.Left + m.Width &&
                    sy >= m.Top && sy < m.Top + m.Height)
                {
                    return m;
                }
            }
            return Monitors.Count > 0 ? Monitors[0] : null;
        }

        /// <summary>
        /// 分析给定选区（全虚拟桌面大图物理像素坐标）覆盖了哪些屏幕，决定导出为 SDR 还是 HDR 以及参考白点
        /// </summary>
        public SelectionDisplayAnalysis AnalyzeSelectionRegion(Rect selectionInVirtualPx)
        {
            var result = new SelectionDisplayAnalysis();
            if (Monitors.Count == 0)
            {
                return result;
            }

            int hitCount = 0;
            double bestHdrArea = -1.0;
            MonitorSliceInfo bestHdrMonitor = null;
            double bestAnyArea = -1.0;
            MonitorSliceInfo bestAnyMonitor = null;

            for (int i = 0; i < Monitors.Count; i++)
            {
                var m = Monitors[i];
                double left = Math.Max(selectionInVirtualPx.Left, m.SliceOffsetX);
                double top = Math.Max(selectionInVirtualPx.Top, m.SliceOffsetY);
                double right = Math.Min(selectionInVirtualPx.Right, m.SliceOffsetX + m.Width);
                double bottom = Math.Min(selectionInVirtualPx.Bottom, m.SliceOffsetY + m.Height);
                if (right > left && bottom > top)
                {
                    hitCount++;
                    double area = (right - left) * (bottom - top);
                    if (area > bestAnyArea)
                    {
                        bestAnyArea = area;
                        bestAnyMonitor = m;
                    }
                    if (m.ColorState != null && m.ColorState.IsHdrDisplay)
                    {
                        result.TouchesHdrMonitor = true;
                        if (area > bestHdrArea)
                        {
                            bestHdrArea = area;
                            bestHdrMonitor = m;
                        }
                    }
                }
            }

            result.TouchesMultipleMonitors = hitCount > 1;
            result.IsPureSdrRegion = !result.TouchesHdrMonitor;
            result.PrimaryMatchedMonitor = bestHdrMonitor ?? bestAnyMonitor ?? Monitors[0];
            result.EffectiveDisplayState = result.PrimaryMatchedMonitor?.ColorState ?? DisplayColorState.CreateSimulatedSdr();
            return result;
        }

        public MonitorSliceInfo GetPrimaryMonitor()
        {
            for (int i = 0; i < Monitors.Count; i++)
            {
                if (Monitors[i].IsPrimary)
                    return Monitors[i];
            }
            return Monitors.Count > 0 ? Monitors[0] : null;
        }

        public float GetPrimaryMonitorSdrWhiteNits()
        {
            var primary = GetPrimaryMonitor();
            if (primary != null && primary.ColorState != null && primary.ColorState.IsHdrDisplay &&
                primary.ColorState.SdrWhiteLevelInNits > 10.0f)
            {
                return primary.ColorState.SdrWhiteLevelInNits;
            }
            return 80.0f;
        }

        /// <summary>
        /// 按用户设置与选区多屏交集计算跨屏 SDR 白点归一化计划（仅跨屏且包含 HDR 屏幕时生效）
        /// </summary>
        public CrossScreenNormalizationPlan BuildCrossScreenNormalizationPlan(
            Rect selectionInVirtualPx,
            SelectionDisplayAnalysis analysis,
            CrossScreenSdrWhiteNormalizationMode mode,
            bool normalizeHdrMonitors)
        {
            var plan = new CrossScreenNormalizationPlan();
            if (mode == CrossScreenSdrWhiteNormalizationMode.None ||
                analysis == null ||
                !analysis.TouchesMultipleMonitors ||
                !analysis.TouchesHdrMonitor)
            {
                return plan;
            }

            float targetWhiteNits;
            switch (mode)
            {
                case CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits:
                    targetWhiteNits = 203.0f;
                    break;
                case CrossScreenSdrWhiteNormalizationMode.ScRgb80Nits:
                    targetWhiteNits = 80.0f;
                    break;
                default:
                    targetWhiteNits = GetPrimaryMonitorSdrWhiteNits();
                    break;
            }

            for (int i = 0; i < Monitors.Count; i++)
            {
                var m = Monitors[i];
                double left = Math.Max(selectionInVirtualPx.Left, m.SliceOffsetX);
                double top = Math.Max(selectionInVirtualPx.Top, m.SliceOffsetY);
                double right = Math.Min(selectionInVirtualPx.Right, m.SliceOffsetX + m.Width);
                double bottom = Math.Min(selectionInVirtualPx.Bottom, m.SliceOffsetY + m.Height);
                if (right <= left || bottom <= top)
                    continue;

                bool isHdrMon = m.ColorState != null && m.ColorState.IsHdrDisplay;
                float scale;
                if (!isHdrMon)
                {
                    scale = targetWhiteNits / 80.0f;
                }
                else if (!normalizeHdrMonitors)
                {
                    scale = 1.0f;
                }
                else
                {
                    float monWhite = m.ColorState.SdrWhiteLevelInNits > 10.0f
                        ? m.ColorState.SdrWhiteLevelInNits
                        : 200.0f;
                    scale = targetWhiteNits / monWhite;
                }

                if (Math.Abs(scale - 1.0f) > 1e-4f)
                {
                    plan.Regions.Add(new MonitorLinearScaleRegion
                    {
                        Monitor = m,
                        Scale = scale
                    });
                }
            }

            plan.IsApplied = plan.Regions.Count > 0;
            plan.TargetSdrWhiteNits = targetWhiteNits;
            plan.NormalizedHdrMonitors = normalizeHdrMonitors;
            plan.UseStandard203SdrLayerReference = (mode == CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits);
            return plan;
        }

        /// <summary>
        /// 枚举当前系统全部活动显示器物理矩形、Per-Monitor DPI 以及每屏真实 HDR/WCG/SDR 白点亮度（不依赖单线程 CoreWindow）
        /// </summary>
        public static DisplayMonitorTopology CaptureCurrent()
        {
            var topology = new DisplayMonitorTopology();
            var colorByDevice = QueryPerMonitorColorStates();

            var collected = new List<MonitorSliceInfo>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT lprc, IntPtr data) =>
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    uint dpiX = 96, dpiY = 96;
                    try
                    {
                        if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0)
                        {
                            dpiX = dx;
                            dpiY = dy;
                        }
                    }
                    catch { }

                    string devName = mi.szDevice ?? string.Empty;
                    DisplayColorState colorState;
                    if (!colorByDevice.TryGetValue(devName, out colorState) || colorState == null)
                    {
                        colorState = DisplayColorState.CreateSimulatedSdr();
                    }
                    else
                    {
                        colorState = new DisplayColorState
                        {
                            ColorKind = colorState.ColorKind,
                            SdrWhiteLevelInNits = colorState.SdrWhiteLevelInNits,
                            MaxLuminanceInNits = colorState.MaxLuminanceInNits,
                            MinLuminanceInNits = colorState.MinLuminanceInNits,
                            LogicalDpi = dpiX,
                            RawPixelsPerViewPixel = dpiX / 96.0
                        };
                    }

                    collected.Add(new MonitorSliceInfo
                    {
                        HMonitor = hMon,
                        DeviceName = devName,
                        IsPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                        Left = mi.rcMonitor.Left,
                        Top = mi.rcMonitor.Top,
                        Width = Math.Max(1, mi.rcMonitor.Right - mi.rcMonitor.Left),
                        Height = Math.Max(1, mi.rcMonitor.Bottom - mi.rcMonitor.Top),
                        DpiX = dpiX,
                        ColorState = colorState
                    });
                }
                return true;
            }, IntPtr.Zero);

            if (collected.Count == 0)
            {
                int w = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
                int h = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));
                collected.Add(new MonitorSliceInfo
                {
                    DeviceName = "DEFAULT",
                    IsPrimary = true,
                    Left = 0,
                    Top = 0,
                    Width = w,
                    Height = h,
                    SliceOffsetX = 0,
                    SliceOffsetY = 0,
                    DpiX = 96,
                    ColorState = DisplayColorState.CreateSimulatedSdr()
                });
            }

            int minL = int.MaxValue, minT = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
            for (int i = 0; i < collected.Count; i++)
            {
                var m = collected[i];
                if (m.Left < minL) minL = m.Left;
                if (m.Top < minT) minT = m.Top;
                if (m.Left + m.Width > maxR) maxR = m.Left + m.Width;
                if (m.Top + m.Height > maxB) maxB = m.Top + m.Height;
            }

            topology.VirtualLeft = minL;
            topology.VirtualTop = minT;
            topology.VirtualWidth = Math.Max(1, maxR - minL);
            topology.VirtualHeight = Math.Max(1, maxB - minT);

            for (int i = 0; i < collected.Count; i++)
            {
                var m = collected[i];
                m.SliceOffsetX = m.Left - minL;
                m.SliceOffsetY = m.Top - minT;
                topology.Monitors.Add(m);
            }

            return topology;
        }

        private static Dictionary<string, DisplayColorState> QueryPerMonitorColorStates()
        {
            var dict = new Dictionary<string, DisplayColorState>(StringComparer.OrdinalIgnoreCase);
            try
            {
                int ret = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
                if (ret != 0 || pathCount == 0)
                    return dict;

                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                ret = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (ret != 0)
                    return dict;

                for (int i = 0; i < pathCount; i++)
                {
                    var path = paths[i];

                    var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    srcName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    srcName.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    srcName.header.adapterId = path.sourceInfo.adapterId;
                    srcName.header.id = path.sourceInfo.id;

                    if (DisplayConfigGetDeviceInfo(ref srcName) != 0)
                        continue;

                    string gdiName = srcName.viewGdiDeviceName ?? string.Empty;
                    if (string.IsNullOrEmpty(gdiName))
                        continue;

                    var state = DisplayColorState.CreateSimulatedSdr();

                    var adv = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
                    adv.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
                    adv.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO));
                    adv.header.adapterId = path.targetInfo.adapterId;
                    adv.header.id = path.targetInfo.id;

                    if (DisplayConfigGetDeviceInfo(ref adv) == 0)
                    {
                        bool advEnabled = (adv.value & 0x2u) != 0;
                        bool wcgEnforced = (adv.value & 0x4u) != 0;
                        if (advEnabled)
                        {
                            if (wcgEnforced)
                            {
                                state.ColorKind = AdvancedColorKind.WideColorGamut;
                                state.SdrWhiteLevelInNits = 80.0f;
                                state.MaxLuminanceInNits = 80.0f;
                            }
                            else
                            {
                                state.ColorKind = AdvancedColorKind.HighDynamicRange;
                                state.MaxLuminanceInNits = 1000.0f;
                                state.SdrWhiteLevelInNits = 200.0f;

                                var white = new DISPLAYCONFIG_SDR_WHITE_LEVEL();
                                white.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL;
                                white.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SDR_WHITE_LEVEL));
                                white.header.adapterId = path.targetInfo.adapterId;
                                white.header.id = path.targetInfo.id;
                                if (DisplayConfigGetDeviceInfo(ref white) == 0 && white.SDRWhiteLevel > 0)
                                {
                                    state.SdrWhiteLevelInNits = (white.SDRWhiteLevel / 1000.0f) * 80.0f;
                                }
                            }
                        }
                    }

                    dict[gdiName] = state;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"QueryDisplayConfig 读取多屏色彩状态失败: {ex.Message}");
            }
            return dict;
        }

        #region Win32 Interop

        private const int MONITORINFOF_PRIMARY = 1;
        private const int MDT_EFFECTIVE_DPI = 0;
        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;
        private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL = 11;

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(
            uint flags,
            ref uint numPathArrayElements,
            [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements,
            [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
            IntPtr currentTopologyId);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SDR_WHITE_LEVEL requestPacket);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_RATIONAL
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_MODE_INFO
        {
            public uint infoType;
            public uint id;
            public LUID adapterId;
            public ulong data0;
            public ulong data1;
            public ulong data2;
            public ulong data3;
            public ulong data4;
            public ulong data5;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public uint type;
            public uint size;
            public LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint value;
            public uint colorEncoding;
            public uint bitsPerColorChannel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_SDR_WHITE_LEVEL
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint SDRWhiteLevel;
        }

        #endregion
    }
}

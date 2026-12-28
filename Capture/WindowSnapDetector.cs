using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Foundation;

namespace MicroWinUI.Capture
{
    /// <summary>
    /// 桌面可见窗口在全虚拟桌面物理像素坐标系中的检测区域
    /// </summary>
    public sealed class DetectedWindowRegion
    {
        public IntPtr Hwnd { get; set; }
        public Rect VirtualPixelRect { get; set; }
        public Rect? ClientVirtualPixelRect { get; set; }
        public bool IsOccluded { get; set; }
        public bool IsTaskbar { get; set; }
        public string ClassName { get; set; } = string.Empty;
    }

    /// <summary>
    /// 边缘磁吸对齐辅助线（全虚拟桌面物理像素坐标系）
    /// </summary>
    public struct SnapGuideLine
    {
        public bool IsVertical { get; set; }
        public double Position { get; set; }
        public double Start { get; set; }
        public double End { get; set; }
    }

    /// <summary>
    /// 桌面可见窗口快照与零阻塞边缘磁吸引擎（不依赖 Win32API.cs，可被 SelfTest 直接引用）
    /// </summary>
    public sealed class WindowSnapSnapshot
    {
        private struct VerticalEdge
        {
            public double X;
            public double Top;
            public double Bottom;
        }

        private struct HorizontalEdge
        {
            public double Y;
            public double Left;
            public double Right;
        }

        private static readonly HashSet<string> IgnoredShellClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman",
            "WorkerW",
            "EdgeUiInputTopWndClass",
            "EdgeUiInputWndClass",
            "ForegroundStaging",
            "ApplicationManager_DesktopShellWindow",
            "Shell_InputSwitchDismissOverlay",
            "DummyDWMListenerWindow"
        };

        private static readonly HashSet<string> TaskbarClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd"
        };

        private readonly List<DetectedWindowRegion> _windows;
        private readonly List<VerticalEdge> _verticalEdges;
        private readonly List<HorizontalEdge> _horizontalEdges;

        public DisplayMonitorTopology Topology { get; }
        public IReadOnlyList<DetectedWindowRegion> Windows => _windows;

        private WindowSnapSnapshot(DisplayMonitorTopology topology, List<DetectedWindowRegion> windows)
        {
            Topology = topology ?? new DisplayMonitorTopology();
            _windows = windows ?? new List<DetectedWindowRegion>();
            _verticalEdges = new List<VerticalEdge>();
            _horizontalEdges = new List<HorizontalEdge>();

            MarkOccludedWindows(_windows);
            BuildCandidateEdges();
        }

        /// <summary>
        /// 零阻塞采集当前桌面所有可见窗口（从前到后 Z-Order 排序，精确去阴影、过滤 Cloaked/透明穿透/最小化窗口）
        /// </summary>
        public static WindowSnapSnapshot CaptureCurrentDesktop(
            DisplayMonitorTopology topology,
            IReadOnlyCollection<IntPtr> excludedHwnds = null)
        {
            var topo = topology ?? DisplayMonitorTopology.CaptureCurrent();
            var excluded = excludedHwnds != null ? new HashSet<IntPtr>(excludedHwnds) : null;
            var collected = new List<DetectedWindowRegion>();
            var virtualBounds = new Rect(0, 0, Math.Max(1, topo.VirtualWidth), Math.Max(1, topo.VirtualHeight));
            var classBuf = new StringBuilder(256);

            EnumWindows((hwnd, lParam) =>
            {
                if (hwnd == IntPtr.Zero)
                    return true;
                if (excluded != null && excluded.Contains(hwnd))
                    return true;
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                    return true;

                // 过滤挂起 UWP、其他虚拟桌面及系统隐形壳层
                if (DwmGetWindowAttributeInt(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                long exStyle = GetWindowLongPtrCompat(hwnd, GWL_EXSTYLE).ToInt64();
                bool isLayered = (exStyle & WS_EX_LAYERED) != 0;
                bool isTransparent = (exStyle & WS_EX_TRANSPARENT) != 0;
                if (isLayered)
                {
                    if (isTransparent)
                        return true;
                    if (GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags) &&
                        (flags & LWA_ALPHA) != 0 && alpha == 0)
                    {
                        return true;
                    }
                }

                classBuf.Clear();
                int clsLen = GetClassNameW(hwnd, classBuf, classBuf.Capacity);
                string className = clsLen > 0 ? classBuf.ToString() : string.Empty;
                if (IgnoredShellClasses.Contains(className))
                    return true;

                bool isTaskbar = TaskbarClasses.Contains(className);

                RECT rc;
                if (DwmGetWindowAttributeRect(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rc, Marshal.SizeOf(typeof(RECT))) != 0)
                {
                    if (!GetWindowRect(hwnd, out rc))
                        return true;
                }

                double rawW = rc.Right - rc.Left;
                double rawH = rc.Bottom - rc.Top;
                if (rawW < 12 || rawH < 12)
                    return true;

                var vRect = new Rect(
                    rc.Left - topo.VirtualLeft,
                    rc.Top - topo.VirtualTop,
                    rawW,
                    rawH);

                if (IsZoomed(hwnd))
                {
                    IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                    MonitorSliceInfo matchedMon = null;
                    for (int i = 0; i < topo.Monitors.Count; i++)
                    {
                        if (topo.Monitors[i].HMonitor == hMon)
                        {
                            matchedMon = topo.Monitors[i];
                            break;
                        }
                    }
                    if (matchedMon != null)
                    {
                        vRect = IntersectRect(vRect, matchedMon.VirtualPixelRect);
                    }
                }

                vRect = IntersectRect(vRect, virtualBounds);
                if (vRect.Width < 12 || vRect.Height < 12)
                    return true;

                Rect? clientVirtualRect = null;
                if (!isTaskbar && GetClientRect(hwnd, out RECT crc))
                {
                    var tl = new POINT { X = crc.Left, Y = crc.Top };
                    var br = new POINT { X = crc.Right, Y = crc.Bottom };
                    if (ClientToScreen(hwnd, ref tl) && ClientToScreen(hwnd, ref br))
                    {
                        var cv = new Rect(
                            tl.X - topo.VirtualLeft,
                            tl.Y - topo.VirtualTop,
                            br.X - tl.X,
                            br.Y - tl.Y);
                        cv = IntersectRect(cv, vRect);
                        if (cv.Width >= 32 && cv.Height >= 32)
                        {
                            bool differs =
                                Math.Abs(cv.Left - vRect.Left) >= 8.0 ||
                                Math.Abs(cv.Top - vRect.Top) >= 8.0 ||
                                Math.Abs(cv.Right - vRect.Right) >= 8.0 ||
                                Math.Abs(cv.Bottom - vRect.Bottom) >= 8.0;
                            if (differs)
                            {
                                clientVirtualRect = cv;
                            }
                        }
                    }
                }

                collected.Add(new DetectedWindowRegion
                {
                    Hwnd = hwnd,
                    VirtualPixelRect = vRect,
                    ClientVirtualPixelRect = clientVirtualRect,
                    IsTaskbar = isTaskbar,
                    ClassName = className
                });

                return true;
            }, IntPtr.Zero);

            return new WindowSnapSnapshot(topo, collected);
        }

        /// <summary>
        /// 供单元测试构造确定性窗口快照，复用完全一致的遮挡判断与边缘磁吸逻辑
        /// </summary>
        public static WindowSnapSnapshot CreateFromSynthetic(
            DisplayMonitorTopology topology,
            IEnumerable<Rect> topToBottomWindowRects,
            IEnumerable<Rect?> clientRects = null)
        {
            var list = new List<DetectedWindowRegion>();
            if (topToBottomWindowRects != null)
            {
                List<Rect?> clients = clientRects != null ? new List<Rect?>(clientRects) : null;
                int idx = 0;
                foreach (var r in topToBottomWindowRects)
                {
                    Rect? c = (clients != null && idx < clients.Count) ? clients[idx] : null;
                    list.Add(new DetectedWindowRegion
                    {
                        Hwnd = new IntPtr(idx + 1),
                        VirtualPixelRect = r,
                        ClientVirtualPixelRect = c
                    });
                    idx++;
                }
            }
            return new WindowSnapSnapshot(topology, list);
        }

        private static void MarkOccludedWindows(List<DetectedWindowRegion> windows)
        {
            const double eps = 1.0;
            for (int i = 0; i < windows.Count; i++)
            {
                var cur = windows[i].VirtualPixelRect;
                for (int j = 0; j < i; j++)
                {
                    var front = windows[j].VirtualPixelRect;
                    if (front.Left <= cur.Left + eps &&
                        front.Top <= cur.Top + eps &&
                        front.Right >= cur.Right - eps &&
                        front.Bottom >= cur.Bottom - eps)
                    {
                        windows[i].IsOccluded = true;
                        break;
                    }
                }
            }
        }

        private void BuildCandidateEdges()
        {
            // 非遮挡窗口外框边
            for (int i = 0; i < _windows.Count; i++)
            {
                var w = _windows[i];
                if (w.IsOccluded)
                    continue;
                AddRectEdges(w.VirtualPixelRect);
            }

            // 所有显示器外框边
            if (Topology?.Monitors != null)
            {
                for (int i = 0; i < Topology.Monitors.Count; i++)
                {
                    AddRectEdges(Topology.Monitors[i].VirtualPixelRect);
                }
            }
        }

        private void AddRectEdges(Rect r)
        {
            if (r.Width <= 0 || r.Height <= 0)
                return;

            _verticalEdges.Add(new VerticalEdge { X = r.Left, Top = r.Top, Bottom = r.Bottom });
            _verticalEdges.Add(new VerticalEdge { X = r.Right, Top = r.Top, Bottom = r.Bottom });
            _horizontalEdges.Add(new HorizontalEdge { Y = r.Top, Left = r.Left, Right = r.Right });
            _horizontalEdges.Add(new HorizontalEdge { Y = r.Bottom, Left = r.Left, Right = r.Right });
        }

        /// <summary>
        /// 按 Z-Order 收集指定点命中的全部候选矩形（顶层窗口外框 -> 顶层客户区 -> 下层窗口外框 -> 当前显示器整屏）
        /// </summary>
        public List<Rect> CollectCandidateRectsAt(Point virtualPx)
        {
            var candidates = new List<Rect>();
            bool addedTopClient = false;

            for (int i = 0; i < _windows.Count; i++)
            {
                var w = _windows[i];
                if (!ContainsInclusive(w.VirtualPixelRect, virtualPx))
                    continue;

                AddUniqueRect(candidates, w.VirtualPixelRect);

                if (!addedTopClient)
                {
                    addedTopClient = true;
                    if (w.ClientVirtualPixelRect.HasValue &&
                        ContainsInclusive(w.ClientVirtualPixelRect.Value, virtualPx))
                    {
                        AddUniqueRect(candidates, w.ClientVirtualPixelRect.Value);
                    }
                }
            }

            var mon = Topology?.FindMonitorAtVirtualPixel(virtualPx.X, virtualPx.Y);
            if (mon != null)
            {
                AddUniqueRect(candidates, mon.VirtualPixelRect);
            }

            return candidates;
        }

        public bool TryHitTest(Point virtualPx, int candidateIndex, out Rect hitRect, out bool isWindow)
        {
            var candidates = CollectCandidateRectsAt(virtualPx);
            if (candidates.Count == 0)
            {
                hitRect = new Rect(0, 0, 0, 0);
                isWindow = false;
                return false;
            }

            int idx = ((candidateIndex % candidates.Count) + candidates.Count) % candidates.Count;
            hitRect = candidates[idx];

            var mon = Topology?.FindMonitorAtVirtualPixel(virtualPx.X, virtualPx.Y);
            bool isMonitorRect = mon != null && RectsNearlyEqual(hitRect, mon.VirtualPixelRect);
            isWindow = !isMonitorRect;
            return true;
        }

        /// <summary>
        /// 自由拉选区终点磁吸：分别吸附至最近的垂直/水平候选边（且不与起点重合）
        /// </summary>
        public Point SnapPoint(Point rawPt, Point anchorPt, double tolerancePx, out List<SnapGuideLine> guides)
        {
            guides = null;
            double sx = rawPt.X;
            double sy = rawPt.Y;

            if (TryFindNearestVerticalEdge(rawPt.X, anchorPt.X, tolerancePx, out var bestV))
            {
                sx = bestV.X;
                if (guides == null) guides = new List<SnapGuideLine>(2);
                guides.Add(new SnapGuideLine
                {
                    IsVertical = true,
                    Position = bestV.X,
                    Start = Math.Min(Math.Min(anchorPt.Y, rawPt.Y), bestV.Top),
                    End = Math.Max(Math.Max(anchorPt.Y, rawPt.Y), bestV.Bottom)
                });
            }

            if (TryFindNearestHorizontalEdge(rawPt.Y, anchorPt.Y, tolerancePx, out var bestH))
            {
                sy = bestH.Y;
                if (guides == null) guides = new List<SnapGuideLine>(2);
                guides.Add(new SnapGuideLine
                {
                    IsVertical = false,
                    Position = bestH.Y,
                    Start = Math.Min(Math.Min(anchorPt.X, sx), bestH.Left),
                    End = Math.Max(Math.Max(anchorPt.X, sx), bestH.Right)
                });
            }

            return new Point(sx, sy);
        }

        /// <summary>
        /// 调整选区边界磁吸：仅吸附 handleMask 对应正在拖拽的边，保持未拖拽的边纹丝不动
        /// </summary>
        public Rect SnapResizeRect(Rect origRect, Point rawPt, int handleMask, double tolerancePx, out List<SnapGuideLine> guides)
        {
            guides = null;
            double vw = Math.Max(1, Topology?.VirtualWidth ?? 1);
            double vh = Math.Max(1, Topology?.VirtualHeight ?? 1);

            double l = origRect.Left;
            double t = origRect.Top;
            double r = origRect.Right;
            double b = origRect.Bottom;

            bool dragL = (handleMask & 1) != 0;
            bool dragT = (handleMask & 2) != 0;
            bool dragR = (handleMask & 4) != 0;
            bool dragB = (handleMask & 8) != 0;

            if (dragL)
            {
                double val = rawPt.X;
                if (TryFindNearestVerticalEdge(val, r, tolerancePx, out var edge))
                {
                    val = Math.Max(0, Math.Min(vw, edge.X));
                    if (Math.Abs(val - r) >= 1.0)
                    {
                        AddGuide(ref guides, true, val, Math.Min(t, edge.Top), Math.Max(b, edge.Bottom));
                    }
                }
                l = val;
            }
            if (dragR)
            {
                double val = rawPt.X;
                if (TryFindNearestVerticalEdge(val, l, tolerancePx, out var edge))
                {
                    val = Math.Max(0, Math.Min(vw, edge.X));
                    if (Math.Abs(val - l) >= 1.0)
                    {
                        AddGuide(ref guides, true, val, Math.Min(t, edge.Top), Math.Max(b, edge.Bottom));
                    }
                }
                r = val;
            }
            if (dragT)
            {
                double val = rawPt.Y;
                if (TryFindNearestHorizontalEdge(val, b, tolerancePx, out var edge))
                {
                    val = Math.Max(0, Math.Min(vh, edge.Y));
                    if (Math.Abs(val - b) >= 1.0)
                    {
                        AddGuide(ref guides, false, val, Math.Min(l, edge.Left), Math.Max(r, edge.Right));
                    }
                }
                t = val;
            }
            if (dragB)
            {
                double val = rawPt.Y;
                if (TryFindNearestHorizontalEdge(val, t, tolerancePx, out var edge))
                {
                    val = Math.Max(0, Math.Min(vh, edge.Y));
                    if (Math.Abs(val - t) >= 1.0)
                    {
                        AddGuide(ref guides, false, val, Math.Min(l, edge.Left), Math.Max(r, edge.Right));
                    }
                }
                b = val;
            }

            double nl = Math.Max(0, Math.Min(l, r));
            double nt = Math.Max(0, Math.Min(t, b));
            double nr = Math.Min(vw, Math.Max(l, r));
            double nb = Math.Min(vh, Math.Max(t, b));
            return new Rect(nl, nt, Math.Max(1, nr - nl), Math.Max(1, nb - nt));
        }

        /// <summary>
        /// 移动选区磁吸：比较左右/上下边到最近候选边的偏移量，保持选区宽高严格不变
        /// </summary>
        public Rect SnapMoveRect(Rect rawRect, double tolerancePx, out List<SnapGuideLine> guides)
        {
            guides = null;
            double vw = Math.Max(1, Topology?.VirtualWidth ?? 1);
            double vh = Math.Max(1, Topology?.VirtualHeight ?? 1);
            double w = Math.Max(1, Math.Min(rawRect.Width, vw));
            double h = Math.Max(1, Math.Min(rawRect.Height, vh));

            double nx = Math.Max(0, Math.Min(vw - w, rawRect.X));
            double ny = Math.Max(0, Math.Min(vh - h, rawRect.Y));

            double bestDx = double.PositiveInfinity;
            VerticalEdge bestVEdge = default;
            bool hasV = false;
            for (int i = 0; i < _verticalEdges.Count; i++)
            {
                var e = _verticalEdges[i];

                double dxL = e.X - nx;
                if (Math.Abs(dxL) <= tolerancePx && Math.Abs(dxL) < Math.Abs(bestDx))
                {
                    double candX = nx + dxL;
                    if (candX >= -0.5 && candX + w <= vw + 0.5)
                    {
                        bestDx = dxL;
                        bestVEdge = e;
                        hasV = true;
                    }
                }

                double dxR = e.X - (nx + w);
                if (Math.Abs(dxR) <= tolerancePx && Math.Abs(dxR) < Math.Abs(bestDx))
                {
                    double candX = nx + dxR;
                    if (candX >= -0.5 && candX + w <= vw + 0.5)
                    {
                        bestDx = dxR;
                        bestVEdge = e;
                        hasV = true;
                    }
                }
            }

            if (hasV)
            {
                nx = Math.Max(0, Math.Min(vw - w, nx + bestDx));
            }

            double bestDy = double.PositiveInfinity;
            HorizontalEdge bestHEdge = default;
            bool hasH = false;
            for (int i = 0; i < _horizontalEdges.Count; i++)
            {
                var e = _horizontalEdges[i];

                double dyT = e.Y - ny;
                if (Math.Abs(dyT) <= tolerancePx && Math.Abs(dyT) < Math.Abs(bestDy))
                {
                    double candY = ny + dyT;
                    if (candY >= -0.5 && candY + h <= vh + 0.5)
                    {
                        bestDy = dyT;
                        bestHEdge = e;
                        hasH = true;
                    }
                }

                double dyB = e.Y - (ny + h);
                if (Math.Abs(dyB) <= tolerancePx && Math.Abs(dyB) < Math.Abs(bestDy))
                {
                    double candY = ny + dyB;
                    if (candY >= -0.5 && candY + h <= vh + 0.5)
                    {
                        bestDy = dyB;
                        bestHEdge = e;
                        hasH = true;
                    }
                }
            }

            if (hasH)
            {
                ny = Math.Max(0, Math.Min(vh - h, ny + bestDy));
            }

            if (hasV)
            {
                AddGuide(ref guides, true, bestVEdge.X, Math.Min(ny, bestVEdge.Top), Math.Max(ny + h, bestVEdge.Bottom));
            }
            if (hasH)
            {
                AddGuide(ref guides, false, bestHEdge.Y, Math.Min(nx, bestHEdge.Left), Math.Max(nx + w, bestHEdge.Right));
            }

            return new Rect(nx, ny, w, h);
        }

        private bool TryFindNearestVerticalEdge(double rawX, double excludeX, double tolerancePx, out VerticalEdge best)
        {
            best = default;
            double bestDist = double.PositiveInfinity;
            bool found = false;
            for (int i = 0; i < _verticalEdges.Count; i++)
            {
                var e = _verticalEdges[i];
                if (Math.Abs(e.X - excludeX) < 2.0)
                    continue;
                double d = Math.Abs(e.X - rawX);
                if (d <= tolerancePx && d < bestDist)
                {
                    bestDist = d;
                    best = e;
                    found = true;
                }
            }
            return found;
        }

        private bool TryFindNearestHorizontalEdge(double rawY, double excludeY, double tolerancePx, out HorizontalEdge best)
        {
            best = default;
            double bestDist = double.PositiveInfinity;
            bool found = false;
            for (int i = 0; i < _horizontalEdges.Count; i++)
            {
                var e = _horizontalEdges[i];
                if (Math.Abs(e.Y - excludeY) < 2.0)
                    continue;
                double d = Math.Abs(e.Y - rawY);
                if (d <= tolerancePx && d < bestDist)
                {
                    bestDist = d;
                    best = e;
                    found = true;
                }
            }
            return found;
        }

        private static void AddGuide(ref List<SnapGuideLine> guides, bool isVertical, double pos, double start, double end)
        {
            if (guides == null) guides = new List<SnapGuideLine>(2);
            guides.Add(new SnapGuideLine
            {
                IsVertical = isVertical,
                Position = pos,
                Start = Math.Min(start, end),
                End = Math.Max(start, end)
            });
        }

        private static bool ContainsInclusive(Rect r, Point pt)
        {
            return pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
        }

        private static bool RectsNearlyEqual(Rect a, Rect b)
        {
            return Math.Abs(a.Left - b.Left) < 2.0 &&
                   Math.Abs(a.Top - b.Top) < 2.0 &&
                   Math.Abs(a.Width - b.Width) < 2.0 &&
                   Math.Abs(a.Height - b.Height) < 2.0;
        }

        private static void AddUniqueRect(List<Rect> list, Rect rect)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (RectsNearlyEqual(list[i], rect))
                    return;
            }
            list.Add(rect);
        }

        private static Rect IntersectRect(Rect a, Rect b)
        {
            double l = Math.Max(a.Left, b.Left);
            double t = Math.Max(a.Top, b.Top);
            double r = Math.Min(a.Right, b.Right);
            double bt = Math.Min(a.Bottom, b.Bottom);
            return (r > l && bt > t) ? new Rect(l, t, r - l, bt - t) : new Rect(0, 0, 0, 0);
        }

        #region Win32 Interop

        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TRANSPARENT = 0x00000020L;
        private const long WS_EX_LAYERED = 0x00080000L;
        private const uint LWA_ALPHA = 0x00000002u;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAKED = 14;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex)
        {
            return IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        private static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        private static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        #endregion
    }
}

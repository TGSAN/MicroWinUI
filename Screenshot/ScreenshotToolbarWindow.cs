using MicroWinUI.Capture;
using MicroWinUI.Rendering;
using MicroWinUICore;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MicroWinUI.Screenshot
{
    /// <summary>
    /// 无边框置顶悬浮工具栏窗口（Acrylic 材质 + Windows 11 原生圆角 + 左侧 6 点抓手跨屏拖动）
    /// </summary>
    public sealed class ScreenshotToolbarWindow : IslandWindow
    {
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int DWMWCP_DONOTROUND = 1;

        private readonly ScreenshotToolbarPage _page;
        private readonly DisplayMonitorTopology _topology;
        private Point _dragStartCursor;
        private Point _dragStartWindowLocation;
        private bool _isDragging;
        private bool _hasUserMoved;
        private bool _hasSelectionRect;
        private Windows.Foundation.Rect _lastSelectionVirtualPx;
        private bool _isAdjustingSize;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        public ScreenshotToolbarPage ToolbarPage => _page;
        public bool HasUserMoved => _hasUserMoved;
        public Func<Rectangle?> GetAvoidScreenBounds { get; set; }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public ScreenshotToolbarWindow(
            DisplayMonitorTopology topology,
            ToolSettingsModel settings,
            Func<AnnotationKind, VectorAnnotation> getSelectedAnnotation)
        {
            _topology = topology;
            ManageCoreWindowPosition = false;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.Manual;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            Backdrop = SystemBackdrop.None;

            _page = new ScreenshotToolbarPage();
            _page.Initialize(settings, getSelectedAnnotation);
            _page.DragGripStarted += (s, e) => BeginDrag();
            _page.DragGripMoved += (s, e) => UpdateDrag();
            _page.DragGripEnded += (s, e) => EndDrag();
            _page.ContentSizeChanged += (s, e) => SyncWindowSizeToContent();

            Content = _page;
            ClientSize = new Size(720, 50);
        }

        public void PrepareInitialLocationForSelection(Windows.Foundation.Rect selectionVirtualPx)
        {
            if (IsDisposed || _topology == null || _topology.Monitors.Count == 0)
                return;

            int selLeft = _topology.VirtualLeft + (int)Math.Round(selectionVirtualPx.Left);
            int selTop = _topology.VirtualTop + (int)Math.Round(selectionVirtualPx.Top);
            int selRight = _topology.VirtualLeft + (int)Math.Round(selectionVirtualPx.Right);
            int selBottom = _topology.VirtualTop + (int)Math.Round(selectionVirtualPx.Bottom);
            int selCenterX = (selLeft + selRight) / 2;
            var anchorMon = _topology.FindMonitorAtScreenPoint(selCenterX, Math.Max(selTop, selBottom - 1)) ?? _topology.Monitors[0];

            int initX = Math.Max(anchorMon.Left + 8, Math.Min(selCenterX - 200, anchorMon.Left + Math.Max(8, anchorMon.Width - 120)));
            int initY = Math.Max(anchorMon.Top + 8, Math.Min(selBottom + 8, anchorMon.Top + Math.Max(8, anchorMon.Height - 60)));
            Location = new Point(initX, initY);
        }

        public void ShowNearSelection(Windows.Foundation.Rect selectionVirtualPx, bool force = false)
        {
            if (!Visible)
            {
                PrepareInitialLocationForSelection(selectionVirtualPx);
                Show();
            }
            PositionNearSelection(selectionVirtualPx, force);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SyncWindowSizeToContent();
            EnsureTopMostNoActivate();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            DisableDwmCornerShadow();
        }

        private void DisableDwmCornerShadow()
        {
            try
            {
                // 设为 DWMWCP_DONOTROUND 消除 Windows 11 DWM 强制外围投影与外框，圆角/边框/Acrylic 统一由 Composition + XAML 根 Border 绘制
                int pref = DWMWCP_DONOTROUND;
                var handle = GCHandle.Alloc(pref, GCHandleType.Pinned);
                try
                {
                    Win32API.DwmSetWindowAttribute(
                        Handle,
                        (uint)Win32API.DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE,
                        handle.AddrOfPinnedObject(),
                        sizeof(int));
                }
                finally
                {
                    handle.Free();
                }

                // 开启 HostBackdropBrush 采样，允许 CompositionRoundedAcrylicHelper 在无阴影/无激活浮窗下实时模糊后方画面
                int enableHostBackdrop = 1;
                var hbHandle = GCHandle.Alloc(enableHostBackdrop, GCHandleType.Pinned);
                try
                {
                    Win32API.DwmSetWindowAttribute(
                        Handle,
                        (uint)Win32API.DWMWINDOWATTRIBUTE.DWMWA_USE_HOSTBACKDROPBRUSH,
                        hbHandle.AddrOfPinnedObject(),
                        sizeof(int));
                }
                finally
                {
                    hbHandle.Free();
                }
            }
            catch { }
        }

        private double ResolveScale(MonitorSliceInfo fallbackMonitor)
        {
            double xamlScale = _page.GetEffectiveRasterizationScale();
            if (xamlScale > 0.1)
                return xamlScale;

            if (IsHandleCreated)
            {
                try
                {
                    uint winDpi = GetDpiForWindow(Handle);
                    if (winDpi > 0)
                        return winDpi / 96.0;
                }
                catch { }
            }

            return fallbackMonitor?.DpiScale > 0.1 ? fallbackMonitor.DpiScale : 1.0;
        }

        private void SyncWindowSizeToContent()
        {
            if (_isAdjustingSize || IsDisposed || !IsHandleCreated)
                return;

            var desired = _page.MeasureDesiredLogicalSize();
            if (desired.Width <= 10 || desired.Height <= 10)
                return;

            _isAdjustingSize = true;
            try
            {
                if (_hasSelectionRect && !_hasUserMoved)
                {
                    ApplyPositionForSelection(_lastSelectionVirtualPx);
                }
                else
                {
                    var mon = _topology?.FindMonitorAtScreenPoint(Left + 4, Top + 4);
                    double scale = ResolveScale(mon);
                    int barW = Math.Max(100, (int)Math.Ceiling(desired.Width * scale));
                    int barH = Math.Max(36, (int)Math.Ceiling(desired.Height * scale));
                    if (Math.Abs(Width - barW) > 1 || Math.Abs(Height - barH) > 1)
                    {
                        Win32API.SetWindowPos(
                            Handle,
                            IntPtr.Zero,
                            Left, Top, barW, barH,
                            Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE | Win32API.SWP_NOMOVE);
                    }
                }
            }
            finally
            {
                _isAdjustingSize = false;
            }
        }

        public void PositionNearSelection(Windows.Foundation.Rect selectionVirtualPx, bool force = false)
        {
            _lastSelectionVirtualPx = selectionVirtualPx;
            _hasSelectionRect = true;

            if (_hasUserMoved && !force)
            {
                EnsureTopMostNoActivate();
                return;
            }

            if (_topology == null || _topology.Monitors.Count == 0)
                return;

            ApplyPositionForSelection(selectionVirtualPx);
        }

        private void ApplyPositionForSelection(Windows.Foundation.Rect selectionVirtualPx)
        {
            // 将虚拟桌面大图坐标换算到绝对屏幕物理像素坐标
            int selLeft = _topology.VirtualLeft + (int)Math.Round(selectionVirtualPx.Left);
            int selTop = _topology.VirtualTop + (int)Math.Round(selectionVirtualPx.Top);
            int selRight = _topology.VirtualLeft + (int)Math.Round(selectionVirtualPx.Right);
            int selBottom = _topology.VirtualTop + (int)Math.Round(selectionVirtualPx.Bottom);
            int selCenterX = (selLeft + selRight) / 2;

            var anchorMon = _topology.FindMonitorAtScreenPoint(selCenterX, Math.Max(selTop, selBottom - 1)) ?? _topology.Monitors[0];
            double scale = ResolveScale(anchorMon);
            var desired = _page.MeasureDesiredLogicalSize();
            int barW = desired.Width > 10 ? (int)Math.Ceiling(desired.Width * scale) : Math.Max(400, Width);
            int barH = desired.Height > 10 ? (int)Math.Ceiling(desired.Height * scale) : Math.Max(46, Height);
            int margin = Math.Max(8, (int)Math.Round(8 * scale));
            double gap = Math.Max(6.0, Math.Round(6.0 * scale));

            Windows.Foundation.Rect? avoidRect = null;
            var rawAvoid = GetAvoidScreenBounds?.Invoke();
            if (rawAvoid.HasValue && rawAvoid.Value.Width > 0 && rawAvoid.Value.Height > 0)
            {
                var ra = rawAvoid.Value;
                avoidRect = new Windows.Foundation.Rect(ra.Left, ra.Top, ra.Width, ra.Height);
            }

            var placed = AnnotationInteractionGeometry.ComputeNonOverlappingToolbarRect(
                new Windows.Foundation.Rect(selLeft, selTop, Math.Max(0, selRight - selLeft), Math.Max(0, selBottom - selTop)),
                new Windows.Foundation.Rect(anchorMon.Left, anchorMon.Top, anchorMon.Width, anchorMon.Height),
                barW,
                barH,
                margin,
                avoidRect,
                gap);

            int x = (int)Math.Round(placed.X);
            int y = (int)Math.Round(placed.Y);

            if (Visible)
            {
                if (Left != x || Top != y || Width != barW || Height != barH)
                {
                    Win32API.SetWindowPos(
                        Handle,
                        IntPtr.Zero,
                        x, y, barW, barH,
                        Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
                }
            }
            else
            {
                Win32API.SetWindowPos(
                    Handle,
                    Win32API.HWND_TOPMOST,
                    x, y, barW, barH,
                    Win32API.SWP_NOACTIVATE | Win32API.SWP_SHOWWINDOW);
            }
        }

        public void ResetForPreSelection()
        {
            _isDragging = false;
            _hasUserMoved = false;
            _hasSelectionRect = false;
            _page?.DismissAllOpenFlyouts();
            _page?.SetActiveToolSilent(ScreenshotToolMode.Select);
            if (!IsDisposed && Visible)
            {
                Hide();
            }
        }

        public void EnsureTopMostNoActivate()
        {
            if (IsDisposed || !IsHandleCreated) return;
            Win32API.SetWindowPos(
                Handle,
                Win32API.HWND_TOPMOST,
                0, 0, 0, 0,
                Win32API.SWP_NOMOVE | Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE | Win32API.SWP_SHOWWINDOW);
        }

        private void BeginDrag()
        {
            _isDragging = true;
            _dragStartCursor = Cursor.Position;
            _dragStartWindowLocation = Location;
        }

        private void UpdateDrag()
        {
            if (!_isDragging || IsDisposed || !IsHandleCreated) return;
            var cur = Cursor.Position;
            int nx = _dragStartWindowLocation.X + (cur.X - _dragStartCursor.X);
            int ny = _dragStartWindowLocation.Y + (cur.Y - _dragStartCursor.Y);

            if (_topology != null)
            {
                int minX = _topology.VirtualLeft;
                int minY = _topology.VirtualTop;
                int maxX = _topology.VirtualLeft + _topology.VirtualWidth - Width;
                int maxY = _topology.VirtualTop + _topology.VirtualHeight - Height;
                nx = Math.Max(minX, Math.Min(nx, Math.Max(minX, maxX)));
                ny = Math.Max(minY, Math.Min(ny, Math.Max(minY, maxY)));
            }

            _hasUserMoved = true;
            Win32API.SetWindowPos(
                Handle,
                IntPtr.Zero,
                nx, ny, 0, 0,
                Win32API.SWP_NOZORDER | Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE);
        }

        private void EndDrag()
        {
            _isDragging = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _page?.Cleanup();
                Content = null;
            }
            base.Dispose(disposing);
        }
    }
}

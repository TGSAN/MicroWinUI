using MicroWinUI.Capture;
using MicroWinUICore;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace MicroWinUI.Screenshot
{
    /// <summary>
    /// 截图选区左上角放大版分辨率与 HDR/SDR 层预览切换悬浮栏（Acrylic 材质 + 圆角 + 无焦点不抢激活）
    /// </summary>
    public sealed class ScreenshotSelectionBadgeWindow : IslandWindow
    {
        public event EventHandler<bool> PreviewSdrLayerChanged;
        public event EventHandler BoundsUpdated;
        public event EventHandler PointerHovered;

        public Rectangle? CurrentScreenBounds => (!IsDisposed && Visible && IsHandleCreated) ? Bounds : (Rectangle?)null;

        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int DWMWCP_DONOTROUND = 1;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        private readonly DisplayMonitorTopology _topology;
        private readonly Grid _rootContainerGrid;
        private readonly Border _backdropHost;
        private readonly Border _rootBorder;
        private readonly CompositionRoundedAcrylicHelper _roundedAcrylic;
        private readonly TextBlock _sizeText;
        private readonly Border _separator;
        private readonly Border _toggleContainer;
        private readonly Windows.UI.Xaml.Controls.Button _hdrButton;
        private readonly Windows.UI.Xaml.Controls.Button _sdrButton;

        private bool _previewSdrLayer;
        private bool _hasSelection;
        private Windows.Foundation.Rect _lastSelectionVirtualPx;
        private bool _isAdjustingSize;
        private Windows.Foundation.Size _cachedDesiredLogicalSize;
        private bool _desiredSizeDirty = true;
        private bool _lastShowToggle = true;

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

        public ScreenshotSelectionBadgeWindow(DisplayMonitorTopology topology)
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

            _sizeText = new TextBlock
            {
                Text = "0 × 0",
                FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                MinWidth = 84,
                TextAlignment = Windows.UI.Xaml.TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            _separator = new Border
            {
                Width = 1,
                Height = 18,
                VerticalAlignment = VerticalAlignment.Center,
                Background = ResolveThemeBrush("DividerStrokeColorDefaultBrush", Windows.UI.Color.FromArgb(90, 160, 160, 160))
            };

            _hdrButton = CreateModeButton("HDR", "预览 HDR 原始画面");
            _hdrButton.Click += (s, e) => SetPreviewSdrLayerInternal(false, raiseEvent: true);

            _sdrButton = CreateModeButton("SDR", "预览 Ultra HDR SDR 层");
            _sdrButton.Click += (s, e) => SetPreviewSdrLayerInternal(true, raiseEvent: true);

            var toggleStack = new StackPanel
            {
                Orientation = Windows.UI.Xaml.Controls.Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };
            toggleStack.Children.Add(_hdrButton);
            toggleStack.Children.Add(_sdrButton);

            _toggleContainer = new Border
            {
                Padding = new Thickness(2),
                CornerRadius = new CornerRadius(6),
                Background = ResolveThemeBrush("SubtleFillColorSecondaryBrush", Windows.UI.Color.FromArgb(40, 128, 128, 128)),
                Child = toggleStack,
                VerticalAlignment = VerticalAlignment.Center
            };

            var panel = new StackPanel
            {
                Orientation = Windows.UI.Xaml.Controls.Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            panel.Children.Add(_sizeText);
            panel.Children.Add(_separator);
            panel.Children.Add(_toggleContainer);

            bool dark = IsAppDarkMode();
            _rootBorder = new Border
            {
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Top,
                Padding = new Thickness(10, 4, 6, 4),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = ResolveThemeBrush("SurfaceStrokeColorFlyoutBrush", dark ? Windows.UI.Color.FromArgb(90, 255, 255, 255) : Windows.UI.Color.FromArgb(60, 0, 0, 0)),
                Background = new SolidColorBrush(Colors.Transparent),
                Child = panel
            };
            _rootBorder.SizeChanged += (s, e) =>
            {
                if (e.NewSize.Width > 10 && e.NewSize.Height > 10)
                {
                    _cachedDesiredLogicalSize = e.NewSize;
                    _desiredSizeDirty = false;
                    if (_hasSelection)
                    {
                        ApplyPositionForSelection(_lastSelectionVirtualPx);
                    }
                }
            };

            var keepArrow = new PointerEventHandler((s, e) =>
            {
                PointerHovered?.Invoke(this, EventArgs.Empty);
                ResetCursorToArrow();
            });
            _rootBorder.AddHandler(UIElement.PointerEnteredEvent, keepArrow, true);
            _rootBorder.AddHandler(UIElement.PointerMovedEvent, keepArrow, true);

            _backdropHost = new Border { IsHitTestVisible = false };
            _rootContainerGrid = new Grid
            {
                HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Top
            };
            _rootContainerGrid.Children.Add(_backdropHost);
            _rootContainerGrid.Children.Add(_rootBorder);

            _roundedAcrylic = new CompositionRoundedAcrylicHelper(_backdropHost, _rootBorder, cornerRadius: 8f, blurAmount: 30f);
            _roundedAcrylic.Attach();

            UpdateToggleVisuals();

            Content = _rootContainerGrid;
            ClientSize = new Size(320, 48);
        }

        private static Windows.UI.Xaml.Controls.Button CreateModeButton(string label, string tooltip)
        {
            var btn = new Windows.UI.Xaml.Controls.Button
            {
                Content = label,
                FontSize = 12,
                Padding = new Thickness(8, 3, 8, 3),
                MinWidth = 0,
                MinHeight = 24,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(btn, tooltip);
            return btn;
        }

        private static Windows.UI.Xaml.Media.Brush ResolveThemeBrush(string key, Windows.UI.Color fallback)
        {
            try
            {
                if (Windows.UI.Xaml.Application.Current?.Resources != null &&
                    Windows.UI.Xaml.Application.Current.Resources.TryGetValue(key, out object obj) &&
                    obj is Windows.UI.Xaml.Media.Brush b)
                {
                    return b;
                }
            }
            catch { }
            return new SolidColorBrush(fallback);
        }

        private void UpdateToggleVisuals()
        {
            var accent = ResolveThemeBrush("SystemControlHighlightAccentBrush", Windows.UI.Color.FromArgb(255, 0, 120, 212));
            var transparent = new SolidColorBrush(Colors.Transparent);
            var activeFg = new SolidColorBrush(Colors.White);
            var inactiveFg = ResolveThemeBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(210, 180, 180, 180));

            _hdrButton.Background = !_previewSdrLayer ? accent : transparent;
            _hdrButton.Foreground = !_previewSdrLayer ? activeFg : inactiveFg;
            _hdrButton.FontWeight = !_previewSdrLayer ? FontWeights.SemiBold : FontWeights.Normal;

            _sdrButton.Background = _previewSdrLayer ? accent : transparent;
            _sdrButton.Foreground = _previewSdrLayer ? activeFg : inactiveFg;
            _sdrButton.FontWeight = _previewSdrLayer ? FontWeights.SemiBold : FontWeights.Normal;
        }

        private void SetPreviewSdrLayerInternal(bool previewSdr, bool raiseEvent)
        {
            if (_previewSdrLayer == previewSdr) return;
            _previewSdrLayer = previewSdr;
            UpdateToggleVisuals();
            if (raiseEvent)
            {
                PreviewSdrLayerChanged?.Invoke(this, previewSdr);
            }
        }

        public void SetPreviewSdrLayer(bool previewSdr)
        {
            SetPreviewSdrLayerInternal(previewSdr, raiseEvent: false);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                // 设为 DWMWCP_DONOTROUND 消除 Windows 11 DWM 强制外围投影与外框，单层边框/圆角/Acrylic 统一由 Composition + XAML _rootBorder 绘制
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

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_hasSelection)
            {
                ApplyPositionForSelection(_lastSelectionVirtualPx);
                _ = _rootBorder.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (!IsDisposed && _hasSelection)
                    {
                        ApplyPositionForSelection(_lastSelectionVirtualPx);
                    }
                });
            }
        }

        private double ResolveScale(MonitorSliceInfo fallbackMonitor)
        {
            try
            {
                var xr = _rootBorder.XamlRoot;
                if (xr != null && xr.RasterizationScale > 0.1)
                    return xr.RasterizationScale;
            }
            catch { }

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

        private Windows.Foundation.Size MeasureDesiredLogicalSize()
        {
            if (_desiredSizeDirty || _cachedDesiredLogicalSize.Width <= 10 || _cachedDesiredLogicalSize.Height <= 10)
            {
                _rootBorder.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                double w = _rootBorder.DesiredSize.Width;
                double h = _rootBorder.DesiredSize.Height;
                if (w > 10 && h > 10)
                {
                    _cachedDesiredLogicalSize = new Windows.Foundation.Size(w, h);
                    _desiredSizeDirty = false;
                }
                else
                {
                    return new Windows.Foundation.Size(w > 10 ? w : 220, h > 10 ? h : 38);
                }
            }
            return _cachedDesiredLogicalSize;
        }

        public void UpdateSelection(Windows.Foundation.Rect selectionVirtualPx, bool showToggle = true)
        {
            _lastSelectionVirtualPx = selectionVirtualPx;
            _hasSelection = true;

            string sizeStr = $"{(int)Math.Round(selectionVirtualPx.Width)} × {(int)Math.Round(selectionVirtualPx.Height)}";
            if (_sizeText.Text != sizeStr)
            {
                _sizeText.Text = sizeStr;
                if (sizeStr.Length > 11)
                {
                    _desiredSizeDirty = true;
                }
            }

            if (_lastShowToggle != showToggle)
            {
                _lastShowToggle = showToggle;
                Visibility vis = showToggle ? Visibility.Visible : Visibility.Collapsed;
                _separator.Visibility = vis;
                _toggleContainer.Visibility = vis;
                _desiredSizeDirty = true;
            }

            if (!Visible)
            {
                if (_topology != null && _topology.Monitors.Count > 0)
                {
                    int selLeft = _topology.VirtualLeft + (int)Math.Round(selectionVirtualPx.Left);
                    int selTop = _topology.VirtualTop + (int)Math.Round(selectionVirtualPx.Top);
                    var anchorMon = _topology.FindMonitorAtScreenPoint(selLeft, selTop) ?? _topology.Monitors[0];
                    int initX = Math.Max(anchorMon.Left + 4, Math.Min(selLeft, anchorMon.Left + anchorMon.Width - Math.Min(220, anchorMon.Width) - 4));
                    int initY = Math.Max(anchorMon.Top + 4, Math.Min(selTop - 48, anchorMon.Top + anchorMon.Height - 48));
                    Location = new Point(initX, initY);
                }
                Show();
            }

            ApplyPositionForSelection(selectionVirtualPx);
        }

        private void ApplyPositionForSelection(Windows.Foundation.Rect selectionVirtualPx)
        {
            if (_isAdjustingSize || IsDisposed || !IsHandleCreated || _topology == null || _topology.Monitors.Count == 0)
                return;

            _isAdjustingSize = true;
            try
            {
                int selLeft = _topology.VirtualLeft + (int)Math.Round(selectionVirtualPx.Left);
                int selTop = _topology.VirtualTop + (int)Math.Round(selectionVirtualPx.Top);
                var anchorMon = _topology.FindMonitorAtScreenPoint(selLeft, selTop) ?? _topology.Monitors[0];

                double scale = ResolveScale(anchorMon);
                var desired = MeasureDesiredLogicalSize();
                int w = Math.Max(80, (int)Math.Ceiling(desired.Width * scale));
                int h = Math.Max(30, (int)Math.Ceiling(desired.Height * scale));
                int margin = Math.Max(6, (int)Math.Round(8 * scale));

                int x = selLeft;
                int y = selTop - h - margin;
                if (y < anchorMon.Top + 4)
                {
                    y = selTop + margin;
                    x = selLeft + margin;
                }
                x = Math.Max(anchorMon.Left + 4, Math.Min(x, anchorMon.Left + anchorMon.Width - w - 4));
                y = Math.Max(anchorMon.Top + 4, Math.Min(y, anchorMon.Top + anchorMon.Height - h - 4));

                if (Visible)
                {
                    if (Bounds.X != x || Bounds.Y != y || Bounds.Width != w || Bounds.Height != h)
                    {
                        Win32API.SetWindowPos(
                            Handle,
                            IntPtr.Zero,
                            x, y, w, h,
                            Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE);
                        BoundsUpdated?.Invoke(this, EventArgs.Empty);
                    }
                }
                else
                {
                    Win32API.SetWindowPos(
                        Handle,
                        Win32API.HWND_TOPMOST,
                        x, y, w, h,
                        Win32API.SWP_NOACTIVATE | Win32API.SWP_SHOWWINDOW);
                    BoundsUpdated?.Invoke(this, EventArgs.Empty);
                }
            }
            finally
            {
                _isAdjustingSize = false;
            }
        }

        public void ResetForPreSelection()
        {
            _hasSelection = false;
            SetPreviewSdrLayer(false);
            if (!IsDisposed && Visible)
            {
                Hide();
            }
        }

        public void EnsureTopMostNoActivate()
        {
            if (IsDisposed || !IsHandleCreated || !Visible) return;
            Win32API.SetWindowPos(
                Handle,
                Win32API.HWND_TOPMOST,
                0, 0, 0, 0,
                Win32API.SWP_NOMOVE | Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE | Win32API.SWP_SHOWWINDOW);
        }

        private static void ResetCursorToArrow()
        {
            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null && (cw.PointerCursor == null || cw.PointerCursor.Type != CoreCursorType.Arrow))
                {
                    cw.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0);
                }
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _roundedAcrylic?.Dispose();
                Content = null;
            }
            base.Dispose(disposing);
        }
    }
}

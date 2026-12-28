using MicroWinUI.Settings;
using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;

namespace MicroWinUI.Tray
{
    /// <summary>
    /// 承载 UWP XAML Island SunValley MenuFlyout 的隐形 1×1 托盘右键菜单宿主窗口
    /// </summary>
    public sealed class TrayContextMenuWindow : IslandWindow
    {
        public event EventHandler ScreenshotRequested;
        public event EventHandler PinRequested;
        public event EventHandler OpenEditorRequested;
        public event EventHandler SettingsRequested;
        public event EventHandler RestartAsAdminRequested;
        public event EventHandler ExitRequested;
        public event EventHandler MenuClosed;

        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        private readonly Grid _anchorGrid;
        private readonly MenuFlyout _menuFlyout;
        private readonly MenuFlyoutItem _screenshotItem;
        private readonly MenuFlyoutItem _pinItem;
        private HashSet<IntPtr> _preMenuVisibleHwnds;
        private Screen _lastTargetScreen;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        public TrayContextMenuWindow(bool isAdministrator = false)
        {
            ManageCoreWindowPosition = false;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            ShowIcon = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(1, 1);
            Location = new Point(-32000, -32000);
            Backdrop = SystemBackdrop.None;

            _anchorGrid = new Grid
            {
                Width = 1,
                Height = 1
            };

            _menuFlyout = new MenuFlyout
            {
                ShouldConstrainToRootBounds = false,
                Placement = FlyoutPlacementMode.TopEdgeAlignedLeft
            };

            _screenshotItem = new MenuFlyoutItem
            {
                Text = "截图",
                Icon = new FontIcon { Glyph = "\uE7A8" }
            };
            _screenshotItem.Click += (s, e) => ScreenshotRequested?.Invoke(this, EventArgs.Empty);

            _pinItem = new MenuFlyoutItem
            {
                Text = "贴图",
                Icon = new FontIcon { Glyph = "\uE718" }
            };
            _pinItem.Click += (s, e) => PinRequested?.Invoke(this, EventArgs.Empty);

            var editorItem = new MenuFlyoutItem
            {
                Text = "编辑工具",
                Icon = new FontIcon { Glyph = "\uE70F" }
            };
            editorItem.Click += (s, e) => OpenEditorRequested?.Invoke(this, EventArgs.Empty);

            var exitItem = new MenuFlyoutItem
            {
                Text = "退出",
                Icon = new FontIcon { Glyph = "\uE7E8" }
            };
            exitItem.Click += (s, e) => ExitRequested?.Invoke(this, EventArgs.Empty);

            var settingsItem = new MenuFlyoutItem
            {
                Text = "设置",
                Icon = new FontIcon { Glyph = "\uE713" }
            };
            settingsItem.Click += (s, e) => SettingsRequested?.Invoke(this, EventArgs.Empty);

            _menuFlyout.Items.Add(_screenshotItem);
            _menuFlyout.Items.Add(_pinItem);
            _menuFlyout.Items.Add(editorItem);
            _menuFlyout.Items.Add(new MenuFlyoutSeparator());
            _menuFlyout.Items.Add(settingsItem);
            if (!isAdministrator)
            {
                var restartAdminItem = new MenuFlyoutItem
                {
                    Text = "以管理员身份重启",
                    Icon = new FontIcon { Glyph = "\uEA18" }
                };
                restartAdminItem.Click += (s, e) => RestartAsAdminRequested?.Invoke(this, EventArgs.Empty);
                _menuFlyout.Items.Add(restartAdminItem);
            }
            _menuFlyout.Items.Add(new MenuFlyoutSeparator());
            _menuFlyout.Items.Add(exitItem);
            RefreshHotkeyHints();
            _menuFlyout.Opening += (s, e) =>
            {
                ResetCursorToArrow();
                RefreshHotkeyHints();
                _preMenuVisibleHwnds = CaptureCurrentThreadVisibleWindows();
            };
            _menuFlyout.Opened += (s, e) =>
            {
                ClampOpenMenuPopupToWorkArea();
                _ = _anchorGrid.Dispatcher.RunAsync(CoreDispatcherPriority.Low, ClampOpenMenuPopupToWorkArea);
            };
            _menuFlyout.Closed += (s, e) =>
            {
                _preMenuVisibleHwnds = null;
                if (!IsDisposed && Visible)
                {
                    Hide();
                }
                MenuClosed?.Invoke(this, EventArgs.Empty);
            };

            Content = _anchorGrid;
        }

        private static HashSet<IntPtr> CaptureCurrentThreadVisibleWindows()
        {
            var result = new HashSet<IntPtr>();
            try
            {
                uint tid = Win32API.GetCurrentThreadId();
                Win32API.EnumThreadWndProc callback = (hWnd, lParam) =>
                {
                    if (Win32API.IsWindowVisible(hWnd))
                    {
                        result.Add(hWnd);
                    }
                    return true;
                };
                Win32API.EnumThreadWindows(tid, callback, IntPtr.Zero);
            }
            catch { }
            return result;
        }

        private void ClampOpenMenuPopupToWorkArea()
        {
            if (IsDisposed || _lastTargetScreen == null || _preMenuVisibleHwnds == null)
                return;

            IntPtr popupHwnd = IntPtr.Zero;
            try
            {
                uint tid = Win32API.GetCurrentThreadId();
                Win32API.EnumThreadWndProc callback = (hWnd, lParam) =>
                {
                    if (hWnd != Handle && Win32API.IsWindowVisible(hWnd) && !_preMenuVisibleHwnds.Contains(hWnd))
                    {
                        popupHwnd = hWnd;
                        return false;
                    }
                    return true;
                };
                Win32API.EnumThreadWindows(tid, callback, IntPtr.Zero);
            }
            catch { }

            if (popupHwnd == IntPtr.Zero)
                return;

            if (!Win32API.GetWindowRect(popupHwnd, out var rect))
                return;

            var wa = _lastTargetScreen.WorkingArea;
            int mw = rect.Right - rect.Left;
            int mh = rect.Bottom - rect.Top;
            if (mw <= 0 || mh <= 0)
                return;

            const int pad = 4;
            int minX = wa.Left + pad;
            int maxX = Math.Max(minX, wa.Right - mw - pad);
            int minY = wa.Top + pad;
            int maxY = Math.Max(minY, wa.Bottom - mh - pad);

            int nx = Math.Max(minX, Math.Min(rect.Left, maxX));
            int ny = Math.Max(minY, Math.Min(rect.Top, maxY));

            if (nx != rect.Left || ny != rect.Top)
            {
                Win32API.SetWindowPos(
                    popupHwnd,
                    Win32API.HWND_TOPMOST,
                    nx,
                    ny,
                    0,
                    0,
                    Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        private void RefreshHotkeyHints()
        {
            try
            {
                var settings = AppSettingsStore.Instance.GetSettingsSnapshot();
                _screenshotItem.KeyboardAcceleratorTextOverride = settings?.ScreenshotHotkey?.ToMenuAcceleratorText() ?? string.Empty;
                _pinItem.KeyboardAcceleratorTextOverride = settings?.PinHotkey?.ToMenuAcceleratorText() ?? string.Empty;
            }
            catch
            {
                _screenshotItem.KeyboardAcceleratorTextOverride = string.Empty;
                _pinItem.KeyboardAcceleratorTextOverride = string.Empty;
            }
        }

        private static void ResetCursorToArrow()
        {
            try
            {
                var cw = CoreWindow.GetForCurrentThread();
                if (cw != null && (cw.PointerCursor == null || cw.PointerCursor.Type != CoreCursorType.Arrow))
                {
                    cw.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0);
                }
            }
            catch { }
        }

        public void ShowAtCursor(Point screenCursorPos)
        {
            if (IsDisposed) return;

            var screen = Screen.FromPoint(screenCursorPos);
            _lastTargetScreen = screen;
            var wa = screen.WorkingArea;
            var bounds = screen.Bounds;

            bool preferTop = screenCursorPos.Y > bounds.Top + bounds.Height / 2;
            bool preferRight = screenCursorPos.X > bounds.Left + bounds.Width * 2 / 3;
            if (preferTop)
            {
                _menuFlyout.Placement = preferRight
                    ? FlyoutPlacementMode.TopEdgeAlignedRight
                    : FlyoutPlacementMode.TopEdgeAlignedLeft;
            }
            else
            {
                _menuFlyout.Placement = preferRight
                    ? FlyoutPlacementMode.BottomEdgeAlignedRight
                    : FlyoutPlacementMode.BottomEdgeAlignedLeft;
            }

            // 将 1×1 锚点窗口约束到安全工作区边界，避免任务栏位置触发 Win10 菜单向下越界
            int ax = Math.Max(bounds.Left + 4, Math.Min(screenCursorPos.X, bounds.Right - 4));
            int ay = preferTop
                ? Math.Min(screenCursorPos.Y, wa.Bottom - 2)
                : Math.Max(screenCursorPos.Y, wa.Top + 2);

            ResetCursorToArrow();
            Location = new Point(ax, ay);
            Size = new Size(1, 1);

            if (!Visible)
            {
                Show();
            }

            Win32API.SetWindowPos(
                Handle,
                Win32API.HWND_TOPMOST,
                ax,
                ay,
                1,
                1,
                Win32API.SWP_SHOWWINDOW);

            SetForegroundWindow(Handle);

            void Popup()
            {
                if (IsDisposed) return;
                try
                {
                    if (_menuFlyout.IsOpen)
                    {
                        _menuFlyout.Hide();
                    }
                    RefreshHotkeyHints();
                    // 注意：不传 Point 重载，确保 Windows 10 上严格遵守 _menuFlyout.Placement 弹出方向
                    _menuFlyout.ShowAt(_anchorGrid);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"弹出 XAML Island 托盘菜单失败: {ex.Message}");
                }
            }

            if (_anchorGrid.XamlRoot != null)
            {
                Popup();
            }
            else
            {
                _ = _anchorGrid.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, Popup);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _menuFlyout.Hide(); } catch { }
                Content = null;
            }
            base.Dispose(disposing);
        }
    }
}

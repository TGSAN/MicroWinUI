using MicroWinUICore;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.Foundation;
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
        public event EventHandler OpenEditorRequested;
        public event EventHandler ExitRequested;

        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        private readonly Grid _anchorGrid;
        private readonly MenuFlyout _menuFlyout;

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

        public TrayContextMenuWindow()
        {
            ManageCoreWindowPosition = false;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            ShowIcon = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new System.Drawing.Size(1, 1);
            Location = new System.Drawing.Point(-32000, -32000);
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

            var screenshotItem = new MenuFlyoutItem
            {
                Text = "截图",
                Icon = new FontIcon { Glyph = "\uE7A8" }
            };
            screenshotItem.Click += (s, e) => ScreenshotRequested?.Invoke(this, EventArgs.Empty);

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

            _menuFlyout.Items.Add(screenshotItem);
            _menuFlyout.Items.Add(editorItem);
            _menuFlyout.Items.Add(new MenuFlyoutSeparator());
            _menuFlyout.Items.Add(exitItem);
            _menuFlyout.Opening += (s, e) => ResetCursorToArrow();
            _menuFlyout.Closed += (s, e) =>
            {
                if (!IsDisposed && Visible)
                {
                    Hide();
                }
            };

            Content = _anchorGrid;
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

        private static void ResetCursorToArrow()
        {
            try
            {
                var cw = Windows.UI.Core.CoreWindow.GetForCurrentThread();
                if (cw != null && (cw.PointerCursor == null || cw.PointerCursor.Type != Windows.UI.Core.CoreCursorType.Arrow))
                {
                    cw.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
                }
            }
            catch { }
        }

        public void ShowAtCursor(System.Drawing.Point screenCursorPos)
        {
            if (IsDisposed) return;

            ResetCursorToArrow();
            Location = screenCursorPos;
            Size = new System.Drawing.Size(1, 1);

            if (!Visible)
            {
                Show();
            }

            Win32API.SetWindowPos(
                Handle,
                Win32API.HWND_TOPMOST,
                screenCursorPos.X,
                screenCursorPos.Y,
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
                    _menuFlyout.ShowAt(_anchorGrid, new Windows.Foundation.Point(0, 0));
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
                _ = _anchorGrid.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, Popup);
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

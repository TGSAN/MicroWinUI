using Microsoft.Win32;
using Mile.Xaml;
using Mile.Xaml.Interop;
using System;
using System.Drawing;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Xml.Linq;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace MicroWinUICore
{
    public partial class IslandWindow : Form
    {
        public enum SystemBackdrop
        {
            None,
            Acrylic,
            Mica,
            Tabbed
        }

        UISettings uiSettings = new UISettings();

        WindowsXamlHost xamlHost = new WindowsXamlHost();

        SystemBackdrop _backdrop = SystemBackdrop.None;
        private bool _isSystemBackdropActive = false;
        private bool _appliedFallbackPageBackground = false;

        public SystemBackdrop Backdrop
        {
            get
            {
                return _backdrop;
            }
            set
            {
                _backdrop = value;
                UpdateBackdrop(); // Update backdrop
            }
        }

        ElementTheme _actualTheme = ElementTheme.Light;
        public ElementTheme ActualTheme
        {
            get
            {
                return _actualTheme;
            }
        }

        public bool ManageCoreWindowPosition { get; set; } = true;

        /// <summary>
        /// 将 Win32 前台激活与键盘焦点同步到 XAML Island 的子桥接窗口，确保无边框工具窗内的 TextBox 稳定接收按键与 IME 输入。
        /// </summary>
        public void FocusXamlIsland()
        {
            if (IsDisposed || !IsHandleCreated || !Visible)
                return;

            try
            {
                Win32API.SetForegroundWindow(Handle);
                Activate();

                if (!xamlHost.IsDisposed && xamlHost.IsHandleCreated)
                {
                    xamlHost.Focus();
                    IntPtr childHwnd = Win32API.GetWindow(xamlHost.Handle, Win32API.GW_CHILD);
                    Win32API.SetFocus(childHwnd != IntPtr.Zero ? childHwnd : xamlHost.Handle);
                }
            }
            catch { }
        }

        public UIElement Content
        {
            get
            {
                return xamlHost.Child;
            }
            set
            {
                xamlHost.Child = value;
                if (value != null && ManageCoreWindowPosition)
                {
                    CoreWindow coreWindow = CoreWindow.GetForCurrentThread();
                    _coreWindowWHND = coreWindow != null ? coreWindow.GetInterop().GetWindowHandle() : IntPtr.Zero;
                    UpdateCoreWindowPos();
                }
                else
                {
                    _coreWindowWHND = IntPtr.Zero;
                }

                if (value != null && IsHandleCreated && Backdrop != SystemBackdrop.None && !_isSystemBackdropActive)
                {
                    ApplyFallbackPageBackground();
                }
            }
        }

        private IntPtr _coreWindowWHND = IntPtr.Zero;
        public IntPtr coreWindowHWND
        {
            get
            {
                return _coreWindowWHND;
            }
        }

        public IslandWindow()
        {
            uiSettings.ColorValuesChanged += UiSettings_ColorValuesChanged;
            this.Load += IslandForm_Load;
            this.Activated += IslandWindow_Activated;

            this.Resize += IslandWindow_Resize;
            this.Move += IslandWindow_Move;
            xamlHost.HandleCreated += XamlHost_HandleCreated;
            xamlHost.SizeChanged += XamlHost_SizeChanged;
        }

        private void UiSettings_ColorValuesChanged(UISettings sender, object args)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        UpdateTheme();
                    }
                }));
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    uiSettings.ColorValuesChanged -= UiSettings_ColorValuesChanged;
                }
                catch { }
                try
                {
                    xamlHost.HandleCreated -= XamlHost_HandleCreated;
                    xamlHost.SizeChanged -= XamlHost_SizeChanged;
                    if (!xamlHost.IsDisposed)
                    {
                        xamlHost.Child = null;
                    }
                }
                catch { }
            }
            base.Dispose(disposing);
        }

        private void XamlHost_SizeChanged(object sender, EventArgs e)
        {
            UpdateCoreWindowPos();
        }

        private void XamlHost_HandleCreated(object sender, EventArgs e)
        {
            UpdateCoreWindowPos();
        }

        private void IslandWindow_Move(object sender, EventArgs e)
        {
            UpdateCoreWindowPos();
        }

        private void IslandWindow_Resize(object sender, EventArgs e)
        {
            UpdateCoreWindowPos();
        }

        private static bool HasOpenContentDialog(System.Collections.Generic.IReadOnlyList<Windows.UI.Xaml.Controls.Primitives.Popup> popups)
        {
            if (popups == null) return false;
            for (int i = 0; i < popups.Count; i++)
            {
                if (popups[i]?.Child is Windows.UI.Xaml.Controls.ContentDialog)
                    return true;
            }
            return false;
        }

        private void UpdateCoreWindowPos()
        {
            if (!ManageCoreWindowPosition)
                return;

            if (coreWindowHWND != IntPtr.Zero && xamlHost.Child != null && xamlHost.IsHandleCreated)
            {
                var xamlRoot = xamlHost.Child?.XamlRoot;
                if (xamlRoot != null)
                {
                    var openPopups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
                    if (!HasOpenContentDialog(openPopups))
                    {
                        foreach (var openPopup in openPopups)
                        {
                            openPopup.IsOpen = false;
                        }
                    }
                }

                Rectangle rect = xamlHost.RectangleToScreen(xamlHost.ClientRectangle);
                Win32API.SetWindowPos(
                    coreWindowHWND,
                    Win32API.HWND_TOP,
                    rect.Left,
                    rect.Top,
                    rect.Width,
                    rect.Height,
                    Win32API.SWP_NOZORDER | Win32API.SWP_NOACTIVATE
                );
            }
        }

        private void IslandWindow_Activated(object sender, EventArgs e)
        {
            bool isDarkMode = IsAppDarkMode();
            bool colorPrevalence = IsColorPrevalence();
            if (colorPrevalence)
            {
                // 覆盖颜色
                SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_CAPTION_COLOR, isDarkMode ? 0x00202020 : 0x00F3F3F3, sizeof(int));
            }
            else
            {
                SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_CAPTION_COLOR, 0xFFFFFFFF, sizeof(int));
            }
        }

        private bool IsColorLight(Windows.UI.Color clr)
        {
            return (((5 * clr.G) + (2 * clr.R) + clr.B) > (8 * 128));
        }

        private void IslandForm_Load(object sender, EventArgs e)
        {
            InitializeIsland();
        }

        public void InitializeIsland()
        {
            ExtendFrameIntoClientArea(Handle);
            UpdateTheme();
            UpdateBackdrop();

            SetStyle(ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
            SetStyle(ControlStyles.SupportsTransparentBackColor, true);
            this.AutoScaleDimensions = new SizeF(96F, 96F);
            this.AutoScaleMode = AutoScaleMode.Dpi;
            this.BackColor = Color.Transparent;

            // Add XAML Island
            this.Controls.Add(xamlHost);
            xamlHost.Dock = DockStyle.Fill;
        }

        private void UpdateTheme()
        {
            bool isDarkMode = IsAppDarkMode();
            _actualTheme = isDarkMode ? ElementTheme.Dark : ElementTheme.Light;
            var attribute = Win32API.DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1;
            if (IsWindows10OrGreater(18985))
            {
                attribute = Win32API.DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE;
            }
            SetWindowAttribute(Handle, attribute, isDarkMode ? 1 : 0, sizeof(int));

            if (Backdrop != SystemBackdrop.None && !_isSystemBackdropActive)
            {
                ApplyFallbackPageBackground();
            }
        }

        private void UpdateBackdrop()
        {
            if (!IsHandleCreated || IsDisposed)
                return;

            if (Backdrop == SystemBackdrop.None)
            {
                SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_MICA, 0, sizeof(int));
                SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_SYSTEMBACKDROP_TYPE, (uint)Win32API.DWM_SYSTEMBACKDROP_TYPE.DWMSBT_NONE, sizeof(uint));
                _isSystemBackdropActive = false;
                ClearFallbackPageBackgroundIfNeeded();
                return;
            }

            int hrMica = -1;
            int hrBackdrop = -1;
            if (Backdrop == SystemBackdrop.Mica)
            {
                // Enable Mica (Windows 11)
                if (IsWindows10OrGreater(22000))
                {
                    hrMica = SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_MICA, 1, sizeof(int));
                }
                var type = Win32API.DWM_SYSTEMBACKDROP_TYPE.DWMSBT_MAINWINDOW;
                hrBackdrop = SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_SYSTEMBACKDROP_TYPE, (uint)type, sizeof(uint));
            }
            else
            {
                // Disable Mica
                SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_MICA, 0, sizeof(int));
                if (Backdrop == SystemBackdrop.Acrylic)
                {
                    var type = Win32API.DWM_SYSTEMBACKDROP_TYPE.DWMSBT_TRANSIENTWINDOW;
                    hrBackdrop = SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_SYSTEMBACKDROP_TYPE, (uint)type, sizeof(uint));
                }
                else if (Backdrop == SystemBackdrop.Tabbed)
                {
                    var type = Win32API.DWM_SYSTEMBACKDROP_TYPE.DWMSBT_TABBEDWINDOW;
                    hrBackdrop = SetWindowAttribute(Handle, Win32API.DWMWINDOWATTRIBUTE.DWMWA_SYSTEMBACKDROP_TYPE, (uint)type, sizeof(uint));
                }
            }

            _isSystemBackdropActive = (hrBackdrop == 0) || (Backdrop == SystemBackdrop.Mica && IsWindows10OrGreater(22000) && hrMica == 0);
            if (_isSystemBackdropActive)
            {
                ClearFallbackPageBackgroundIfNeeded();
            }
            else
            {
                // Windows 10 等不支持 DWMWA_SYSTEMBACKDROP_TYPE 的系统回退为主题实色背景，避免黑底或异常透底
                ApplyFallbackPageBackground();
            }
        }

        private void ApplyFallbackPageBackground()
        {
            if (IsDisposed) return;

            bool isDark = IsAppDarkMode();
            Windows.UI.Color fallbackColor = isDark
                ? Windows.UI.Color.FromArgb(255, 32, 32, 32)
                : Windows.UI.Color.FromArgb(255, 243, 243, 243);

            try
            {
                if (xamlHost.Child is Windows.UI.Xaml.Controls.Page page)
                {
                    page.Background = new SolidColorBrush(fallbackColor);
                    _appliedFallbackPageBackground = true;
                }
            }
            catch { }

            try
            {
                BackColor = Color.FromArgb(fallbackColor.R, fallbackColor.G, fallbackColor.B);
            }
            catch { }
        }

        private void ClearFallbackPageBackgroundIfNeeded()
        {
            if (!_appliedFallbackPageBackground) return;
            _appliedFallbackPageBackground = false;
            try
            {
                if (xamlHost.Child is Windows.UI.Xaml.Controls.Page page)
                {
                    page.Background = null;
                }
            }
            catch { }
            try
            {
                BackColor = Color.Transparent;
            }
            catch { }
        }

        private static int ExtendFrameIntoClientArea(IntPtr hWnd)
        {
            var margins = new Win32API.MARGINS(-1);
            var result = Win32API.DwmExtendFrameIntoClientArea(hWnd, margins);
            return result;
        }

        private static int SetWindowAttribute<T>(IntPtr hWnd, Win32API.DWMWINDOWATTRIBUTE attribute, T value, int sizeOf)
        {
            var pinnedValue = GCHandle.Alloc(value, GCHandleType.Pinned);
            var valueAddr = pinnedValue.AddrOfPinnedObject();
            var result = Win32API.DwmSetWindowAttribute(hWnd, (uint)attribute, valueAddr, sizeOf);
            pinnedValue.Free();
            return result;
        }

        private static int SetWindowCompositionAttribute(IntPtr hWnd)
        {
            //int _blurOpacity = 0; /* 0-255 如果为0，颜色不能设置纯黑000000 */
            int _blurOpacity = 32; /* 0-255 如果为0，颜色不能设置纯黑000000 */
            int _blurBackgroundColor = 0xFFFFFF; /* Drak BGR color format */
            // int _blurBackgroundColor = 0xE6E6E6; /* Drak BGR color format */

            var accent = new Win32API.AccentPolicy
            {
                AccentState = Win32API.AccentState.ACCENT_ENABLE_TRANSPARENTGRADIENT,
                GradientColor = (_blurOpacity << 24) | (_blurBackgroundColor & 0xFFFFFF)
            };

            var accentStructSize = Marshal.SizeOf(accent);

            var accentPtr = Marshal.AllocHGlobal(accentStructSize);
            Marshal.StructureToPtr(accent, accentPtr, false);

            var data = new Win32API.WindowCompositionAttributeData
            {
                Attribute = Win32API.WindowCompositionAttribute.WCA_ACCENT_POLICY,
                SizeOfData = accentStructSize,
                Data = accentPtr
            };

            var result = Win32API.SetWindowCompositionAttribute(hWnd, ref data);

            Marshal.FreeHGlobal(accentPtr);

            return result;
        }

        private static int CheckHResult(int result)
        {
            if (Marshal.GetExceptionForHR(result) is { } ex) throw ex;
            return result;
        }

        public bool IsAppDarkMode()
        {
            var foreground = uiSettings.GetColorValue(UIColorType.Foreground);
            bool isDark = IsColorLight(foreground);
            return isDark;
        }

        public bool IsColorPrevalence()
        {
            string registData = "0"; // 默认0，不上色
            try
            {
                RegistryKey reg_HKCU = Registry.CurrentUser;
                RegistryKey reg_ThemesPersonalize = reg_HKCU.OpenSubKey(@"Software\Microsoft\Windows\DWM", false); // false为只读，true为可写入
                registData = reg_ThemesPersonalize.GetValue("ColorPrevalence").ToString();
            }
            catch { }
            return registData == "1";
        }

        private void CloseAllXamlPopups()
        {
            if (IsDisposed || xamlHost.IsDisposed || !xamlHost.IsHandleCreated)
                return;

            try
            {
                xamlHost.Invoke((Action)(() =>
                {
                    var xamlRoot = xamlHost.Child?.XamlRoot;
                    if (xamlRoot != null)
                    {
                        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
                        if (!HasOpenContentDialog(popups))
                        {
                            foreach (var popup in popups)
                            {
                                popup.IsOpen = false;
                            }
                        }
                    }
                }));
            }
            catch { }
        }

        private bool IsPointInXamlIsland(Point screenPoint)
        {
            var clientPoint = xamlHost.PointToClient(screenPoint);
            return xamlHost.ClientRectangle.Contains(clientPoint);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCLBUTTONDOWN = 0x00A1; // 非客户区（标题栏等）鼠标按下
            const int WM_LBUTTONDOWN = 0x0201;   // 客户区鼠标按下
            const int WM_ACTIVATE = 0x0006;
            const int WM_ACTIVATEAPP = 0x001C;

            switch (m.Msg)
            {
                case WM_NCLBUTTONDOWN:
                case WM_LBUTTONDOWN:
                    // 检查点击是否在 XAML Island 控件外部
                    if (!IsPointInXamlIsland(Cursor.Position))
                    {
                        CloseAllXamlPopups();
                    }
                    break;

                case WM_ACTIVATE:
                    // 窗口激活状态改变时也可能需要关闭
                    if ((int)m.WParam == 0) // WA_INACTIVE
                    {
                        CloseAllXamlPopups();
                    }
                    break;
            }

            base.WndProc(ref m);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (Backdrop != SystemBackdrop.None && !_isSystemBackdropActive)
            {
                base.OnPaintBackground(e);
                return;
            }
            // Transparent
        }

        private static bool IsWindows10OrGreater(int build = -1)
        {
            return Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= build;
        }
    }
}

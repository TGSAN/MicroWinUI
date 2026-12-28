using MicroWinUI.Rendering;
using MicroWinUI.Screenshot;
using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Tray
{
    /// <summary>
    /// 应用常驻系统托盘上下文：通过托盘图标 + XAML Island 现代化右键菜单启动跨屏截图、独立编辑工具与退出。
    /// </summary>
    public sealed class TrayApplicationContext : ApplicationContext
    {
        private readonly NotifyIcon _notifyIcon;
        private readonly Icon _trayIcon;
        private readonly TrayContextMenuWindow _menuWindow;
        private readonly Timer _screenshotDelayTimer;
        private readonly Timer _deferredActionTimer;
        private Action _pendingDeferredAction;

        private IslandWindow _editorWindow;
        private MainPage _editorPage;
        private ScreenshotSessionController _screenshotSession;
        private bool _isExiting;

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        public TrayApplicationContext(bool openEditorOnStart = false, string initialImagePath = null)
        {
            _trayIcon = CreateModernTrayIcon();

            _menuWindow = new TrayContextMenuWindow(IsRunningAsAdministrator());
            _menuWindow.ScreenshotRequested += (s, e) => ScheduleScreenshotStart();
            _menuWindow.OpenEditorRequested += (s, e) => ScheduleDeferredAction(() => OpenOrActivateEditor(null));
            _menuWindow.RestartAsAdminRequested += (s, e) => ScheduleDeferredAction(RestartAsAdministrator);
            _menuWindow.ExitRequested += (s, e) => ScheduleDeferredAction(ExitApplication);

            _deferredActionTimer = new Timer { Interval = 60 };
            _deferredActionTimer.Tick += (s, e) =>
            {
                _deferredActionTimer.Stop();
                var act = _pendingDeferredAction;
                _pendingDeferredAction = null;
                act?.Invoke();
            };

            _screenshotDelayTimer = new Timer { Interval = 140 };
            _screenshotDelayTimer.Tick += async (s, e) =>
            {
                _screenshotDelayTimer.Stop();
                await StartScreenshotSessionAsync();
            };

            _notifyIcon = new NotifyIcon
            {
                Icon = _trayIcon,
                Text = "MicroWinUI HDR 截图工具",
                Visible = true
            };
            _notifyIcon.MouseUp += NotifyIcon_MouseUp;
            _notifyIcon.DoubleClick += (s, e) => OpenOrActivateEditor(null);

            if (openEditorOnStart)
            {
                OpenOrActivateEditor(initialImagePath);
            }
        }

        private void NotifyIcon_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                _menuWindow.ShowAtCursor(Cursor.Position);
            }
        }

        private void ScheduleDeferredAction(Action action)
        {
            if (_isExiting || action == null) return;
            _pendingDeferredAction = action;
            _deferredActionTimer.Stop();
            _deferredActionTimer.Start();
        }

        private void ScheduleScreenshotStart()
        {
            if (_isExiting) return;
            if (_screenshotSession != null && _screenshotSession.IsActive) return;
            _screenshotDelayTimer.Stop();
            _screenshotDelayTimer.Start();
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private void RestartAsAdministrator()
        {
            if (_isExiting || IsRunningAsAdministrator()) return;

            string exePath = null;
            try
            {
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
            }
            catch { }

            if (string.IsNullOrEmpty(exePath))
            {
                exePath = Application.ExecutablePath;
            }

            string args = (_editorWindow != null && !_editorWindow.IsDisposed) ? "--editor" : string.Empty;
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };

            try
            {
                using (Process.Start(psi)) { }
                ExitApplication();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // 用户取消 UAC 弹窗：静默保持当前实例运行
            }
            catch (Exception ex)
            {
                string logPath = Program.LogExceptionOnly("RestartAsAdministrator", ex);
                string msg = $"以管理员身份重启失败:\n{ex.Message}";
                if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                MessageBox.Show(msg, "重启失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async Task StartScreenshotSessionAsync()
        {
            if (_isExiting) return;
            if (_screenshotSession != null && _screenshotSession.IsActive) return;

            try
            {
                _screenshotSession = new ScreenshotSessionController();
                _screenshotSession.OpenInEditorRequested += (s, payload) =>
                {
                    try
                    {
                        OpenOrActivateEditor(null);
                        if (_editorPage != null)
                        {
                            _editorPage.LoadSessionFromScreenshot(
                                payload.Doc,
                                payload.Strokes,
                                payload.ZOrders,
                                payload.Annotations);
                        }
                        else
                        {
                            payload.Doc?.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        payload.Doc?.Dispose();
                        string logPath = Program.LogExceptionOnly("OpenInEditorRequested", ex);
                        string msg = $"从截图转到编辑器失败:\n{ex.Message}";
                        if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                        MessageBox.Show(msg, "编辑器错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                };
                _screenshotSession.SessionEnded += (s, e) =>
                {
                    _screenshotSession = null;
                };

                var excludedHwnds = new List<IntPtr>();
                if (_menuWindow != null && !_menuWindow.IsDisposed && _menuWindow.IsHandleCreated)
                {
                    excludedHwnds.Add(_menuWindow.Handle);
                }

                await _screenshotSession.StartAsync(excludedHwnds);
            }
            catch (Exception ex)
            {
                _screenshotSession?.Dispose();
                _screenshotSession = null;
                string logPath = Program.LogExceptionOnly("StartScreenshotSessionAsync", ex);
                string msg = $"启动跨屏 HDR 截图失败:\n{ex.Message}";
                if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                MessageBox.Show(msg, "截图错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public void OpenOrActivateEditor(string initialImagePath)
        {
            if (_isExiting) return;

            if (_editorWindow != null && !_editorWindow.IsDisposed)
            {
                if (_editorWindow.WindowState == FormWindowState.Minimized)
                {
                    _editorWindow.WindowState = FormWindowState.Normal;
                }
                _editorWindow.Show();
                _editorWindow.Activate();
                _editorWindow.BringToFront();

                if (!string.IsNullOrEmpty(initialImagePath))
                {
                    _ = _editorPage?.OpenImageFromPathAsync(initialImagePath);
                }
                return;
            }

            try
            {
                _editorWindow = new IslandWindow();
                _editorPage = new MainPage(_editorWindow, initialImagePath);
                _editorWindow.Content = _editorPage;
                _editorWindow.ClientSize = new Size(1280, 720);
                _editorWindow.Text = "MicroWinUI HDR 图像编辑器";
                _editorWindow.Icon = _trayIcon;
                _editorWindow.ShowIcon = true;
                _editorWindow.FormClosed += (s, e) =>
                {
                    _editorPage = null;
                    _editorWindow = null;
                };
                _editorWindow.Show();
                _editorWindow.Activate();
            }
            catch (Exception ex)
            {
                try { _editorWindow?.Dispose(); } catch { }
                _editorWindow = null;
                _editorPage = null;
                string logPath = Program.LogExceptionOnly("OpenOrActivateEditor", ex);
                string msg = $"打开图像编辑器失败:\n{ex.Message}";
                if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                MessageBox.Show(msg, "编辑器错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ExitApplication()
        {
            if (_isExiting) return;
            _isExiting = true;

            _pendingDeferredAction = null;
            _deferredActionTimer.Stop();
            _deferredActionTimer.Dispose();

            _screenshotDelayTimer.Stop();
            _screenshotDelayTimer.Dispose();

            if (_screenshotSession != null)
            {
                _screenshotSession.EndSession();
                _screenshotSession = null;
            }

            if (_editorWindow != null && !_editorWindow.IsDisposed)
            {
                _editorWindow.Close();
                _editorWindow.Dispose();
                _editorWindow = null;
                _editorPage = null;
            }

            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();

            if (!_menuWindow.IsDisposed)
            {
                _menuWindow.Close();
                _menuWindow.Dispose();
            }

            _trayIcon?.Dispose();
            ExitThread();
        }

        private static Icon CreateModernTrayIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                // 圆角蓝底卡片
                using (var bgBrush = new LinearGradientBrush(new Rectangle(0, 0, 32, 32), Color.FromArgb(0, 145, 255), Color.FromArgb(0, 95, 210), 45f))
                using (var path = CreateRoundedRect(new Rectangle(2, 2, 28, 28), 7))
                {
                    g.FillPath(bgBrush, path);
                }

                // 四角取景框线条
                using (var pen = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(pen, 8, 12, 8, 8); g.DrawLine(pen, 8, 8, 12, 8);
                    g.DrawLine(pen, 20, 8, 24, 8); g.DrawLine(pen, 24, 8, 24, 12);
                    g.DrawLine(pen, 8, 20, 8, 24); g.DrawLine(pen, 8, 24, 12, 24);
                    g.DrawLine(pen, 20, 24, 24, 24); g.DrawLine(pen, 24, 24, 24, 20);
                }

                // 中心亮星/高光圆点寓意 HDR
                using (var dotBrush = new SolidBrush(Color.FromArgb(255, 232, 120)))
                {
                    g.FillEllipse(dotBrush, 13, 13, 6, 6);
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(hIcon).Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private static GraphicsPath CreateRoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}

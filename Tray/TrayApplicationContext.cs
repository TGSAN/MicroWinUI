using MicroWinUI.Pin;
using MicroWinUI.Rendering;
using MicroWinUI.Screenshot;
using MicroWinUI.Settings;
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
        private readonly GlobalHotkeyManager _hotkeyManager;
        private readonly PinWindowManager _pinManager;
        private readonly SingleInstanceManager _singleInstance;
        private readonly Control _uiInvoker;
        private readonly Timer _screenshotDelayTimer;
        private readonly Timer _deferredActionTimer;
        private readonly Timer _idleTrimTimer;
        private readonly Timer _postSessionLohTrimTimer;
        private Action _pendingDeferredAction;

        private TrayContextMenuWindow _menuWindow;
        private IslandWindow _editorWindow;
        private MainPage _editorPage;
        private SettingsWindow _settingsWindow;
        private ScreenshotSessionController _screenshotSession;
        private bool _isExiting;

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        public TrayApplicationContext(
            bool openEditorOnStart = false,
            string initialImagePath = null,
            SingleInstanceManager singleInstance = null)
        {
            _singleInstance = singleInstance;
            _uiInvoker = new Control();
            _uiInvoker.CreateControl();

            _trayIcon = CreateModernTrayIcon();

            _pinManager = new PinWindowManager(_trayIcon);
            _pinManager.OpenInEditorRequested += (s, doc) =>
            {
                try
                {
                    OpenOrActivateEditor(null);
                    if (_editorPage != null)
                    {
                        _editorPage.LoadSessionFromScreenshot(
                            doc,
                            Array.Empty<InkStroke>(),
                            Array.Empty<long>(),
                            Array.Empty<VectorAnnotation>());
                    }
                    else
                    {
                        doc?.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    doc?.Dispose();
                    Program.LogExceptionOnly("PinOpenInEditor", ex);
                }
            };

            _pinManager.AllWindowsClosed += (s, e) => ScheduleIdleMemoryTrim();

            _hotkeyManager = new GlobalHotkeyManager();
            _hotkeyManager.ScreenshotHotkeyPressed += (s, e) => ScheduleScreenshotStart();
            _hotkeyManager.PinHotkeyPressed += (s, e) => { _ = PinFromClipboardSafeAsync(); };
            AppSettingsStore.Instance.SettingsChanged += OnAppSettingsChanged;
            _hotkeyManager.ApplySettings(AppSettingsStore.Instance.GetSettingsSnapshot());

            _deferredActionTimer = new Timer { Interval = 60 };
            _deferredActionTimer.Tick += (s, e) =>
            {
                _deferredActionTimer.Stop();
                var act = _pendingDeferredAction;
                _pendingDeferredAction = null;
                act?.Invoke();
            };

            _screenshotDelayTimer = new Timer { Interval = 35 };
            _screenshotDelayTimer.Tick += async (s, e) =>
            {
                _screenshotDelayTimer.Stop();
                await StartScreenshotSessionAsync();
            };

            _idleTrimTimer = new Timer { Interval = 1500 };
            _idleTrimTimer.Tick += (s, e) =>
            {
                _idleTrimTimer.Stop();
                PerformIdleMemoryTrimIfIdle();
            };

            _postSessionLohTrimTimer = new Timer { Interval = 600 };
            _postSessionLohTrimTimer.Tick += (s, e) =>
            {
                _postSessionLohTrimTimer.Stop();
                if (!_isExiting && !IsCompletelyIdle())
                {
                    IdleMemoryTrimmer.CompactManagedLohOnly();
                }
            };

            _notifyIcon = new NotifyIcon
            {
                Icon = _trayIcon,
                Text = "WinPrintScreen",
                Visible = true
            };
            _notifyIcon.MouseUp += NotifyIcon_MouseUp;
            _notifyIcon.DoubleClick += (s, e) => OpenOrActivateEditor(null);

            if (_singleInstance != null)
            {
                _singleInstance.SecondaryInstanceActivated += OnSecondaryInstanceActivated;
            }

            if (openEditorOnStart)
            {
                OpenOrActivateEditor(initialImagePath);
            }
            else
            {
                ScheduleIdleMemoryTrim();
            }
        }

        private void OnSecondaryInstanceActivated(object sender, string[] args)
        {
            if (_isExiting || _uiInvoker.IsDisposed || !_uiInvoker.IsHandleCreated)
                return;

            try
            {
                _uiInvoker.BeginInvoke((Action)(() => HandleSecondaryInstanceActivated(args)));
            }
            catch { }
        }

        private void HandleSecondaryInstanceActivated(string[] args)
        {
            if (_isExiting) return;

            Program.ParseLaunchArgs(args, out _, out bool openEditor, out string initialPath, out _);
            if (openEditor || !string.IsNullOrEmpty(initialPath))
            {
                OpenOrActivateEditor(initialPath);
                return;
            }

            if (_editorWindow != null && !_editorWindow.IsDisposed)
            {
                OpenOrActivateEditor(null);
                return;
            }

            if (_settingsWindow != null && !_settingsWindow.IsDisposed)
            {
                OpenOrActivateSettings();
                return;
            }

            try
            {
                _notifyIcon.ShowBalloonTip(
                    2500,
                    "WinPtrSc",
                    "程序已在系统托盘中运行，右键托盘图标或使用快捷键即可使用。",
                    ToolTipIcon.Info);
            }
            catch { }
        }

        private TrayContextMenuWindow EnsureMenuWindow()
        {
            if (_menuWindow != null && !_menuWindow.IsDisposed)
                return _menuWindow;

            _menuWindow = new TrayContextMenuWindow(IsRunningAsAdministrator());
            _menuWindow.ScreenshotRequested += (s, e) => ScheduleScreenshotStart(fromMenu: true);
            _menuWindow.PinRequested += (s, e) => ScheduleDeferredAction(() => { _ = PinFromClipboardSafeAsync(); });
            _menuWindow.OpenEditorRequested += (s, e) => ScheduleDeferredAction(() => OpenOrActivateEditor(null));
            _menuWindow.SettingsRequested += (s, e) => ScheduleDeferredAction(OpenOrActivateSettings);
            _menuWindow.RestartAsAdminRequested += (s, e) => ScheduleDeferredAction(RestartAsAdministrator);
            _menuWindow.ExitRequested += (s, e) => ScheduleDeferredAction(ExitApplication);
            _menuWindow.MenuClosed += (s, e) => ScheduleIdleMemoryTrim();
            return _menuWindow;
        }

        private bool IsCompletelyIdle()
        {
            return !_isExiting &&
                   !_screenshotDelayTimer.Enabled &&
                   !_deferredActionTimer.Enabled &&
                   (_screenshotSession == null || !_screenshotSession.IsActive) &&
                   (_editorWindow == null || _editorWindow.IsDisposed) &&
                   (_settingsWindow == null || _settingsWindow.IsDisposed) &&
                   (_pinManager == null || _pinManager.ActiveCount == 0) &&
                   (_menuWindow == null || _menuWindow.IsDisposed || !_menuWindow.Visible);
        }

        private void ScheduleIdleMemoryTrim()
        {
            if (_isExiting) return;
            _idleTrimTimer.Stop();
            _idleTrimTimer.Start();
        }

        private void PerformIdleMemoryTrimIfIdle()
        {
            if (!IsCompletelyIdle())
                return;

            // 纯待机时释放隐藏的托盘右键菜单 XAML Island 窗体（下次右键按需秒建）
            if (_menuWindow != null && !_menuWindow.IsDisposed && !_menuWindow.Visible)
            {
                var menuToDispose = _menuWindow;
                _menuWindow = null;
                try
                {
                    menuToDispose.Close();
                    if (!menuToDispose.IsDisposed)
                    {
                        menuToDispose.Dispose();
                    }
                }
                catch { }
            }

            IdleMemoryTrimmer.TrimForIdle();
        }

        private void NotifyIcon_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                _idleTrimTimer.Stop();
                EnsureMenuWindow().ShowAtCursor(Cursor.Position);
            }
        }

        private void ScheduleDeferredAction(Action action)
        {
            if (_isExiting || action == null) return;
            _pendingDeferredAction = action;
            _deferredActionTimer.Stop();
            _deferredActionTimer.Start();
        }

        private void ScheduleScreenshotStart(bool fromMenu = false)
        {
            if (_isExiting) return;
            if (_screenshotSession != null && _screenshotSession.IsActive) return;

            bool menuVisible = _menuWindow != null && !_menuWindow.IsDisposed && _menuWindow.Visible;
            if (!fromMenu && !menuVisible)
            {
                // 全局快捷键触发且无可见菜单时 0ms 直接启动截图
                _screenshotDelayTimer.Stop();
                _ = StartScreenshotSessionAsync();
                return;
            }

            if (menuVisible)
            {
                try { _menuWindow.Hide(); } catch { }
            }
            _screenshotDelayTimer.Stop();
            _screenshotDelayTimer.Start();
        }

        private void OnAppSettingsChanged(object sender, EventArgs e)
        {
            if (_isExiting) return;
            _hotkeyManager?.ApplySettings(AppSettingsStore.Instance.GetSettingsSnapshot());
        }

        public void OpenOrActivateSettings()
        {
            if (_isExiting) return;

            if (_settingsWindow != null && !_settingsWindow.IsDisposed)
            {
                if (_settingsWindow.WindowState == FormWindowState.Minimized)
                {
                    _settingsWindow.WindowState = FormWindowState.Normal;
                }
                _settingsWindow.Show();
                _settingsWindow.Activate();
                _settingsWindow.BringToFront();
                return;
            }

            try
            {
                _settingsWindow = new SettingsWindow(_hotkeyManager, _trayIcon);
                _settingsWindow.FormClosed += (s, e) =>
                {
                    var closedWin = _settingsWindow;
                    _settingsWindow = null;
                    if (closedWin != null && !closedWin.IsDisposed)
                    {
                        try { closedWin.Dispose(); } catch { }
                    }
                    ScheduleIdleMemoryTrim();
                };
                _settingsWindow.Show();
                _settingsWindow.Activate();
            }
            catch (Exception ex)
            {
                try { _settingsWindow?.Dispose(); } catch { }
                _settingsWindow = null;
                string logPath = Program.LogExceptionOnly("OpenOrActivateSettings", ex);
                string msg = $"打开设置窗口失败:\n{ex.Message}";
                if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                MessageBox.Show(msg, "设置错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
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

            string args = (_editorWindow != null && !_editorWindow.IsDisposed)
                ? "--wait-restart --editor"
                : "--wait-restart";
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
                // 提前主动交出单例锁与命名管道，确保提权新进程顺利接棒
                _singleInstance?.ReleaseLock();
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

        private async Task PinFromClipboardSafeAsync()
        {
            if (_isExiting) return;
            try
            {
                bool pinned = await _pinManager.PinFromClipboardAsync();
                if (!pinned)
                {
                    System.Diagnostics.Debug.WriteLine("剪贴板中未检测到可贴图的图像、色号或文本。");
                }
            }
            catch (Exception ex)
            {
                string logPath = Program.LogExceptionOnly("PinFromClipboardSafeAsync", ex);
                string msg = $"从剪贴板创建贴图失败:\n{ex.Message}";
                if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                MessageBox.Show(msg, "贴图错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
                _screenshotSession.PinToScreenRequested += (s, payload) =>
                {
                    try
                    {
                        _pinManager.PinImageDocument(payload.Doc, payload.ScreenBounds);
                    }
                    catch (Exception ex)
                    {
                        payload.Doc?.Dispose();
                        string logPath = Program.LogExceptionOnly("PinToScreenRequested", ex);
                        string msg = $"创建屏幕贴图失败:\n{ex.Message}";
                        if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                        MessageBox.Show(msg, "贴图错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                };
                _screenshotSession.SessionEnded += (s, e) =>
                {
                    _screenshotSession = null;
                    if (IsCompletelyIdle())
                    {
                        ScheduleIdleMemoryTrim();
                    }
                    else
                    {
                        // 截图转贴图/编辑器时仅回收刚刚结束的会话遗留的废弃 LOH 大数组，不影响活跃 GPU 渲染
                        _postSessionLohTrimTimer.Stop();
                        _postSessionLohTrimTimer.Start();
                    }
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
                _editorWindow.Text = "HDR Image Editor - WinPrintScreen";
                _editorWindow.Icon = _trayIcon;
                _editorWindow.ShowIcon = true;
                _editorWindow.FormClosed += (s, e) =>
                {
                    var closedWin = _editorWindow;
                    _editorPage = null;
                    _editorWindow = null;
                    if (closedWin != null && !closedWin.IsDisposed)
                    {
                        try { closedWin.Content = null; } catch { }
                        try { closedWin.Dispose(); } catch { }
                    }
                    ScheduleIdleMemoryTrim();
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

            _idleTrimTimer.Stop();
            _idleTrimTimer.Dispose();

            _postSessionLohTrimTimer.Stop();
            _postSessionLohTrimTimer.Dispose();

            var screenshotSession = _screenshotSession;
            _screenshotSession = null;
            screenshotSession?.EndSession();

            var settingsWindow = _settingsWindow;
            _settingsWindow = null;
            if (settingsWindow != null && !settingsWindow.IsDisposed)
            {
                settingsWindow.Close();
                if (!settingsWindow.IsDisposed)
                {
                    settingsWindow.Dispose();
                }
            }

            AppSettingsStore.Instance.SettingsChanged -= OnAppSettingsChanged;
            _hotkeyManager?.Dispose();
            _pinManager?.Dispose();

            var editorWindow = _editorWindow;
            _editorWindow = null;
            _editorPage = null;
            if (editorWindow != null && !editorWindow.IsDisposed)
            {
                editorWindow.Close();
                if (!editorWindow.IsDisposed)
                {
                    editorWindow.Dispose();
                }
            }

            if (_singleInstance != null)
            {
                _singleInstance.SecondaryInstanceActivated -= OnSecondaryInstanceActivated;
                _singleInstance.ReleaseLock();
            }

            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();

            var menuWindow = _menuWindow;
            if (menuWindow != null && !menuWindow.IsDisposed)
            {
                menuWindow.Close();
                if (!menuWindow.IsDisposed)
                {
                    menuWindow.Dispose();
                }
            }

            _trayIcon?.Dispose();
            try { _uiInvoker?.Dispose(); } catch { }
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

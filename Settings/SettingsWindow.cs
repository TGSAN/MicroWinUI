using MicroWinUICore;
using System;
using System.Drawing;
using System.Windows.Forms;

namespace MicroWinUI.Settings
{
    /// <summary>
    /// Fluent Design 2（Windows 11 Mica 材质，Win10 自动实色回退）设置窗口宿主
    /// </summary>
    public sealed class SettingsWindow : IslandWindow
    {
        private readonly SettingsPage _page;

        public SettingsWindow(GlobalHotkeyManager hotkeyManager, Icon appIcon = null)
        {
            Text = "WinPrintScreen Settings";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(920, 640);
            MinimumSize = new Size(720, 500);
            Backdrop = SystemBackdrop.Mica;

            if (appIcon != null)
            {
                Icon = appIcon;
                ShowIcon = true;
            }

            _page = new SettingsPage(hotkeyManager);
            Content = _page;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try
            {
                _page?.CancelCaptureIfActive();
            }
            catch { }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _page?.CancelCaptureIfActive(); } catch { }
                Content = null;
            }
            base.Dispose(disposing);
        }
    }
}

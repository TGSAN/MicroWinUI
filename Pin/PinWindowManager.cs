using Microsoft.Graphics.Canvas;
using MicroWinUI.Capture;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MicroWinUI.Pin
{
    /// <summary>
    /// 全局贴图窗口管理器（负责多张贴图生命周期、错位防重叠定位与一键销毁）
    /// </summary>
    public sealed class PinWindowManager : IDisposable
    {
        public event EventHandler<LoadedImageDocument> OpenInEditorRequested;
        public event EventHandler AllWindowsClosed;

        private readonly List<PinWindow> _windows = new List<PinWindow>();
        private readonly Icon _appIcon;
        private int _cascadeIndex = 0;

        public PinWindowManager(Icon appIcon = null)
        {
            _appIcon = appIcon;
        }

        public int ActiveCount => _windows.Count;

        public async Task<bool> PinFromClipboardAsync()
        {
            CanvasDevice device = Win2DImageRenderer.GetOrCreateSharedDevice();
            var payload = await PinClipboardResolver.TryResolveFromClipboardAsync(device);
            if (payload == null)
            {
                return false;
            }

            var pt = Cursor.Position;
            int offset = (_cascadeIndex % 6) * 20;
            _cascadeIndex++;
            var centerPt = new Point(pt.X + offset, pt.Y + offset);
            CreateAndShowWindow(payload, device, preferredBoundsPx: null, preferredCenterScreenPt: centerPt);
            return true;
        }

        public void PinImageDocument(LoadedImageDocument doc, Rectangle screenBoundsPx)
        {
            if (doc == null) return;
            CanvasDevice device = Win2DImageRenderer.GetOrCreateSharedDevice();
            var payload = PinPayload.FromImage(doc);
            CreateAndShowWindow(payload, device, preferredBoundsPx: screenBoundsPx, preferredCenterScreenPt: null);
        }

        private void CreateAndShowWindow(
            PinPayload payload,
            CanvasDevice device,
            Rectangle? preferredBoundsPx,
            Point? preferredCenterScreenPt)
        {
            var topo = DisplayMonitorTopology.CaptureCurrent();
            var win = new PinWindow(payload, device, topo, preferredBoundsPx, preferredCenterScreenPt);
            if (_appIcon != null)
            {
                win.Icon = _appIcon;
            }
            win.OpenInEditorRequested += (s, doc) => OpenInEditorRequested?.Invoke(this, doc);
            win.DestroyAllRequested += (s, e) => CloseAll();
            win.FormClosed += (s, e) =>
            {
                _windows.Remove(win);
                if (!win.IsDisposed) win.Dispose();
                if (_windows.Count == 0)
                {
                    AllWindowsClosed?.Invoke(this, EventArgs.Empty);
                }
            };

            _windows.Add(win);
            win.Show();
            win.Activate();
        }

        public void CloseAll()
        {
            var snapshot = new List<PinWindow>(_windows);
            _windows.Clear();
            foreach (var win in snapshot)
            {
                try
                {
                    if (!win.IsDisposed)
                    {
                        win.Close();
                        if (!win.IsDisposed) win.Dispose();
                    }
                }
                catch { }
            }
            if (snapshot.Count > 0)
            {
                AllWindowsClosed?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Dispose()
        {
            CloseAll();
        }
    }
}

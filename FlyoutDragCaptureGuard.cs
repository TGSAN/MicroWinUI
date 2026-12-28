using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.Windows.Forms;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace MicroWinUI
{
    /// <summary>
    /// 解决 XAML Island 中 Flyout 内拖动控件（Slider / ColorPicker / InkToolbar 滑块等）
    /// 移出 Flyout 边界后松开鼠标，因 HWND 跨边界丢失 WM_LBUTTONUP 导致的“始终处于拖动状态”问题。
    /// 平时零轮询开销，仅在 Flyout 内按下左键时启动轻量 30ms 守护定时器，松开即停。
    /// </summary>
    public sealed class FlyoutDragCaptureGuard : IMessageFilter, IDisposable
    {
        private const int WM_NCLBUTTONUP = 0x00A2;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_POINTERUP = 0x0247;

        private readonly FrameworkElement _hostElement;
        private readonly HashSet<UIElement> _hookedPopupChildren = new HashSet<UIElement>();
        private readonly DispatcherTimer _releaseWatchTimer;
        private bool _isAttached;
        private bool _isDisposed;
        private bool _sawButtonReleasedTick;

        public FlyoutDragCaptureGuard(FrameworkElement hostElement)
        {
            _hostElement = hostElement ?? throw new ArgumentNullException(nameof(hostElement));
            _releaseWatchTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(30)
            };
            _releaseWatchTimer.Tick += ReleaseWatchTimer_Tick;
        }

        public void Attach()
        {
            if (_isDisposed || _isAttached) return;
            _isAttached = true;
            System.Windows.Forms.Application.AddMessageFilter(this);
        }

        public void NotifyPopupTreeActive()
        {
            if (_isDisposed) return;
            try
            {
                var xr = _hostElement.XamlRoot;
                if (xr == null) return;
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xr);
                if (popups == null || popups.Count == 0) return;

                for (int i = 0; i < popups.Count; i++)
                {
                    var child = popups[i]?.Child;
                    if (child != null && _hookedPopupChildren.Add(child))
                    {
                        child.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PopupChild_PointerPressed), true);
                        child.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(PopupChild_PointerReleased), true);
                    }
                }
            }
            catch { }
        }

        private void PopupChild_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_isDisposed) return;
            try
            {
                var pt = e.GetCurrentPoint(null);
                if (pt.Properties.IsLeftButtonPressed)
                {
                    _sawButtonReleasedTick = false;
                    if (!_releaseWatchTimer.IsEnabled)
                    {
                        _releaseWatchTimer.Start();
                    }
                }
            }
            catch { }
        }

        private void PopupChild_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isDisposed) return;
            _sawButtonReleasedTick = false;
            _releaseWatchTimer.Stop();
        }

        private void ReleaseWatchTimer_Tick(object sender, object e)
        {
            if (_isDisposed)
            {
                _releaseWatchTimer.Stop();
                return;
            }

            if (!HasOpenPopups())
            {
                _sawButtonReleasedTick = false;
                _releaseWatchTimer.Stop();
                return;
            }

            bool isLeftDown = (Win32API.GetAsyncKeyState(Win32API.VK_LBUTTON) & 0x8000) != 0;
            if (isLeftDown)
            {
                _sawButtonReleasedTick = false;
                return;
            }

            // 物理左键已松开：延迟 1 拍让正常 PointerReleased 先执行，若仍残留捕获或 Thumb.IsDragging 则强制释放
            if (!_sawButtonReleasedTick)
            {
                _sawButtonReleasedTick = true;
                return;
            }

            _sawButtonReleasedTick = false;
            _releaseWatchTimer.Stop();
            ReleaseStuckDragsInOpenPopups();
        }

        public bool PreFilterMessage(ref Message m)
        {
            if (_isDisposed) return false;
            if (m.Msg == WM_LBUTTONUP || m.Msg == WM_NCLBUTTONUP || m.Msg == WM_POINTERUP)
            {
                if (HasOpenPopups())
                {
                    _ = _hostElement.Dispatcher.RunAsync(CoreDispatcherPriority.High, () =>
                    {
                        if (_isDisposed) return;
                        if ((Win32API.GetAsyncKeyState(Win32API.VK_LBUTTON) & 0x8000) == 0)
                        {
                            _sawButtonReleasedTick = false;
                            _releaseWatchTimer.Stop();
                            ReleaseStuckDragsInOpenPopups();
                        }
                    });
                }
            }
            return false;
        }

        private bool HasOpenPopups()
        {
            try
            {
                var xr = _hostElement.XamlRoot;
                if (xr == null) return false;
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xr);
                return popups != null && popups.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        public void ReleaseStuckDragsInOpenPopups()
        {
            if (_isDisposed) return;
            bool releasedAny = false;
            try
            {
                var xr = _hostElement.XamlRoot;
                if (xr == null) return;
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xr);
                if (popups == null || popups.Count == 0) return;

                for (int i = 0; i < popups.Count; i++)
                {
                    var child = popups[i]?.Child;
                    if (child != null)
                    {
                        if (ReleaseStuckSubtree(child))
                            releasedAny = true;
                    }
                }
            }
            catch { }

            if (releasedAny)
            {
                try { Win32API.ReleaseCapture(); } catch { }
            }
        }

        private static bool ReleaseStuckSubtree(DependencyObject root)
        {
            if (root == null) return false;
            bool releasedAny = false;

            if (root is Thumb thumb)
            {
                try
                {
                    if (thumb.IsDragging)
                    {
                        thumb.CancelDrag();
                        releasedAny = true;
                    }
                }
                catch { }
            }

            if (root is UIElement elem)
            {
                try
                {
                    if (elem.PointerCaptures != null && elem.PointerCaptures.Count > 0)
                    {
                        elem.ReleasePointerCaptures();
                        releasedAny = true;
                    }
                }
                catch { }
            }

            int count = 0;
            try { count = VisualTreeHelper.GetChildrenCount(root); } catch { }
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = null;
                try { child = VisualTreeHelper.GetChild(root, i); } catch { }
                if (child != null && ReleaseStuckSubtree(child))
                {
                    releasedAny = true;
                }
            }

            return releasedAny;
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _releaseWatchTimer.Stop();
            _hookedPopupChildren.Clear();
            if (_isAttached)
            {
                _isAttached = false;
                try { System.Windows.Forms.Application.RemoveMessageFilter(this); } catch { }
            }
        }
    }
}

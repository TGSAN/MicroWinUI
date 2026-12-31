using Microsoft.Graphics.Canvas;
using MicroWinUI.Capture;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using MicroWinUI.Settings;
using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace MicroWinUI.Screenshot
{
    /// <summary>
    /// 真无缝跨屏截图与编辑会话控制器：
    /// 单张全屏 FP16 WGC 大图 -> 每屏独立 HDR/SDR 切片窗口 -> 全局统一物理像素坐标系编辑（选区/笔迹/荧光笔/矢量/WYSIWYG文字/取色/撤销）
    /// </summary>
    public sealed class ScreenshotSessionController : IDisposable
    {
        public event EventHandler SessionEnded;
        public event EventHandler<(LoadedImageDocument Doc, List<InkStroke> Strokes, List<long> ZOrders, List<VectorAnnotation> Annotations)> OpenInEditorRequested;
        public event EventHandler<(LoadedImageDocument Doc, System.Drawing.Rectangle ScreenBounds)> PinToScreenRequested;

        private enum DragMode
        {
            None,
            SelectingRegion,
            MovingSelection,
            ResizingSelection,
            CreatingVector,
            MovingVector,
            ResizingVector,
            AdjustingRectCorner,
            AdjustingArrowPoint,
            ResizingTextFont,
            DrawingLiveInk,
            Erasing
        }

        private readonly CanvasDevice _device;
        private readonly ToolSettingsModel _toolSettings = new ToolSettingsModel();
        private readonly EditorDocumentSession _session = new EditorDocumentSession(50);
        private readonly List<ScreenshotScreenWindow> _screenWindows = new List<ScreenshotScreenWindow>();
        private readonly ShortcutKeyDeduplicator _shortcutDedup = new ShortcutKeyDeduplicator();

        private CapturedVirtualDesktop _captured;
        private ScreenshotToolbarWindow _toolbarWindow;
        private ScreenshotSelectionBadgeWindow _selectionBadgeWindow;
        private ScreenshotScreenWindow _activeColorPickerScreenWindow;
        private readonly List<System.Drawing.Rectangle> _colorPickerAvoidRectsBuf = new List<System.Drawing.Rectangle>(3);
        private ColorDetailWindow _colorDetailWindow;
        private ScreenshotKeyFilter _keyFilter;
        private bool _previewSdrLayer = false;
        private static readonly ImageColorInfo FullCaptureColorInfo = new ImageColorInfo
        {
            Kind = ColorEncodingKind.ScRgbLinear,
            LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
            IsHdr = true
        };
        private readonly float[] _magnifierLinearReuseBuf = new float[ColorSampler.MagnifierCols * ColorSampler.MagnifierRows * 4];

        private ScreenshotToolMode _activeTool = ScreenshotToolMode.Select;
        private bool _hasSelection = false;
        private Rect _selectionVirtualPx = new Rect(0, 0, 0, 0);
        private WindowSnapSnapshot _windowSnapshot;
        private bool _hasHoverSnapTarget = false;
        private Rect _hoverSnapRectVirtualPx = new Rect(0, 0, 0, 0);
        private Rect _hoverSnapDisplayRectVirtualPx = new Rect(0, 0, 0, 0);
        private bool _isHoverSnapAnimating = false;
        private long _hoverSnapLastTick = 0;
        private const double HoverSnapAnimTauSeconds = 0.035;
        private Rect _lastHoverPrimaryRect = new Rect(0, 0, 0, 0);
        private int _hoverCandidateIndex = 0;
        private bool _hasPendingSnapClick = false;
        private bool _isDraggingNewSelection = false;
        private Rect _pendingSnapRectVirtualPx = new Rect(0, 0, 0, 0);
        private List<SnapGuideLine> _activeSnapGuides = null;

        private VectorAnnotation _selectedAnnotation = null;
        private VectorAnnotation _hoveredTextAnnotation = null;
        private VectorAnnotation _editingTextAnnotation = null;
        private ScreenshotScreenWindow _activeImeWindow = null;
        private bool _ignoreNextImeLostFocus = false;
        private bool _isImeFocused = false;
        private int _textSelStart = 0;
        private int _textSelLength = 0;
        private bool _textCaretVisible = true;
        private DispatcherTimer _caretTimer;

        private DragMode _dragMode = DragMode.None;
        private Point _dragStartVirtualPx;
        private Rect _dragOrigSelection;
        private int _selectionHandleMask = 0; // bit0=L, bit1=T, bit2=R, bit3=B
        private bool _hasResizingSelectionMoved = false;
        private VectorAnnotation _dragTargetVector = null;
        private double _dragOrigX, _dragOrigY, _dragOrigW, _dragOrigH;
        private double _dragOrigStartX, _dragOrigStartY, _dragOrigEndX, _dragOrigEndY, _dragOrigMidX, _dragOrigMidY;
        private bool _dragOrigHasCustomMid;
        private float _dragOrigFontSize;
        private float _dragOrigCornerRatio;
        private double _dragResizePointerOffsetX, _dragResizePointerOffsetY;
        private bool _hasPendingTextResize = false;
        private Point _pendingTextResizeVirtualPx;
        private string _dragBadgeText = null;
        private Point _dragBadgeVirtualPx;
        private int _cornerArcIndex = -1; // 0=TL, 1=TR, 2=BR, 3=BL
        private int _vectorHandleIndex = 0; // 0..7 for box, 0/1/2 for arrow start/mid/end

        private readonly List<InkPoint> _liveInkPoints = new List<InkPoint>();
        private InkDrawingAttributes _liveInkAttrs = null;
        private Point _lastEraseVirtualPx;
        private bool _eraserDidModify = false;

        private SampledPixelInfo _lastSampledPixel = null;
        private bool _isRenderHooked = false;
        private bool _renderDirty = false;
        private bool _pendingColorPickerUpdate = false;
        private Point _pendingColorPickerVirtualPx;
        private System.Drawing.Point _pendingColorPickerScreenPt;
        private bool _pendingColorPickerShowClickHint = true;
        private bool _pendingSelectionChromeSync = false;
        private bool _isEnding = false;
        private bool _isCompletingCopy = false;
        private bool _isSavingDialogOpen = false;
        private bool _isDisposed = false;
        private bool _hasLastSelectInsidePress = false;
        private long _lastSelectInsidePressTick = 0;
        private Point _lastSelectInsidePressVirtualPx;
        private long _dragStartPressTick = 0;

        public bool IsActive => !_isDisposed && !_isEnding && _captured != null;

        public ScreenshotSessionController(CanvasDevice sharedDevice = null)
        {
            _device = sharedDevice ?? Win2DImageRenderer.GetOrCreateSharedDevice();
            AppSettingsStore.Instance.ApplyStatusTo(_toolSettings);
            _session.UndoHistory.HistoryChanged += (s, e) => UpdateUndoRedoButtons();
        }

        public async Task StartAsync(IReadOnlyCollection<IntPtr> excludedHwnds = null)
        {
            if (_isDisposed) return;

            _captured = await WgcFullScreenCapturer.CaptureAllMonitorsAsync(_device);
            var topo = _captured.Topology;
            _windowSnapshot = WindowSnapSnapshot.CaptureCurrentDesktop(topo, excludedHwnds);

            // 全部屏幕同时创建全屏切片覆盖窗（单屏直接移交所有权零显存拷贝）
            for (int i = 0; i < topo.Monitors.Count; i++)
            {
                var mon = topo.Monitors[i];
                var slice = _captured.DetachOrCreateMonitorSliceBitmap(mon);
                var win = new ScreenshotScreenWindow(this, mon, slice, _device);
                _screenWindows.Add(win);
            }

            // 延迟到拉选区/选定选区后再按需创建 _selectionBadgeWindow 与 _toolbarWindow，大幅缩短截图首帧启动耗时

            // 初始快照
            _session.ResetForDocument(
                null,
                _captured.PixelWidth,
                _captured.PixelHeight,
                "截图初始");
            _session.UndoHistory.Reset(CaptureCurrentSnapshot("截图初始"));

            // 显示所有屏幕覆盖窗
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                _screenWindows[i].ShowFullScreen();
            }

            _caretTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
            _caretTimer.Tick += (s, e) =>
            {
                if (_editingTextAnnotation != null)
                {
                    _textCaretVisible = !_textCaretVisible;
                    RequestRenderAllScreens();
                }
            };

            _keyFilter = new ScreenshotKeyFilter(this);
            System.Windows.Forms.Application.AddMessageFilter(_keyFilter);

            var initCursor = Cursor.Position;
            var initMon = topo.FindMonitorAtScreenPoint(initCursor.X, initCursor.Y);
            if (initMon != null)
            {
                for (int i = 0; i < _screenWindows.Count; i++)
                {
                    if (_screenWindows[i].Monitor.HMonitor == initMon.HMonitor)
                    {
                        _screenWindows[i].FocusXamlIsland();
                        break;
                    }
                }
            }
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                _screenWindows[i].LockZOrderBelowPopups = true;
            }
            UpdateHoverSnapTarget(GetVirtualCursorPx(), resetIndexIfPrimaryChanged: true, animate: false);

            RenderAllScreensNow(syncVBlank: true);
            _captured?.EnsureRawFp16Bytes();
            UpdateColorPickerAt(GetVirtualCursorPx(), Cursor.Position, showDetail: false, showClickForDetailHint: false);
            _captured?.ReleaseFullGpuBitmapIfCpuCached();
        }

        private EditorStateSnapshot CaptureCurrentSnapshot(string actionName)
        {
            return new EditorStateSnapshot(
                pixels: null,
                inkLogicalWidth: _captured.PixelWidth,
                inkLogicalHeight: _captured.PixelHeight,
                strokes: _session.DryStrokeContainer.GetStrokes(),
                annotations: _session.VectorAnnotations,
                sdrLayerSettings: null,
                actionName: actionName,
                strokeZOrders: _session.DryStrokeZOrders);
        }

        private void PushSnapshot(string actionName)
        {
            if (_captured == null) return;
            _session.SyncDryStrokeZOrdersLength();
            _session.UndoHistory.Push(CaptureCurrentSnapshot(actionName));
        }

        private void UpdateUndoRedoButtons()
        {
            _toolbarWindow?.ToolbarPage?.UpdateUndoRedoStates(_session.UndoHistory.CanUndo, _session.UndoHistory.CanRedo);
        }

        private VectorAnnotation GetSelectedAnnotationOfKind(AnnotationKind kind)
        {
            if (kind == AnnotationKind.Text && _editingTextAnnotation != null)
                return _editingTextAnnotation;
            if (_selectedAnnotation != null && _selectedAnnotation.Kind == kind)
                return _selectedAnnotation;
            return null;
        }

        public bool ShouldIgnoreImeLostFocus()
        {
            if (_isEnding || _isSavingDialogOpen || _dragMode == DragMode.ResizingTextFont ||
                _dragMode == DragMode.MovingVector || _ignoreNextImeLostFocus) return true;
            if (_toolbarWindow != null && !_toolbarWindow.IsDisposed)
            {
                if (_toolbarWindow.ToolbarPage.IsFlyoutOpen) return true;
                if (_toolbarWindow.Bounds.Contains(Cursor.Position)) return true;
            }
            if (_selectionBadgeWindow != null && !_selectionBadgeWindow.IsDisposed && _selectionBadgeWindow.Visible &&
                _selectionBadgeWindow.Bounds.Contains(Cursor.Position))
            {
                return true;
            }
            return false;
        }

        private void SwitchTool(ScreenshotToolMode newTool)
        {
            if (_activeTool == ScreenshotToolMode.Text && newTool != ScreenshotToolMode.Text)
            {
                CommitTextEditingIfActive();
            }

            if (newTool != ScreenshotToolMode.ColorPicker)
            {
                HideColorPickerUi();
            }

            _activeTool = newTool;
            _dragMode = DragMode.None;
            _hasLastSelectInsidePress = false;

            if (newTool != ScreenshotToolMode.Select &&
                newTool != ScreenshotToolMode.Rectangle &&
                newTool != ScreenshotToolMode.Ellipse &&
                newTool != ScreenshotToolMode.Arrow &&
                newTool != ScreenshotToolMode.Text)
            {
                _selectedAnnotation = null;
            }
            if (newTool != ScreenshotToolMode.Text)
            {
                _hoveredTextAnnotation = null;
            }

            RequestRenderAllScreens();
            EnsureFloatingWindowsOnTop();
        }

        public void EnsureFloatingWindowsOnTop()
        {
            if (_isSavingDialogOpen || _isEnding || _isDisposed) return;

            // 固定从最顶层到最底层顺序：颜色详情窗 > 工具栏 > 分辨率栏（放大镜内嵌于各屏幕覆盖窗 DirectComposition 树并智能四象限避让浮窗）
            var handles = new List<IntPtr>(3);
            if (_colorDetailWindow != null && !_colorDetailWindow.IsDisposed && _colorDetailWindow.Visible && _colorDetailWindow.IsHandleCreated)
                handles.Add(_colorDetailWindow.Handle);
            if (_toolbarWindow != null && !_toolbarWindow.IsDisposed && _toolbarWindow.Visible && _toolbarWindow.IsHandleCreated)
                handles.Add(_toolbarWindow.Handle);
            if (_selectionBadgeWindow != null && !_selectionBadgeWindow.IsDisposed && _selectionBadgeWindow.Visible && _selectionBadgeWindow.IsHandleCreated)
                handles.Add(_selectionBadgeWindow.Handle);

            if (handles.Count == 0) return;

            if (IsFloatingZOrderValid(handles))
                return;

            const uint swpFlags = Win32API.SWP_NOMOVE | Win32API.SWP_NOSIZE | Win32API.SWP_NOACTIVATE;
            IntPtr hdwp = Win32API.BeginDeferWindowPos(handles.Count);
            if (hdwp != IntPtr.Zero)
            {
                for (int i = 0; i < handles.Count; i++)
                {
                    IntPtr insertAfter = i == 0 ? Win32API.HWND_TOPMOST : handles[i - 1];
                    hdwp = Win32API.DeferWindowPos(hdwp, handles[i], insertAfter, 0, 0, 0, 0, swpFlags);
                    if (hdwp == IntPtr.Zero)
                        break;
                }
                if (hdwp != IntPtr.Zero && Win32API.EndDeferWindowPos(hdwp))
                {
                    return;
                }
            }

            // 原子提交失败时按从顶向下链式回退，避免下层窗口在中间帧翻到上层之上
            for (int i = 0; i < handles.Count; i++)
            {
                IntPtr insertAfter = i == 0 ? Win32API.HWND_TOPMOST : handles[i - 1];
                Win32API.SetWindowPos(handles[i], insertAfter, 0, 0, 0, 0, swpFlags);
            }
        }

        private bool IsFloatingZOrderValid(List<IntPtr> topToBottomHandles)
        {
            var screenHwnds = new HashSet<IntPtr>();
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                var sw = _screenWindows[i];
                if (sw != null && !sw.IsDisposed && sw.Visible && sw.IsHandleCreated)
                {
                    screenHwnds.Add(sw.Handle);
                }
            }

            for (int i = 0; i < topToBottomHandles.Count; i++)
            {
                bool foundAbove = (i == 0);
                IntPtr expectedAbove = i > 0 ? topToBottomHandles[i - 1] : IntPtr.Zero;
                IntPtr cur = Win32API.GetWindow(topToBottomHandles[i], Win32API.GW_HWNDPREV);
                int steps = 0;
                while (cur != IntPtr.Zero && steps++ < 4096)
                {
                    if (screenHwnds.Contains(cur))
                        return false;
                    if (!foundAbove && cur == expectedAbove)
                        foundAbove = true;
                    cur = Win32API.GetWindow(cur, Win32API.GW_HWNDPREV);
                }
                if (!foundAbove)
                    return false;
            }
            return true;
        }

        private bool IsColorPickerOverlayVisible =>
            _activeColorPickerScreenWindow != null &&
            !_activeColorPickerScreenWindow.IsDisposed &&
            _activeColorPickerScreenWindow.IsColorPickerOverlayVisible;

        private ScreenshotScreenWindow FindScreenWindowAtScreenPoint(System.Drawing.Point screenPt)
        {
            var mon = _captured?.Topology?.FindMonitorAtScreenPoint(screenPt.X, screenPt.Y);
            if (mon != null)
            {
                for (int i = 0; i < _screenWindows.Count; i++)
                {
                    var sw = _screenWindows[i];
                    if (sw != null && !sw.IsDisposed && sw.Monitor.HMonitor == mon.HMonitor)
                        return sw;
                }
            }
            if (_activeColorPickerScreenWindow != null && !_activeColorPickerScreenWindow.IsDisposed)
                return _activeColorPickerScreenWindow;
            return _screenWindows.Count > 0 ? _screenWindows[0] : null;
        }

        private IReadOnlyList<System.Drawing.Rectangle> BuildColorPickerAvoidScreenRects()
        {
            _colorPickerAvoidRectsBuf.Clear();
            if (_toolbarWindow != null && !_toolbarWindow.IsDisposed && _toolbarWindow.Visible)
                _colorPickerAvoidRectsBuf.Add(_toolbarWindow.Bounds);
            if (_selectionBadgeWindow != null && !_selectionBadgeWindow.IsDisposed && _selectionBadgeWindow.Visible)
                _colorPickerAvoidRectsBuf.Add(_selectionBadgeWindow.Bounds);
            if (_colorDetailWindow != null && !_colorDetailWindow.IsDisposed && _colorDetailWindow.Visible)
                _colorPickerAvoidRectsBuf.Add(_colorDetailWindow.Bounds);
            return _colorPickerAvoidRectsBuf;
        }

        public void HideColorPickerPopupOnly()
        {
            _pendingColorPickerUpdate = false;
            if (_activeColorPickerScreenWindow != null && !_activeColorPickerScreenWindow.IsDisposed)
            {
                _activeColorPickerScreenWindow.HideColorPickerOverlay();
            }
            _activeColorPickerScreenWindow = null;
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                var sw = _screenWindows[i];
                if (sw != null && !sw.IsDisposed && sw.IsColorPickerOverlayVisible)
                {
                    sw.HideColorPickerOverlay();
                }
            }
        }

        private bool IsPointOverAnyFloatingUi(System.Drawing.Point screenPt)
        {
            if (_toolbarWindow != null && !_toolbarWindow.IsDisposed)
            {
                if (_toolbarWindow.ToolbarPage.IsFlyoutOpen) return true;
                if (_toolbarWindow.Visible && _toolbarWindow.Bounds.Contains(screenPt)) return true;
            }
            if (_selectionBadgeWindow != null && !_selectionBadgeWindow.IsDisposed && _selectionBadgeWindow.Visible &&
                _selectionBadgeWindow.Bounds.Contains(screenPt))
            {
                return true;
            }
            if (_colorDetailWindow != null && !_colorDetailWindow.IsDisposed && _colorDetailWindow.Visible &&
                _colorDetailWindow.Bounds.Contains(screenPt))
            {
                return true;
            }
            return false;
        }

        private bool IsAutoColorPickerPreviewActive()
        {
            if (_activeTool != ScreenshotToolMode.Select)
                return false;
            return !_hasSelection ||
                   _dragMode == DragMode.ResizingSelection ||
                   _dragMode == DragMode.SelectingRegion;
        }

        public void OnScreenPointerExited(ScreenshotScreenWindow srcWin)
        {
            if (_isDisposed || _isEnding || (_activeTool != ScreenshotToolMode.ColorPicker && !IsAutoColorPickerPreviewActive()))
                return;

            var screenPt = Cursor.Position;
            if (IsPointOverAnyFloatingUi(screenPt))
            {
                HideColorPickerPopupOnly();
                return;
            }

            // 仅当指针离开全部屏幕覆盖窗时才隐藏，跨屏直接划过保持无缝不闪烁
            bool overAnyScreen = false;
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                var sw = _screenWindows[i];
                if (sw == null || sw.IsDisposed || !sw.Visible) continue;
                var m = sw.Monitor;
                if (screenPt.X >= m.Left && screenPt.X < m.Left + m.Width &&
                    screenPt.Y >= m.Top && screenPt.Y < m.Top + m.Height)
                {
                    overAnyScreen = true;
                    break;
                }
            }
            if (!overAnyScreen)
            {
                HideColorPickerPopupOnly();
            }
        }

        private void HideColorPickerUi()
        {
            _pendingColorPickerUpdate = false;
            _lastSampledPixel = null;
            HideColorPickerPopupOnly();
            if (_colorDetailWindow != null && !_colorDetailWindow.IsDisposed)
            {
                _colorDetailWindow.Hide();
            }
        }

        private void ScheduleColorPickerUpdate(Point vPt, System.Drawing.Point screenPt, bool showClickForDetailHint = true)
        {
            if (_isDisposed || _isEnding || _captured == null) return;
            _pendingColorPickerVirtualPx = vPt;
            _pendingColorPickerScreenPt = screenPt;
            _pendingColorPickerShowClickHint = showClickForDetailHint;
            _pendingColorPickerUpdate = true;

            // 同屏已显示状态下当场立即更新 DirectComposition Translation（零布局、零跨窗口延迟）
            var targetWin = FindScreenWindowAtScreenPoint(screenPt);
            if (targetWin != null && ReferenceEquals(targetWin, _activeColorPickerScreenWindow) && targetWin.IsColorPickerOverlayVisible)
            {
                targetWin.UpdateColorPickerPositionFast(screenPt, BuildColorPickerAvoidScreenRects());
            }

            if (!_isRenderHooked)
            {
                CompositionTarget.Rendering += OnRenderFrame;
                _isRenderHooked = true;
            }
        }

        public void RequestRenderAllScreens()
        {
            if (_isDisposed || _isEnding) return;
            _renderDirty = true;
            if (!_isRenderHooked)
            {
                CompositionTarget.Rendering += OnRenderFrame;
                _isRenderHooked = true;
            }
        }

        private void StopRenderHook()
        {
            _renderDirty = false;
            if (_isRenderHooked)
            {
                CompositionTarget.Rendering -= OnRenderFrame;
                _isRenderHooked = false;
            }
        }

        private void StepHoverSnapAnimation()
        {
            if (!_isHoverSnapAnimating)
                return;

            if (_hasSelection || !_hasHoverSnapTarget)
            {
                _isHoverSnapAnimating = false;
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double dt = (now - _hoverSnapLastTick) / (double)Stopwatch.Frequency;
            _hoverSnapLastTick = now;
            if (dt < 0.001) dt = 0.001;
            else if (dt > 0.05) dt = 0.05;

            double alpha = 1.0 - Math.Exp(-dt / HoverSnapAnimTauSeconds);
            var cur = _hoverSnapDisplayRectVirtualPx;
            var tgt = _hoverSnapRectVirtualPx;

            double nl = cur.Left + (tgt.Left - cur.Left) * alpha;
            double nt = cur.Top + (tgt.Top - cur.Top) * alpha;
            double nr = cur.Right + (tgt.Right - cur.Right) * alpha;
            double nb = cur.Bottom + (tgt.Bottom - cur.Bottom) * alpha;

            double maxDiff = Math.Max(
                Math.Max(Math.Abs(tgt.Left - nl), Math.Abs(tgt.Right - nr)),
                Math.Max(Math.Abs(tgt.Top - nt), Math.Abs(tgt.Bottom - nb)));

            if (maxDiff < 0.5)
            {
                _hoverSnapDisplayRectVirtualPx = tgt;
                _isHoverSnapAnimating = false;
            }
            else
            {
                _hoverSnapDisplayRectVirtualPx = new Rect(nl, nt, Math.Max(1.0, nr - nl), Math.Max(1.0, nb - nt));
            }
            _renderDirty = true;
        }

        private void OnRenderFrame(object sender, object e)
        {
            StepHoverSnapAnimation();
            bool hasPendingTextResize = _hasPendingTextResize && _dragMode == DragMode.ResizingTextFont;
            if (!_renderDirty && !_pendingColorPickerUpdate && !_pendingSelectionChromeSync && !hasPendingTextResize)
            {
                StopRenderHook();
                return;
            }

            if (hasPendingTextResize)
            {
                ApplyPendingTextResize();
            }

            if (_renderDirty)
            {
                _renderDirty = false;
                RenderAllScreensNow(syncVBlank: false);
            }

            if (_pendingSelectionChromeSync)
            {
                _pendingSelectionChromeSync = false;
                if (_hasSelection && _dragMode != DragMode.SelectingRegion)
                {
                    _selectionBadgeWindow?.UpdateSelection(_selectionVirtualPx);
                    _toolbarWindow?.PositionNearSelection(_selectionVirtualPx);
                }
            }

            if (_pendingColorPickerUpdate)
            {
                _pendingColorPickerUpdate = false;
                Point sampleVPt = _pendingColorPickerVirtualPx;
                System.Drawing.Point sampleScreenPt = _pendingColorPickerScreenPt;
                if (_dragMode == DragMode.None)
                {
                    var liveScreenPt = Cursor.Position;
                    if (!IsPointOverAnyFloatingUi(liveScreenPt))
                    {
                        sampleScreenPt = liveScreenPt;
                        sampleVPt = GetVirtualCursorPx();
                    }
                }
                UpdateColorPickerAt(
                    sampleVPt,
                    sampleScreenPt,
                    showDetail: false,
                    showClickForDetailHint: _pendingColorPickerShowClickHint);
            }

            if (!_isHoverSnapAnimating && !_renderDirty && !_pendingColorPickerUpdate && !_pendingSelectionChromeSync)
            {
                StopRenderHook();
            }
        }

        private void RenderAllScreensNow(bool syncVBlank)
        {
            if (_isDisposed || _isEnding || _captured == null) return;

            var displayHoverRect = (_hoverSnapDisplayRectVirtualPx.Width > 0 && _hoverSnapDisplayRectVirtualPx.Height > 0)
                ? _hoverSnapDisplayRectVirtualPx
                : _hoverSnapRectVirtualPx;

            var state = new ScreenshotOverlayRenderState
            {
                HasSelection = _hasSelection,
                SelectionVirtualPx = _selectionVirtualPx,
                HasHoverSnapTarget = _hasHoverSnapTarget,
                HoverSnapRectVirtualPx = displayHoverRect,
                HoverSnapTargetRectVirtualPx = _hoverSnapRectVirtualPx,
                ActiveSnapGuides = _activeSnapGuides,
                PreviewSdrLayer = _previewSdrLayer,
                ShowGpuSelectionSizeBadge = _hasSelection && _dragMode == DragMode.SelectingRegion && _isDraggingNewSelection,
                SelectedAnnotation = _selectedAnnotation,
                HoveredTextAnnotation = _hoveredTextAnnotation,
                EditingTextAnnotation = _editingTextAnnotation,
                IsResizingText = _dragMode == DragMode.ResizingTextFont,
                TextCaretVisible = _textCaretVisible && _isImeFocused,
                TextSelectionStart = _textSelStart,
                TextSelectionLength = _textSelLength,
                DragBadgeText = _dragBadgeText,
                DragBadgeVirtualPx = _dragBadgeVirtualPx
            };

            for (int i = 0; i < _screenWindows.Count; i++)
            {
                _screenWindows[i].RenderFrame(_session, state, syncVBlank);
            }
        }

        private Point GetVirtualCursorPx()
        {
            var cp = Cursor.Position;
            double vx = cp.X - _captured.Topology.VirtualLeft;
            double vy = cp.Y - _captured.Topology.VirtualTop;
            vx = Math.Max(0, Math.Min(_captured.PixelWidth, vx));
            vy = Math.Max(0, Math.Min(_captured.PixelHeight, vy));
            return new Point(vx, vy);
        }

        public void OnScreenRightClicked()
        {
            if (_isDisposed || _isEnding) return;

            if (_editingTextAnnotation != null)
            {
                CommitTextEditingIfActive();
                return;
            }

            if (_hasSelection)
            {
                ResetToPreSelection();
                return;
            }

            EndSession();
        }

        private void ResetToPreSelection()
        {
            if (_isDisposed || _isEnding || _captured == null) return;

            _dragMode = DragMode.None;
            _hasResizingSelectionMoved = false;
            _pendingColorPickerUpdate = false;
            _pendingSelectionChromeSync = false;
            _dragTargetVector = null;
            _dragBadgeText = null;
            _hasPendingTextResize = false;
            _cornerArcIndex = -1;
            _ignoreNextImeLostFocus = false;

            _liveInkPoints.Clear();
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                var sw = _screenWindows[i];
                sw.ClearLiveInkPreview();
            }

            _hasSelection = false;
            _selectionVirtualPx = new Rect(0, 0, 0, 0);
            _hasPendingSnapClick = false;
            _isDraggingNewSelection = false;
            _hasLastSelectInsidePress = false;
            _activeSnapGuides = null;
            _activeTool = ScreenshotToolMode.Select;
            _selectedAnnotation = null;
            _hoveredTextAnnotation = null;
            _previewSdrLayer = false;

            HideColorPickerUi();
            _toolbarWindow?.ResetForPreSelection();
            _selectionBadgeWindow?.ResetForPreSelection();

            _session.ClearAllContent();
            _session.UndoHistory.Reset(CaptureCurrentSnapshot("截图初始"));
            UpdateUndoRedoButtons();

            _lastHoverPrimaryRect = new Rect(0, 0, 0, 0);
            _hoverCandidateIndex = 0;
            _hasHoverSnapTarget = false;
            _isHoverSnapAnimating = false;
            _hoverSnapDisplayRectVirtualPx = new Rect(0, 0, 0, 0);
            UpdateHoverSnapTarget(GetVirtualCursorPx(), resetIndexIfPrimaryChanged: true, animate: false);

            var curPt = Cursor.Position;
            var mon = _captured.Topology.FindMonitorAtScreenPoint(curPt.X, curPt.Y);
            if (mon != null)
            {
                for (int i = 0; i < _screenWindows.Count; i++)
                {
                    if (_screenWindows[i].Monitor.HMonitor == mon.HMonitor)
                    {
                        _screenWindows[i].SetCursorType(CoreCursorType.Cross);
                        _screenWindows[i].FocusXamlIsland();
                        break;
                    }
                }
            }

            UpdateColorPickerAt(GetVirtualCursorPx(), curPt, showDetail: false, showClickForDetailHint: false);
            RequestRenderAllScreens();
        }

        private void UpdateHoverSnapTarget(Point vPt, bool resetIndexIfPrimaryChanged, bool animate = true)
        {
            if (_windowSnapshot == null)
            {
                var fallbackMon = _captured?.Topology?.FindMonitorAtVirtualPixel(vPt.X, vPt.Y);
                if (fallbackMon != null)
                {
                    var r = fallbackMon.VirtualPixelRect;
                    if (!_hasHoverSnapTarget || r != _hoverSnapRectVirtualPx)
                    {
                        bool snapImmediate = !animate || !_hasHoverSnapTarget ||
                                             _hoverSnapDisplayRectVirtualPx.Width <= 0 ||
                                             _hoverSnapDisplayRectVirtualPx.Height <= 0;
                        _hasHoverSnapTarget = true;
                        _hoverSnapRectVirtualPx = r;
                        if (snapImmediate)
                        {
                            _hoverSnapDisplayRectVirtualPx = r;
                            _isHoverSnapAnimating = false;
                        }
                        else if (!_isHoverSnapAnimating)
                        {
                            _hoverSnapLastTick = Stopwatch.GetTimestamp();
                            _isHoverSnapAnimating = true;
                        }
                        RequestRenderAllScreens();
                    }
                }
                return;
            }

            var candidates = _windowSnapshot.CollectCandidateRectsAt(vPt);
            if (candidates.Count == 0)
            {
                if (_hasHoverSnapTarget)
                {
                    _hasHoverSnapTarget = false;
                    _hoverSnapRectVirtualPx = new Rect(0, 0, 0, 0);
                    _hoverSnapDisplayRectVirtualPx = new Rect(0, 0, 0, 0);
                    _isHoverSnapAnimating = false;
                    RequestRenderAllScreens();
                }
                return;
            }

            var primary = candidates[0];
            if (resetIndexIfPrimaryChanged && primary != _lastHoverPrimaryRect)
            {
                _hoverCandidateIndex = 0;
                _lastHoverPrimaryRect = primary;
            }

            int idx = ((_hoverCandidateIndex % candidates.Count) + candidates.Count) % candidates.Count;
            var target = candidates[idx];
            if (!_hasHoverSnapTarget || target != _hoverSnapRectVirtualPx)
            {
                bool snapImmediate = !animate || !_hasHoverSnapTarget ||
                                     _hoverSnapDisplayRectVirtualPx.Width <= 0 ||
                                     _hoverSnapDisplayRectVirtualPx.Height <= 0;
                _hasHoverSnapTarget = true;
                _hoverSnapRectVirtualPx = target;
                if (snapImmediate)
                {
                    _hoverSnapDisplayRectVirtualPx = target;
                    _isHoverSnapAnimating = false;
                }
                else if (!_isHoverSnapAnimating)
                {
                    _hoverSnapLastTick = Stopwatch.GetTimestamp();
                    _isHoverSnapAnimating = true;
                }
                RequestRenderAllScreens();
            }
        }

        public void OnScreenPointerWheel(ScreenshotScreenWindow srcWin, int wheelDelta)
        {
            if (_isDisposed || _isEnding || _captured == null) return;
            if (_hasSelection || _dragMode != DragMode.None || _windowSnapshot == null) return;

            _hoverCandidateIndex += wheelDelta > 0 ? -1 : 1;
            UpdateHoverSnapTarget(GetVirtualCursorPx(), resetIndexIfPrimaryChanged: false, animate: true);
        }

        public void OnScreenPointerMoved(ScreenshotScreenWindow srcWin)
        {
            if (_isDisposed || _isEnding || _captured == null) return;

            Point vPt = GetVirtualCursorPx();
            var screenPt = Cursor.Position;

            if (!_hasSelection && _dragMode == DragMode.None)
            {
                UpdateHoverSnapTarget(vPt, resetIndexIfPrimaryChanged: true, animate: true);
                srcWin.SetCursorType(CoreCursorType.Cross);
                ScheduleColorPickerUpdate(vPt, screenPt, showClickForDetailHint: false);
                return;
            }

            if (_dragMode == DragMode.None)
            {
                if (IsPointOverAnyFloatingUi(screenPt))
                {
                    if (_activeTool == ScreenshotToolMode.ColorPicker)
                    {
                        HideColorPickerPopupOnly();
                    }
                    return;
                }

                if (_activeTool == ScreenshotToolMode.ColorPicker)
                {
                    srcWin.SetCursorType(CoreCursorType.Cross);
                    ScheduleColorPickerUpdate(vPt, screenPt, showClickForDetailHint: true);
                    return;
                }

                UpdateHoverCursor(srcWin, vPt);
                return;
            }

            HandleActiveDragMove(vPt, screenPt);
        }

        private void UpdateHoverCursor(ScreenshotScreenWindow win, Point vPt)
        {
            double dpi = win.Monitor.DpiScale;
            double tol = 8.0 * dpi;

            if (_activeTool != ScreenshotToolMode.Text && _hoveredTextAnnotation != null)
            {
                _hoveredTextAnnotation = null;
                RequestRenderAllScreens();
            }

            if (_activeTool == ScreenshotToolMode.Select)
            {
                int mask = HitTestSelectionHandles(vPt, tol);
                if (mask != 0)
                {
                    win.SetCursorType(CursorForHandleMask(mask));
                    return;
                }
                if (_hasSelection && _selectionVirtualPx.Contains(vPt))
                {
                    win.SetCursorType(CoreCursorType.SizeAll);
                    return;
                }
                win.SetCursorType(CoreCursorType.Cross);
                return;
            }

            if (_activeTool == ScreenshotToolMode.Ballpoint ||
                _activeTool == ScreenshotToolMode.Pencil ||
                _activeTool == ScreenshotToolMode.Highlighter ||
                _activeTool == ScreenshotToolMode.Eraser)
            {
                win.SetCursorType(AnnotationInteractionGeometry.GetDefaultInkOrEraserCursor());
                return;
            }

            if (_activeTool == ScreenshotToolMode.Text)
            {
                var activeText = _editingTextAnnotation ??
                                 _hoveredTextAnnotation ??
                                 (_selectedAnnotation != null && _selectedAnnotation.Kind == AnnotationKind.Text ? _selectedAnnotation : null);
                if (activeText != null &&
                    AnnotationInteractionGeometry.IsPointOverTextResizeThumb(activeText, vPt, 1.0, 1.0, dpi, dpi))
                {
                    win.SetCursorType(CoreCursorType.SizeNorthwestSoutheast);
                    return;
                }

                if (_editingTextAnnotation != null)
                {
                    var editZone = AnnotationInteractionGeometry.HitTestTextZone(_editingTextAnnotation, vPt, 1.0, 1.0, dpi, dpi);
                    win.SetCursorType(editZone == TextHitZone.BorderMove ? CoreCursorType.SizeAll : CoreCursorType.IBeam);
                    return;
                }

                var hitText = AnnotationInteractionGeometry.FindTopTextHit(
                    _session.VectorAnnotations, vPt, 1.0, 1.0, dpi, out var zone, dpi);
                if (hitText != _hoveredTextAnnotation)
                {
                    _hoveredTextAnnotation = hitText;
                    RequestRenderAllScreens();
                }

                win.SetCursorType(hitText != null && zone == TextHitZone.BorderMove
                    ? CoreCursorType.SizeAll
                    : CoreCursorType.IBeam);
                return;
            }

            if (_selectedAnnotation != null)
            {
                if (_selectedAnnotation.Kind == AnnotationKind.Arrow)
                {
                    int hIdx = HitTestArrowHandles(_selectedAnnotation, vPt, tol);
                    if (hIdx >= 0) { win.SetCursorType(hIdx == 1 ? CoreCursorType.Hand : CoreCursorType.Cross); return; }
                }
                else
                {
                    if (_selectedAnnotation.Kind == AnnotationKind.Rectangle && HitTestRectCornerArcs(_selectedAnnotation, vPt, dpi) >= 0)
                    {
                        win.SetCursorType(CoreCursorType.Hand);
                        return;
                    }
                    int bIdx = HitTestBoxHandles(_selectedAnnotation, vPt, tol);
                    if (bIdx >= 0)
                    {
                        win.SetCursorType(CursorForBoxHandle(bIdx));
                        return;
                    }
                }
            }

            var hitAnn = FindTopAnnotationOfTool(_activeTool, vPt, tol);
            win.SetCursorType(hitAnn != null ? CoreCursorType.SizeAll : CoreCursorType.Cross);
        }

        public void OnScreenPointerPressed(ScreenshotScreenWindow srcWin, float pressure)
        {
            if (_isDisposed || _isEnding || _captured == null) return;

            Point vPt = GetVirtualCursorPx();
            double tol = 8.0 * srcWin.Monitor.DpiScale;
            _dragStartVirtualPx = vPt;
            _dragStartPressTick = Stopwatch.GetTimestamp();

            // 1. 尚未选定选区：记录待定单击吸附窗口，延迟到拖拽超过阈值后再进入自由拉选区（防单击闪黑）
            if (!_hasSelection)
            {
                UpdateHoverSnapTarget(vPt, resetIndexIfPrimaryChanged: false);
                _dragMode = DragMode.SelectingRegion;
                _hasPendingSnapClick = _hasHoverSnapTarget;
                _pendingSnapRectVirtualPx = _hoverSnapRectVirtualPx;
                _isDraggingNewSelection = false;
                _activeSnapGuides = null;
                return;
            }

            EnsureFloatingWindowsOnTop();

            // 1.5 若工具栏存在已打开的 Flyout（如自定义颜色或工具参数面板），点击画布时优先将其收回而不误触绘制
            if (_toolbarWindow != null && !_toolbarWindow.IsDisposed && _toolbarWindow.ToolbarPage.IsFlyoutOpen)
            {
                _toolbarWindow.ToolbarPage.DismissAllOpenFlyouts();
                return;
            }

            // 2. 取色器模式
            if (_activeTool == ScreenshotToolMode.ColorPicker)
            {
                UpdateColorPickerAt(vPt, Cursor.Position, showDetail: true);
                return;
            }

            // 3. 选区模式：双击完成并复制（优先于边缘把手容差，确保双击吸附窗口边缘/窄标题栏两击即完成） / 缩放把手 / 选区移动 / 若点在选区外重新拉选区
            if (_activeTool == ScreenshotToolMode.Select)
            {
                double dpi = srcWin.Monitor.DpiScale > 0 ? srcWin.Monitor.DpiScale : 1.0;
                if (_hasLastSelectInsidePress && _selectionVirtualPx.Contains(vPt))
                {
                    double elapsedMs = (_dragStartPressTick - _lastSelectInsidePressTick) * 1000.0 / Stopwatch.Frequency;
                    if (elapsedMs <= SystemInformation.DoubleClickTime &&
                        Dist(vPt, _lastSelectInsidePressVirtualPx) <= 8.0 * dpi)
                    {
                        _hasLastSelectInsidePress = false;
                        _ = CompleteCopyToClipboardAsync();
                        return;
                    }
                }

                int mask = HitTestSelectionHandles(vPt, tol);
                if (mask != 0)
                {
                    _hasLastSelectInsidePress = false;
                    _dragMode = DragMode.ResizingSelection;
                    _selectionHandleMask = mask;
                    _hasResizingSelectionMoved = false;
                    _dragOrigSelection = _selectionVirtualPx;
                    UpdateColorPickerAt(vPt, Cursor.Position, showDetail: false, showClickForDetailHint: false);
                    return;
                }
                if (_selectionVirtualPx.Contains(vPt))
                {
                    _hasLastSelectInsidePress = true;
                    _lastSelectInsidePressTick = _dragStartPressTick;
                    _lastSelectInsidePressVirtualPx = vPt;
                    _dragMode = DragMode.MovingSelection;
                    _dragOrigSelection = _selectionVirtualPx;
                    HideColorPickerPopupOnly();
                    return;
                }
                _hasLastSelectInsidePress = false;
                _dragMode = DragMode.SelectingRegion;
                _isDraggingNewSelection = false;
                _activeSnapGuides = null;
                if (_windowSnapshot != null && _windowSnapshot.TryHitTest(vPt, 0, out var snapRect, out _))
                {
                    _hasPendingSnapClick = true;
                    _pendingSnapRectVirtualPx = snapRect;
                }
                else
                {
                    _hasPendingSnapClick = false;
                }
                UpdateColorPickerAt(vPt, Cursor.Position, showDetail: false, showClickForDetailHint: false);
                return;
            }

            // 4. 墨迹工具（圆珠笔 / 铅笔 / 荧光笔全部走跨屏纯 GPU 实时预览）
            if (_activeTool == ScreenshotToolMode.Ballpoint ||
                _activeTool == ScreenshotToolMode.Pencil ||
                _activeTool == ScreenshotToolMode.Highlighter)
            {
                double sizeScale = srcWin.Monitor.DpiScale;
                _liveInkAttrs = _toolbarWindow?.ToolbarPage?.CreateScaledInkDrawingAttributes(_activeTool, sizeScale)
                    ?? (_activeTool switch
                    {
                        ScreenshotToolMode.Ballpoint => _toolSettings.CreateBallpointAttributes(sizeScale),
                        ScreenshotToolMode.Pencil => _toolSettings.CreatePencilAttributes(sizeScale),
                        _ => _toolSettings.CreateHighlighterAttributes(sizeScale)
                    });
                _liveInkPoints.Clear();
                float p = pressure > 0 ? pressure : 0.5f;
                _liveInkPoints.Add(new InkPoint(vPt, p));
                _dragMode = DragMode.DrawingLiveInk;
                PushLiveInkPreviewToAllScreens();
                return;
            }

            // 5. 橡皮擦
            if (_activeTool == ScreenshotToolMode.Eraser)
            {
                _dragMode = DragMode.Erasing;
                _eraserDidModify = false;
                _lastEraseVirtualPx = vPt;
                if (TryEraseAt(vPt, vPt, tol)) _eraserDidModify = true;
                return;
            }

            // 6. 矢量工具（文字 / 矩形 / 椭圆 / 箭头）
            if (_activeTool == ScreenshotToolMode.Text)
            {
                double dpi = srcWin.Monitor.DpiScale;

                // 优先命中右下角字号调整把手，避免空文本框在点把手时被提前提交删除
                var resizeCandidate = _editingTextAnnotation ??
                                      _hoveredTextAnnotation ??
                                      (_selectedAnnotation != null && _selectedAnnotation.Kind == AnnotationKind.Text ? _selectedAnnotation : null);
                if (resizeCandidate != null &&
                    AnnotationInteractionGeometry.IsPointOverTextResizeThumb(resizeCandidate, vPt, 1.0, 1.0, dpi, dpi))
                {
                    _dragMode = DragMode.ResizingTextFont;
                    _dragTargetVector = resizeCandidate;
                    CaptureOrigVector(resizeCandidate);
                    double origW = Math.Max(16.0, resizeCandidate.Width);
                    double origH = Math.Max(16.0, resizeCandidate.Height);
                    _dragResizePointerOffsetX = vPt.X - (resizeCandidate.X + origW);
                    _dragResizePointerOffsetY = vPt.Y - (resizeCandidate.Y + origH);
                    _hasPendingTextResize = false;
                    return;
                }

                if (_editingTextAnnotation != null)
                {
                    var editZone = AnnotationInteractionGeometry.HitTestTextZone(_editingTextAnnotation, vPt, 1.0, 1.0, dpi, dpi);
                    if (editZone == TextHitZone.BorderMove)
                    {
                        _ignoreNextImeLostFocus = true;
                        _dragMode = DragMode.MovingVector;
                        _dragTargetVector = _editingTextAnnotation;
                        CaptureOrigVector(_editingTextAnnotation);
                        srcWin.SetCursorType(CoreCursorType.SizeAll);
                        return;
                    }
                    if (editZone == TextHitZone.Interior)
                    {
                        _ignoreNextImeLostFocus = true;
                        int idx = VectorAnnotationRenderer.HitTestTextCharacterIndex(
                            _device,
                            _editingTextAnnotation,
                            vPt.X - _editingTextAnnotation.X,
                            vPt.Y - _editingTextAnnotation.Y);
                        _textSelStart = idx;
                        _textSelLength = 0;
                        _textCaretVisible = true;
                        _activeImeWindow?.SetImeSelection(idx, 0);
                        _activeImeWindow?.FocusImeIfVisible();
                        _caretTimer?.Start();
                        _ignoreNextImeLostFocus = false;
                        RequestRenderAllScreens();
                        return;
                    }

                    CommitTextEditingIfActive();

                    var nextHit = AnnotationInteractionGeometry.FindTopTextHit(
                        _session.VectorAnnotations, vPt, 1.0, 1.0, dpi, out var nextZone, dpi);
                    if (nextHit != null)
                    {
                        _hoveredTextAnnotation = nextHit;
                        if (nextZone == TextHitZone.BorderMove)
                        {
                            _dragMode = DragMode.MovingVector;
                            _dragTargetVector = nextHit;
                            CaptureOrigVector(nextHit);
                            srcWin.SetCursorType(CoreCursorType.SizeAll);
                            RequestRenderAllScreens();
                        }
                        else
                        {
                            _selectedAnnotation = nextHit;
                            BeginTextEditing(srcWin, nextHit);
                        }
                    }
                    return;
                }

                var hitText = AnnotationInteractionGeometry.FindTopTextHit(
                    _session.VectorAnnotations, vPt, 1.0, 1.0, dpi, out var zone, dpi);
                if (hitText != null)
                {
                    _hoveredTextAnnotation = hitText;
                    if (zone == TextHitZone.BorderMove)
                    {
                        _dragMode = DragMode.MovingVector;
                        _dragTargetVector = hitText;
                        CaptureOrigVector(hitText);
                        srcWin.SetCursorType(CoreCursorType.SizeAll);
                        RequestRenderAllScreens();
                    }
                    else
                    {
                        _selectedAnnotation = hitText;
                        BeginTextEditing(srcWin, hitText);
                    }
                    return;
                }

                var newText = _toolSettings.CreateAnnotationTemplate(AnnotationKind.Text, _session.AllocateNextZOrder());
                newText.X = vPt.X;
                newText.Y = vPt.Y;
                newText.Text = string.Empty;
                var initSize = VectorAnnotationRenderer.MeasureTextSize(_device, newText, (float)Math.Max(120, _captured.PixelWidth - vPt.X));
                newText.Width = initSize.Width;
                newText.Height = initSize.Height;
                _session.VectorAnnotations.Add(newText);
                _selectedAnnotation = newText;
                _hoveredTextAnnotation = newText;
                BeginTextEditing(srcWin, newText);
                return;
            }

            // 矩形 / 椭圆 / 箭头把手命中
            if (_selectedAnnotation != null)
            {
                if (_selectedAnnotation.Kind == AnnotationKind.Arrow)
                {
                    int hIdx = HitTestArrowHandles(_selectedAnnotation, vPt, tol);
                    if (hIdx >= 0)
                    {
                        _dragMode = DragMode.AdjustingArrowPoint;
                        _dragTargetVector = _selectedAnnotation;
                        _vectorHandleIndex = hIdx;
                        CaptureOrigVector(_selectedAnnotation);
                        return;
                    }
                }
                else
                {
                    if (_selectedAnnotation.Kind == AnnotationKind.Rectangle)
                    {
                        int arcIdx = HitTestRectCornerArcs(_selectedAnnotation, vPt, srcWin.Monitor.DpiScale);
                        if (arcIdx >= 0)
                        {
                            _dragMode = DragMode.AdjustingRectCorner;
                            _dragTargetVector = _selectedAnnotation;
                            _cornerArcIndex = arcIdx;
                            _dragOrigCornerRatio = _selectedAnnotation.CornerRadiusRatio;
                            CaptureOrigVector(_selectedAnnotation);
                            return;
                        }
                    }
                    int bIdx = HitTestBoxHandles(_selectedAnnotation, vPt, tol);
                    if (bIdx >= 0)
                    {
                        _dragMode = DragMode.ResizingVector;
                        _dragTargetVector = _selectedAnnotation;
                        _vectorHandleIndex = bIdx;
                        CaptureOrigVector(_selectedAnnotation);
                        return;
                    }
                }
            }

            var hitVec = FindTopAnnotationOfTool(_activeTool, vPt, tol);
            if (hitVec != null)
            {
                _selectedAnnotation = hitVec;
                _dragMode = DragMode.MovingVector;
                _dragTargetVector = hitVec;
                CaptureOrigVector(hitVec);
                RequestRenderAllScreens();
                return;
            }

            // 创建新矢量图形
            AnnotationKind kind = _activeTool switch
            {
                ScreenshotToolMode.Rectangle => AnnotationKind.Rectangle,
                ScreenshotToolMode.Ellipse => AnnotationKind.Ellipse,
                _ => AnnotationKind.Arrow
            };
            var draft = _toolSettings.CreateAnnotationTemplate(kind, _session.AllocateNextZOrder());
            if (kind == AnnotationKind.Arrow)
            {
                draft.StartX = draft.MidX = draft.EndX = vPt.X;
                draft.StartY = draft.MidY = draft.EndY = vPt.Y;
                draft.HasCustomMidPoint = false;
            }
            else
            {
                draft.X = vPt.X;
                draft.Y = vPt.Y;
                draft.Width = 0;
                draft.Height = 0;
            }

            _session.VectorAnnotations.Add(draft);
            _dragTargetVector = draft;
            _selectedAnnotation = null;
            _dragMode = DragMode.CreatingVector;
        }

        private void CaptureOrigVector(VectorAnnotation v)
        {
            _dragOrigX = v.X;
            _dragOrigY = v.Y;
            _dragOrigW = v.Width;
            _dragOrigH = v.Height;
            _dragOrigStartX = v.StartX;
            _dragOrigStartY = v.StartY;
            _dragOrigEndX = v.EndX;
            _dragOrigEndY = v.EndY;
            var mid = v.GetEffectiveMidPoint();
            _dragOrigMidX = mid.X;
            _dragOrigMidY = mid.Y;
            _dragOrigHasCustomMid = v.HasCustomMidPoint;
            _dragOrigFontSize = v.FontSize;
        }

        private void HandleActiveDragMove(Point vPt, System.Drawing.Point screenPt)
        {
            bool shiftDown = (Control.ModifierKeys & Keys.Shift) == Keys.Shift;

            switch (_dragMode)
            {
                case DragMode.SelectingRegion:
                {
                    double dpi = _captured.Topology.FindMonitorAtVirtualPixel(vPt.X, vPt.Y)?.DpiScale ?? 1.0;
                    if (_hasPendingSnapClick && !_isDraggingNewSelection)
                    {
                        if (Math.Max(Math.Abs(vPt.X - _dragStartVirtualPx.X), Math.Abs(vPt.Y - _dragStartVirtualPx.Y)) < 4.0 * dpi)
                        {
                            ScheduleColorPickerUpdate(vPt, screenPt, showClickForDetailHint: false);
                            return;
                        }
                    }

                    if (!_isDraggingNewSelection)
                    {
                        _isDraggingNewSelection = true;
                        _hasSelection = true;
                        _isHoverSnapAnimating = false;
                        _pendingSelectionChromeSync = false;
                        if (_selectionBadgeWindow != null && !_selectionBadgeWindow.IsDisposed && _selectionBadgeWindow.Visible)
                        {
                            _selectionBadgeWindow.Hide();
                        }
                        if (_toolbarWindow != null && !_toolbarWindow.IsDisposed && _toolbarWindow.Visible)
                        {
                            _toolbarWindow.Hide();
                        }
                    }

                    // 手动拖拽拉选区时保持自由跟手、不做窗口边缘磁吸，尺寸角标改由纯 GPU 绘制并按 VSync 帧合并更新取色放大镜
                    _activeSnapGuides = null;
                    double l = Math.Min(_dragStartVirtualPx.X, vPt.X);
                    double t = Math.Min(_dragStartVirtualPx.Y, vPt.Y);
                    double w = Math.Abs(vPt.X - _dragStartVirtualPx.X);
                    double h = Math.Abs(vPt.Y - _dragStartVirtualPx.Y);
                    _selectionVirtualPx = new Rect(l, t, w, h);
                    ScheduleColorPickerUpdate(vPt, screenPt, showClickForDetailHint: false);
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.MovingSelection:
                {
                    double dx = vPt.X - _dragStartVirtualPx.X;
                    double dy = vPt.Y - _dragStartVirtualPx.Y;
                    double dpi = _captured.Topology.FindMonitorAtVirtualPixel(vPt.X, vPt.Y)?.DpiScale ?? 1.0;
                    if (dx * dx + dy * dy > (6.0 * dpi) * (6.0 * dpi))
                    {
                        _hasLastSelectInsidePress = false;
                    }
                    double nx = Math.Max(0, Math.Min(_captured.PixelWidth - _dragOrigSelection.Width, _dragOrigSelection.X + dx));
                    double ny = Math.Max(0, Math.Min(_captured.PixelHeight - _dragOrigSelection.Height, _dragOrigSelection.Y + dy));
                    _activeSnapGuides = null;
                    _selectionVirtualPx = new Rect(nx, ny, _dragOrigSelection.Width, _dragOrigSelection.Height);
                    _pendingSelectionChromeSync = true;
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.ResizingSelection:
                {
                    _hasResizingSelectionMoved = true;
                    _activeSnapGuides = null;
                    double l = _dragOrigSelection.Left;
                    double t = _dragOrigSelection.Top;
                    double r = _dragOrigSelection.Right;
                    double b = _dragOrigSelection.Bottom;
                    if ((_selectionHandleMask & 1) != 0) l = vPt.X;
                    if ((_selectionHandleMask & 2) != 0) t = vPt.Y;
                    if ((_selectionHandleMask & 4) != 0) r = vPt.X;
                    if ((_selectionHandleMask & 8) != 0) b = vPt.Y;
                    double nl = Math.Max(0, Math.Min(l, r));
                    double nt = Math.Max(0, Math.Min(t, b));
                    double nr = Math.Min(_captured.PixelWidth, Math.Max(l, r));
                    double nb = Math.Min(_captured.PixelHeight, Math.Max(t, b));
                    _selectionVirtualPx = new Rect(nl, nt, Math.Max(1, nr - nl), Math.Max(1, nb - nt));
                    _pendingSelectionChromeSync = true;
                    ScheduleColorPickerUpdate(vPt, screenPt, showClickForDetailHint: false);
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.DrawingLiveInk:
                {
                    if (_liveInkPoints.Count > 0)
                    {
                        var last = _liveInkPoints[_liveInkPoints.Count - 1].Position;
                        double dx = vPt.X - last.X;
                        double dy = vPt.Y - last.Y;
                        if (dx * dx + dy * dy < 1.0) return;
                    }
                    _liveInkPoints.Add(new InkPoint(vPt, 0.5f));
                    PushLiveInkPreviewToAllScreens();
                    break;
                }
                case DragMode.Erasing:
                {
                    if (TryEraseAt(_lastEraseVirtualPx, vPt, 10.0)) _eraserDidModify = true;
                    _lastEraseVirtualPx = vPt;
                    break;
                }
                case DragMode.CreatingVector:
                {
                    if (_dragTargetVector == null) break;
                    if (_dragTargetVector.Kind == AnnotationKind.Arrow)
                    {
                        double ex = vPt.X, ey = vPt.Y;
                        if (shiftDown)
                        {
                            SnapArrowAngle(_dragStartVirtualPx.X, _dragStartVirtualPx.Y, ref ex, ref ey);
                        }
                        _dragTargetVector.EndX = ex;
                        _dragTargetVector.EndY = ey;
                        _dragTargetVector.MidX = (_dragTargetVector.StartX + ex) * 0.5;
                        _dragTargetVector.MidY = (_dragTargetVector.StartY + ey) * 0.5;
                    }
                    else
                    {
                        double dx = vPt.X - _dragStartVirtualPx.X;
                        double dy = vPt.Y - _dragStartVirtualPx.Y;
                        if (shiftDown)
                        {
                            double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                            dx = Math.Sign(dx == 0 ? 1 : dx) * side;
                            dy = Math.Sign(dy == 0 ? 1 : dy) * side;
                        }
                        double nx = dx >= 0 ? _dragStartVirtualPx.X : _dragStartVirtualPx.X + dx;
                        double ny = dy >= 0 ? _dragStartVirtualPx.Y : _dragStartVirtualPx.Y + dy;
                        _dragTargetVector.X = nx;
                        _dragTargetVector.Y = ny;
                        _dragTargetVector.Width = Math.Abs(dx);
                        _dragTargetVector.Height = Math.Abs(dy);
                    }
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.MovingVector:
                {
                    if (_dragTargetVector == null) break;
                    double dx = vPt.X - _dragStartVirtualPx.X;
                    double dy = vPt.Y - _dragStartVirtualPx.Y;
                    if (_dragTargetVector.Kind == AnnotationKind.Arrow)
                    {
                        _dragTargetVector.StartX = _dragOrigStartX + dx;
                        _dragTargetVector.StartY = _dragOrigStartY + dy;
                        _dragTargetVector.EndX = _dragOrigEndX + dx;
                        _dragTargetVector.EndY = _dragOrigEndY + dy;
                        _dragTargetVector.MidX = _dragOrigMidX + dx;
                        _dragTargetVector.MidY = _dragOrigMidY + dy;
                    }
                    else
                    {
                        _dragTargetVector.X = ClampMovePosition(_dragOrigX + dx, _dragTargetVector.Width, _captured.PixelWidth);
                        _dragTargetVector.Y = ClampMovePosition(_dragOrigY + dy, _dragTargetVector.Height, _captured.PixelHeight);
                        if (ReferenceEquals(_dragTargetVector, _editingTextAnnotation))
                        {
                            _activeImeWindow?.SyncImeTextBounds(_dragTargetVector, _activeImeWindow.Monitor.DpiScale);
                        }
                    }
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.ResizingVector:
                {
                    if (_dragTargetVector == null) break;
                    ApplyBoxResize(_dragTargetVector, _vectorHandleIndex, vPt, shiftDown);
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.AdjustingRectCorner:
                {
                    if (_dragTargetVector == null) break;
                    double dx = vPt.X - _dragStartVirtualPx.X;
                    double dy = vPt.Y - _dragStartVirtualPx.Y;
                    const double invSqrt2 = 0.70710678;
                    double inX, inY;
                    switch (_cornerArcIndex)
                    {
                        case 0: inX = invSqrt2; inY = invSqrt2; break;   // TL
                        case 1: inX = -invSqrt2; inY = invSqrt2; break;  // TR
                        case 2: inX = -invSqrt2; inY = -invSqrt2; break; // BR
                        default: inX = invSqrt2; inY = -invSqrt2; break; // BL
                    }
                    double inwardDelta = dx * inX + dy * inY;
                    _dragTargetVector.CornerRadiusRatio = VectorAnnotation.ComputeCornerRadiusRatioFromDrag(
                        _dragTargetVector.Width,
                        _dragTargetVector.Height,
                        inwardDelta,
                        _dragOrigCornerRatio);
                    _dragBadgeText = $"圆角 {(int)Math.Round(_dragTargetVector.CornerRadiusRatio * 100)}%";
                    _dragBadgeVirtualPx = vPt;
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.AdjustingArrowPoint:
                {
                    if (_dragTargetVector == null) break;
                    if (_vectorHandleIndex == 1)
                    {
                        double distLine = VectorAnnotation.DistancePointToSegment(vPt.X, vPt.Y, _dragTargetVector.StartX, _dragTargetVector.StartY, _dragTargetVector.EndX, _dragTargetVector.EndY);
                        if (shiftDown || distLine < 8.0)
                        {
                            _dragTargetVector.HasCustomMidPoint = false;
                            _dragTargetVector.MidX = (_dragTargetVector.StartX + _dragTargetVector.EndX) * 0.5;
                            _dragTargetVector.MidY = (_dragTargetVector.StartY + _dragTargetVector.EndY) * 0.5;
                        }
                        else
                        {
                            _dragTargetVector.HasCustomMidPoint = true;
                            _dragTargetVector.MidX = vPt.X;
                            _dragTargetVector.MidY = vPt.Y;
                        }
                    }
                    else
                    {
                        double ex = vPt.X, ey = vPt.Y;
                        if (_vectorHandleIndex == 0)
                        {
                            if (shiftDown) SnapArrowAngle(_dragOrigEndX, _dragOrigEndY, ref ex, ref ey);
                            if (_dragOrigHasCustomMid)
                            {
                                VectorAnnotation.TransformMidPointWithEndpoints(_dragOrigStartX, _dragOrigStartY, _dragOrigEndX, _dragOrigEndY, _dragOrigMidX, _dragOrigMidY, ex, ey, _dragOrigEndX, _dragOrigEndY, out double newMx, out double newMy);
                                _dragTargetVector.MidX = newMx;
                                _dragTargetVector.MidY = newMy;
                            }
                            _dragTargetVector.StartX = ex;
                            _dragTargetVector.StartY = ey;
                        }
                        else
                        {
                            if (shiftDown) SnapArrowAngle(_dragOrigStartX, _dragOrigStartY, ref ex, ref ey);
                            if (_dragOrigHasCustomMid)
                            {
                                VectorAnnotation.TransformMidPointWithEndpoints(_dragOrigStartX, _dragOrigStartY, _dragOrigEndX, _dragOrigEndY, _dragOrigMidX, _dragOrigMidY, _dragOrigStartX, _dragOrigStartY, ex, ey, out double newMx, out double newMy);
                                _dragTargetVector.MidX = newMx;
                                _dragTargetVector.MidY = newMy;
                            }
                            _dragTargetVector.EndX = ex;
                            _dragTargetVector.EndY = ey;
                        }
                    }
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.ResizingTextFont:
                {
                    if (_dragTargetVector == null) break;
                    // 高频指针事件仅记录最新坐标，交由 VSync 帧回调统一测量与重绘，拖拽期间彻底冻结 IME 代理框
                    _pendingTextResizeVirtualPx = vPt;
                    _hasPendingTextResize = true;
                    RequestRenderAllScreens();
                    break;
                }
            }
        }

        private void ApplyPendingTextResize()
        {
            _hasPendingTextResize = false;
            if (_dragTargetVector == null || _captured == null) return;

            double origW = Math.Max(16.0, _dragOrigW);
            double origH = Math.Max(16.0, _dragOrigH);
            double newW = Math.Max(16.0, _pendingTextResizeVirtualPx.X - _dragResizePointerOffsetX - _dragOrigX);
            double newH = Math.Max(16.0, _pendingTextResizeVirtualPx.Y - _dragResizePointerOffsetY - _dragOrigY);
            double initDiag = Math.Sqrt(origW * origW + origH * origH);
            double newDiag = Math.Sqrt(newW * newW + newH * newH);
            float nextSize = (float)(Math.Round(VectorAnnotation.ComputeScaledFontSize(
                _dragOrigFontSize, initDiag, newDiag) * 2.0) / 2.0);
            if (Math.Abs(nextSize - _dragTargetVector.FontSize) >= 0.01f)
            {
                _dragTargetVector.FontSize = nextSize;
                float maxW = (float)Math.Max(120, _captured.PixelWidth - _dragTargetVector.X);
                var sz = VectorAnnotationRenderer.MeasureTextSize(_device, _dragTargetVector, maxW);
                _dragTargetVector.Width = Math.Min(maxW, sz.Width);
                _dragTargetVector.Height = sz.Height;
                _dragBadgeText = $"字号 {(int)Math.Round(nextSize)} px";
                _dragBadgeVirtualPx = new Point(_dragTargetVector.X + _dragTargetVector.Width, _dragTargetVector.Y + _dragTargetVector.Height);
            }
        }

        private void ApplyBoxResize(VectorAnnotation v, int handleIdx, Point p, bool shiftDown)
        {
            double l = _dragOrigX, t = _dragOrigY, r = _dragOrigX + _dragOrigW, b = _dragOrigY + _dragOrigH;
            switch (handleIdx)
            {
                case 0: l = p.X; t = p.Y; break;
                case 1: t = p.Y; break;
                case 2: r = p.X; t = p.Y; break;
                case 3: r = p.X; break;
                case 4: r = p.X; b = p.Y; break;
                case 5: b = p.Y; break;
                case 6: l = p.X; b = p.Y; break;
                case 7: l = p.X; break;
            }
            double nw = Math.Max(4, Math.Abs(r - l));
            double nh = Math.Max(4, Math.Abs(b - t));
            if (shiftDown && (handleIdx == 0 || handleIdx == 2 || handleIdx == 4 || handleIdx == 6))
            {
                double side = Math.Max(nw, nh);
                nw = nh = side;
            }
            v.X = Math.Min(l, r);
            v.Y = Math.Min(t, b);
            v.Width = nw;
            v.Height = nh;
        }

        public void OnScreenPointerReleased(ScreenshotScreenWindow srcWin)
        {
            if (_isDisposed || _isEnding || _captured == null) return;

            var mode = _dragMode;
            _dragMode = DragMode.None;
            _activeSnapGuides = null;

            switch (mode)
            {
                case DragMode.SelectingRegion:
                {
                    bool wasSnapClick = (_hasPendingSnapClick && !_isDraggingNewSelection) ||
                                        (_selectionVirtualPx.Width < 5 && _selectionVirtualPx.Height < 5);
                    if (_hasPendingSnapClick && !_isDraggingNewSelection)
                    {
                        _hasSelection = true;
                        _selectionVirtualPx = _pendingSnapRectVirtualPx;
                    }
                    else if (_selectionVirtualPx.Width < 5 && _selectionVirtualPx.Height < 5)
                    {
                        if (_hasPendingSnapClick)
                        {
                            _hasSelection = true;
                            _selectionVirtualPx = _pendingSnapRectVirtualPx;
                        }
                        else
                        {
                            var mon = _captured.Topology.FindMonitorAtScreenPoint(Cursor.Position.X, Cursor.Position.Y);
                            if (mon != null)
                            {
                                _hasSelection = true;
                                _selectionVirtualPx = mon.VirtualPixelRect;
                            }
                        }
                    }
                    if (wasSnapClick && _hasSelection)
                    {
                        // 记录吸附单击起点时间与坐标，使快速第二击直接完成并复制（无需三击）
                        _hasLastSelectInsidePress = true;
                        _lastSelectInsidePressTick = _dragStartPressTick;
                        _lastSelectInsidePressVirtualPx = _dragStartVirtualPx;
                    }
                    else
                    {
                        _hasLastSelectInsidePress = false;
                    }
                    _hasPendingSnapClick = false;
                    _isDraggingNewSelection = false;
                    _isHoverSnapAnimating = false;
                    _pendingColorPickerUpdate = false;
                    _pendingSelectionChromeSync = false;
                    if (_activeTool != ScreenshotToolMode.ColorPicker)
                    {
                        HideColorPickerPopupOnly();
                    }
                    ShowToolbarForSelection();
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.MovingSelection:
                case DragMode.ResizingSelection:
                {
                    _pendingColorPickerUpdate = false;
                    if (_pendingSelectionChromeSync)
                    {
                        _pendingSelectionChromeSync = false;
                        _selectionBadgeWindow?.UpdateSelection(_selectionVirtualPx);
                    }
                    if (mode == DragMode.ResizingSelection)
                    {
                        _hasResizingSelectionMoved = false;
                        if (_activeTool != ScreenshotToolMode.ColorPicker)
                        {
                            HideColorPickerPopupOnly();
                        }
                    }
                    _toolbarWindow?.PositionNearSelection(_selectionVirtualPx);
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.DrawingLiveInk:
                {
                    var stroke = BuildLiveInkStroke();
                    for (int i = 0; i < _screenWindows.Count; i++)
                    {
                        _screenWindows[i].ClearLiveInkPreview();
                    }
                    _liveInkPoints.Clear();
                    if (stroke != null)
                    {
                        _session.AddDryStrokes(new[] { stroke });
                        PushSnapshot("绘制笔迹");
                    }
                    RequestRenderAllScreens();
                    break;
                }
                case DragMode.Erasing:
                {
                    if (_eraserDidModify)
                    {
                        _eraserDidModify = false;
                        PushSnapshot("擦除");
                    }
                    break;
                }
                case DragMode.CreatingVector:
                {
                    if (_dragTargetVector != null)
                    {
                        bool tooSmall = _dragTargetVector.Kind == AnnotationKind.Arrow
                            ? _dragTargetVector.EstimateArrowCurveLength() < 4.0
                            : (_dragTargetVector.Width < 4.0 && _dragTargetVector.Height < 4.0);
                        if (tooSmall)
                        {
                            _session.VectorAnnotations.Remove(_dragTargetVector);
                        }
                        else
                        {
                            _selectedAnnotation = _dragTargetVector;
                            PushSnapshot("添加标注");
                        }
                        _dragTargetVector = null;
                        RequestRenderAllScreens();
                    }
                    break;
                }
                case DragMode.MovingVector:
                case DragMode.ResizingVector:
                case DragMode.AdjustingRectCorner:
                case DragMode.AdjustingArrowPoint:
                case DragMode.ResizingTextFont:
                {
                    if (_hasPendingTextResize && mode == DragMode.ResizingTextFont)
                    {
                        ApplyPendingTextResize();
                    }
                    _hasPendingTextResize = false;
                    _dragBadgeText = null;

                    var finishedTarget = _dragTargetVector;
                    _dragTargetVector = null;
                    _cornerArcIndex = -1;
                    _ignoreNextImeLostFocus = false;

                    bool isEditingSameText = (mode == DragMode.ResizingTextFont || mode == DragMode.MovingVector) &&
                                             ReferenceEquals(finishedTarget, _editingTextAnnotation);
                    if (isEditingSameText)
                    {
                        if (mode == DragMode.ResizingTextFont)
                        {
                            _activeImeWindow?.SyncImeTextBounds(finishedTarget, _activeImeWindow.Monitor.DpiScale);
                        }
                        _activeImeWindow?.FocusImeIfVisible();
                    }
                    else
                    {
                        bool changed = finishedTarget == null || mode != DragMode.MovingVector ||
                            (finishedTarget.Kind == AnnotationKind.Arrow
                                ? (Math.Abs(finishedTarget.StartX - _dragOrigStartX) > 0.01 ||
                                   Math.Abs(finishedTarget.StartY - _dragOrigStartY) > 0.01 ||
                                   Math.Abs(finishedTarget.EndX - _dragOrigEndX) > 0.01 ||
                                   Math.Abs(finishedTarget.EndY - _dragOrigEndY) > 0.01)
                                : (Math.Abs(finishedTarget.X - _dragOrigX) > 0.01 ||
                                   Math.Abs(finishedTarget.Y - _dragOrigY) > 0.01));

                        if (_activeTool == ScreenshotToolMode.Text && _editingTextAnnotation == null)
                        {
                            _selectedAnnotation = null;
                        }
                        if (changed)
                        {
                            PushSnapshot("调整标注");
                        }
                    }
                    RequestRenderAllScreens();
                    break;
                }
            }

            if (_hasSelection)
            {
                if (_editingTextAnnotation != null && _activeImeWindow != null)
                {
                    _activeImeWindow.FocusImeIfVisible();
                }
                EnsureFloatingWindowsOnTop();
                var curScreenPt = Cursor.Position;
                bool overFloating = (_toolbarWindow != null && !_toolbarWindow.IsDisposed && _toolbarWindow.Visible &&
                                     _toolbarWindow.Bounds.Contains(curScreenPt)) ||
                                    (_selectionBadgeWindow != null && !_selectionBadgeWindow.IsDisposed && _selectionBadgeWindow.Visible &&
                                     _selectionBadgeWindow.Bounds.Contains(curScreenPt));
                if (!overFloating)
                {
                    UpdateHoverCursor(srcWin, GetVirtualCursorPx());
                }
            }
        }

        private ScreenshotSelectionBadgeWindow EnsureSelectionBadgeWindow()
        {
            if (_captured == null || _isDisposed || _isEnding) return null;
            if (_selectionBadgeWindow != null && !_selectionBadgeWindow.IsDisposed)
                return _selectionBadgeWindow;

            _selectionBadgeWindow = new ScreenshotSelectionBadgeWindow(_captured.Topology);
            _selectionBadgeWindow.PreviewSdrLayerChanged += (s, previewSdr) =>
            {
                _previewSdrLayer = previewSdr;
                if ((_activeTool == ScreenshotToolMode.ColorPicker || IsAutoColorPickerPreviewActive()) &&
                    IsColorPickerOverlayVisible)
                {
                    bool isDedicated = _activeTool == ScreenshotToolMode.ColorPicker;
                    UpdateColorPickerAt(GetVirtualCursorPx(), Cursor.Position, showDetail: false, showClickForDetailHint: isDedicated);
                }
                RequestRenderAllScreens();
            };
            _selectionBadgeWindow.BoundsUpdated += (s, e) =>
            {
                if (_hasSelection && _toolbarWindow != null && !_toolbarWindow.IsDisposed && _toolbarWindow.Visible)
                {
                    _toolbarWindow.PositionNearSelection(_selectionVirtualPx);
                }
            };
            _selectionBadgeWindow.PointerHovered += (s, e) =>
            {
                if (_dragMode != DragMode.ResizingSelection && _dragMode != DragMode.SelectingRegion)
                    HideColorPickerPopupOnly();
            };
            return _selectionBadgeWindow;
        }

        private ScreenshotToolbarWindow EnsureToolbarWindow()
        {
            if (_captured == null || _isDisposed || _isEnding) return null;
            if (_toolbarWindow != null && !_toolbarWindow.IsDisposed)
                return _toolbarWindow;

            _toolbarWindow = new ScreenshotToolbarWindow(_captured.Topology, _toolSettings, GetSelectedAnnotationOfKind)
            {
                GetAvoidScreenBounds = () => _selectionBadgeWindow?.CurrentScreenBounds
            };
            var tp = _toolbarWindow.ToolbarPage;
            tp.PointerHovered += (s, e) =>
            {
                if (_dragMode != DragMode.ResizingSelection && _dragMode != DragMode.SelectingRegion)
                    HideColorPickerPopupOnly();
            };
            tp.ToolChanged += (s, tool) => SwitchTool(tool);
            tp.ActiveAnnotationStyleEdited += (s, ann) =>
            {
                if (ann.Kind == AnnotationKind.Text)
                {
                    var sz = VectorAnnotationRenderer.MeasureTextSize(_device, ann, (float)Math.Max(120, _captured.PixelWidth - ann.X));
                    ann.Width = sz.Width;
                    ann.Height = sz.Height;
                }
                RequestRenderAllScreens();
            };
            tp.EraseAllRequested += (s, e) =>
            {
                CommitTextEditingIfActive();
                if (_session.DryStrokeContainer.GetStrokes().Count > 0 || _session.VectorAnnotations.Count > 0)
                {
                    _session.ClearAllContent();
                    _selectedAnnotation = null;
                    _hoveredTextAnnotation = null;
                    PushSnapshot("清除全部");
                    RequestRenderAllScreens();
                }
            };
            tp.UndoRequested += (s, e) => PerformUndo();
            tp.RedoRequested += (s, e) => PerformRedo();
            tp.PinRequested += (s, e) => CompletePinToScreen();
            tp.OpenInEditorRequested += (s, e) => CompleteOpenInEditor();
            tp.SaveRequested += async (s, e) => await CompleteSaveAsync();
            tp.CancelRequested += (s, e) => DeferEndSession();
            tp.CompleteRequested += (s, e) => { _ = CompleteCopyToClipboardAsync(); };
            tp.TextConfigPanelClosed += (s, e) =>
            {
                if (_editingTextAnnotation != null)
                {
                    _activeImeWindow?.FocusImeIfVisible();
                }
            };
            return _toolbarWindow;
        }

        private void ShowToolbarForSelection()
        {
            EnsureSelectionBadgeWindow()?.UpdateSelection(_selectionVirtualPx);
            var tb = EnsureToolbarWindow();
            if (tb == null || tb.IsDisposed) return;
            tb.ShowNearSelection(_selectionVirtualPx, force: true);
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                _screenWindows[i].LockZOrderBelowPopups = true;
            }
            EnsureFloatingWindowsOnTop();
            UpdateUndoRedoButtons();
        }

        private InkStroke BuildLiveInkStroke()
        {
            if (_liveInkPoints.Count == 0 || _liveInkAttrs == null)
                return null;

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(_liveInkAttrs);
            if (_liveInkPoints.Count == 1)
            {
                var p0 = _liveInkPoints[0];
                var p1 = new InkPoint(new Point(p0.Position.X + 0.5, p0.Position.Y), p0.Pressure);
                return builder.CreateStrokeFromInkPoints(new[] { p0, p1 }, Matrix3x2.Identity);
            }
            return builder.CreateStrokeFromInkPoints(_liveInkPoints, Matrix3x2.Identity);
        }

        private void PushLiveInkPreviewToAllScreens()
        {
            var stroke = BuildLiveInkStroke();
            if (stroke == null) return;
            bool isHl = _activeTool == ScreenshotToolMode.Highlighter;

            for (int i = 0; i < _screenWindows.Count; i++)
            {
                var w = _screenWindows[i];
                bool previewSdrOnHdr = _previewSdrLayer && w.Monitor.ColorState != null && w.Monitor.ColorState.IsHdrDisplay;
                float gain;
                if (previewSdrOnHdr)
                {
                    gain = 1.0f;
                }
                else
                {
                    var colorInfo = ScreenshotScreenWindow.ResolveSliceColorInfo(w.Monitor.ColorState);
                    gain = ImageEditorPipeline.ComputeInkWhiteGain(colorInfo, w.Monitor.ColorState);
                }
                w.UpdateLiveInkPreview(stroke, isHl, gain);
            }
            RequestRenderAllScreens();
        }

        private bool TryEraseAt(Point p0, Point p1, double tolPx)
        {
            bool c1 = _session.EraseDryStrokesWithLine(p0, p1);
            bool c2 = _session.EraseAnnotationsWithSegment(p0, p1, tolPx);
            if (c1 || c2)
            {
                if (_selectedAnnotation != null && !_session.VectorAnnotations.Contains(_selectedAnnotation))
                {
                    _selectedAnnotation = null;
                }
                if (_hoveredTextAnnotation != null && !_session.VectorAnnotations.Contains(_hoveredTextAnnotation))
                {
                    _hoveredTextAnnotation = null;
                }
                RequestRenderAllScreens();
                return true;
            }
            return false;
        }

        private void BeginTextEditing(ScreenshotScreenWindow hostWin, VectorAnnotation ann)
        {
            _editingTextAnnotation = ann;
            _session.EditingAnnotationId = ann.Id;
            _activeImeWindow = hostWin;
            _textSelStart = (ann.Text ?? string.Empty).Length;
            _textSelLength = 0;
            _isImeFocused = true;
            _textCaretVisible = true;
            _caretTimer?.Start();
            hostWin.BeginImeEditing(ann, hostWin.Monitor.DpiScale);
            RequestRenderAllScreens();
        }

        public void OnImeFocusChanged(bool focused)
        {
            _isImeFocused = focused;
            if (focused)
            {
                _textCaretVisible = true;
                if (_editingTextAnnotation != null)
                {
                    _caretTimer?.Start();
                }
            }
            else
            {
                _textCaretVisible = false;
                _caretTimer?.Stop();
            }
            RequestRenderAllScreens();
        }

        public void OnImeTextChanged(string text, int selStart, int selLength)
        {
            if (_editingTextAnnotation == null) return;
            _editingTextAnnotation.Text = text ?? string.Empty;
            _textSelStart = selStart;
            _textSelLength = selLength;
            _textCaretVisible = true;
            var sz = VectorAnnotationRenderer.MeasureTextSize(_device, _editingTextAnnotation, (float)Math.Max(120, _captured.PixelWidth - _editingTextAnnotation.X));
            _editingTextAnnotation.Width = sz.Width;
            _editingTextAnnotation.Height = sz.Height;
            _activeImeWindow?.SyncImeTextBounds(_editingTextAnnotation, _activeImeWindow.Monitor.DpiScale);
            RequestRenderAllScreens();
        }

        public void OnImeSelectionChanged(int selStart, int selLength)
        {
            if (_editingTextAnnotation == null) return;
            _textSelStart = selStart;
            _textSelLength = selLength;
            _textCaretVisible = true;
            RequestRenderAllScreens();
        }

        public void CommitTextEditingIfActive()
        {
            if (_editingTextAnnotation == null) return;
            _caretTimer?.Stop();
            var item = _editingTextAnnotation;
            _editingTextAnnotation = null;
            _session.EditingAnnotationId = null;
            _activeImeWindow?.EndImeEditing();
            _activeImeWindow = null;
            _isImeFocused = false;
            _textCaretVisible = false;

            if (string.IsNullOrWhiteSpace(item.Text))
            {
                _session.VectorAnnotations.Remove(item);
                if (ReferenceEquals(_selectedAnnotation, item)) _selectedAnnotation = null;
                if (ReferenceEquals(_hoveredTextAnnotation, item)) _hoveredTextAnnotation = null;
            }
            else
            {
                if (ReferenceEquals(_selectedAnnotation, item)) _selectedAnnotation = null;
                if (ReferenceEquals(_hoveredTextAnnotation, item)) _hoveredTextAnnotation = null;
                PushSnapshot("编辑文字");
            }
            RequestRenderAllScreens();
        }

        private void PerformUndo()
        {
            CommitTextEditingIfActive();
            if (_session.UndoHistory.TryUndo(out var snap) && snap != null)
            {
                _selectedAnnotation = null;
                _hoveredTextAnnotation = null;
                _session.RestoreSnapshot(snap, null, _captured.PixelWidth, _captured.PixelHeight, _device, out _, out _);
                RequestRenderAllScreens();
            }
        }

        private void PerformRedo()
        {
            CommitTextEditingIfActive();
            if (_session.UndoHistory.TryRedo(out var snap) && snap != null)
            {
                _selectedAnnotation = null;
                _hoveredTextAnnotation = null;
                _session.RestoreSnapshot(snap, null, _captured.PixelWidth, _captured.PixelHeight, _device, out _, out _);
                RequestRenderAllScreens();
            }
        }

        private void UpdateColorPickerAt(Point vPt, System.Drawing.Point screenPt, bool showDetail = false, bool showClickForDetailHint = true)
        {
            byte[] fp16Bytes = _captured.EnsureRawFp16Bytes();
            int imgW = _captured.PixelWidth;
            int imgH = _captured.PixelHeight;

            int px = Math.Max(0, Math.Min(imgW - 1, (int)Math.Floor(vPt.X)));
            int py = Math.Max(0, Math.Min(imgH - 1, (int)Math.Floor(vPt.Y)));
            MagnifierSelectionBoundaryOverlay? selBoundary = null;
            bool isResizing = _activeTool == ScreenshotToolMode.Select && _dragMode == DragMode.ResizingSelection;
            bool isDraggingNew = _activeTool == ScreenshotToolMode.Select &&
                                 _dragMode == DragMode.SelectingRegion &&
                                 _hasSelection &&
                                 _selectionVirtualPx.Width >= 1.0 &&
                                 _selectionVirtualPx.Height >= 1.0;

            if (isResizing || isDraggingNew)
            {
                bool pinLeft, pinRight, pinTop, pinBottom;
                if (isResizing)
                {
                    bool hasL = (_selectionHandleMask & 1) != 0;
                    bool hasT = (_selectionHandleMask & 2) != 0;
                    bool hasR = (_selectionHandleMask & 4) != 0;
                    bool hasB = (_selectionHandleMask & 8) != 0;
                    if (!_hasResizingSelectionMoved)
                    {
                        // 刚在缩放抓手上按下时锁定抓手对应边，防止命中容差偏出引发误翻转
                        pinLeft = hasL;
                        pinRight = hasR;
                        pinTop = hasT;
                        pinBottom = hasB;
                    }
                    else
                    {
                        pinLeft = (hasL && vPt.X <= _dragOrigSelection.Right) || (hasR && vPt.X < _dragOrigSelection.Left);
                        pinRight = (hasR && vPt.X >= _dragOrigSelection.Left) || (hasL && vPt.X > _dragOrigSelection.Right);
                        pinTop = (hasT && vPt.Y <= _dragOrigSelection.Bottom) || (hasB && vPt.Y < _dragOrigSelection.Top);
                        pinBottom = (hasB && vPt.Y >= _dragOrigSelection.Top) || (hasT && vPt.Y > _dragOrigSelection.Bottom);
                    }
                }
                else
                {
                    pinLeft = vPt.X < _dragStartVirtualPx.X;
                    pinRight = !pinLeft;
                    pinTop = vPt.Y < _dragStartVirtualPx.Y;
                    pinBottom = !pinTop;
                }

                int magScale = MicroWinUI.Settings.AppSettingsStore.Instance.GetColorPickerMagnifierScale();
                ColorPickerMagnifierRenderer.ComputeSelectionResizeSamplePixel(
                    px, py, _selectionVirtualPx, imgW, imgH,
                    pinLeft, pinRight, pinTop, pinBottom, out px, out py);
                selBoundary = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                    px, py, _selectionVirtualPx, imgW, imgH, lineThickness: 2.0, cellSize: magScale);
            }

            var analysis = _captured.Topology.AnalyzeSelectionRegion(new Rect(px, py, 1, 1));
            var disp = analysis.EffectiveDisplayState;
            var peakMode = ColorPickerPreferences.CurrentPeakMode;

            bool useSdrLayer = _previewSdrLayer && disp != null && disp.IsHdrDisplay;

            var sample = ColorSampler.SamplePixelFromFp16(
                fp16Bytes, imgW, imgH, px, py,
                FullCaptureColorInfo, disp, previewSdrLayer: useSdrLayer, peakMode);
            var grid = ColorSampler.BuildMagnifierWorkingLinearBufferFromFp16(
                fp16Bytes, imgW, imgH, px, py,
                FullCaptureColorInfo, disp, previewSdrLayer: useSdrLayer, reuseBuffer: _magnifierLinearReuseBuf);

            _lastSampledPixel = sample;

            var targetWin = FindScreenWindowAtScreenPoint(screenPt);
            if (_activeColorPickerScreenWindow != null &&
                !ReferenceEquals(_activeColorPickerScreenWindow, targetWin) &&
                !_activeColorPickerScreenWindow.IsDisposed)
            {
                _activeColorPickerScreenWindow.HideColorPickerOverlay();
            }
            _activeColorPickerScreenWindow = targetWin;
            targetWin?.UpdateColorPickerOverlay(
                screenPt,
                sample,
                grid,
                FullCaptureColorInfo,
                disp,
                ColorPickerPreferences.CurrentFormat,
                peakMode,
                previewSdrLayer: useSdrLayer,
                showClickForDetailHint: showClickForDetailHint,
                selectionBoundary: selBoundary,
                avoidScreenRects: BuildColorPickerAvoidScreenRects());

            if (showDetail && showClickForDetailHint)
            {
                if (_colorDetailWindow == null || _colorDetailWindow.IsDisposed)
                {
                    _colorDetailWindow = new ColorDetailWindow(_device);
                }
                bool wasDetailVisible = _colorDetailWindow.Visible;
                _colorDetailWindow.UpdateColor(sample, FullCaptureColorInfo, disp, peakMode, previewSdrLayer: useSdrLayer);
                if (!wasDetailVisible)
                {
                    _colorDetailWindow.PositionNearScreenPoint(screenPt);
                    _colorDetailWindow.ShowNoActivate(null);
                    _colorDetailWindow.PositionNearScreenPoint(screenPt);
                    EnsureFloatingWindowsOnTop();
                }
            }
        }

        private bool HandleShortcutKey(VirtualKey key, bool wasKeyDown)
        {
            key = ShortcutKeyDeduplicator.NormalizeKey(key);
            bool ctrlDown = (Control.ModifierKeys & Keys.Control) == Keys.Control;
            bool shiftDown = (Control.ModifierKeys & Keys.Shift) == Keys.Shift;

            if (key == VirtualKey.Escape)
            {
                if (_toolbarWindow != null && !_toolbarWindow.IsDisposed)
                {
                    if (_toolbarWindow.ToolbarPage.DismissActiveCustomColorFlyout())
                        return true;
                    if (_toolbarWindow.ToolbarPage.DismissAllOpenFlyouts())
                        return true;
                }
                if (_editingTextAnnotation != null)
                {
                    CommitTextEditingIfActive();
                    return true;
                }
                EndSession();
                return true;
            }

            if (_editingTextAnnotation != null)
                return false;

            if (key == VirtualKey.Enter && _hasSelection && !ctrlDown)
            {
                _ = CompleteCopyToClipboardAsync();
                return true;
            }

            if (ctrlDown && key == VirtualKey.Z && !shiftDown)
            {
                if (_shortcutDedup.IsDuplicate(key, ctrlDown, shiftDown)) return true;
                _shortcutDedup.RecordHandled(key, ctrlDown, shiftDown);
                PerformUndo();
                return true;
            }
            if (ctrlDown && ((key == VirtualKey.Z && shiftDown) || (key == VirtualKey.Y && !shiftDown)))
            {
                if (_shortcutDedup.IsDuplicate(key, ctrlDown, shiftDown)) return true;
                _shortcutDedup.RecordHandled(key, ctrlDown, shiftDown);
                PerformRedo();
                return true;
            }
            if (key == VirtualKey.Delete && _selectedAnnotation != null)
            {
                if (ReferenceEquals(_hoveredTextAnnotation, _selectedAnnotation))
                    _hoveredTextAnnotation = null;
                _session.VectorAnnotations.Remove(_selectedAnnotation);
                _selectedAnnotation = null;
                PushSnapshot("删除标注");
                RequestRenderAllScreens();
                return true;
            }

            bool colorPickerActive =
                (_activeTool == ScreenshotToolMode.ColorPicker || IsAutoColorPickerPreviewActive()) &&
                _lastSampledPixel != null &&
                IsColorPickerOverlayVisible &&
                !wasKeyDown;

            if (colorPickerActive)
            {
                if (key == VirtualKey.Shift)
                {
                    var fmt = ColorPickerPreferences.CycleNext();
                    _activeColorPickerScreenWindow?.UpdateColorPickerFormatOnly(fmt);
                    return true;
                }
                if (key == VirtualKey.Tab && !ctrlDown)
                {
                    var peak = ColorPickerPreferences.CycleNextPeakMode();
                    if (_activeTool == ScreenshotToolMode.ColorPicker)
                    {
                        _colorDetailWindow?.SetPeakMode(peak);
                    }
                    UpdateColorPickerAt(
                        GetVirtualCursorPx(),
                        Cursor.Position,
                        showDetail: false,
                        showClickForDetailHint: _activeTool == ScreenshotToolMode.ColorPicker);
                    return true;
                }
                if (key == VirtualKey.C)
                {
                    string txt = ctrlDown
                        ? _lastSampledPixel.FormatLuminanceValue()
                        : _lastSampledPixel.FormatByMode(ColorPickerPreferences.CurrentFormat);
                    ColorDetailWindow.TrySetClipboardText(txt);
                    return true;
                }
            }

            return false;
        }

        private LoadedImageDocument ExportSelection(
            out List<InkStroke> strokes,
            out List<long> zOrders,
            out List<VectorAnnotation> annotations,
            out DisplayColorState effectiveDisplay,
            bool createGpuBitmap = true)
        {
            CommitTextEditingIfActive();
            byte[] fp16Bytes = _captured.EnsureRawFp16Bytes();
            var analysis = _captured.Topology.AnalyzeSelectionRegion(_selectionVirtualPx);
            effectiveDisplay = analysis.EffectiveDisplayState;

            var userSettings = AppSettingsStore.Instance.GetSettingsSnapshot();
            var normMode = userSettings.CrossScreenSdrWhiteNormalizationMode;
            var normPlan = _captured.Topology.BuildCrossScreenNormalizationPlan(
                _selectionVirtualPx,
                analysis,
                normMode,
                userSettings.CrossScreenNormalizeHdrMonitors);

            if (normPlan.IsApplied && effectiveDisplay != null && effectiveDisplay.IsHdrDisplay &&
                (normPlan.NormalizedHdrMonitors || normMode == CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite))
            {
                effectiveDisplay = new DisplayColorState
                {
                    ColorKind = effectiveDisplay.ColorKind,
                    SdrWhiteLevelInNits = normPlan.TargetSdrWhiteNits,
                    MaxLuminanceInNits = effectiveDisplay.MaxLuminanceInNits,
                    MinLuminanceInNits = effectiveDisplay.MinLuminanceInNits,
                    LogicalDpi = effectiveDisplay.LogicalDpi,
                    RawPixelsPerViewPixel = effectiveDisplay.RawPixelsPerViewPixel
                };
            }

            return _session.ExportSubRegionFromFp16(
                fp16Bytes,
                _captured.PixelWidth,
                _captured.PixelHeight,
                _selectionVirtualPx,
                analysis.IsPureSdrRegion,
                _device,
                out strokes,
                out zOrders,
                out annotations,
                createGpuBitmap,
                normPlan);
        }

        private async Task CompleteCopyToClipboardAsync()
        {
            if (_isEnding || _isCompletingCopy || !_hasSelection || _captured == null) return;
            _isCompletingCopy = true;

            try { _toolbarWindow?.Hide(); } catch { }
            try { _selectionBadgeWindow?.Hide(); } catch { }
            try { HideColorPickerPopupOnly(); } catch { }
            try { _colorDetailWindow?.Hide(); } catch { }

            try
            {
                using (var subDoc = ExportSelection(out var strokes, out var zOrders, out var anns, out var disp, createGpuBitmap: false))
                {
                    // 先行隐藏全部覆盖窗并恢复光标，使用户瞬间脱离冻结画面回到桌面，再后台完成编码与写剪贴板
                    for (int i = 0; i < _screenWindows.Count; i++)
                    {
                        try
                        {
                            var w = _screenWindows[i];
                            w.LockZOrderBelowPopups = false;
                            w.SetCursorType(CoreCursorType.Arrow);
                            if (!w.IsDisposed && w.Visible) w.Hide();
                        }
                        catch { }
                    }

                    await ImageSaveHelper.CopyDocumentToClipboardAsync(
                        subDoc, strokes, zOrders, anns, subDoc.PixelWidth, subDoc.PixelHeight, disp, _device);
                }
            }
            catch (Exception ex)
            {
                string logPath = Program.LogExceptionOnly("CompleteCopyToClipboardAsync", ex);
                string msg = $"复制截图到剪贴板失败:\n{ex.Message}";
                if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                MessageBox.Show(msg, "复制错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _isCompletingCopy = false;
            }
            DeferEndSession();
        }

        private void CompletePinToScreen()
        {
            if (_isEnding || _isCompletingCopy || !_hasSelection || _captured == null) return;

            LoadedImageDocument bakedDoc = null;
            System.Drawing.Rectangle screenBounds;
            try
            {
                int sx = _captured.Topology.VirtualLeft + (int)Math.Round(_selectionVirtualPx.Left);
                int sy = _captured.Topology.VirtualTop + (int)Math.Round(_selectionVirtualPx.Top);
                int sw = Math.Max(1, (int)Math.Round(_selectionVirtualPx.Width));
                int sh = Math.Max(1, (int)Math.Round(_selectionVirtualPx.Height));
                screenBounds = new System.Drawing.Rectangle(sx, sy, sw, sh);

                using (var subDoc = ExportSelection(out var strokes, out var zOrders, out var anns, out var disp, createGpuBitmap: false))
                {
                    float[] hdrOrMain = ImageEditorPipeline.CompositeInkToLinearRgba(
                        subDoc, strokes, subDoc.PixelWidth, subDoc.PixelHeight, disp, _device, anns, zOrders);

                    var outFormat = subDoc.OriginalFormat;
                    var outColorInfo = subDoc.ColorInfo;

                    // 若选区不包含超过 SDR 白点的真实 HDR 高光，自动降级归一化为标准 SDR 贴图，防止跨屏过曝
                    if (outColorInfo.IsHdr && outColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits)
                    {
                        float refWhite = ImageEditorPipeline.ResolveSdrReferenceWhiteNits(subDoc.SdrLayerSettings, disp);
                        if (!ImageEditorPipeline.ContainsHdrContent(hdrOrMain, LuminanceReference.HdrAbsolute80Nits, refWhite))
                        {
                            ImageEditorPipeline.NormalizeAbsoluteSdrPixelsInPlace(hdrOrMain, refWhite);
                            outFormat = ImageFileFormat.Png;
                            outColorInfo = new ImageColorInfo
                            {
                                Kind = ColorEncodingKind.Srgb,
                                LuminanceReference = LuminanceReference.SdrRelative,
                                IsHdr = false
                            };
                        }
                    }

                    // 贴图无需预先烘焙并常驻整张 SDR 层 float[]（保存/复制时按默认参数实时生成，节省 50% 贴图常驻内存与创建时间）
                    bakedDoc = new LoadedImageDocument(
                        outFormat,
                        subDoc.PixelWidth,
                        subDoc.PixelHeight,
                        hdrOrMain,
                        outColorInfo,
                        _device)
                    {
                        DpiX = subDoc.DpiX,
                        DpiY = subDoc.DpiY,
                        ExifBytes = subDoc.ExifBytes,
                        HasAlpha = subDoc.HasAlpha
                    };
                }
            }
            catch (Exception ex)
            {
                bakedDoc?.Dispose();
                string logPath = Program.LogExceptionOnly("CompletePinToScreen", ex);
                string msg = $"创建贴图失败:\n{ex.Message}";
                if (!string.IsNullOrEmpty(logPath)) msg += $"\n\n详细日志已写入:\n{logPath}";
                MessageBox.Show(msg, "贴图错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var handler = PinToScreenRequested;
            DeferEndSession(() => handler?.Invoke(this, (bakedDoc, screenBounds)));
        }

        private async Task CompleteSaveAsync()
        {
            if (!_hasSelection || _captured == null) return;
            _isSavingDialogOpen = true;
            for (int i = 0; i < _screenWindows.Count; i++)
            {
                _screenWindows[i].LockZOrderBelowPopups = false;
            }
            try
            {
                using (var subDoc = ExportSelection(out var strokes, out var zOrders, out var anns, out var disp, createGpuBitmap: false))
                {
                    string stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
                    var res = await ImageSaveHelper.SaveDocumentInteractiveAsync(
                        _toolbarWindow,
                        subDoc,
                        strokes,
                        zOrders,
                        anns,
                        subDoc.PixelWidth,
                        subDoc.PixelHeight,
                        disp,
                        _device,
                        $"Screenshot_{stamp}");
                    if (res.Saved)
                    {
                        EndSession();
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"保存截图失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _isSavingDialogOpen = false;
                if (!_isEnding && !_isDisposed)
                {
                    for (int i = 0; i < _screenWindows.Count; i++)
                    {
                        _screenWindows[i].LockZOrderBelowPopups = true;
                    }
                    EnsureFloatingWindowsOnTop();
                }
            }
        }

        private void CompleteOpenInEditor()
        {
            if (_isEnding || !_hasSelection || _captured == null) return;
            var subDoc = ExportSelection(out var strokes, out var zOrders, out var anns, out _);
            var handler = OpenInEditorRequested;
            // 脱离 XAML 工具栏按钮 Click 同步调用栈后再销毁截图窗口并打开编辑器，避免 Win10 XAML Island 访问冲突
            DeferEndSession(() => handler?.Invoke(this, (subDoc, strokes, zOrders, anns)));
        }

        private void DeferEndSession(Action afterDisposed = null)
        {
            if (_isEnding) return;
            _isEnding = true;
            _pendingColorPickerUpdate = false;
            _pendingSelectionChromeSync = false;

            try { _toolbarWindow?.Hide(); } catch { }
            try { _selectionBadgeWindow?.Hide(); } catch { }
            try { HideColorPickerPopupOnly(); } catch { }
            try { _colorDetailWindow?.Hide(); } catch { }

            var deferTimer = new Timer { Interval = 1 };
            deferTimer.Tick += (s, e) =>
            {
                deferTimer.Stop();
                deferTimer.Dispose();
                Dispose();
                SessionEnded?.Invoke(this, EventArgs.Empty);
                afterDisposed?.Invoke();
            };
            deferTimer.Start();
        }

        #region 命中测试辅助

        private int HitTestSelectionHandles(Point pt, double tol)
        {
            if (!_hasSelection) return 0;
            var r = _selectionVirtualPx;
            int mask = 0;
            if (Math.Abs(pt.X - r.Left) <= tol && pt.Y >= r.Top - tol && pt.Y <= r.Bottom + tol) mask |= 1;
            if (Math.Abs(pt.X - r.Right) <= tol && pt.Y >= r.Top - tol && pt.Y <= r.Bottom + tol) mask |= 4;
            if (Math.Abs(pt.Y - r.Top) <= tol && pt.X >= r.Left - tol && pt.X <= r.Right + tol) mask |= 2;
            if (Math.Abs(pt.Y - r.Bottom) <= tol && pt.X >= r.Left - tol && pt.X <= r.Right + tol) mask |= 8;
            return mask;
        }

        private static CoreCursorType CursorForHandleMask(int mask)
        {
            if (mask == (1 | 2) || mask == (4 | 8)) return CoreCursorType.SizeNorthwestSoutheast;
            if (mask == (4 | 2) || mask == (1 | 8)) return CoreCursorType.SizeNortheastSouthwest;
            if ((mask & (1 | 4)) != 0) return CoreCursorType.SizeWestEast;
            return CoreCursorType.SizeNorthSouth;
        }

        private static int HitTestArrowHandles(VectorAnnotation ann, Point pt, double tol)
        {
            var mid = ann.GetEffectiveMidPoint();
            if (Dist(pt, new Point(ann.StartX, ann.StartY)) <= tol) return 0;
            if (Dist(pt, mid) <= tol) return 1;
            if (Dist(pt, new Point(ann.EndX, ann.EndY)) <= tol) return 2;
            return -1;
        }

        private static int HitTestBoxHandles(VectorAnnotation ann, Point pt, double tol)
        {
            double l = ann.X, t = ann.Y, r = ann.X + ann.Width, b = ann.Y + ann.Height;
            double mx = (l + r) * 0.5, my = (t + b) * 0.5;
            var pts = new[] { new Point(l, t), new Point(mx, t), new Point(r, t), new Point(r, my), new Point(r, b), new Point(mx, b), new Point(l, b), new Point(l, my) };
            for (int i = 0; i < pts.Length; i++)
            {
                if (Dist(pt, pts[i]) <= tol) return i;
            }
            return -1;
        }

        private static int HitTestRectCornerArcs(VectorAnnotation ann, Point pt, double dpiScale)
        {
            return AnnotationInteractionGeometry.HitTestRectCornerArcs(
                new Rect(ann.X, ann.Y, ann.Width, ann.Height),
                pt,
                dpiScale);
        }

        private static double ClampMovePosition(double desired, double itemSize, double canvasSize)
        {
            if (itemSize <= canvasSize)
                return Math.Max(0.0, Math.Min(canvasSize - itemSize, desired));
            return Math.Max(canvasSize - itemSize, Math.Min(0.0, desired));
        }

        private static CoreCursorType CursorForBoxHandle(int idx) => idx switch
        {
            0 or 4 => CoreCursorType.SizeNorthwestSoutheast,
            2 or 6 => CoreCursorType.SizeNortheastSouthwest,
            1 or 5 => CoreCursorType.SizeNorthSouth,
            _ => CoreCursorType.SizeWestEast
        };

        private VectorAnnotation FindTopAnnotationOfTool(ScreenshotToolMode tool, Point pt, double tol)
        {
            AnnotationKind target = tool switch
            {
                ScreenshotToolMode.Rectangle => AnnotationKind.Rectangle,
                ScreenshotToolMode.Ellipse => AnnotationKind.Ellipse,
                ScreenshotToolMode.Text => AnnotationKind.Text,
                ScreenshotToolMode.Arrow => AnnotationKind.Arrow,
                _ => AnnotationKind.Rectangle
            };

            for (int i = _session.VectorAnnotations.Count - 1; i >= 0; i--)
            {
                var a = _session.VectorAnnotations[i];
                if (a != null && a.Kind == target && a.IntersectsSegment(pt, pt, tol))
                    return a;
            }
            return null;
        }

        private static void SnapArrowAngle(double startX, double startY, ref double endX, ref double endY)
        {
            double dx = endX - startX;
            double dy = endY - startY;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3) return;
            double angle = Math.Atan2(dy, dx);
            double snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            endX = startX + Math.Cos(snapped) * len;
            endY = startY + Math.Sin(snapped) * len;
        }

        private static double Dist(Point a, Point b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        #endregion

        private sealed class ScreenshotKeyFilter : IMessageFilter
        {
            private readonly ScreenshotSessionController _owner;
            private const int WM_KEYDOWN = 0x0100;
            private const int WM_KEYUP = 0x0101;
            private const int WM_SYSKEYDOWN = 0x0104;
            private const int WM_SYSKEYUP = 0x0105;

            public ScreenshotKeyFilter(ScreenshotSessionController owner) => _owner = owner;

            public bool PreFilterMessage(ref Message m)
            {
                bool isDown = m.Msg == WM_KEYDOWN || m.Msg == WM_SYSKEYDOWN;
                bool isUp = m.Msg == WM_KEYUP || m.Msg == WM_SYSKEYUP;
                if (!isDown && !isUp) return false;

                VirtualKey key = (int)m.WParam switch
                {
                    0x1B => VirtualKey.Escape,
                    0x0D => VirtualKey.Enter,
                    0x09 => VirtualKey.Tab,
                    0x10 or 0xA0 or 0xA1 => VirtualKey.Shift,
                    0x43 => VirtualKey.C,
                    0x59 => VirtualKey.Y,
                    0x5A => VirtualKey.Z,
                    0x2E => VirtualKey.Delete,
                    _ => VirtualKey.None
                };
                if (key == VirtualKey.None) return false;

                if (isUp)
                {
                    _owner._shortcutDedup.NotifyKeyUp(key);
                    return false;
                }

                if (_owner._isSavingDialogOpen)
                    return false;

                bool wasDown = (m.LParam.ToInt64() & 0x40000000L) != 0;
                return _owner.HandleShortcutKey(key, wasDown);
            }
        }

        public void EndSession()
        {
            if (_isEnding) return;
            _isEnding = true;
            Dispose();
            SessionEnded?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _isEnding = true;

            StopRenderHook();
            _pendingColorPickerUpdate = false;
            _pendingSelectionChromeSync = false;
            _caretTimer?.Stop();
            _caretTimer = null;

            if (_keyFilter != null)
            {
                System.Windows.Forms.Application.RemoveMessageFilter(_keyFilter);
                _keyFilter = null;
            }

            if (_colorDetailWindow != null)
            {
                if (!_colorDetailWindow.IsDisposed) _colorDetailWindow.Close();
                _colorDetailWindow.Dispose();
                _colorDetailWindow = null;
            }

            _activeColorPickerScreenWindow = null;

            if (_selectionBadgeWindow != null)
            {
                if (!_selectionBadgeWindow.IsDisposed) _selectionBadgeWindow.Close();
                _selectionBadgeWindow.Dispose();
                _selectionBadgeWindow = null;
            }

            if (_toolbarWindow != null)
            {
                if (!_toolbarWindow.IsDisposed) _toolbarWindow.Close();
                _toolbarWindow.Dispose();
                _toolbarWindow = null;
            }

            _windowSnapshot = null;
            _activeSnapGuides = null;
            _isHoverSnapAnimating = false;
            _hoverSnapDisplayRectVirtualPx = new Rect(0, 0, 0, 0);

            for (int i = 0; i < _screenWindows.Count; i++)
            {
                var w = _screenWindows[i];
                if (!w.IsDisposed) w.Close();
                w.Dispose();
            }
            _screenWindows.Clear();

            _captured?.Dispose();
            _captured = null;

            _session.ClearAllContent();
            _session.UndoHistory.Clear();
            _selectedAnnotation = null;
            _hoveredTextAnnotation = null;
            _editingTextAnnotation = null;
            _dragTargetVector = null;
            _lastSampledPixel = null;
            _liveInkPoints.Clear();
            _liveInkAttrs = null;

            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null)
                {
                    cw.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0);
                }
            }
            catch { }
        }
    }
}

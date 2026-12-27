using Microsoft.Graphics.Canvas;
using MicroWinUI.Rendering;
using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace MicroWinUI
{
    public sealed partial class AnnotationOverlayControl : UserControl
    {
        public event EventHandler AnnotationsChanged;
        public event EventHandler<string> AnnotationEditCommitted;
        public event EventHandler<Guid?> EditingAnnotationChanged;
        public event EventHandler<VectorAnnotation> SelectionChanged;

        private IList<VectorAnnotation> _annotations;
        private Func<AnnotationKind, VectorAnnotation> _templateFactory;
        private CanvasDevice _canvasDevice;

        private AnnotationKind? _activeTool;
        private double _logicalWidth = 1.0;
        private double _logicalHeight = 1.0;
        private int _pixelWidth = 1;
        private int _pixelHeight = 1;
        private double _zoomFactor = 1.0;

        private VectorAnnotation _selectedAnnotation;
        private VectorAnnotation _hoveredTextAnnotation;
        private VectorAnnotation _editingTextAnnotation;

        // 交互状态
        private bool _isCreating = false;
        private Point _createStartPx;
        private VectorAnnotation _creatingAnnotation;

        private bool _isMoving = false;
        private FrameworkElement _moveCaptureElement;
        private VectorAnnotation _movingTarget;
        private Point _moveStartPx;
        private double _moveOrigX, _moveOrigY;
        private double _moveOrigStartX, _moveOrigStartY, _moveOrigEndX, _moveOrigEndY;
        private double _moveOrigMidX, _moveOrigMidY;
        private bool _moveOrigHasCustomMid;
        private Rect _moveOrigBounds;

        // 8 把手缩放锚点（支持翻转）
        private double _thumbAnchorX, _thumbAnchorY;
        private double _thumbStartActiveX, _thumbStartActiveY;
        private double _thumbTotalDeltaX, _thumbTotalDeltaY;
        private double _thumbOrigX, _thumbOrigY, _thumbOrigW, _thumbOrigH;
        private bool _thumbMovesX, _thumbMovesY;

        // 椭圆 4 角外部弧线圆角控制器拖动状态
        private bool _isDraggingCornerArc = false;
        private string _cornerArcTag;
        private Point _cornerArcStartUi;
        private float _cornerArcInitialRatio;

        // 箭头尾 / 中 / 头把手拖动状态
        private string _arrowThumbTag;
        private double _arrowThumbOrigStartX, _arrowThumbOrigStartY;
        private double _arrowThumbOrigEndX, _arrowThumbOrigEndY;
        private double _arrowThumbOrigMidX, _arrowThumbOrigMidY;
        private bool _arrowThumbOrigHasCustomMid;
        private double _arrowThumbTotalDx, _arrowThumbTotalDy;

        // 文字编辑提交对比快照（区分新建与修改，确保无改动不污染撤销栈）
        private bool _editingTextIsNew = false;
        private VectorAnnotation _editingTextBeforeSnapshot = null;

        // 文字右下角字号缩放把手状态
        private VectorAnnotation _resizingTextTarget;
        private Point? _lastTextResizeUiPos;
        private float _textResizeInitialFontSize;
        private double _textResizeInitialDiag;
        private double _textResizeOrigW, _textResizeOrigH;
        private double _textResizeTotalDx, _textResizeTotalDy;
        private double _textResizeStartPointerOffsetX, _textResizeStartPointerOffsetY;
        private bool _textResizeHasAbsoluteStart = false;

        // 内联文本框样式与把手缩放变换缓存（避免拖拽缩放时反复重载字体引擎或分配 Transform）
        private string _inlineTextFontFamilyName;
        private Color? _inlineTextColor;
        private double _lastAppliedHandleInvZ = double.NaN;

        private bool _isSyncingInlineTextBox = false;
        private bool _isPointerOverHandle = false;
        private bool _isPointerInsideCanvas = false;

        // 编辑态 DirectWrite 光标闪烁与选区状态
        private readonly DispatcherTimer _caretBlinkTimer;
        private bool _caretBlinkVisible = true;
        private bool _isInlineEditorFocused = false;
        private Brush _cachedSelectionAccentBrush;

        // 编辑态字号拖拽 VSync 帧合并与 RichEdit 冻结状态
        private bool _isTextResizing = false;
        private bool _textResizeFramePending = false;
        private bool _isTextResizeHooked = false;

        private const double ThumbSize = 14.0;
        private const double CornerArcSize = 20.0;
        private const double CornerArcOffset = 18.0;

        public VectorAnnotation SelectedAnnotation => _selectedAnnotation;
        public VectorAnnotation EditingTextAnnotation => _editingTextAnnotation;
        public bool IsEditingText => _editingTextAnnotation != null;

        public AnnotationOverlayControl()
        {
            this.InitializeComponent();
            this.RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);

            // 即使 Thumb 内部标记 Pointer 事件已处理，也持续追踪 RootGrid 坐标系下的真实指针位置，
            // 确保非编辑态拖放字号把手在文字框外部松手时可立即隐藏控制边框而不残留
            var trackResizePointer = new PointerEventHandler(TextResizeThumb_TrackPointerPosition);
            ThumbTextResize.AddHandler(UIElement.PointerPressedEvent, trackResizePointer, true);
            ThumbTextResize.AddHandler(UIElement.PointerMovedEvent, trackResizePointer, true);
            ThumbTextResize.AddHandler(UIElement.PointerReleasedEvent, trackResizePointer, true);

            _caretBlinkTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(530)
            };
            _caretBlinkTimer.Tick += CaretBlinkTimer_Tick;
        }

        public void Bind(
            IList<VectorAnnotation> annotations,
            Func<AnnotationKind, VectorAnnotation> templateFactory,
            CanvasDevice device)
        {
            _annotations = annotations;
            _templateFactory = templateFactory;
            _canvasDevice = device;
        }

        public void ConfigureCanvas(double logicalWidth, double logicalHeight, int pixelWidth, int pixelHeight)
        {
            _logicalWidth = Math.Max(1.0, logicalWidth);
            _logicalHeight = Math.Max(1.0, logicalHeight);
            _pixelWidth = Math.Max(1, pixelWidth);
            _pixelHeight = Math.Max(1, pixelHeight);
            RefreshOverlayVisuals();
        }

        public void SetZoomFactor(double zoomFactor)
        {
            double clamped = Math.Max(0.1, Math.Min(5.0, zoomFactor));
            if (Math.Abs(_zoomFactor - clamped) < 0.001)
                return;
            _zoomFactor = clamped;
            RefreshOverlayVisuals();
        }

        private double InvZoom => 1.0 / Math.Max(0.1, Math.Min(5.0, _zoomFactor));

        public void SetActiveTool(AnnotationKind? tool)
        {
            if (_activeTool == tool)
                return;

            CommitTextEditing();
            ClearSelection();
            _hoveredTextAnnotation = null;
            _isPointerInsideCanvas = false;
            _activeTool = tool;
            this.Visibility = tool.HasValue ? Visibility.Visible : Visibility.Collapsed;
            RefreshOverlayVisuals();
            UpdateDefaultCursor();
        }

        public void ClearSelection()
        {
            if (_selectedAnnotation != null)
            {
                _selectedAnnotation = null;
                SelectionChanged?.Invoke(this, null);
            }
            _hoveredTextAnnotation = null;
            RefreshOverlayVisuals();
        }

        public void ResetAllState()
        {
            StopTextResizeFrameLoop();
            StopCaretBlink();
            _isInlineEditorFocused = false;
            _isTextResizing = false;
            _textResizeFramePending = false;
            CommitTextEditing(commitChanges: false);
            _isCreating = false;
            _isMoving = false;
            _moveCaptureElement = null;
            _movingTarget = null;
            _resizingTextTarget = null;
            _lastTextResizeUiPos = null;
            _isDraggingCornerArc = false;
            _isPointerOverHandle = false;
            _isPointerInsideCanvas = false;
            _creatingAnnotation = null;
            bool hadSelection = _selectedAnnotation != null;
            _selectedAnnotation = null;
            _hoveredTextAnnotation = null;
            DragBadgeBorder.Visibility = Visibility.Collapsed;
            TextSelectionCanvas.Visibility = Visibility.Collapsed;
            TextSelectionCanvas.Children.Clear();
            TextCaretVisual.Visibility = Visibility.Collapsed;
            if (hadSelection)
            {
                SelectionChanged?.Invoke(this, null);
            }
            RefreshOverlayVisuals();
        }

        /// <summary>
        /// 外部在工具参数面板修改样式后，如当前正在编辑文本或选中对象，可同步更新 UI 框样式
        /// </summary>
        public void SyncEditingOrSelectedVisuals()
        {
            if (_editingTextAnnotation != null)
            {
                if (!_isTextResizing)
                {
                    ApplyStyleToInlineTextBox(_editingTextAnnotation);
                }
                UpdateTextBoundsFromContent(_editingTextAnnotation);
            }
            else if (_selectedAnnotation != null && _selectedAnnotation.Kind == AnnotationKind.Text)
            {
                UpdateTextBoundsFromContent(_selectedAnnotation);
            }
            RefreshOverlayVisuals();
        }

        /// <summary>
        /// 若当前处于文字编辑模式，将键盘焦点恢复到内联输入框以保持可见输入光标
        /// </summary>
        public void FocusInlineEditorIfEditing()
        {
            if (_editingTextAnnotation != null && InlineTextBox.Visibility == Visibility.Visible)
            {
                InlineTextBox.Focus(FocusState.Programmatic);
            }
        }

        /// <summary>
        /// 提交当前文字编辑（若为空文本则自动移除）
        /// </summary>
        public void CommitTextEditing(bool commitChanges = true)
        {
            if (_editingTextAnnotation == null)
                return;

            var item = _editingTextAnnotation;
            bool wasNew = _editingTextIsNew;
            var beforeSnap = _editingTextBeforeSnapshot;
            _editingTextAnnotation = null;
            _editingTextIsNew = false;
            _editingTextBeforeSnapshot = null;
            StopTextResizeFrameLoop();
            StopCaretBlink();
            _isInlineEditorFocused = false;
            _isTextResizing = false;
            _textResizeFramePending = false;
            if (_resizingTextTarget == item) _resizingTextTarget = null;
            _lastTextResizeUiPos = null;

            InlineTextBox.Visibility = Visibility.Collapsed;
            TextSelectionCanvas.Visibility = Visibility.Collapsed;
            TextSelectionCanvas.Children.Clear();
            TextCaretVisual.Visibility = Visibility.Collapsed;

            string committedAction = null;
            if (commitChanges)
            {
                item.Text = InlineTextBox.Text ?? string.Empty;
                if (string.IsNullOrWhiteSpace(item.Text))
                {
                    _annotations?.Remove(item);
                    if (!wasNew && beforeSnap != null && !string.IsNullOrWhiteSpace(beforeSnap.Text))
                    {
                        committedAction = "删除文字";
                    }
                }
                else
                {
                    UpdateTextBoundsFromContent(item);
                    if (wasNew)
                    {
                        committedAction = "添加文字";
                    }
                    else if (!AreTextAnnotationsEqual(beforeSnap, item))
                    {
                        committedAction = "编辑文字";
                    }
                }
            }

            // 提交或取消后均先清除选中锁定，再统一触发事件：
            // 避免 EditingAnnotationChanged 触发时订阅方仍读到旧的 SelectedAnnotation 或未移除的空文本
            bool selectionCleared = false;
            if (_selectedAnnotation == item)
            {
                _selectedAnnotation = null;
                selectionCleared = true;
            }
            if (_hoveredTextAnnotation == item)
            {
                _hoveredTextAnnotation = null;
            }

            RefreshOverlayVisuals();
            EditingAnnotationChanged?.Invoke(this, null);
            if (selectionCleared)
            {
                SelectionChanged?.Invoke(this, null);
            }
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);
            if (committedAction != null)
            {
                AnnotationEditCommitted?.Invoke(this, committedAction);
            }
        }

        private static bool AreTextAnnotationsEqual(VectorAnnotation a, VectorAnnotation b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return string.Equals(a.Text ?? string.Empty, b.Text ?? string.Empty, StringComparison.Ordinal) &&
                   Math.Abs(a.X - b.X) < 0.05 &&
                   Math.Abs(a.Y - b.Y) < 0.05 &&
                   Math.Abs(a.FontSize - b.FontSize) < 0.05f &&
                   string.Equals(a.FontFamily ?? string.Empty, b.FontFamily ?? string.Empty, StringComparison.Ordinal) &&
                   a.StrokeColor == b.StrokeColor &&
                   a.IsBold == b.IsBold &&
                   a.IsItalic == b.IsItalic &&
                   a.HasTextOutline == b.HasTextOutline &&
                   Math.Abs(a.TextOutlineThickness - b.TextOutlineThickness) < 0.05f &&
                   a.TextOutlineColor == b.TextOutlineColor;
        }

        public bool DeleteSelectedAnnotation()
        {
            if (_editingTextAnnotation != null)
                return false; // 编辑文字时 Delete 用于删字符，不删整个框

            if (_selectedAnnotation == null || _annotations == null)
                return false;

            bool removed = _annotations.Remove(_selectedAnnotation);
            if (removed)
            {
                _selectedAnnotation = null;
                _hoveredTextAnnotation = null;
                SelectionChanged?.Invoke(this, null);
                RefreshOverlayVisuals();
                AnnotationsChanged?.Invoke(this, EventArgs.Empty);
                AnnotationEditCommitted?.Invoke(this, "删除标注");
            }
            return removed;
        }

        private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
        {
            if (this.Visibility == Visibility.Collapsed)
            {
                _isPointerInsideCanvas = false;
                CommitTextEditing();
                ResetCursor();
            }
        }

        #region 坐标换算与光标辅助

        private double UiToPxX(double ux) => ux * (_pixelWidth / _logicalWidth);
        private double UiToPxY(double uy) => uy * (_pixelHeight / _logicalHeight);
        private double PxToUiX(double px) => px * (_logicalWidth / _pixelWidth);
        private double PxToUiY(double py) => py * (_logicalHeight / _pixelHeight);
        private double UiTolToPx(double uiTol) => uiTol * InvZoom * Math.Max(_pixelWidth / _logicalWidth, _pixelHeight / _logicalHeight);

        private static double ClampMovePosition(double desired, double itemSize, double canvasSize)
        {
            if (itemSize <= canvasSize)
                return Math.Max(0.0, Math.Min(canvasSize - itemSize, desired));
            return Math.Max(canvasSize - itemSize, Math.Min(0.0, desired));
        }

        private static bool IsShiftDown()
        {
            try
            {
                var state = Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift);
                return (state & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            }
            catch
            {
                return false;
            }
        }

        private static void SetCursor(CoreCursorType type)
        {
            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null)
                {
                    if (cw.PointerCursor == null || cw.PointerCursor.Type != type)
                        cw.PointerCursor = new CoreCursor(type, 0);
                }
            }
            catch { }
        }

        private static void ResetCursor() => SetCursor(CoreCursorType.Arrow);

        private bool IsPointInsideCanvas(Point uiPos)
        {
            return uiPos.X >= 0.0 && uiPos.X <= _logicalWidth && uiPos.Y >= 0.0 && uiPos.Y <= _logicalHeight;
        }

        private void UpdateDefaultCursor()
        {
            if (!_activeTool.HasValue || Visibility != Visibility.Visible || !_isPointerInsideCanvas)
            {
                ResetCursor();
                return;
            }

            SetCursor(_activeTool.Value == AnnotationKind.Text
                ? CoreCursorType.IBeam
                : CoreCursorType.Cross);
        }

        #endregion

        #region 命中与视觉更新

        private VectorAnnotation FindTopAnnotationOfKind(AnnotationKind kind, double px, double py)
        {
            if (_annotations == null) return null;
            double tolPx = UiTolToPx(8.0);
            for (int i = _annotations.Count - 1; i >= 0; i--)
            {
                var item = _annotations[i];
                if (item != null && item.Kind == kind && item.HitTestPoint(px, py, tolPx))
                    return item;
            }
            return null;
        }

        private enum TextHitZone
        {
            None,
            Interior,
            BorderMove
        }

        private void GetTextVisualFrame(
            VectorAnnotation textItem,
            out double x,
            out double y,
            out double contentW,
            out double contentH,
            out double pad)
        {
            double invZ = InvZoom;
            x = PxToUiX(textItem.X);
            y = PxToUiY(textItem.Y);
            contentW = Math.Max(12.0, PxToUiX(textItem.Width));
            contentH = Math.Max(12.0, PxToUiY(textItem.Height));
            double outlinePadUi = textItem.HasTextOutline ? PxToUiX(textItem.TextOutlineThickness) : 0.0;
            pad = 5.0 * invZ + outlinePadUi;
        }

        private TextHitZone HitTestTextZone(VectorAnnotation textItem, Point uiPos)
        {
            if (textItem == null) return TextHitZone.None;
            double invZ = InvZoom;
            GetTextVisualFrame(textItem, out double x, out double y, out double contentW, out double contentH, out double pad);
            double borderL = x - pad;
            double borderT = y - pad;
            double borderR = x + contentW + pad;
            double borderB = y + contentH + pad;
            double borderW = borderR - borderL;
            double borderH = borderB - borderT;

            double outerTol = 6.0 * invZ;
            double innerTol = Math.Max(3.5, Math.Min(6.0 * invZ, Math.Min(borderW, borderH) * 0.22));

            bool inOuter = uiPos.X >= borderL - outerTol && uiPos.X <= borderR + outerTol &&
                           uiPos.Y >= borderT - outerTol && uiPos.Y <= borderB + outerTol;
            if (!inOuter) return TextHitZone.None;

            bool inInterior = uiPos.X > borderL + innerTol && uiPos.X < borderR - innerTol &&
                              uiPos.Y > borderT + innerTol && uiPos.Y < borderB - innerTol;
            return inInterior ? TextHitZone.Interior : TextHitZone.BorderMove;
        }

        private bool IsPointOverTextResizeThumb(VectorAnnotation textItem, Point uiPos)
        {
            if (textItem == null || textItem.Kind != AnnotationKind.Text) return false;
            double invZ = InvZoom;
            GetTextVisualFrame(textItem, out double x, out double y, out double contentW, out double contentH, out double pad);
            double cx = x + contentW + pad;
            double cy = y + contentH + pad;
            double hitRadius = (ThumbSize * 0.5 + 2.0) * invZ;
            double dx = uiPos.X - cx;
            double dy = uiPos.Y - cy;
            return (dx * dx + dy * dy) <= (hitRadius * hitRadius);
        }

        private VectorAnnotation FindTopTextHit(Point uiPos, out TextHitZone zone)
        {
            zone = TextHitZone.None;
            if (_annotations == null) return null;
            for (int i = _annotations.Count - 1; i >= 0; i--)
            {
                var item = _annotations[i];
                if (item == null || item.Kind != AnnotationKind.Text) continue;
                var z = HitTestTextZone(item, uiPos);
                if (z != TextHitZone.None)
                {
                    zone = z;
                    return item;
                }
            }
            return null;
        }

        public void RefreshOverlayVisuals()
        {
            // 先全部隐藏，再按当前状态显示
            SelectionRectOutline.Visibility = Visibility.Collapsed;
            SetRectThumbsVisibility(Visibility.Collapsed);
            SetCornerArcsVisibility(Visibility.Collapsed);
            ThumbArrowStart.Visibility = Visibility.Collapsed;
            ThumbArrowMid.Visibility = Visibility.Collapsed;
            ThumbArrowEnd.Visibility = Visibility.Collapsed;
            TextControlBorder.Visibility = Visibility.Collapsed;
            SetTextMoveEdgesVisibility(Visibility.Collapsed);
            ThumbTextResize.Visibility = Visibility.Collapsed;
            TextSelectionCanvas.Visibility = Visibility.Collapsed;
            TextCaretVisual.Visibility = Visibility.Collapsed;

            if (!_activeTool.HasValue)
                return;

            double invZ = InvZoom;
            ApplyZoomScaleToHandles(invZ);

            // 1. 若处于文字编辑模式，显示编辑边框 + 四周移动热区 + TextBox + 右下角把手
            if (_editingTextAnnotation != null)
            {
                PositionTextControlVisuals(_editingTextAnnotation, showInlineEditor: true);
                return;
            }

            // 2. 文字工具：悬停或选中的文字显示控制边框 + 四周移动热区 + 右下角缩放把手
            if (_activeTool.Value == AnnotationKind.Text)
            {
                var target = _hoveredTextAnnotation ?? _selectedAnnotation;
                if (target != null && target.Kind == AnnotationKind.Text && (_annotations?.Contains(target) == true))
                {
                    PositionTextControlVisuals(target, showInlineEditor: false);
                }
                else
                {
                    _hoveredTextAnnotation = null;
                    _selectedAnnotation = null;
                }
                return;
            }

            // 3. 矩形 / 椭圆 / 箭头选中态
            if (_selectedAnnotation == null || _annotations == null || !_annotations.Contains(_selectedAnnotation))
            {
                _selectedAnnotation = null;
                return;
            }

            SelectionRectOutline.StrokeThickness = 1.5 * invZ;

            if (_selectedAnnotation.Kind == AnnotationKind.Rectangle || _selectedAnnotation.Kind == AnnotationKind.Ellipse)
            {
                double x = PxToUiX(_selectedAnnotation.X);
                double y = PxToUiY(_selectedAnnotation.Y);
                double w = Math.Max(1.0, PxToUiX(_selectedAnnotation.Width));
                double h = Math.Max(1.0, PxToUiY(_selectedAnnotation.Height));

                SelectionRectOutline.Visibility = Visibility.Visible;
                Canvas.SetLeft(SelectionRectOutline, x);
                Canvas.SetTop(SelectionRectOutline, y);
                SelectionRectOutline.Width = w;
                SelectionRectOutline.Height = h;

                SetRectThumbsVisibility(Visibility.Visible);
                SetThumbCenter(ThumbTL, x, y);
                SetThumbCenter(ThumbT, x + w * 0.5, y);
                SetThumbCenter(ThumbTR, x + w, y);
                SetThumbCenter(ThumbR, x + w, y + h * 0.5);
                SetThumbCenter(ThumbBR, x + w, y + h);
                SetThumbCenter(ThumbB, x + w * 0.5, y + h);
                SetThumbCenter(ThumbBL, x, y + h);
                SetThumbCenter(ThumbL, x, y + h * 0.5);

                if (_selectedAnnotation.Kind == AnnotationKind.Rectangle)
                {
                    double arcOffset = CornerArcOffset * invZ;
                    SetCornerArcsVisibility(Visibility.Visible);
                    SetElementCenter(CornerArcTL, x - arcOffset, y - arcOffset, CornerArcSize, CornerArcSize);
                    SetElementCenter(CornerArcTR, x + w + arcOffset, y - arcOffset, CornerArcSize, CornerArcSize);
                    SetElementCenter(CornerArcBR, x + w + arcOffset, y + h + arcOffset, CornerArcSize, CornerArcSize);
                    SetElementCenter(CornerArcBL, x - arcOffset, y + h + arcOffset, CornerArcSize, CornerArcSize);
                }
            }
            else if (_selectedAnnotation.Kind == AnnotationKind.Arrow)
            {
                double sx = PxToUiX(_selectedAnnotation.StartX);
                double sy = PxToUiY(_selectedAnnotation.StartY);
                Point midPx = _selectedAnnotation.GetEffectiveMidPoint();
                double mx = PxToUiX(midPx.X);
                double my = PxToUiY(midPx.Y);
                double ex = PxToUiX(_selectedAnnotation.EndX);
                double ey = PxToUiY(_selectedAnnotation.EndY);

                ThumbArrowStart.Visibility = Visibility.Visible;
                ThumbArrowMid.Visibility = Visibility.Visible;
                ThumbArrowEnd.Visibility = Visibility.Visible;
                SetThumbCenter(ThumbArrowStart, sx, sy);
                SetThumbCenter(ThumbArrowMid, mx, my);
                SetThumbCenter(ThumbArrowEnd, ex, ey);
            }
        }

        private void ApplyZoomScaleToHandles(double invZ)
        {
            if (Math.Abs(invZ - _lastAppliedHandleInvZ) < 1e-4)
                return;
            _lastAppliedHandleInvZ = invZ;

            var scale = new ScaleTransform { ScaleX = invZ, ScaleY = invZ };
            ThumbTL.RenderTransform = scale;
            ThumbT.RenderTransform = scale;
            ThumbTR.RenderTransform = scale;
            ThumbR.RenderTransform = scale;
            ThumbBR.RenderTransform = scale;
            ThumbB.RenderTransform = scale;
            ThumbBL.RenderTransform = scale;
            ThumbL.RenderTransform = scale;
            CornerArcTL.RenderTransform = scale;
            CornerArcTR.RenderTransform = scale;
            CornerArcBR.RenderTransform = scale;
            CornerArcBL.RenderTransform = scale;
            ThumbArrowStart.RenderTransform = scale;
            ThumbArrowMid.RenderTransform = scale;
            ThumbArrowEnd.RenderTransform = scale;
            ThumbTextResize.RenderTransform = scale;
            DragBadgeBorder.RenderTransform = scale;
        }

        private void PositionTextControlVisuals(VectorAnnotation item, bool showInlineEditor)
        {
            double invZ = InvZoom;
            GetTextVisualFrame(item, out double x, out double y, out double contentW, out double contentH, out double pad);
            double borderL = x - pad;
            double borderT = y - pad;
            double borderW = contentW + pad * 2.0;
            double borderH = contentH + pad * 2.0;
            double edgeBand = 10.0 * invZ;

            TextControlBorder.Visibility = Visibility.Visible;
            TextControlBorder.BorderThickness = new Thickness(1.5 * invZ);
            Canvas.SetLeft(TextControlBorder, borderL);
            Canvas.SetTop(TextControlBorder, borderT);
            TextControlBorder.Width = borderW;
            TextControlBorder.Height = borderH;

            // 四周透明移动热区：以 TextControlBorder 四边为中心完全对称分布，避开右下角字号把手
            SetTextMoveEdgesVisibility(Visibility.Visible);
            Canvas.SetLeft(TextMoveEdgeTop, borderL - edgeBand * 0.5);
            Canvas.SetTop(TextMoveEdgeTop, borderT - edgeBand * 0.5);
            TextMoveEdgeTop.Width = borderW + edgeBand;
            TextMoveEdgeTop.Height = edgeBand;

            Canvas.SetLeft(TextMoveEdgeBottom, borderL - edgeBand * 0.5);
            Canvas.SetTop(TextMoveEdgeBottom, borderT + borderH - edgeBand * 0.5);
            TextMoveEdgeBottom.Width = Math.Max(1.0, borderW + edgeBand - edgeBand * 1.2);
            TextMoveEdgeBottom.Height = edgeBand;

            Canvas.SetLeft(TextMoveEdgeLeft, borderL - edgeBand * 0.5);
            Canvas.SetTop(TextMoveEdgeLeft, borderT + edgeBand * 0.5);
            TextMoveEdgeLeft.Width = edgeBand;
            TextMoveEdgeLeft.Height = Math.Max(1.0, borderH - edgeBand);

            Canvas.SetLeft(TextMoveEdgeRight, borderL + borderW - edgeBand * 0.5);
            Canvas.SetTop(TextMoveEdgeRight, borderT + edgeBand * 0.5);
            TextMoveEdgeRight.Width = edgeBand;
            TextMoveEdgeRight.Height = Math.Max(1.0, borderH - edgeBand * 1.2);

            ThumbTextResize.Visibility = Visibility.Visible;
            SetThumbCenter(ThumbTextResize, borderL + borderW, borderT + borderH);

            if (showInlineEditor)
            {
                InlineTextBox.Visibility = Visibility.Visible;
                // 拖拽调整字号期间冻结透明 InlineTextBox 的位置与尺寸，彻底消除 RichEdit 同步重排卡顿
                if (!_isTextResizing)
                {
                    Canvas.SetLeft(InlineTextBox, x);
                    Canvas.SetTop(InlineTextBox, y);
                    InlineTextBox.Width = contentW + Math.Max(8.0, pad);
                    InlineTextBox.Height = contentH + 2.0;
                }
                UpdateTextCaretAndSelectionVisuals();
            }
            else
            {
                InlineTextBox.Visibility = Visibility.Collapsed;
                TextSelectionCanvas.Visibility = Visibility.Collapsed;
                TextCaretVisual.Visibility = Visibility.Collapsed;
            }
        }

        private void SetTextMoveEdgesVisibility(Visibility v)
        {
            TextMoveEdgeTop.Visibility = v;
            TextMoveEdgeBottom.Visibility = v;
            TextMoveEdgeLeft.Visibility = v;
            TextMoveEdgeRight.Visibility = v;
        }

        private void SetRectThumbsVisibility(Visibility v)
        {
            ThumbTL.Visibility = v;
            ThumbT.Visibility = v;
            ThumbTR.Visibility = v;
            ThumbR.Visibility = v;
            ThumbBR.Visibility = v;
            ThumbB.Visibility = v;
            ThumbBL.Visibility = v;
            ThumbL.Visibility = v;
        }

        private void SetCornerArcsVisibility(Visibility v)
        {
            CornerArcTL.Visibility = v;
            CornerArcTR.Visibility = v;
            CornerArcBR.Visibility = v;
            CornerArcBL.Visibility = v;
        }

        private static void SetThumbCenter(Thumb thumb, double cx, double cy)
        {
            Canvas.SetLeft(thumb, cx - ThumbSize * 0.5);
            Canvas.SetTop(thumb, cy - ThumbSize * 0.5);
        }

        private static void SetElementCenter(FrameworkElement elem, double cx, double cy, double w, double h)
        {
            Canvas.SetLeft(elem, cx - w * 0.5);
            Canvas.SetTop(elem, cy - h * 0.5);
        }

        private void ShowDragBadge(string text, double uiX, double uiY)
        {
            DragBadgeText.Text = text;
            DragBadgeBorder.Visibility = Visibility.Visible;
            Canvas.SetLeft(DragBadgeBorder, Math.Max(4, Math.Min(_logicalWidth - 88, uiX + 12)));
            Canvas.SetTop(DragBadgeBorder, Math.Max(4, Math.Min(_logicalHeight - 28, uiY - 26)));
        }

        private void HideDragBadge()
        {
            DragBadgeBorder.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region 主画布指针事件（绘制 / 悬停 / 移动 / 文字编辑触发）

        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_activeTool.HasValue || _annotations == null || _templateFactory == null)
                return;

            var pt = e.GetCurrentPoint(RootGrid);
            if (!pt.Properties.IsLeftButtonPressed)
                return;

            Point uiPos = pt.Position;
            double px = UiToPxX(uiPos.X);
            double py = UiToPxY(uiPos.Y);

            var tool = _activeTool.Value;

            // --- 文字工具 ---
            if (tool == AnnotationKind.Text)
            {
                // 如果正在编辑文本，判断点击是否落在当前编辑框边界移动区或外部
                if (_editingTextAnnotation != null)
                {
                    var editZone = HitTestTextZone(_editingTextAnnotation, uiPos);
                    if (editZone == TextHitZone.BorderMove)
                    {
                        StartMoveAnnotation(_editingTextAnnotation, px, py, e.Pointer, RootGrid);
                        e.Handled = true;
                        return;
                    }
                    if (editZone == TextHitZone.Interior)
                    {
                        // 焦点交给内联 TextBox
                        InlineTextBox.Focus(FocusState.Programmatic);
                        return;
                    }

                    // 点击在正在编辑的框外面：先提交当前编辑
                    CommitTextEditing();

                    // 若点击恰好落在另一个已有文字上，则直接进入移动或编辑；若落在空白处则仅结束本次编辑，避免死循环不断新建空框
                    var nextHit = FindTopTextHit(uiPos, out TextHitZone nextZone);
                    if (nextHit != null)
                    {
                        _hoveredTextAnnotation = nextHit;
                        if (nextZone == TextHitZone.BorderMove)
                        {
                            StartMoveAnnotation(nextHit, px, py, e.Pointer, RootGrid);
                        }
                        else
                        {
                            _selectedAnnotation = nextHit;
                            SelectionChanged?.Invoke(this, nextHit);
                            BeginEditExistingText(nextHit);
                        }
                    }
                    e.Handled = true;
                    return;
                }

                var hitText = FindTopTextHit(uiPos, out TextHitZone zone);
                if (hitText != null)
                {
                    _hoveredTextAnnotation = hitText;

                    if (zone == TextHitZone.BorderMove)
                    {
                        StartMoveAnnotation(hitText, px, py, e.Pointer, RootGrid);
                    }
                    else
                    {
                        _selectedAnnotation = hitText;
                        SelectionChanged?.Invoke(this, hitText);
                        BeginEditExistingText(hitText);
                    }
                    e.Handled = true;
                    return;
                }

                // 点击空白处：创建新的文本框并立即进入编辑模式
                var newText = _templateFactory(AnnotationKind.Text);
                newText.X = Math.Max(0, Math.Min(_pixelWidth - 40, px));
                newText.Y = Math.Max(0, Math.Min(_pixelHeight - 24, py));
                newText.Text = string.Empty;
                var initSize = VectorAnnotationRenderer.MeasureTextSize(_canvasDevice, newText, Math.Max(120f, (float)(_pixelWidth - newText.X)));
                newText.Width = Math.Max(100.0, initSize.Width);
                newText.Height = initSize.Height;

                _annotations.Add(newText);
                _selectedAnnotation = newText;
                _hoveredTextAnnotation = newText;
                SelectionChanged?.Invoke(this, newText);
                BeginEditExistingText(newText, isNew: true);
                e.Handled = true;
                return;
            }

            // --- 矩形 / 椭圆 / 箭头工具 ---
            var hit = FindTopAnnotationOfKind(tool, px, py);
            if (hit != null)
            {
                _selectedAnnotation = hit;
                SelectionChanged?.Invoke(this, hit);
                RefreshOverlayVisuals();
                StartMoveAnnotation(hit, px, py, e.Pointer, RootGrid);
                e.Handled = true;
                return;
            }

            // 空白处：取消选中并开始拖拽绘制新图形
            ClearSelection();
            var draft = _templateFactory(tool);
            _createStartPx = new Point(
                Math.Max(0, Math.Min(_pixelWidth, px)),
                Math.Max(0, Math.Min(_pixelHeight, py)));

            if (tool == AnnotationKind.Arrow)
            {
                draft.StartX = _createStartPx.X;
                draft.StartY = _createStartPx.Y;
                draft.MidX = _createStartPx.X;
                draft.MidY = _createStartPx.Y;
                draft.HasCustomMidPoint = false;
                draft.EndX = _createStartPx.X;
                draft.EndY = _createStartPx.Y;
            }
            else
            {
                draft.X = _createStartPx.X;
                draft.Y = _createStartPx.Y;
                draft.Width = 0;
                draft.Height = 0;
            }

            _creatingAnnotation = draft;
            _annotations.Add(draft);
            _isCreating = true;
            RootGrid.CapturePointer(e.Pointer);
            SetCursor(CoreCursorType.Cross);
            e.Handled = true;
        }

        private void StartMoveAnnotation(VectorAnnotation target, double px, double py, Pointer pointer, FrameworkElement captureElem)
        {
            _isMoving = true;
            _movingTarget = target;
            _moveCaptureElement = captureElem ?? RootGrid;
            _moveStartPx = new Point(px, py);
            _moveOrigX = target.X;
            _moveOrigY = target.Y;
            _moveOrigStartX = target.StartX;
            _moveOrigStartY = target.StartY;
            _moveOrigEndX = target.EndX;
            _moveOrigEndY = target.EndY;
            Point origMid = target.GetEffectiveMidPoint();
            _moveOrigMidX = origMid.X;
            _moveOrigMidY = origMid.Y;
            _moveOrigHasCustomMid = target.HasCustomMidPoint;
            _moveOrigBounds = target.GetBounds();
            _moveCaptureElement.CapturePointer(pointer);
            SetCursor(CoreCursorType.SizeAll);
        }

        private void ApplyMoveDelta(double px, double py)
        {
            var target = _movingTarget ?? _editingTextAnnotation ?? _selectedAnnotation;
            if (target == null) return;

            double dx = px - _moveStartPx.X;
            double dy = py - _moveStartPx.Y;

            if (target.Kind == AnnotationKind.Arrow)
            {
                dx = Math.Max(-_moveOrigBounds.Left, Math.Min(_pixelWidth - _moveOrigBounds.Right, dx));
                dy = Math.Max(-_moveOrigBounds.Top, Math.Min(_pixelHeight - _moveOrigBounds.Bottom, dy));

                target.StartX = _moveOrigStartX + dx;
                target.StartY = _moveOrigStartY + dy;
                target.EndX = _moveOrigEndX + dx;
                target.EndY = _moveOrigEndY + dy;
                target.HasCustomMidPoint = _moveOrigHasCustomMid;
                target.MidX = _moveOrigMidX + dx;
                target.MidY = _moveOrigMidY + dy;
            }
            else
            {
                target.X = ClampMovePosition(_moveOrigX + dx, target.Width, _pixelWidth);
                target.Y = ClampMovePosition(_moveOrigY + dy, target.Height, _pixelHeight);
            }

            RefreshOverlayVisuals();
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void EndMoveAnnotation(Pointer pointer, Point? releaseUiPos = null)
        {
            if (!_isMoving) return;
            var movedTarget = _movingTarget;
            bool movedChanged = false;
            if (movedTarget != null)
            {
                if (movedTarget.Kind == AnnotationKind.Arrow)
                {
                    movedChanged = Math.Abs(movedTarget.StartX - _moveOrigStartX) > 0.01 ||
                                   Math.Abs(movedTarget.StartY - _moveOrigStartY) > 0.01 ||
                                   Math.Abs(movedTarget.EndX - _moveOrigEndX) > 0.01 ||
                                   Math.Abs(movedTarget.EndY - _moveOrigEndY) > 0.01;
                }
                else
                {
                    movedChanged = Math.Abs(movedTarget.X - _moveOrigX) > 0.01 ||
                                   Math.Abs(movedTarget.Y - _moveOrigY) > 0.01;
                }
            }
            bool shouldCommitMove = movedChanged && !ReferenceEquals(movedTarget, _editingTextAnnotation);

            _isMoving = false;
            _movingTarget = null;
            if (pointer != null)
            {
                _moveCaptureElement?.ReleasePointerCapture(pointer);
            }
            _moveCaptureElement = null;
            _isPointerOverHandle = false;

            if (releaseUiPos.HasValue)
            {
                _isPointerInsideCanvas = IsPointInsideCanvas(releaseUiPos.Value);
            }

            if (_activeTool == AnnotationKind.Text)
            {
                if (_editingTextAnnotation == null)
                {
                    // 文字工具非编辑态结束移动后不锁定 _selectedAnnotation：
                    // 鼠标仍在文字上时由 _hoveredTextAnnotation 自然保持显示，移出或捕获丢失后控制边框立即消失
                    if (_selectedAnnotation != null)
                    {
                        _selectedAnnotation = null;
                        SelectionChanged?.Invoke(this, null);
                    }

                    if (releaseUiPos.HasValue && _isPointerInsideCanvas)
                    {
                        var hitText = FindTopTextHit(releaseUiPos.Value, out TextHitZone zone);
                        _hoveredTextAnnotation = hitText;
                        RefreshOverlayVisuals();
                        SetCursor(hitText != null && zone == TextHitZone.BorderMove
                            ? CoreCursorType.SizeAll
                            : CoreCursorType.IBeam);
                        if (shouldCommitMove) AnnotationEditCommitted?.Invoke(this, "移动标注");
                        return;
                    }

                    _hoveredTextAnnotation = null;
                    RefreshOverlayVisuals();
                    UpdateDefaultCursor();
                    if (shouldCommitMove) AnnotationEditCommitted?.Invoke(this, "移动标注");
                    return;
                }
                else if (releaseUiPos.HasValue && _isPointerInsideCanvas)
                {
                    var editZone = HitTestTextZone(_editingTextAnnotation, releaseUiPos.Value);
                    RefreshOverlayVisuals();
                    SetCursor(editZone == TextHitZone.BorderMove ? CoreCursorType.SizeAll : CoreCursorType.IBeam);
                    return;
                }
            }

            RefreshOverlayVisuals();
            if (_activeTool.HasValue && releaseUiPos.HasValue && _isPointerInsideCanvas && _activeTool.Value != AnnotationKind.Text)
            {
                var hoverItem = FindTopAnnotationOfKind(_activeTool.Value, UiToPxX(releaseUiPos.Value.X), UiToPxY(releaseUiPos.Value.Y));
                SetCursor(hoverItem != null ? CoreCursorType.SizeAll : CoreCursorType.Cross);
            }
            else
            {
                UpdateDefaultCursor();
            }
            if (shouldCommitMove) AnnotationEditCommitted?.Invoke(this, "移动标注");
        }

        private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerInsideCanvas = true;
            if (!_activeTool.HasValue || _isCreating || _isMoving || _isDraggingCornerArc || _isPointerOverHandle || _resizingTextTarget != null)
                return;

            UpdateDefaultCursor();
        }

        private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_activeTool.HasValue || _annotations == null)
                return;

            Point uiPos = e.GetCurrentPoint(RootGrid).Position;
            _isPointerInsideCanvas = IsPointInsideCanvas(uiPos);
            double px = UiToPxX(uiPos.X);
            double py = UiToPxY(uiPos.Y);

            if (_isCreating && _creatingAnnotation != null)
            {
                bool shift = IsShiftDown();
                if (_creatingAnnotation.Kind == AnnotationKind.Arrow)
                {
                    var end = VectorAnnotation.ComputeConstrainedArrowEnd(
                        _createStartPx.X, _createStartPx.Y, px, py, shift, _pixelWidth, _pixelHeight);
                    _creatingAnnotation.EndX = end.X;
                    _creatingAnnotation.EndY = end.Y;
                    _creatingAnnotation.MidX = (_creatingAnnotation.StartX + _creatingAnnotation.EndX) * 0.5;
                    _creatingAnnotation.MidY = (_creatingAnnotation.StartY + _creatingAnnotation.EndY) * 0.5;
                    _creatingAnnotation.HasCustomMidPoint = false;
                }
                else
                {
                    var rect = VectorAnnotation.ComputeConstrainedRect(
                        _createStartPx.X, _createStartPx.Y, px, py, shift, _pixelWidth, _pixelHeight);
                    _creatingAnnotation.X = rect.X;
                    _creatingAnnotation.Y = rect.Y;
                    _creatingAnnotation.Width = rect.Width;
                    _creatingAnnotation.Height = rect.Height;
                }

                AnnotationsChanged?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;
            }

            if (_isMoving)
            {
                ApplyMoveDelta(px, py);
                e.Handled = true;
                return;
            }

            if (_isDraggingCornerArc || _isPointerOverHandle || _resizingTextTarget != null)
                return;

            // --- 悬停光标与文字控制框反馈 ---
            var tool = _activeTool.Value;
            if (tool == AnnotationKind.Text)
            {
                if (_editingTextAnnotation != null)
                {
                    var editZone = HitTestTextZone(_editingTextAnnotation, uiPos);
                    SetCursor(editZone == TextHitZone.BorderMove ? CoreCursorType.SizeAll : CoreCursorType.IBeam);
                    return;
                }

                var hitText = FindTopTextHit(uiPos, out TextHitZone zone);
                if (hitText != _hoveredTextAnnotation)
                {
                    _hoveredTextAnnotation = hitText;
                    RefreshOverlayVisuals();
                }

                if (hitText != null && zone == TextHitZone.BorderMove)
                    SetCursor(CoreCursorType.SizeAll);
                else
                    SetCursor(CoreCursorType.IBeam);
                return;
            }

            var hoverItem = FindTopAnnotationOfKind(tool, px, py);
            SetCursor(hoverItem != null ? CoreCursorType.SizeAll : CoreCursorType.Cross);
        }

        private void RootGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isCreating)
            {
                _isCreating = false;
                RootGrid.ReleasePointerCapture(e.Pointer);

                var created = _creatingAnnotation;
                _creatingAnnotation = null;

                bool committedCreate = false;
                if (created != null)
                {
                    bool valid = created.Kind == AnnotationKind.Arrow
                        ? Math.Sqrt(Math.Pow(created.EndX - created.StartX, 2) + Math.Pow(created.EndY - created.StartY, 2)) >= 4.0
                        : (created.Width >= 3.0 && created.Height >= 3.0);

                    if (!valid)
                    {
                        _annotations?.Remove(created);
                    }
                    else
                    {
                        // 绘制完成后不自动锁定选中框：鼠标悬浮显示 Move 光标，点击后再出现控制框与把手
                        _selectedAnnotation = null;
                        SelectionChanged?.Invoke(this, null);
                        committedCreate = true;
                    }
                }

                RefreshOverlayVisuals();
                AnnotationsChanged?.Invoke(this, EventArgs.Empty);
                _isPointerInsideCanvas = IsPointInsideCanvas(e.GetCurrentPoint(RootGrid).Position);
                UpdateDefaultCursor();
                if (committedCreate)
                {
                    AnnotationEditCommitted?.Invoke(this, "创建图形");
                }
                e.Handled = true;
                return;
            }

            if (_isMoving)
            {
                Point uiPos = e.GetCurrentPoint(RootGrid).Position;
                EndMoveAnnotation(e.Pointer, uiPos);
                e.Handled = true;
            }
        }

        private void RootGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (_isCreating)
            {
                RootGrid_PointerReleased(sender, e);
                return;
            }

            if (_isMoving)
            {
                EndMoveAnnotation(null, releaseUiPos: null);
            }
        }

        private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isPointerInsideCanvas = false;
            if (!_isCreating && !_isMoving && !_isDraggingCornerArc && _resizingTextTarget == null)
            {
                _isPointerOverHandle = false;
                if (_activeTool == AnnotationKind.Text && _editingTextAnnotation == null && _hoveredTextAnnotation != null)
                {
                    _hoveredTextAnnotation = null;
                    RefreshOverlayVisuals();
                }
                ResetCursor();
            }
        }

        private void TextMoveEdge_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverHandle = true;
            SetCursor(CoreCursorType.SizeAll);
        }

        private void TextMoveEdge_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var target = _editingTextAnnotation ?? _hoveredTextAnnotation ?? _selectedAnnotation;
            if (target == null || target.Kind != AnnotationKind.Text) return;
            var pt = e.GetCurrentPoint(RootGrid);
            if (!pt.Properties.IsLeftButtonPressed) return;

            _hoveredTextAnnotation = target;
            StartMoveAnnotation(target, UiToPxX(pt.Position.X), UiToPxY(pt.Position.Y), e.Pointer, sender as FrameworkElement);
            e.Handled = true;
        }

        private void TextMoveEdge_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isMoving) return;
            Point uiPos = e.GetCurrentPoint(RootGrid).Position;
            ApplyMoveDelta(UiToPxX(uiPos.X), UiToPxY(uiPos.Y));
            e.Handled = true;
        }

        private void TextMoveEdge_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isMoving) return;
            Point uiPos = e.GetCurrentPoint(RootGrid).Position;
            EndMoveAnnotation(e.Pointer, uiPos);
            e.Handled = true;
        }

        private void TextMoveEdge_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (!_isMoving) return;
            EndMoveAnnotation(null, releaseUiPos: null);
        }

        #endregion

        #region 矩形与椭圆 8 把手缩放（重绘不模糊，保持原样式）

        private void RectThumb_DragStarted(object sender, DragStartedEventArgs e)
        {
            if (_selectedAnnotation == null) return;
            var thumb = (Thumb)sender;
            string tag = (string)thumb.Tag;

            _thumbMovesX = tag.Contains("L") || tag.Contains("R");
            _thumbMovesY = tag.Contains("T") || tag.Contains("B");
            _thumbTotalDeltaX = 0;
            _thumbTotalDeltaY = 0;

            double left = _selectedAnnotation.X;
            double top = _selectedAnnotation.Y;
            double right = left + _selectedAnnotation.Width;
            double bottom = top + _selectedAnnotation.Height;
            _thumbOrigX = left;
            _thumbOrigY = top;
            _thumbOrigW = _selectedAnnotation.Width;
            _thumbOrigH = _selectedAnnotation.Height;

            if (tag.Contains("L")) { _thumbAnchorX = right; _thumbStartActiveX = left; }
            else if (tag.Contains("R")) { _thumbAnchorX = left; _thumbStartActiveX = right; }

            if (tag.Contains("T")) { _thumbAnchorY = bottom; _thumbStartActiveY = top; }
            else if (tag.Contains("B")) { _thumbAnchorY = top; _thumbStartActiveY = bottom; }
        }

        private void RectThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            if (_selectedAnnotation == null) return;

            _thumbTotalDeltaX += UiToPxX(e.HorizontalChange);
            _thumbTotalDeltaY += UiToPxY(e.VerticalChange);

            double activeX = Math.Max(0, Math.Min(_pixelWidth, _thumbStartActiveX + _thumbTotalDeltaX));
            double activeY = Math.Max(0, Math.Min(_pixelHeight, _thumbStartActiveY + _thumbTotalDeltaY));

            if (_thumbMovesX && _thumbMovesY && IsShiftDown())
            {
                double dx = activeX - _thumbAnchorX;
                double dy = activeY - _thumbAnchorY;
                double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                double sx = dx >= 0 ? 1.0 : -1.0;
                double sy = dy >= 0 ? 1.0 : -1.0;
                double maxSX = sx > 0 ? (_pixelWidth - _thumbAnchorX) : _thumbAnchorX;
                double maxSY = sy > 0 ? (_pixelHeight - _thumbAnchorY) : _thumbAnchorY;
                side = Math.Min(side, Math.Min(maxSX, maxSY));
                activeX = _thumbAnchorX + sx * side;
                activeY = _thumbAnchorY + sy * side;
            }

            double left = _thumbMovesX ? Math.Min(_thumbAnchorX, activeX) : _selectedAnnotation.X;
            double right = _thumbMovesX ? Math.Max(_thumbAnchorX, activeX) : (_selectedAnnotation.X + _selectedAnnotation.Width);
            double top = _thumbMovesY ? Math.Min(_thumbAnchorY, activeY) : _selectedAnnotation.Y;
            double bottom = _thumbMovesY ? Math.Max(_thumbAnchorY, activeY) : (_selectedAnnotation.Y + _selectedAnnotation.Height);

            _selectedAnnotation.X = left;
            _selectedAnnotation.Y = top;
            _selectedAnnotation.Width = Math.Max(2.0, right - left);
            _selectedAnnotation.Height = Math.Max(2.0, bottom - top);

            RefreshOverlayVisuals();
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RectThumb_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            _isPointerOverHandle = false;
            bool changed = _selectedAnnotation != null &&
                           (Math.Abs(_selectedAnnotation.X - _thumbOrigX) > 0.01 ||
                            Math.Abs(_selectedAnnotation.Y - _thumbOrigY) > 0.01 ||
                            Math.Abs(_selectedAnnotation.Width - _thumbOrigW) > 0.01 ||
                            Math.Abs(_selectedAnnotation.Height - _thumbOrigH) > 0.01);
            RefreshOverlayVisuals();
            UpdateDefaultCursor();
            if (changed)
            {
                AnnotationEditCommitted?.Invoke(this, "调整大小");
            }
        }

        private void RectThumb_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverHandle = true;
            string tag = (string)((FrameworkElement)sender).Tag;
            CoreCursorType cursor = tag switch
            {
                "TL" or "BR" => CoreCursorType.SizeNorthwestSoutheast,
                "TR" or "BL" => CoreCursorType.SizeNortheastSouthwest,
                "T" or "B" => CoreCursorType.SizeNorthSouth,
                "L" or "R" => CoreCursorType.SizeWestEast,
                _ => CoreCursorType.Arrow
            };
            SetCursor(cursor);
        }

        #endregion

        #region 矩形 4 角外侧弧线圆角控制器交互

        private void CornerArc_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverHandle = true;
            SetCursor(CoreCursorType.Hand);
        }

        private void CornerArc_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_selectedAnnotation == null || _selectedAnnotation.Kind != AnnotationKind.Rectangle)
                return;

            var elem = (FrameworkElement)sender;
            _isDraggingCornerArc = true;
            _cornerArcTag = (string)elem.Tag;
            _cornerArcStartUi = e.GetCurrentPoint(RootGrid).Position;
            _cornerArcInitialRatio = _selectedAnnotation.CornerRadiusRatio;
            elem.CapturePointer(e.Pointer);
            SetCursor(CoreCursorType.Hand);
            ShowDragBadge($"圆角 {(int)Math.Round(_selectedAnnotation.CornerRadiusRatio * 100)}%", _cornerArcStartUi.X, _cornerArcStartUi.Y);
            e.Handled = true;
        }

        private void CornerArc_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingCornerArc || _selectedAnnotation == null || _selectedAnnotation.Kind != AnnotationKind.Rectangle)
                return;

            Point curUi = e.GetCurrentPoint(RootGrid).Position;
            double dxPx = UiToPxX(curUi.X - _cornerArcStartUi.X);
            double dyPx = UiToPxY(curUi.Y - _cornerArcStartUi.Y);

            // 每个角朝向矩形中心的单位方向向量
            const double invSqrt2 = 0.70710678;
            double inX, inY;
            switch (_cornerArcTag)
            {
                case "TL": inX = invSqrt2; inY = invSqrt2; break;
                case "TR": inX = -invSqrt2; inY = invSqrt2; break;
                case "BR": inX = -invSqrt2; inY = -invSqrt2; break;
                default:   inX = invSqrt2; inY = -invSqrt2; break; // BL
            }

            double inwardDelta = dxPx * inX + dyPx * inY;
            _selectedAnnotation.CornerRadiusRatio = VectorAnnotation.ComputeCornerRadiusRatioFromDrag(
                _selectedAnnotation.Width,
                _selectedAnnotation.Height,
                inwardDelta,
                _cornerArcInitialRatio);

            ShowDragBadge($"圆角 {(int)Math.Round(_selectedAnnotation.CornerRadiusRatio * 100)}%", curUi.X, curUi.Y);
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }

        private void CornerArc_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingCornerArc) return;
            _isDraggingCornerArc = false;
            _isPointerOverHandle = false;
            bool changed = _selectedAnnotation != null &&
                           _selectedAnnotation.Kind == AnnotationKind.Rectangle &&
                           Math.Abs(_selectedAnnotation.CornerRadiusRatio - _cornerArcInitialRatio) > 1e-4f;
            ((FrameworkElement)sender).ReleasePointerCapture(e.Pointer);
            HideDragBadge();
            UpdateDefaultCursor();
            if (changed)
            {
                AnnotationEditCommitted?.Invoke(this, "调整圆角");
            }
            e.Handled = true;
        }

        private void CornerArc_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingCornerArc) return;
            _isDraggingCornerArc = false;
            _isPointerOverHandle = false;
            bool changed = _selectedAnnotation != null &&
                           _selectedAnnotation.Kind == AnnotationKind.Rectangle &&
                           Math.Abs(_selectedAnnotation.CornerRadiusRatio - _cornerArcInitialRatio) > 1e-4f;
            HideDragBadge();
            UpdateDefaultCursor();
            if (changed)
            {
                AnnotationEditCommitted?.Invoke(this, "调整圆角");
            }
        }

        #endregion

        #region 箭头尾 / 中 / 头 3 把手拖动（支持 Shift 45° 吸附与二次贝塞尔弯曲途径点）

        private void ArrowThumb_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverHandle = true;
            string tag = (string)((FrameworkElement)sender).Tag;
            SetCursor(tag == "Mid" ? CoreCursorType.Hand : CoreCursorType.Cross);
        }

        private void ArrowThumb_DragStarted(object sender, DragStartedEventArgs e)
        {
            if (_selectedAnnotation == null || _selectedAnnotation.Kind != AnnotationKind.Arrow)
                return;

            _arrowThumbTag = (string)((FrameworkElement)sender).Tag;
            _arrowThumbTotalDx = 0;
            _arrowThumbTotalDy = 0;
            _arrowThumbOrigStartX = _selectedAnnotation.StartX;
            _arrowThumbOrigStartY = _selectedAnnotation.StartY;
            _arrowThumbOrigEndX = _selectedAnnotation.EndX;
            _arrowThumbOrigEndY = _selectedAnnotation.EndY;
            _arrowThumbOrigHasCustomMid = _selectedAnnotation.HasCustomMidPoint;
            Point origMid = _selectedAnnotation.GetEffectiveMidPoint();
            _arrowThumbOrigMidX = origMid.X;
            _arrowThumbOrigMidY = origMid.Y;
        }

        private void ArrowThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            if (_selectedAnnotation == null || _selectedAnnotation.Kind != AnnotationKind.Arrow)
                return;

            _arrowThumbTotalDx += UiToPxX(e.HorizontalChange);
            _arrowThumbTotalDy += UiToPxY(e.VerticalChange);

            bool shift = IsShiftDown();

            if (_arrowThumbTag == "Mid")
            {
                double mx = Math.Max(0.0, Math.Min(_pixelWidth, _arrowThumbOrigMidX + _arrowThumbTotalDx));
                double my = Math.Max(0.0, Math.Min(_pixelHeight, _arrowThumbOrigMidY + _arrowThumbTotalDy));
                double smx = (_selectedAnnotation.StartX + _selectedAnnotation.EndX) * 0.5;
                double smy = (_selectedAnnotation.StartY + _selectedAnnotation.EndY) * 0.5;
                double snapPx = UiTolToPx(6.0);
                double distToStraightMid = Math.Sqrt((mx - smx) * (mx - smx) + (my - smy) * (my - smy));

                if (shift || distToStraightMid <= snapPx)
                {
                    _selectedAnnotation.HasCustomMidPoint = false;
                    _selectedAnnotation.MidX = smx;
                    _selectedAnnotation.MidY = smy;
                    ShowDragBadge("直线", PxToUiX(smx), PxToUiY(smy));
                }
                else
                {
                    _selectedAnnotation.HasCustomMidPoint = true;
                    _selectedAnnotation.MidX = mx;
                    _selectedAnnotation.MidY = my;
                    HideDragBadge();
                }
            }
            else if (_arrowThumbTag == "Start")
            {
                double rawX = _arrowThumbOrigStartX + _arrowThumbTotalDx;
                double rawY = _arrowThumbOrigStartY + _arrowThumbTotalDy;
                var p = VectorAnnotation.ComputeConstrainedArrowEnd(
                    _arrowThumbOrigEndX, _arrowThumbOrigEndY, rawX, rawY, shift, _pixelWidth, _pixelHeight);
                double dist = Math.Sqrt(Math.Pow(p.X - _arrowThumbOrigEndX, 2) + Math.Pow(p.Y - _arrowThumbOrigEndY, 2));
                if (dist >= 4.0)
                {
                    _selectedAnnotation.StartX = p.X;
                    _selectedAnnotation.StartY = p.Y;
                    if (_arrowThumbOrigHasCustomMid)
                    {
                        VectorAnnotation.TransformMidPointWithEndpoints(
                            _arrowThumbOrigStartX, _arrowThumbOrigStartY,
                            _arrowThumbOrigEndX, _arrowThumbOrigEndY,
                            _arrowThumbOrigMidX, _arrowThumbOrigMidY,
                            _selectedAnnotation.StartX, _selectedAnnotation.StartY,
                            _selectedAnnotation.EndX, _selectedAnnotation.EndY,
                            out double nmx, out double nmy);
                        _selectedAnnotation.MidX = Math.Max(0.0, Math.Min(_pixelWidth, nmx));
                        _selectedAnnotation.MidY = Math.Max(0.0, Math.Min(_pixelHeight, nmy));
                        _selectedAnnotation.HasCustomMidPoint = true;
                    }
                    else
                    {
                        _selectedAnnotation.HasCustomMidPoint = false;
                        _selectedAnnotation.MidX = (_selectedAnnotation.StartX + _selectedAnnotation.EndX) * 0.5;
                        _selectedAnnotation.MidY = (_selectedAnnotation.StartY + _selectedAnnotation.EndY) * 0.5;
                    }
                }
            }
            else // "End"
            {
                double rawX = _arrowThumbOrigEndX + _arrowThumbTotalDx;
                double rawY = _arrowThumbOrigEndY + _arrowThumbTotalDy;
                var p = VectorAnnotation.ComputeConstrainedArrowEnd(
                    _arrowThumbOrigStartX, _arrowThumbOrigStartY, rawX, rawY, shift, _pixelWidth, _pixelHeight);
                double dist = Math.Sqrt(Math.Pow(p.X - _arrowThumbOrigStartX, 2) + Math.Pow(p.Y - _arrowThumbOrigStartY, 2));
                if (dist >= 4.0)
                {
                    _selectedAnnotation.EndX = p.X;
                    _selectedAnnotation.EndY = p.Y;
                    if (_arrowThumbOrigHasCustomMid)
                    {
                        VectorAnnotation.TransformMidPointWithEndpoints(
                            _arrowThumbOrigStartX, _arrowThumbOrigStartY,
                            _arrowThumbOrigEndX, _arrowThumbOrigEndY,
                            _arrowThumbOrigMidX, _arrowThumbOrigMidY,
                            _selectedAnnotation.StartX, _selectedAnnotation.StartY,
                            _selectedAnnotation.EndX, _selectedAnnotation.EndY,
                            out double nmx, out double nmy);
                        _selectedAnnotation.MidX = Math.Max(0.0, Math.Min(_pixelWidth, nmx));
                        _selectedAnnotation.MidY = Math.Max(0.0, Math.Min(_pixelHeight, nmy));
                        _selectedAnnotation.HasCustomMidPoint = true;
                    }
                    else
                    {
                        _selectedAnnotation.HasCustomMidPoint = false;
                        _selectedAnnotation.MidX = (_selectedAnnotation.StartX + _selectedAnnotation.EndX) * 0.5;
                        _selectedAnnotation.MidY = (_selectedAnnotation.StartY + _selectedAnnotation.EndY) * 0.5;
                    }
                }
            }

            RefreshOverlayVisuals();
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ArrowThumb_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            _isPointerOverHandle = false;
            bool changed = _selectedAnnotation != null &&
                           _selectedAnnotation.Kind == AnnotationKind.Arrow &&
                           (Math.Abs(_selectedAnnotation.StartX - _arrowThumbOrigStartX) > 0.01 ||
                            Math.Abs(_selectedAnnotation.StartY - _arrowThumbOrigStartY) > 0.01 ||
                            Math.Abs(_selectedAnnotation.EndX - _arrowThumbOrigEndX) > 0.01 ||
                            Math.Abs(_selectedAnnotation.EndY - _arrowThumbOrigEndY) > 0.01 ||
                            _selectedAnnotation.HasCustomMidPoint != _arrowThumbOrigHasCustomMid ||
                            (_selectedAnnotation.HasCustomMidPoint &&
                             (Math.Abs(_selectedAnnotation.MidX - _arrowThumbOrigMidX) > 0.01 ||
                              Math.Abs(_selectedAnnotation.MidY - _arrowThumbOrigMidY) > 0.01)));
            HideDragBadge();
            RefreshOverlayVisuals();
            UpdateDefaultCursor();
            if (changed)
            {
                AnnotationEditCommitted?.Invoke(this, "调整箭头");
            }
        }

        #endregion

        #region 文字内联编辑与右下角字号调整把手

        private void BeginEditExistingText(VectorAnnotation item, bool isNew = false)
        {
            if (item == null || item.Kind != AnnotationKind.Text) return;

            _editingTextAnnotation = item;
            _editingTextIsNew = isNew;
            _editingTextBeforeSnapshot = isNew ? null : item.Clone(preserveId: true);
            _selectedAnnotation = item;
            _hoveredTextAnnotation = item;

            ApplyStyleToInlineTextBox(item);

            _isSyncingInlineTextBox = true;
            try
            {
                InlineTextBox.Text = item.Text ?? string.Empty;
            }
            finally
            {
                _isSyncingInlineTextBox = false;
            }

            EditingAnnotationChanged?.Invoke(this, item.Id);
            _caretBlinkVisible = true;
            _isInlineEditorFocused = true;
            RefreshOverlayVisuals();
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);

            InlineTextBox.Focus(FocusState.Programmatic);
            InlineTextBox.SelectionStart = InlineTextBox.Text.Length;
            InlineTextBox.SelectionLength = 0;
            StartCaretBlink();
            UpdateTextCaretAndSelectionVisuals();
        }

        private void ApplyStyleToInlineTextBox(VectorAnnotation item)
        {
            string fontName = string.IsNullOrWhiteSpace(item.FontFamily) ? "Microsoft YaHei UI" : item.FontFamily;
            if (!string.Equals(_inlineTextFontFamilyName, fontName, StringComparison.Ordinal))
            {
                InlineTextBox.FontFamily = new FontFamily(fontName);
                _inlineTextFontFamilyName = fontName;
            }

            double uiFontSize = Math.Max(4.0, item.FontSize * (_logicalHeight / _pixelHeight));
            if (Math.Abs(InlineTextBox.FontSize - uiFontSize) > 0.05)
            {
                InlineTextBox.FontSize = uiFontSize;
            }

            var targetWeight = item.IsBold ? FontWeights.Bold : FontWeights.Normal;
            if (InlineTextBox.FontWeight.Weight != targetWeight.Weight)
            {
                InlineTextBox.FontWeight = targetWeight;
            }

            var targetStyle = item.IsItalic ? FontStyle.Italic : FontStyle.Normal;
            if (InlineTextBox.FontStyle != targetStyle)
            {
                InlineTextBox.FontStyle = targetStyle;
            }

            if (!_inlineTextColor.HasValue || _inlineTextColor.Value != item.StrokeColor)
            {
                InlineTextBox.Foreground = new SolidColorBrush(item.StrokeColor);
                _inlineTextColor = item.StrokeColor;
            }
        }

        private void StartCaretBlink()
        {
            _caretBlinkVisible = true;
            _caretBlinkTimer.Stop();
            _caretBlinkTimer.Start();
        }

        private void StopCaretBlink()
        {
            _caretBlinkTimer.Stop();
            _caretBlinkVisible = false;
        }

        private void CaretBlinkTimer_Tick(object sender, object e)
        {
            if (_editingTextAnnotation == null || !_isInlineEditorFocused || _isTextResizing)
            {
                TextCaretVisual.Visibility = Visibility.Collapsed;
                if (_editingTextAnnotation == null || !_isInlineEditorFocused)
                {
                    StopCaretBlink();
                }
                return;
            }

            _caretBlinkVisible = !_caretBlinkVisible;
            if (InlineTextBox.SelectionLength == 0)
            {
                TextCaretVisual.Visibility = _caretBlinkVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                TextCaretVisual.Visibility = Visibility.Collapsed;
            }
        }

        private Brush GetSelectionAccentBrush()
        {
            if (_cachedSelectionAccentBrush == null)
            {
                if (Application.Current?.Resources != null &&
                    Application.Current.Resources.TryGetValue("SystemControlHighlightAccentBrush", out object res) &&
                    res is Brush brush)
                {
                    _cachedSelectionAccentBrush = brush;
                }
                else
                {
                    _cachedSelectionAccentBrush = new SolidColorBrush(Color.FromArgb(255, 0, 120, 215));
                }
            }
            return _cachedSelectionAccentBrush;
        }

        private void UpdateTextCaretAndSelectionVisuals()
        {
            var item = _editingTextAnnotation;
            if (item == null ||
                _activeTool != AnnotationKind.Text ||
                InlineTextBox.Visibility != Visibility.Visible ||
                _canvasDevice == null)
            {
                TextSelectionCanvas.Visibility = Visibility.Collapsed;
                TextSelectionCanvas.Children.Clear();
                TextCaretVisual.Visibility = Visibility.Collapsed;
                return;
            }

            // 拖拽字号期间隐藏闪烁光标与选区，避免高频重建 UI 子元素，松手后立即恢复精确位置
            if (_isTextResizing)
            {
                TextSelectionCanvas.Visibility = Visibility.Collapsed;
                TextCaretVisual.Visibility = Visibility.Collapsed;
                return;
            }

            int selStart = InlineTextBox.SelectionStart;
            int selLen = InlineTextBox.SelectionLength;
            float maxW = (float)Math.Max(24.0, item.Width > 1.0 ? item.Width + 4.0 : 4096.0);
            var layout = VectorAnnotationRenderer.ComputeTextCaretAndSelection(_canvasDevice, item, selStart, selLen, maxW);

            // 1. 更新选区高亮矩形
            TextSelectionCanvas.Children.Clear();
            if (_isInlineEditorFocused && layout.SelectionRects.Count > 0)
            {
                var accent = GetSelectionAccentBrush();
                for (int i = 0; i < layout.SelectionRects.Count; i++)
                {
                    var r = layout.SelectionRects[i];
                    var rect = new Rectangle
                    {
                        Fill = accent,
                        Opacity = 0.35,
                        Width = Math.Max(1.0, PxToUiX(r.Width)),
                        Height = Math.Max(1.0, PxToUiY(r.Height)),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(rect, PxToUiX(item.X + r.X));
                    Canvas.SetTop(rect, PxToUiY(item.Y + r.Y));
                    TextSelectionCanvas.Children.Add(rect);
                }
                TextSelectionCanvas.Visibility = Visibility.Visible;
            }
            else
            {
                TextSelectionCanvas.Visibility = Visibility.Collapsed;
            }

            // 2. 更新闪烁光标位置与尺寸
            if (_isInlineEditorFocused && selLen == 0 && _caretBlinkVisible)
            {
                double invZ = InvZoom;
                double caretW = Math.Max(1.5, 2.0 * invZ);
                var c = layout.CaretRect;
                TextCaretVisual.Width = caretW;
                TextCaretVisual.CornerRadius = new CornerRadius(caretW * 0.5);
                TextCaretVisual.BorderThickness = new Thickness(0.5 * invZ);
                TextCaretVisual.Height = Math.Max(4.0 * invZ, PxToUiY(c.Height));
                Canvas.SetLeft(TextCaretVisual, PxToUiX(item.X + c.X) - caretW * 0.5);
                Canvas.SetTop(TextCaretVisual, PxToUiY(item.Y + c.Y));
                TextCaretVisual.Visibility = Visibility.Visible;
            }
            else
            {
                TextCaretVisual.Visibility = Visibility.Collapsed;
            }
        }

        private void UpdateTextBoundsFromContent(VectorAnnotation item)
        {
            if (item == null || item.Kind != AnnotationKind.Text) return;
            float maxW = Math.Max(120f, (float)(_pixelWidth - item.X));
            Size measured = VectorAnnotationRenderer.MeasureTextSize(_canvasDevice, item, maxW);
            item.Width = Math.Min(maxW, measured.Width);
            item.Height = measured.Height;
        }

        private void InlineTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isSyncingInlineTextBox || _editingTextAnnotation == null)
                return;

            _editingTextAnnotation.Text = InlineTextBox.Text ?? string.Empty;
            UpdateTextBoundsFromContent(_editingTextAnnotation);
            if (_isInlineEditorFocused)
            {
                StartCaretBlink();
            }
            RefreshOverlayVisuals();

            // 编辑态全部文字（含无描边与带描边）均由底层 Win2D 统一渲染，需实时刷新预览
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void InlineTextBox_SelectionChanged(object sender, RoutedEventArgs e)
        {
            if (_isSyncingInlineTextBox || _editingTextAnnotation == null || _isTextResizing)
                return;

            if (_isInlineEditorFocused)
            {
                StartCaretBlink();
            }
            UpdateTextCaretAndSelectionVisuals();
        }

        private void InlineTextBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (_editingTextAnnotation == null)
                return;

            _isInlineEditorFocused = true;
            StartCaretBlink();
            UpdateTextCaretAndSelectionVisuals();
        }

        private void InlineTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _isInlineEditorFocused = false;
            StopCaretBlink();
            UpdateTextCaretAndSelectionVisuals();
        }

        private void InlineTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                CommitTextEditing();
                e.Handled = true;
            }
        }

        private void TextResizeThumb_TrackPointerPosition(object sender, PointerRoutedEventArgs e)
        {
            _lastTextResizeUiPos = e.GetCurrentPoint(RootGrid).Position;
        }

        private void TextResizeThumb_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverHandle = true;
            SetCursor(CoreCursorType.SizeNorthwestSoutheast);
        }

        private void ScheduleTextResizeFrame()
        {
            _textResizeFramePending = true;
            if (!_isTextResizeHooked)
            {
                _isTextResizeHooked = true;
                CompositionTarget.Rendering += OnTextResizeRenderingFrame;
            }
        }

        private void StopTextResizeFrameLoop()
        {
            if (_isTextResizeHooked)
            {
                _isTextResizeHooked = false;
                CompositionTarget.Rendering -= OnTextResizeRenderingFrame;
            }
        }

        private void OnTextResizeRenderingFrame(object sender, object e)
        {
            if (!_textResizeFramePending)
            {
                if (!_isTextResizing)
                {
                    StopTextResizeFrameLoop();
                }
                return;
            }

            _textResizeFramePending = false;
            ApplyPendingTextResize();

            if (!_isTextResizing)
            {
                StopTextResizeFrameLoop();
            }
        }

        private void ApplyPendingTextResize()
        {
            var target = _resizingTextTarget ?? _editingTextAnnotation ?? _selectedAnnotation;
            if (target == null || target.Kind != AnnotationKind.Text) return;

            double newW, newH;
            if (_textResizeHasAbsoluteStart && _lastTextResizeUiPos.HasValue)
            {
                // 直接使用 RootGrid 绝对指针坐标计算新宽高，彻底避免 Thumb 移动造成的正反馈震荡
                double curPxX = UiToPxX(_lastTextResizeUiPos.Value.X);
                double curPxY = UiToPxY(_lastTextResizeUiPos.Value.Y);
                newW = Math.Max(16.0, curPxX - _textResizeStartPointerOffsetX - target.X);
                newH = Math.Max(16.0, curPxY - _textResizeStartPointerOffsetY - target.Y);
            }
            else
            {
                newW = Math.Max(16.0, _textResizeOrigW + _textResizeTotalDx);
                newH = Math.Max(16.0, _textResizeOrigH + _textResizeTotalDy);
            }
            double newDiag = Math.Sqrt(newW * newW + newH * newH);

            // 按 0.5px 量化防抖，避免亚像素微抖动重复触发 TextLayout 测量与 GPU 重绘
            float nextFontSize = (float)(Math.Round(VectorAnnotation.ComputeScaledFontSize(
                _textResizeInitialFontSize,
                _textResizeInitialDiag,
                newDiag) * 2.0) / 2.0);
            if (Math.Abs(nextFontSize - target.FontSize) < 0.01f)
                return;

            target.FontSize = nextFontSize;
            UpdateTextBoundsFromContent(target);

            // 缩放期间绝不修改 InlineTextBox 的 FontSize/Width/Height，彻底消除 RichEdit 重排卡顿；
            // 仅刷新 Win2D 矢量画面与轻量边框/徽章
            ShowDragBadge($"字号 {(int)Math.Round(target.FontSize)} px", PxToUiX(target.X + target.Width), PxToUiY(target.Y + target.Height));
            RefreshOverlayVisuals();
            AnnotationsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void TextResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
        {
            var target = _editingTextAnnotation ?? _hoveredTextAnnotation ?? _selectedAnnotation;
            if (target == null || target.Kind != AnnotationKind.Text) return;
            _resizingTextTarget = target;
            _hoveredTextAnnotation = target;
            _isTextResizing = true;
            _textResizeFramePending = false;

            if (_editingTextAnnotation == target)
            {
                TextSelectionCanvas.Visibility = Visibility.Collapsed;
                TextCaretVisual.Visibility = Visibility.Collapsed;
            }

            _textResizeInitialFontSize = target.FontSize;
            _textResizeOrigW = Math.Max(16.0, target.Width);
            _textResizeOrigH = Math.Max(16.0, target.Height);
            _textResizeInitialDiag = Math.Sqrt(_textResizeOrigW * _textResizeOrigW + _textResizeOrigH * _textResizeOrigH);
            _textResizeTotalDx = 0;
            _textResizeTotalDy = 0;

            if (_lastTextResizeUiPos.HasValue)
            {
                double startPxX = UiToPxX(_lastTextResizeUiPos.Value.X);
                double startPxY = UiToPxY(_lastTextResizeUiPos.Value.Y);
                _textResizeStartPointerOffsetX = startPxX - (target.X + _textResizeOrigW);
                _textResizeStartPointerOffsetY = startPxY - (target.Y + _textResizeOrigH);
                _textResizeHasAbsoluteStart = true;
            }
            else
            {
                _textResizeHasAbsoluteStart = false;
            }
        }

        private void TextResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            var target = _resizingTextTarget ?? _editingTextAnnotation ?? _selectedAnnotation;
            if (target == null || target.Kind != AnnotationKind.Text) return;

            if (!_textResizeHasAbsoluteStart || !_lastTextResizeUiPos.HasValue)
            {
                _textResizeTotalDx += UiToPxX(e.HorizontalChange);
                _textResizeTotalDy += UiToPxY(e.VerticalChange);
            }

            ScheduleTextResizeFrame();
        }

        private void TextResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            StopTextResizeFrameLoop();
            if (_textResizeFramePending)
            {
                _textResizeFramePending = false;
                ApplyPendingTextResize();
            }

            var resizedTarget = _resizingTextTarget;
            bool fontSizeChanged = resizedTarget != null &&
                                   Math.Abs(resizedTarget.FontSize - _textResizeInitialFontSize) > 0.01f;
            bool shouldCommitFontSize = fontSizeChanged && !ReferenceEquals(resizedTarget, _editingTextAnnotation);
            Point? releaseUiPos = _lastTextResizeUiPos;
            _isTextResizing = false;
            _resizingTextTarget = null;
            _textResizeHasAbsoluteStart = false;
            _lastTextResizeUiPos = null;
            _isPointerOverHandle = false;
            HideDragBadge();

            if (releaseUiPos.HasValue)
            {
                _isPointerInsideCanvas = IsPointInsideCanvas(releaseUiPos.Value);
            }

            if (_activeTool == AnnotationKind.Text && _editingTextAnnotation == null)
            {
                // 非编辑态下结束字号缩放后不锁定 _selectedAnnotation，并立刻按松手位置重算悬停态
                if (_selectedAnnotation != null)
                {
                    _selectedAnnotation = null;
                    SelectionChanged?.Invoke(this, null);
                }

                if (!e.Canceled && releaseUiPos.HasValue && _isPointerInsideCanvas)
                {
                    if (resizedTarget != null && (_annotations?.Contains(resizedTarget) == true) &&
                        IsPointOverTextResizeThumb(resizedTarget, releaseUiPos.Value))
                    {
                        _hoveredTextAnnotation = resizedTarget;
                        RefreshOverlayVisuals();
                        SetCursor(CoreCursorType.SizeNorthwestSoutheast);
                        if (shouldCommitFontSize) AnnotationEditCommitted?.Invoke(this, "调整字号");
                        return;
                    }

                    var hitText = FindTopTextHit(releaseUiPos.Value, out TextHitZone zone);
                    _hoveredTextAnnotation = hitText;
                    RefreshOverlayVisuals();
                    SetCursor(hitText != null && zone == TextHitZone.BorderMove
                        ? CoreCursorType.SizeAll
                        : CoreCursorType.IBeam);
                    if (shouldCommitFontSize) AnnotationEditCommitted?.Invoke(this, "调整字号");
                    return;
                }

                _hoveredTextAnnotation = null;
                RefreshOverlayVisuals();
                UpdateDefaultCursor();
                if (shouldCommitFontSize) AnnotationEditCommitted?.Invoke(this, "调整字号");
                return;
            }

            if (_editingTextAnnotation != null)
            {
                // 拖拽结束后一次性将最新字号与边界同步回透明 InlineTextBox，保证后续输入与 IME 候选框定位正确
                ApplyStyleToInlineTextBox(_editingTextAnnotation);
                _isInlineEditorFocused = true;
                StartCaretBlink();
            }

            RefreshOverlayVisuals();
            if (_editingTextAnnotation != null)
            {
                if (!e.Canceled && releaseUiPos.HasValue && _isPointerInsideCanvas)
                {
                    if (IsPointOverTextResizeThumb(_editingTextAnnotation, releaseUiPos.Value))
                        SetCursor(CoreCursorType.SizeNorthwestSoutheast);
                    else if (HitTestTextZone(_editingTextAnnotation, releaseUiPos.Value) == TextHitZone.BorderMove)
                        SetCursor(CoreCursorType.SizeAll);
                    else
                        SetCursor(CoreCursorType.IBeam);
                }
                else
                {
                    UpdateDefaultCursor();
                }
                InlineTextBox.Focus(FocusState.Programmatic);
                UpdateTextCaretAndSelectionVisuals();
            }
            else
            {
                UpdateDefaultCursor();
            }
        }

        private void Handle_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverHandle = false;
            if (!_isDraggingCornerArc && !_isCreating && !_isMoving && _resizingTextTarget == null)
            {
                UpdateDefaultCursor();
            }
        }

        #endregion
    }
}

using MicroWinUICore;
using MicroWinUI.Rendering;
using MicroWinUI.Settings;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace MicroWinUI.Screenshot
{
    public enum ScreenshotToolMode
    {
        Select,
        Text,
        Rectangle,
        Ellipse,
        Arrow,
        Ballpoint,
        Pencil,
        Highlighter,
        Eraser,
        ColorPicker
    }

    /// <summary>
    /// 跨屏截图悬浮工具栏页面（左侧含 6 点抓手，复用共享 SunValley 工具栏样式与 ToolSettingsModel）
    /// </summary>
    public sealed partial class ScreenshotToolbarPage : Page
    {
        public event EventHandler<ScreenshotToolMode> ToolChanged;
        public event EventHandler<VectorAnnotation> ActiveAnnotationStyleEdited;
        public event EventHandler EraseAllRequested;
        public event EventHandler UndoRequested;
        public event EventHandler RedoRequested;
        public event EventHandler PinRequested;
        public event EventHandler OpenInEditorRequested;
        public event EventHandler SaveRequested;
        public event EventHandler CancelRequested;
        public event EventHandler CompleteRequested;
        public event EventHandler DragGripStarted;
        public event EventHandler DragGripMoved;
        public event EventHandler DragGripEnded;
        public event EventHandler ContentSizeChanged;
        public event EventHandler TextConfigPanelClosed;
        public event EventHandler PointerHovered;

        private ToolSettingsModel _settings;
        private Func<AnnotationKind, VectorAnnotation> _getSelectedAnnotation;
        private ScreenshotToolMode _activeTool = ScreenshotToolMode.Select;
        private bool _isUpdatingUi = false;
        private bool _isDraggingGrip = false;
        private bool _isPointerOverGrip = false;
        private bool _controlsInitialized = false;
        private bool _isApplyingActiveTool = false;
        private bool _isApplyingPersistedInkSettings = false;
        private bool _inkToolbarReadyForPersist = false;
        private int _openColorPickerCount = 0;
        private bool _isConfigPanelOpen = false;
        private Flyout _activeCustomColorFlyout = null;
        private IntPtr _activeCustomColorPopupHwnd = IntPtr.Zero;
        private HashSet<IntPtr> _preCustomFlyoutVisibleHwnds = null;
        private readonly CustomColorOutsideClickFilter _customColorOutsideClickFilter;
        private bool _isOutsideClickFilterAttached = false;
        private readonly HashSet<FrameworkElement> _hookedConfigPanels = new HashSet<FrameworkElement>();
        private readonly HashSet<UIElement> _hookedPopupChildren = new HashSet<UIElement>();
        private readonly FlyoutDragCaptureGuard _flyoutDragGuard;
        private readonly CompositionRoundedAcrylicHelper _roundedAcrylic;

        public bool IsFlyoutOpen => _isConfigPanelOpen || _openColorPickerCount > 0 || HasOpenXamlPopups();

        public ScreenshotToolbarPage()
        {
            _isUpdatingUi = true;
            try
            {
                this.InitializeComponent();
            }
            finally
            {
                _isUpdatingUi = false;
            }

            // 即使子按钮标记 Pointer 事件已处理，也要在工具栏区域内保持默认箭头光标（抓手区域除外）
            var keepArrowHandler = new PointerEventHandler(ToolbarRootBorder_KeepArrowCursor);
            ToolbarRootBorder.AddHandler(UIElement.PointerEnteredEvent, keepArrowHandler, true);
            ToolbarRootBorder.AddHandler(UIElement.PointerMovedEvent, keepArrowHandler, true);
            ToolbarRootBorder.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) =>
            {
                DismissActiveCustomColorFlyout();
            }), true);

            _flyoutDragGuard = new FlyoutDragCaptureGuard(this);
            _customColorOutsideClickFilter = new CustomColorOutsideClickFilter(this);
            _roundedAcrylic = new CompositionRoundedAcrylicHelper(AcrylicBackdropHost, ToolbarRootBorder, cornerRadius: 8f, blurAmount: 30f);
            this.Loaded += ScreenshotToolbarPage_Loaded;
            this.Unloaded += ScreenshotToolbarPage_Unloaded;
        }

        private void ScreenshotToolbarPage_Loaded(object sender, RoutedEventArgs e)
        {
            _roundedAcrylic.Attach();
            _flyoutDragGuard.Attach();
            if (!_isOutsideClickFilterAttached)
            {
                _isOutsideClickFilterAttached = true;
                System.Windows.Forms.Application.AddMessageFilter(_customColorOutsideClickFilter);
            }
            ConfigureNativeInkToolbarPopups();
            _inkToolbarReadyForPersist = false;
            ApplyPersistedInkSettingsToToolbar();
            _ = this.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                ApplyPersistedInkSettingsToToolbar();
                _inkToolbarReadyForPersist = true;
            });
            UpdateToggleStates();
        }

        private void ApplyPersistedInkSettingsToToolbar()
        {
            if (_settings == null) return;
            _isApplyingPersistedInkSettings = true;
            try
            {
                InkToolbarSettingsSyncHelper.ApplyToButtons(BallpointPenButton, PencilButton, HighlighterButton, _settings);
            }
            finally
            {
                _isApplyingPersistedInkSettings = false;
            }
        }

        private void PersistToolStatus()
        {
            if (_settings != null)
            {
                AppSettingsStore.Instance.SaveStatusFrom(_settings);
            }
        }

        private void ScreenshotToolbarPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        public void Cleanup()
        {
            _inkToolbarReadyForPersist = false;
            if (_isOutsideClickFilterAttached)
            {
                _isOutsideClickFilterAttached = false;
                try { System.Windows.Forms.Application.RemoveMessageFilter(_customColorOutsideClickFilter); } catch { }
            }
            _roundedAcrylic?.Dispose();
            _flyoutDragGuard?.Dispose();
        }

        private sealed class CustomColorOutsideClickFilter : System.Windows.Forms.IMessageFilter
        {
            private const int WM_NCLBUTTONDOWN = 0x00A1;
            private const int WM_LBUTTONDOWN = 0x0201;

            private readonly ScreenshotToolbarPage _owner;

            public CustomColorOutsideClickFilter(ScreenshotToolbarPage owner)
            {
                _owner = owner;
            }

            public bool PreFilterMessage(ref System.Windows.Forms.Message m)
            {
                if (m.Msg != WM_LBUTTONDOWN && m.Msg != WM_NCLBUTTONDOWN) return false;
                if (_owner._activeCustomColorFlyout == null) return false;

                IntPtr popupHwnd = _owner._activeCustomColorPopupHwnd;
                if (popupHwnd == IntPtr.Zero || !Win32API.IsWindowVisible(popupHwnd))
                {
                    popupHwnd = _owner.ResolveNewCustomColorPopupHwnd();
                    if (popupHwnd != IntPtr.Zero)
                    {
                        _owner._activeCustomColorPopupHwnd = popupHwnd;
                    }
                }

                if (popupHwnd == IntPtr.Zero || !Win32API.IsWindowVisible(popupHwnd)) return false;

                if (m.HWnd == popupHwnd || Win32API.IsChild(popupHwnd, m.HWnd))
                {
                    return false;
                }

                _ = _owner.Dispatcher.RunAsync(CoreDispatcherPriority.High, () =>
                {
                    _owner.DismissActiveCustomColorFlyout();
                });

                // 保留父级参数面板与工具栏的正常点击交互
                return false;
            }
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

        private IntPtr ResolveNewCustomColorPopupHwnd()
        {
            var pre = _preCustomFlyoutVisibleHwnds;
            if (pre == null) return IntPtr.Zero;

            IntPtr found = IntPtr.Zero;
            try
            {
                uint tid = Win32API.GetCurrentThreadId();
                Win32API.EnumThreadWndProc callback = (hWnd, lParam) =>
                {
                    if (Win32API.IsWindowVisible(hWnd) && !pre.Contains(hWnd))
                    {
                        found = hWnd;
                        return false;
                    }
                    return true;
                };
                Win32API.EnumThreadWindows(tid, callback, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        private static bool VisualTreeContains(DependencyObject root, DependencyObject target)
        {
            if (root == null || target == null) return false;
            if (ReferenceEquals(root, target)) return true;

            int count = 0;
            try { count = VisualTreeHelper.GetChildrenCount(root); } catch { }
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = null;
                try { child = VisualTreeHelper.GetChild(root, i); } catch { }
                if (child != null && VisualTreeContains(child, target))
                {
                    return true;
                }
            }
            return false;
        }

        private void ConfigureNativeInkToolbarPopups()
        {
            InkToolbarToolButton[] buttons = { BallpointPenButton, PencilButton, HighlighterButton, EraserButton };
            for (int i = 0; i < buttons.Length; i++)
            {
                var btn = buttons[i];
                if (btn == null) continue;
                try
                {
                    var flyout = FlyoutBase.GetAttachedFlyout(btn);
                    if (flyout != null)
                    {
                        flyout.ShouldConstrainToRootBounds = false;
                    }
                }
                catch { }

                if (_hookedConfigPanels.Add(btn))
                {
                    btn.Click += (s, args) => HookOpenPopupsForArrowCursor();
                }
            }
        }

        private bool HasOpenXamlPopups()
        {
            try
            {
                var xr = this.XamlRoot;
                if (xr == null) return false;
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xr);
                if (popups == null || popups.Count == 0) return false;
                HookOpenPopupsFromList(popups);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void HookOpenPopupsForArrowCursor()
        {
            try
            {
                var xr = this.XamlRoot;
                if (xr == null) return;
                HookOpenPopupsFromList(VisualTreeHelper.GetOpenPopupsForXamlRoot(xr));
            }
            catch { }
        }

        private void HookOpenPopupsFromList(IReadOnlyList<Popup> popups)
        {
            if (popups == null) return;
            _flyoutDragGuard?.NotifyPopupTreeActive();
            for (int i = 0; i < popups.Count; i++)
            {
                var child = popups[i]?.Child;
                if (child != null && _hookedPopupChildren.Add(child))
                {
                    child.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((s, e) =>
                    {
                        if (!_isDraggingGrip && !_isPointerOverGrip)
                        {
                            SetCursor(CoreCursorType.Arrow);
                        }
                    }), true);
                }
            }
        }

        public void Initialize(ToolSettingsModel settings, Func<AnnotationKind, VectorAnnotation> getSelectedAnnotation)
        {
            _settings = settings ?? new ToolSettingsModel();
            _getSelectedAnnotation = getSelectedAnnotation;

            if (!_controlsInitialized)
            {
                PopulateFontComboBox();
                BuildAllSwatches();
                _controlsInitialized = true;
            }

            SetActiveTool(ScreenshotToolMode.Select, raiseEvent: false);
            SyncAllUi();
        }

        public void UpdateUndoRedoStates(bool canUndo, bool canRedo)
        {
            if (UndoButton != null) UndoButton.IsEnabled = canUndo;
            if (RedoButton != null) RedoButton.IsEnabled = canRedo;
        }

        public void SetActiveTool(ScreenshotToolMode tool, bool raiseEvent = true)
        {
            _activeTool = tool;
            UpdateToggleStates();
            if (raiseEvent)
            {
                ToolChanged?.Invoke(this, tool);
            }
        }

        public void SyncUiForAnnotation(AnnotationKind kind)
        {
            if (!_controlsInitialized || _settings == null) return;
            _isUpdatingUi = true;
            try
            {
                var target = _getSelectedAnnotation?.Invoke(kind);
                switch (kind)
                {
                    case AnnotationKind.Rectangle:
                    {
                        Color color = target?.StrokeColor ?? _settings.RectColor;
                        Color fill = target?.EffectiveFillColor ?? _settings.RectFillColor;
                        float thick = target?.StrokeThickness ?? _settings.RectThickness;
                        bool filled = target?.IsFilled ?? _settings.RectFilled;
                        float corner = target?.CornerRadiusRatio ?? _settings.RectCornerRatio;
                        RectThicknessSlider.Value = thick;
                        RectThicknessValueText.Text = $"{(int)Math.Round(thick)} px";
                        RectCornerSlider.Value = Math.Round(corner * 100.0);
                        RectCornerValueText.Text = $"{(int)Math.Round(corner * 100.0)}%";
                        RefreshSwatches(RectColorSwatchesPanel, color);
                        RefreshSwatches(RectFillColorSwatchesPanel, fill, isNone: !filled);
                        break;
                    }
                    case AnnotationKind.Ellipse:
                    {
                        Color color = target?.StrokeColor ?? _settings.EllipseColor;
                        Color fill = target?.EffectiveFillColor ?? _settings.EllipseFillColor;
                        float thick = target?.StrokeThickness ?? _settings.EllipseThickness;
                        bool filled = target?.IsFilled ?? _settings.EllipseFilled;
                        EllipseThicknessSlider.Value = thick;
                        EllipseThicknessValueText.Text = $"{(int)Math.Round(thick)} px";
                        RefreshSwatches(EllipseColorSwatchesPanel, color);
                        RefreshSwatches(EllipseFillColorSwatchesPanel, fill, isNone: !filled);
                        break;
                    }
                    case AnnotationKind.Text:
                    {
                        string font = target?.FontFamily ?? _settings.TextFontFamily;
                        float size = target?.FontSize ?? _settings.TextFontSize;
                        Color color = target?.StrokeColor ?? _settings.TextColor;
                        bool bold = target?.IsBold ?? _settings.TextBold;
                        bool italic = target?.IsItalic ?? _settings.TextItalic;
                        bool outline = target?.HasTextOutline ?? _settings.TextHasOutline;
                        float outlineThick = target?.TextOutlineThickness ?? _settings.TextOutlineThickness;
                        Color outlineColor = target?.TextOutlineColor ?? _settings.TextOutlineColor;
                        SelectComboByText(TextFontComboBox, font);
                        TextFontSizeSlider.Value = Math.Max(8, Math.Min(400, size));
                        TextFontSizeValueText.Text = $"{(int)Math.Round(size)} px";
                        TextBoldCheckBox.IsChecked = bold;
                        TextItalicCheckBox.IsChecked = italic;
                        TextOutlineThicknessSlider.IsEnabled = outline;
                        TextOutlineThicknessSlider.Value = outlineThick;
                        TextOutlineThicknessValueText.Text = $"{outlineThick:0.#} px";
                        RefreshSwatches(TextColorSwatchesPanel, color);
                        RefreshSwatches(TextOutlineColorSwatchesPanel, outlineColor, isNone: !outline);
                        break;
                    }
                    case AnnotationKind.Arrow:
                    {
                        Color color = target?.StrokeColor ?? _settings.ArrowColor;
                        float thick = target?.StrokeThickness ?? _settings.ArrowThickness;
                        ArrowHeadStyle style = target?.ArrowHeadStyle ?? _settings.ArrowHeadStyle;
                        ArrowDirection dir = target?.ArrowDirection ?? _settings.ArrowDirection;
                        bool rounded = target?.IsRounded ?? _settings.ArrowRounded;
                        ArrowThicknessSlider.Value = thick;
                        ArrowThicknessValueText.Text = $"{(int)Math.Round(thick)} px";
                        SelectComboByTag(ArrowStyleComboBox, style.ToString());
                        SelectComboByTag(ArrowDirectionComboBox, dir.ToString());
                        ArrowRoundedCheckBox.IsChecked = rounded;
                        RefreshSwatches(ArrowColorSwatchesPanel, color);
                        break;
                    }
                }
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void SyncAllUi()
        {
            if (!_controlsInitialized || _settings == null) return;
            SyncUiForAnnotation(AnnotationKind.Rectangle);
            SyncUiForAnnotation(AnnotationKind.Ellipse);
            SyncUiForAnnotation(AnnotationKind.Text);
            SyncUiForAnnotation(AnnotationKind.Arrow);
        }

        public void SetActiveToolSilent(ScreenshotToolMode tool)
        {
            _activeTool = tool;
            UpdateToggleStates();
        }

        private void UpdateToggleStates()
        {
            if (_isApplyingActiveTool) return;
            _isApplyingActiveTool = true;
            try
            {
                bool isExternal = _activeTool != ScreenshotToolMode.Ballpoint &&
                                  _activeTool != ScreenshotToolMode.Pencil &&
                                  _activeTool != ScreenshotToolMode.Highlighter &&
                                  _activeTool != ScreenshotToolMode.Eraser;

                SelectToolButton.IsChecked = _activeTool == ScreenshotToolMode.Select;
                TextToolButton.IsChecked = _activeTool == ScreenshotToolMode.Text;
                RectToolButton.IsChecked = _activeTool == ScreenshotToolMode.Rectangle;
                EllipseToolButton.IsChecked = _activeTool == ScreenshotToolMode.Ellipse;
                ArrowToolButton.IsChecked = _activeTool == ScreenshotToolMode.Arrow;
                ColorPickerToolButton.IsChecked = _activeTool == ScreenshotToolMode.ColorPicker;

                if (ScreenshotInkToolbar != null && ExternalToolPlaceholderButton != null)
                {
                    if (isExternal)
                    {
                        if (!ReferenceEquals(ScreenshotInkToolbar.ActiveTool, ExternalToolPlaceholderButton))
                        {
                            ScreenshotInkToolbar.ActiveTool = ExternalToolPlaceholderButton;
                        }
                    }
                    else
                    {
                        InkToolbarToolButton target = _activeTool switch
                        {
                            ScreenshotToolMode.Ballpoint => BallpointPenButton,
                            ScreenshotToolMode.Pencil => PencilButton,
                            ScreenshotToolMode.Highlighter => HighlighterButton,
                            _ => EraserButton
                        };
                        if (target != null && !ReferenceEquals(ScreenshotInkToolbar.ActiveTool, target))
                        {
                            ScreenshotInkToolbar.ActiveTool = target;
                        }
                    }
                }
            }
            finally
            {
                _isApplyingActiveTool = false;
            }
        }

        private void ScreenshotInkToolbar_ActiveToolChanged(InkToolbar sender, object args)
        {
            if (_isApplyingActiveTool || sender == null) return;
            var active = sender.ActiveTool;
            if (ReferenceEquals(active, ExternalToolPlaceholderButton)) return;

            ScreenshotToolMode mapped;
            if (ReferenceEquals(active, BallpointPenButton)) mapped = ScreenshotToolMode.Ballpoint;
            else if (ReferenceEquals(active, PencilButton)) mapped = ScreenshotToolMode.Pencil;
            else if (ReferenceEquals(active, HighlighterButton)) mapped = ScreenshotToolMode.Highlighter;
            else if (ReferenceEquals(active, EraserButton)) mapped = ScreenshotToolMode.Eraser;
            else return;

            bool changed = _activeTool != mapped;
            _activeTool = mapped;
            UpdateToggleStates();
            if (_inkToolbarReadyForPersist)
            {
                SyncNativeInkSettingsToModel();
            }
            HookOpenPopupsForArrowCursor();

            if (!_isDraggingGrip && !_isPointerOverGrip)
            {
                SetCursor(CoreCursorType.Arrow);
            }

            if (changed)
            {
                ToolChanged?.Invoke(this, mapped);
            }
        }

        private void ScreenshotInkToolbar_InkDrawingAttributesChanged(InkToolbar sender, object args)
        {
            if (_inkToolbarReadyForPersist && !_isApplyingPersistedInkSettings)
            {
                SyncNativeInkSettingsToModel();
                PersistToolStatus();
            }
            HookOpenPopupsForArrowCursor();
        }

        private void ScreenshotInkToolbar_EraseAllClicked(InkToolbar sender, object args)
        {
            EraseAllRequested?.Invoke(this, EventArgs.Empty);
        }

        private void SyncNativeInkSettingsToModel()
        {
            if (_settings == null || ScreenshotInkToolbar == null) return;
            try
            {
                var attrs = ScreenshotInkToolbar.InkDrawingAttributes;
                if (BallpointPenButton?.SelectedBrush is SolidColorBrush bBrush)
                {
                    _settings.BallpointColor = Color.FromArgb(255, bBrush.Color.R, bBrush.Color.G, bBrush.Color.B);
                }
                if (BallpointPenButton != null && BallpointPenButton.SelectedStrokeWidth > 0)
                {
                    _settings.BallpointSize = BallpointPenButton.SelectedStrokeWidth;
                }

                if (PencilButton?.SelectedBrush is SolidColorBrush pBrush)
                {
                    _settings.PencilColor = Color.FromArgb(255, pBrush.Color.R, pBrush.Color.G, pBrush.Color.B);
                }
                if (PencilButton != null && PencilButton.SelectedStrokeWidth > 0)
                {
                    _settings.PencilSize = PencilButton.SelectedStrokeWidth;
                }
                if (attrs != null && attrs.Kind == InkDrawingAttributesKind.Pencil && attrs.PencilProperties.Opacity > 0.0)
                {
                    _settings.PencilOpacity = attrs.PencilProperties.Opacity;
                }

                if (HighlighterButton?.SelectedBrush is SolidColorBrush hBrush)
                {
                    _settings.HighlighterColor = Color.FromArgb(255, hBrush.Color.R, hBrush.Color.G, hBrush.Color.B);
                }
                if (HighlighterButton != null && HighlighterButton.SelectedStrokeWidth > 0)
                {
                    _settings.HighlighterWidth = HighlighterButton.SelectedStrokeWidth;
                }
            }
            catch { }
        }

        /// <summary>
        /// 按原生 InkToolbar 当前参数导出缩放至物理像素的 InkDrawingAttributes（与独立编辑器保持 1:1 一致）
        /// </summary>
        public InkDrawingAttributes CreateScaledInkDrawingAttributes(ScreenshotToolMode tool, double dpiScale)
        {
            double s = dpiScale > 0 ? dpiScale : 1.0;
            SyncNativeInkSettingsToModel();

            if (tool == ScreenshotToolMode.Highlighter)
            {
                var baseAttrs = HiddenInkCanvas?.InkPresenter?.CopyDefaultDrawingAttributes();
                var attrs = new InkDrawingAttributes
                {
                    DrawAsHighlighter = true,
                    PenTip = PenTipShape.Rectangle,
                    IgnorePressure = baseAttrs?.IgnorePressure ?? true,
                    FitToCurve = baseAttrs?.FitToCurve ?? true
                };

                Color color = _settings?.HighlighterColor ?? Color.FromArgb(255, 255, 235, 59);
                if (HighlighterButton?.SelectedBrush is SolidColorBrush scb)
                {
                    color = Color.FromArgb(255, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                double w = (HighlighterButton != null && HighlighterButton.SelectedStrokeWidth > 0)
                    ? HighlighterButton.SelectedStrokeWidth
                    : (_settings?.HighlighterWidth ?? 16.0);
                attrs.Color = color;
                attrs.Size = new Windows.Foundation.Size(Math.Max(1.0, w * s), Math.Max(2.0, w * 2.0 * s));
                return attrs;
            }

            if (tool == ScreenshotToolMode.Pencil)
            {
                var toolbarAttrs = ScreenshotInkToolbar?.InkDrawingAttributes;
                double opacity = _settings?.PencilOpacity ?? 0.5;
                if (toolbarAttrs != null && toolbarAttrs.Kind == InkDrawingAttributesKind.Pencil && toolbarAttrs.PencilProperties.Opacity > 0.0)
                {
                    opacity = toolbarAttrs.PencilProperties.Opacity;
                }
                var attrs = InkDrawingAttributes.CreateForPencil();
                attrs.PencilProperties.Opacity = opacity;
                attrs.IgnorePressure = toolbarAttrs != null && toolbarAttrs.IgnorePressure;
                attrs.FitToCurve = toolbarAttrs == null || toolbarAttrs.FitToCurve;

                Color color = _settings?.PencilColor ?? Colors.Black;
                if (PencilButton?.SelectedBrush is SolidColorBrush scb)
                {
                    color = Color.FromArgb(255, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                double w = (PencilButton != null && PencilButton.SelectedStrokeWidth > 0)
                    ? PencilButton.SelectedStrokeWidth
                    : (_settings?.PencilSize ?? 6.0);
                attrs.Color = color;
                attrs.Size = new Windows.Foundation.Size(Math.Max(1.0, w * s), Math.Max(1.0, w * s));
                return attrs;
            }

            // Ballpoint
            {
                var toolbarAttrs = ScreenshotInkToolbar?.InkDrawingAttributes;
                Color color = _settings?.BallpointColor ?? Color.FromArgb(255, 255, 59, 48);
                if (BallpointPenButton?.SelectedBrush is SolidColorBrush scb)
                {
                    color = Color.FromArgb(255, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                double w = (BallpointPenButton != null && BallpointPenButton.SelectedStrokeWidth > 0)
                    ? BallpointPenButton.SelectedStrokeWidth
                    : (_settings?.BallpointSize ?? 4.0);
                return new InkDrawingAttributes
                {
                    Color = color,
                    Size = new Windows.Foundation.Size(Math.Max(1.0, w * s), Math.Max(1.0, w * s)),
                    FitToCurve = toolbarAttrs == null || toolbarAttrs.FitToCurve,
                    IgnorePressure = toolbarAttrs != null && toolbarAttrs.IgnorePressure
                };
            }
        }

        private void ToolButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is ToggleButton btn)) return;

            ScreenshotToolMode clicked = ScreenshotToolMode.Select;
            if (ReferenceEquals(btn, SelectToolButton)) clicked = ScreenshotToolMode.Select;
            else if (ReferenceEquals(btn, TextToolButton)) clicked = ScreenshotToolMode.Text;
            else if (ReferenceEquals(btn, RectToolButton)) clicked = ScreenshotToolMode.Rectangle;
            else if (ReferenceEquals(btn, EllipseToolButton)) clicked = ScreenshotToolMode.Ellipse;
            else if (ReferenceEquals(btn, ArrowToolButton)) clicked = ScreenshotToolMode.Arrow;
            else if (ReferenceEquals(btn, ColorPickerToolButton)) clicked = ScreenshotToolMode.ColorPicker;

            bool alreadyActive = clicked == _activeTool;
            _activeTool = clicked;
            UpdateToggleStates();

            if (!_isDraggingGrip && !_isPointerOverGrip)
            {
                SetCursor(CoreCursorType.Arrow);
            }

            if (!alreadyActive)
            {
                ToolChanged?.Invoke(this, clicked);
            }
            else if (FlyoutBase.GetAttachedFlyout(btn) != null)
            {
                SyncAllUi();
                FlyoutBase.ShowAttachedFlyout(btn);
            }
        }

        private void ToolbarRootBorder_KeepArrowCursor(object sender, PointerRoutedEventArgs e)
        {
            PointerHovered?.Invoke(this, EventArgs.Empty);
            if (!_isDraggingGrip && !_isPointerOverGrip)
            {
                SetCursor(CoreCursorType.Arrow);
            }
        }

        private void ToolbarRootBorder_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width > 10 && e.NewSize.Height > 10)
            {
                ContentSizeChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public bool DismissActiveCustomColorFlyout()
        {
            var flyout = _activeCustomColorFlyout;
            if (flyout == null)
            {
                _activeCustomColorPopupHwnd = IntPtr.Zero;
                _preCustomFlyoutVisibleHwnds = null;
                return false;
            }
            _activeCustomColorFlyout = null;
            _activeCustomColorPopupHwnd = IntPtr.Zero;
            _preCustomFlyoutVisibleHwnds = null;
            try
            {
                flyout.Hide();
            }
            catch { }
            try
            {
                var xr = this.XamlRoot;
                var content = flyout.Content;
                if (xr != null && content != null)
                {
                    var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xr);
                    if (popups != null)
                    {
                        for (int i = popups.Count - 1; i >= 0; i--)
                        {
                            var popup = popups[i];
                            if (popup != null && popup.IsOpen && popup.Child != null && VisualTreeContains(popup.Child, content))
                            {
                                popup.IsOpen = false;
                            }
                        }
                    }
                }
            }
            catch { }
            return true;
        }

        public bool DismissAllOpenFlyouts()
        {
            bool closedAny = DismissActiveCustomColorFlyout();
            try
            {
                var xr = this.XamlRoot;
                if (xr != null)
                {
                    var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xr);
                    if (popups != null && popups.Count > 0)
                    {
                        for (int i = popups.Count - 1; i >= 0; i--)
                        {
                            if (popups[i] != null && popups[i].IsOpen)
                            {
                                popups[i].IsOpen = false;
                                closedAny = true;
                            }
                        }
                    }
                }
            }
            catch { }
            return closedAny;
        }

        private static bool IsInsideCustomColorButton(DependencyObject source)
        {
            var cur = source;
            while (cur != null)
            {
                if (cur is FrameworkElement fe && fe.Tag is string tag && tag == ColorSwatchPanelHelper.CustomColorButtonTag)
                {
                    return true;
                }
                try { cur = VisualTreeHelper.GetParent(cur); }
                catch { break; }
            }
            return false;
        }

        private void ConfigPanel_Loaded(object sender, RoutedEventArgs e)
        {
            _isConfigPanelOpen = true;
            _flyoutDragGuard?.NotifyPopupTreeActive();
            if (!_isDraggingGrip && !_isPointerOverGrip)
            {
                SetCursor(CoreCursorType.Arrow);
            }
            if (sender is FrameworkElement panel && _hookedConfigPanels.Add(panel))
            {
                panel.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((s, pe) =>
                {
                    if (!_isDraggingGrip && !_isPointerOverGrip)
                    {
                        SetCursor(CoreCursorType.Arrow);
                    }
                }), true);
                panel.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, pe) =>
                {
                    if (_activeCustomColorFlyout != null && !IsInsideCustomColorButton(pe.OriginalSource as DependencyObject))
                    {
                        DismissActiveCustomColorFlyout();
                    }
                }), true);
            }
            SyncAllUi();
        }

        private void ConfigPanel_Unloaded(object sender, RoutedEventArgs e)
        {
            _isConfigPanelOpen = false;
            if (ReferenceEquals(sender, TextToolPanel))
            {
                TextConfigPanelClosed?.Invoke(this, EventArgs.Empty);
            }
        }

        private void PopulateFontComboBox()
        {
            var names = new List<string>();
            try
            {
                using (var installed = new System.Drawing.Text.InstalledFontCollection())
                {
                    names = installed.Families
                        .Select(f => f.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                }
            }
            catch { }

            if (names.Count == 0)
            {
                names.AddRange(new[] { "Microsoft YaHei UI", "Segoe UI", "Consolas", "Arial" });
            }

            _isUpdatingUi = true;
            try
            {
                TextFontComboBox.Items.Clear();
                foreach (var n in names)
                {
                    TextFontComboBox.Items.Add(n);
                }
                int idx = names.FindIndex(n => string.Equals(n, _settings.TextFontFamily, StringComparison.OrdinalIgnoreCase));
                TextFontComboBox.SelectedIndex = idx >= 0 ? idx : 0;
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void BuildAllSwatches()
        {
            BuildSwatches(
                RectColorSwatchesPanel,
                () => _getSelectedAnnotation?.Invoke(AnnotationKind.Rectangle)?.StrokeColor ?? _settings.RectColor,
                c =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Rectangle);
                    if (sel != null) { sel.StrokeColor = c; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.RectColor = c; PersistToolStatus(); }
                });
            BuildSwatches(
                RectFillColorSwatchesPanel,
                () => _getSelectedAnnotation?.Invoke(AnnotationKind.Rectangle)?.EffectiveFillColor ?? _settings.RectFillColor,
                c =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Rectangle);
                    if (sel != null) { sel.FillColor = c; sel.IsFilled = true; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.RectFillColor = c; _settings.RectFilled = true; PersistToolStatus(); }
                },
                includeNoneOption: true,
                noneTooltip: "无填充",
                isNoneGetter: () => !(_getSelectedAnnotation?.Invoke(AnnotationKind.Rectangle)?.IsFilled ?? _settings.RectFilled),
                onNoneSelected: () =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Rectangle);
                    if (sel != null) { sel.IsFilled = false; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.RectFilled = false; PersistToolStatus(); }
                });
            BuildSwatches(
                EllipseColorSwatchesPanel,
                () => _getSelectedAnnotation?.Invoke(AnnotationKind.Ellipse)?.StrokeColor ?? _settings.EllipseColor,
                c =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Ellipse);
                    if (sel != null) { sel.StrokeColor = c; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.EllipseColor = c; PersistToolStatus(); }
                });
            BuildSwatches(
                EllipseFillColorSwatchesPanel,
                () => _getSelectedAnnotation?.Invoke(AnnotationKind.Ellipse)?.EffectiveFillColor ?? _settings.EllipseFillColor,
                c =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Ellipse);
                    if (sel != null) { sel.FillColor = c; sel.IsFilled = true; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.EllipseFillColor = c; _settings.EllipseFilled = true; PersistToolStatus(); }
                },
                includeNoneOption: true,
                noneTooltip: "无填充",
                isNoneGetter: () => !(_getSelectedAnnotation?.Invoke(AnnotationKind.Ellipse)?.IsFilled ?? _settings.EllipseFilled),
                onNoneSelected: () =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Ellipse);
                    if (sel != null) { sel.IsFilled = false; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.EllipseFilled = false; PersistToolStatus(); }
                });
            BuildSwatches(
                TextColorSwatchesPanel,
                () => _getSelectedAnnotation?.Invoke(AnnotationKind.Text)?.StrokeColor ?? _settings.TextColor,
                c =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Text);
                    if (sel != null) { sel.StrokeColor = c; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.TextColor = c; PersistToolStatus(); }
                });
            BuildSwatches(
                TextOutlineColorSwatchesPanel,
                () => _getSelectedAnnotation?.Invoke(AnnotationKind.Text)?.TextOutlineColor ?? _settings.TextOutlineColor,
                c =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Text);
                    TextOutlineThicknessSlider.IsEnabled = true;
                    if (sel != null) { sel.TextOutlineColor = c; sel.HasTextOutline = true; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.TextOutlineColor = c; _settings.TextHasOutline = true; PersistToolStatus(); }
                },
                includeNoneOption: true,
                noneTooltip: "无描边",
                isNoneGetter: () => !(_getSelectedAnnotation?.Invoke(AnnotationKind.Text)?.HasTextOutline ?? _settings.TextHasOutline),
                onNoneSelected: () =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Text);
                    TextOutlineThicknessSlider.IsEnabled = false;
                    if (sel != null) { sel.HasTextOutline = false; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.TextHasOutline = false; PersistToolStatus(); }
                });
            BuildSwatches(
                ArrowColorSwatchesPanel,
                () => _getSelectedAnnotation?.Invoke(AnnotationKind.Arrow)?.StrokeColor ?? _settings.ArrowColor,
                c =>
                {
                    var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Arrow);
                    if (sel != null) { sel.StrokeColor = c; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                    else { _settings.ArrowColor = c; PersistToolStatus(); }
                });
        }

        private void BuildSwatches(
            StackPanel panel,
            Func<Color> getter,
            Action<Color> setter,
            bool includeNoneOption = false,
            string noneTooltip = "无",
            Func<bool> isNoneGetter = null,
            Action onNoneSelected = null)
        {
            ColorSwatchPanelHelper.BuildColorSwatches(
                panel,
                getter,
                setter,
                isUpdatingUi: () => _isUpdatingUi,
                constrainFlyoutToRootBounds: false,
                onFlyoutOpened: () => _openColorPickerCount++,
                onFlyoutClosed: () => _openColorPickerCount = Math.Max(0, _openColorPickerCount - 1),
                onPointerKeepArrow: () =>
                {
                    if (!_isDraggingGrip && !_isPointerOverGrip)
                    {
                        SetCursor(CoreCursorType.Arrow);
                    }
                },
                onCustomFlyoutOpening: f =>
                {
                    _preCustomFlyoutVisibleHwnds = CaptureCurrentThreadVisibleWindows();
                },
                onCustomFlyoutOpened: f =>
                {
                    if (_activeCustomColorFlyout != null && !ReferenceEquals(_activeCustomColorFlyout, f))
                    {
                        try { _activeCustomColorFlyout.Hide(); } catch { }
                    }
                    _activeCustomColorFlyout = f;
                    _activeCustomColorPopupHwnd = ResolveNewCustomColorPopupHwnd();
                    if (_activeCustomColorPopupHwnd == IntPtr.Zero)
                    {
                        _ = this.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                        {
                            if (ReferenceEquals(_activeCustomColorFlyout, f) && _activeCustomColorPopupHwnd == IntPtr.Zero)
                            {
                                _activeCustomColorPopupHwnd = ResolveNewCustomColorPopupHwnd();
                            }
                        });
                    }
                },
                onCustomFlyoutClosed: f =>
                {
                    if (ReferenceEquals(_activeCustomColorFlyout, f))
                    {
                        _activeCustomColorFlyout = null;
                        _activeCustomColorPopupHwnd = IntPtr.Zero;
                        _preCustomFlyoutVisibleHwnds = null;
                    }
                },
                includeNoneOption: includeNoneOption,
                noneTooltip: noneTooltip,
                isNoneGetter: isNoneGetter,
                onNoneSelected: onNoneSelected);
        }

        private static void RefreshSwatches(StackPanel panel, Color activeColor, bool isNone = false)
        {
            ColorSwatchPanelHelper.RefreshHighlight(panel, activeColor, isNone);
        }

        private static void SetSwatchesEnabled(StackPanel panel, bool enabled)
        {
            ColorSwatchPanelHelper.SetPanelEnabled(panel, enabled);
        }

        private void RectSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || !_controlsInitialized || _settings == null) return;
            var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Rectangle);
            if (ReferenceEquals(sender, RectThicknessSlider))
            {
                float t = (float)RectThicknessSlider.Value;
                RectThicknessValueText.Text = $"{(int)Math.Round(t)} px";
                if (sel != null) { sel.StrokeThickness = t; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.RectThickness = t; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, RectCornerSlider))
            {
                float r = (float)(RectCornerSlider.Value / 100.0);
                RectCornerValueText.Text = $"{(int)Math.Round(RectCornerSlider.Value)}%";
                if (sel != null) { sel.CornerRadiusRatio = r; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.RectCornerRatio = r; PersistToolStatus(); }
            }
        }

        private void EllipseSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || !_controlsInitialized || _settings == null) return;
            var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Ellipse);
            if (ReferenceEquals(sender, EllipseThicknessSlider))
            {
                float t = (float)EllipseThicknessSlider.Value;
                EllipseThicknessValueText.Text = $"{(int)Math.Round(t)} px";
                if (sel != null) { sel.StrokeThickness = t; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.EllipseThickness = t; PersistToolStatus(); }
            }
        }

        private void TextSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || !_controlsInitialized || _settings == null) return;
            var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Text);
            if (ReferenceEquals(sender, TextFontComboBox) && TextFontComboBox.SelectedItem is string font)
            {
                if (sel != null) { sel.FontFamily = font; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.TextFontFamily = font; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, TextFontSizeSlider))
            {
                float s = (float)TextFontSizeSlider.Value;
                TextFontSizeValueText.Text = $"{(int)Math.Round(s)} px";
                if (sel != null) { sel.FontSize = s; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.TextFontSize = s; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, TextBoldCheckBox))
            {
                bool b = TextBoldCheckBox.IsChecked == true;
                if (sel != null) { sel.IsBold = b; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.TextBold = b; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, TextItalicCheckBox))
            {
                bool it = TextItalicCheckBox.IsChecked == true;
                if (sel != null) { sel.IsItalic = it; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.TextItalic = it; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, TextOutlineThicknessSlider))
            {
                float t = (float)TextOutlineThicknessSlider.Value;
                TextOutlineThicknessValueText.Text = $"{t:0.#} px";
                if (sel != null) { sel.TextOutlineThickness = t; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.TextOutlineThickness = t; PersistToolStatus(); }
            }
        }

        private void ArrowSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || !_controlsInitialized || _settings == null) return;
            var sel = _getSelectedAnnotation?.Invoke(AnnotationKind.Arrow);
            if (ReferenceEquals(sender, ArrowThicknessSlider))
            {
                float t = (float)ArrowThicknessSlider.Value;
                ArrowThicknessValueText.Text = $"{(int)Math.Round(t)} px";
                if (sel != null) { sel.StrokeThickness = t; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.ArrowThickness = t; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, ArrowStyleComboBox) && ArrowStyleComboBox.SelectedItem is ComboBoxItem si &&
                     Enum.TryParse(si.Tag?.ToString(), out ArrowHeadStyle headStyle))
            {
                if (sel != null) { sel.ArrowHeadStyle = headStyle; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.ArrowHeadStyle = headStyle; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, ArrowDirectionComboBox) && ArrowDirectionComboBox.SelectedItem is ComboBoxItem di &&
                     Enum.TryParse(di.Tag?.ToString(), out ArrowDirection dir))
            {
                if (sel != null) { sel.ArrowDirection = dir; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.ArrowDirection = dir; PersistToolStatus(); }
            }
            else if (ReferenceEquals(sender, ArrowRoundedCheckBox))
            {
                bool rounded = ArrowRoundedCheckBox.IsChecked == true;
                if (sel != null) { sel.IsRounded = rounded; ActiveAnnotationStyleEdited?.Invoke(this, sel); }
                else { _settings.ArrowRounded = rounded; PersistToolStatus(); }
            }
        }

        private static void SelectComboByText(ComboBox combo, string text)
        {
            if (combo == null || string.IsNullOrEmpty(text)) return;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (string.Equals(combo.Items[i]?.ToString(), text, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            if (combo == null || string.IsNullOrEmpty(tag)) return;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        private void UndoButton_Click(object sender, RoutedEventArgs e) => UndoRequested?.Invoke(this, EventArgs.Empty);
        private void RedoButton_Click(object sender, RoutedEventArgs e) => RedoRequested?.Invoke(this, EventArgs.Empty);
        private void PinButton_Click(object sender, RoutedEventArgs e) => PinRequested?.Invoke(this, EventArgs.Empty);
        private void OpenInEditorButton_Click(object sender, RoutedEventArgs e) => OpenInEditorRequested?.Invoke(this, EventArgs.Empty);
        private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, EventArgs.Empty);
        private void CancelButton_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);
        private void CompleteButton_Click(object sender, RoutedEventArgs e) => CompleteRequested?.Invoke(this, EventArgs.Empty);

        #region 左侧 6 点抓手跨屏拖动

        public double GetEffectiveRasterizationScale()
        {
            try
            {
                if (this.XamlRoot != null && this.XamlRoot.RasterizationScale > 0)
                    return this.XamlRoot.RasterizationScale;
            }
            catch { }
            return 0.0;
        }

        public Windows.Foundation.Size MeasureDesiredLogicalSize()
        {
            try
            {
                if (ToolbarRootBorder.ActualWidth > 10 && ToolbarRootBorder.ActualHeight > 10)
                {
                    return new Windows.Foundation.Size(ToolbarRootBorder.ActualWidth, ToolbarRootBorder.ActualHeight);
                }
                ToolbarRootBorder.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                return ToolbarRootBorder.DesiredSize;
            }
            catch
            {
                return new Windows.Foundation.Size(0, 0);
            }
        }

        private void DragGripArea_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverGrip = true;
            SetCursor(CoreCursorType.SizeAll);
        }

        private void DragGripArea_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isPointerOverGrip = false;
            if (!_isDraggingGrip)
            {
                SetCursor(CoreCursorType.Arrow);
            }
        }

        private void DragGripArea_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(DragGripArea);
            if (!pt.Properties.IsLeftButtonPressed) return;

            _isDraggingGrip = true;
            DragGripArea.CapturePointer(e.Pointer);
            SetCursor(CoreCursorType.SizeAll);
            DragGripStarted?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }

        private void DragGripArea_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingGrip) return;
            DragGripMoved?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }

        private void DragGripArea_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingGrip) return;
            _isDraggingGrip = false;
            try { DragGripArea.ReleasePointerCapture(e.Pointer); } catch { }
            SetCursor(CoreCursorType.Arrow);
            DragGripEnded?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }

        private void DragGripArea_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingGrip) return;
            _isDraggingGrip = false;
            SetCursor(CoreCursorType.Arrow);
            DragGripEnded?.Invoke(this, EventArgs.Empty);
        }

        private static void SetCursor(CoreCursorType type)
        {
            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null && (cw.PointerCursor == null || cw.PointerCursor.Type != type))
                {
                    cw.PointerCursor = new CoreCursor(type, 0);
                }
            }
            catch { }
        }

        #endregion
    }
}

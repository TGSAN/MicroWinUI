using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
using MicroWinUICore;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics.Display;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace MicroWinUI
{
    [ComImport]
    [Guid("3E68D4BD-7135-4D10-8018-9FB6D9F33FA1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IInitializeWithWindow
    {
        void Initialize(IntPtr hwnd);
    }

    public sealed partial class MainPage : Page
    {
        private readonly IslandWindow _coreWindowHost;
        private readonly Win2DImageRenderer _renderer;
        private LoadedImageDocument _document;
        private DisplayColorState _displayState;
        private DisplayInformation _displayInfo;
        private readonly string _initialFilePath;

        // Custom Drying：将干笔迹（含荧光笔）统一合成到 Win2D HDR SwapChain，彻底避免 XAML Backdrop 荧光笔白框过曝
        private readonly InkSynchronizer _inkSynchronizer;
        private readonly InkStrokeContainer _dryStrokeContainer = new InkStrokeContainer();
        private readonly List<long> _dryStrokeZOrders = new List<long>();
        private long _nextLayerZOrder = 1;
        private long _dryStrokesVersion = 0;
        private InkToolbarStencilButton _stencilButton;
        private readonly List<VectorAnnotation> _vectorAnnotations = new List<VectorAnnotation>();
        private Guid? _editingAnnotationId = null;

        private bool _isCurrentToolHighlighter = false;
        private bool _isCurrentToolPencil = false;
        private bool _isEraserMode = false;
        private bool _isUpdatingWetAttributes = false;
        private Color _highlighterBaseColor = Colors.Yellow;
        private Color _pencilBaseColor = Colors.Black;
        private double _pencilBaseOpacity = 0.5;
        private Windows.Foundation.Point? _lastErasePoint;
        private double _currentLogicalWidth = 0;
        private double _currentLogicalHeight = 0;
        private bool _isUpdatingSdrLayerUi = false;

        // 纯 GPU 实时荧光笔/铅笔拖拽 + CompositionTarget.Rendering 帧合并（零 CPU 回读/上传，原生兼容标尺/量角器）
        private bool _isDrawingLiveHighlighter = false;
        private bool _liveHighlighterDirty = false;
        private bool _isLiveHighlighterRenderingHooked = false;
        private readonly List<InkPoint> _liveHighlighterPoints = new List<InkPoint>();
        private InkDrawingAttributes _liveHighlighterTemplateAttrs = null;
        private InkDrawingAttributes _livePencilTemplateAttrs = null;
        private InkStroke _pendingDryHighlighterStroke = null;
        private int _liveHighlighterRulerEdge = 0;
        private bool _liveHighlighterProtractorLocked = false;

        // 矢量拖拽/缩放 VSync 帧合并与 Flyout 打开态追踪
        private bool _compositedRenderDirty = false;
        private bool _isCompositedRenderHooked = false;
        private bool _isVectorSettingsFlyoutOpen = false;

        // 缓存的原 SDR 层 GPU 纹理（仅像素源变动时上传一次）与纯 GPU 调色结果脏标记
        private CanvasBitmap _cachedOriginalSdrGpuBitmap = null;
        private bool _isSdrPreviewDirty = true;
        private CanvasBitmap _lastSdrPreviewBitmap = null;

        // 抓手与惯性滚动
        private bool _isHandMode = false;
        private Windows.Foundation.Point? _lastDragPoint;
        private Vector2 _velocity;
        private DateTime _lastMoveTime;
        private bool _isInertiaRendering;
        private const double Friction = 0.88;
        private const double VelocityThreshold = 0.1;

        // 撤销 / 还原历史栈与延迟样式合并状态
        private readonly UndoHistoryManager<EditorStateSnapshot> _undoHistory = new UndoHistoryManager<EditorStateSnapshot>(50);
        private ImagePixelSnapshot _currentPixelSnapshot = null;
        private bool _eraserDidModifyDuringStroke = false;
        private DispatcherTimer _deferredUndoTimer = null;
        private string _deferredUndoActionName = null;

        // 取色工具状态
        private bool _isColorPickerMode = false;
        private bool _isColorPickerDragging = false;
        private float[] _colorPickerLinearBuffer = null;
        private SampledPixelInfo _lastSampledPixel = null;
        private ColorDetailWindow _colorDetailWindow = null;
        private readonly ShortcutKeyDeduplicator _shortcutDeduplicator = new ShortcutKeyDeduplicator();
        private HotkeyMessageFilter _hotkeyFilter = null;

        // 连续键盘缩放动画目标追踪（快速连按 Ctrl++ / Ctrl+- 时累加目标不丢步）
        private float? _pendingZoomTarget = null;
        private double _pendingZoomCenterX = 0;
        private double _pendingZoomCenterY = 0;
        private long _pendingZoomTimestampMs = 0;
        private static readonly Stopwatch _zoomClock = Stopwatch.StartNew();

        private void ClearPendingZoomTarget() => _pendingZoomTarget = null;

        private sealed class HotkeyMessageFilter : System.Windows.Forms.IMessageFilter
        {
            private readonly MainPage _owner;
            private const int WM_KEYDOWN = 0x0100;
            private const int WM_KEYUP = 0x0101;
            private const int WM_SYSKEYDOWN = 0x0104;
            private const int WM_SYSKEYUP = 0x0105;

            public HotkeyMessageFilter(MainPage owner) => _owner = owner;

            private static VirtualKey MapVirtualKey(int vk) => vk switch
            {
                0x09 => VirtualKey.Tab,
                0x10 or 0xA0 or 0xA1 => VirtualKey.Shift,
                0x43 => VirtualKey.C,
                0x59 => VirtualKey.Y,
                0x5A => VirtualKey.Z,
                0x2E => VirtualKey.Delete,
                0x1B => VirtualKey.Escape,
                0xBB => ZoomHelper.OemPlusKey,
                0x6B => VirtualKey.Add,
                0xBD => ZoomHelper.OemMinusKey,
                0x6D => VirtualKey.Subtract,
                0x30 => VirtualKey.Number0,
                0x60 => VirtualKey.NumberPad0,
                _ => VirtualKey.None
            };

            public bool PreFilterMessage(ref System.Windows.Forms.Message m)
            {
                bool isKeyDown = m.Msg == WM_KEYDOWN || m.Msg == WM_SYSKEYDOWN;
                bool isKeyUp = m.Msg == WM_KEYUP || m.Msg == WM_SYSKEYUP;
                if (!isKeyDown && !isKeyUp)
                    return false;

                VirtualKey key = MapVirtualKey((int)m.WParam);
                if (key == VirtualKey.None)
                    return false;

                if (isKeyUp)
                {
                    _owner.HandleShortcutKeyUp(key);
                    return false;
                }

                // 仅在主窗口本身处于可用且激活态时拦截快捷键，不干扰 ColorDetailWindow 或系统保存对话框
                var host = _owner._coreWindowHost;
                if (host != null)
                {
                    if (!host.Enabled)
                        return false;
                    var activeForm = System.Windows.Forms.Form.ActiveForm;
                    if (activeForm != null && !ReferenceEquals(activeForm, host))
                        return false;
                }

                bool wasKeyDown = ((m.LParam.ToInt64() & 0x40000000L) != 0);
                return _owner.HandleShortcutKey(key, wasKeyDown);
            }
        }

        // 矢量标注工具状态与各工具独立样式参数
        private AnnotationKind? _activeVectorTool = null;
        private bool _isApplyingActiveTool = false;
        private bool _toolMenusInitialized = false;
        private bool _isUpdatingToolSettingsUi = false;

        // 矩形工具默认参数
        private Color _rectColor = Color.FromArgb(255, 255, 59, 48);
        private Color _rectFillColor = Color.FromArgb(255, 255, 59, 48);
        private float _rectThickness = 4.0f;
        private bool _rectFilled = false;
        private float _rectCornerRatio = 0.0f;

        // 椭圆工具默认参数
        private Color _ellipseColor = Color.FromArgb(255, 255, 59, 48);
        private Color _ellipseFillColor = Color.FromArgb(255, 255, 59, 48);
        private float _ellipseThickness = 4.0f;
        private bool _ellipseFilled = false;

        // 文字工具默认参数
        private string _textFontFamily = "Microsoft YaHei UI";
        private float _textFontSize = 32.0f;
        private Color _textColor = Color.FromArgb(255, 255, 59, 48);
        private bool _textBold = false;
        private bool _textItalic = false;
        private bool _textHasOutline = false;
        private float _textOutlineThickness = 2.0f;
        private Color _textOutlineColor = Colors.Black;

        // 箭头和线段工具默认参数
        private Color _arrowColor = Color.FromArgb(255, 255, 59, 48);
        private float _arrowThickness = 4.0f;
        private ArrowHeadStyle _arrowHeadStyle = ArrowHeadStyle.FilledTriangle;
        private ArrowDirection _arrowDirection = ArrowDirection.Single;
        private bool _arrowRounded = true;

        private static readonly Color[] PresetSwatchColors =
        {
            Color.FromArgb(255, 255, 59, 48),   // 红
            Color.FromArgb(255, 255, 149, 0),   // 橙
            Color.FromArgb(255, 255, 204, 0),   // 黄
            Color.FromArgb(255, 52, 199, 89),   // 绿
            Color.FromArgb(255, 0, 122, 255),   // 蓝
            Color.FromArgb(255, 175, 82, 222),  // 紫
            Color.FromArgb(255, 255, 255, 255), // 白
            Color.FromArgb(255, 0, 0, 0)        // 黑
        };

        public MainPage(IslandWindow coreWindowHost, string initialFilePath = null)
        {
            _coreWindowHost = coreWindowHost;
            _initialFilePath = initialFilePath;
            _renderer = new Win2DImageRenderer(CanvasDevice.GetSharedDevice());
            _displayState = new DisplayColorState();

            coreWindowHost.Backdrop = IslandWindow.SystemBackdrop.Tabbed;
            _isUpdatingToolSettingsUi = true;
            _isUpdatingSdrLayerUi = true;
            try
            {
                this.InitializeComponent();
            }
            finally
            {
                _isUpdatingSdrLayerUi = false;
                _isUpdatingToolSettingsUi = false;
            }

            // 必须在 Loaded 之前激活 Custom Drying
            inkCanvas.InkPresenter.InputDeviceTypes = CoreInputDeviceTypes.Mouse | CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Touch;
            _inkSynchronizer = inkCanvas.InkPresenter.ActivateCustomDrying();
            inkCanvas.InkPresenter.StrokesCollected += InkPresenter_StrokesCollected;
            inkCanvas.InkPresenter.StrokeInput.StrokeStarted += StrokeInput_StrokeStarted;
            inkCanvas.InkPresenter.StrokeInput.StrokeContinued += StrokeInput_StrokeContinued;
            inkCanvas.InkPresenter.StrokeInput.StrokeEnded += StrokeInput_StrokeEnded;
            inkCanvas.InkPresenter.StrokeInput.StrokeCanceled += StrokeInput_StrokeCanceled;
            inkCanvas.InkPresenter.UnprocessedInput.PointerPressed += UnprocessedInput_PointerPressed;
            inkCanvas.InkPresenter.UnprocessedInput.PointerMoved += UnprocessedInput_PointerMoved;
            inkCanvas.InkPresenter.UnprocessedInput.PointerReleased += UnprocessedInput_PointerReleased;
            inkCanvas.InkPresenter.UnprocessedInput.PointerLost += UnprocessedInput_PointerLost;

            // 绑定矢量标注叠加层与取色器 HDR 放大镜渲染器
            annotationOverlay.Bind(_vectorAnnotations, CreateAnnotationTemplate, _renderer.Device);
            annotationOverlay.AnnotationsChanged += AnnotationOverlay_AnnotationsChanged;
            annotationOverlay.AnnotationEditCommitted += AnnotationOverlay_AnnotationEditCommitted;
            annotationOverlay.EditingAnnotationChanged += AnnotationOverlay_EditingAnnotationChanged;
            annotationOverlay.SelectionChanged += AnnotationOverlay_SelectionChanged;
            colorPickerOverlay.Initialize(_renderer.Device);

            _undoHistory.HistoryChanged += UndoHistory_HistoryChanged;
            _deferredUndoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _deferredUndoTimer.Tick += DeferredUndoTimer_Tick;

            Loaded += MainPage_Loaded;
            Unloaded += MainPage_Unloaded;
        }

        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            InitializeToolMenusOnce();
            AttachDisplayEvents();
            AttachKeyboardEvents();
            try
            {
                var shadow = new ThemeShadow();
                shadow.Receivers.Add(RootPageGrid);
                ColorPickerFlyoutPresenter.Shadow = shadow;
                ColorPickerFlyoutPresenter.Translation = new Vector3(0, 0, 32);
            }
            catch { }
            RefreshDisplayStateAndRender();
            EnableHandMode();

            if (!string.IsNullOrEmpty(_initialFilePath) && File.Exists(_initialFilePath))
            {
                await OpenImageFromPathAsync(_initialFilePath);
            }
        }

        private void MainPage_Unloaded(object sender, RoutedEventArgs e)
        {
            StopInertia();
            StopLiveHighlighterRendering();
            StopCompositedRenderFrame();
            DetachDisplayEvents();
            DetachKeyboardEvents();
            DetachStencilButtonEvents();

            inkCanvas.InkPresenter.StrokesCollected -= InkPresenter_StrokesCollected;
            inkCanvas.InkPresenter.StrokeInput.StrokeStarted -= StrokeInput_StrokeStarted;
            inkCanvas.InkPresenter.StrokeInput.StrokeContinued -= StrokeInput_StrokeContinued;
            inkCanvas.InkPresenter.StrokeInput.StrokeEnded -= StrokeInput_StrokeEnded;
            inkCanvas.InkPresenter.StrokeInput.StrokeCanceled -= StrokeInput_StrokeCanceled;
            inkCanvas.InkPresenter.UnprocessedInput.PointerPressed -= UnprocessedInput_PointerPressed;
            inkCanvas.InkPresenter.UnprocessedInput.PointerMoved -= UnprocessedInput_PointerMoved;
            inkCanvas.InkPresenter.UnprocessedInput.PointerReleased -= UnprocessedInput_PointerReleased;
            inkCanvas.InkPresenter.UnprocessedInput.PointerLost -= UnprocessedInput_PointerLost;

            annotationOverlay.AnnotationsChanged -= AnnotationOverlay_AnnotationsChanged;
            annotationOverlay.AnnotationEditCommitted -= AnnotationOverlay_AnnotationEditCommitted;
            annotationOverlay.EditingAnnotationChanged -= AnnotationOverlay_EditingAnnotationChanged;
            annotationOverlay.SelectionChanged -= AnnotationOverlay_SelectionChanged;

            _deferredUndoTimer?.Stop();
            _deferredUndoTimer = null;
            _undoHistory.HistoryChanged -= UndoHistory_HistoryChanged;
            _undoHistory.Clear();
            _currentPixelSnapshot = null;

            if (_colorDetailWindow != null && !_colorDetailWindow.IsDisposed)
            {
                _colorDetailWindow.Close();
                _colorDetailWindow.Dispose();
                _colorDetailWindow = null;
            }
            _colorPickerLinearBuffer = null;

            ColorPickerPopup.IsOpen = false;
            colorPickerOverlay.DisposeResources();

            _cachedOriginalSdrGpuBitmap?.Dispose();
            _cachedOriginalSdrGpuBitmap = null;
            _lastSdrPreviewBitmap = null;
            _isSdrPreviewDirty = true;
            _renderer.DetachPanel(DisplayCanvasPanel);
            _document?.Dispose();
            _document = null;
            _renderer.Dispose();
        }

        #region 工具参数菜单初始化与同步

        private void InitializeToolMenusOnce()
        {
            if (_toolMenusInitialized) return;
            _toolMenusInitialized = true;

            _isUpdatingToolSettingsUi = true;
            try
            {
                // 填充系统已安装字体列表
                PopulateFontComboBox();

                // 生成 5 组快捷色板 + 自定义选色器按钮
                BuildColorSwatches(
                    RectColorSwatchesPanel,
                    () => GetActiveStyledAnnotation(AnnotationKind.Rectangle)?.StrokeColor ?? _rectColor,
                    c =>
                    {
                        if (GetActiveStyledAnnotation(AnnotationKind.Rectangle) is VectorAnnotation sel)
                        {
                            sel.StrokeColor = c;
                            RebuildCompositedDisplayAndRender();
                            PushUndoSnapshot("修改样式");
                        }
                        else
                        {
                            _rectColor = c;
                        }
                    });

                BuildColorSwatches(
                    RectFillColorSwatchesPanel,
                    () => GetActiveStyledAnnotation(AnnotationKind.Rectangle)?.EffectiveFillColor ?? _rectFillColor,
                    c =>
                    {
                        if (GetActiveStyledAnnotation(AnnotationKind.Rectangle) is VectorAnnotation sel)
                        {
                            sel.FillColor = c;
                            RebuildCompositedDisplayAndRender();
                            PushUndoSnapshot("修改样式");
                        }
                        else
                        {
                            _rectFillColor = c;
                        }
                    });

                BuildColorSwatches(
                    EllipseColorSwatchesPanel,
                    () => GetActiveStyledAnnotation(AnnotationKind.Ellipse)?.StrokeColor ?? _ellipseColor,
                    c =>
                    {
                        if (GetActiveStyledAnnotation(AnnotationKind.Ellipse) is VectorAnnotation sel)
                        {
                            sel.StrokeColor = c;
                            RebuildCompositedDisplayAndRender();
                            PushUndoSnapshot("修改样式");
                        }
                        else
                        {
                            _ellipseColor = c;
                        }
                    });

                BuildColorSwatches(
                    EllipseFillColorSwatchesPanel,
                    () => GetActiveStyledAnnotation(AnnotationKind.Ellipse)?.EffectiveFillColor ?? _ellipseFillColor,
                    c =>
                    {
                        if (GetActiveStyledAnnotation(AnnotationKind.Ellipse) is VectorAnnotation sel)
                        {
                            sel.FillColor = c;
                            RebuildCompositedDisplayAndRender();
                            PushUndoSnapshot("修改样式");
                        }
                        else
                        {
                            _ellipseFillColor = c;
                        }
                    });

                BuildColorSwatches(
                    TextColorSwatchesPanel,
                    () => GetActiveStyledAnnotation(AnnotationKind.Text)?.StrokeColor ?? _textColor,
                    c =>
                    {
                        if (GetActiveStyledAnnotation(AnnotationKind.Text) is VectorAnnotation target)
                        {
                            target.StrokeColor = c;
                            annotationOverlay.SyncEditingOrSelectedVisuals();
                            RebuildCompositedDisplayAndRender();
                            if (!annotationOverlay.IsEditingText) PushUndoSnapshot("修改样式");
                        }
                        else
                        {
                            _textColor = c;
                        }
                    });

                BuildColorSwatches(
                    TextOutlineColorSwatchesPanel,
                    () => GetActiveStyledAnnotation(AnnotationKind.Text)?.TextOutlineColor ?? _textOutlineColor,
                    c =>
                    {
                        if (GetActiveStyledAnnotation(AnnotationKind.Text) is VectorAnnotation target)
                        {
                            target.TextOutlineColor = c;
                            annotationOverlay.SyncEditingOrSelectedVisuals();
                            RebuildCompositedDisplayAndRender();
                            if (!annotationOverlay.IsEditingText) PushUndoSnapshot("修改样式");
                        }
                        else
                        {
                            _textOutlineColor = c;
                        }
                    });

                BuildColorSwatches(
                    ArrowColorSwatchesPanel,
                    () => GetActiveStyledAnnotation(AnnotationKind.Arrow)?.StrokeColor ?? _arrowColor,
                    c =>
                    {
                        if (GetActiveStyledAnnotation(AnnotationKind.Arrow) is VectorAnnotation sel)
                        {
                            sel.StrokeColor = c;
                            RebuildCompositedDisplayAndRender();
                            PushUndoSnapshot("修改样式");
                        }
                        else
                        {
                            _arrowColor = c;
                        }
                    });

                SyncToolSettingsUi(AnnotationKind.Rectangle);
                SyncToolSettingsUi(AnnotationKind.Ellipse);
                SyncToolSettingsUi(AnnotationKind.Text);
                SyncToolSettingsUi(AnnotationKind.Arrow);
                AttachStencilButtonEvents();
            }
            finally
            {
                _isUpdatingToolSettingsUi = false;
            }
        }

        private void AttachStencilButtonEvents()
        {
            if (_stencilButton != null) return;
            try
            {
                var btn = MainInkToolbar.GetMenuButton(InkToolbarMenuKind.Stencil) as InkToolbarStencilButton ?? StencilButton;
                if (btn != null)
                {
                    _stencilButton = btn;
                    _stencilButton.Checked += StencilButton_StateChanged;
                    _stencilButton.Unchecked += StencilButton_StateChanged;
                    _stencilButton.Click += StencilButton_StateChanged;
                }
            }
            catch { }
        }

        private void DetachStencilButtonEvents()
        {
            if (_stencilButton == null) return;
            try
            {
                _stencilButton.Checked -= StencilButton_StateChanged;
                _stencilButton.Unchecked -= StencilButton_StateChanged;
                _stencilButton.Click -= StencilButton_StateChanged;
            }
            catch { }
            _stencilButton = null;
        }

        private void StencilButton_StateChanged(object sender, RoutedEventArgs e)
        {
            if ((!_isCurrentToolHighlighter && !_isCurrentToolPencil) || _isEraserMode) return;
            SyncWetInkAttributesForHdr();
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if ((_isCurrentToolHighlighter || _isCurrentToolPencil) && !_isEraserMode)
                {
                    SyncWetInkAttributesForHdr();
                }
            });
        }

        private void PopulateFontComboBox()
        {
            var names = new List<string>();
            try
            {
                using (var installed = new InstalledFontCollection())
                {
                    foreach (var fam in installed.Families)
                    {
                        if (!string.IsNullOrWhiteSpace(fam.Name))
                            names.Add(fam.Name);
                    }
                }
            }
            catch { }

            if (names.Count == 0)
            {
                names.AddRange(new[] { "Microsoft YaHei UI", "Segoe UI", "SimSun", "SimHei", "Consolas", "Arial" });
            }

            names = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
            TextFontComboBox.ItemsSource = names;

            int defaultIdx = names.FindIndex(n => n.Equals("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase));
            if (defaultIdx < 0) defaultIdx = names.FindIndex(n => n.Equals("Segoe UI", StringComparison.OrdinalIgnoreCase));
            if (defaultIdx < 0) defaultIdx = 0;

            TextFontComboBox.SelectedIndex = defaultIdx;
            _textFontFamily = names[defaultIdx];
        }

        private const string CustomColorButtonTag = "CustomColorButton";

        private Brush GetAccentBrush()
        {
            try
            {
                if (Resources != null && Resources.TryGetValue("SystemControlHighlightAccentBrush", out object localRes) && localRes is Brush localBrush)
                    return localBrush;
                if (Application.Current?.Resources != null &&
                    Application.Current.Resources.TryGetValue("SystemControlHighlightAccentBrush", out object appRes) &&
                    appRes is Brush appBrush)
                    return appBrush;
            }
            catch { }
            return new SolidColorBrush(Color.FromArgb(255, 0, 120, 215));
        }

        private void RefreshColorSwatchesHighlight(StackPanel panel, Color cur)
        {
            if (panel == null) return;
            Brush accentBrush = null;
            Brush normalBrush = null;
            bool matchedPreset = false;
            Button customBtn = null;

            foreach (var child in panel.Children)
            {
                if (child is Button btn)
                {
                    if (btn.Tag is Color swColor)
                    {
                        bool selected = swColor.R == cur.R && swColor.G == cur.G && swColor.B == cur.B;
                        if (selected) matchedPreset = true;
                        double targetThickness = selected ? 2.5 : 1.0;
                        if (Math.Abs(btn.BorderThickness.Left - targetThickness) > 0.01)
                        {
                            btn.BorderThickness = new Thickness(targetThickness);
                            if (selected)
                            {
                                accentBrush ??= GetAccentBrush();
                                btn.BorderBrush = accentBrush;
                            }
                            else
                            {
                                normalBrush ??= new SolidColorBrush(Color.FromArgb(140, 128, 128, 128));
                                btn.BorderBrush = normalBrush;
                            }
                        }
                    }
                    else if (btn.Tag is string tag && tag == CustomColorButtonTag)
                    {
                        customBtn = btn;
                    }
                }
            }

            if (customBtn != null)
            {
                bool customSelected = !matchedPreset;
                double targetThickness = customSelected ? 2.0 : 1.0;
                if (Math.Abs(customBtn.BorderThickness.Left - targetThickness) > 0.01 ||
                    (customSelected && customBtn.BorderBrush == null))
                {
                    customBtn.BorderThickness = new Thickness(targetThickness);
                    if (customSelected)
                    {
                        accentBrush ??= GetAccentBrush();
                        customBtn.BorderBrush = accentBrush;
                    }
                    else
                    {
                        customBtn.ClearValue(Control.BorderBrushProperty);
                    }
                }
            }
        }

        private static void SetColorSwatchesPanelEnabled(StackPanel panel, bool enabled)
        {
            if (panel == null) return;
            if (panel.IsHitTestVisible != enabled)
                panel.IsHitTestVisible = enabled;
            double targetOpacity = enabled ? 1.0 : 0.45;
            if (Math.Abs(panel.Opacity - targetOpacity) > 0.01)
                panel.Opacity = targetOpacity;

            foreach (var child in panel.Children)
            {
                if (child is Control ctrl && ctrl.IsEnabled != enabled)
                {
                    ctrl.IsEnabled = enabled;
                }
            }
        }

        private void SetTextOutlineControlsEnabled(bool hasOutline)
        {
            if (TextOutlineThicknessSlider.IsEnabled != hasOutline)
                TextOutlineThicknessSlider.IsEnabled = hasOutline;
            SetColorSwatchesPanelEnabled(TextOutlineColorSwatchesPanel, hasOutline);
        }

        private void BuildColorSwatches(StackPanel panel, Func<Color> getter, Action<Color> setter)
        {
            if (panel == null) return;
            panel.Children.Clear();

            foreach (var swatch in PresetSwatchColors)
            {
                Color captured = swatch;
                var btn = new Button
                {
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                    CornerRadius = new CornerRadius(11),
                    Background = new SolidColorBrush(captured),
                    Tag = captured,
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(140, 128, 128, 128))
                };
                btn.Click += (s, e) =>
                {
                    setter(captured);
                    RefreshColorSwatchesHighlight(panel, getter());
                };
                panel.Children.Add(btn);
            }

            // 更多自定义颜色按钮（内嵌 UWP ColorPicker Flyout）
            var customBtn = new Button
            {
                Width = 24,
                Height = 22,
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Tag = CustomColorButtonTag,
                Content = new FontIcon { Glyph = "\uE790", FontSize = 12 }
            };
            ToolTipService.SetToolTip(customBtn, "自定义颜色");
            var picker = new ColorPicker
            {
                ColorSpectrumShape = ColorSpectrumShape.Box,
                IsMoreButtonVisible = false,
                IsColorSliderVisible = true,
                IsColorChannelTextInputVisible = true,
                IsHexInputVisible = true,
                IsAlphaEnabled = false,
                Color = getter()
            };
            bool isSyncingPicker = false;
            picker.ColorChanged += (s, args) =>
            {
                if (isSyncingPicker || _isUpdatingToolSettingsUi) return;
                var c = Color.FromArgb(255, args.NewColor.R, args.NewColor.G, args.NewColor.B);
                Color existing = getter();
                if (c.R == existing.R && c.G == existing.G && c.B == existing.B) return;
                setter(c);
                RefreshColorSwatchesHighlight(panel, getter());
            };
            var customFlyout = new Flyout { Content = picker };
            customFlyout.Opening += (s, e) =>
            {
                isSyncingPicker = true;
                try
                {
                    picker.Color = getter();
                }
                finally
                {
                    isSyncingPicker = false;
                }
            };
            customBtn.Flyout = customFlyout;
            panel.Children.Add(customBtn);

            RefreshColorSwatchesHighlight(panel, getter());
        }

        private VectorAnnotation GetActiveStyledAnnotation(AnnotationKind kind)
        {
            if (annotationOverlay == null) return null;

            if (kind == AnnotationKind.Text)
            {
                var editing = annotationOverlay.EditingTextAnnotation;
                if (editing != null && editing.Kind == AnnotationKind.Text)
                    return editing;
            }

            var sel = annotationOverlay.SelectedAnnotation;
            if (sel != null && sel.Kind == kind)
                return sel;

            return null;
        }

        private static void SetSliderValueIfChanged(Slider slider, double value)
        {
            if (slider == null) return;
            double clamped = Math.Max(slider.Minimum, Math.Min(slider.Maximum, value));
            if (Math.Abs(slider.Value - clamped) > 1e-4)
            {
                slider.Value = clamped;
            }
        }

        private static void SetTextIfChanged(TextBlock textBlock, string text)
        {
            if (textBlock != null && !string.Equals(textBlock.Text, text, StringComparison.Ordinal))
            {
                textBlock.Text = text;
            }
        }

        private static void SetCheckBoxIfChanged(CheckBox checkBox, bool isChecked)
        {
            if (checkBox != null && (checkBox.IsChecked == true) != isChecked)
            {
                checkBox.IsChecked = isChecked;
            }
        }

        private void SelectFontComboBoxItem(string fontFamily)
        {
            if (TextFontComboBox?.ItemsSource is not IEnumerable<string> names || string.IsNullOrWhiteSpace(fontFamily))
                return;

            if (TextFontComboBox.SelectedItem is string current &&
                current.Equals(fontFamily, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (var name in names)
            {
                if (name.Equals(fontFamily, StringComparison.OrdinalIgnoreCase))
                {
                    TextFontComboBox.SelectedItem = name;
                    return;
                }
            }
        }

        private static void SelectComboBoxItemByTag(ComboBox comboBox, string tag)
        {
            if (comboBox == null || string.IsNullOrEmpty(tag)) return;
            if (comboBox.SelectedItem is ComboBoxItem curItem && curItem.Tag is string curTag &&
                curTag.Equals(tag, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var item in comboBox.Items)
            {
                if (item is ComboBoxItem cbi && cbi.Tag is string itemTag &&
                    itemTag.Equals(tag, StringComparison.Ordinal))
                {
                    comboBox.SelectedItem = cbi;
                    return;
                }
            }
        }

        private void SyncActiveToolSettingsUi()
        {
            if (_activeVectorTool.HasValue)
            {
                SyncToolSettingsUi(_activeVectorTool.Value);
            }
        }

        private void SyncToolSettingsUi(AnnotationKind kind)
        {
            if (!_toolMenusInitialized) return;

            bool prevUpdating = _isUpdatingToolSettingsUi;
            _isUpdatingToolSettingsUi = true;
            try
            {
                switch (kind)
                {
                    case AnnotationKind.Rectangle:
                    {
                        var target = GetActiveStyledAnnotation(AnnotationKind.Rectangle);
                        Color color = target?.StrokeColor ?? _rectColor;
                        Color fillColor = target?.EffectiveFillColor ?? _rectFillColor;
                        float thickness = target?.StrokeThickness ?? _rectThickness;
                        float cornerRatio = target?.CornerRadiusRatio ?? _rectCornerRatio;
                        bool filled = target?.IsFilled ?? _rectFilled;
                        int cornerPercent = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, cornerRatio)) * 100.0);

                        RefreshColorSwatchesHighlight(RectColorSwatchesPanel, color);
                        SetSliderValueIfChanged(RectThicknessSlider, thickness);
                        SetTextIfChanged(RectThicknessValueText, $"{(int)Math.Round(thickness)} px");
                        SetSliderValueIfChanged(RectCornerSlider, cornerPercent);
                        SetTextIfChanged(RectCornerValueText, $"{cornerPercent}%");
                        SetCheckBoxIfChanged(RectFilledCheckBox, filled);
                        SetColorSwatchesPanelEnabled(RectFillColorSwatchesPanel, filled);
                        RefreshColorSwatchesHighlight(RectFillColorSwatchesPanel, fillColor);
                        break;
                    }

                    case AnnotationKind.Ellipse:
                    {
                        var target = GetActiveStyledAnnotation(AnnotationKind.Ellipse);
                        Color color = target?.StrokeColor ?? _ellipseColor;
                        Color fillColor = target?.EffectiveFillColor ?? _ellipseFillColor;
                        float thickness = target?.StrokeThickness ?? _ellipseThickness;
                        bool filled = target?.IsFilled ?? _ellipseFilled;

                        RefreshColorSwatchesHighlight(EllipseColorSwatchesPanel, color);
                        SetSliderValueIfChanged(EllipseThicknessSlider, thickness);
                        SetTextIfChanged(EllipseThicknessValueText, $"{(int)Math.Round(thickness)} px");
                        SetCheckBoxIfChanged(EllipseFilledCheckBox, filled);
                        SetColorSwatchesPanelEnabled(EllipseFillColorSwatchesPanel, filled);
                        RefreshColorSwatchesHighlight(EllipseFillColorSwatchesPanel, fillColor);
                        break;
                    }

                    case AnnotationKind.Text:
                    {
                        var target = GetActiveStyledAnnotation(AnnotationKind.Text);
                        string fontFamily = target?.FontFamily ?? _textFontFamily;
                        float fontSize = target?.FontSize ?? _textFontSize;
                        Color color = target?.StrokeColor ?? _textColor;
                        bool bold = target?.IsBold ?? _textBold;
                        bool italic = target?.IsItalic ?? _textItalic;
                        bool hasOutline = target?.HasTextOutline ?? _textHasOutline;
                        float outlineThickness = target?.TextOutlineThickness ?? _textOutlineThickness;
                        Color outlineColor = target?.TextOutlineColor ?? _textOutlineColor;

                        SelectFontComboBoxItem(fontFamily);
                        SetSliderValueIfChanged(TextFontSizeSlider, fontSize);
                        SetTextIfChanged(TextFontSizeValueText, $"{(int)Math.Round(fontSize)} px");
                        RefreshColorSwatchesHighlight(TextColorSwatchesPanel, color);
                        SetCheckBoxIfChanged(TextBoldCheckBox, bold);
                        SetCheckBoxIfChanged(TextItalicCheckBox, italic);
                        SetCheckBoxIfChanged(TextOutlineCheckBox, hasOutline);
                        SetTextOutlineControlsEnabled(hasOutline);
                        SetSliderValueIfChanged(TextOutlineThicknessSlider, outlineThickness);
                        SetTextIfChanged(TextOutlineThicknessValueText, $"{outlineThickness:0.#} px");
                        RefreshColorSwatchesHighlight(TextOutlineColorSwatchesPanel, outlineColor);
                        break;
                    }

                    case AnnotationKind.Arrow:
                    {
                        var target = GetActiveStyledAnnotation(AnnotationKind.Arrow);
                        Color color = target?.StrokeColor ?? _arrowColor;
                        float thickness = target?.StrokeThickness ?? _arrowThickness;
                        ArrowHeadStyle headStyle = target?.ArrowHeadStyle ?? _arrowHeadStyle;
                        ArrowDirection direction = target?.ArrowDirection ?? _arrowDirection;
                        bool rounded = target?.IsRounded ?? _arrowRounded;

                        SelectComboBoxItemByTag(ArrowStyleComboBox, headStyle.ToString());
                        SelectComboBoxItemByTag(ArrowDirectionComboBox, direction.ToString());
                        SetCheckBoxIfChanged(ArrowRoundedCheckBox, rounded);
                        SetSliderValueIfChanged(ArrowThicknessSlider, thickness);
                        SetTextIfChanged(ArrowThicknessValueText, $"{(int)Math.Round(thickness)} px");
                        RefreshColorSwatchesHighlight(ArrowColorSwatchesPanel, color);
                        break;
                    }
                }
            }
            finally
            {
                _isUpdatingToolSettingsUi = prevUpdating;
            }
        }

        private long AllocateNextZOrder()
        {
            return _nextLayerZOrder++;
        }

        private void SyncDryStrokeZOrdersLength()
        {
            int strokeCount = _dryStrokeContainer.GetStrokes().Count;
            if (_dryStrokeZOrders.Count > strokeCount)
            {
                _dryStrokeZOrders.RemoveRange(strokeCount, _dryStrokeZOrders.Count - strokeCount);
            }
            else
            {
                while (_dryStrokeZOrders.Count < strokeCount)
                {
                    _dryStrokeZOrders.Add(AllocateNextZOrder());
                }
            }
        }

        private void RecalculateNextLayerZOrder()
        {
            long maxZ = 0;
            for (int i = 0; i < _dryStrokeZOrders.Count; i++)
            {
                if (_dryStrokeZOrders[i] > maxZ)
                    maxZ = _dryStrokeZOrders[i];
            }
            for (int i = 0; i < _vectorAnnotations.Count; i++)
            {
                if (_vectorAnnotations[i] != null && _vectorAnnotations[i].ZOrder > maxZ)
                    maxZ = _vectorAnnotations[i].ZOrder;
            }
            _nextLayerZOrder = maxZ + 1;
        }

        private VectorAnnotation CreateAnnotationTemplate(AnnotationKind kind)
        {
            long zOrder = AllocateNextZOrder();
            return kind switch
            {
                AnnotationKind.Rectangle => new VectorAnnotation
                {
                    Kind = AnnotationKind.Rectangle,
                    ZOrder = zOrder,
                    StrokeColor = _rectColor,
                    FillColor = _rectFillColor,
                    StrokeThickness = _rectThickness,
                    IsFilled = _rectFilled,
                    CornerRadiusRatio = _rectCornerRatio
                },
                AnnotationKind.Ellipse => new VectorAnnotation
                {
                    Kind = AnnotationKind.Ellipse,
                    ZOrder = zOrder,
                    StrokeColor = _ellipseColor,
                    FillColor = _ellipseFillColor,
                    StrokeThickness = _ellipseThickness,
                    IsFilled = _ellipseFilled
                },
                AnnotationKind.Text => new VectorAnnotation
                {
                    Kind = AnnotationKind.Text,
                    ZOrder = zOrder,
                    FontFamily = _textFontFamily,
                    FontSize = _textFontSize,
                    StrokeColor = _textColor,
                    IsBold = _textBold,
                    IsItalic = _textItalic,
                    HasTextOutline = _textHasOutline,
                    TextOutlineThickness = _textOutlineThickness,
                    TextOutlineColor = _textOutlineColor
                },
                AnnotationKind.Arrow => new VectorAnnotation
                {
                    Kind = AnnotationKind.Arrow,
                    ZOrder = zOrder,
                    StrokeColor = _arrowColor,
                    StrokeThickness = _arrowThickness,
                    ArrowHeadStyle = _arrowHeadStyle,
                    ArrowDirection = _arrowDirection,
                    IsRounded = _arrowRounded
                },
                _ => new VectorAnnotation { Kind = kind, ZOrder = zOrder }
            };
        }

        private void RectSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingToolSettingsUi || !_toolMenusInitialized) return;

            var sel = GetActiveStyledAnnotation(AnnotationKind.Rectangle);
            if (ReferenceEquals(sender, RectThicknessSlider))
            {
                float thickness = (float)RectThicknessSlider.Value;
                RectThicknessValueText.Text = $"{(int)Math.Round(thickness)} px";
                if (sel != null)
                {
                    sel.StrokeThickness = thickness;
                    RequestCompositedRenderFrame();
                    ScheduleDeferredUndoSnapshot("修改样式");
                }
                else
                {
                    _rectThickness = thickness;
                }
            }
            else if (ReferenceEquals(sender, RectCornerSlider))
            {
                float cornerRatio = (float)(RectCornerSlider.Value / 100.0);
                RectCornerValueText.Text = $"{(int)Math.Round(RectCornerSlider.Value)}%";
                if (sel != null)
                {
                    sel.CornerRadiusRatio = cornerRatio;
                    RequestCompositedRenderFrame();
                    ScheduleDeferredUndoSnapshot("修改样式");
                }
                else
                {
                    _rectCornerRatio = cornerRatio;
                }
            }
            else if (ReferenceEquals(sender, RectFilledCheckBox))
            {
                bool filled = RectFilledCheckBox.IsChecked == true;
                SetColorSwatchesPanelEnabled(RectFillColorSwatchesPanel, filled);
                if (sel != null)
                {
                    sel.IsFilled = filled;
                    RebuildCompositedDisplayAndRender();
                    PushUndoSnapshot("修改样式");
                }
                else
                {
                    _rectFilled = filled;
                }
            }
        }

        private void EllipseSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingToolSettingsUi || !_toolMenusInitialized) return;

            var sel = GetActiveStyledAnnotation(AnnotationKind.Ellipse);
            if (ReferenceEquals(sender, EllipseThicknessSlider))
            {
                float thickness = (float)EllipseThicknessSlider.Value;
                EllipseThicknessValueText.Text = $"{(int)Math.Round(thickness)} px";
                if (sel != null)
                {
                    sel.StrokeThickness = thickness;
                    RequestCompositedRenderFrame();
                    ScheduleDeferredUndoSnapshot("修改样式");
                }
                else
                {
                    _ellipseThickness = thickness;
                }
            }
            else if (ReferenceEquals(sender, EllipseFilledCheckBox))
            {
                bool filled = EllipseFilledCheckBox.IsChecked == true;
                SetColorSwatchesPanelEnabled(EllipseFillColorSwatchesPanel, filled);
                if (sel != null)
                {
                    sel.IsFilled = filled;
                    RebuildCompositedDisplayAndRender();
                    PushUndoSnapshot("修改样式");
                }
                else
                {
                    _ellipseFilled = filled;
                }
            }
        }

        private void TextSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingToolSettingsUi || !_toolMenusInitialized) return;

            var target = GetActiveStyledAnnotation(AnnotationKind.Text);
            if (ReferenceEquals(sender, TextFontComboBox))
            {
                if (TextFontComboBox.SelectedItem is string fontName && !string.IsNullOrWhiteSpace(fontName))
                {
                    if (target != null)
                        ApplySingleTextPropertyToActiveTarget(target, t => t.FontFamily = fontName, deferUndo: false);
                    else
                        _textFontFamily = fontName;
                }
            }
            else if (ReferenceEquals(sender, TextFontSizeSlider))
            {
                float fontSize = (float)TextFontSizeSlider.Value;
                TextFontSizeValueText.Text = $"{(int)Math.Round(fontSize)} px";
                if (target != null)
                    ApplySingleTextPropertyToActiveTarget(target, t => t.FontSize = fontSize, deferUndo: true);
                else
                    _textFontSize = fontSize;
            }
            else if (ReferenceEquals(sender, TextBoldCheckBox))
            {
                bool bold = TextBoldCheckBox.IsChecked == true;
                if (target != null)
                    ApplySingleTextPropertyToActiveTarget(target, t => t.IsBold = bold, deferUndo: false);
                else
                    _textBold = bold;
            }
            else if (ReferenceEquals(sender, TextItalicCheckBox))
            {
                bool italic = TextItalicCheckBox.IsChecked == true;
                if (target != null)
                    ApplySingleTextPropertyToActiveTarget(target, t => t.IsItalic = italic, deferUndo: false);
                else
                    _textItalic = italic;
            }
            else if (ReferenceEquals(sender, TextOutlineCheckBox))
            {
                bool hasOutline = TextOutlineCheckBox.IsChecked == true;
                SetTextOutlineControlsEnabled(hasOutline);
                if (target != null)
                    ApplySingleTextPropertyToActiveTarget(target, t => t.HasTextOutline = hasOutline, deferUndo: false);
                else
                    _textHasOutline = hasOutline;
            }
            else if (ReferenceEquals(sender, TextOutlineThicknessSlider))
            {
                float outlineThickness = (float)TextOutlineThicknessSlider.Value;
                TextOutlineThicknessValueText.Text = $"{outlineThickness:0.#} px";
                if (target != null)
                    ApplySingleTextPropertyToActiveTarget(target, t => t.TextOutlineThickness = outlineThickness, deferUndo: true);
                else
                    _textOutlineThickness = outlineThickness;
            }
        }

        private void ApplySingleTextPropertyToActiveTarget(VectorAnnotation target, Action<VectorAnnotation> mutate, bool deferUndo = false)
        {
            if (target != null && target.Kind == AnnotationKind.Text)
            {
                mutate(target);
                annotationOverlay.SyncEditingOrSelectedVisuals();
                RequestCompositedRenderFrame();
                if (!annotationOverlay.IsEditingText)
                {
                    if (deferUndo) ScheduleDeferredUndoSnapshot("修改样式");
                    else PushUndoSnapshot("修改样式");
                }
            }
        }

        private void ArrowSettings_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingToolSettingsUi || !_toolMenusInitialized) return;

            var sel = GetActiveStyledAnnotation(AnnotationKind.Arrow);
            if (ReferenceEquals(sender, ArrowStyleComboBox))
            {
                if (ArrowStyleComboBox.SelectedItem is ComboBoxItem styleItem && styleItem.Tag is string styleTag &&
                    Enum.TryParse(styleTag, out ArrowHeadStyle parsedStyle))
                {
                    if (sel != null)
                    {
                        sel.ArrowHeadStyle = parsedStyle;
                        RebuildCompositedDisplayAndRender();
                        PushUndoSnapshot("修改样式");
                    }
                    else
                    {
                        _arrowHeadStyle = parsedStyle;
                    }
                }
            }
            else if (ReferenceEquals(sender, ArrowDirectionComboBox))
            {
                if (ArrowDirectionComboBox.SelectedItem is ComboBoxItem dirItem && dirItem.Tag is string dirTag &&
                    Enum.TryParse(dirTag, out ArrowDirection parsedDir))
                {
                    if (sel != null)
                    {
                        sel.ArrowDirection = parsedDir;
                        RebuildCompositedDisplayAndRender();
                        PushUndoSnapshot("修改样式");
                    }
                    else
                    {
                        _arrowDirection = parsedDir;
                    }
                }
            }
            else if (ReferenceEquals(sender, ArrowRoundedCheckBox))
            {
                bool rounded = ArrowRoundedCheckBox.IsChecked == true;
                if (sel != null)
                {
                    sel.IsRounded = rounded;
                    RebuildCompositedDisplayAndRender();
                    PushUndoSnapshot("修改样式");
                }
                else
                {
                    _arrowRounded = rounded;
                }
            }
            else if (ReferenceEquals(sender, ArrowThicknessSlider))
            {
                float thickness = (float)ArrowThicknessSlider.Value;
                ArrowThicknessValueText.Text = $"{(int)Math.Round(thickness)} px";
                if (sel != null)
                {
                    sel.StrokeThickness = thickness;
                    RequestCompositedRenderFrame();
                    ScheduleDeferredUndoSnapshot("修改样式");
                }
                else
                {
                    _arrowThickness = thickness;
                }
            }
        }

        private bool TryGetKindForConfigPanel(object sender, out AnnotationKind kind)
        {
            if (ReferenceEquals(sender, RectToolPanel)) { kind = AnnotationKind.Rectangle; return true; }
            if (ReferenceEquals(sender, EllipseToolPanel)) { kind = AnnotationKind.Ellipse; return true; }
            if (ReferenceEquals(sender, TextToolPanel)) { kind = AnnotationKind.Text; return true; }
            if (ReferenceEquals(sender, ArrowToolPanel)) { kind = AnnotationKind.Arrow; return true; }
            kind = AnnotationKind.Rectangle;
            return false;
        }

        private void VectorConfigPanel_Loaded(object sender, RoutedEventArgs e)
        {
            _isVectorSettingsFlyoutOpen = true;
            if (TryGetKindForConfigPanel(sender, out AnnotationKind kind))
            {
                SyncToolSettingsUi(kind);
            }
        }

        private void VectorConfigPanel_Unloaded(object sender, RoutedEventArgs e)
        {
            FlushPendingDeferredUndoSnapshot();
            _isVectorSettingsFlyoutOpen = false;
            if (ReferenceEquals(sender, TextToolPanel) && _activeVectorTool == AnnotationKind.Text)
            {
                annotationOverlay.FocusInlineEditorIfEditing();
            }
        }

        private void AnnotationOverlay_AnnotationsChanged(object sender, EventArgs e)
        {
            if (_isVectorSettingsFlyoutOpen)
            {
                SyncActiveToolSettingsUi();
            }
            RequestCompositedRenderFrame();
        }

        private void AnnotationOverlay_AnnotationEditCommitted(object sender, string actionName)
        {
            PushUndoSnapshot(actionName);
        }

        private void AnnotationOverlay_EditingAnnotationChanged(object sender, Guid? editingId)
        {
            _editingAnnotationId = editingId;
            SyncActiveToolSettingsUi();
            RebuildCompositedDisplayAndRender();
        }

        private void AnnotationOverlay_SelectionChanged(object sender, VectorAnnotation selected)
        {
            SyncActiveToolSettingsUi();
        }

        #endregion

        #region Custom Drying 与防 HDR 荧光笔白框

        private InkDrawingAttributes CaptureCurrentHighlighterAttributes()
        {
            var baseAttrs = inkCanvas.InkPresenter.CopyDefaultDrawingAttributes();
            var attrs = new InkDrawingAttributes
            {
                DrawAsHighlighter = true,
                PenTip = PenTipShape.Rectangle,
                IgnorePressure = baseAttrs.IgnorePressure,
                FitToCurve = baseAttrs.FitToCurve,
                PenTipTransform = baseAttrs.PenTipTransform,
                Size = baseAttrs.Size
            };

            Color color = _highlighterBaseColor;
            if (MainInkToolbar.ActiveTool is InkToolbarHighlighterButton hlBtn)
            {
                if (hlBtn.SelectedBrush is SolidColorBrush scb)
                {
                    color = Color.FromArgb(255, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                else
                {
                    color = Color.FromArgb(255, baseAttrs.Color.R, baseAttrs.Color.G, baseAttrs.Color.B);
                }

                double w = hlBtn.SelectedStrokeWidth;
                if (w > 0)
                {
                    attrs.Size = new Windows.Foundation.Size(w, w * 2.0);
                }
            }
            else
            {
                color = Color.FromArgb(255, baseAttrs.Color.R, baseAttrs.Color.G, baseAttrs.Color.B);
            }

            _highlighterBaseColor = color;
            attrs.Color = color;
            return attrs;
        }

        private InkDrawingAttributes CaptureCurrentPencilAttributes()
        {
            var toolbarAttrs = MainInkToolbar?.InkDrawingAttributes;
            var presenterAttrs = inkCanvas.InkPresenter.CopyDefaultDrawingAttributes();
            var srcAttrs = (toolbarAttrs != null && toolbarAttrs.Kind == InkDrawingAttributesKind.Pencil)
                ? toolbarAttrs
                : presenterAttrs;

            double opacity = _pencilBaseOpacity;
            if (toolbarAttrs != null && toolbarAttrs.Kind == InkDrawingAttributesKind.Pencil && toolbarAttrs.PencilProperties.Opacity > 0.0)
            {
                opacity = toolbarAttrs.PencilProperties.Opacity;
            }
            else if (presenterAttrs != null && presenterAttrs.Kind == InkDrawingAttributesKind.Pencil && presenterAttrs.PencilProperties.Opacity > 0.0)
            {
                opacity = presenterAttrs.PencilProperties.Opacity;
            }
            if (opacity <= 0.0)
            {
                opacity = 0.5;
            }
            _pencilBaseOpacity = opacity;

            var attrs = InkDrawingAttributes.CreateForPencil();
            attrs.PencilProperties.Opacity = opacity;
            attrs.IgnorePressure = srcAttrs != null && srcAttrs.IgnorePressure;
            attrs.FitToCurve = srcAttrs == null || srcAttrs.FitToCurve;
            attrs.Size = srcAttrs != null ? srcAttrs.Size : new Windows.Foundation.Size(4, 4);

            Color color = _pencilBaseColor;
            if (MainInkToolbar.ActiveTool is InkToolbarPencilButton pencilBtn)
            {
                if (pencilBtn.SelectedBrush is SolidColorBrush scb)
                {
                    color = Color.FromArgb(255, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                else if (srcAttrs != null)
                {
                    color = Color.FromArgb(255, srcAttrs.Color.R, srcAttrs.Color.G, srcAttrs.Color.B);
                }

                double w = pencilBtn.SelectedStrokeWidth;
                if (w > 0)
                {
                    attrs.Size = new Windows.Foundation.Size(w, w);
                }
            }
            else if (srcAttrs != null)
            {
                color = Color.FromArgb(255, srcAttrs.Color.R, srcAttrs.Color.G, srcAttrs.Color.B);
            }

            _pencilBaseColor = color;
            attrs.Color = color;
            return attrs;
        }

        private void SyncWetInkAttributesForHdr()
        {
            if (_isUpdatingWetAttributes) return;
            _isUpdatingWetAttributes = true;
            try
            {
                if (MainInkToolbar.ActiveTool is InkToolbarHighlighterButton)
                {
                    _isCurrentToolHighlighter = true;
                    _isCurrentToolPencil = false;
                    _liveHighlighterTemplateAttrs = CaptureCurrentHighlighterAttributes();
                    if (!_isEraserMode)
                    {
                        // 保持 InkInputProcessingMode.Inking，使 UWP 标尺（Ruler）与量角器（Protractor）原生交互和精确磁吸完全可用；
                        // 湿墨水采用 Pencil + Opacity=0.0（DirectInk 对普通 Default 画笔忽略 Alpha，唯有 Pencil 真正 100% 透明），
                        // 完全由 Win2D 纯 GPU 实时滤光层呈现一致的透明荧光笔效果。
                        inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.Inking;
                        var wetAttrs = StencilSnapHelper.CreateInvisibleWetHighlighterAttributes(
                            _highlighterBaseColor,
                            _liveHighlighterTemplateAttrs.Size);
                        inkCanvas.InkPresenter.UpdateDefaultDrawingAttributes(wetAttrs);
                    }
                }
                else if (MainInkToolbar.ActiveTool is InkToolbarPencilButton)
                {
                    _isCurrentToolHighlighter = false;
                    _isCurrentToolPencil = true;
                    _livePencilTemplateAttrs = CaptureCurrentPencilAttributes();
                    if (!_isEraserMode)
                    {
                        // 铅笔同样隐藏 DirectInk 8-bit 湿墨水，由 Win2D 纯 GPU 实时线性 Source-Over 渲染，
                        // 彻底消除绘制中（sRGB / UNORM_SRGB 湿墨水）与松手后（FP16 线性干墨水）的透明度与色泽跳变。
                        inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.Inking;
                        var wetAttrs = StencilSnapHelper.CreateInvisibleWetInkAttributes(
                            _pencilBaseColor,
                            _livePencilTemplateAttrs.Size,
                            _livePencilTemplateAttrs.IgnorePressure,
                            PenTipShape.Circle);
                        inkCanvas.InkPresenter.UpdateDefaultDrawingAttributes(wetAttrs);
                    }
                }
                else
                {
                    _isCurrentToolHighlighter = false;
                    _isCurrentToolPencil = false;
                }
            }
            finally
            {
                _isUpdatingWetAttributes = false;
            }
        }

        private void MainInkToolbar_InkDrawingAttributesChanged(InkToolbar sender, object args)
        {
            SyncWetInkAttributesForHdr();
        }

        private void StrokeInput_StrokeStarted(InkStrokeInput sender, PointerEventArgs args)
        {
            SyncWetInkAttributesForHdr();
            if (_document != null && (_isCurrentToolHighlighter || _isCurrentToolPencil) && !_isEraserMode)
            {
                _pendingDryHighlighterStroke = null;
                _liveHighlighterRulerEdge = 0;
                _liveHighlighterProtractorLocked = false;
                BeginLiveHighlighterStroke(args.CurrentPoint);
            }
        }

        private void StrokeInput_StrokeContinued(InkStrokeInput sender, PointerEventArgs args)
        {
            if (_isDrawingLiveHighlighter)
            {
                UpdateLiveHighlighterStroke(args.CurrentPoint);
            }
        }

        private void StrokeInput_StrokeEnded(InkStrokeInput sender, PointerEventArgs args)
        {
            if (_isDrawingLiveHighlighter)
            {
                // 追加终点并构建最终干笔迹（Single Source of Truth：确保松手前预览 === 松手后干笔迹，零跳位）
                if (args?.CurrentPoint != null)
                {
                    UpdateLiveHighlighterStroke(args.CurrentPoint);
                }

                if (_liveHighlighterPoints.Count > 0 && _document != null)
                {
                    double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
                    double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;
                    var finalStroke = BuildLiveHighlighterStroke();
                    _pendingDryHighlighterStroke = finalStroke;
                    if (inkW > 0 && inkH > 0)
                    {
                        UpdateLiveInkOverlayOnRenderer(finalStroke, inkW, inkH);
                        _renderer.RenderToPanel(DisplayCanvasPanel, _document, _displayState, inkW, inkH, syncVBlank: false);
                    }
                }

                // 停止实时采样，但保留 _liveMaskRt 直到紧随其后的 InkPresenter_StrokesCollected 合并干笔迹，避免松手闪烁
                StopLiveHighlighterRendering();
                _isDrawingLiveHighlighter = false;
                _liveHighlighterDirty = false;
                _liveHighlighterPoints.Clear();
                _liveHighlighterRulerEdge = 0;
                _liveHighlighterProtractorLocked = false;
            }
        }

        private void StrokeInput_StrokeCanceled(InkStrokeInput sender, PointerEventArgs args)
        {
            if (_isDrawingLiveHighlighter)
            {
                StopLiveHighlighterRendering();
                _isDrawingLiveHighlighter = false;
                _liveHighlighterDirty = false;
                _liveHighlighterPoints.Clear();
                _pendingDryHighlighterStroke = null;
                _liveHighlighterRulerEdge = 0;
                _liveHighlighterProtractorLocked = false;
                _renderer.ClearLiveInkOverlay();
                RenderCurrentDocument();
            }
        }

        private Windows.Foundation.Point ApplyActiveStencilSnap(Windows.Foundation.Point rawPos)
        {
            try
            {
                InkPresenterRuler ruler = null;
                InkPresenterProtractor protractor = null;

                var stencilBtn = MainInkToolbar.GetMenuButton(InkToolbarMenuKind.Stencil) as InkToolbarStencilButton ?? StencilButton;
                if (stencilBtn != null)
                {
                    ruler = stencilBtn.Ruler;
                    protractor = stencilBtn.Protractor;
                }

                bool isPencil = _isCurrentToolPencil;
                InkDrawingAttributes activeAttrs = isPencil ? _livePencilTemplateAttrs : _liveHighlighterTemplateAttrs;
                PenTipShape penTip = isPencil ? PenTipShape.Circle : PenTipShape.Rectangle;
                Windows.Foundation.Size tipSize = activeAttrs != null
                    ? activeAttrs.Size
                    : (isPencil ? new Windows.Foundation.Size(4, 4) : new Windows.Foundation.Size(16, 32));
                Matrix3x2 tipTransform = activeAttrs != null
                    ? activeAttrs.PenTipTransform
                    : Matrix3x2.Identity;
                var pt = new Vector2((float)rawPos.X, (float)rawPos.Y);

                if (ruler != null && ruler.IsVisible &&
                    StencilSnapHelper.TrySnapPointToRuler(pt, ruler.Transform, ruler.Length, ruler.Width, tipSize, tipTransform, ref _liveHighlighterRulerEdge, out Vector2 snappedRuler, penTip))
                {
                    return new Windows.Foundation.Point(snappedRuler.X, snappedRuler.Y);
                }

                if (protractor != null && protractor.IsVisible &&
                    StencilSnapHelper.TrySnapPointToProtractor(pt, protractor.Transform, protractor.Radius, tipSize, tipTransform, ref _liveHighlighterProtractorLocked, out Vector2 snappedArc, penTip))
                {
                    return new Windows.Foundation.Point(snappedArc.X, snappedArc.Y);
                }
            }
            catch { }

            return rawPos;
        }

        private void InkPresenter_StrokesCollected(InkPresenter sender, InkStrokesCollectedEventArgs args)
        {
            IReadOnlyList<InkStroke> wetStrokes = null;
            bool isLiveTool = _isCurrentToolHighlighter || _isCurrentToolPencil;
            try
            {
                wetStrokes = _inkSynchronizer.BeginDry();
                var clonedList = new List<InkStroke>();

                if (isLiveTool && _pendingDryHighlighterStroke != null)
                {
                    // 直接提交松手前同一条已吸附的实时预览笔迹，确保预览与落笔结果 0 像素差异
                    clonedList.Add(_pendingDryHighlighterStroke);
                    _pendingDryHighlighterStroke = null;
                }
                else if (wetStrokes != null && wetStrokes.Count > 0)
                {
                    var hlTemplate = _isCurrentToolHighlighter
                        ? (_liveHighlighterTemplateAttrs ?? CaptureCurrentHighlighterAttributes())
                        : null;
                    var pencilTemplate = _isCurrentToolPencil
                        ? (_livePencilTemplateAttrs ?? CaptureCurrentPencilAttributes())
                        : null;
                    foreach (var s in wetStrokes)
                    {
                        if (_isCurrentToolHighlighter)
                        {
                            var dryHl = StencilSnapHelper.ConvertWetPencilStrokeToDryHighlighter(s, hlTemplate);
                            if (dryHl != null)
                                clonedList.Add(dryHl);
                        }
                        else if (_isCurrentToolPencil)
                        {
                            var dryPencil = StencilSnapHelper.ConvertWetStrokeToDryPencil(s, pencilTemplate);
                            if (dryPencil != null)
                                clonedList.Add(dryPencil);
                        }
                        else
                        {
                            clonedList.Add(s.Clone());
                        }
                    }
                }

                if (clonedList.Count > 0)
                {
                    _dryStrokeContainer.AddStrokes(clonedList);
                    for (int i = 0; i < clonedList.Count; i++)
                    {
                        _dryStrokeZOrders.Add(AllocateNextZOrder());
                    }
                    SyncDryStrokeZOrdersLength();
                    _dryStrokesVersion++;
                }
            }
            finally
            {
                _inkSynchronizer.EndDry();
            }

            if (isLiveTool)
            {
                _pendingDryHighlighterStroke = null;
                _renderer.ClearLiveInkOverlay();
            }
            RebuildCompositedDisplayAndRender();
            PushUndoSnapshot("绘制笔迹");
        }

        private void MainInkToolbar_EraseAllClicked(InkToolbar sender, object args)
        {
            bool hadContent = _dryStrokeContainer.GetStrokes().Count > 0 || _vectorAnnotations.Count > 0;
            _dryStrokeContainer.Clear();
            _dryStrokeZOrders.Clear();
            _nextLayerZOrder = 1;
            _dryStrokesVersion++;
            _vectorAnnotations.Clear();
            _editingAnnotationId = null;
            annotationOverlay.ResetAllState();
            RebuildCompositedDisplayAndRender();
            if (hadContent)
            {
                PushUndoSnapshot("清除全部");
            }
        }

        private void UnprocessedInput_PointerPressed(InkUnprocessedInput sender, PointerEventArgs args)
        {
            if (_document == null) return;

            if (_isEraserMode)
            {
                _eraserDidModifyDuringStroke = false;
                _lastErasePoint = args.CurrentPoint.Position;
                if (TryEraseSegment(_lastErasePoint.Value, _lastErasePoint.Value))
                {
                    _eraserDidModifyDuringStroke = true;
                }
                args.Handled = true;
            }
        }

        private void UnprocessedInput_PointerMoved(InkUnprocessedInput sender, PointerEventArgs args)
        {
            if (_document == null) return;

            if (_isEraserMode && _lastErasePoint.HasValue)
            {
                var cur = args.CurrentPoint.Position;
                if (TryEraseSegment(_lastErasePoint.Value, cur))
                {
                    _eraserDidModifyDuringStroke = true;
                }
                _lastErasePoint = cur;
                args.Handled = true;
            }
        }

        private void UnprocessedInput_PointerReleased(InkUnprocessedInput sender, PointerEventArgs args)
        {
            if (_isEraserMode)
            {
                _lastErasePoint = null;
                if (_eraserDidModifyDuringStroke)
                {
                    _eraserDidModifyDuringStroke = false;
                    PushUndoSnapshot("擦除");
                }
                args.Handled = true;
            }
        }

        private void UnprocessedInput_PointerLost(InkUnprocessedInput sender, PointerEventArgs args)
        {
            _lastErasePoint = null;
            if (_eraserDidModifyDuringStroke)
            {
                _eraserDidModifyDuringStroke = false;
                PushUndoSnapshot("擦除");
            }
        }

        private void BeginLiveHighlighterStroke(Windows.UI.Input.PointerPoint pointerPoint)
        {
            if (_isCurrentToolPencil)
                _livePencilTemplateAttrs = CaptureCurrentPencilAttributes();
            else
                _liveHighlighterTemplateAttrs = CaptureCurrentHighlighterAttributes();

            _liveHighlighterPoints.Clear();
            float pressure = pointerPoint.Properties.Pressure > 0 ? pointerPoint.Properties.Pressure : 0.5f;
            var snapped = ApplyActiveStencilSnap(pointerPoint.Position);
            _liveHighlighterPoints.Add(new InkPoint(snapped, pressure));
            _isDrawingLiveHighlighter = true;
            _liveHighlighterDirty = true;
            StartLiveHighlighterRendering();
        }

        private void UpdateLiveHighlighterStroke(Windows.UI.Input.PointerPoint pointerPoint)
        {
            var snapped = ApplyActiveStencilSnap(pointerPoint.Position);
            if (_liveHighlighterPoints.Count > 0)
            {
                var prev = _liveHighlighterPoints[_liveHighlighterPoints.Count - 1].Position;
                double dx = snapped.X - prev.X;
                double dy = snapped.Y - prev.Y;
                if (dx * dx + dy * dy < 0.25) return;
            }

            float pressure = pointerPoint.Properties.Pressure > 0 ? pointerPoint.Properties.Pressure : 0.5f;
            _liveHighlighterPoints.Add(new InkPoint(snapped, pressure));
            _liveHighlighterDirty = true;
        }

        private void StartLiveHighlighterRendering()
        {
            if (!_isLiveHighlighterRenderingHooked)
            {
                CompositionTarget.Rendering += OnLiveHighlighterRendering;
                _isLiveHighlighterRenderingHooked = true;
            }
        }

        private void StopLiveHighlighterRendering()
        {
            if (_isLiveHighlighterRenderingHooked)
            {
                CompositionTarget.Rendering -= OnLiveHighlighterRendering;
                _isLiveHighlighterRenderingHooked = false;
            }
        }

        private void UpdateLiveInkOverlayOnRenderer(InkStroke stroke, double inkW, double inkH)
        {
            if (_document == null || stroke == null) return;
            if (_isCurrentToolPencil)
            {
                float gain = _document.PreviewSdrLayer
                    ? 1.0f
                    : ImageEditorPipeline.ComputeInkWhiteGain(_document.ColorInfo, _displayState);
                _renderer.UpdateLiveSourceOverInkMask(stroke, inkW, inkH, _document, gain);
            }
            else
            {
                _renderer.UpdateLiveHighlighterMask(stroke, inkW, inkH, _document);
            }
        }

        private void OnLiveHighlighterRendering(object sender, object e)
        {
            if (!_isDrawingLiveHighlighter || !_liveHighlighterDirty || _document == null || _liveHighlighterPoints.Count == 0)
                return;

            _liveHighlighterDirty = false;

            double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
            double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;
            if (inkW <= 0 || inkH <= 0) return;

            var stroke = BuildLiveHighlighterStroke();
            UpdateLiveInkOverlayOnRenderer(stroke, inkW, inkH);
            _renderer.RenderToPanel(DisplayCanvasPanel, _document, _displayState, inkW, inkH, syncVBlank: false);
        }

        private InkStroke BuildLiveHighlighterStroke()
        {
            var builder = new InkStrokeBuilder();
            var templateAttrs = _isCurrentToolPencil
                ? (_livePencilTemplateAttrs ?? CaptureCurrentPencilAttributes())
                : (_liveHighlighterTemplateAttrs ?? CaptureCurrentHighlighterAttributes());
            builder.SetDefaultDrawingAttributes(templateAttrs);

            if (_liveHighlighterPoints.Count == 1)
            {
                var p0 = _liveHighlighterPoints[0];
                var p1 = new InkPoint(new Windows.Foundation.Point(p0.Position.X + 0.1, p0.Position.Y), p0.Pressure);
                return builder.CreateStrokeFromInkPoints(new[] { p0, p1 }, Matrix3x2.Identity);
            }

            return builder.CreateStrokeFromInkPoints(_liveHighlighterPoints, Matrix3x2.Identity);
        }

        private bool TryEraseSegment(Windows.Foundation.Point p0, Windows.Foundation.Point p1)
        {
            bool changed = false;

            // 1. 擦除 InkCanvas 干笔迹（同步移除被删笔迹的 ZOrder）
            _dryStrokeContainer.SelectWithLine(p0, p1);
            var selectedStrokes = _dryStrokeContainer.GetStrokes();
            var selectedIndices = new List<int>();
            for (int i = 0; i < selectedStrokes.Count; i++)
            {
                if (selectedStrokes[i].Selected)
                {
                    selectedIndices.Add(i);
                }
            }
            var deletedRect = _dryStrokeContainer.DeleteSelected();
            if (selectedIndices.Count > 0 || (!deletedRect.IsEmpty && (deletedRect.Width > 0 || deletedRect.Height > 0)))
            {
                for (int i = selectedIndices.Count - 1; i >= 0; i--)
                {
                    int idx = selectedIndices[i];
                    if (idx >= 0 && idx < _dryStrokeZOrders.Count)
                    {
                        _dryStrokeZOrders.RemoveAt(idx);
                    }
                }
                SyncDryStrokeZOrdersLength();
                _dryStrokesVersion++;
                changed = true;
            }

            // 2. 擦除矢量标注（矩形 / 椭圆 / 文字 / 箭头与线段）
            if (_document != null && _vectorAnnotations.Count > 0)
            {
                double uiW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
                double uiH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;
                if (uiW > 0 && uiH > 0)
                {
                    double sx = _document.PixelWidth / uiW;
                    double sy = _document.PixelHeight / uiH;
                    var px0 = new Windows.Foundation.Point(p0.X * sx, p0.Y * sy);
                    var px1 = new Windows.Foundation.Point(p1.X * sx, p1.Y * sy);
                    double invZoom = 1.0 / Math.Max(0.1, MainScrollViewer.ZoomFactor);
                    double tolPx = Math.Max(8.0, 8.0 * invZoom * Math.Max(sx, sy));

                    for (int i = _vectorAnnotations.Count - 1; i >= 0; i--)
                    {
                        if (_vectorAnnotations[i].IntersectsSegment(px0, px1, tolPx))
                        {
                            _vectorAnnotations.RemoveAt(i);
                            changed = true;
                        }
                    }
                }
            }

            if (changed)
            {
                RebuildCompositedDisplayAndRender();
            }
            return changed;
        }

        private void InvalidateCachedSdrBase(bool invalidateOriginalTexture = false)
        {
            _isSdrPreviewDirty = true;
            _lastSdrPreviewBitmap = null;
            _colorPickerLinearBuffer = null;

            if (ColorPickerPopup.IsOpen)
            {
                ColorPickerPopup.IsOpen = false;
            }

            if (invalidateOriginalTexture)
            {
                _cachedOriginalSdrGpuBitmap?.Dispose();
                _cachedOriginalSdrGpuBitmap = null;
            }
        }

        private CanvasBitmap EnsureCachedSdrBaseGpuBitmap()
        {
            if (!_isSdrPreviewDirty && _lastSdrPreviewBitmap != null)
                return _lastSdrPreviewBitmap;

            var settings = _document.SdrLayerSettings ?? new UltraHdrSdrLayerSettings();
            bool useOriginal = settings.UseOriginalSdrBase &&
                               _document.OriginalSdrBaseLinearRgba != null &&
                               _document.OriginalSdrBaseLinearRgba.Length == _document.PixelWidth * _document.PixelHeight * 4;

            CanvasBitmap srcBmp;
            if (useOriginal)
            {
                if (_cachedOriginalSdrGpuBitmap == null)
                {
                    byte[] fp16 = ColorMath.PackLinearStraightToFp16Premul(
                        _document.OriginalSdrBaseLinearRgba,
                        _document.PixelWidth,
                        _document.PixelHeight);
                    _cachedOriginalSdrGpuBitmap = CanvasBitmap.CreateFromBytes(
                        _renderer.Device,
                        fp16,
                        _document.PixelWidth,
                        _document.PixelHeight,
                        Windows.Graphics.DirectX.DirectXPixelFormat.R16G16B16A16Float,
                        96.0f,
                        CanvasAlphaMode.Premultiplied);
                }
                srcBmp = _cachedOriginalSdrGpuBitmap;
            }
            else
            {
                srcBmp = _document.WorkingGpuBitmap;
            }

            float refWhiteNits = ImageEditorPipeline.ResolveSdrReferenceWhiteNits(settings, _displayState);
            _lastSdrPreviewBitmap = _renderer.RenderUltraHdrSdrBaseOnGpuCached(
                srcBmp,
                useOriginal,
                _document.ColorInfo.LuminanceReference,
                settings,
                refWhiteNits);
            _isSdrPreviewDirty = false;
            return _lastSdrPreviewBitmap;
        }

        private void RequestCompositedRenderFrame()
        {
            _compositedRenderDirty = true;
            if (!_isCompositedRenderHooked)
            {
                CompositionTarget.Rendering += OnCompositedRenderFrame;
                _isCompositedRenderHooked = true;
            }
        }

        private void StopCompositedRenderFrame()
        {
            _compositedRenderDirty = false;
            if (_isCompositedRenderHooked)
            {
                CompositionTarget.Rendering -= OnCompositedRenderFrame;
                _isCompositedRenderHooked = false;
            }
        }

        private void OnCompositedRenderFrame(object sender, object e)
        {
            if (!_compositedRenderDirty)
            {
                StopCompositedRenderFrame();
                return;
            }
            StopCompositedRenderFrame();
            RebuildCompositedDisplayAndRender(syncVBlank: false);
        }

        private void RebuildCompositedDisplayAndRender(bool syncVBlank = true)
        {
            if (_document == null) return;

            // 若文档画面变化，取色器缓存缓冲失效
            _colorPickerLinearBuffer = null;

            var strokes = _dryStrokeContainer.GetStrokes();
            double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
            double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;
            bool hasVisibleAnnotations = Win2DImageRenderer.HasVisibleAnnotations(_vectorAnnotations, _editingAnnotationId);

            if (_document.PreviewSdrLayer)
            {
                var sdrBaseBmp = EnsureCachedSdrBaseGpuBitmap();
                var gpuPreview = _renderer.CompositeDryInkOnGpuCached(
                    sdrBaseBmp, strokes, inkW, inkH, inkWhiteGain: 1.0f, _vectorAnnotations, _editingAnnotationId, _dryStrokesVersion, _dryStrokeZOrders);
                _document.SetPreviewGpuBitmap(gpuPreview, takeOwnership: false);
            }
            else if (strokes.Count == 0 && !hasVisibleAnnotations)
            {
                _renderer.InvalidateDryCache();
                _document.SetPreviewGpuBitmap(null);
            }
            else
            {
                float gain = ImageEditorPipeline.ComputeInkWhiteGain(_document.ColorInfo, _displayState);
                var gpuPreview = _renderer.CompositeDryInkOnGpuCached(
                    _document.WorkingGpuBitmap, strokes, inkW, inkH, gain, _vectorAnnotations, _editingAnnotationId, _dryStrokesVersion, _dryStrokeZOrders);
                _document.SetPreviewGpuBitmap(gpuPreview, takeOwnership: false);
            }

            RenderCurrentDocument(syncVBlank);
        }

        private void SyncSdrLayerUiFromDocument()
        {
            _isUpdatingSdrLayerUi = true;
            try
            {
                bool isHdr = _document != null && _document.ColorInfo.IsHdr;
                SdrLayerButton.Visibility = isHdr ? Visibility.Visible : Visibility.Collapsed;
                if (!isHdr || _document == null) return;

                var s = _document.SdrLayerSettings;
                bool hasOriginal = _document.OriginalSdrBaseLinearRgba != null;
                bool usingOriginal = hasOriginal && s.UseOriginalSdrBase;
                PreviewSdrLayerToggle.IsOn = _document.PreviewSdrLayer;
                UseOriginalSdrCheckBox.IsEnabled = hasOriginal;
                UseOriginalSdrCheckBox.IsChecked = usingOriginal;

                if (_displayState != null && _displayState.IsHdrDisplay && _displayState.SdrWhiteLevelInNits > 10.0f)
                {
                    SdrRefWhiteSystemRadio.Content = $"跟随系统 SDR 亮度 ({_displayState.SdrWhiteLevelInNits:F0} nits)";
                }
                else
                {
                    SdrRefWhiteSystemRadio.Content = "跟随系统 SDR 亮度 (回退 203 nits)";
                }
                bool isStandard203 = s.ReferenceWhiteMode == SdrReferenceWhiteMode.Standard203Nits;
                SdrRefWhiteSystemRadio.IsChecked = !isStandard203;
                SdrRefWhite203Radio.IsChecked = isStandard203;
                UpdateSdrRefWhiteControlsState(usingOriginal);

                PreserveSdrUnchangedCheckBox.IsChecked = s.PreserveSdrUnchanged;
                PreserveSdrUnchangedCheckBox.IsEnabled = !usingOriginal;

                SdrExposureSlider.Value = s.ExposureEv;
                SdrContrastSlider.Value = s.Contrast;
                SdrSaturationSlider.Value = s.Saturation;
                SdrKneeSlider.Value = s.HighlightRollOffKnee;
                SdrKneeSlider.IsEnabled = !usingOriginal && !s.PreserveSdrUnchanged;

                UpdateSdrLayerValueLabels();
            }
            finally
            {
                _isUpdatingSdrLayerUi = false;
            }
        }

        private void UpdateSdrRefWhiteControlsState(bool usingOriginal)
        {
            bool isAbsoluteHdr = _document != null && _document.ColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits;
            bool canSelectRefWhite = !usingOriginal && isAbsoluteHdr;
            SdrRefWhiteSystemRadio.IsEnabled = canSelectRefWhite;
            SdrRefWhite203Radio.IsEnabled = canSelectRefWhite;

            if (usingOriginal)
            {
                SdrRefWhiteHeaderText.Text = "SDR 参考白点（取消“保留原图 SDR 层”后可调）";
            }
            else if (!isAbsoluteHdr)
            {
                SdrRefWhiteHeaderText.Text = "SDR 参考白点（相对 HDR 已对齐 1.0 白点）";
            }
            else
            {
                SdrRefWhiteHeaderText.Text = "SDR 参考白点";
            }
        }

        private void UpdateSdrLayerValueLabels()
        {
            SdrExposureValueText.Text = $"{SdrExposureSlider.Value:+0.00;-0.00;0.00}";
            SdrContrastValueText.Text = $"{SdrContrastSlider.Value:0.00}";
            SdrSaturationValueText.Text = $"{SdrSaturationSlider.Value:0.00}";
            SdrKneeValueText.Text = $"{SdrKneeSlider.Value:0.00}";
        }

        private void ApplySdrLayerUiToDocument()
        {
            if (_isUpdatingSdrLayerUi || _document == null) return;
            var s = _document.SdrLayerSettings;
            bool hasOriginal = _document.OriginalSdrBaseLinearRgba != null;
            bool usingOriginal = hasOriginal && (UseOriginalSdrCheckBox.IsChecked == true);
            s.UseOriginalSdrBase = usingOriginal;
            s.ReferenceWhiteMode = (SdrRefWhite203Radio.IsChecked == true)
                ? SdrReferenceWhiteMode.Standard203Nits
                : SdrReferenceWhiteMode.SystemSdrWhite;
            s.PreserveSdrUnchanged = PreserveSdrUnchangedCheckBox.IsChecked == true;
            s.ExposureEv = (float)SdrExposureSlider.Value;
            s.Contrast = (float)SdrContrastSlider.Value;
            s.Saturation = (float)SdrSaturationSlider.Value;
            s.HighlightRollOffKnee = (float)SdrKneeSlider.Value;

            UpdateSdrRefWhiteControlsState(usingOriginal);
            PreserveSdrUnchangedCheckBox.IsEnabled = !usingOriginal;
            SdrKneeSlider.IsEnabled = !usingOriginal && !s.PreserveSdrUnchanged;
            UpdateSdrLayerValueLabels();

            if (_document.PreviewSdrLayer)
            {
                InvalidateCachedSdrBase();
                RequestCompositedRenderFrame();
            }
            else
            {
                InvalidateCachedSdrBase();
            }
        }

        private void PreviewSdrLayerToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingSdrLayerUi || _document == null) return;
            _document.PreviewSdrLayer = PreviewSdrLayerToggle.IsOn;
            if (_document.PreviewSdrLayer) InvalidateCachedSdrBase();
            RebuildCompositedDisplayAndRender();
            UpdateStatusText();
        }

        private void SdrLayerSetting_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingSdrLayerUi || _document == null) return;
            ApplySdrLayerUiToDocument();
            PushUndoSnapshot("调整 SDR 层");
        }

        private void SdrLayerSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_isUpdatingSdrLayerUi || _document == null) return;
            ApplySdrLayerUiToDocument();
            ScheduleDeferredUndoSnapshot("调整 SDR 层");
        }

        private void ResetSdrLayerButton_Click(object sender, RoutedEventArgs e)
        {
            if (_document == null) return;
            _document.SdrLayerSettings.Reset();
            InvalidateCachedSdrBase();
            SyncSdrLayerUiFromDocument();
            if (_document.PreviewSdrLayer)
            {
                RebuildCompositedDisplayAndRender();
            }
            PushUndoSnapshot("调整 SDR 层");
        }

        #endregion

        #region 撤销 / 还原历史管理

        private void UndoHistory_HistoryChanged(object sender, EventArgs e)
        {
            UpdateUndoRedoButtonStates();
        }

        private void UpdateUndoRedoButtonStates()
        {
            if (UndoButton != null)
            {
                UndoButton.IsEnabled = _document != null && _undoHistory.CanUndo;
            }
            if (RedoButton != null)
            {
                RedoButton.IsEnabled = _document != null && _undoHistory.CanRedo;
            }
        }

        private void UndoButton_Click(object sender, RoutedEventArgs e)
        {
            PerformUndo();
        }

        private void RedoButton_Click(object sender, RoutedEventArgs e)
        {
            PerformRedo();
        }

        private ImagePixelSnapshot GetOrCreateCurrentPixelSnapshot()
        {
            if (_document == null) return null;
            if (_currentPixelSnapshot == null ||
                !ReferenceEquals(_currentPixelSnapshot.WorkingLinearRgba, _document.WorkingLinearRgba) ||
                !ReferenceEquals(_currentPixelSnapshot.OriginalSdrBaseLinearRgba, _document.OriginalSdrBaseLinearRgba) ||
                _currentPixelSnapshot.PixelWidth != _document.PixelWidth ||
                _currentPixelSnapshot.PixelHeight != _document.PixelHeight)
            {
                _currentPixelSnapshot = new ImagePixelSnapshot(
                    _document.PixelWidth,
                    _document.PixelHeight,
                    _document.WorkingLinearRgba,
                    _document.OriginalSdrBaseLinearRgba);
            }
            return _currentPixelSnapshot;
        }

        private EditorStateSnapshot CaptureCurrentSnapshot(string actionName)
        {
            if (_document == null) return null;
            SyncDryStrokeZOrdersLength();
            double logicalW = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
            double logicalH = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
            return new EditorStateSnapshot(
                GetOrCreateCurrentPixelSnapshot(),
                logicalW,
                logicalH,
                _dryStrokeContainer.GetStrokes(),
                _vectorAnnotations,
                _document.SdrLayerSettings,
                actionName,
                _dryStrokeZOrders);
        }

        private void PushUndoSnapshot(string actionName)
        {
            if (_document == null) return;
            _deferredUndoTimer?.Stop();
            _deferredUndoActionName = null;
            var snap = CaptureCurrentSnapshot(actionName);
            if (snap != null)
            {
                _undoHistory.Push(snap);
            }
        }

        private void ScheduleDeferredUndoSnapshot(string actionName)
        {
            if (_document == null || _deferredUndoTimer == null) return;
            _deferredUndoActionName = actionName;
            _deferredUndoTimer.Stop();
            _deferredUndoTimer.Start();
        }

        private void FlushPendingDeferredUndoSnapshot()
        {
            if (_deferredUndoActionName == null) return;
            string pendingAction = _deferredUndoActionName;
            _deferredUndoActionName = null;
            _deferredUndoTimer?.Stop();
            PushUndoSnapshot(pendingAction);
        }

        private void DeferredUndoTimer_Tick(object sender, object e)
        {
            FlushPendingDeferredUndoSnapshot();
        }

        private void PerformUndo()
        {
            if (_document == null) return;
            if (annotationOverlay.IsEditingText)
            {
                annotationOverlay.CommitTextEditing();
            }
            FlushPendingDeferredUndoSnapshot();
            if (_undoHistory.TryUndo(out EditorStateSnapshot snap) && snap != null)
            {
                RestoreSnapshot(snap);
            }
        }

        private void PerformRedo()
        {
            if (_document == null) return;
            if (annotationOverlay.IsEditingText)
            {
                annotationOverlay.CommitTextEditing();
            }
            FlushPendingDeferredUndoSnapshot();
            if (_undoHistory.TryRedo(out EditorStateSnapshot snap) && snap != null)
            {
                RestoreSnapshot(snap);
            }
        }

        private void RestoreSnapshot(EditorStateSnapshot snap)
        {
            if (_document == null || snap == null) return;

            _deferredUndoTimer?.Stop();
            _deferredUndoActionName = null;
            _eraserDidModifyDuringStroke = false;

            if (cropControl.Visibility == Visibility.Visible)
            {
                cropControl.Cancel();
                CropButtonPanel.Visibility = Visibility.Collapsed;
            }

            annotationOverlay.ResetAllState();
            _editingAnnotationId = null;

            _dryStrokeContainer.Clear();
            _dryStrokeZOrders.Clear();

            // 1. 若图像像素快照发生变更（如撤销/还原裁剪），恢复无损浮点像素并同步画布布局尺寸
            bool pixelsChanged = snap.Pixels != null && (
                !ReferenceEquals(_document.WorkingLinearRgba, snap.Pixels.WorkingLinearRgba) ||
                !ReferenceEquals(_document.OriginalSdrBaseLinearRgba, snap.Pixels.OriginalSdrBaseLinearRgba) ||
                _document.PixelWidth != snap.Pixels.PixelWidth ||
                _document.PixelHeight != snap.Pixels.PixelHeight);

            if (pixelsChanged)
            {
                _document.UpdateWorkingPixels(
                    snap.Pixels.WorkingLinearRgba,
                    snap.Pixels.PixelWidth,
                    snap.Pixels.PixelHeight,
                    _renderer.Device);
                _document.SetOriginalSdrBase(snap.Pixels.OriginalSdrBaseLinearRgba);
                _currentPixelSnapshot = snap.Pixels;
                InvalidateCachedSdrBase(invalidateOriginalTexture: true);
                UpdateLayoutSizeFromDocument();
            }

            // 2. 恢复 Ink 干笔迹（若窗口 DPI / 尺寸曾发生变化，自动按比例缩放对齐）
            double curW = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
            double curH = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
            if (snap.Strokes != null && snap.Strokes.Count > 0)
            {
                bool needScale = snap.InkLogicalWidth > 0 && snap.InkLogicalHeight > 0 &&
                                 curW > 0 && curH > 0 &&
                                 (Math.Abs(curW - snap.InkLogicalWidth) > 0.5 || Math.Abs(curH - snap.InkLogicalHeight) > 0.5);
                var scaleMat = needScale
                    ? Matrix3x2.CreateScale((float)(curW / snap.InkLogicalWidth), (float)(curH / snap.InkLogicalHeight))
                    : Matrix3x2.Identity;

                var restoredStrokes = new List<InkStroke>(snap.Strokes.Count);
                bool hasSavedZ = snap.StrokeZOrders != null && snap.StrokeZOrders.Count == snap.Strokes.Count;
                for (int i = 0; i < snap.Strokes.Count; i++)
                {
                    var clone = snap.Strokes[i].Clone();
                    if (needScale)
                    {
                        clone.PointTransform = Matrix3x2.Multiply(clone.PointTransform, scaleMat);
                    }
                    restoredStrokes.Add(clone);
                    _dryStrokeZOrders.Add(hasSavedZ ? snap.StrokeZOrders[i] : (i + 1));
                }
                _dryStrokeContainer.AddStrokes(restoredStrokes);
            }
            _dryStrokesVersion++;

            // 3. 恢复矢量标注
            _vectorAnnotations.Clear();
            if (snap.Annotations != null && snap.Annotations.Count > 0)
            {
                for (int i = 0; i < snap.Annotations.Count; i++)
                {
                    _vectorAnnotations.Add(snap.Annotations[i].Clone(preserveId: true));
                }
            }
            RecalculateNextLayerZOrder();

            // 4. 恢复 Ultra HDR 独立 SDR 层调节参数
            if (!EditorStateSnapshot.AreSdrLayerSettingsEqual(_document.SdrLayerSettings, snap.SdrLayerSettings))
            {
                _document.SdrLayerSettings = EditorStateSnapshot.CloneSdrLayerSettings(snap.SdrLayerSettings);
                InvalidateCachedSdrBase();
                SyncSdrLayerUiFromDocument();
            }

            _colorPickerLinearBuffer = null;
            _renderer.InvalidateDryCache();
            annotationOverlay.RefreshOverlayVisuals();
            RebuildCompositedDisplayAndRender();
            UpdateStatusText();
            UpdateUndoRedoButtonStates();
        }

        #endregion

        #region 取色工具交互与快捷键

        private void AttachKeyboardEvents()
        {
            this.PreviewKeyDown += MainPage_PreviewKeyDown;
            this.PreviewKeyUp += MainPage_PreviewKeyUp;
            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null)
                {
                    cw.KeyDown += CoreWindow_KeyDown;
                    cw.KeyUp += CoreWindow_KeyUp;
                }
            }
            catch { }

            if (_hotkeyFilter == null)
            {
                _hotkeyFilter = new HotkeyMessageFilter(this);
                System.Windows.Forms.Application.AddMessageFilter(_hotkeyFilter);
            }
        }

        private void DetachKeyboardEvents()
        {
            this.PreviewKeyDown -= MainPage_PreviewKeyDown;
            this.PreviewKeyUp -= MainPage_PreviewKeyUp;
            try
            {
                var cw = Window.Current?.CoreWindow;
                if (cw != null)
                {
                    cw.KeyDown -= CoreWindow_KeyDown;
                    cw.KeyUp -= CoreWindow_KeyUp;
                }
            }
            catch { }

            if (_hotkeyFilter != null)
            {
                System.Windows.Forms.Application.RemoveMessageFilter(_hotkeyFilter);
                _hotkeyFilter = null;
            }
        }

        private void MainPage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (HandleShortcutKey(e.Key, e.KeyStatus.WasKeyDown))
            {
                e.Handled = true;
            }
        }

        private void MainPage_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
        {
            HandleShortcutKeyUp(e.Key);
        }

        private void CoreWindow_KeyDown(CoreWindow sender, KeyEventArgs args)
        {
            if (HandleShortcutKey(args.VirtualKey, args.KeyStatus.WasKeyDown))
            {
                args.Handled = true;
            }
        }

        private void CoreWindow_KeyUp(CoreWindow sender, KeyEventArgs args)
        {
            HandleShortcutKeyUp(args.VirtualKey);
        }

        private void HandleShortcutKeyUp(VirtualKey key)
        {
            _shortcutDeduplicator.NotifyKeyUp(key);
        }

        private static bool IsControlModifierDown()
        {
            if ((System.Windows.Forms.Control.ModifierKeys & System.Windows.Forms.Keys.Control) == System.Windows.Forms.Keys.Control)
                return true;
            try
            {
                var cw = Window.Current?.CoreWindow;
                return cw != null && (cw.GetKeyState(VirtualKey.Control) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsShiftModifierDown()
        {
            if ((System.Windows.Forms.Control.ModifierKeys & System.Windows.Forms.Keys.Shift) == System.Windows.Forms.Keys.Shift)
                return true;
            try
            {
                var cw = Window.Current?.CoreWindow;
                return cw != null && (cw.GetKeyState(VirtualKey.Shift) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAltModifierDown()
        {
            if ((System.Windows.Forms.Control.ModifierKeys & System.Windows.Forms.Keys.Alt) == System.Windows.Forms.Keys.Alt)
                return true;
            try
            {
                var cw = Window.Current?.CoreWindow;
                return cw != null && (cw.GetKeyState(VirtualKey.Menu) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            }
            catch
            {
                return false;
            }
        }

        private bool IsTextInputFocused()
        {
            try
            {
                var focused = this.XamlRoot != null
                    ? FocusManager.GetFocusedElement(this.XamlRoot)
                    : FocusManager.GetFocusedElement();
                return focused is TextBox || focused is RichEditBox || focused is PasswordBox;
            }
            catch
            {
                return false;
            }
        }

        private bool HasOpenPopup()
        {
            try
            {
                IReadOnlyList<Popup> popups = null;
                if (this.XamlRoot != null)
                {
                    popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(this.XamlRoot);
                }
                else
                {
                    var w = Window.Current;
                    if (w != null)
                    {
                        popups = VisualTreeHelper.GetOpenPopups(w);
                    }
                }

                if (popups != null)
                {
                    for (int i = 0; i < popups.Count; i++)
                    {
                        if (!ReferenceEquals(popups[i], ColorPickerPopup))
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private bool HandleShortcutKey(VirtualKey key, bool wasKeyDown)
        {
            key = ShortcutKeyDeduplicator.NormalizeKey(key);
            bool ctrlDown = IsControlModifierDown();
            bool shiftDown = IsShiftModifierDown();

            // 使用 64 位单调时钟（Stopwatch）+ (key, ctrlDown, shiftDown) 维度防多层事件源重复触发
            bool isDuplicate = _shortcutDeduplicator.IsDuplicate(key, ctrlDown, shiftDown);

            // 全局撤销 / 还原与画布缩放快捷键（文字编辑态与输入框内不拦截，保留原生文本行为）
            if (_document != null && ctrlDown && !IsAltModifierDown() &&
                !annotationOverlay.IsEditingText && !IsTextInputFocused() && !HasOpenPopup())
            {
                if (key == VirtualKey.Z && !shiftDown)
                {
                    if (isDuplicate) return true;
                    _shortcutDeduplicator.RecordHandled(key, ctrlDown, shiftDown);
                    PerformUndo();
                    return true;
                }
                if ((key == VirtualKey.Z && shiftDown) || (key == VirtualKey.Y && !shiftDown))
                {
                    if (isDuplicate) return true;
                    _shortcutDeduplicator.RecordHandled(key, ctrlDown, shiftDown);
                    PerformRedo();
                    return true;
                }
                if (ZoomHelper.IsZoomInKey(key))
                {
                    if (isDuplicate) return true;
                    _shortcutDeduplicator.RecordHandled(key, ctrlDown, shiftDown);
                    ApplyKeyboardZoom(+1);
                    return true;
                }
                if (ZoomHelper.IsZoomOutKey(key))
                {
                    if (isDuplicate) return true;
                    _shortcutDeduplicator.RecordHandled(key, ctrlDown, shiftDown);
                    ApplyKeyboardZoom(-1);
                    return true;
                }
                if (ZoomHelper.IsZoomResetKey(key))
                {
                    if (isDuplicate || wasKeyDown) return true;
                    _shortcutDeduplicator.RecordHandled(key, ctrlDown, shiftDown);
                    ApplyKeyboardZoom(0);
                    return true;
                }
            }

            if (_isColorPickerMode && !HasOpenPopup())
            {
                if (key == VirtualKey.Tab && !ctrlDown && !IsAltModifierDown())
                {
                    if (isDuplicate || wasKeyDown) return true;
                    _shortcutDeduplicator.RecordHandled(key, ctrlDown);
                    var nextPeak = ColorPickerPreferences.CycleNextPeakMode();
                    if (_lastSampledPixel != null && _document != null)
                    {
                        _lastSampledPixel = ColorSampler.CreateSampleFromLinearPixel(
                            _lastSampledPixel.X,
                            _lastSampledPixel.Y,
                            _lastSampledPixel.LinearR,
                            _lastSampledPixel.LinearG,
                            _lastSampledPixel.LinearB,
                            _lastSampledPixel.Alpha,
                            _document.ColorInfo,
                            _displayState,
                            _document.PreviewSdrLayer,
                            nextPeak);
                        colorPickerOverlay.UpdatePeakModeSample(_lastSampledPixel, nextPeak);
                    }
                    if (_colorDetailWindow != null && !_colorDetailWindow.IsDisposed && _colorDetailWindow.Visible)
                    {
                        _colorDetailWindow.SetPeakMode(nextPeak);
                    }
                    return true;
                }
            }

            if (_isColorPickerMode && _lastSampledPixel != null && !HasOpenPopup())
            {
                if (key == VirtualKey.Shift)
                {
                    if (isDuplicate) return true;
                    if (!wasKeyDown)
                    {
                        _shortcutDeduplicator.RecordHandled(key, ctrlDown);
                        var nextFmt = ColorPickerPreferences.CycleNext();
                        colorPickerOverlay.UpdateFormatOnly(nextFmt);
                        return true;
                    }
                    return false;
                }

                if (key == VirtualKey.C)
                {
                    bool altDown = IsAltModifierDown();
                    if (!altDown)
                    {
                        if (isDuplicate) return true;
                        // 按住连发时不重复写入剪贴板
                        if (wasKeyDown) return true;

                        _shortcutDeduplicator.RecordHandled(key, ctrlDown);
                        if (ctrlDown)
                        {
                            string lumVal = _lastSampledPixel.FormatLuminanceValue();
                            ColorDetailWindow.TrySetClipboardText(lumVal);
                        }
                        else
                        {
                            string colorVal = _lastSampledPixel.FormatByMode(ColorPickerPreferences.CurrentFormat);
                            ColorDetailWindow.TrySetClipboardText(colorVal);
                        }
                        return true;
                    }
                }
            }

            if (_activeVectorTool.HasValue && !annotationOverlay.IsEditingText && !IsTextInputFocused() && !HasOpenPopup())
            {
                if (key == VirtualKey.Delete)
                {
                    if (isDuplicate) return true;
                    if (wasKeyDown) return false;
                    if (annotationOverlay.DeleteSelectedAnnotation())
                    {
                        _shortcutDeduplicator.RecordHandled(key, ctrlDown);
                        return true;
                    }
                    return false;
                }
                else if (key == VirtualKey.Escape)
                {
                    if (isDuplicate) return true;
                    if (wasKeyDown) return false;
                    _shortcutDeduplicator.RecordHandled(key, ctrlDown);
                    annotationOverlay.ClearSelection();
                    return true;
                }
            }

            return false;
        }

        private float[] EnsureColorPickerLinearBuffer()
        {
            if (_document == null) return null;
            if (_colorPickerLinearBuffer != null) return _colorPickerLinearBuffer;

            var strokes = _dryStrokeContainer.GetStrokes();
            double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
            double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;

            if (_document.PreviewSdrLayer)
            {
                _colorPickerLinearBuffer = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(
                    _document, strokes, inkW, inkH, _renderer.Device, _vectorAnnotations, _displayState, _dryStrokeZOrders);
            }
            else if (strokes.Count == 0 && _vectorAnnotations.Count == 0)
            {
                _colorPickerLinearBuffer = _document.WorkingLinearRgba;
            }
            else
            {
                _colorPickerLinearBuffer = ImageEditorPipeline.CompositeInkToLinearRgba(
                    _document, strokes, inkW, inkH, _displayState, _renderer.Device, _vectorAnnotations, _dryStrokeZOrders);
            }

            return _colorPickerLinearBuffer;
        }

        private void ColorPickerHitLayer_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (!_isColorPickerMode) return;
            SetCoreCursor(CoreCursorType.Cross);
        }

        private void ColorPickerHitLayer_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isColorPickerMode || _document == null) return;

            var pt = e.GetCurrentPoint(ColorPickerHitLayer);
            bool isLeftDown = pt.Properties.IsLeftButtonPressed;
            if (_isColorPickerDragging && !isLeftDown)
            {
                _isColorPickerDragging = false;
            }

            SetCoreCursor(CoreCursorType.Cross);

            var imgPos = pt.Position;
            double uiW = _currentLogicalWidth > 0 ? _currentLogicalWidth : ColorPickerHitLayer.ActualWidth;
            double uiH = _currentLogicalHeight > 0 ? _currentLogicalHeight : ColorPickerHitLayer.ActualHeight;
            if (uiW <= 0 || uiH <= 0) return;

            int px = Math.Max(0, Math.Min(_document.PixelWidth - 1, (int)Math.Floor(imgPos.X * (_document.PixelWidth / uiW))));
            int py = Math.Max(0, Math.Min(_document.PixelHeight - 1, (int)Math.Floor(imgPos.Y * (_document.PixelHeight / uiH))));

            float[] buf = EnsureColorPickerLinearBuffer();
            if (buf == null) return;

            var peakMode = ColorPickerPreferences.CurrentPeakMode;
            var sample = ColorSampler.SamplePixel(
                buf, _document.PixelWidth, _document.PixelHeight, px, py,
                _document.ColorInfo, _displayState, _document.PreviewSdrLayer, peakMode);
            var linearGrid = ColorSampler.BuildMagnifierWorkingLinearBuffer(
                buf, _document.PixelWidth, _document.PixelHeight, px, py,
                _document.ColorInfo, _displayState, _document.PreviewSdrLayer);

            _lastSampledPixel = sample;
            colorPickerOverlay.UpdateSample(
                sample, linearGrid, _document.ColorInfo, _displayState,
                ColorPickerPreferences.CurrentFormat, peakMode, _document.PreviewSdrLayer);
            if (!ColorPickerPopup.IsOpen)
            {
                ColorPickerPopup.IsOpen = true;
            }

            // 将原生 FlyoutPresenter Popup 定位到鼠标附近（基于 RootPageGrid 坐标系，首次弹出主动 Measure 防跳动）
            var hostPos = e.GetCurrentPoint(RootPageGrid).Position;
            double overlayW = ColorPickerFlyoutPresenter.ActualWidth;
            double overlayH = ColorPickerFlyoutPresenter.ActualHeight;
            if (overlayW < 10 || overlayH < 10)
            {
                ColorPickerFlyoutPresenter.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                overlayW = ColorPickerFlyoutPresenter.DesiredSize.Width > 10 ? ColorPickerFlyoutPresenter.DesiredSize.Width : 246;
                overlayH = ColorPickerFlyoutPresenter.DesiredSize.Height > 10 ? ColorPickerFlyoutPresenter.DesiredSize.Height : 364;
            }
            double hostW = RootPageGrid.ActualWidth;
            double hostH = RootPageGrid.ActualHeight;

            double left = hostPos.X + 22;
            double top = hostPos.Y + 22;
            if (left + overlayW + 8 > hostW) left = hostPos.X - overlayW - 22;
            if (top + overlayH + 8 > hostH) top = hostPos.Y - overlayH - 22;
            left = Math.Max(6, Math.Min(left, Math.Max(6, hostW - overlayW - 6)));
            top = Math.Max(6, Math.Min(top, Math.Max(6, hostH - overlayH - 6)));

            ColorPickerPopup.HorizontalOffset = left;
            ColorPickerPopup.VerticalOffset = top;

            // 若鼠标左键仍处于按下拖动状态，同步将最新颜色实时更新到颜色详细信息窗口（保持窗口位置稳定不跳动）
            if (_isColorPickerDragging && isLeftDown)
            {
                if (_colorDetailWindow != null && !_colorDetailWindow.IsDisposed && _colorDetailWindow.Visible)
                {
                    _colorDetailWindow.UpdateColor(sample, _document.ColorInfo, _displayState, peakMode, _document.PreviewSdrLayer);
                }
                else
                {
                    ShowColorDetailToolbox(sample);
                }
            }
        }

        private void ColorPickerHitLayer_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            // 按住左键拖拽采样期间若短暂移出画布边缘，不提前关闭 Flyout，留待松手后清理
            if (_isColorPickerDragging) return;
            ColorPickerPopup.IsOpen = false;
            _lastSampledPixel = null;
            SetCoreCursor(CoreCursorType.Arrow);
        }

        private void ColorPickerHitLayer_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_isColorPickerMode || _document == null) return;
            var pt = e.GetCurrentPoint(ColorPickerHitLayer);
            if (!pt.Properties.IsLeftButtonPressed) return;

            _isColorPickerDragging = true;
            ColorPickerHitLayer.CapturePointer(e.Pointer);

            // 若刚点击前尚未触发 Moved，立即现场采样
            if (_lastSampledPixel == null)
            {
                ColorPickerHitLayer_PointerMoved(sender, e);
            }

            if (_lastSampledPixel != null)
            {
                ShowColorDetailToolbox(_lastSampledPixel);
            }
            e.Handled = true;
        }

        private void ColorPickerHitLayer_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isColorPickerDragging) return;
            _isColorPickerDragging = false;
            try
            {
                ColorPickerHitLayer.ReleasePointerCapture(e.Pointer);
            }
            catch { }

            var pos = e.GetCurrentPoint(ColorPickerHitLayer).Position;
            double uiW = _currentLogicalWidth > 0 ? _currentLogicalWidth : ColorPickerHitLayer.ActualWidth;
            double uiH = _currentLogicalHeight > 0 ? _currentLogicalHeight : ColorPickerHitLayer.ActualHeight;
            bool inside = pos.X >= 0 && pos.X <= uiW && pos.Y >= 0 && pos.Y <= uiH;
            if (!inside)
            {
                ColorPickerPopup.IsOpen = false;
                _lastSampledPixel = null;
                SetCoreCursor(CoreCursorType.Arrow);
            }
            e.Handled = true;
        }

        private void ColorPickerHitLayer_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _isColorPickerDragging = false;
        }

        private void ShowColorDetailToolbox(SampledPixelInfo sample)
        {
            bool newlyCreated = false;

            if (_colorDetailWindow == null || _colorDetailWindow.IsDisposed)
            {
                _colorDetailWindow = new ColorDetailWindow(_renderer.Device);
                _colorDetailWindow.PeakModeChanged += (s, mode) =>
                {
                    if (_lastSampledPixel != null && _document != null)
                    {
                        _lastSampledPixel = ColorSampler.CreateSampleFromLinearPixel(
                            _lastSampledPixel.X,
                            _lastSampledPixel.Y,
                            _lastSampledPixel.LinearR,
                            _lastSampledPixel.LinearG,
                            _lastSampledPixel.LinearB,
                            _lastSampledPixel.Alpha,
                            _document.ColorInfo,
                            _displayState,
                            _document.PreviewSdrLayer,
                            mode);
                        colorPickerOverlay.UpdatePeakModeSample(_lastSampledPixel, mode);
                    }
                };
                newlyCreated = true;
            }

            _colorDetailWindow.UpdateColor(sample, _document.ColorInfo, _displayState, ColorPickerPreferences.CurrentPeakMode, _document.PreviewSdrLayer);

            if (newlyCreated || !_colorDetailWindow.Visible)
            {
                var cursorPos = System.Windows.Forms.Cursor.Position;
                _colorDetailWindow.PositionNearScreenPoint(cursorPos);
                _colorDetailWindow.ShowNoActivate(_coreWindowHost);
                // Show() 触发高 DPI AutoScale 后再次校准屏幕工作区位置，防止在 150%/200% DPI 屏幕边缘裁切
                _colorDetailWindow.PositionNearScreenPoint(cursorPos);
            }
            else
            {
                _colorDetailWindow.EnsureTopMostNoActivate();
            }
        }

        private static void SetCoreCursor(CoreCursorType type)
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

        #endregion

        #region 显示器与布局同步

        private void AttachDisplayEvents()
        {
            try
            {
                _displayInfo = DisplayInformation.GetForCurrentView();
                if (_displayInfo != null)
                {
                    _displayInfo.AdvancedColorInfoChanged += DisplayInfo_Changed;
                    _displayInfo.DpiChanged += DisplayInfo_Changed;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"订阅 DisplayInformation 事件失败: {ex.Message}");
            }
        }

        private void DetachDisplayEvents()
        {
            if (_displayInfo != null)
            {
                _displayInfo.AdvancedColorInfoChanged -= DisplayInfo_Changed;
                _displayInfo.DpiChanged -= DisplayInfo_Changed;
                _displayInfo = null;
            }
        }

        private void DisplayInfo_Changed(DisplayInformation sender, object args)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                RefreshDisplayStateAndRender();
                UpdateLayoutSizeFromDocument();
            });
        }

        private void DisplayCanvasPanel_CompositionScaleChanged(SwapChainPanel sender, object args)
        {
            RenderCurrentDocument();
        }

        private double GetEffectiveRasterizationScale()
        {
            if (this.XamlRoot != null && this.XamlRoot.RasterizationScale > 0)
                return this.XamlRoot.RasterizationScale;
            if (_displayState.RawPixelsPerViewPixel > 0)
                return _displayState.RawPixelsPerViewPixel;
            return 1.0;
        }

        private void RefreshDisplayStateAndRender()
        {
            _displayState = DisplayColorState.FromCurrentView();
            DisplayStatusText.Text = _displayState.ToDisplayString();
            if (_document != null && _document.ColorInfo.IsHdr)
            {
                SyncSdrLayerUiFromDocument();
                if (_document.PreviewSdrLayer)
                {
                    InvalidateCachedSdrBase(invalidateOriginalTexture: false);
                }
            }
            RebuildCompositedDisplayAndRender();
        }

        private void UpdateLayoutSizeFromDocument()
        {
            if (_document == null) return;
            double scaleFactor = GetEffectiveRasterizationScale();
            double logicalW = Math.Max(1.0, _document.PixelWidth / scaleFactor);
            double logicalH = Math.Max(1.0, _document.PixelHeight / scaleFactor);

            double oldW = _currentLogicalWidth;
            double oldH = _currentLogicalHeight;
            _currentLogicalWidth = logicalW;
            _currentLogicalHeight = logicalH;

            // 同步所有画布叠加层逻辑尺寸，确保滚动范围和坐标 100% 一致
            ImageGrid.Width = logicalW;
            ImageGrid.Height = logicalH;
            DisplayCanvasPanel.Width = logicalW;
            DisplayCanvasPanel.Height = logicalH;
            inkCanvas.Width = logicalW;
            inkCanvas.Height = logicalH;
            annotationOverlay.Width = logicalW;
            annotationOverlay.Height = logicalH;
            ColorPickerHitLayer.Width = logicalW;
            ColorPickerHitLayer.Height = logicalH;
            cropControl.Width = logicalW;
            cropControl.Height = logicalH;

            annotationOverlay.ConfigureCanvas(logicalW, logicalH, _document.PixelWidth, _document.PixelHeight);

            if (oldW > 0 && oldH > 0 && (Math.Abs(logicalW - oldW) > 0.5 || Math.Abs(logicalH - oldH) > 0.5))
            {
                var strokes = _dryStrokeContainer.GetStrokes();
                if (strokes.Count > 0)
                {
                    var scaleMat = Matrix3x2.CreateScale((float)(logicalW / oldW), (float)(logicalH / oldH));
                    foreach (var stroke in strokes)
                    {
                        stroke.PointTransform = Matrix3x2.Multiply(stroke.PointTransform, scaleMat);
                    }
                    _dryStrokesVersion++;
                    RebuildCompositedDisplayAndRender();
                    return;
                }
            }

            RenderCurrentDocument();
        }

        private void RenderCurrentDocument(bool syncVBlank = true)
        {
            if (_document == null) return;
            double w = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
            double h = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
            if (w <= 0 || h <= 0) return;

            try
            {
                _renderer.RenderToPanel(DisplayCanvasPanel, _document, _displayState, w, h, syncVBlank);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Win2D 渲染失败: {ex.Message}");
            }
        }

        private void UpdateStatusText()
        {
            if (_document == null)
            {
                ImageStatusText.Text = "未打开图像（支持 JXR / PNG / Ultra HDR PNG / JPEG / Ultra HDR JPEG / JXL）";
                return;
            }

            string fmt = ImageCodecService.GetFormatDisplayName(_document.OriginalFormat);
            string colorDesc = _document.ColorInfo.DisplaySummary;
            string extra = _document.ColorInfo.IsHdr
                ? $" | 峰值约 {_document.ColorInfo.EstimatedMaxLuminanceNits:F0} nits"
                : string.Empty;
            string sdrTag = _document.PreviewSdrLayer ? " | [预览 SDR 层]" : string.Empty;
            ImageStatusText.Text = $"{fmt} | {_document.PixelWidth}×{_document.PixelHeight} | {colorDesc}{extra}{sdrTag}";
        }

        #endregion

        #region 打开与保存

        private async void OpenButton_Click(object sender, RoutedEventArgs e)
        {
            await OpenImageAsync();
        }

        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            await SaveImageAsync();
        }

        private async Task OpenImageAsync()
        {
            try
            {
                var picker = new FileOpenPicker();
                ((IInitializeWithWindow)(object)picker).Initialize(_coreWindowHost.Handle);

                picker.ViewMode = PickerViewMode.Thumbnail;
                picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
                picker.FileTypeFilter.Add(".jxr");
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".jxl");

                StorageFile file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    var doc = await ImageCodecService.LoadFromFileAsync(file, _renderer.Device);
                    SetActiveDocument(doc);
                }
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("打开图像失败", ex.Message);
            }
        }

        public async Task OpenImageFromPathAsync(string path)
        {
            try
            {
                var doc = await ImageCodecService.LoadFromPathAsync(path, _renderer.Device);
                SetActiveDocument(doc);
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("打开图像失败", ex.Message);
            }
        }

        private void SetActiveDocument(LoadedImageDocument doc)
        {
            StopLiveHighlighterRendering();
            StopCompositedRenderFrame();
            _pendingDryHighlighterStroke = null;
            _liveHighlighterRulerEdge = 0;
            _liveHighlighterProtractorLocked = false;
            _renderer.ClearLiveInkOverlay();
            InvalidateCachedSdrBase(invalidateOriginalTexture: true);
            _colorPickerLinearBuffer = null;
            _lastSampledPixel = null;
            _isColorPickerDragging = false;

            var old = _document;
            _document = doc;
            old?.Dispose();

            _dryStrokeContainer.Clear();
            _dryStrokeZOrders.Clear();
            _nextLayerZOrder = 1;
            _dryStrokesVersion++;
            _renderer.InvalidateDryCache();
            _vectorAnnotations.Clear();
            _editingAnnotationId = null;
            _eraserDidModifyDuringStroke = false;
            _deferredUndoTimer?.Stop();
            _deferredUndoActionName = null;
            _currentPixelSnapshot = null;
            annotationOverlay.ResetAllState();

            _currentLogicalWidth = 0;
            _currentLogicalHeight = 0;

            _displayState = DisplayColorState.FromCurrentView();
            DisplayStatusText.Text = _displayState.ToDisplayString();

            SyncSdrLayerUiFromDocument();
            UpdateLayoutSizeFromDocument();
            UpdateStatusText();

            ClearPendingZoomTarget();
            MainScrollViewer.ChangeView(0, 0, 1.0f, true);

            SaveButton.IsEnabled = true;
            MainInkToolbar.IsEnabled = true;
            SetExternalToolButtonsEnabled(true);
            _undoHistory.Reset(CaptureCurrentSnapshot("打开图像"));
            UpdateUndoRedoButtonStates();
            EnableHandMode();
        }

        private async Task SaveImageAsync()
        {
            if (_document == null) return;

            try
            {
                // 确保正在编辑的文字先提交入矢量列表
                annotationOverlay.CommitTextEditing();

                var options = ImageCodecService.BuildSaveFormatOptions(_document.OriginalFormat, _document.ColorInfo.IsHdr);
                string suggestedBase = !string.IsNullOrEmpty(_document.SourceFilePath)
                    ? Path.GetFileNameWithoutExtension(_document.SourceFilePath) + "_edited"
                    : "EditedImage";

                string initialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!string.IsNullOrEmpty(_document.SourceFilePath))
                {
                    string srcDir = Path.GetDirectoryName(_document.SourceFilePath);
                    if (!string.IsNullOrEmpty(srcDir) && Directory.Exists(srcDir))
                    {
                        initialDir = srcDir;
                    }
                }

                string savePath;
                int filterIndex;
                using (var dialog = new System.Windows.Forms.SaveFileDialog())
                {
                    dialog.Title = "保存图像";
                    dialog.Filter = ImageCodecService.BuildSaveDialogFilter(options);
                    dialog.FilterIndex = 1;
                    dialog.AddExtension = true;
                    dialog.OverwritePrompt = true;
                    dialog.FileName = suggestedBase;
                    dialog.InitialDirectory = initialDir;

                    if (dialog.ShowDialog(_coreWindowHost) != System.Windows.Forms.DialogResult.OK)
                        return;

                    savePath = dialog.FileName;
                    filterIndex = dialog.FilterIndex;
                }

                ImageFileFormat targetFormat = ImageCodecService.ResolveSelectedSaveFormat(
                    options, filterIndex, savePath, _document.OriginalFormat);

                var strokes = _dryStrokeContainer.GetStrokes();
                double inkW = _currentLogicalWidth > 0 ? _currentLogicalWidth : inkCanvas.Width;
                double inkH = _currentLogicalHeight > 0 ? _currentLogicalHeight : inkCanvas.Height;
                float[] composited = ImageEditorPipeline.CompositeInkToLinearRgba(
                    _document,
                    strokes,
                    inkW,
                    inkH,
                    _displayState,
                    _renderer.Device,
                    _vectorAnnotations,
                    _dryStrokeZOrders);

                float[] explicitSdrBase = null;
                if (targetFormat == ImageFileFormat.UltraHdrJpeg ||
                    (targetFormat == ImageFileFormat.Jpeg && _document.ColorInfo.IsHdr) ||
                    targetFormat == ImageFileFormat.UltraHdrPng)
                {
                    explicitSdrBase = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(
                        _document,
                        strokes,
                        inkW,
                        inkH,
                        _renderer.Device,
                        _vectorAnnotations,
                        _displayState,
                        _dryStrokeZOrders);
                }

                await ImageCodecService.SaveToPathAsync(
                    savePath,
                    composited,
                    _document.PixelWidth,
                    _document.PixelHeight,
                    _document.ColorInfo,
                    targetFormat,
                    _document.DpiX,
                    _document.DpiY,
                    _document.ExifBytes,
                    _renderer.Device,
                    jxlLossless: true,
                    explicitSdrBaseLinearRgba: explicitSdrBase);

                ImageStatusText.Text = $"已保存: {Path.GetFileName(savePath)} ({ImageCodecService.GetFormatDisplayName(targetFormat)} | {_document.ColorInfo.DisplaySummary})";
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("保存图像失败", ex.Message);
            }
        }

        private async Task ShowErrorDialogAsync(string title, string message)
        {
            System.Diagnostics.Debug.WriteLine($"{title}: {message}");
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = message,
                    CloseButtonText = "确定",
                    XamlRoot = this.XamlRoot
                };
                await dialog.ShowAsync();
            }
            catch
            {
            }
        }

        #endregion

        #region 裁剪与工具切换

        private void DeactivateAllCustomModes()
        {
            if (cropControl.Visibility == Visibility.Visible)
            {
                cropControl.Cancel();
            }

            annotationOverlay.CommitTextEditing();
            annotationOverlay.SetActiveTool(null);
            _activeVectorTool = null;

            _isColorPickerMode = false;
            _isColorPickerDragging = false;
            ColorPickerHitLayer.Visibility = Visibility.Collapsed;
            ColorPickerPopup.IsOpen = false;
            _colorPickerLinearBuffer = null;
            _lastSampledPixel = null;
            _isColorPickerDragging = false;
            _shortcutDeduplicator.Reset();

            _isHandMode = false;
            _isEraserMode = false;
            _isCurrentToolHighlighter = false;
            _isCurrentToolPencil = false;
            _isDrawingLiveHighlighter = false;
            _liveHighlighterDirty = false;
            StopLiveHighlighterRendering();
            StopCompositedRenderFrame();
            _pendingDryHighlighterStroke = null;
            _liveHighlighterRulerEdge = 0;
            _liveHighlighterProtractorLocked = false;
            _renderer.ClearLiveInkOverlay();
            _liveHighlighterPoints.Clear();
            _lastErasePoint = null;
            if (_eraserDidModifyDuringStroke)
            {
                _eraserDidModifyDuringStroke = false;
                PushUndoSnapshot("擦除");
            }
            inkCanvas.InkPresenter.IsInputEnabled = false;

            SetCoreCursor(CoreCursorType.Arrow);
        }

        private void ActivateCropModeCore()
        {
            if (_document == null) return;

            DeactivateAllCustomModes();

            double w = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
            double h = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
            cropControl.Visibility = Visibility.Visible;
            cropControl.Initialize(w, h);
        }

        private void CropControl_SelectionChanged(object sender, bool hasSelection)
        {
            CropButtonPanel.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CropControl_CropCancelled(object sender, EventArgs e)
        {
            cropControl.Visibility = Visibility.Collapsed;
            CropButtonPanel.Visibility = Visibility.Collapsed;
            EnableHandMode();
        }

        private void CropControl_CropConfirmed(object sender, Windows.Foundation.Rect uiCropRect)
        {
            try
            {
                cropControl.Visibility = Visibility.Collapsed;
                CropButtonPanel.Visibility = Visibility.Collapsed;
                EnableHandMode();

                if (_document == null) return;

                double uiW = _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width;
                double uiH = _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height;
                if (uiW <= 0 || uiH <= 0) return;

                double scaleX = _document.PixelWidth / uiW;
                double scaleY = _document.PixelHeight / uiH;
                var pixelRect = new Windows.Foundation.Rect(
                    Math.Round(uiCropRect.X * scaleX),
                    Math.Round(uiCropRect.Y * scaleY),
                    Math.Round(uiCropRect.Width * scaleX),
                    Math.Round(uiCropRect.Height * scaleY));

                InvalidateCachedSdrBase(invalidateOriginalTexture: true);
                ImageEditorPipeline.Crop(_document, pixelRect, _renderer.Device);

                double newLogicalW = _document.PixelWidth / scaleX;
                double newLogicalH = _document.PixelHeight / scaleY;
                double translateX = -pixelRect.X / scaleX;
                double translateY = -pixelRect.Y / scaleY;

                var strokes = _dryStrokeContainer.GetStrokes();
                if (strokes.Count > 0)
                {
                    var translation = Matrix3x2.CreateTranslation((float)translateX, (float)translateY);
                    foreach (var stroke in strokes)
                    {
                        stroke.PointTransform = Matrix3x2.Multiply(stroke.PointTransform, translation);
                    }
                    _dryStrokesVersion++;
                }

                // 同步平移所有矢量标注，并移除完全落在裁切区域外的标注
                for (int i = _vectorAnnotations.Count - 1; i >= 0; i--)
                {
                    _vectorAnnotations[i].Translate(-pixelRect.X, -pixelRect.Y);
                    if (!_vectorAnnotations[i].IntersectsImageBounds(_document.PixelWidth, _document.PixelHeight))
                    {
                        _vectorAnnotations.RemoveAt(i);
                    }
                }

                _currentLogicalWidth = newLogicalW;
                _currentLogicalHeight = newLogicalH;
                ImageGrid.Width = newLogicalW;
                ImageGrid.Height = newLogicalH;
                DisplayCanvasPanel.Width = newLogicalW;
                DisplayCanvasPanel.Height = newLogicalH;
                inkCanvas.Width = newLogicalW;
                inkCanvas.Height = newLogicalH;
                annotationOverlay.Width = newLogicalW;
                annotationOverlay.Height = newLogicalH;
                ColorPickerHitLayer.Width = newLogicalW;
                ColorPickerHitLayer.Height = newLogicalH;
                cropControl.Width = newLogicalW;
                cropControl.Height = newLogicalH;

                annotationOverlay.ConfigureCanvas(newLogicalW, newLogicalH, _document.PixelWidth, _document.PixelHeight);

                _currentPixelSnapshot = null;
                RebuildCompositedDisplayAndRender();
                UpdateStatusText();
                PushUndoSnapshot("裁剪图像");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Crop Error: {ex.Message}");
            }
        }

        private void ConfirmCrop_Click(object sender, RoutedEventArgs e)
        {
            cropControl.Confirm();
        }

        private void CancelCrop_Click(object sender, RoutedEventArgs e)
        {
            cropControl.Cancel();
            EnableHandMode();
        }

        private void ActivateHandModeCore()
        {
            DeactivateAllCustomModes();
            _isHandMode = true;
        }

        private void SetExternalToolButtonsEnabled(bool isEnabled)
        {
            HandToolButton.IsEnabled = isEnabled;
            TextToolButton.IsEnabled = isEnabled;
            RectToolButton.IsEnabled = isEnabled;
            EllipseToolButton.IsEnabled = isEnabled;
            ArrowToolButton.IsEnabled = isEnabled;
            ColorPickerButton.IsEnabled = isEnabled;
            CropButton.IsEnabled = isEnabled;
        }

        private void SetActiveExternalToolButton(ToggleButton activeBtn)
        {
            HandToolButton.IsChecked = ReferenceEquals(activeBtn, HandToolButton);
            TextToolButton.IsChecked = ReferenceEquals(activeBtn, TextToolButton);
            RectToolButton.IsChecked = ReferenceEquals(activeBtn, RectToolButton);
            EllipseToolButton.IsChecked = ReferenceEquals(activeBtn, EllipseToolButton);
            ArrowToolButton.IsChecked = ReferenceEquals(activeBtn, ArrowToolButton);
            ColorPickerButton.IsChecked = ReferenceEquals(activeBtn, ColorPickerButton);
            CropButton.IsChecked = ReferenceEquals(activeBtn, CropButton);
        }

        private void EnableHandMode()
        {
            if (_isApplyingActiveTool) return;
            _isApplyingActiveTool = true;
            try
            {
                SetActiveExternalToolButton(HandToolButton);
                if (!ReferenceEquals(MainInkToolbar.ActiveTool, ExternalToolPlaceholderButton))
                {
                    MainInkToolbar.ActiveTool = ExternalToolPlaceholderButton;
                }
                ActivateHandModeCore();
            }
            finally
            {
                _isApplyingActiveTool = false;
            }
        }

        private void ExternalToolButton_Click(object sender, RoutedEventArgs e)
        {
            if (_document == null)
            {
                SetActiveExternalToolButton(null);
                return;
            }

            if (!(sender is ToggleButton btn))
                return;

            if (ReferenceEquals(btn, HandToolButton))
            {
                SetActiveExternalToolButton(HandToolButton);
                if (_isHandMode) return;

                _isApplyingActiveTool = true;
                try
                {
                    if (!ReferenceEquals(MainInkToolbar.ActiveTool, ExternalToolPlaceholderButton))
                    {
                        MainInkToolbar.ActiveTool = ExternalToolPlaceholderButton;
                    }
                    ActivateHandModeCore();
                }
                finally
                {
                    _isApplyingActiveTool = false;
                }
                return;
            }

            if (btn.Tag is string tag && Enum.TryParse(tag, out AnnotationKind kind))
            {
                bool alreadyActive = (_activeVectorTool == kind);
                SetActiveExternalToolButton(btn);
                if (alreadyActive)
                {
                    SyncToolSettingsUi(kind);
                    FlyoutBase.ShowAttachedFlyout(btn);
                    return;
                }

                _isApplyingActiveTool = true;
                try
                {
                    if (!ReferenceEquals(MainInkToolbar.ActiveTool, ExternalToolPlaceholderButton))
                    {
                        MainInkToolbar.ActiveTool = ExternalToolPlaceholderButton;
                    }
                    ActivateVectorToolModeCore(kind);
                }
                finally
                {
                    _isApplyingActiveTool = false;
                }
                return;
            }

            if (ReferenceEquals(btn, ColorPickerButton))
            {
                SetActiveExternalToolButton(ColorPickerButton);
                if (_isColorPickerMode) return;

                _isApplyingActiveTool = true;
                try
                {
                    if (!ReferenceEquals(MainInkToolbar.ActiveTool, ExternalToolPlaceholderButton))
                    {
                        MainInkToolbar.ActiveTool = ExternalToolPlaceholderButton;
                    }
                    ActivateColorPickerModeCore();
                }
                finally
                {
                    _isApplyingActiveTool = false;
                }
            }
            else if (ReferenceEquals(btn, CropButton))
            {
                SetActiveExternalToolButton(CropButton);
                if (cropControl.Visibility == Visibility.Visible) return;

                _isApplyingActiveTool = true;
                try
                {
                    if (!ReferenceEquals(MainInkToolbar.ActiveTool, ExternalToolPlaceholderButton))
                    {
                        MainInkToolbar.ActiveTool = ExternalToolPlaceholderButton;
                    }
                    ActivateCropModeCore();
                }
                finally
                {
                    _isApplyingActiveTool = false;
                }
            }
        }

        private void ActivateColorPickerModeCore()
        {
            if (_document == null) return;
            DeactivateAllCustomModes();
            _isColorPickerMode = true;
            ColorPickerHitLayer.Visibility = Visibility.Visible;
            // 预热采样缓冲，移动鼠标零卡顿
            EnsureColorPickerLinearBuffer();
        }

        private void ActivateVectorToolModeCore(AnnotationKind kind)
        {
            if (_document == null) return;
            DeactivateAllCustomModes();
            _activeVectorTool = kind;

            annotationOverlay.ConfigureCanvas(
                _currentLogicalWidth > 0 ? _currentLogicalWidth : DisplayCanvasPanel.Width,
                _currentLogicalHeight > 0 ? _currentLogicalHeight : DisplayCanvasPanel.Height,
                _document.PixelWidth,
                _document.PixelHeight);
            annotationOverlay.SetZoomFactor(MainScrollViewer.ZoomFactor);
            annotationOverlay.SetActiveTool(kind);
            SyncActiveToolSettingsUi();
        }

        private void EnableInkMode()
        {
            DeactivateAllCustomModes();
            inkCanvas.InkPresenter.IsInputEnabled = true;

            if (MainInkToolbar.ActiveTool is InkToolbarEraserButton)
            {
                _isEraserMode = true;
                _isCurrentToolHighlighter = false;
                _isCurrentToolPencil = false;
                inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.None;
            }
            else if (MainInkToolbar.ActiveTool is InkToolbarHighlighterButton)
            {
                _isEraserMode = false;
                _isCurrentToolHighlighter = true;
                _isCurrentToolPencil = false;
                inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.Inking;
                SyncWetInkAttributesForHdr();
            }
            else if (MainInkToolbar.ActiveTool is InkToolbarPencilButton)
            {
                _isEraserMode = false;
                _isCurrentToolHighlighter = false;
                _isCurrentToolPencil = true;
                inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.Inking;
                SyncWetInkAttributesForHdr();
            }
            else
            {
                _isEraserMode = false;
                _isCurrentToolHighlighter = false;
                _isCurrentToolPencil = false;
                inkCanvas.InkPresenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.Inking;
            }
        }

        private void ApplyActiveToolFromToolbar(InkToolbarToolButton activeTool)
        {
            if (_isApplyingActiveTool || activeTool == null) return;
            if (ReferenceEquals(activeTool, ExternalToolPlaceholderButton)) return;
            _isApplyingActiveTool = true;
            try
            {
                SetActiveExternalToolButton(null);
                EnableInkMode();
            }
            finally
            {
                _isApplyingActiveTool = false;
            }
        }

        private void InkToolbar_ActiveToolChanged(InkToolbar sender, object args)
        {
            ApplyActiveToolFromToolbar(sender.ActiveTool);
        }

        #endregion

        #region 抓手拖拽与惯性滚动

        private void ApplyKeyboardZoom(int direction)
        {
            if (_document == null || MainScrollViewer == null) return;

            StopInertia();

            float curZoom = MainScrollViewer.ZoomFactor;
            float minZoom = MainScrollViewer.MinZoomFactor;
            float maxZoom = MainScrollViewer.MaxZoomFactor;
            double contentW = _currentLogicalWidth > 0 ? _currentLogicalWidth : ImageGrid.ActualWidth;
            double contentH = _currentLogicalHeight > 0 ? _currentLogicalHeight : ImageGrid.ActualHeight;
            double vpW = MainScrollViewer.ViewportWidth;
            double vpH = MainScrollViewer.ViewportHeight;

            long nowMs = _zoomClock.ElapsedMilliseconds;
            bool isChaining = _pendingZoomTarget.HasValue &&
                              (nowMs - _pendingZoomTimestampMs) < 600 &&
                              Math.Abs(curZoom - _pendingZoomTarget.Value) > 0.001f;

            float baseZoom = isChaining ? _pendingZoomTarget.Value : curZoom;
            float targetZoom = ZoomHelper.ComputeNextZoomFactor(baseZoom, direction, minZoom, maxZoom);

            if (!isChaining)
            {
                ZoomHelper.ComputeViewportContentCenter(
                    contentW, contentH, vpW, vpH,
                    MainScrollViewer.HorizontalOffset, MainScrollViewer.VerticalOffset,
                    curZoom,
                    out _pendingZoomCenterX, out _pendingZoomCenterY);
            }

            ZoomHelper.ComputeOffsetsForContentCenter(
                contentW, contentH, vpW, vpH,
                _pendingZoomCenterX, _pendingZoomCenterY,
                targetZoom,
                out double targetOffX, out double targetOffY);

            _pendingZoomTarget = targetZoom;
            _pendingZoomTimestampMs = nowMs;

            // 使用 UWP ScrollViewer 原生动画缩放（与鼠标 Ctrl+滚轮动画一致）
            MainScrollViewer.ChangeView(targetOffX, targetOffY, targetZoom, disableAnimation: false);
        }

        private void MainScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (!e.IsIntermediate)
            {
                ClearPendingZoomTarget();
            }
            annotationOverlay.SetZoomFactor(MainScrollViewer.ZoomFactor);
        }

        private void MainScrollViewer_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            ClearPendingZoomTarget();
            if (_isHandMode)
            {
                StopInertia();

                _lastDragPoint = e.GetCurrentPoint(MainScrollViewer).Position;
                _velocity = Vector2.Zero;
                _lastMoveTime = DateTime.Now;

                (sender as UIElement).CapturePointer(e.Pointer);
                e.Handled = true;
            }
        }

        private void MainScrollViewer_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_isHandMode && _lastDragPoint.HasValue)
            {
                var currentPoint = e.GetCurrentPoint(MainScrollViewer).Position;
                var currentTime = DateTime.Now;

                double deltaX = currentPoint.X - _lastDragPoint.Value.X;
                double deltaY = currentPoint.Y - _lastDragPoint.Value.Y;

                double dt = (currentTime - _lastMoveTime).TotalMilliseconds;
                if (dt > 0)
                {
                    _velocity = new Vector2((float)(deltaX / dt), (float)(deltaY / dt));
                }

                MainScrollViewer.ChangeView(MainScrollViewer.HorizontalOffset - deltaX, MainScrollViewer.VerticalOffset - deltaY, null, true);

                _lastDragPoint = currentPoint;
                _lastMoveTime = currentTime;
                e.Handled = true;
            }
        }

        private void MainScrollViewer_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isHandMode)
            {
                _lastDragPoint = null;
                (sender as UIElement).ReleasePointerCapture(e.Pointer);
                e.Handled = true;

                if ((DateTime.Now - _lastMoveTime).TotalMilliseconds > 50)
                {
                    _velocity = Vector2.Zero;
                }

                if (_velocity.LengthSquared() > VelocityThreshold * VelocityThreshold)
                {
                    StartInertia();
                }
            }
        }

        private void StartInertia()
        {
            if (!_isInertiaRendering)
            {
                CompositionTarget.Rendering += OnCompositionTargetRendering;
                _isInertiaRendering = true;
            }
        }

        private void StopInertia()
        {
            if (_isInertiaRendering)
            {
                CompositionTarget.Rendering -= OnCompositionTargetRendering;
                _isInertiaRendering = false;
            }
        }

        private void OnCompositionTargetRendering(object sender, object e)
        {
            double dt = 16.6;
            double dX = _velocity.X * dt;
            double dY = _velocity.Y * dt;

            MainScrollViewer.ChangeView(MainScrollViewer.HorizontalOffset - dX, MainScrollViewer.VerticalOffset - dY, null, true);

            _velocity *= (float)Friction;
            if (_velocity.LengthSquared() < 0.001)
            {
                StopInertia();
            }
        }

        #endregion
    }
}

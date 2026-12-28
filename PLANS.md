# MicroWinUIScreenshots HDR/SDR 色彩管理与多格式自绘编辑改造计划

## 项目目标
1. 将图像预览从原生 `Image` 控件改造为 **Win2D (`CanvasSwapChainPanel`) 自绘渲染**，解析图片元数据并使用正确的色彩空间/色彩配置文件进行渲染、编辑与保存。
2. 支持 **HDR / SDR** 渲染与保真保存：HDR 图片保存后仍为 HDR，保持色彩空间/色彩配置文件不变，且色彩与亮度准确。
3. 支持以下格式的读写、编辑与保存：
   - **JXR**（SDR / 广色域 ICC / HDR FP16 scRGB）
   - **PNG**（SDR / 广色域 ICC / HDR 16-bit `cICP` PQ & HLG + `mDCV` + `cLLI`）
   - **JPEG & Ultra HDR JPEG**（SDR / 广色域 ICC / ISO 21496-1 & XMP `hdrgm` GainMap）
   - **JXL**（SDR / 广色域 ICC / HDR PQ & HLG & Linear float，基于 `libjxl` 原生库）
4. 通过独立的自动化测试工程 `MicroWinUI.SelfTest` 进行定量往返测试、跨格式转换测试、Win2D 离线渲染管线测试与 `ffmpeg`/`ffprobe` 第三方交叉验证。

## 阶段与进度

- [x] **阶段一**：创建 `PLANS.md`，引入并核实 `PhotoSauce.NativeCodecs.Libjxl` (`0.11.1-preview2`) 原生 `jxl.dll`（仅依赖 `KERNEL32.dll`，导出完整 105 个 libjxl C API），更新 `App.manifest` 注册全部新增 Win2D `activatableClass`
- [x] **阶段二**：实现核心色彩数学与元数据基础设施（`Imaging/ImageModels.cs`、`Imaging/ColorMath.cs`、`Imaging/IccProfileParser.cs`）
- [x] **阶段三**：实现多格式编解码器（`PngMetadataCodec.cs`、`JxrMetadataCodec.cs`、`UltraHdrJpegCodec.cs`、`LibJxlNative.cs`、`JxlCodec.cs`、`ImageCodecService.cs`）
- [x] **阶段四**：实现 Win2D 自绘渲染与编辑合成管线（`DisplayColorState.cs`、`Win2DImageRenderer.cs`、`ImageEditorPipeline.cs`）
- [x] **阶段五**：集成到 UI（`MainPage.xaml`、`MainPage.xaml.cs`、`Program.cs`），替换为 `CanvasSwapChainPanel` 自绘预览，新增底部色彩/显示状态栏、错误弹窗、HDR/SDR 显示器变化监听与命令行路径打开支持
- [x] **阶段六**：建立并运行 `MicroWinUI.SelfTest` 全面自动化测试（**9 / 9 全部通过**）与 `ffmpeg`/`ffprobe` 双向交叉验证
- [x] **阶段七**：`Debug|x64` / `Release|x64` 全量构建通过（0 错误），并完成 4 种 HDR 格式的真机 UI 启动冒烟验证

## 约束与环境记录
- `.NET Framework 4.8` (`net48`, `x64`, `win10-x64`) + `Mile.Xaml` (XAML Island)
- 禁用 WinUI 3 / Windows App SDK，使用 UWP API 与 Win2D (`Microsoft.Graphics.Canvas`)
- 构建命令：VS 18 Enterprise MSBuild（`C:\Program Files\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin\amd64\MSBuild.exe`）
- 输出原生 DLL：`Microsoft.Graphics.Canvas.dll`、`jxl.dll`、`msvcp140_app.dll`、`vcruntime140_app.dll`、`vcruntime140_1_app.dll`

## 测试发现并修复的关键 Bug
1. **Win2D `WhiteLevelAdjustmentEffect` 缩放方向问题**：实测 Win2D 1.28 在当前系统按 `InputWhiteLevel / OutputWhiteLevel` 计算缩放，传入 `(80, 200)` 输出 `0.399902`（暗 6.25 倍）。已改为 `ColorMatrixEffect` 显式乘以 `outputWhiteNits / inputWhiteNits`，SDR 白点在 200 nits HDR 屏准确渲染为 `2.500`。
2. **`libjxl` Codestream Level 限制**：对 16-bit 整数强制设置 `level 5` 会触发 `JxlEncoderSetBasicInfo` 错误码 `129` (`JXL_ENC_ERR_API_USAGE`)。已改为浮点或 `>12-bit` 时设置 `level 10`。
3. **浮点 JXL 无损与输入类型兼容性**：`libjxl` 不支持对浮点样本调用 `JxlEncoderSetFrameLossless(1)`，且 `FP16` 需要直接传入 `JxlDataType.Float16`。已修正为对 `exponentBits == 5 && bitsPerSample == 16` 打包为 `Float16`，浮点无损请求自动转为近无损 (`distance = 0.01f`)。
4. **自定义 ICC 有损 JXL 色彩配置丢失**：`uses_original_profile = 0` + `JxlEncoderSetICCProfile` 在当前无 CMS 构建的 `libjxl` 中会把 Display P3 ICC 静默退化为 sRGB。已改为 `useIccProfile` 场景始终保持 `uses_original_profile = 1`，有损 `distance = 0.5f` 模式亦完整保留 Display P3 ICC 且广色域色彩准确。
5. **跨格式 Ultra HDR → HDR JXR 误注入 SDR ICC**：Ultra HDR 的 Display P3 主图 ICC 属于 SDR ICC，原先逻辑会在保存到 HDR FP16 JXR 时被注入导致重载误判为 SDR。已改为仅在源 ICC 为 `IsLikelyHdr` 且无 `GainMap` 时才保留至 HDR JXR，否则输出标准 scRGB Linear HDR JXR。

## 二次回归修复记录（画布越界/错位、荧光笔保存丢失与 HDR 白框过曝）
1. **右下角超出画布无法滚动 & InkCanvas 坐标/大小对不上**：
   - 根因：`Win2DImageRenderer.RenderToPanel` 中 `scaleX = logicalWidth * compScaleX / targetPxW` 错误多乘了 `CompositionScaleX`，而 DXGI `SwapChainPanel` 已自动叠加 `CompositionScale`（DPI × ZoomFactor）。
   - 修复：新增 `ComputeSwapChainTransform(logicalW, logicalH, targetPxW, targetPxH)` 仅做 `logical / targetPx` 映射；`ImageGrid`、`DisplayCanvasPanel`、`inkCanvas`、`cropControl` 统一 `HorizontalAlignment="Left" VerticalAlignment="Top"` 且同步尺寸；打开新图重置 `ScrollViewer` 视图。
2. **荧光笔保存后消失**：
   - 根因：`ImageEditorPipeline.CompositeInkToLinearRgba` 直接在透明 `CanvasRenderTarget` 上调用 `ds.DrawInk(strokes)`，Direct2D 对 `DrawAsHighlighter = true` 执行 Multiply × 透明 `(0,0,0,0)` 导致全透明丢失。
   - 修复：按原始绘制顺序分批，荧光笔克隆后改为不透明纯色 (`DrawAsHighlighter = false`, `A = 255`) 离屏绘制覆盖掩膜，再由新增的 `CompositeHighlighterOverlayOnLinearRgba` 在 32-bit 浮点线性空间执行物理 Multiply（不透明底 `C_d * (1 - sa + sa * h)`，透明底 W3C Porter-Duff Multiply）。
3. **荧光笔在 HDR 屏幕预览出现 SDR 过曝矩形白框**：
   - 根因：UWP `InkCanvas` 对 `DrawAsHighlighter = true` 笔迹执行 XAML Backdrop Multiply 时，会将底层 FP16 HDR `CanvasSwapChainPanel` 读回 8-bit SDR 缓冲截断，导致笔迹 BoundingBox 内 `> 80 nits` 像素全部变成纯白 `255`。
   - 修复：在 `MainPage` 构造函数激活 `ActivateCustomDrying()`，所有落笔（含荧光笔）立即合成至 `LoadedImageDocument.PreviewGpuBitmap` 由 Win2D HDR SwapChain 统一渲染；湿墨水阶段切换为 `DrawAsHighlighter = false` + `Alpha = 115` 预览，落笔时恢复 `DrawAsHighlighter = true` + 原始颜色存入 `_dryStrokeContainer`；完整接管橡皮擦（`UnprocessedInput` + `SelectWithLine` + `DeleteSelected`）与全部清除（`EraseAllClicked`）。

## 三次增强记录（Ultra HDR 独立 SDR 层调节、InkCanvas SDR 原色叠加与全格式 100% 质量保存）
1. **Ultra HDR 独立 SDR 层保留与调节**：
   - 新增 `UltraHdrSdrLayerSettings` 与 `LoadedImageDocument.OriginalSdrBaseLinearRgba` / `PreviewSdrLayer`；解码 Ultra HDR JPEG 时完整保留原始 Primary SDR 像素，并在 `Crop` 时同步精确裁切。
   - 顶部工具栏新增「SDR 层」按钮与 Flyout（仅在打开 HDR 图像时显示），支持开关「预览 SDR 层」、「保留原图 SDR 层」、独立调节曝光 EV（`-2.0 ~ +2.0`）、对比度（`0.5 ~ 1.5`）、饱和度（`0.0 ~ 2.0`）、高光滚降膝点（`0.50 ~ 0.98`）与重置默认。
   - 保存 Ultra HDR JPEG 时以 `(HDR层, SDR层)` 精确反算 Gain Map，多通道自动检测阈值收紧至 `0.05`，保证调节 SDR 饱和度/对比度或叠加彩色笔迹时 HDR 色彩完整还原。
2. **InkCanvas 以 SDR 原色呈现在 SDR 层**：
   - 新增 `ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba`：先生成并调节 SDR 底图，再以严格 `inkWhiteGain = 1.0f` 叠加普通笔迹与荧光笔（不经 ToneMap 压暗发灰），保证纯白 `(255,255,255)` / 纯红 `(255,0,0)` / 荧光笔在 SDR 层保持精确原色。
3. **全格式默认 100% 质量保存**：
   - JPEG / Ultra HDR JPEG：Primary 与 Secondary GainMap 均设为 `ImageQuality = 1.0f`（修正为 `PropertyType.Single` 匹配的 `float`）。
   - JPEG XR：HDR FP16 调用 `rt.SaveAsync(ras, CanvasBitmapFileFormat.JpegXR, 1.0f)`（实测峰值精度由 `999.4 nits` 提升至 `1000.0 nits`）；SDR 使用 `Lossless = true`。
   - JPEG XL：`ImageCodecService` 默认 `jxlLossless = true`，整数位深 100% 无损，浮点近无损 `distance = 0.001f`。
   - PNG：保持 100% 无损。

## 四次增强与性能优化记录（纯 GPU 零回读荧光笔实时透明 Multiply + 帧合并）
- **实时透明效果方案**：选中荧光笔时经 `UnprocessedInput` 接管，使用 `PointerMoved` 仅记录点 + `CompositionTarget.Rendering` 每 VSync 帧合并渲染 1 次（`Present(0)` 防二次阻塞）。
- **彻底消除卡顿（0 次 CPU 像素回读/上传）**：
  - 在 `App.manifest` 注册 `ArithmeticCompositeEffect`；
  - 荧光笔掩膜在复用 `BGRA8` `CanvasRenderTarget` 上以透明底绘制不透明纯色 → `UnPremultiplyEffect` → `TableTransferEffect(sRGB→Linear)` → `PremultiplyEffect` → `ColorMatrixEffect(outRGB = srcRGB - srcA + 1, outA = 1)` 得到物理精确的线性滤光图（抗锯齿边缘亦与 CPU 32-bit 浮点路径一致！）→ `ArithmeticCompositeEffect(MultiplyAmount = 1, ClampOutput = false)` 在 GPU 显存直接相乘，保留 HDR > 1.0 零截断；
  - 干墨水预览亦全面升级为纯 GPU `Win2DImageRenderer.CompositeDryInkOnGpu`（`PreviewSdrLayer` 模式缓存 SDR 底图 GPU 纹理）；保存时仍走 32-bit 浮点 CPU 管线保证最高精度。
- **实测结果**：
  - 纯 GPU 实时荧光笔 vs CPU 保存路径逐像素最大误差仅 **`0.00781`**（修复白底 sRGB 抗锯齿误差 `3.59011`）；
  - **4K (`3840 × 2160`) 纯 GPU 实时荧光笔连续 30 帧平均耗时仅 `2.24 ms/帧`**（远低于 16ms / 60fps 预算）。

## 五次增强记录（Ultra HDR PNG 独立 SDR 层 `gmAP` + `gdAT` 支持）
1. **抽取共享 `Imaging/GainMapHelper.cs`**：
   - 将容器无关的 ISO 21496-1 Gain Map 核心编解码算法从 `UltraHdrJpegCodec` 抽取至 `GainMapHelper`（供 JPEG 与 PNG 共用）。
   - 支持保留 Alpha 通道，并在计算 `minLog` / `maxLog` / 多通道差异阈值时跳过 `alpha <= 1e-4` 的透明像素，防止透明区域垃圾 RGB 污染增益范围。
2. **实现 Android 16 / Skia `gmAP` + `gdAT` Ultra HDR PNG 编解码**：
   - `ImageFileFormat` 新增 `UltraHdrPng`；`UltraHdrSdrLayerSettings` 新增 `SavePngAsUltraHdr`（默认 `true`）。
   - `PngMetadataCodec` 扩展 `InjectChunks` 支持在 `IDAT` 后、`IEND` 前注入尾块；支持读取单个或多个连续 `gdAT`/`gDAT` 块，并兼容内嵌/外层 `gmAP`/`gMAP` 块（含可选 `urn:iso:std:iso:ts:21496:-1\0` 前缀）。
   - 解码为 `UltraHdrPng` 时保留 `OriginalSdrBaseLinearRgba`，完全复用与 Ultra HDR JPEG 一致的独立 SDR 层预览/调节（曝光、对比度、饱和度、高光滚降膝点）、裁切同步以及 InkCanvas SDR 原色叠加管线。
   - **保存对话框直接选择 PNG 类型**：移除「SDR 层」面板中的 PNG 复选框，改用 WinForms `SaveFileDialog`（`FilterIndex` 精确区分同扩展名），在保存 HDR 图像时提供 `PNG (HDR cICP 16-bit) (*.png)` 与 `Ultra HDR PNG (GainMap / SDR 层) (*.png)` 两个独立选项；同时修正 `PngMetadataCodec.EncodeAsync` 分支判定，确保源图为 Ultra HDR 时也可准确另存为 `cICP` 16-bit HDR PNG。
   - `ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba` 修复重算与调色分支保留原图 Alpha，避免半透明 PNG 透明度丢失。

## 六次增强记录（取色工具 + 矩形/椭圆圆角/文字描边/箭头线段矢量标注体系）
1. **取色工具（图标 `&#xEF3C;`，位于抓手工具与裁剪之间）**：
   - 新增 `Rendering/ColorSampler.cs`、`ColorPickerOverlay.xaml(.cs)`、`ColorDetailWindow.cs`；
   - 支持十字光标、15×9 1:1 正方形像素放大网格（灰色分隔线 + 中心 `(8,5)` 格黑框+白内描边）、坐标/RGB/亮度（nits）及 4 行操作提示；
   - 支持按 `Shift` 依序轮换十进制 8 位 RGB (`rgb(R,G,B)`) → 十六进制 8 位 RGB (`#RRGGBB`) → 浮点 32 位 RGB (`R,G,B`，至少 1 位小数，1.0 = 80 nits 线性 scRGB) 并持久化记住上次格式；按 `C` 复制当前格式颜色值，按 `Ctrl+C` 复制不含单位的亮度值；
   - 点击弹出 TopMost 的 WinForms Toolbox 窗口（顶部颜色预览框 + 7 行表格布局，名称左对齐、值右对齐、每行复制按钮）。
2. **统一矢量标注引擎与交互层（矩形 `&#xE739;` / 椭圆 `&#xEA3A;` / 文字 `&#xE8C1;` / 箭头和线段 `&#xE8AD;`）**：
   - 更新 `App.manifest` 注册 Win2D `CanvasGeometry` / `CanvasPathBuilder` / `CanvasStrokeStyle` / `CanvasTextFormat` / `CanvasTextLayout` / `CanvasSolidColorBrush`；
   - 新增 `Rendering/VectorAnnotations.cs`、`AnnotationOverlayControl.xaml(.cs)`，并在 `Win2DImageRenderer.CompositeDryInkOnGpu`（纯 GPU 预览）与 `ImageEditorPipeline`（32-bit 浮点 HDR/SDR 保存）中无缝集成，同时支持橡皮擦逐对象精确擦除、全部清除与裁剪坐标同步；
   - **矩形工具**：线条粗细、颜色、是否填充、圆角大小（默认 `0%`，范围 `0~100%`）；Shift 正方形；悬停 Move 光标、点击显示 8 把手控制框 + 四个角外部独立弧线圆角控制器，拖动实时调整圆角并矢量重绘不模糊且保持原样式。
   - **椭圆工具**：线条粗细、颜色、是否填充；Shift 正圆；悬停 Move 光标、点击显示 8 把手控制框调整位置和大小，始终以标准椭圆重绘不模糊且保持原样式。
   - **文字工具**：系统字体列表、字号、颜色、加粗、斜体、描边开关/粗细/颜色（Win2D 矢量外描边）；Edit 光标点击空白新建、内联透明 TextBox 实时显示真输入光标与四周控制边框；悬停显示控制边框（边框及附近 Move 拖动、右下角把手缩放字号、内部 Edit 重新编辑并保持原样式、外部点击新建）。
   - **箭头和线段工具**：尖括号/三角镂空/三角填充 × 单向/双向/无箭头 × 线条与箭头圆角开关、线条粗细、颜色；Shift 45° 吸附；悬停 Move 光标、点击显示控制框与起终点把手，重绘不模糊且保持原样式。
3. **独立复核回归修复**：
   - **矢量工具参数 Flyout 与顶部颜色点实时双向同步**：`MainPage.xaml.cs` 订阅并正确退订 `annotationOverlay.SelectionChanged`，新增 `SyncToolSettingsUi` / `SyncActiveToolSettingsUi` 与 `GetActiveStyledAnnotation`，在选中/编辑已有矩形、椭圆、文字、箭头，拖动椭圆 4 角弧线圆角或文字右下角字号把手，以及打开对应 Flyout（`ShowFlyoutForVectorTool`）时，精准同步全部滑块、数值文本、复选框、下拉框、色板高亮圆点、自定义颜色按钮高亮与 `ColorPicker` 及顶部 `ToolSettingsColorDot`；修改单个属性仅作用于当前活跃对象（不污染默认参数且不误覆盖其他属性），取消选中或提交文字后恢复显示工具默认参数；关闭文字描边时同步禁用描边色板子按钮防止键盘误触发；将 `TextFontSizeSlider` 范围对齐 `ComputeScaledFontSize` 上下限（`8~400`）；修复 `CommitTextEditing` 事件顺序（先更新/移除空文本与释放 `_selectedAnnotation`，再通知 `EditingAnnotationChanged` / `SelectionChanged` / `AnnotationsChanged`），并在 `TextToolFlyout_Closed` 恢复内联输入框焦点。
   - **文字工具非编辑态移动/缩放后控制边框不残留**：`AnnotationOverlayControl.xaml.cs` 新增 `_resizingTextTarget`，在非编辑态移动（`RootGrid_PointerPressed` 的 `BorderMove` / `TextMoveEdge_PointerPressed`）或缩放字号（`TextResizeThumb_DragStarted`）时不再锁定 `_selectedAnnotation`；为 `ThumbTextResize` 通过 `AddHandler(..., handledEventsToo: true)` 追踪松手瞬间在 `RootGrid` 坐标系下的真实指针位置，使非编辑态向内缩至下限 8px 或在文字框外松手瞬间立即隐藏控制边框；并为 `RootGrid`、`TextMoveEdge*`、`CornerArc*` 补全 `PointerCaptureLost` 安全收尾与 `EndMoveAnnotation(releaseUiPos: null)` 悬停清理。
   - **取色工具快捷键防连发与单调时钟去重**：新增 `ShortcutKeyDeduplicator`（64 位 `Stopwatch` 单调时钟 + `(key, ctrlDown)` 修饰键隔离 + `WM_KEYUP`/`PreviewKeyUp`/`CoreWindow.KeyUp` 重置），`MainPage.xaml.cs` 的 `HandleShortcutKey` 对 `Shift` 与 `C`/`Ctrl+C` 均过滤 `wasKeyDown` 防止长按连发重复写入剪贴板；`HotkeyMessageFilter` 校验主窗口激活与可用状态不拦截 `ColorDetailWindow`/保存对话框，并在存在打开的 Popup（参数 Flyout / 下拉框 / 对话框）时放行 `Escape` / `Delete`。

## 最终自动化测试结果（`MicroWinUI.SelfTest`）
汇总：**通过 16，失败 0**
1. `ColorMathTests` [PASS]
2. `IccProfileTests` [PASS]
3. `JxrRoundTripTests` [PASS]（峰值精确 `1000.0 nits`）
4. `PngRoundTripTests` [PASS]
5. `UltraHdrJpegTests` [PASS]
6. `JxlRoundTripTests` [PASS]
7. `CrossFormatTests` [PASS]
8. `Win2DRenderPipelineTests` [PASS]
9. `InkCompositionTests` [PASS]
10. `RegressionTests` [PASS]
11. `UltraHdrSdrLayerAndQualityTests` [PASS]
12. `LiveHighlighterPreviewTests` [PASS]
13. `UltraHdrPngTests` [PASS]
14. `ColorPickerTests` [PASS]（格式轮换与持久化、SDR/HDR 浮点与亮度、HSV/HSL、15×9 放大网格及中心 `(8,5)` / 边界越界验证）
15. `VectorAnnotationsTests` [PASS]（矩形/椭圆圆角/文字矢量外描边/箭头线段全部样式、Shift 约束、橡皮擦碰撞与 HDR/Ultra HDR SDR 层 GPU-CPU 一致性验证）
16. `ShortcutAndUiLogicTests` [PASS]（64 位单调时钟去重、跨 32 位 `int.MaxValue` 零回绕、`C`/`Ctrl+C` 修饰键隔离、`KeyUp` 重置、左右 `Shift` 归一化与字号 `[8, 400]` 全范围验证）

## 最终构建产物
- `MicroWinUI.sln` **`Release|x64`** 与 **`Debug|x64`** 均 0 错误构建成功（`bin\x64\{Release,Debug}\net48\win10-x64\` 完整包含 `MicroWinUI.exe`、`resources.pri`、`Microsoft.Graphics.Canvas.dll`、`Microsoft.Graphics.Canvas.winmd`、`jxl.dll` 及 VCRT Forwarders）。

## 七次修复记录（启动时 `NullReferenceException` 与 `XamlParseException` 崩溃修复）
- **问题现象**：启动 `MicroWinUI.exe` 时在 `MainPage_Loaded -> InitializeToolMenusOnce -> PopulateFontComboBox`（`MainPage.xaml.cs:396`）抛出 `System.NullReferenceException`（此前仅检查 `HasExited == false` 漏检了 WinForms `ThreadExceptionDialog` 异常弹窗）。
- **叠加根因**：
  1. 4 个工具参数 `<Flyout>` 原先位于 `<Page.Resources>` 中，UWP XAML 对资源字典对象采用延迟实例化，导致 `InitializeComponent()` 后内部所有 `x:Name` 控件字段（如 `TextFontComboBox`、色板面板、滑块、复选框）仍为 `null`。
  2. 将 4 个参数 `<StackPanel>` 移入可视化树中的 `ToolSettingsButton.Flyout` 后，其内 `Slider`/`CheckBox`/`ComboBox` 的初始属性值在 `InitializeComponent()` 期间立即触发 `RectSettings_Changed` / `EllipseSettings_Changed` / `TextSettings_Changed` / `ArrowSettings_Changed`，此时位于 XAML 下方的 `annotationOverlay` 尚未连接字段（为 `null`），回调调用 `GetActiveStyledAnnotation` 解引用引发 `NullReferenceException`（被 `LoadComponent` 包装为 `XamlParseException`）。
- **修复**：
  1. 在 `MainPage.xaml` 中将 4 个参数 `<StackPanel>` 统一放入工具栏右侧 `ToolSettingsButton.Flyout` 的 `<Flyout x:Name="VectorToolSettingsFlyout">` 内（与 `SdrLayerButton.Flyout` 一致），随页面可视化树立即实例化并绑定全部 `x:Name` 字段，还原 4 个 `InkToolbarCustomToggleButton` 为纯图标按钮。
  2. 在 `MainPage.xaml.cs` 中：用 `_isUpdatingToolSettingsUi = true` 包裹 `this.InitializeComponent()`；在 `GetActiveStyledAnnotation` 开头增加 `if (annotationOverlay == null) return null;`；将 4 个 `*_Settings_Changed` 守卫收紧为 `if (_isUpdatingToolSettingsUi || !_toolMenusInitialized) return;`；新增 `PrepareVectorToolSettingsFlyout`、`VectorToolSettingsFlyout_Opening`、`VectorToolSettingsFlyout_Closed` 与安全获取系统强调色的 `GetAccentBrush()`。
## 八次修复记录（文字缩放卡顿、编辑态描边、边框对称与荧光笔标尺/量角器兼容）
1. **拖拽文字把手缩放卡顿彻底消除**：
   - `Win2DImageRenderer` 新增复用显存缓冲的 `CompositeDryInkOnGpuCached`（消除每次拖拽分配 4K FP16+BGRA8 约 96 MB 显存），配合 `LoadedImageDocument.SetPreviewGpuBitmap(..., takeOwnership: false)` 零所有权冲突；
   - `MainPage` 增加 `RequestCompositedRenderFrame()` VSync 帧合并（`Present(0)`），仅在 Flyout 打开时同步参数滑块；
   - `TextResizeThumb_DragDelta` 按 `0.5 px` 量化防抖，避免亚像素微抖动重复触发 `CanvasTextLayout` 与 GPU 重绘。
2. **文字编辑态实时可见描边**：
   - `VectorAnnotationRenderer.DrawAnnotations` 在 `editingTextId` 匹配且开启描边时，底层仅绘制矢量圆角外描边 `DrawTextOutlineOnly`（不画内部填充，避免与上层 `InlineTextBox` 重叠）；
   - `InlineTextBox_TextChanged` 开启描边时实时请求底层刷新；`HasVisibleAnnotations` 同步识别编辑态描边文字。
3. **文字移动边框四边边距统一对称**：
   - 精简 `VectorAnnotationRenderer.MeasureTextSize` 去除右/下不对称硬编码留白；
   - 提取 `AnnotationOverlayControl.GetTextVisualFrame` 统一计算 `TextControlBorder`、四条对称移动热区与右下角把手位置，并为 `InlineEditorTextBoxStyle` 设置 `MinWidth="0"` / `MinHeight="0"`。
4. **荧光笔恢复原生兼容标尺（Ruler）与量角器（Protractor）**：
   - 恢复荧光笔的 `InkInputProcessingMode.Inking` 原生管线（湿墨水设为 `DrawAsHighlighter = false` 且 `Alpha = 0` 全透明，零 HDR 白框），由 `InkPresenter` 原生处理标尺/量角器交互与精准磁吸干化；
   - 新增 `Rendering/StencilSnapHelper.cs` 并在 `StrokeInput.StrokeStarted/Continued/Ended/Canceled` 中对实时 GPU 荧光笔滤光层执行同步磁吸预览，松手时保留 `_liveMaskRt` 直至 `StrokesCollected` 合并干笔迹，零闪烁无缝衔接。
5. **新增 `17. PolishAndRegressionTests`**：覆盖 4K 带 3px 描边中文文字 30 帧复用合成性能、缓存与非缓存像素一致、编辑态描边渲染、紧凑文字测量及旋转标尺/量角器吸附精度测试。

## 九次增强记录（箭头工具去矩形框 + 尾/中/头 3 把手与二次贝塞尔弯曲途径点）
1. **数据模型与二次贝塞尔数学（`Rendering/VectorAnnotations.cs`）**：
   - `VectorAnnotation` 新增 `MidX`、`MidY`、`HasCustomMidPoint` 及 `GetEffectiveMidPoint`、`GetQuadraticControlPoint`（保证 $B(0.5) \equiv M$）、`IsArrowCurved`、`EvaluateArrowCurve`、`EstimateArrowCurveLength`、`GetArrowEndTangents`、`SubdivideQuadraticBezier`（de Casteljau 精准裁剪）与 `TransformMidPointWithEndpoints`（2D 相似变换保持弯曲比例）。
   - `Clone`、`Translate`、`GetBounds`（解析求导零点含真实极值）与 `HitTestArrow`（24 段曲线折线距离 + 切线方向头部/尾部命中）全面支持弯曲箭头与橡皮擦擦除。
   - `VectorAnnotationRenderer.DrawArrowAnnotation` 弯曲时按精确弧长与末端切线方向绘制箭头头部/双向尾部，并用二分搜索 + de Casteljau 裁剪子二次贝塞尔主干曲线，确保粗线条圆角 `HollowTriangle` 零穿透。
2. **交互体验重构（`AnnotationOverlayControl.xaml` / `.cs`）**：
   - 彻底移除箭头选中时的矩形虚线操作框（`SelectionRectOutline` 保持隐藏），悬停箭头本体显示 Move 光标直接拖拽移动（按曲线包围盒 `GetBounds()` 夹紧画布）。
   - 新增中部途径点把手 `ThumbArrowMid`，与 `ThumbArrowStart`（尾）、`ThumbArrowEnd`（头）共同组成 3 把手控制。
   - 拖动中部把手（`Hand` 光标）实时调整弯曲度，拉近直线中点（UI 6px 容差）或按住 `Shift` 自动吸附回直线并显示微型提示 `"直线"`；拖动头/尾把手（`Cross` 光标）支持 `Shift` 45° 吸附并按 2D 相似变换保持已有弯曲弧度。
3. **新增 `17E` 弯曲箭头专项定量测试**：验证 $t=0.5$ 严格穿过途径点、包围盒与命中/橡皮擦、粗线条圆角弯曲镂空三角形零穿透、弯曲双向实心箭头切线填充、`Translate` 与 `TransformMidPointWithEndpoints` 数学精度。

## 十次修复记录（标尺/量角器荧光笔湿墨水不透明突变 + 文字工具改字号彻底流畅化）
1. **荧光笔配合标尺/量角器湿墨水不再先不透明后突变**：
   - **根因**：DirectInk 对 `Kind == Default` 的普通画笔忽略 `Color.A`，传入 `Alpha=0` 仍绘制 100% 不透明湿墨水，松手干化时才突然露出底层 Win2D 透明预览；且 `StencilSnapHelper.TrySnapPointToProtractor` 误用 `(0, 0)` 而非 UWP `InkPresenterProtractor.Transform` 真实局部圆心 `(Radius, Radius)`。
   - **修复**：`StencilSnapHelper` 新增 `CreateInvisibleWetHighlighterAttributes`（采用 `InkDrawingAttributes.CreateForPencil()` + `PencilProperties.Opacity = 0.0`）与 `ConvertWetPencilStrokeToDryHighlighter`（干化时无损重建为 `Default` + `DrawAsHighlighter = true` 矩形笔尖荧光笔，保留原生磁吸点集）；修正量角器局部圆心为 `(radius, radius)`；订阅 `InkToolbarStencilButton` 的状态变化回调防止工具栏重置湿墨水属性。
2. **彻底根治文字工具改字号卡顿（而描边快）**：
   - **VSync 帧合并**：`ApplySingleTextPropertyToActiveTarget` 及矩形/椭圆/箭头/SDR 层全部参数滑块统一改为 `RequestCompositedRenderFrame()`（非阻塞 `Present(0)`），消除 392 档字号滑块同步 VSync 积压阻塞。
   - **消除 `ThumbTextResize` 正反馈震荡**：`TextResizeThumb_DragDelta` 改用 `RootGrid` 绝对指针坐标计算新宽高；编辑态无描边时跳过底层 GPU 重绘；`ApplyStyleToInlineTextBox` 缓存字体/画刷/字号/字重/斜体避免重载字体引擎；`ApplyZoomScaleToHandles` 缓存 `invZ`；补齐非编辑态改字号时的边界更新。
   - **GPU 静态底图缓存 + 矢量局部脏区合成**：`Win2DImageRenderer.CompositeDryInkOnGpuCached` 缓存 `baseBitmap + 干笔迹` 静态底图（配合 `MainPage._dryStrokesVersion`），矢量变动面积 `< 65%` 时仅局部恢复旧脏区并经 `CropEffect` 局部重绘/着色新脏区。
3. **自测扩充**：升级 `17A`（4K 含干荧光笔 + 3px 描边中文斜体 `32→235px` 缩放 30 帧基准及零残影全脏区像素一致性）、更新 `17D`（量角器真实左上角坐标系 + 旋转 45°）、新增 `17F`（Pencil `Opacity=0` 全透明验证 + 干荧光笔 HDR Multiply 验证）。

## 十一次增强记录（取色器原生 Flyout 风格悬浮框 + 真 HDR 放大镜渲染）
1. **原生 Flyout 风格悬浮框（`MainPage.xaml` / `.cs`）**：
   - 使用 UWP `Popup`（`IsLightDismissEnabled="False"`、`IsHitTestVisible="False"`、`ShouldConstrainToRootBounds="True"`）承载原生 `FlyoutPresenter` + `ThemeShadow`（立体浮空阴影），避免标准 `Flyout` LightDismiss 吞事件与动画闪烁，同时突破 `WorkspaceGrid` 裁剪。
   - `HasOpenPopup()` 显式排除 `ColorPickerPopup`，保证悬浮框显示期间 `Shift` / `C` / `Ctrl+C` 快捷键继续正常生效。
2. **放大镜真 HDR 自绘渲染（`Rendering/ColorSampler.cs`、`Rendering/ColorPickerMagnifierRenderer.cs`、`ColorPickerOverlay.xaml(.cs)`）**：
   - 新增 `ColorSampler.BuildMagnifierWorkingLinearBuffer` 完整保留 15×9 邻域线性浮点值（含 HDR > 1.0 高光与广色域负分量），并在工作空间按当前显示器 SDR 白电平合成越界格暗灰与半透明浅灰棋盘格。
   - 新增 `ColorPickerMagnifierRenderer`，复用 `Win2DImageRenderer.RenderToSession` 3×3 色彩管理/ToneMap 管线，在 HDR/WCG 显示器上通过 FP16 `CanvasSwapChainPanel`（`226×136`）真实呈现 HDR 高光像素，保留 1 DIP 透明缝隙透出 `#808080` 灰色分隔线与中心 `(8,5)` 黑框+白内描边；SDR 显示器自动回退 `BGRA8` 并执行 ToneMap。
3. **新增 `14F` HDR 放大镜定量测试**：验证中心 1000 nits 高光 FP16 无截断、广色域负分量保留、越界/半透明棋盘格合成、分隔线透明缝隙、SDR ToneMap 以及 `PreviewSdrLayer` 模式一致性。

## 十二次增强记录（颜色详细信息窗口切换为与主窗口一致的 Mile.Xaml UWP 组件）
1. **多 `IslandWindow` 安全加固（`IslandForm.cs`）**：新增 `ManageCoreWindowPosition`（默认为 `true`，附属工具窗设为 `false` 避免抢占移动主窗口 `CoreWindow`）、将 `uiSettings.ColorValuesChanged` 改为具名事件并在 `Dispose` 中退订、完善 `XamlRoot` 判空与 `IsDisposed` 保护。
2. **顶部 HDR 色块预览渲染器（`Rendering/ColorPickerMagnifierRenderer.cs`）**：新增 `ColorPickerSwatchRenderer`，复用 `Win2DImageRenderer.RenderToSession` 管线，在 HDR/WCG 屏以 FP16、SDR 屏以 BGRA8 呈现色块与 8px 半透明棋盘格。
3. **UWP `ColorDetailPage.xaml(.cs)` 与 `ColorDetailWindow.cs` 重构**：`ColorDetailWindow` 改为继承 `IslandWindow`（`TopMost = true`、`FixedToolWindow`、`ShowInTaskbar = false`、`ShowWithoutActivation = true`、`Backdrop = SystemBackdrop.Tabbed`），内容使用原生 UWP 控件（圆角卡片容器、`CanvasSwapChainPanel` 顶部色块、7 行 3 列带分隔线表格、可选中 `Consolas` 数值、带图标与 1.2s `DispatcherTimer` 反馈的复制按钮）。
4. **新增 `14G` 顶部 HDR 色块预览定量测试**：验证 1000 nits FP16 无截断、半透明棋盘格明暗差与 SDR ToneMap。

## 十三次修复记录（荧光笔配合直尺/量角器松手前后零跳位 + 精确矩形笔尖外切）
1. **根因**：此前松手前实时预览使用 `StencilSnapHelper`（固定 `halfW * 0.35f` 外偏），而松手干化时却改用 DirectInk 内部生成的 `wetStroke.GetInkPoints()`，两套引擎外偏量与吸附边界不一致导致松手瞬间跳位。
2. **修复（Single Source of Truth）**：
   - [Rendering/StencilSnapHelper.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/StencilSnapHelper.cs)：新增 `ComputeTipSupportRadius(tipSize, tipTransform, unitNormal)`，按世界单位外法向精确计算矩形笔尖支撑半径；升级 `TrySnapPointToRuler` 与 `TrySnapPointToProtractor`（保留旧重载转发兼容），使任意角度直尺与量角器外弧均实现矩形荧光笔外缘 0 间隙精准外切。
   - [MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)：在 `StrokeInput_StrokeEnded` 中追加终点、构建最终 `InkStroke` 存入 `_pendingDryHighlighterStroke` 并刷新最后一帧实时滤光掩膜；在 `InkPresenter_StrokesCollected` 中仍照常 `BeginDry()`/`EndDry()` 清理 DirectInk 湿墨水缓冲，并直接提交 `_pendingDryHighlighterStroke` 至 `_dryStrokeContainer`，确保松手前后严格同一条笔迹（误差 `0.000 px`）。
3. **扩充 `17D` 测试**：新增 `20×40` 矩形荧光笔在水平直尺、竖直 90° 直尺、45° 直尺（`15√2`）与旋转 45° 量角器外弧上的精确外切距离断言，以及 Single Source of Truth 点集零误差校验。

## 十四次增强记录（自定义工具栏按钮完全原生化为 `InkToolbarCustomToolButton`）
1. **统一原生样式与下箭头配置 Flyout（`MainPage.xaml`）**：
   - 将抓手、取色、裁剪、矩形、椭圆、文字、箭头和线段 7 个自定义按钮全部从 `InkToolbarCustomToggleButton` 迁移为原生 `InkToolbarCustomToolButton`，尺寸、悬停/按下态、底部强调色选中线与互斥切换与自带圆珠笔/铅笔/荧光笔/橡皮擦完全一致。
   - 移除右侧独立的 `ToolSettingsButton`，将 4 个矢量工具的参数面板直接移入对应按钮的 `<InkToolbarCustomToolButton.ConfigurationContent>`，选中后原生显示与画笔一致的底部小下箭头 `&#xE228;`（`ExtensionGlyph`），再次点击即可在按钮正下方展开参数设置 Flyout。
2. **统一 `MainInkToolbar.ActiveTool` 路由（`MainPage.xaml.cs`）**：
   - 移除独立参数按钮与 7 个冗余 `*_Click` 处理器及 `IsCheckedNegation`；改为在 `InkToolbar_ActiveToolChanged` 中带防重入锁 `_isApplyingActiveTool` 统一路由到对应工具模式。
   - 新增 `VectorToolButton_Click`、`VectorConfigPanel_Loaded` / `VectorConfigPanel_Unloaded` 同步面板 UI 状态并在关闭文字参数面板时恢复内联编辑焦点。
3. **修复 SunValley 选中底色与底部向下箭头（`MainPage.xaml` / `.cs`）**：
   - 定义自包含 `SunValleyCustomToolButtonStyle`，补齐 `CheckStates -> Checked` 下的圆角选中底色与边框（`InkToolbarButtonSelectedBackground` / `InkToolbarButtonSelectedBorderBrush`）以及 `ShowExtensionGlyph` 下底部向下箭头 `&#xE228;`，应用到全部 7 个自定义按钮；并将图标尺寸对齐原版 `16px`，移除向上位移防图标被箭头顶走。
   - 新增 `UpdateVectorExtensionGlyphs(AnnotationKind? activeKind)`，在 `ActivateVectorToolModeCore` 选中矢量工具时置 `IsExtensionGlyphShown = true` 显示向下箭头，在 `DeactivateAllCustomModes` 切走时全部隐藏。

## 十五次修复记录（编辑态文字与描边零错位 + 编辑态拖把手调整字号流畅化）
1. **WYSIWYG 统一渲染消除双引擎错位**：
   - **根因**：编辑态此前由 UWP `InlineTextBox`（RichEdit）画内部文字填充，底层 Win2D `CanvasTextLayout`（DirectWrite）只画外描边，两套引擎内置边距、基线、字距与换行断点不一致导致肉眼错位。
   - **修复**：`VectorAnnotationRenderer.DrawAnnotations` 对编辑态非空文字统一调用 `DrawTextAnnotation` 同步绘制外描边与填充（删除 `DrawTextOutlineOnly`）；`Win2DImageRenderer.HasVisibleAnnotations` 与 `ComputeVisibleAnnotationsDirtyRect` 将编辑态非空文字（无论有无描边）均视为可见。
   - 将 `InlineTextBox` 设为 `Opacity="0.002"` 完整保留焦点、输入、选区与中文 IME 候选框定位，叠加层新增 `TextSelectionCanvas` 与 `TextCaretVisual`（530ms 闪烁），通过 `VectorAnnotationRenderer.ComputeTextCaretAndSelection` 基于同一 `CanvasTextLayout` 精确绘制 DirectWrite 对齐的选区与光标。
2. **编辑态拖拽 `ThumbTextResize` 调整字号流畅化**：
   - **根因**：`TextResizeThumb_DragDelta` 在高频事件中同步修改 `InlineTextBox.FontSize / Width / Height`，引发 RichEdit 不断重排阻塞 UI 线程。
   - **修复**：改为 `CompositionTarget.Rendering` VSync 帧合并（每帧最多计算一次 0.5px 量化字号与边界），缩放期间完全冻结 `InlineTextBox` 的布局与样式（跳过 `ApplyStyleToInlineTextBox` 且 `PositionTextControlVisuals` 在 `_isTextResizing` 为 `true` 时不改动 `InlineTextBox` 几何），仅在 `DragCompleted` 时一次性同步。
3. **更新 `17B` 自测用例**：校验编辑态与非编辑态逐像素完全一致（差异字节 `== 0`）、编辑态无描边非空可见/空串不可见，以及 `ComputeTextCaretAndSelection` 在空串、行首、行中、行尾、换行结尾新行与选区下的精确坐标。

## 十六次修复记录（自定义工具栏按钮 100% 对齐 SunValley 原生 8 态视觉状态与 Flyout 箭头保持）
1. **根因**：直接解析 `Mile.Xaml.Styles.SunValley.xbf` 后确认，原生 `InkToolbarBallpointPenButton` / `InkToolbarEraserButton` 将全部 8 个状态（`Normal` / `PointerOver` / `Pressed` / `Disabled` / `Checked` / `CheckedPointerOver` / `CheckedPressed` / `CheckedDisabled`）定义在同一个 `CommonStates` 分组内，使用单层 `RootElement` + `Border` 结构，`ExtensionGlyph.Foreground` 在全部 8 态下均为 `InkToolbarAccentColorForegroundThemeBrush`，且**移除了 `GlyphVisualStates`**，直接在 4 个 `Checked*` 状态中设置 `ExtensionGlyph.Opacity = 1`。此前样式拆分为 `CommonStates`（4 态）+ `CheckStates` 并叠加双层 `Border`，且依赖 `GlyphVisualStates` / `IsExtensionGlyphShown`，导致选中态悬停/按下回退进未选中态（背景变色、箭头变色、图标透明度变化）且展开 Flyout 时 UWP 内部将 `GlyphVisualStates` 切回 `HideExtensionGlyph` 使箭头消失。
2. **修复（[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：抽取 `SunValleyCustomToolButtonBaseStyle`，拆分为 `SunValleyCustomToolButtonStyle`（抓手/取色/裁剪，无箭头）与 `SunValleyCustomToolButtonWithFlyoutStyle`（矩形/椭圆/文字/箭头，移除 `GlyphVisualStates`，在 4 个 `Checked*` 状态中直接设 `ExtensionGlyph.Opacity = 1`），并移除 `MainPage.xaml.cs` 中不再需要的 `UpdateVectorExtensionGlyphs`。
3. **矢量工具光标仅在进入画布后切换（[AnnotationOverlayControl.xaml](file:///e:/source/MicroWinUIScreenshots/AnnotationOverlayControl.xaml)、[AnnotationOverlayControl.xaml.cs](file:///e:/source/MicroWinUIScreenshots/AnnotationOverlayControl.xaml.cs)）**：新增 `_isPointerInsideCanvas` 状态与 `RootGrid_PointerEntered`，点击矩形/椭圆/文字/箭头按钮时不立刻修改全局 `CoreWindow.PointerCursor`，仅在鼠标进入画布时切换为十字/编辑光标，离开画布或拖出画布外松手时恢复默认箭头（与裁剪/取色工具一致）。

## 十七次增强记录（工具栏按钮精确重排序、全栏均匀间距与精简 Tooltip）
1. **工具栏按指定顺序精确重排（[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：
   - 因 UWP `InkToolbar` 内部按 `ButtonKind` 枚举硬编码顺序（圆珠笔→铅笔→荧光笔→橡皮→自定义工具→标尺），将左侧 5 个自定义工具（抓手、文字、矩形、椭圆、箭头）与右侧 2 个自定义工具（取色器、裁剪）均作为对齐 SunValley 原生 8 态视觉的 `ToggleButton` 放置在 `MainInkToolbar` 两侧，中间 `MainInkToolbar`（`InitialControls="None"`）仅保留原生圆珠笔、铅笔、荧光笔、橡皮、标尺及隐藏占位按钮 `ExternalToolPlaceholderButton`，实现严格顺序：`抓手、文字、矩形、椭圆、箭头、圆珠笔、铅笔、荧光笔、橡皮、标尺、取色器、裁剪` 与全栏 12 按钮严格互斥。
   - 外层 `StackPanel` 设 `Padding="2,0"`、全部外部 `ToggleButton` 设 `Margin="2"`、`MainInkToolbar` 设 `Margin="-2,0,-2,0"` 抵消内部 `Panel` 左右 `2 DIP`，保证全部 12 个按钮两两间距精确为 `4 DIP`（与原生一致，零黏连）。
2. **精简 Tooltip**：移除矩形、椭圆、文字、箭头按钮 Tooltip 中的“（再次点击展开参数）”。

## 十八次增强记录（取色器 Tab 双峰值模式、Flyout 颜色预览块与详情窗左右 HDR/SDR 双预览）
1. **双 8 位取色峰值模式与 Tab 切换（[ColorSampler.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorSampler.cs)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：
   - 新增 `SdrColorPeakMode`（默认 `SystemSdrWhite` 基于当前系统 SDR 内容亮度作为 8 位峰值，与 `Peak80Nits` 固定 80 尼特峰值），新增 `ColorSampler.CreateSampleFromLinearPixel` 与 `ComputeScales` 双峰值重载；切换模式实时重算 8 位 RGB/HEX/HSV/HSL，保持 32 位 scRGB 浮点与物理亮度不变。
   - 在 `HotkeyMessageFilter` 中拦截 `VK_TAB (0x09)` 防止焦点跳转，取色模式下按 `Tab` 切换 8 位峰值基准并同步刷新 Flyout 与已打开的详情窗口。
2. **Flyout 颜色预览块按格式切换 SDR / HDR 渲染（[ColorPickerMagnifierRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorPickerMagnifierRenderer.cs)、[ColorPickerOverlay.xaml](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml)、[ColorPickerOverlay.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml.cs)）**：
   - `ColorPickerSwatchRenderer` 新增 `SwatchRenderMode`（`Hdr` FP16 与 `Sdr8Bit` BGRA8，支持安全切换格式与 8px 半透明棋盘格）。
   - Flyout 放大镜下方新增 `224×22` 颜色预览块与当前峰值基准提示：8 位色值格式（`rgb` / `#HEX`）始终使用纯 SDR BGRA8 渲染，32 位 scRGB 格式切换为 FP16 HDR 渲染。
3. **颜色详细信息窗口单选框与左右双预览块（[ColorDetailPage.xaml](file:///e:/source/MicroWinUIScreenshots/ColorDetailPage.xaml)、[ColorDetailPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorDetailPage.xaml.cs)、[ColorDetailWindow.cs](file:///e:/source/MicroWinUIScreenshots/ColorDetailWindow.cs)）**：
   - 顶部颜色预览拆分为左右等宽双栏：左栏 `HDR 颜色`（FP16 真实 HDR 渲染）、右栏 `SDR 颜色`（BGRA8 纯 SDR 渲染，随下方单选框模式即时改变颜色），下方新增“系统 SDR 亮度 / 80 尼特峰值”单选框并与主窗口取色模式双向联动。
4. **自测扩充（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：新增 `14H`（双峰值模式数值精度与 `Tab` 轮换）与 `14I`（左右 HDR/SDR 双预览块 GPU 离线渲染及半透明棋盘格定量校验）。
5. **修复详情窗弹出崩溃（[ColorDetailPage.xaml](file:///e:/source/MicroWinUIScreenshots/ColorDetailPage.xaml)、[ColorDetailPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorDetailPage.xaml.cs)、[ColorPickerOverlay.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml.cs)）**：移除 `SystemSdrPeakRadio` 的 `IsChecked="True"`（避免 `InitializeComponent` 阶段同步触发 `PeakModeRadio_Checked` 访问尚未实例化的 `Fixed80NitsPeakRadio` 抛出 `NullReferenceException`），并在构造期间加 `_isSyncingPeakModeUi` 锁、补齐事件与色块面板判空及异常保护。
6. **状态栏与无抢焦拖拽更新优化（[ColorDetailWindow.cs](file:///e:/source/MicroWinUIScreenshots/ColorDetailWindow.cs)、[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：
   - 移除取色快捷键（`Tab` / `C` / `Ctrl+C`）对左下角 `ImageStatusText.Text` 的覆写，保持显示图像格式与色彩信息。
   - `ColorDetailWindow` 重写 `CreateParams` 添加 `WS_EX_NOACTIVATE | WS_EX_TOPMOST`，新增 `ShowNoActivate` / `EnsureTopMostNoActivate`（`SetWindowPos(..., SWP_NOACTIVATE)`）替换 `BringToFront()`，确保弹出与更新不抢占主窗口焦点。
   - `ColorPickerHitLayer` 捕获左键按下拖拽状态 `_isColorPickerDragging`，按住鼠标左键拖动时持续向颜色详细信息窗口实时推送最新像素颜色信息。

## 十九次增强记录（全编辑器撤销 / 还原功能）
1. **分层结构共享历史栈（[UndoHistoryManager.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/UndoHistoryManager.cs)）**：
   - 新增 `ImagePixelSnapshot`（非裁剪操作间复用同一引用，零像素拷贝；裁剪后旧数组不可变，100% 无损恢复 HDR 与原 SDR 层）、`EditorStateSnapshot`（笔迹 `InkStroke.Clone()`、矢量深拷贝与 `UltraHdrSdrLayerSettings` 独立副本）及泛型 `UndoHistoryManager<TSnapshot>`（容量上限 50 步，超限自动淘汰最旧快照，提供 `HistoryChanged` 状态通知）。
2. **工具栏按钮与快捷键（[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)、[ColorSampler.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorSampler.cs)）**：
   - 在工具栏最左侧新增与右侧“打开”/“保存”一致的原生 `CommandBar`（`Margin="2,0,0,0"`、`IsDynamicOverflowEnabled="False"`、`DefaultLabelPosition="Collapsed"`、`OverflowButtonVisibility="Collapsed"`）+ `AppBarButton` 样式的 `UndoButton`（`&#xE7A7;`）与 `RedoButton`（`&#xE7A6;`），显式设置 `Width="44" MinWidth="0"` 覆盖默认 `68 DIP` 宽度以还原 `40 × 40` DIP 视觉尺寸与对称间距（主工具栏 `StackPanel` 设为 `Padding="0,0,2,0"`），后接垂直分割线（并移除冗余的 `SunValleyToolbarActionButtonStyle`），无法撤销/还原时自动禁用。
   - 接入 `Ctrl+Z`（撤销一步）、`Ctrl+Shift+Z` / `Ctrl+Y`（还原一步），扩展 `ShortcutKeyDeduplicator` 支持 `shiftDown` 修饰键维度避免 `Ctrl+Z` 与 `Ctrl+Shift+Z` 误去重；文字编辑态与输入框内保留原生文本撤销不拦截。
3. **全编辑入口接入（[AnnotationOverlayControl.xaml.cs](file:///e:/source/MicroWinUIScreenshots/AnnotationOverlayControl.xaml.cs)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：
   - 覆盖干笔迹/荧光笔绘制、橡皮擦单次拖动合并、清除全部、裁剪、SDR 层调节（400ms 延迟合并滑块），以及矢量标注的创建、文字新建/编辑/删除、移动、8 把手缩放、圆角弧线拖动、箭头 3 把手调整、字号把手缩放、删除选中标注与参数面板样式修改。
4. **新增 `18. UndoRedoHistoryTests` 自测（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：验证历史栈状态机与容量淘汰、非裁剪结构共享与裁剪 HDR/SDR 无损回退、以及 `Ctrl+Z` / `Ctrl+Shift+Z` 修饰键去重隔离。

## 二十次修复记录（铅笔绘制与松手透明度一致 + 修复 `TableTransferEffect` 双重反预乘 Bug）
1. **根因**：
   - Direct2D `TableTransferEffect` 原生接收并输出 Premultiplied Alpha，[Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs) 此前在 5 处 `TableTransferEffect` 外层额外包裹了 `UnPremultiplyEffect` + `PremultiplyEffect`，导致低 Alpha 铅笔像素被双重反预乘/再预乘（彩色通道爆表截断为 1.0、透明度塌陷为 $a^2$）；同时 `BuildLinearHighlighterFilterEffect` 中 `ColorMatrixEffect` 需设为 `AlphaMode = CanvasAlphaMode.Straight`。
   - 铅笔绘制阶段走 DirectInk 8-bit 湿墨水（SDR sRGB 混合 / HDR DWM `UNORM_SRGB` 硬件混合），与松手后的 Win2D FP16 线性干墨水管线割裂，造成透明度与亮度跳变。
2. **修复**：
   - **[Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs)**：移除全部 5 处 `TableTransferEffect` 外层多余的 `UnPremultiplyEffect` / `PremultiplyEffect`，`BuildLinearHighlighterFilterEffect` 中 `ColorMatrixEffect` 改为 `AlphaMode = CanvasAlphaMode.Straight`；新增 `LiveInkOverlayMode.SourceOverLinear` 与 `UpdateLiveSourceOverInkMask` / `ClearLiveInkOverlay`，在 `RenderToSession` 中新增可选 `liveSourceOverInkBgra` / `liveSourceOverWhiteGain` 纯 GPU 线性 Source-Over 合成图（保留 HDR > 1.0 高光）。
   - **[StencilSnapHelper.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/StencilSnapHelper.cs)**：新增 `CreateInvisibleWetInkAttributes` 与 `ConvertWetStrokeToDryPencil`，并扩展 `ComputeTipSupportRadius`、`TrySnapPointToRuler`、`TrySnapPointToProtractor` 支持 `PenTipShape.Circle`（L2 范数精确外切）。
   - **[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)**：铅笔工具统一接入隐身湿墨水（优先从 `MainInkToolbar.InkDrawingAttributes` 读取真实铅笔属性防 `Opacity = 0.0` 自污染）+ Win2D 纯 GPU 实时预览 + 圆形笔尖标尺/量角器外切磁吸 + 松手提交同一条 `InkStroke`（Single Source of Truth）。
3. **新增 `17G` 专项测试（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：验证白/灰/橙/深蓝 4 色铅笔 GPU 干墨水 vs CPU 保存路径（最大误差 `0.00833`）、实时预览 vs 松手干墨水（HDR 1000 nits 高光/暗区/半透明底图，最大误差 `0.00781`）、圆形笔尖 45° 标尺/量角器外切精度及 `ConvertWetStrokeToDryPencil` 透明度保留；同步规避 UWP `Kind == Pencil` 禁止写入 `PenTip` / `PenTipTransform` 的 `E_INVALIDARG` 限制。

## 二十一次增强记录（`Ctrl + + / - / 0` 平滑动画缩放）
1. **新增纯数学与键位识别辅助类（[ZoomHelper.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ZoomHelper.cs)）**：支持主键盘 `=`/`+`（`0xBB`）、小键盘 `+`（`Add`）、主键盘 `-`（`0xBD`）、小键盘 `-`（`Subtract`）、主键盘/小键盘 `0`；提供等比步进（`1.2x`）、`100%` 附近/跨过自动吸附、边界 `[0.1f, 5.0f]` 夹紧及视口中心内容锚点偏移计算。
2. **接入平滑缩放与连续按键累加（[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：在 `HotkeyMessageFilter.MapVirtualKey` 与 `HandleShortcutKey` 中接入 `Ctrl + +`（兼容 `Ctrl + =` / `Ctrl + Shift + =`）、`Ctrl + -`、`Ctrl + 0`，调用 `MainScrollViewer.ChangeView(..., disableAnimation: false)` 呈现与鼠标滚轮一致的原生平滑缩放动画，并维持连续快按目标累加不丢步（文字编辑态、输入框及弹窗打开时不拦截）。
3. **扩充 `16G` 自测（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：覆盖键位识别、步进/吸附/夹紧/重置与视口中心锚点保持验证；补充修复 `ScrollViewer.ZoomFactor` 在 `1.0f` 附近浮点误差（如 `0.99999994f` / `1.0000001f`）误触发跨界吸附死区导致 `Ctrl+0` 后首次 `Ctrl++` / `Ctrl+-` 失效的问题。

## 二十二次性能优化记录（SDR 层调参纯 GPU 零分配实时管线 + CPU 多核 LUT 加速）
1. **根因**：此前拖动 SDR 层滑块时，每帧在 UI 线程调用单线程 CPU `BuildUltraHdrSdrBaseLinearRgba` + `PackLinearStraightToFp16Premul` 并反复销毁/重建整幅 `CanvasBitmap`（4K 下单帧分配超 200 MB 并伴随 66 MB 纹理上传），同时在 `InvalidateCachedSdrBase` 中错误销毁了取色放大镜 SwapChain 资源，导致严重卡顿。
2. **优化**：
   - **[Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs)**：新增纯 GPU 零分配 SDR 层调色管线（`RenderUltraHdrSdrBaseOnGpu` / `RenderUltraHdrSdrBaseOnGpuCached`），合并 HDR 高光滚降 + 曝光 EV + sRGB 对比度为单张 2048 项 LUT，配合 BT.709 饱和度矩阵与静态 `SoftRollOff090Lut` 柔和滚降，复用 `_sdrBaseRt` 并在重绘时自动失效干墨水静态底图缓存。
   - **[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)**：分离 `_cachedOriginalSdrGpuBitmap`（仅像素源变动时上传一次）与调色脏标记 `_isSdrPreviewDirty`；`InvalidateCachedSdrBase(bool invalidateOriginalTexture = false)` 仅在像素源变动时释放原 SDR 纹理，不再在调参期间销毁取色器资源。
   - **[ImageEditorPipeline.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ImageEditorPipeline.cs)** & **[ColorMath.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ColorMath.cs)**：为 CPU 保存/取色路径引入 4096 项 sRGB/线性插值 LUT 与 `Parallel.For` 按行多核并行。
3. **新增 `11E` 专项测试（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：验证 HDR 源与原 SDR 源纯 GPU 调色 vs CPU 精度（误差 `0.00008` / `0.00037`，并在对比度模式下保留纯白 `1.0` 不发灰）、复用 `_sdrBaseRt` 时干笔迹叠加缓存正确刷新，以及 4K (`3840×2160`) 连续 30 帧平均耗时 **`2.17 ms/帧`**。

## 二十三次增强记录（SDR 层支持跟随系统 SDR 白点基准与保护 SDR 不变模式）
1. **模型与撤销快照（[ImageModels.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageModels.cs)、[UndoHistoryManager.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/UndoHistoryManager.cs)）**：新增 `SdrReferenceWhiteMode`（默认 `SystemSdrWhite` 跟随当前 Windows HDR 显示器系统 SDR 内容亮度，非 HDR 屏回退 `203 nits`；可选 `Standard203Nits`）与 `PreserveSdrUnchanged`（默认 `true`，`[0, 1]` 内 1:1 恒等不变，超出 `1.0` 直接截切，纯白严格 `255`），默认滚降膝点调整为 `0.95f`（范围 `0.50 ~ 1.00`）。
2. **CPU / GPU 管线与 UI 联动（[ImageEditorPipeline.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ImageEditorPipeline.cs)、[Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs)、[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：
   - 新增 `ResolveSdrReferenceWhiteNits`，统一贯穿预览、取色与导出；保护 SDR 不变模式在无曝光/对比度/饱和度调整时仅需单次 GPU Pass。
   - 「SDR 层」Flyout 新增「SDR 参考白点」原生 `RadioButton` 单选组（实时显示当前系统 SDR 亮度 nits，规避 `AppBarButton.Flyout` 内嵌 `ComboBox` 弹层不可选问题，并在禁用时在标题说明原因）与「保护 SDR 不变（不压暗亮部）」复选框；显示器色彩状态变动时同步联动刷新。
3. **新增 `11F` 专项测试（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：验证 `160 nits` 系统 SDR 亮度下 `160 nits` 纯白映射为精确 `1.0`、SDR 彩色零变色、GPU vs CPU 误差 `< 0.002`、`203 nits` 标准切换、膝点 `0.95` 滚降以及撤销快照克隆/比对一致性。

## 二十四次增强记录（矢量工具参数面板布局优化与矩形/椭圆独立填充颜色）
1. **宽度统一修复裁切（[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)）**：将 `RectToolPanel`、`EllipseToolPanel`、`ArrowToolPanel` 宽度统一扩至 `292`（与 `TextToolPanel` 一致），彻底修复右侧“自定义颜色”按钮显示不全。
2. **重排面板与独立填充色（[VectorAnnotations.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/VectorAnnotations.cs)、[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：
   - `VectorAnnotation` 新增 `FillColor` 与 `EffectiveFillColor`（`Clone()` 同步保留）；`DrawRectangleAnnotation` 与 `DrawEllipseAnnotation` 在填充模式下先填充 `EffectiveFillColor` 再绘制 `StrokeColor` 边框线条。
   - 矩形/椭圆参数顺序调整为：线条粗细 → 线条颜色 →（圆角大小）→ 填充开关 → 填充颜色（未勾选填充时自动禁用并置灰）。
   - 箭头和线段工具参数顺序调整为：线条粗细 → 颜色 → 箭头样式 → 箭头方向 → 线条和箭头圆角。
   - 抽取通用 `SetColorSwatchesPanelEnabled` 复用文字描边与图形填充色板启用控制。
3. **扩充 `15. VectorAnnotationsTests`（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：新增双色填充圆角矩形与双色填充椭圆像素渲染及 `Clone()` 保留 `FillColor` 断言。
4. **修复参数面板缺少圆角（[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml)）**：为 `VectorToolFlyoutPresenterStyle` 添加 `BasedOn="{StaticResource DefaultFlyoutPresenterStyle}"` 与 `CornerRadius="{ThemeResource OverlayCornerRadius}"`，恢复 SunValley 默认圆角、边框与阴影。

## 二十五次增强记录（墨迹与矢量标注统一图层顺序 Z-Order）
1. **新增统一图层合批规划器（[LayerOrderHelper.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/LayerOrderHelper.cs)）**：按全局递增 `ZOrder` 对非空笔迹与可见矢量标注稳定排序并合并相邻同类型批次（相邻同色荧光笔合批、夹杂矢量或其他笔迹时自动拆批），提供 `IsAllVectorsAboveAllStrokes` 判断是否可走静态底图缓存 + 顶层矢量局部脏区增量合成；兼容无 `strokeZOrders` 的旧调用行为。
2. **扩展模型与撤销快照（[VectorAnnotations.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/VectorAnnotations.cs)、[UndoHistoryManager.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/UndoHistoryManager.cs)）**：`VectorAnnotation` 新增 `ZOrder`（`Clone` 同步保留），`EditorStateSnapshot` 新增 `StrokeZOrders` 并与 `Strokes` 深拷贝隔离同步。
3. **打通全链路按 ZOrder 交错合成（[ImageEditorPipeline.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ImageEditorPipeline.cs)、[Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs)、[MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)）**：
   - CPU 32-bit 浮点 HDR/SDR 保存与取色管线及 GPU 干墨水合成管线统一改用 `LayerOrderHelper.BuildBatches` 逐批渲染；`CompositeDryInkOnGpuCached` 在存在交错图层时复用显存缓冲按序合成并清空旧增量缓存标记，非交错态完整保留原有 `< 65%` 局部脏区极速缓存。
   - `MainPage` 维护全局 `_dryStrokeZOrders` 与 `_nextLayerZOrder`，覆盖新建笔迹/矢量标注、橡皮擦按 `Selected` 索引同步删除、清空/打开新文档重置以及撤销/还原恢复。
4. **新增 `19. LayerZOrderTests` 自测（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**：验证合批与交错拆分、HDR/SDR 交错渲染像素精度、GPU 缓存交错切换零残留、橡皮擦索引同步及撤销快照保留 `ZOrder`。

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

## 二十六次增强记录（组件抽取、真无缝跨屏 HDR/SDR 截图工具与托盘 XAML Island 右键菜单）
1. **抽取共享核心组件并重构独立编辑器实现复用**：
   - 新增 [ToolSettingsModel.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ToolSettingsModel.cs)（统一矢量与墨迹默认参数、色板与工厂方法）；
   - 新增 [EditorDocumentSession.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/EditorDocumentSession.cs)（无 UI 依赖，封装干笔迹、`ZOrder`、矢量标注、橡皮擦同步、裁剪平移、撤销/还原及 `ExportSubRegion` 子区域切割导出）；
   - 新增 [SharedEditorStyles.xaml](file:///e:/source/MicroWinUIScreenshots/Rendering/SharedEditorStyles.xaml) 并在 [App.xaml](file:///e:/source/MicroWinUIScreenshots/App.xaml) 合并（统一 SunValley 工具栏按钮与圆角 Flyout 样式）；
   - 新增 [ImageSaveHelper.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageSaveHelper.cs)（复用多格式保存对话框与 HDR/SDR 剪贴板写入）；
   - 重构 [MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml) 与 [MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs) 委托共享组件，并新增 `LoadSessionFromScreenshot` 接收截图移交的未展平图像与全量标注。
2. **扩展 Win2D 视口偏移与实时 GPU 切片渲染（[Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs)）**：新增 `viewportOffsetPx` 与 `strokeScaleX/Y` 参数、`UpdateLiveHighlighterMaskForSlice` / `UpdateLiveSourceOverInkMaskForSlice` 及 `RenderSliceToPanel(..., afterRenderOverlay)`，支持每屏独立 HDR/SDR 切片窗口在同一会话内渲染全局跨屏笔迹/荧光笔 Multiply/矢量与选区 UI。
3. **多屏拓扑探测与 WGC 全虚拟桌面静默捕获**：
   - 新增 [DisplayMonitorTopology.cs](file:///e:/source/MicroWinUIScreenshots/Capture/DisplayMonitorTopology.cs)（`EnumDisplayMonitors` + `GetDpiForMonitor` + `QueryDisplayConfig` 按 `HMONITOR` 探测每屏真实 HDR/WCG 状态与 `SdrWhiteLevelInNits`）；
   - 新增 [WgcFullScreenCapturer.cs](file:///e:/source/MicroWinUIScreenshots/Capture/WgcFullScreenCapturer.cs)（沿用 `CreateForMonitor(IntPtr.Zero)` 静默抓取全虚拟桌面 FP16 大图，兼容异形多屏布局与系统空洞行为，按屏零拷贝切片）。
4. **真无缝跨屏截图覆盖层与悬浮工具栏**：
   - 新增 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs)（每屏全屏无边框置顶 Win2D 切片窗体，同一会话渲染选区暗罩/框/8 把手/尺寸角标/矢量控制框与 WYSIWYG 文字选区及闪烁光标）；
   - 新增 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) / `.cs` 与 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs)（Acrylic + 圆角浮窗，左侧含 2×3 六点抓手支持跨屏平滑拖动）；
   - 新增 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs)（全工具无缝跨屏编辑、复制、保存与移交独立编辑器）。
5. **托盘图标 + XAML Island 现代化右键菜单（无全局快捷键）**：
   - 新增 [TrayContextMenuWindow.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayContextMenuWindow.cs) 与 [TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs)（原生 SunValley `MenuFlyout`：截图、编辑工具、退出），更新 [Program.cs](file:///e:/source/MicroWinUIScreenshots/Program.cs) 默认托盘常驻并兼容 `--editor` 与直接传图片路径参数。
6. **新增 `20. CrossScreenScreenshotTests` 自测（[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)）**。
7. **修复光标未恢复与使用工具后悬浮工具栏被遮挡**：
   - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 补充 `PointerExited`/`Dispose` 恢复默认箭头光标，新增 `LockZOrderBelowPopups` 并覆写 `WndProc` 拦截 `WM_WINDOWPOSCHANGING` 附加 `SWP_NOZORDER`、`WM_ACTIVATE` 置顶浮窗；
   - 在 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) / `.cs`、[TrayContextMenuWindow.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayContextMenuWindow.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 中显式重置 `CoreWindow.PointerCursor = Arrow` 并新增 `EnsureFloatingWindowsOnTop()` 始终保持工具栏/取色浮窗/详情窗置顶在全屏覆盖窗之上。
8. **对齐手柄细节与工具栏视觉规范**：
   - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 将矩形圆角控制器统一为与独立编辑器一致的 4 角外侧四分之一圆弧（`CornerArcTL/TR/BR/BL` 偏移 `18s`、半径 `12s`）及向内对角投影拖拽算法；
   - 在 [AnnotationOverlayControl.xaml.cs](file:///e:/source/MicroWinUIScreenshots/AnnotationOverlayControl.xaml.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 移除新建空文本框宽/高硬编码，统一使用 `MeasureTextSize` 保证创建与拖动后形状一致；
   - 修复截图模式下未输入文字时拖动缩放把手误触发 `CommitTextEditingIfActive()` / `LostFocus` 删除空文本框的问题（优先命中缩放把手、拖动期间忽略失焦、松手恢复 IME 焦点）；
   - 在 [SharedEditorStyles.xaml](file:///e:/source/MicroWinUIScreenshots/Rendering/SharedEditorStyles.xaml) 新增 `SunValleyToolbarActionButtonStyle`（禁用态无底色、保持 `40×40 + 4 DIP` 均匀间距）；在 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) / `.cs` 缩小 6 点抓手圆点至 `2.2px` 并增大左右边距、移除悬停变色、将撤销/重做移至抓手右侧并应用统一样式；在 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs) 按实测 `MeasureDesiredLogicalSize()` 与保底 `778 DIP` 计算物理宽度，彻底消除右侧按钮裁切。
9. **工具栏居中对齐、消除右侧多余空白与光标防抢改**：
   - 在 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) / `.cs` 将 `ToolbarRootBorder` 设为 `Left`/`Top` 并监听 `SizeChanged` 触发 `ContentSizeChanged`；以 `handledEventsToo: true` 在工具栏与弹出参数面板内稳定维持 `Arrow` 光标（6 点抓手外），并新增 `GetEffectiveRasterizationScale()`；
   - 在 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs) 移除硬编码 `778 DIP` 撑宽，按内容真实尺寸 × `RasterizationScale` 动态贴合宽高，并将工具栏改为相对选区水平居中（按锚点屏幕夹紧）；
   - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 中当指针位于悬浮工具栏上时跳过覆盖窗的 `UpdateHoverCursor`，并在拖拽结束松手时立即刷新画布光标。
10. **彻底统一组件复用、修复截图画笔光标/取色器外观/文本框移动**：
    - 新增共享交互几何与光标规范类 [AnnotationInteractionGeometry.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/AnnotationInteractionGeometry.cs)，统一 `ComputeTextVisualFrame`、`HitTestTextZone`（`None`/`Interior`/`BorderMove`）、`IsPointOverTextResizeThumb`、`FindTopTextHit`、`GetRectCornerArcCenters`/`HitTestRectCornerArcs` 与 `GetDefaultInkOrEraserCursor()`（`Arrow`）；
    - 重构 [AnnotationOverlayControl.xaml.cs](file:///e:/source/MicroWinUIScreenshots/AnnotationOverlayControl.xaml.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 调用同一份共享几何，彻底修复截图模式画笔/橡皮错误十字光标，补全文字悬停对称控制框、边框拖动移动（编辑态同步 `ImeTextBox` 且保护焦点不误失焦）、内部点击编辑、右下角缩放把手调字号与空文本框不连续新建；
    - 在 [SharedEditorStyles.xaml](file:///e:/source/MicroWinUIScreenshots/Rendering/SharedEditorStyles.xaml) 抽取 `ColorPickerFlyoutPresenterStyle`；[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml) 与 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 共同复用同一套 `FlyoutPresenter` 外框与样式，移除截图取色浮窗多余的 Acrylic 背景和硬编码 `248×366` 尺寸，改为按实际测量尺寸 × `RasterizationScale` 自适应贴合；
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 将 `_imeTextBox` 设为 `IsHitTestVisible = false` 避免拦截边框拖动，并使用共享 `ComputeTextVisualFrame` 渲染对称文字控制框与右下角把手；
    - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `20E` 单元测试校验共享几何与光标规则。
11. **修复截图模式文本工具渲染缺陷与调字号卡顿**：
    - 在 [SharedEditorStyles.xaml](file:///e:/source/MicroWinUIScreenshots/Rendering/SharedEditorStyles.xaml) 抽取共享 `InlineEditorTextBoxStyle`（新增 `UseSystemFocusVisuals="False"` 与 `IsSpellCheckEnabled="False"` 根治系统聚焦框穿透），[AnnotationOverlayControl.xaml](file:///e:/source/MicroWinUIScreenshots/AnnotationOverlayControl.xaml) 与 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 统一复用；`_imeTextBox` 固定轻量 `FontSize = 14` 杜绝 RichEdit 字体重建卡顿；
    - 在 [Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs) `CompositeDryInkOnGpuCached` 局部脏区恢复背景时使用 `CanvasBlend.Copy`，防止透明/空洞区域旧文字残影；
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 新增 `ResolveSliceColorInfo` 避免 SDR 屏误走 `HdrToneMapEffect`；修复 `ToOverlayVector4` 为 Straight Alpha 消除 HDR 选区二次预乘发黑；文字控制框改为实线并对齐强调色+白描边光标、显式 `maxW` 以及拖拽数值角标；
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 为字号拖拽增加按住偏移防跳变、VSync 帧合并（高频 `PointerMoved` 不再同步 `MeasureTextSize`）、拖拽期冻结 IME 与隐藏光标选区，并补全编辑态点击文字内部精确跳转光标位置；`PushLiveInkPreviewToAllScreens` 与 `GetSelectedAnnotationOfKind` 同步复用单屏色彩判定与编辑态优先；
    - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `20F` 自测验证透明底增量文字缩放/移动零残影与 4K 连续 30 帧调字号耗时基准。
12. **修复截图模式文本工具无法输入文字、聚焦失效与打字不撑大文本框**：
    - 根因：`_imeTextBox` 误设 `IsHitTestVisible = false` 导致 UWP `Control.Focus()` 恒返回 `false`；无边框 `WS_EX_TOOLWINDOW` 未将 Win32 前台激活与 `SetFocus` 同步到 XAML Island 子桥接窗口；`ImeTextBox_LostFocus` 误触发提交中断编辑。
    - 在 [Win32API.cs](file:///e:/source/MicroWinUIScreenshots/Win32API.cs) 与 [IslandForm.cs](file:///e:/source/MicroWinUIScreenshots/IslandForm.cs) 新增 `FocusXamlIsland()`（`SetForegroundWindow` + `Activate` + `xamlHost.Focus()` + `SetFocus(GW_CHILD)`）。
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 恢复 `_imeTextBox.IsHitTestVisible = true` / `IsTabStop = true`，视觉树采用 `_swapChainPanel`（底）→ `_imeTextBox`（中）→ 全屏透明 `inputLayer`（顶，接管鼠标不抢焦点），新增同步+异步双保险 `FocusImeTextBoxCore()`，并将 `GotFocus`/`LostFocus` 对齐独立版仅控制光标闪烁。
    - 在 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 增加 `TextConfigPanelClosed` 回焦、`OnImeFocusChanged`、`StartAsync` 启动激活鼠标所在屏及 `PointerReleased` 保持编辑态焦点。
13. **修复截图模式右键取消透传下层窗口**：
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 中拦截 `WM_CONTEXTMENU`（`0x007B`）与 `RightTapped`；右键按下时不再立即销毁窗口，而是通过 `_isRightButtonCaptured` 捕获并吞掉完整的右键按下→抬起周期，在 `PointerReleased` 完成消费后通过 `BeginInvoke` 延迟至下一消息循环再执行 `OnScreenRightClicked()`，防止 `WM_RBUTTONUP` / `WM_CONTEXTMENU` 透传给下层桌面或第三方应用弹出右键菜单；补充 `PointerCanceled` 与 `PointerCaptureLost` 安全复位。
14. **对调截图圆珠笔/铅笔图标 & 抽取共享自定义颜色色板组件**：
    - 在 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) 对调 `BallpointToolButton`（`&#xED64;`）与 `PencilToolButton`（`&#xED63;`）的图标；
    - 新建共享辅助类 [ColorSwatchPanelHelper.cs](file:///e:/source/MicroWinUIScreenshots/ColorSwatchPanelHelper.cs)，统一 `22×22` 预设色板圆点 + `24×22` 自定义颜色按钮（内嵌 UWP `ColorPicker` Flyout）、高亮边框与禁用状态；
    - 重构 [MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs) 与 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 共同复用，补齐截图工具全部 10 个色板面板的自定义颜色入口，并跟踪 `_openColorPickerCount` 维持 `IsFlyoutOpen` 与默认箭头光标。
15. **截图悬浮工具栏全面接入原生 UWP `InkToolbar`**：
    - 在 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) 中引入隐藏 1×1 `HiddenInkCanvas` 与原生 `InkToolbar`（`InkToolbarBallpointPenButton` / `InkToolbarPencilButton` / `InkToolbarHighlighterButton` / `InkToolbarEraserButton` + 占位取消高亮按钮 `ExternalToolPlaceholderButton`），使动态着色笔图标和原生参数菜单与独立编辑器 100% 一致；
    - 在 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 实现与外部工具的双向互斥同步、原生 `Flyout` 防裁切（`ShouldConstrainToRootBounds = false`）、弹出层光标保持（`VisualTreeHelper.GetOpenPopupsForXamlRoot`）以及 `CreateScaledInkDrawingAttributes` 属性导出；
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 中优先通过 `CreateScaledInkDrawingAttributes` 获取原生 `InkToolbar` 调出的颜色、粗细与不透明度进行跨屏 GPU 实时预览与保存。
16. **放大版左上角分辨率栏集成 HDR/SDR 预览切换 & 修复 Flyout 拖出松手卡死**：
    - 新建 [ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs)（Acrylic 圆角无焦点浮窗）：将选区左上角分辨率栏放大为 `14px Consolas SemiBold`，并在右侧集成 `HDR / SDR` 双态分段切换按钮；
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 移除旧 Win2D 静态死画角标，接入 `PreviewSdrLayer` 纯 GPU 零分配 SDR 层预览管线（跟随系统 SDR 白点、保护 SDR 不变）；在 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 完成选区定位、实时笔迹 `gain`、取色器与详情窗全链路联动；
    - 在 [Win32API.cs](file:///e:/source/MicroWinUIScreenshots/Win32API.cs) 新增 `ReleaseCapture` / `GetAsyncKeyState`；新建共享组件 [FlyoutDragCaptureGuard.cs](file:///e:/source/MicroWinUIScreenshots/FlyoutDragCaptureGuard.cs)（本进程 `IMessageFilter` 即时拦截 + 按下时才启动的 30ms 物理左键守护定时器，递归 `Thumb.CancelDrag()` + `ReleasePointerCaptures()` + `Win32API.ReleaseCapture()`），并接入 [MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs) 与 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 全局根治 Flyout 内控件拖出松手后卡死。
17. **修复分辨率栏双边框/显示不全、工具栏避让重叠 & 自定义颜色 Flyout 无法收回**：
    - 在 [ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs) 改为无约束 `Measure(PositiveInfinity, PositiveInfinity)` 计算真实所需尺寸并移除内层 XAML 边框（仅留 DWM 原生圆角边框），新增 `CurrentScreenBounds` 与 `BoundsUpdated` 事件；
    - 在 [AnnotationInteractionGeometry.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/AnnotationInteractionGeometry.cs) 新增 `ComputeNonOverlappingToolbarRect` 多候选防重叠避让算法，接入 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs)，并在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `20G` 单元测试验证 4 种极限场景零重叠；
    - 在 [ColorSwatchPanelHelper.cs](file:///e:/source/MicroWinUIScreenshots/ColorSwatchPanelHelper.cs) 改用 `AttachedFlyout` + `Click` 手动切换开合（点击同组色点自动收回），在 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 增加 `_activeCustomColorFlyout` 追踪、点击父参数面板（排除自定义按钮自身）/工具栏/画布与按 `Esc` 逐级收回。
18. **彻底修复点击父级参数面板无法收起自定义颜色面板**：
    - 根因：无激活 XAML Island 悬浮窗（`ScreenshotToolbarWindow`）中，父级工具参数面板与嵌套的“自定义颜色” `Flyout`（`ShouldConstrainToRootBounds = false`）分别托管在两个独立的 Win32 顶层窗口（`Xaml_WindowedPopupClass`）内，点击父面板时 UWP 既不触发 Light-Dismiss，也未可靠将 `PointerPressed` 冒泡至父面板。
    - 修复：
      - 在 [Win32API.cs](file:///e:/source/MicroWinUIScreenshots/Win32API.cs) 新增 `EnumThreadWndProc`、`EnumThreadWindows`、`GetCurrentThreadId`、`IsWindowVisible`、`IsChild`；
      - 在 [ColorSwatchPanelHelper.cs](file:///e:/source/MicroWinUIScreenshots/ColorSwatchPanelHelper.cs) 增加 `onCustomFlyoutOpening` 回调，并使用 `Stopwatch` 对刚被外部点击关闭后的同一次 `customBtn.Click` 做 `250ms` 防抖，避免点击按钮本身“先关又重开”；
      - 在 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 新增本线程 `CustomColorOutsideClickFilter`（`IMessageFilter` 监听 `WM_LBUTTONDOWN` / `WM_NCLBUTTONDOWN`），在 `Opening`→`Opened` 期间通过 `EnumThreadWindows` 可见窗口差集精确定位颜色面板 HWND；点击非颜色面板区域时在高优先级派发 `DismissActiveCustomColorFlyout()`（双保险：`flyout.Hide()` + 子树匹配强置 `popup.IsOpen = false`），同时返回 `false` 保留父面板正常交互。
19. **优化工具栏与分辨率悬浮栏在选区上方的垂直堆叠避让**：
    - 在 [AnnotationInteractionGeometry.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/AnnotationInteractionGeometry.cs) 的 `ComputeNonOverlappingToolbarRect` 中检测 `isAvoidAboveSelection`（`avoidRectPx.Value.Top < selectionPx.Top`）：当分辨率悬浮栏位于选区上方且工具栏也需要向上避让时，优先垂直堆叠放置在分辨率栏正上方水平居中（`a.Top - barH - gap`）；若上方空间不足则优先退至选区底部内侧，避免与分辨率栏处于同一水平行；极端矮屏最后才回退水平左右避让。
    - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 扩充 `20G` 自测至 7 种边界场景，严格断言上方充裕场景 `placed.Bottom <= avoid.Top - gap`、顶部仅够分辨率栏时退至选区底部内侧且全部零重叠。
20. **去除悬浮工具栏与分辨率栏 DWM 窗体阴影 & 彻底修复取色器移动抢夺置顶闪烁**：
    - 经本机 Win11 实测确认，`DWMWCP_ROUND (2)` 会强制绘制 DWM 外围大投影（且 `DWMNCRP_DISABLED` 无法消除）；改为 `DWMWCP_DONOTROUND (1)` + `Backdrop = SystemBackdrop.None`（保留 `DwmExtendFrameIntoClientArea(MARGINS(-1))` 透明底），由 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) 与 [ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs) 的 XAML 根 `Border` 绘制 `CornerRadius="8"`、单层 `1px` `SurfaceStrokeColorFlyoutBrush` 边框与 `AcrylicBackgroundFillColorDefaultBrush` 背景，实现零阴影、平滑圆角与单层边框。
    - 在 [Win32API.cs](file:///e:/source/MicroWinUIScreenshots/Win32API.cs) 新增 `GW_HWNDPREV`、`BeginDeferWindowPos`、`DeferWindowPos`、`EndDeferWindowPos`；
    - 在 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs)、[ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs) 与 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 中，窗口已可见后的移动/调尺寸统一附加 `SWP_NOZORDER`（不再每次移动都触碰 `HWND_TOPMOST`）；
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 将 `EnsureFloatingWindowsOnTop()` 改为固定层级 `放大镜 > 颜色详情窗 > 工具栏 > 分辨率栏` + `IsFloatingZOrderValid` 预检 + `BeginDeferWindowPos` 原子提交（失败时按从顶向下链式回退），并移除取色器移动期间与详情窗已显示时的冗余置顶调用。
21. **零 DWM 阴影下恢复真·实时圆角 Acrylic 毛玻璃背景**：
    - 根因：UWP `AcrylicBackgroundFillColorDefaultBrush` 在 `WS_EX_NOACTIVATE` 无激活浮窗下会自动降级为纯色 `FallbackColor`，且未开启 `DWMWA_USE_HOSTBACKDROPBRUSH` 时 Win32 窗口不向 Composition 开放窗口后方画面采样。
    - 修复：在 [App.manifest](file:///e:/source/MicroWinUIScreenshots/App.manifest) 注册 `GaussianBlurEffect`；在 [Win32API.cs](file:///e:/source/MicroWinUIScreenshots/Win32API.cs) 新增 `DWMWA_USE_HOSTBACKDROPBRUSH = 17`；新建共享 [CompositionRoundedAcrylicHelper.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/CompositionRoundedAcrylicHelper.cs)（`CreateHostBackdropBrush` + `GaussianBlurEffect(26f)` + 内缩 `0.5px` 圆角 `CompositionGeometricClip` + 主题感知半透明 Tint，失败自动纯色兜底）；在 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs)、[ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs) 与 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) / `.cs` 中启用 `DWMWA_USE_HOSTBACKDROPBRUSH = 1` 并挂载共享辅助类，实现零阴影、抗锯齿圆角、单层边框与永不失焦降级的实时毛玻璃效果。
    - 浅色发灰修复：在 [App.manifest](file:///e:/source/MicroWinUIScreenshots/App.manifest) 补注册 `ColorSourceEffect` 与 `BlendEffect`；将 [CompositionRoundedAcrylicHelper.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/CompositionRoundedAcrylicHelper.cs) 升级为 Windows 11 原生 `BlendEffect(Luminosity)` 提亮管线（浅色高明度 `ARGB(212, 248, 248, 248)` + 25% 纯白补亮，深色 `ARGB(192, 38, 38, 38)` + 16% 深色 Tint），监听 `UISettings.AdvancedEffectsEnabledChanged` 与 `ColorValuesChanged`，降级时切为 100% 不透明纯白 `#FFFFFFFF`（深色 `#FF2C2C2C`）。
22. **Windows 10（2004 / Build 19041+）兼容性加固**：
    - 在 [IslandForm.cs](file:///e:/source/MicroWinUIScreenshots/IslandForm.cs) 根据 `DWMWA_SYSTEMBACKDROP_TYPE` / `DWMWA_MICA` 返回值检测系统材质是否真正生效（Windows 11 保持零变化）；不支持系统材质（如 Windows 10）且 `Backdrop != SystemBackdrop.None` 时，为主窗口和颜色详情窗自动应用并随主题联动更新实色背景（深色 `#FF202020` / 浅色 `#FFF3F3F3`），避免 Win10 黑底或异常透底闪黑；
    - 在 [WgcFullScreenCapturer.cs](file:///e:/source/MicroWinUIScreenshots/Capture/WgcFullScreenCapturer.cs) 泛化 `CreateItemForMonitor(IntPtr hMonitor)` 并抽取 `CaptureSingleItemFrameAsync`，在主路径 `CreateForMonitor(IntPtr.Zero)` 失败或返回空项时自动回退为按 `topology.Monitors` 逐 `HMONITOR` 捕获并拼接到全虚拟桌面 FP16 大图。
23. **修复 Windows 10 托盘菜单向下越界与截图/编辑工具首次调用 Win2D 崩溃**：
    - 根因：
      1. `TrayContextMenuWindow` 调用 `_menuFlyout.ShowAt(_anchorGrid, new Point(0, 0))` 带 `Point` 重载，在 Win10 UWP 中会忽略 `Placement = TopEdgeAlignedLeft` 强制向下弹出，掉出任务栏下方屏幕外面；
      2. `dumpbin /EXPORTS` 确认 `msvcp140_app.dll`、`vcruntime140_app.dll`、`vcruntime140_1_app.dll` 全是 Forwarder DLL，转发至桌面版 `msvcp140.dll`、`vcruntime140.dll`、`vcruntime140_1.dll`；裸机 Win10 缺少新版 VC++ x64 运行库时，首次调用 `CanvasDevice.GetSharedDevice()` 即崩溃；
    - 修复：
      - 在 [Win32API.cs](file:///e:/source/MicroWinUIScreenshots/Win32API.cs) 新增 `RECT` 与 `GetWindowRect`；
      - 重构 [TrayContextMenuWindow.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayContextMenuWindow.cs)：改用无 `Point` 重载 `_menuFlyout.ShowAt(_anchorGrid)` 并按屏幕象限动态设定 `Placement` 与安全锚点坐标，同时在 `Opened` 通过 `EnumThreadWindows` 差集 + `GetWindowRect` 将越界菜单精准钳制回工作区可见范围内；
      - 在 [MicroWinUI.csproj](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.csproj) `CopyWin2DAssets` 中随包附带桌面版 `msvcp140.dll`、`vcruntime140.dll`、`vcruntime140_1.dll`；
      - 在 [Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs) 新增 `GetOrCreateSharedDevice()`（硬件失败自动回退 WARP 软件渲染），并接入 [MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs)；
      - 在 [TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 将“编辑工具/退出”改为 60ms 延迟派发避免菜单关闭动画重入，并完善异常捕获；
      - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/Program.cs) 与 [App.xaml.cs](file:///e:/source/MicroWinUIScreenshots/App.xaml.cs) 接入全局未处理异常捕获与 `%LOCALAPPDATA%\MicroWinUI\crash.log` 堆栈日志。
24. **修复 SDR 屏幕进入截图模式 2 倍过曝（白点 160 nits → 80 nits）**：
    - 根因：WGC 对 SDR 屏幕请求 `R16G16B16A16Float` 时，Windows DWM 默认按 `2000/1000 = 2.0`（`160 nits`）放大像素输出，导致取色白点显示 `160.0 nits`、预览 `> 1.0` 截断过曝。
    - 修复：在 [WgcFullScreenCapturer.cs](file:///e:/source/MicroWinUIScreenshots/Capture/WgcFullScreenCapturer.cs) 新增 `ConvertSdrBgraBitmapToLinearFp16`（强制 `Alpha = 1.0` 兼容驱动保留字节为 `0` + 1024 项 LUT 精确 `sRGB → Linear`，纯白严格 `1.0 = 80 nits`）；纯 SDR 环境直接使用 `B8G8R8A8UIntNormalized` 捕获并转换，混合多屏环境在全屏 FP16 捕获后对各 SDR 屏单独 `BGRA8` 补抓覆盖，逐屏回退按屏各自选用最优格式；在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `20H` 回归测试（含 `Alpha=255` 与 `Alpha=0`）。
25. **修复 Windows 10 从截图模式转到编辑器时打开后、图片显示前崩溃**：
    - 根因：
      1. `TrayApplicationContext` 新建 `_editorWindow` 后未等 `MainPage_Loaded` 就同步调用 `LoadSessionFromScreenshot` → `RenderToPanel`，在 XAML 视觉树与 SwapChain 尚未完成首帧加载布局时操作 GPU 资源导致崩溃；
      2. `CompleteOpenInEditor` / `CompleteCopyToClipboard` / `Cancel` 在工具栏按钮 `Click` 同步调用栈内直接 `Dispose()` 宿主 `WindowsXamlHost`，触发 Win10 原生访问冲突。
    - 修复：
      - 在 [MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs) 增加 `_isPageLoaded` 与 `_pendingScreenshotSession` 队列，未 `Loaded` 时暂存会话，待 `MainPage_Loaded` 完成初始化后再安全执行 `ApplyScreenshotSessionCore`（`Unloaded` 时释放未消费资源）；
      - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 新增 `DeferEndSession(Action afterDisposed)`（立即隐藏浮窗并置 `_isEnding = true`，经单次 `Timer(1ms)` 在下一消息循环脱离 XAML `Click` 调用栈后安全 `Dispose()` 并打开编辑器）；
      - 在 [TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 为 `OpenInEditorRequested` 补全 `try/catch`、资源释放与异常日志弹窗。
26. **修复截图模式取色器悬停在工具栏/分辨率栏/详情窗上时悬浮放大镜残留不消失**：
    - 在 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 与 [ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs) 新增 `PointerHovered` 事件；
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 的 `RootGrid_PointerExited` 通知控制器 `OnScreenPointerExited`；
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 新增 `HideColorPickerPopupOnly()`（仅隐藏放大镜浮窗，保留固定的颜色详情窗）与 `IsPointOverAnyFloatingUi(...)`；悬停在工具栏/分辨率栏/详情窗或离开全部屏幕时自动隐藏取色放大镜，多屏间直接划过保持无缝零闪烁，移回画布立即恢复显示并继续跟随。
27. **托盘菜单新增“以管理员身份重启”（UAC 提权）与截图窗口检测吸附/边缘磁吸**：
    - 在 [TrayContextMenuWindow.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayContextMenuWindow.cs) 新增 `RestartAsAdminRequested` 与构造参数 `isAdministrator`：非管理员模式下在“退出”上方以独立分隔线分组显示“以管理员身份重启”（图标 `\uEA18`）；已是管理员身份时隐藏该项及其额外分隔线。
    - 在 [TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 新增 `IsRunningAsAdministrator()` 与 `RestartAsAdministrator()`（`Verb = "runas"`，若已打开编辑器则携带 `--editor`，静默忽略 UAC 取消错误码 `1223`，其他异常记录日志并弹窗提示，启动成功后安全退出当前实例）；启动截图时排除托盘菜单窗口句柄。
    - 新建零 `Win32API.cs` 依赖的 [WindowSnapDetector.cs](file:///e:/source/MicroWinUIScreenshots/Capture/WindowSnapDetector.cs)：`EnumWindows` 零阻塞按 Z-Order 采集桌面可见窗口，精确去阴影（`DWMWA_EXTENDED_FRAME_BOUNDS`）、过滤 Cloaked / 透明穿透 / 最小化 / 系统隐形壳层（保留任务栏）、裁剪最大化溢出、提取客户区并标记完全遮挡窗口；支持同点多层级候选与 `SnapPoint` / `SnapMoveRect` / `SnapResizeRect` 边缘磁吸及对齐辅助线计算。
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 升级未选区高亮挖空边框、左上角尺寸角标、亮青色虚线磁吸辅助线与 `PointerWheelChanged` 滚轮转发；在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 接入延迟拖拽阈值防单击闪黑、滚轮切换窗口/客户区/下层窗口/整屏层级、自由拉选区/移动/缩放磁吸与 `Alt` 临时禁用磁吸。
    - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `20I` 自动化测试覆盖遮挡过滤、Z-Order 候选、边缘磁吸与实机枚举；`Release|x64` 构建 0 错误，`SelfTest` **通过 20，失败 0**，托盘与编辑器冒烟均 `OK=True`。
28. **截图模式右键改为“返回”（选区后恢复选区前，选区前退出）**：
    - 在 [ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 新增 `SetActiveToolSilent(ScreenshotToolMode)`；
    - 在 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs) 与 [ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs) 新增 `ResetForPreSelection()`（复位拖拽/用户移动标记/SDR 预览开关，收起 Flyout，静默切回 `Select` 工具并隐藏浮窗）；
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 的 `OnScreenRightClicked()` 中调整为：文字编辑态优先提交退出编辑 → 已选区时调用 `ResetToPreSelection()` 清理选区/标注/笔迹/预览并恢复窗口检测悬停高亮与十字光标 → 未选区时调用 `EndSession()` 退出截图。
29. **窗口吸附预览跨窗口过渡动画**：
    - 在 [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 新增 `HoverSnapTargetRectVirtualPx`，使动画插值期间高亮挖空框与角标位置平滑移动，同时尺寸角标始终显示真实目标宽高。
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 新增基于 `Stopwatch.GetTimestamp()` 的帧率无关指数阻尼插值（时间常数 `35ms`，无过冲、收敛 `< 0.5px` 自动卸载 `CompositionTarget.Rendering` 钩子）；首次进入与右键返回禁用动画防原点飞入，动画途中单击始终以真实目标窗口矩形 `_hoverSnapRectVirtualPx` 锁定选区。
30. **Fluent Design 2 设置窗口、全局快捷键、`settings.json` 持久化与无填充/无描边色块改造**：
    - 新增 [AppSettingsModels.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsModels.cs)、[AppSettingsStore.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsStore.cs)（`DataContractJsonSerializer` + 2 空格缩进 JSON，`settings.json` 顶层含 `settings` 与 `status` 两大字段，原子 `.tmp` 替换与损坏回退容错）、[GlobalHotkeyManager.cs](file:///e:/source/MicroWinUIScreenshots/Settings/GlobalHotkeyManager.cs)（Win32 `RegisterHotKey`、`Suspend/Resume` 期间无自冲探测真实系统/应用占用冲突）与 [InkToolbarSettingsSyncHelper.cs](file:///e:/source/MicroWinUIScreenshots/InkToolbarSettingsSyncHelper.cs)（三支原生画笔与 `ToolSettingsModel` 双向同步，独立于 `SelfTest` 编译）。
    - 新建 [SettingsPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml) / `.cs` 与 [SettingsWindow.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsWindow.cs)（Windows 11 Mica 材质，Win10 自动实色回退）：左侧 `NavigationView` 含「全局快捷键」（截图/贴图快捷键、KeyCap 胶囊正常强调色/冲突黄色边框+ToolTip、对齐参考图的「激活快捷键」录制模态弹窗含重置/清除/实时冲突提示 InfoBar）、「配置」（重置设置项 / 重置标注设置 / 重置全部 + 二次确认 + 打开目录）、「关于」（临时占位信息）三个页面。
    - 更新 [TrayContextMenuWindow.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayContextMenuWindow.cs) 在“退出”上方那一组新增「设置」（图标 `\uE713`）；更新 [TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 接入全局快捷键监听、单例设置窗口与配置变更热更新。
    - 更新 [ColorSwatchPanelHelper.cs](file:///e:/source/MicroWinUIScreenshots/ColorSwatchPanelHelper.cs)、[MainPage.xaml](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml) / `.cs`、[ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) / `.cs` 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs)：移除矩形/椭圆填充复选框与文字描边复选框，替换为首位红斜线圆形「无填充」/「无描边」色块按钮（默认选中），面板扩宽至 `312` 确保 10 项色块单行完整显示；矩形、椭圆、文字、箭头、圆珠笔、铅笔、荧光笔全部参数实时记忆至 `settings.json` 的 `status` 字段并支持重置热同步。
    - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增第 21 组 `SettingsAndToolStatusTests`（21A-21F）；`Release|x64` 构建均 0 错误，`SelfTest` **通过 21，失败 0**，托盘与编辑器冒烟均 `OK=True`，且 exe 同级目录正常生成合法 `settings.json`。
31. **抓手双击选区完成复制、纯内存多格式 Ultra HDR 剪贴板与仿 Snipaste 真 HDR 贴图系统**：
    - 剪贴板多格式与色号解析：新增零 UI 依赖的 [ColorCodeParser.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ColorCodeParser.cs)（识别 `#RGB`/`#RGBA`/`#RRGGBB`/`#AARRGGBB`/`0xRRGGBB`/`rgb`/`rgba`/`hsl`/`hsv`/整数三元组/HDR scRGB 浮点色号）与 [ClipboardImagePayloadBuilder.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ClipboardImagePayloadBuilder.cs)；升级 [ImageSaveHelper.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageSaveHelper.cs) `CopyDocumentToClipboardAsync` 写入纯内存 `Bitmap` (SDR 兜底) + `"PNG"`（HDR 图为 **Ultra HDR PNG**，SDR 图为带 Alpha PNG），并支持开关附带纯内存 **Ultra HDR JPEG**（`"JFIF"` 与 `"image/jpeg"`）。
    - 设置扩展：在 [AppSettingsModels.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsModels.cs)、[AppSettingsStore.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsStore.cs) 与 [SettingsPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml) / `.cs` 的 `settings` 字段与“配置”页新增 **「附带纯内存 Ultra HDR JPG」** 开关（默认 `false`）。
    - 截图交互：在 [ScreenshotToolbarPage.xaml](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml) / `.cs` 新增「贴图到屏幕」按钮（`\uE718`）；在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 新增抓手工具双击选区内部直接完成并异步复制（含防重入与拖拽取消判定），以及 `CompletePinToScreen()` 烘焙笔迹/标注原地生成真 HDR 贴图。
    - 仿 Snipaste 贴图系统：新建 [PinModels.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinModels.cs)、[PinClipboardResolver.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinClipboardResolver.cs)、[PinWindow.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinWindow.cs) 与 [PinWindowManager.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinWindowManager.cs)；支持从剪贴板解析 Ultra HDR PNG/JPEG、图像文件、位图、色号（HDR 浮点色卡真 HDR 渲染）与文本卡片；支持跨屏 HDR/SDR 自适应 Win2D 渲染、拖动、鼠标中心滚轮缩放、`Ctrl+滚轮` 调不透明度、双击缩略图模式、旋转/水平翻转、DWM 窗口阴影开关、置顶开关、复制图像/文本/色号、保存图像、在编辑器打开、销毁全部贴图与 UWP XAML `MenuFlyout` 右键菜单。
    - 托盘集成与验证：[TrayContextMenuWindow.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayContextMenuWindow.cs) 新增「贴图」菜单项与快捷键提示；[TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 接入全局贴图热键、菜单与截图贴图事件；[Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增第 22 组 `ClipboardAndPinTests`（22A-22C），`Release|x64` 构建均 0 错误，`SelfTest` **通过 22，失败 0**。
32. **贴色号多格式复制菜单与截图抓手工具自动取色 Flyout**：
    - 扩展 [ColorCodeParser.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ColorCodeParser.cs)：新增 `ColorCopyFormatEntry`、`RgbCsvText`、`RgbFloatNormalizedText`、`HsvCsvText`、`HslCsvText`、`Cmyk255CsvText`、`HexNoHashText`、`HexWithHashText` 与 `GetCopyFormatEntries()`（HDR 浮点色号额外前置 `scRGB` 与 `亮度 (nits)` 项）。
    - 更新 [PinWindow.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinWindow.cs) 右键 XAML `MenuFlyout`：贴色号（`PinContentKind.ColorSwatch`）时将原单项“复制色号”替换为分组的多格式复制项（复制纯值并弹出 HUD）。
    - 更新 [ColorPickerOverlay.xaml](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml)、[ColorPickerOverlay.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml.cs) 与 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs)：拆分 `ClickDetailHintText` 并新增 `SetClickForDetailHintVisible(bool)` 与 `showClickForDetailHint` 可选参数（切换显隐时立即触发 `UpdateLayout()` 自适应收缩/展开高度）。
    - 更新 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs)：新增 `IsAutoColorPickerPreviewActive()`，使抓手工具在未选择选区（含初始、悬停、右键退回选区前、拉选区）与调整选区大小时自动显示取色器 Flyout，隐藏“点击显示颜色详细信息”提示且禁用点击打开色彩详情窗口；完成选区/调整松手或移动选区时立即隐藏；专用取色工具保留完整功能。自动预览可见期间同样支持 `Shift`/`Tab`/`C`/`Ctrl+C`。
    - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 的 `22A-2` 补充色号多格式断言（精确对齐 `RGB(16,124,16)` 全部 7 项、纯黑/纯白边界及 HDR 9 项）。
33. **复合剪贴板内容（图片 + 文本）贴图支持右键复制文本**：
    - 扩展 [PinModels.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinModels.cs)：新增 `HasTextContent`、`NormalizeAssociatedText(string)`（过滤纯空白与 `\uFFFC` 对象替换符），以及 `PinPayload.FromImage(LoadedImageDocument doc, string associatedText = null)`。
    - 更新 [PinClipboardResolver.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinClipboardResolver.cs)：`CaptureClipboardSnapshotOnSta()` 始终尝试读取剪贴板 Unicode 文本，并在 PNG、JPEG、图像文件与 Bitmap 全部 4 条图片返回路径透传伴随文本。
    - 更新 [PinWindow.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinWindow.cs)：右键菜单在 `PinContentKind.Image && _payload.HasTextContent` 时额外显示「复制文本」项（`Ctrl+C` 仍保持复制图像，纯图片不显示）。
    - 在 [MicroWinUI.SelfTest.csproj](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/MicroWinUI.SelfTest.csproj) 纳入 `PinModels.cs` 并在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 补充 `22D` 自测断言。
    - 补充修复未选区阶段取色器 Flyout 被全屏窗遮挡的 Z-Order 缺陷（[ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 在 `StartAsync` 聚焦后即锁定 `LockZOrderBelowPopups = true`、`ResetToPreSelection` 保持锁定且 `UpdateColorPickerAt` 始终执行预检置顶），并调整 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 首次弹出先 `Show()` 再渲染 `CanvasSwapChainPanel` 保证首帧即完整呈现。
34. **调整选区大小时取色器放大镜高亮标出选区像素边界**：
    - 在 [ColorPickerMagnifierRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorPickerMagnifierRenderer.cs) 新增 `MagnifierSelectionBoundaryOverlay` 与纯计算函数 `ComputeSelectionBoundaryOverlay`（与 `ExportSubRegion` 保持同一套整数像素半开区间裁剪规则）。
    - 在 [ColorPickerOverlay.xaml](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml) 与 [ColorPickerOverlay.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml.cs) 的 `MagnifierOverlayCanvas` 叠加 4 条系统强调色（`SystemControlHighlightAccentBrush`）边界 `Border` 与 `UpdateSelectionBoundary(...)`。
    - 在 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 与 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 仅于抓手工具 `ResizingSelection` / 已有选区的 `SelectingRegion` 阶段透传选区边界高亮。
    - 在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `14J` 定量测试校验右边界、转角闭合、3×3 小选区、视野外与左上原点夹紧边界。
    - 优化抓手按下及调整选区时放大镜采样锚点：抽取 `ResolveSelectionPixelBounds` 并新增 `ComputeSelectionResizeSamplePixel`（[ColorPickerMagnifierRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorPickerMagnifierRenderer.cs)），在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 记录 `_hasResizingSelectionMoved` 避免命中容差误判翻转，确保放大镜中心像素始终落在选区内并紧贴抓手对应边界/角落；同步扩充 `14J-2` 断言。
35. **待机内存占用优化（根治全屏重复分配、滞留引用、菜单常驻与空闲自动回收）**：
    - 消除重复全屏纹理与托管大数组滞留：[ImageModels.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageModels.cs) `Dispose()` 同步置空 `WorkingLinearRgba` / `OriginalSdrBaseLinearRgba` / `ExifBytes`；[WgcFullScreenCapturer.cs](file:///e:/source/MicroWinUIScreenshots/Capture/WgcFullScreenCapturer.cs) `EnsureFullLinearDocument()` 传 `device: null` 不再创建冗余全屏 GPU 纹理，并新增 `ReleaseFullGpuBitmapIfLinearCached()`；[ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 在首帧就绪后释放全屏 FP16 原图，`Dispose()` 彻底清空会话历史与引用。
    - 加固窗口释放与防泄漏：[ScreenshotToolbarPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarPage.xaml.cs) 新增幂等 `Cleanup()` 并由 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs) `Dispose` 兜底调用；[IslandForm.cs](file:///e:/source/MicroWinUIScreenshots/IslandForm.cs) `Dispose` 退订 `xamlHost` 事件并置空 `xamlHost.Child`。
    - 空闲内存回收与托盘菜单懒创建：新增 [IdleMemoryTrimmer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/IdleMemoryTrimmer.cs)（`Win2DImageRenderer.TrimSharedDeviceIfCreated()` + 两轮 LOH 压缩全量 GC + `SetProcessWorkingSetSizeEx` 工作集修剪）；[PinWindowManager.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinWindowManager.cs) 新增 `AllWindowsClosed`；[TrayContextMenuWindow.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayContextMenuWindow.cs) 新增 `MenuClosed`；[TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 将托盘右键菜单改为按需懒创建并在纯待机 1.5s 后释放隐藏菜单窗体并执行回收。
    - 实测与自测：在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增第 23 组 `MemoryOptimizationTests`（LOH 回收 `179 MB → 1 MB`），`SelfTest` **通过 23，失败 0**；`WinPrintScreen.exe` 托盘冷启动 3.5s 后 `WorkingSet` 由 `113.3 MB` 降至 **`4.7 MB`**（`Private=61.8 MB`），`--editor` 启动正常（`OK=True`）。
36. **全链路提速：截图启动与「完成并复制」性能优化**：
    - 底层数值转换与解包加速（[ColorMath.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ColorMath.cs)）：使用 `FloatUInt32Union` 消除 `BitConverter.GetBytes` 海量临时堆分配；引入 65536 项 `HalfToFloatLut` 静态查表 + `Parallel.For` 并行解包；新增 4096 项 `LinearToSrgbFast` LUT 并为标准 sRGB 路径开通无矩阵乘法并行快路径。
    - 截图启动加速：[ImageModels.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageModels.cs) 支持 `calculateLuminanceStats: false` 跳过冗余全图扫描；[WgcFullScreenCapturer.cs](file:///e:/source/MicroWinUIScreenshots/Capture/WgcFullScreenCapturer.cs) 混合多屏 SDR 补抓改为 `Task.WhenAll` 并发捕获；[TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 全局热键触发 `0ms` 直启（菜单触发延时从 `140ms` 降至 `35ms`）；[ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 将 `_selectionBadgeWindow` 与 `_toolbarWindow` 改为延迟按需创建，缩短全屏首帧呈现时间。
    - 完成并复制加速：[EditorDocumentSession.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/EditorDocumentSession.cs) `ExportSubRegion` 支持 `createGpuBitmap: false` 跳过无用 FP16 打包与 GPU 上传；[GainMapHelper.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/GainMapHelper.cs) 改为单遍多核 `Parallel.For` 计算 Gain Map（消除双重 `Math.Log` 并用 `* InvLn2`）；[PngMetadataCodec.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/PngMetadataCodec.cs) 与 [UltraHdrJpegCodec.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/UltraHdrJpegCodec.cs) 支持复用预计算 `precomputedGainMap` 并行量化且主图/Gain Map `Task.WhenAll` 并发编码；[ClipboardImagePayloadBuilder.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ClipboardImagePayloadBuilder.cs) 无编辑时零拷贝直通，Gain Map 仅算一次并并发执行 BGRA8 / Ultra HDR PNG / 可选 Ultra HDR JPEG 编码；[ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 复制时先行隐藏全部覆盖窗并恢复光标，让用户瞬间退出冻结界面。
    - 基准与验证：在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `23D` 基准；实测 **4K (`3840×2160`) FP16 解包仅 `20.6 ms`**，**1080p HDR 剪贴板载荷（Ultra HDR PNG）`110 ms`、双格式（PNG+JPEG）`71 ms`**；`SelfTest` **通过 23，失败 0**，`WorkingSet=4.4 MB`。
37. **跨屏截图 SDR 白点值归一化设置与按屏导出缩放**：
    - 配置与持久化：[AppSettingsModels.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsModels.cs) 与 [AppSettingsStore.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsStore.cs) 新增 `CrossScreenSdrWhiteNormalizationMode`（`"primary"` 默认 / `"bt2408"` / `"scrgb80"` / `"none"`）与 `crossScreenNormalizeHdrMonitors`（默认 `false`），兼容旧版缺省 JSON 与重置恢复。
    - 设置页 UI：[SettingsPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml) 与 [SettingsPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml.cs) 在“配置”页新增「截图」分组，包含「跨屏截图时归一化 SDR 白点值基准值」下拉框（动态显示当前主屏 SDR 白点 nits）与方案 A 复选框「同时归一化 HDR 屏幕的 SDR 白点值」（选「不统一」时自动置灰禁用）。
    - 规划与导出管线：[DisplayMonitorTopology.cs](file:///e:/source/MicroWinUIScreenshots/Capture/DisplayMonitorTopology.cs) 新增 `BuildCrossScreenNormalizationPlan`（仅跨屏且含 HDR 屏生效）；[EditorDocumentSession.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/EditorDocumentSession.cs) `ExportSubRegion` 按屏矩形 `Parallel.For` 无损缩放 RGB（保留 Alpha）并在 BT.2408 模式同步 `Standard203Nits`；[ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 在 `ExportSelection` 传入计划并同步 `effectiveDisplay.SdrWhiteLevelInNits`（预览与取色维持各屏原生亮度）。
    - 自测验证：在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `20J`（HDR 主+SDR 副、SDR 主+HDR 副降温 80 nits、双 HDR、BT.2408、scRGB80、单屏不触发）与 `21G`（持久化/旧 JSON/重置往返）。
38. **单例启动防多开、NamedPipe 参数转发与提权重启交棒**：
    - 新增 [SingleInstanceManager.cs](file:///e:/source/MicroWinUIScreenshots/Tray/SingleInstanceManager.cs)：基于当前用户 SID 授权的 `Local\WinPtrSc_SingleInstance_Mutex_v1` + `WinPtrSc_SingleInstance_Pipe_v1` 命名管道，兼容普通/管理员混合运行、`AbandonedMutexException` 崩溃自愈、主动 `ReleaseLock()` 交棒与异步跨实例参数转发。
    - 更新 [Program.cs](file:///e:/source/MicroWinUIScreenshots/Program.cs)：在创建 `App` 与 `TrayApplicationContext` 之前抢占单例锁（二次启动零 UI 开销秒退并转发参数）；新增 `ParseLaunchArgs` 支持 `--wait-restart` 重启等待标志。
    - 更新 [TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs)：通过隐藏 `_uiInvoker` 控件安全封送二次启动唤醒（带 `--editor` / 路径时直接打开并激活编辑器，无参时置前已有窗口或弹出托盘提示气泡）；「以管理员身份重启」传入 `--wait-restart` 并在新进程拉起后先 `ReleaseLock()` 再退出。
    - 在 [MicroWinUI.SelfTest.csproj](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/MicroWinUI.SelfTest.csproj) 纳入 `SingleInstanceManager.cs` 并在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增第 24 组 `SingleInstanceTests`（24A-24C）。
39. **移除手动拉选区边缘磁吸 & 根治拖拽选区卡顿（纯 GPU 尺寸角标 + VSync 帧合并 + 消除跨 DPI 瞬移与逐帧重排）**：
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 的 `DragMode.SelectingRegion` 分支移除 `_windowSnapshot.SnapPoint(...)`，保留未选区悬停窗口高亮与单击选中窗口，手动拖拽拉选区完全自由跟手。
    - 二次深挖定位卡顿三大根因：拉选区期间弹出并随数字位数每帧 `Measure(PositiveInfinity)`/改宽带 `HostBackdropBrush` 亚克力的 XAML Island 分辨率栏；高回报率鼠标 `PointerMoved` 未做 VSync 帧合并同步运行取色放大镜与浮窗定位；`_prewarmTimer`（20/40ms）与起步拖拽撞车且屏外 `(-32000,-32000)` 预热引发跨 DPI 重建。
    - 治本改造：
      - [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 新增 `ShowGpuSelectionSizeBadge`，手动拉选区全程由 Win2D GPU 在选区左上角所属屏绘制尺寸角标（HDR/SDR 自适应 `uiWhiteScale`），松手后再弹出 XAML 分辨率栏与工具栏。
      - [ScreenshotSelectionBadgeWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSelectionBadgeWindow.cs) 与 [ScreenshotToolbarWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotToolbarWindow.cs) 移除 `PrewarmHidden()`，改为首次 `Show()` 前预置到目标屏幕对应位置（避免跨 DPI `WM_DPICHANGED` 重建）；分辨率栏 `_sizeText` 设置 `MinWidth = 84` 居中对齐并缓存测量尺寸。
      - [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 缓存 `_cachedLogicalSize` 并首次目标屏直出，`UpdateSampleAndPosition` 返回 `justShown` 供控制器仅在首次显示时执行 `EnsureFloatingWindowsOnTop()`；[ColorMath.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ColorMath.cs) 与 [ColorPickerMagnifierRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorPickerMagnifierRenderer.cs) 新增并复用 `_fp16Buf` 缓冲消除高频分配。
      - [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 移除 `_prewarmTimer`，将未选区悬停、取色器移动、`SelectingRegion`、`MovingSelection`、`ResizingSelection` 的取色放大镜与悬浮栏同步统一合并到 `CompositionTarget.Rendering` VSync 帧回调中每帧最多执行一次，并在所有隐藏/取消/松手路径同步清理挂起标志。
40. **深度性能与内存占用优化（紧凑 FP16 直采色/直解导出 + 单屏显存零拷贝 + 贴图去冗余 CPU 像素 + 多屏脏屏跳过与热路径缓存）**：
    - 截图会话零全屏 `float[]` 与零 SDR 预览大缓冲（4K 单屏直接省掉 132–265 MB 托管内存）：
      - [ColorMath.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ColorMath.cs) 新增 `UnpackFp16PremulRegionToLinearStraight` 仅解包选区矩形。
      - [WgcFullScreenCapturer.cs](file:///e:/source/MicroWinUIScreenshots/Capture/WgcFullScreenCapturer.cs) 在 `CapturedVirtualDesktop` 中新增 `EnsureRawFp16Bytes()`、`DetachOrCreateMonitorSliceBitmap`（单屏直接移交全屏 FP16 GPU 纹理所有权，零额外显存拷贝）与 `ReleaseFullGpuBitmapIfCpuCached()`。
      - [ColorSampler.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorSampler.cs) 新增 `SamplePixelFromFp16` 与 `BuildMagnifierWorkingLinearBufferFromFp16`（支持在线 SDR 预览变换与复用目标缓冲零托管分配）。
      - [EditorDocumentSession.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/EditorDocumentSession.cs) 新增 `ExportSubRegionFromFp16`，仅按选区矩形直解导出并保持跨屏归一化与矢量/笔迹平移完全一致。
      - [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 彻底移除 `_cachedSdrLinearBuffer` 与整屏解包调用，接入 `_magnifierLinearReuseBuf` 与上述紧凑 FP16 API。
    - 贴图与会话结束内存优化：
      - [ImageModels.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageModels.cs) 新增 `ReleaseCpuPixelsKeepGpu`；[PinWindow.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinWindow.cs) 在上传 GPU 后立即释放托管 `WorkingLinearRgba`；`BuildExportableDocumentForCopyOrSave` 支持 `createGpuBitmap: false` 避免复制/保存时创建冗余临时 GPU 纹理；[ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) `CompletePinToScreen` 不再预烘焙并常驻整张 SDR 层 `float[]`。
      - [IdleMemoryTrimmer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/IdleMemoryTrimmer.cs) 新增 `CompactManagedLohOnly()`；[TrayApplicationContext.cs](file:///e:/source/MicroWinUIScreenshots/Tray/TrayApplicationContext.cs) 在截图转贴图/编辑器结束 600ms 后自动压缩回收废弃 LOH 大数组。
    - 渲染热路径缓存与多屏脏屏跳过：
      - [Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs) 缓存 `ColorManagementProfile`（scRGB/sRGB）与 `GetOrBuildPenLut(gain)`，新增 `HasLiveInkOverlay` 属性。
      - [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) 缓存 `_handlePtsBuf`、`CanvasTextFormat`（hover/drag）与 `CanvasStrokeStyle`（dashedBox/guideDash/roundCap），并新增本屏视觉指纹脏屏跳过判定（静态副屏跳过重复渲染与 `Present`）。
    - 自测验证与基准：在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `20K` 与 `23E`；**通过 24，失败 0**；实测 4K FP16 局部直解 `800×600` 耗时 **`1.15 ms`**，1000 次在线 SDR 取色+放大镜仅 **`1.52 ms`（`0.0015 ms/次`）**，4K 文字调字号 **`0.42 ms/帧`**，4K FP16 并行解包 **`7.1 ms`**。
41. **修复 Win10 下取色器 Flyout 首帧尺寸测量竞态并锁死在 `100×100` 的问题**：
    - 根因：[ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 在部分 Win10 机器首次 `Show()` 时 `FlyoutPresenter` 模板尚未展开，测得约 `22×22` 假尺寸被 `> 10` 门槛写入 `_cachedLogicalSize`，随后 `Math.Max(100, ...)` 将窗口压扁为 `100×100` 并经 `SizeChanged` 锁死；直到切到取色器工具触发 `showClickForDetailHint` 变更才重新标脏恢复。
    - 修复：提升最小有效逻辑尺寸门槛至 `226×260` 并同步提升窗口物理尺寸下限；`MeasureDesiredLogicalSize()` 联合测量 `_overlay`（含 Padding/Border）与 `_presenter`，未达标时保持 `_logicalSizeDirty = true` 绝不缓存假尺寸；`_presenter.SizeChanged` 不再缓存被裁剪的过小尺寸，并在 `_overlay.SizeChanged`、`OnShown` 及每次从隐藏显示后通过 `Dispatcher.RunAsync` 异步复测兜底。
42. **修复 HDR 屏（如 SDR 白点 160 nits）截图「完成并复制」后贴图 SDR 纯白 `#FFFFFF` 变暗为 `#E6E6E6` 的同源白点不一致 Bug**：
    - 根因：[ClipboardImagePayloadBuilder.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ClipboardImagePayloadBuilder.cs) 用 `ResolveSdrReferenceWhiteNits`（如 `160 nits`）生成 SDR Base，但 [GainMapHelper.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/GainMapHelper.cs) 的 `BuildSdrAndGainMap` 硬编码 `203 nits` 归一化 `hdrLinear`，反算出 `160/203 ≈ 0.788` 负增益 Gain Map；重新解码按 `HdrRelative` 贴图渲染时 sRGB 纯白变为 `LinearToSrgb(160/203) * 255 ≈ 230`（`#E6E6E6`）。
    - 修复：为 `GainMapHelper.BuildSdrAndGainMap`、`PngMetadataCodec.EncodeAsync`、`UltraHdrJpegCodec.EncodeAsync` 及 [ImageCodecService.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageCodecService.cs) 的编码/保存方法增加可选参数 `sdrReferenceWhiteNits`（默认 `203`），并在 [ClipboardImagePayloadBuilder.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ClipboardImagePayloadBuilder.cs) 与 [ImageSaveHelper.cs](file:///e:/source/MicroWinUIScreenshots/Imaging/ImageSaveHelper.cs) 中统一传入 `ImageEditorPipeline.ResolveSdrReferenceWhiteNits(...)`。
    - 验证：在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `22E`（覆盖 `160 nits` 与 `240 nits` HDR 屏 Ultra HDR PNG / JPEG 复制再解码往返，断言 SDR 纯白严格 `1.0` 且 `4x` HDR 高光严格 `4.0`）。
43. **无 HDR 内容贴图自动使用 SDR（`BGRA8`）交换链绘制，防止跨屏过曝**：
    - [ImageEditorPipeline.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ImageEditorPipeline.cs)：新增 `ContainsHdrContent`（按参考白点检测是否存在超过 SDR 上限的有限高光像素，忽略全透明像素）与 `NormalizeAbsoluteSdrPixelsInPlace`（并行原地归一化绝对亮度像素至 `[0, 1]`）。
    - [Win2DImageRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/Win2DImageRenderer.cs)：`RenderSliceToPanel` 新增可选参数 `forceSdrSwapChain`，并对 HDR 屏上强制 `BGRA8` 路径同样复用 `_scRgbProfile`/`_srgbProfile` 实例缓存。
    - [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 与 [PinWindow.cs](file:///e:/source/MicroWinUIScreenshots/Pin/PinWindow.cs)：文本贴图、普通色号贴图、普通 SDR 图以及不含真实 HDR 高光的截图/Ultra HDR/JXR 贴图统一降级为标准 SDR `BGRA8` 交换链绘制，由 DWM 按各屏 SDR 白点自动合成防跨屏过曝；无 HDR 高光的贴图跨屏拖动时无需重建/重绘交换链。
    - 验证：在 [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs) 新增 `22F`。
44. **截图双击吸附窗体/整屏预览直接两击完成并复制（无需三击）**：
    - 在 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 中新增 `_dragStartPressTick` 记录每次按下时间戳；在 `OnScreenPointerReleased`（`DragMode.SelectingRegion`）完成吸附单击选区时同步记录 `_hasLastSelectInsidePress` 起点时间与坐标（手动拖拽选区置 `false`），并将 `OnScreenPointerPressed` 中选择工具的双击完成检测提前到 `HitTestSelectionHandles` 之前，确保双击窄标题栏/窗口边缘吸附区域也能两击直接完成并复制。
45. **修复取色器悬浮窗捕获鼠标事件导致快速移入其上方后卡住不跟随的问题**：
    - 根因：[ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 此前仅设置了 `WS_EX_TRANSPARENT` 而缺少 `WS_EX_LAYERED`；在 Win32 中，没有 `WS_EX_LAYERED` 的顶层窗体及其内部 XAML Island `DesktopWindowContentBridge` 子窗口仍会截获鼠标命中测试，导致快速移动进入 flyout 上方后下层全屏覆盖窗收不到 `PointerMoved`。
    - 修复：在 `CreateParams` 补齐 `WS_EX_LAYERED | WS_EX_TRANSPARENT`，在 `OnHandleCreated` 显式调用 `SetLayeredWindowAttributes(Handle, 0, 255, LWA_ALPHA)`，并在 `WndProc` 中对 `WM_NCHITTEST` 返回 `HTTRANSPARENT`、对 `WM_MOUSEACTIVATE` 返回 `MA_NOACTIVATE`，实现内核级彻底鼠标穿透。
    - 低刷跟手优化（位置平移与内容重绘解耦）：在 [ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 新增 `UpdatePositionFast`（纯 Win32 `SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE` 平移，零 XAML 测量开销，同屏与 `ApplyBoundsForCursor` 逐像素对齐），由 [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs) 的 `ScheduleColorPickerUpdate` 在 `PointerMoved` 时即时挪动已可见浮窗，而 15×9 放大镜采样与 SwapChain GPU 渲染继续在 VSync 帧回调合并执行，大幅消除 30Hz/60Hz 屏幕下的跟随延迟与追尾。
46. **根治截图取色器 Flyout 跨窗口与分层重定向跟随延迟（迁入同窗 DirectComposition 树 + 放大镜 1-Call 批量几何绘制 + 文本/色块去重）**：
    - 根因：独立顶层 `Form` 窗口叠加 `WS_EX_LAYERED` + `SetLayeredWindowAttributes(255, LWA_ALPHA)` 会触发 DWM 传统分层重定向位图合成，且第二个 `WindowsXamlHost` 的 `SetWindowPos` / 双 `CanvasSwapChain` 提交与底层全屏 `ScreenshotScreenWindow` 不在同一 DirectComposition Commit 批次，额外产生 1~2 帧跨窗口同步滞后；同时 `DrawManagedMagnifierCells` 每帧循环 135 次 COM `DrawImage` 并无条件重写 4 个 `TextBlock.Text` 与色块 SwapChain。
    - 治本改造：
      - [ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs) & [ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs)：将 `FlyoutPresenter` + `ColorPickerOverlay`（共享 `ColorPickerFlyoutPresenterStyle` + `ThemeShadow`）直接懒加载内嵌到各屏 `ScreenshotScreenWindow._rootGrid` 内部（位于透明 `_inputLayer` 下且 `IsHitTestVisible = false`，零 `WS_EX_LAYERED` 天然 100% 鼠标穿透），通过 DirectComposition `Translation` 硬件偏移零布局开销定位并支持四象限智能避让悬浮工具栏/分辨率栏/颜色详情窗；在 `PointerMoved` 即时更新 `Translation`，并在同帧紧接着的 `OnRenderFrame` 提交前拉取实时最新 `Cursor.Position` 对齐位置与采样，在同一 DirectComposition 事务内原子上屏。
      - [ColorPickerMagnifierRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorPickerMagnifierRenderer.cs)：将 `DrawManagedMagnifierCells` 从 135 次 `DrawImage` 优化为设备级缓存静态 135 格 `CanvasGeometry` 裁剪层 + 单次 `NearestNeighbor` 整图放大 `DrawImage`（免新增 `App.manifest` WinRT 类型注册，保留完整 FP16 HDR 精度与 1px 透明分隔线），并在放大镜与色块渲染器中缓存 `ColorManagementProfile`（scRGB/sRGB）。
      - [ColorPickerOverlay.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml.cs)：对 4 个 `TextBlock.Text` 与 `SwatchSwapChainPanel` 增加脏值去重，未变化时跳过 XAML 文本重排与色块 `Present(0)`。
47. **快捷键/重置确认弹窗切换为系统原生 `ContentDialog` + 设置页“取色器大小（放大镜倍率与文字自适应）”**：
    - 快捷键/确认模态弹窗系统原生化与 SunValley 打开动画修复：
      - [SettingsPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml) & [SettingsPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml.cs)：移除自绘 `HotkeyDialogOverlay`、`ConfirmResetOverlay` 及手写 `Storyboard` 动画，改用系统原生 `Windows.UI.Xaml.Controls.ContentDialog`，保留顶层 WinForms 按键录制过滤、冲突警告栏、重置/清除操作与深浅主题联动（`Closing` 事件即时解除录制，`Esc` 与窗口卸载触发 `Hide()` 播放原生退场动画）。
      - [SharedEditorStyles.xaml](file:///e:/source/MicroWinUIScreenshots/Rendering/SharedEditorStyles.xaml) & [IslandForm.cs](file:///e:/source/MicroWinUIScreenshots/IslandForm.cs)：将 `DefaultContentDialogStyle` 1:1 对齐原装 `SunValley.xbf` DOM 结构（`CommandSpace` 为 `<Grid>` 并保留 `SmokeLayerBackground`），补齐 `To="DialogShowingWithoutSmokeLayer"` 打开过渡；在 `ContentDialog.Loaded` 首次触发时调用原生 `VisualStateManager.GoToState` 激活打开过渡，并在 `IslandForm` 窗口移动/失焦清理弹出层时保护打开中的模态 `ContentDialog`。
    - 取色器大小设置（放大镜倍率与自适应文字排版）：
      - [AppSettingsModels.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsModels.cs) & [AppSettingsStore.cs](file:///e:/source/MicroWinUIScreenshots/Settings/AppSettingsStore.cs)：新增 `settings.colorPickerMagnifierScale`（`8× ~ 24×`，默认 `10×`，兼容旧版 JSON 缺省自动补齐与越界钳制，支持重置恢复）。
      - [ColorPickerMagnifierRenderer.cs](file:///e:/source/MicroWinUIScreenshots/Rendering/ColorPickerMagnifierRenderer.cs) & [SharedEditorStyles.xaml](file:///e:/source/MicroWinUIScreenshots/Rendering/SharedEditorStyles.xaml)：新增 `ColorPickerLayoutMetrics` 与 `ComputeLayoutMetrics`（当放大镜宽 `< 196 DIP` 即 `8× ~ 11×` 时按比例缩小文字字号、行高、间距与色块高度，默认 `14×` 及更大倍率保持标准 `12/11` 字号），参数化 `ComputeSelectionBoundaryOverlay`、`DrawManagedMagnifierCells`、`RenderMagnifierOffline`、`RenderToPanel` 及静态 135 格几何缓存，并为 `ColorPickerFlyoutPresenterStyle` 补充 `MaxWidth/MaxHeight=1200` 防止大倍率裁剪。
      - [ColorPickerOverlay.xaml](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml)、[ColorPickerOverlay.xaml.cs](file:///e:/source/MicroWinUIScreenshots/ColorPickerOverlay.xaml.cs)、[ScreenshotSessionController.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotSessionController.cs)、[ScreenshotScreenWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotScreenWindow.cs)、[ScreenshotColorPickerPopupWindow.cs](file:///e:/source/MicroWinUIScreenshots/Screenshot/ScreenshotColorPickerPopupWindow.cs) 与 [MainPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/MainPage.xaml.cs)：跨屏截图取色器与独立图片编辑器取色器同步联动设置倍率、中心瞄准框、强调色选区边界与动态尺寸测量门槛。
      - [Program.cs](file:///e:/source/MicroWinUIScreenshots/MicroWinUI.SelfTest/Program.cs)：新增 `14K` 与 `21H` 自动化自测。
48. **设置页切换为 UWP 原生 `NavigationView` + `Frame` 导航过渡动画**：
    - 将原单页内联的三个内容区块拆分为独立子 `Page`：[SettingsHotkeysPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsHotkeysPage.xaml) / [.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsHotkeysPage.xaml.cs)、[SettingsConfigPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsConfigPage.xaml) / [.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsConfigPage.xaml.cs) 与 [SettingsAboutPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsAboutPage.xaml) / [.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsAboutPage.xaml.cs)，各子页自带独立 `ScrollViewer`、主题同步与弹窗/录制清理逻辑。
    - 重构 [SettingsPage.xaml](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml) 与 [SettingsPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsPage.xaml.cs)：移除手写 `PlaySectionEntranceAnimation` 与 `Visibility` 显隐切换，改由 `<Frame x:Name="ContentFrame" Background="Transparent" IsNavigationStackEnabled="False"/>` 承载子页；首次初始化采用 `SuppressNavigationTransitionInfo`，后续切换透传 `args.RecommendedNavigationTransitionInfo`（兜底 `EntranceNavigationTransitionInfo`），完整使用系统原生导航过渡并保留透明侧栏与右侧内容画布圆角描边。
49. **全局快捷键键帽升级为不可点击/不可聚焦的 Windows 11 原生强调色按钮（`AccentButtonStyle`）**：
    - 更新 [SettingsHotkeysPage.xaml.cs](file:///e:/source/MicroWinUIScreenshots/Settings/SettingsHotkeysPage.xaml.cs) `RenderKeyCaps`：将列表卡片非冲突态与「激活快捷键」弹窗预览中的硬编码蓝色 `Border` 替换为应用原生 `AccentButtonStyle` 的 `Windows.UI.Xaml.Controls.Button`（设置 `IsHitTestVisible = false`、`IsTabStop = false`、`AllowFocusOnInteraction = false`、`MinHeight = 0`，保持 `IsEnabled = true` 以维持正常强调色态），自动跟随系统强调色、深浅主题与立体描边。
    - 将键帽内的 Windows 徽标改为 `PathIcon`（4 个 `RectangleGeometry` 组成的 `GeometryGroup`），与 `FontIcon`、`TextBlock` 一起自动继承强调色按钮的原生前景色；冲突态继续保留黄色警告边框样式。

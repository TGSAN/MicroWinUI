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

## 最终自动化测试结果（`MicroWinUI.SelfTest`）
汇总：**通过 13，失败 0**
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
11. `UltraHdrSdrLayerAndQualityTests` [PASS]：
    - 11A. 纯白/纯红/黄色荧光笔在 Ultra HDR SDR 层精确原色展示，HDR 层保留 4x 高光与 4x 黄荧光笔；
    - 11B. 独立将 SDR 层调为 `-1.0 EV` + 黑白 (`Saturation=0`) 后 Primary SDR 变为 `(99,99,99)` 暗灰，完整 HDR 解码自动启用 3 通道 GainMap 还原原始全彩蓝 `(0.05,0.25,0.85)` 与 4x 高光；
    - 11C. 裁切精确同步 `OriginalSdrBaseLinearRgba`；
    - 11D. HDR JXR (`1.0f`)、SDR JXR (`Lossless=true`)、JXL 默认无损 (`jxlLossless=true`) 全部通过。
12. `LiveHighlighterPreviewTests` [PASS]（纯 GPU vs CPU 逐像素最大误差 `0.00781`，4K 30 帧平均耗时 `2.38 ms/帧`）
13. `UltraHdrPngTests` [PASS]：
    - 13A. 块布局（`iCCP` + `IDAT` 后 4B `gmAP` + `gdAT` 内嵌完整 PNG 含 ≥61B `gmAP`、无 `cICP`/`mDCV`/`cLLI`）、UWP `BitmapDecoder`、`ffprobe` 兼容与 Display P3 往返全部通过；
    - 13B. InkCanvas 纯白/纯红/荧光笔在 Ultra HDR PNG SDR 层无损原色展示，HDR 层保留 4x 高光与 4x 黄荧光笔；
    - 13C. 独立将 SDR 层调为 `-1.0 EV` + 黑白后变为 `(99,99,99)` 暗灰，完整 HDR 解码自动启用 3 通道 GainMap 还原全彩蓝与 4x 高光，裁切同步 `OriginalSdrBaseLinearRgba`；
    - 13D. 半透明 Alpha 通道完整保留且透明区垃圾 RGB 不污染 GainMap 范围；
    - 13E. HDR JXR → Ultra HDR PNG → Ultra HDR JPEG 跨格式互转与多块 `gdAT` 拼接解码通过；
    - 13F. 保存对话框 `FilterIndex` 精确区分两个 `.png` 选项（`PNG (HDR cICP 16-bit)` / `Ultra HDR PNG (GainMap / SDR 层)`），及 Ultra HDR PNG 另存为 `cICP` 16-bit HDR PNG 通过。

## 最终构建产物
- `MicroWinUI.sln` **`Release|x64`** 0 错误构建成功（`bin\x64\Release\net48\win10-x64\` 完整包含 `MicroWinUI.exe`、`resources.pri`、`Microsoft.Graphics.Canvas.dll`、`Microsoft.Graphics.Canvas.winmd`、`jxl.dll` 及 VCRT Forwarders）。
- `Debug|x64` 代码 0 编译错误，仅因外部 VS 进程正在运行调试 `MicroWinUI.exe (PID 52620)` 锁定输出文件未能覆盖复制。

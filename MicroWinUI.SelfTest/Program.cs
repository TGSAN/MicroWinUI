using Microsoft.Graphics.Canvas;
using MicroWinUI.Capture;
using MicroWinUI.Imaging;
using MicroWinUI.Pin;
using MicroWinUI.Rendering;
using MicroWinUI.Settings;
using MicroWinUI.Tray;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace MicroWinUI.SelfTest
{
    internal static class Program
    {
        private static int _passed = 0;
        private static int _failed = 0;
        private static readonly List<string> _failures = new List<string>();
        private static string _tempDir;
        private static CanvasDevice _device;

        [STAThread]
        static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            _tempDir = Path.Combine(Path.GetTempPath(), "MicroWinUI_SelfTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_tempDir);
            Console.WriteLine($"测试临时目录: {_tempDir}");

            try
            {
                _device = CanvasDevice.GetSharedDevice();
                Console.WriteLine($"Win2D CanvasDevice 创建成功。FP16支持: {_device.IsPixelFormatSupported(DirectXPixelFormat.R16G16B16A16Float)}");
                Console.WriteLine($"libjxl 解码器版本: {LibJxlNative.JxlDecoderVersion()}, 编码器版本: {LibJxlNative.JxlEncoderVersion()}");
                Console.WriteLine($"HdrToneMapEffect.IsSupported: {Microsoft.Graphics.Canvas.Effects.HdrToneMapEffect.IsSupported}");
                Console.WriteLine($"WhiteLevelAdjustmentEffect.IsSupported: {Microsoft.Graphics.Canvas.Effects.WhiteLevelAdjustmentEffect.IsSupported}");
                Console.WriteLine($"ColorManagementEffect.IsBestQualitySupported: {Microsoft.Graphics.Canvas.Effects.ColorManagementEffect.IsBestQualitySupported(_device)}");
                Console.WriteLine();

                RunAllAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FATAL] 未捕获异常: {ex}");
                return 2;
            }
            finally
            {
                Console.WriteLine();
                Console.WriteLine($"========================================");
                Console.WriteLine($"测试汇总: 通过 {_passed}, 失败 {_failed}");
                if (_failures.Count > 0)
                {
                    Console.WriteLine("失败列表:");
                    foreach (var f in _failures) Console.WriteLine("  - " + f);
                }
                Console.WriteLine($"========================================");
                Console.WriteLine($"样本保留路径(供冒烟验证): {_tempDir}");
            }

            return _failed == 0 ? 0 : 1;
        }

        private static async Task RunAllAsync()
        {
            RunTest("1. ColorMathTests", TestColorMath);
            RunTest("2. IccProfileTests", TestIccProfiles);
            await RunTestAsync("3. JxrRoundTripTests", TestJxrRoundTripAsync);
            await RunTestAsync("4. PngRoundTripTests", TestPngRoundTripAsync);
            await RunTestAsync("5. UltraHdrJpegTests", TestUltraHdrJpegAsync);
            await RunTestAsync("6. JxlRoundTripTests", TestJxlRoundTripAsync);
            await RunTestAsync("7. CrossFormatTests", TestCrossFormatAsync);
            RunTest("8. Win2DRenderPipelineTests", TestWin2DRenderPipeline);
            RunTest("9. InkCompositionTests", TestInkComposition);
            await RunTestAsync("10. RegressionTests", TestRegressionsAsync);
            await RunTestAsync("11. UltraHdrSdrLayerAndQualityTests", TestUltraHdrSdrLayerAndQualityAsync);
            RunTest("12. LiveHighlighterPreviewTests", TestLiveHighlighterPreview);
            await RunTestAsync("13. UltraHdrPngTests", TestUltraHdrPngAsync);
            RunTest("14. ColorPickerTests", TestColorPicker);
            RunTest("15. VectorAnnotationsTests", TestVectorAnnotations);
            RunTest("16. ShortcutAndUiLogicTests", TestShortcutAndUiLogic);
            RunTest("17. PolishAndRegressionTests", TestPolishAndRegression);
            RunTest("18. UndoRedoHistoryTests", TestUndoRedoHistory);
            RunTest("19. LayerZOrderTests", TestLayerZOrder);
            RunTest("20. CrossScreenScreenshotTests", TestCrossScreenScreenshot);
            RunTest("21. SettingsAndToolStatusTests", TestSettingsAndToolStatus);
            await RunTestAsync("22. ClipboardAndPinTests", TestClipboardAndPinAsync);
            RunTest("23. MemoryOptimizationTests", TestMemoryOptimization);
            RunTest("24. SingleInstanceTests", TestSingleInstance);
        }

        private static void RunTest(string name, Action action)
        {
            Console.WriteLine($"--- 运行 {name} ---");
            try
            {
                action();
                Console.WriteLine($"[PASS] {name}\n");
                _passed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] {name}: {ex.Message}\n{ex.StackTrace}\n");
                _failed++;
                _failures.Add($"{name}: {ex.Message}");
            }
        }

        private static async Task RunTestAsync(string name, Func<Task> action)
        {
            Console.WriteLine($"--- 运行 {name} ---");
            try
            {
                await action();
                Console.WriteLine($"[PASS] {name}\n");
                _passed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] {name}: {ex.Message}\n{ex.StackTrace}\n");
                _failed++;
                _failures.Add($"{name}: {ex.Message}");
            }
        }

        private static void Assert(bool cond, string message)
        {
            if (!cond) throw new Exception("断言失败: " + message);
        }

        private static void AssertNear(double actual, double expected, double tol, string label)
        {
            if (double.IsNaN(actual) || Math.Abs(actual - expected) > tol)
                throw new Exception($"断言失败 [{label}]: 期望 {expected:F6}, 实际 {actual:F6}, 差值 {Math.Abs(actual - expected):F6} > 容差 {tol:F6}");
        }

        private static void AssertRelNear(double actual, double expected, double relTol, double absFloor, string label)
        {
            double tol = Math.Max(absFloor, Math.Abs(expected) * relTol);
            AssertNear(actual, expected, tol, label);
        }

        #region 1. ColorMathTests

        private static void TestColorMath()
        {
            // 矩阵正逆与 D65 白点不变性
            var pairs = new (string Name, Matrix3x3D Fwd, Matrix3x3D Inv)[]
            {
                ("BT.709<->XYZ", ColorMath.Bt709ToXyz, ColorMath.XyzToBt709),
                ("BT.2020<->BT.709", ColorMath.Bt2020ToBt709, ColorMath.Bt709ToBt2020),
                ("DisplayP3<->BT.709", ColorMath.DisplayP3ToBt709, ColorMath.Bt709ToDisplayP3),
                ("DCI-P3<->BT.709", ColorMath.DciP3ToBt709, ColorMath.Bt709ToDciP3),
                ("AdobeRGB<->BT.709", ColorMath.AdobeRgbToBt709, ColorMath.Bt709ToAdobeRgb),
                ("BT.601_525<->BT.709", ColorMath.Bt601_525ToBt709, ColorMath.Bt709ToBt601_525),
                ("BT.601_625<->BT.709", ColorMath.Bt601_625ToBt709, ColorMath.Bt709ToBt601_625),
                ("BradfordD50<->D65", ColorMath.BradfordD50ToD65, ColorMath.BradfordD65ToD50),
            };

            foreach (var (name, fwd, inv) in pairs)
            {
                var id = fwd * inv;
                AssertNear(id.M00, 1, 1e-12, $"{name}.M00");
                AssertNear(id.M11, 1, 1e-12, $"{name}.M11");
                AssertNear(id.M22, 1, 1e-12, $"{name}.M22");
                AssertNear(id.M01, 0, 1e-12, $"{name}.M01");
                AssertNear(id.M10, 0, 1e-12, $"{name}.M10");
                AssertNear(id.M20, 0, 1e-12, $"{name}.M20");

                if (!name.Contains("XYZ") && !name.Contains("Bradford"))
                {
                    fwd.Transform(1, 1, 1, out double wr, out double wg, out double wb);
                    AssertNear(wr, 1, 1e-6, $"{name} white.R");
                    AssertNear(wg, 1, 1e-6, $"{name} white.G");
                    AssertNear(wb, 1, 1e-6, $"{name} white.B");
                }
            }

            // sRGB / PQ / HLG / BT.709 往返
            double[] samples = { 0.0, 0.001, 0.01, 0.04, 0.1, 0.25, 0.5, 0.75, 0.9, 1.0 };
            foreach (var x in samples)
            {
                AssertNear(ColorMath.LinearToSrgb(ColorMath.SrgbToLinear(x)), x, 1e-6, $"sRGB roundtrip {x}");
                AssertNear(ColorMath.LinearNormalizedToPq(ColorMath.PqToLinearNormalized(x)), x, 1e-6, $"PQ roundtrip {x}");
                AssertNear(ColorMath.HlgOetf(ColorMath.HlgInverseOetf(x)), x, 1e-6, $"HLG roundtrip {x}");
                AssertNear(ColorMath.LinearToBt709(ColorMath.Bt709ToLinear(x)), x, 1e-6, $"BT.709 roundtrip {x}");
            }

            // PQ 关键物理亮度点
            AssertRelNear(ColorMath.PqToLinearNormalized(0.58068888) * 10000.0, 203.0, 0.002, 0.2, "PQ 203 nits");
            AssertRelNear(ColorMath.PqToLinearNormalized(0.751827) * 10000.0, 1000.0, 0.002, 1.0, "PQ 1000 nits");
            AssertRelNear(ColorMath.PqToLinearNormalized(1.0) * 10000.0, 10000.0, 1e-5, 0.1, "PQ 10000 nits");

            // HLG 75% 信号 ≈ 203 nits (1000 nits 峰值，gamma=1.2)
            float[] hlgTest = { 0.75f, 0.75f, 0.75f, 1.0f };
            float[] hlgWork = ColorMath.ConvertCicpRgbaToWorkingScRgb(hlgTest, 1, CicpColorSpace.Bt2020Hlg, 1000.0);
            AssertRelNear(hlgWork[0] * 80.0, 203.0, 0.01, 2.0, "HLG 75% -> 203 nits");

            // FP16 <-> FP32 往返
            float[] fSamples = { 0f, -0.5f, 0.01f, 0.18f, 1.0f, 2.5f, 12.5f, 125.0f, 1000.0f };
            foreach (var f in fSamples)
            {
                ushort h = ColorMath.FloatToHalf(f);
                float back = ColorMath.HalfToFloat(h);
                AssertRelNear(back, f, 0.002, 0.0005, $"FP16 roundtrip {f}");
            }

            // Display P3 纯红转 scRGB 验证广色域特性
            ColorMath.DisplayP3ToBt709.Transform(1, 0, 0, out double pr, out double pg, out double pb);
            Console.WriteLine($"  Display P3 纯红 -> scRGB: ({pr:F4}, {pg:F4}, {pb:F4})");
            AssertNear(pr, 1.2249, 0.002, "P3 Red->scRGB R");
            AssertNear(pg, -0.0420, 0.002, "P3 Red->scRGB G");
            AssertNear(pb, -0.0196, 0.002, "P3 Red->scRGB B");
        }

        #endregion

        #region 2. IccProfileTests

        private static void TestIccProfiles()
        {
            byte[] p3Icc = IccProfileParser.BuildDisplayP3IccProfile();
            var parsedP3 = IccProfileParser.Parse(p3Icc);
            Assert(parsedP3 != null && parsedP3.IsMatrixShaper, "Display P3 ICC 应解析为 MatrixShaper");
            Assert(parsedP3.Description.Contains("Display P3"), "Display P3 desc 应匹配");

            float[] p3Red = { 1.0f, 0.0f, 0.0f, 1.0f };
            float[] work = IccProfileParser.ConvertIccRgbaToWorkingScRgb(p3Red, 1, 1, parsedP3, _device);
            AssertNear(work[0], 1.2249, 0.005, "ICC P3 Red R");
            AssertNear(work[1], -0.0420, 0.005, "ICC P3 Red G");
            AssertNear(work[2], -0.0196, 0.005, "ICC P3 Red B");

            float[] back = IccProfileParser.ConvertWorkingScRgbToIccRgba(work, 1, 1, parsedP3, LuminanceReference.SdrRelative, _device);
            AssertNear(back[0], 1.0, 0.002, "ICC P3 Red 往返 R");
            AssertNear(back[1], 0.0, 0.002, "ICC P3 Red 往返 G");
            AssertNear(back[2], 0.0, 0.002, "ICC P3 Red 往返 B");

            // Adobe RGB
            byte[] adobeIcc = IccProfileParser.BuildAdobeRgbIccProfile();
            var parsedAdobe = IccProfileParser.Parse(adobeIcc);
            Assert(parsedAdobe != null && parsedAdobe.IsMatrixShaper, "Adobe RGB ICC 解析");
            float[] adobeMid = { 0.5f, 0.8f, 0.3f, 1.0f };
            var aw = IccProfileParser.ConvertIccRgbaToWorkingScRgb(adobeMid, 1, 1, parsedAdobe, _device);
            var ab = IccProfileParser.ConvertWorkingScRgbToIccRgba(aw, 1, 1, parsedAdobe, LuminanceReference.SdrRelative, _device);
            AssertNear(ab[0], 0.5, 0.002, "AdobeRGB 往返 R");
            AssertNear(ab[1], 0.8, 0.002, "AdobeRGB 往返 G");
            AssertNear(ab[2], 0.3, 0.002, "AdobeRGB 往返 B");

            // ICC v4.4 带 cicp tag
            byte[] cicpIcc = IccProfileParser.BuildMatrixTrcIccProfile(
                "BT2020 PQ ICC", 0.708, 0.292, 0.170, 0.797, 0.131, 0.046,
                ColorMath.D65X, ColorMath.D65Y, pureGamma: 2.2, cicp: CicpColorSpace.Bt2020Pq);
            var parsedCicp = IccProfileParser.Parse(cicpIcc);
            Assert(parsedCicp.Cicp.HasValue && parsedCicp.IsLikelyHdr, "ICC cicp tag 应被识别为 HDR");
            Assert(parsedCicp.Cicp.Value.Equals(CicpColorSpace.Bt2020Pq), "ICC cicp 值应匹配 BT.2020 PQ");
            Console.WriteLine("  ICC 解析与 Matrix+TRC / cicp tag 转换全部通过");
        }

        #endregion

        #region 3. JxrRoundTripTests

        private static async Task TestJxrRoundTripAsync()
        {
            // 3A. HDR FP16 scRGB JXR (含 0, 40, 80, 200, 1000 nits + 广色域负值)
            int w = 64, h = 64;
            float[] src = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    float r, g, b;
                    if (y < 16) { r = g = b = 0.0f; } // 0 nits
                    else if (y < 32) { r = g = b = 0.5f; } // 40 nits
                    else if (y < 48) { r = g = b = 2.5f; } // 200 nits
                    else if (x < 32) { r = g = b = 12.5f; } // 1000 nits
                    else { r = 1.225f; g = -0.042f; b = -0.020f; } // Display P3 广色域红
                    src[i] = r; src[i + 1] = g; src[i + 2] = b; src[i + 3] = 1.0f;
                }
            }

            var hdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                IsFloatingPoint = true
            };

            byte[] jxrBytes = await JxrMetadataCodec.EncodeAsync(src, w, h, hdrInfo, _device);
            string jxrPath = Path.Combine(_tempDir, "test_hdr.jxr");
            File.WriteAllBytes(jxrPath, jxrBytes);

            using (var doc = await JxrMetadataCodec.DecodeAsync(jxrBytes, _device))
            {
                Console.WriteLine($"  HDR JXR 解码: {doc.ColorInfo.DisplaySummary}, 峰值 {doc.ColorInfo.EstimatedMaxLuminanceNits:F1} nits");
                Assert(doc.ColorInfo.IsHdr, "HDR JXR 必须识别为 HDR");
                Assert(doc.ColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits, "HDR JXR 基准应为 HdrAbsolute80Nits");

                // 验证各块亮度与广色域负值
                CheckPixel(doc, 10, 8, 0.0f, 0.0f, 0.0f, 0.02f, "JXR 0 nits");
                CheckPixel(doc, 10, 24, 0.5f, 0.5f, 0.5f, 0.03f, "JXR 40 nits");
                CheckPixel(doc, 10, 40, 2.5f, 2.5f, 2.5f, 0.05f, "JXR 200 nits");
                CheckPixel(doc, 10, 56, 12.5f, 12.5f, 12.5f, 0.25f, "JXR 1000 nits");
                CheckPixel(doc, 48, 56, 1.225f, -0.042f, -0.020f, 0.06f, "JXR 广色域负值");

                // 模拟叠加半透明红色笔迹 + 裁切
                byte[] overlay = new byte[w * h * 4];
                for (int y = 20; y < 30; y++)
                {
                    for (int x = 20; x < 30; x++)
                    {
                        int i = (y * w + x) * 4;
                        overlay[i] = 0; overlay[i + 1] = 0; overlay[i + 2] = 255; overlay[i + 3] = 255; // 不透明纯红 BGRA
                    }
                }
                var display = DisplayColorState.CreateSimulatedHdr(200f, 1000f);
                float gain = ImageEditorPipeline.ComputeInkWhiteGain(doc.ColorInfo, display);
                ImageEditorPipeline.CompositeBgra8OverlayOnLinearRgba(doc.WorkingLinearRgba, overlay, w * h, gain);
                doc.RebuildGpuBitmap(_device);
                ImageEditorPipeline.Crop(doc, new Rect(16, 16, 48, 48), _device);

                byte[] editedBytes = await JxrMetadataCodec.EncodeAsync(doc.WorkingLinearRgba, doc.PixelWidth, doc.PixelHeight, doc.ColorInfo, _device);
                using (var re = await JxrMetadataCodec.DecodeAsync(editedBytes, _device))
                {
                    Assert(re.PixelWidth == 48 && re.PixelHeight == 48, "JXR 裁切尺寸应为 48x48");
                    Assert(re.ColorInfo.IsHdr, "编辑保存后 JXR 仍应为 HDR");
                    // 笔迹 (24,24) 裁切后在 (8,8)，纯红在 200 nits 白点下应 ≈ (2.5, 0, 0)
                    CheckPixel(re, 8, 8, 2.5f, 0.0f, 0.0f, 0.1f, "JXR 编辑笔迹(200 nits 红)");
                    // 1000 nits 原位置 (10,56) -> 裁切后在 (-6,40)，看原 (20,56) -> (4,40)
                    CheckPixel(re, 4, 40, 12.5f, 12.5f, 12.5f, 0.25f, "JXR 编辑后保留 1000 nits");
                }
            }

            // 3B. SDR JXR + Display P3 ICC 保留测试
            byte[] p3Icc = IccProfileParser.BuildDisplayP3IccProfile();
            var sdrP3Info = new ImageColorInfo
            {
                Kind = ColorEncodingKind.IccProfile,
                LuminanceReference = LuminanceReference.SdrRelative,
                IsHdr = false,
                BitDepth = 8,
                IccProfileBytes = p3Icc,
                IccProfileDescription = "Display P3"
            };
            float[] sdrP3Pixels = new float[32 * 32 * 4];
            for (int p = 0; p < 32 * 32; p++)
            {
                sdrP3Pixels[p * 4] = 1.2249f;
                sdrP3Pixels[p * 4 + 1] = -0.0420f;
                sdrP3Pixels[p * 4 + 2] = -0.0196f;
                sdrP3Pixels[p * 4 + 3] = 1.0f;
            }
            byte[] sdrJxrBytes = await JxrMetadataCodec.EncodeAsync(sdrP3Pixels, 32, 32, sdrP3Info, _device);
            using (var doc = await JxrMetadataCodec.DecodeAsync(sdrJxrBytes, _device))
            {
                Assert(!doc.ColorInfo.IsHdr, "SDR JXR 应识别为 SDR");
                Assert(doc.ColorInfo.IccProfileBytes != null && doc.ColorInfo.IccProfileBytes.Length == p3Icc.Length, "SDR JXR 应保留 0x8773 ICC");
                CheckPixel(doc, 16, 16, 1.2249f, -0.0420f, -0.0196f, 0.04f, "SDR P3 JXR 广色域还原");
            }
            Console.WriteLine("  HDR FP16 scRGB 与 SDR Display P3 ICC JXR 往返验证全部通过");
        }

        #endregion

        #region 4. PngRoundTripTests

        private static async Task TestPngRoundTripAsync()
        {
            int w = 64, h = 64;

            // 4A. SDR 8-bit Alpha PNG
            var sdrInfo = new ImageColorInfo { Kind = ColorEncodingKind.Srgb, LuminanceReference = LuminanceReference.SdrRelative, BitDepth = 8 };
            float[] alphaSrc = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                alphaSrc[p * 4] = 0.5f; alphaSrc[p * 4 + 1] = 0.2f; alphaSrc[p * 4 + 2] = 0.8f; alphaSrc[p * 4 + 3] = 0.5f;
            }
            byte[] sdrPng = await PngMetadataCodec.EncodeAsync(alphaSrc, w, h, sdrInfo, 96f, 96f, null, _device);
            using (var doc = await PngMetadataCodec.DecodeAsync(sdrPng, _device))
            {
                Assert(!doc.ColorInfo.IsHdr && doc.HasAlpha, "SDR Alpha PNG 属性");
                CheckPixel(doc, 10, 10, 0.5f, 0.2f, 0.8f, 0.02f, "SDR Alpha PNG 颜色(无黑边)");
                AssertNear(doc.WorkingLinearRgba[3], 0.5f, 0.01f, "SDR Alpha PNG A");
            }

            // 4B. 广色域 Display P3 ICC PNG
            byte[] p3Icc = IccProfileParser.BuildDisplayP3IccProfile();
            var p3Info = new ImageColorInfo
            {
                Kind = ColorEncodingKind.IccProfile,
                LuminanceReference = LuminanceReference.SdrRelative,
                BitDepth = 8,
                IccProfileBytes = p3Icc,
                IccProfileDescription = "Display P3"
            };
            float[] p3Src = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                p3Src[p * 4] = 1.2249f; p3Src[p * 4 + 1] = -0.0420f; p3Src[p * 4 + 2] = -0.0196f; p3Src[p * 4 + 3] = 1.0f;
            }
            byte[] p3Png = await PngMetadataCodec.EncodeAsync(p3Src, w, h, p3Info, 96f, 96f, null, _device);
            using (var doc = await PngMetadataCodec.DecodeAsync(p3Png, _device))
            {
                Assert(doc.ColorInfo.IccProfileBytes != null && doc.ColorInfo.IccProfileBytes.Length == p3Icc.Length, "P3 PNG 应保留 iCCP");
                CheckPixel(doc, 10, 10, 1.2249f, -0.0420f, -0.0196f, 0.02f, "P3 PNG 颜色还原");
            }

            // 4C. HDR 16-bit BT.2020 PQ PNG (cICP + mDCV + cLLI)
            float[] hdrSrc = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    float nits = y < 16 ? 50f : (y < 32 ? 203f : (y < 48 ? 1000f : 4000f));
                    float v = nits / 80.0f;
                    hdrSrc[i] = v; hdrSrc[i + 1] = v; hdrSrc[i + 2] = v; hdrSrc[i + 3] = 1.0f;
                }
            }
            var pqInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Cicp,
                Cicp = CicpColorSpace.Bt2020Pq,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                MasteringDisplay = MasteringDisplayInfo.CreateDefaultBt2020(4000f, 0.0001f)
            };
            byte[] pqPng = await PngMetadataCodec.EncodeAsync(hdrSrc, w, h, pqInfo, 96f, 96f, null, _device);
            string pqPngPath = Path.Combine(_tempDir, "test_hdr_pq.png");
            File.WriteAllBytes(pqPngPath, pqPng);

            using (var doc = await PngMetadataCodec.DecodeAsync(pqPng, _device))
            {
                Console.WriteLine($"  HDR PQ PNG 解码: {doc.ColorInfo.DisplaySummary}, MaxCLL={doc.ColorInfo.ContentLightLevel?.MaxCllNits:F1} nits");
                Assert(doc.ColorInfo.IsHdr && doc.ColorInfo.Cicp.Value.Equals(CicpColorSpace.Bt2020Pq), "PQ PNG cICP");
                Assert(doc.ColorInfo.MasteringDisplay.HasValue, "PQ PNG mDCV");
                Assert(doc.ColorInfo.ContentLightLevel.HasValue, "PQ PNG cLLI");
                AssertRelNear(doc.ColorInfo.ContentLightLevel.Value.MaxCllNits, 4000.0, 0.01, 2.0, "PQ PNG cLLI MaxCLL");
                CheckPixel(doc, 10, 8, 50f / 80f, 50f / 80f, 50f / 80f, 0.01f, "PQ PNG 50 nits");
                CheckPixel(doc, 10, 24, 203f / 80f, 203f / 80f, 203f / 80f, 0.02f, "PQ PNG 203 nits");
                CheckPixel(doc, 10, 40, 1000f / 80f, 1000f / 80f, 1000f / 80f, 0.08f, "PQ PNG 1000 nits");
                CheckPixel(doc, 10, 56, 4000f / 80f, 4000f / 80f, 4000f / 80f, 0.25f, "PQ PNG 4000 nits");
            }

            // ffprobe 第三方交叉验证 HDR PQ PNG
            string ffprobeOut = RunProcess("ffprobe", $"-v error -show_entries stream=pix_fmt,color_primaries,color_transfer,color_space,width,height -of default=nw=1 \"{pqPngPath}\"");
            Console.WriteLine("  ffprobe HDR PQ PNG:\n    " + ffprobeOut.Trim().Replace("\n", "\n    "));
            Assert(ffprobeOut.Contains("bt2020"), "ffprobe 应识别 PQ PNG primaries=bt2020");
            Assert(ffprobeOut.Contains("smpte2084"), "ffprobe 应识别 PQ PNG transfer=smpte2084");
            Assert(ffprobeOut.Contains("rgba64") || ffprobeOut.Contains("rgb48"), "ffprobe 应识别 PQ PNG 为 16-bit");

            // 4D. HDR 16-bit BT.2020 HLG PNG
            var hlgInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Cicp,
                Cicp = CicpColorSpace.Bt2020Hlg,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                MasteringDisplay = MasteringDisplayInfo.CreateDefaultBt2020(1000f, 0.0001f)
            };
            float[] hlgSrc = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                float v = 203f / 80f;
                hlgSrc[p * 4] = v; hlgSrc[p * 4 + 1] = v; hlgSrc[p * 4 + 2] = v; hlgSrc[p * 4 + 3] = 1.0f;
            }
            byte[] hlgPng = await PngMetadataCodec.EncodeAsync(hlgSrc, w, h, hlgInfo, 96f, 96f, null, _device);
            string hlgPngPath = Path.Combine(_tempDir, "test_hdr_hlg.png");
            File.WriteAllBytes(hlgPngPath, hlgPng);
            using (var doc = await PngMetadataCodec.DecodeAsync(hlgPng, _device))
            {
                Assert(doc.ColorInfo.IsHdr && doc.ColorInfo.Cicp.Value.Equals(CicpColorSpace.Bt2020Hlg), "HLG PNG cICP");
                CheckPixel(doc, 10, 10, 203f / 80f, 203f / 80f, 203f / 80f, 0.03f, "HLG PNG 203 nits");
            }
            string ffprobeHlg = RunProcess("ffprobe", $"-v error -show_entries stream=color_primaries,color_transfer -of default=nw=1 \"{hlgPngPath}\"");
            Console.WriteLine("  ffprobe HDR HLG PNG:\n    " + ffprobeHlg.Trim().Replace("\n", "\n    "));
            Assert(ffprobeHlg.Contains("arib-std-b67"), "ffprobe 应识别 HLG PNG transfer=arib-std-b67");
        }

        #endregion

        #region 5. UltraHdrJpegTests

        private static async Task TestUltraHdrJpegAsync()
        {
            int w = 64, h = 64;

            // 5A. SDR JPEG + Display P3 ICC
            byte[] p3Icc = IccProfileParser.BuildDisplayP3IccProfile();
            var sdrP3Info = new ImageColorInfo
            {
                Kind = ColorEncodingKind.IccProfile,
                LuminanceReference = LuminanceReference.SdrRelative,
                BitDepth = 8,
                IccProfileBytes = p3Icc,
                IccProfileDescription = "Display P3"
            };
            float[] sdrPixels = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                sdrPixels[p * 4] = 0.5f; sdrPixels[p * 4 + 1] = 0.3f; sdrPixels[p * 4 + 2] = 0.1f; sdrPixels[p * 4 + 3] = 1.0f;
            }
            byte[] sdrJpeg = await UltraHdrJpegCodec.EncodeAsync(sdrPixels, w, h, sdrP3Info, 96f, 96f, null, _device);
            using (var doc = await UltraHdrJpegCodec.DecodeAsync(sdrJpeg, _device))
            {
                Assert(!doc.ColorInfo.IsHdr, "SDR JPEG 不应识别为 HDR");
                Assert(doc.ColorInfo.IccProfileBytes != null && doc.ColorInfo.IccProfileBytes.Length == p3Icc.Length, "SDR JPEG 应保留 P3 ICC");
                CheckPixel(doc, 32, 32, 0.5f, 0.3f, 0.1f, 0.03f, "SDR P3 JPEG 往返");
            }

            // 5B. Ultra HDR JPEG (含 SDR 灰阶 + 2x/4x/6x HDR 高光 + Display P3 主图 ICC)
            float[] uhdrSrc = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    float v = y < 16 ? 0.5f : (y < 32 ? 2.0f : (y < 48 ? 4.0f : 6.0f));
                    uhdrSrc[i] = v; uhdrSrc[i + 1] = v; uhdrSrc[i + 2] = v; uhdrSrc[i + 3] = 1.0f;
                }
            }
            var uhdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.IccProfile,
                LuminanceReference = LuminanceReference.HdrRelative,
                IsHdr = true,
                BitDepth = 8,
                IccProfileBytes = p3Icc,
                IccProfileDescription = "Display P3"
            };
            byte[] uhdrBytes = await UltraHdrJpegCodec.EncodeAsync(uhdrSrc, w, h, uhdrInfo, 96f, 96f, null, _device, forceUltraHdr: true);
            string uhdrPath = Path.Combine(_tempDir, "test_ultrahdr.jpg");
            File.WriteAllBytes(uhdrPath, uhdrBytes);

            // 验证原图可被 UWP BitmapDecoder 当作普通 JPEG 解码
            using (var ras = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(ras.GetOutputStreamAt(0))) { writer.WriteBytes(uhdrBytes); await writer.StoreAsync(); }
                ras.Seek(0);
                var dec = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, ras);
                Assert(dec.PixelWidth == w && dec.PixelHeight == h, "Ultra HDR Primary 应兼容普通 JPEG 解码器");
            }

            // 验证 Ultra HDR 二进制包含 ISO 21496-1 URN、XMP hdrgm、MPF
            string asciiView = Encoding.ASCII.GetString(uhdrBytes);
            Assert(asciiView.Contains("urn:iso:std:iso:ts:21496:-1"), "Ultra HDR 应包含 ISO 21496-1 APP2");
            Assert(asciiView.Contains("hdrgm:GainMapMax"), "Ultra HDR Secondary 应包含 XMP hdrgm:GainMapMax");
            Assert(asciiView.Contains("MPF\0"), "Ultra HDR Primary 应包含 MPF APP2");

            // 验证二进制 MPF 偏移精确指向 Secondary JPEG 0xFF 0xD8
            VerifyMpfPointer(uhdrBytes);

            using (var doc = await UltraHdrJpegCodec.DecodeAsync(uhdrBytes, _device))
            {
                Console.WriteLine($"  Ultra HDR 解码: {doc.ColorInfo.DisplaySummary}, Headroom={doc.ColorInfo.EstimatedMaxHeadroom:F2}x");
                Assert(doc.OriginalFormat == ImageFileFormat.UltraHdrJpeg, "应识别为 UltraHdrJpeg");
                Assert(doc.ColorInfo.IsHdr, "Ultra HDR 必须识别为 HDR");
                Assert(doc.ColorInfo.IccProfileBytes != null && doc.ColorInfo.IccProfileBytes.Length == p3Icc.Length, "Ultra HDR 应保留主图 ICC");

                CheckPixel(doc, 32, 8, 0.5f, 0.5f, 0.5f, 0.08f, "Ultra HDR 0.5x SDR");
                CheckPixel(doc, 32, 24, 2.0f, 2.0f, 2.0f, 0.25f, "Ultra HDR 2x HDR");
                CheckPixel(doc, 32, 40, 4.0f, 4.0f, 4.0f, 0.45f, "Ultra HDR 4x HDR");
                CheckPixel(doc, 32, 56, 6.0f, 6.0f, 6.0f, 0.65f, "Ultra HDR 6x HDR");

                // 裁切 + 笔迹后重新保存为 Ultra HDR
                ImageEditorPipeline.Crop(doc, new Rect(0, 16, 48, 48), _device);
                byte[] editedUhdr = await UltraHdrJpegCodec.EncodeAsync(doc.WorkingLinearRgba, doc.PixelWidth, doc.PixelHeight, doc.ColorInfo, 96f, 96f, null, _device, forceUltraHdr: true);
                VerifyMpfPointer(editedUhdr);
                using (var re = await UltraHdrJpegCodec.DecodeAsync(editedUhdr, _device))
                {
                    Assert(re.PixelWidth == 48 && re.PixelHeight == 48, "Ultra HDR 裁切尺寸");
                    Assert(re.ColorInfo.IsHdr && re.OriginalFormat == ImageFileFormat.UltraHdrJpeg, "Ultra HDR 编辑后仍为 Ultra HDR");
                    CheckPixel(re, 24, 24, 4.0f, 4.0f, 4.0f, 0.45f, "Ultra HDR 编辑后 4x 高光");
                }
            }

            // 5C. 仅 XMP hdrgm（剥离 ISO 21496-1 APP2）旧版 Ultra HDR 解码兼容测试
            byte[] xmpOnlyUhdr = StripIso21496Segments(uhdrBytes);
            using (var doc = await UltraHdrJpegCodec.DecodeAsync(xmpOnlyUhdr, _device))
            {
                Assert(doc.OriginalFormat == ImageFileFormat.UltraHdrJpeg && doc.ColorInfo.IsHdr, "仅 XMP hdrgm Ultra HDR 应被正确识别");
                CheckPixel(doc, 32, 40, 4.0f, 4.0f, 4.0f, 0.45f, "仅 XMP hdrgm 4x 高光");
            }

            // 5D. 1/4 分辨率 GainMap (32x32 GainMap 对应 64x64 Primary) 双线性上采样解码测试
            byte[] quarterGmUhdr = await BuildSyntheticQuarterResUltraHdrAsync(w, h);
            using (var doc = await UltraHdrJpegCodec.DecodeAsync(quarterGmUhdr, _device))
            {
                Assert(doc.OriginalFormat == ImageFileFormat.UltraHdrJpeg && doc.ColorInfo.IsHdr, "1/4 分辨率 GainMap 应被识别为 Ultra HDR");
                Assert(doc.ColorInfo.GainMap.GainMapWidth == w / 2 && doc.ColorInfo.GainMap.GainMapHeight == h / 2, "GainMap 尺寸应为 32x32");
                CheckPixel(doc, 16, 16, 1.0f, 1.0f, 1.0f, 0.15f, "1/4 GainMap 左半 SDR 白");
                CheckPixel(doc, 48, 16, 4.0f, 4.0f, 4.0f, 0.45f, "1/4 GainMap 右半 4x HDR");
            }

            // 5E. 3 通道 RGB GainMap 往返测试（红通道 5x，绿通道 1x，蓝通道 0.5x）
            float[] mcSrc = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                mcSrc[p * 4] = 5.0f; mcSrc[p * 4 + 1] = 1.0f; mcSrc[p * 4 + 2] = 0.5f; mcSrc[p * 4 + 3] = 1.0f;
            }
            var mcInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Srgb,
                LuminanceReference = LuminanceReference.HdrRelative,
                IsHdr = true,
                BitDepth = 8,
                GainMap = new GainMapMetadata { IsMultiChannel = true }
            };
            byte[] mcUhdr = await UltraHdrJpegCodec.EncodeAsync(mcSrc, w, h, mcInfo, 96f, 96f, null, _device, forceUltraHdr: true);
            VerifyMpfPointer(mcUhdr);
            using (var doc = await UltraHdrJpegCodec.DecodeAsync(mcUhdr, _device))
            {
                Assert(doc.ColorInfo.GainMap.IsMultiChannel, "3 通道 GainMap 标志应保持 true");
                CheckPixel(doc, 32, 32, 5.0f, 1.0f, 0.5f, 0.5f, "3 通道 GainMap 色彩还原");
            }

            Console.WriteLine("  SDR JPEG 与 Ultra HDR JPEG (ISO 21496-1 / 仅XMP / MPF偏移 / 1/4 GainMap / 3通道) 验证全部通过");
        }

        private static void VerifyMpfPointer(byte[] jpeg)
        {
            byte[] mpfSig = Encoding.ASCII.GetBytes("MPF\0");
            int pos = 2;
            while (pos + 4 < jpeg.Length && jpeg[pos] == 0xFF)
            {
                byte marker = jpeg[pos + 1];
                if (marker == 0xDA || marker == 0xD9) break;
                int segLen = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
                int pStart = pos + 4;
                if (marker == 0xE2 && segLen - 2 >= mpfSig.Length + 8)
                {
                    bool match = true;
                    for (int i = 0; i < mpfSig.Length; i++)
                        if (jpeg[pStart + i] != mpfSig[i]) { match = false; break; }
                    if (match)
                    {
                        int tiffStart = pStart + mpfSig.Length;
                        bool be = jpeg[tiffStart] == 'M' && jpeg[tiffStart + 1] == 'M';
                        Func<int, ushort> r16 = o => be ? (ushort)((jpeg[o] << 8) | jpeg[o + 1]) : (ushort)(jpeg[o] | (jpeg[o + 1] << 8));
                        Func<int, uint> r32 = o => be
                            ? ((uint)jpeg[o] << 24) | ((uint)jpeg[o + 1] << 16) | ((uint)jpeg[o + 2] << 8) | jpeg[o + 3]
                            : (uint)(jpeg[o] | (jpeg[o + 1] << 8) | (jpeg[o + 2] << 16) | (jpeg[o + 3] << 24));
                        int ifd = tiffStart + (int)r32(tiffStart + 4);
                        ushort cnt = r16(ifd);
                        int entryOff = -1;
                        for (int i = 0; i < cnt; i++)
                        {
                            int ep = ifd + 2 + i * 12;
                            if (r16(ep) == 0xB002) entryOff = tiffStart + (int)r32(ep + 8);
                        }
                        Assert(entryOff > 0, "MPF 应包含 MPEntry");
                        int e1 = entryOff + 16;
                        uint secSize = r32(e1 + 4);
                        uint secRel = r32(e1 + 8);
                        int abs = tiffStart + (int)secRel;
                        Assert(abs > 0 && abs + secSize == jpeg.Length, $"MPF Secondary 范围应精确到文件末尾 (abs={abs}, size={secSize}, total={jpeg.Length})");
                        Assert(jpeg[abs] == 0xFF && jpeg[abs + 1] == 0xD8, $"MPF 偏移处字节应为 0xFF 0xD8，实际 0x{jpeg[abs]:X2} 0x{jpeg[abs + 1]:X2}");
                        return;
                    }
                }
                pos = pStart + (segLen - 2);
            }
            throw new Exception("未找到 APP2 MPF 段");
        }

        private static byte[] StripIso21496Segments(byte[] data)
        {
            byte[] sig = Encoding.ASCII.GetBytes("urn:iso:std:iso:ts:21496:-1\0");
            using (var ms = new MemoryStream())
            {
                int i = 0;
                while (i < data.Length)
                {
                    if (i + 4 < data.Length && data[i] == 0xFF && data[i + 1] == 0xE2)
                    {
                        int segLen = (data[i + 2] << 8) | data[i + 3];
                        int pStart = i + 4;
                        if (segLen - 2 >= sig.Length)
                        {
                            bool match = true;
                            for (int k = 0; k < sig.Length; k++)
                                if (data[pStart + k] != sig[k]) { match = false; break; }
                            if (match)
                            {
                                // 保持文件长度不变以免破坏 MPF 偏移，直接修改 URN 字节使解析器忽略 ISO 段
                                ms.Write(data, i, 4);
                                ms.WriteByte((byte)'X');
                                ms.Write(data, i + 5, segLen - 3);
                                i += segLen + 2;
                                continue;
                            }
                        }
                    }
                    ms.WriteByte(data[i++]);
                }
                return ms.ToArray();
            }
        }

        private static async Task<byte[]> BuildSyntheticQuarterResUltraHdrAsync(int w, int h)
        {
            byte[] white = new byte[w * h * 4];
            for (int i = 0; i < white.Length; i++) white[i] = 255;

            byte[] gm = new byte[(w / 2) * (h / 2) * 4];
            for (int y = 0; y < h / 2; y++)
            {
                for (int x = 0; x < w / 2; x++)
                {
                    int i = (y * (w / 2) + x) * 4;
                    byte v = x < w / 4 ? (byte)0 : (byte)255; // 左半 0 -> 1x, 右半 1 -> 4x (log2(4)=2.0)
                    gm[i] = gm[i + 1] = gm[i + 2] = v; gm[i + 3] = 255;
                }
            }

            async Task<byte[]> EncodeRawJpegAsync(byte[] rgba, int iw, int ih)
            {
                using (var ras = new InMemoryRandomAccessStream())
                {
                    var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras);
                    enc.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore, (uint)iw, (uint)ih, 96, 96, rgba);
                    await enc.FlushAsync();
                    ras.Seek(0);
                    byte[] b = new byte[ras.Size];
                    using (var r = new DataReader(ras.GetInputStreamAt(0))) { await r.LoadAsync((uint)ras.Size); r.ReadBytes(b); }
                    return b;
                }
            }

            byte[] prim = await EncodeRawJpegAsync(white, w, h);
            byte[] secRaw = await EncodeRawJpegAsync(gm, w / 2, h / 2);

            string xmp = @"<?xpacket begin=""&#xFEFF;"" id=""W5M0MpCehiHzreSzNTczkc9d""?>
<x:xmpmeta xmlns:x=""adobe:ns:meta/""><rdf:RDF xmlns:rdf=""http://www.w3.org/1999/02/22-rdf-syntax-ns#"">
<rdf:Description rdf:about="""" xmlns:hdrgm=""http://ns.adobe.com/hdr-gain-map/1.0/""
hdrgm:Version=""1.0"" hdrgm:GainMapMin=""0"" hdrgm:GainMapMax=""2"" hdrgm:Gamma=""1"" hdrgm:OffsetSDR=""0"" hdrgm:OffsetHDR=""0""
hdrgm:HDRCapacityMin=""0"" hdrgm:HDRCapacityMax=""2"" hdrgm:BaseRenditionIsHDR=""False""/>
</rdf:RDF></x:xmpmeta><?xpacket end=""w""?>";
            byte[] xmpSig = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
            byte[] xmpXml = Encoding.UTF8.GetBytes(xmp);
            int segLen = 2 + xmpSig.Length + xmpXml.Length;

            using (var ms = new MemoryStream())
            {
                // 直接拼接 Primary + 注入 XMP 的 Secondary（测试容错切分与 1/4 上采样）
                ms.Write(prim, 0, prim.Length);
                ms.Write(secRaw, 0, 2); // SOI
                ms.WriteByte(0xFF); ms.WriteByte(0xE1);
                ms.WriteByte((byte)(segLen >> 8)); ms.WriteByte((byte)(segLen & 0xFF));
                ms.Write(xmpSig, 0, xmpSig.Length);
                ms.Write(xmpXml, 0, xmpXml.Length);
                ms.Write(secRaw, 2, secRaw.Length - 2);
                return ms.ToArray();
            }
        }

        #endregion

        #region 6. JxlRoundTripTests

        private static async Task TestJxlRoundTripAsync()
        {
            int w = 64, h = 64;

            // 6A. 使用 ffmpeg (libjxl) 生成权威 HDR BT.2020 PQ 16-bit JXL -> 我们解码验证
            string pqPngPath = Path.Combine(_tempDir, "test_hdr_pq.png");
            string ffPqJxl = Path.Combine(_tempDir, "ffmpeg_hdr_pq.jxl");
            RunProcess("ffmpeg", $"-y -v error -i \"{pqPngPath}\" -c:v libjxl -distance 0 -effort 5 -color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc \"{ffPqJxl}\"");
            Assert(File.Exists(ffPqJxl), "ffmpeg 应成功生成 HDR PQ JXL");

            using (var doc = await JxlCodec.DecodeAsync(File.ReadAllBytes(ffPqJxl), _device))
            {
                Console.WriteLine($"  ffmpeg->JxlCodec PQ 解码: {doc.ColorInfo.DisplaySummary}, 峰值 {doc.ColorInfo.EstimatedMaxLuminanceNits:F1} nits");
                Assert(doc.ColorInfo.IsHdr, "ffmpeg 生成的 PQ JXL 必须识别为 HDR");
                Assert(doc.ColorInfo.Cicp.HasValue && doc.ColorInfo.Cicp.Value.ColorPrimaries == 9 && doc.ColorInfo.Cicp.Value.TransferCharacteristics == 16, "应识别 BT.2020 PQ");
                CheckPixel(doc, 10, 8, 50f / 80f, 50f / 80f, 50f / 80f, 0.02f, "ffmpeg->JxlCodec 50 nits");
                CheckPixel(doc, 10, 24, 203f / 80f, 203f / 80f, 203f / 80f, 0.04f, "ffmpeg->JxlCodec 203 nits");
                CheckPixel(doc, 10, 40, 1000f / 80f, 1000f / 80f, 1000f / 80f, 0.15f, "ffmpeg->JxlCodec 1000 nits");
                CheckPixel(doc, 10, 56, 4000f / 80f, 4000f / 80f, 4000f / 80f, 0.45f, "ffmpeg->JxlCodec 4000 nits");

                // 编辑裁切后用我们的 JxlCodec 无损编码保存，再用 ffprobe 交叉验证！
                ImageEditorPipeline.Crop(doc, new Rect(0, 0, 48, 64), _device);
                byte[] ourPqJxl = await JxlCodec.EncodeAsync(doc.WorkingLinearRgba, doc.PixelWidth, doc.PixelHeight, doc.ColorInfo, _device, lossless: true);
                string ourPqPath = Path.Combine(_tempDir, "our_hdr_pq.jxl");
                File.WriteAllBytes(ourPqPath, ourPqJxl);

                using (var re = await JxlCodec.DecodeAsync(ourPqJxl, _device))
                {
                    Assert(re.PixelWidth == 48 && re.PixelHeight == 64 && re.ColorInfo.IsHdr, "自写 PQ JXL 往返尺寸与 HDR 标志");
                    CheckPixel(re, 10, 40, 1000f / 80f, 1000f / 80f, 1000f / 80f, 0.15f, "自写 PQ JXL 1000 nits");
                    CheckPixel(re, 10, 56, 4000f / 80f, 4000f / 80f, 4000f / 80f, 0.45f, "自写 PQ JXL 4000 nits");
                }

                string ffInfo = RunProcess("ffprobe", $"-v error -show_entries stream=pix_fmt,color_primaries,color_transfer,width,height -of default=nw=1 \"{ourPqPath}\"");
                Console.WriteLine("  ffprobe 自写 HDR PQ JXL (lossless):\n    " + ffInfo.Trim().Replace("\n", "\n    "));
                Assert(ffInfo.Contains("width=48") && ffInfo.Contains("height=64"), "ffprobe 尺寸应匹配 48x64");
                Assert(ffInfo.Contains("bt2020") && ffInfo.Contains("smpte2084"), "ffprobe 应识别自写 JXL 为 BT.2020 PQ");

                // UI 默认路径 (lossless=false, distance=0.5)
                byte[] lossyPqJxl = await JxlCodec.EncodeAsync(doc.WorkingLinearRgba, doc.PixelWidth, doc.PixelHeight, doc.ColorInfo, _device, lossless: false, distance: 0.5f);
                using (var reLossy = await JxlCodec.DecodeAsync(lossyPqJxl, _device))
                {
                    Assert(reLossy.ColorInfo.IsHdr, "有损 PQ JXL 仍应为 HDR");
                    CheckPixel(reLossy, 10, 40, 1000f / 80f, 1000f / 80f, 1000f / 80f, 0.4f, "有损 PQ JXL 1000 nits");
                    CheckPixel(reLossy, 10, 56, 4000f / 80f, 4000f / 80f, 4000f / 80f, 1.5f, "有损 PQ JXL 4000 nits");
                }
            }

            // 6B. HDR BT.2020 HLG JXL 往返（lossless + lossy）
            var hlgInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Cicp,
                Cicp = CicpColorSpace.Bt2020Hlg,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                MasteringDisplay = MasteringDisplayInfo.CreateDefaultBt2020(1000f, 0.0001f)
            };
            float[] hlgSrc = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                float v = 203f / 80f;
                hlgSrc[p * 4] = v; hlgSrc[p * 4 + 1] = v; hlgSrc[p * 4 + 2] = v; hlgSrc[p * 4 + 3] = 1.0f;
            }
            byte[] hlgJxl = await JxlCodec.EncodeAsync(hlgSrc, w, h, hlgInfo, _device, lossless: true);
            string hlgJxlPath = Path.Combine(_tempDir, "our_hdr_hlg.jxl");
            File.WriteAllBytes(hlgJxlPath, hlgJxl);
            using (var doc = await JxlCodec.DecodeAsync(hlgJxl, _device))
            {
                Assert(doc.ColorInfo.IsHdr && doc.ColorInfo.Cicp.Value.TransferCharacteristics == 18, "HLG JXL 识别");
                CheckPixel(doc, 16, 16, 203f / 80f, 203f / 80f, 203f / 80f, 0.05f, "HLG JXL 203 nits");
            }
            byte[] hlgLossyJxl = await JxlCodec.EncodeAsync(hlgSrc, w, h, hlgInfo, _device, lossless: false, distance: 0.5f);
            using (var doc = await JxlCodec.DecodeAsync(hlgLossyJxl, _device))
            {
                Assert(doc.ColorInfo.IsHdr && doc.ColorInfo.Cicp.Value.TransferCharacteristics == 18, "有损 HLG JXL 识别");
                CheckPixel(doc, 16, 16, 203f / 80f, 203f / 80f, 203f / 80f, 0.15f, "有损 HLG JXL 203 nits");
            }
            string ffHlg = RunProcess("ffprobe", $"-v error -show_entries stream=color_primaries,color_transfer -of default=nw=1 \"{hlgJxlPath}\"");
            Console.WriteLine("  ffprobe 自写 HDR HLG JXL:\n    " + ffHlg.Trim().Replace("\n", "\n    "));
            Assert(ffHlg.Contains("arib-std-b67"), "ffprobe 应识别自写 HLG JXL");

            // 6C. SDR Display P3 ICC JXL 往返（lossless + lossy）
            byte[] p3Icc = IccProfileParser.BuildDisplayP3IccProfile();
            var p3Info = new ImageColorInfo
            {
                Kind = ColorEncodingKind.IccProfile,
                LuminanceReference = LuminanceReference.SdrRelative,
                BitDepth = 8,
                IccProfileBytes = p3Icc,
                IccProfileDescription = "Display P3"
            };
            float[] p3Src = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                p3Src[p * 4] = 1.2249f; p3Src[p * 4 + 1] = -0.0420f; p3Src[p * 4 + 2] = -0.0196f; p3Src[p * 4 + 3] = 1.0f;
            }
            byte[] p3Jxl = await JxlCodec.EncodeAsync(p3Src, w, h, p3Info, _device, lossless: true);
            using (var doc = await JxlCodec.DecodeAsync(p3Jxl, _device))
            {
                Assert(!doc.ColorInfo.IsHdr, "SDR P3 JXL 识别");
                Assert(doc.ColorInfo.IccProfileBytes != null && doc.ColorInfo.IccProfileBytes.Length == p3Icc.Length, "SDR P3 JXL 保留 ICC");
                CheckPixel(doc, 16, 16, 1.2249f, -0.0420f, -0.0196f, 0.03f, "SDR P3 JXL 颜色");
            }
            byte[] p3LossyJxl = await JxlCodec.EncodeAsync(p3Src, w, h, p3Info, _device, lossless: false, distance: 0.5f);
            using (var doc = await JxlCodec.DecodeAsync(p3LossyJxl, _device))
            {
                Assert(!doc.ColorInfo.IsHdr, "有损 SDR P3 JXL 识别");
                bool keptIcc = doc.ColorInfo.IccProfileBytes != null && doc.ColorInfo.IccProfileBytes.Length == p3Icc.Length;
                bool keptP3Cicp = doc.ColorInfo.Cicp.HasValue && doc.ColorInfo.Cicp.Value.ColorPrimaries == 12;
                Console.WriteLine($"  有损 SDR P3 JXL 色彩信息: {doc.ColorInfo.DisplaySummary} (keptIcc={keptIcc}, keptP3Cicp={keptP3Cicp})");
                Assert(keptIcc || keptP3Cicp, "有损 SDR P3 JXL 应保留 ICC 或等效 Display P3 编码");
                CheckPixel(doc, 16, 16, 1.2249f, -0.0420f, -0.0196f, 0.12f, "有损 SDR P3 JXL 颜色");
            }

            // 6D. HDR Linear Float FP16 JXL 往返（近无损 + 有损 distance=0.5）
            var linInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                IsFloatingPoint = true,
                JxlMetadata = new JxlSourceMetadata
                {
                    HasEncodedColorProfile = true,
                    ColorSpace = (int)LibJxlNative.JxlColorSpace.Rgb,
                    WhitePoint = (int)LibJxlNative.JxlWhitePoint.D65,
                    Primaries = (int)LibJxlNative.JxlPrimaries.Srgb,
                    TransferFunction = (int)LibJxlNative.JxlTransferFunction.Linear,
                    BitsPerSample = 16,
                    ExponentBitsPerSample = 5,
                    IntensityTarget = 800.0f
                }
            };
            float[] linSrc = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                linSrc[p * 4] = 10.0f; linSrc[p * 4 + 1] = 2.5f; linSrc[p * 4 + 2] = 0.5f; linSrc[p * 4 + 3] = 1.0f; // 800/200/40 nits
            }
            byte[] linJxl = await JxlCodec.EncodeAsync(linSrc, w, h, linInfo, _device, lossless: true);
            using (var doc = await JxlCodec.DecodeAsync(linJxl, _device))
            {
                Assert(doc.ColorInfo.IsHdr, "Linear Float JXL 应识别为 HDR");
                CheckPixel(doc, 16, 16, 10.0f, 2.5f, 0.5f, 0.15f, "Linear Float JXL (近无损) 800/200/40 nits");
            }
            byte[] linLossyJxl = await JxlCodec.EncodeAsync(linSrc, w, h, linInfo, _device, lossless: false, distance: 0.5f);
            using (var doc = await JxlCodec.DecodeAsync(linLossyJxl, _device))
            {
                Assert(doc.ColorInfo.IsHdr, "有损 Linear Float JXL 应识别为 HDR");
                CheckPixel(doc, 16, 16, 10.0f, 2.5f, 0.5f, 0.5f, "Linear Float JXL (distance=0.5) 800/200/40 nits");
            }
            Console.WriteLine("  JXL (PQ / HLG / Display P3 ICC / Linear FP16) lossless+lossy 双模式与 ffmpeg 双向交叉验证全部通过");
        }

        #endregion

        #region 7. CrossFormatTests

        private static async Task TestCrossFormatAsync()
        {
            string jxrPath = Path.Combine(_tempDir, "test_hdr.jxr");
            using (var jxrDoc = await ImageCodecService.LoadFromPathAsync(jxrPath, _device))
            {
                // HDR JXR -> HDR PNG (PQ)
                byte[] pngBytes = await ImageCodecService.EncodeToBytesAsync(
                    jxrDoc.WorkingLinearRgba, jxrDoc.PixelWidth, jxrDoc.PixelHeight, jxrDoc.ColorInfo,
                    ImageFileFormat.Png, 96f, 96f, null, _device);
                using (var pngDoc = await ImageCodecService.LoadFromBytesAsync(pngBytes, _device, "out.png"))
                {
                    Assert(pngDoc.ColorInfo.IsHdr, "JXR->PNG 应保持 HDR");
                    CheckPixel(pngDoc, 10, 56, 12.5f, 12.5f, 12.5f, 0.25f, "JXR->PNG 1000 nits");
                }

                // HDR JXR -> HDR JXL (PQ)
                byte[] jxlBytes = await ImageCodecService.EncodeToBytesAsync(
                    jxrDoc.WorkingLinearRgba, jxrDoc.PixelWidth, jxrDoc.PixelHeight, jxrDoc.ColorInfo,
                    ImageFileFormat.Jxl, 96f, 96f, null, _device, jxlLossless: true);
                using (var jxlDoc = await ImageCodecService.LoadFromBytesAsync(jxlBytes, _device, "out.jxl"))
                {
                    Assert(jxlDoc.ColorInfo.IsHdr, "JXR->JXL 应保持 HDR");
                    CheckPixel(jxlDoc, 10, 56, 12.5f, 12.5f, 12.5f, 0.25f, "JXR->JXL 1000 nits");
                }

                // HDR JXR -> Ultra HDR JPEG
                byte[] uhdrBytes = await ImageCodecService.EncodeToBytesAsync(
                    jxrDoc.WorkingLinearRgba, jxrDoc.PixelWidth, jxrDoc.PixelHeight, jxrDoc.ColorInfo,
                    ImageFileFormat.UltraHdrJpeg, 96f, 96f, null, _device);
                using (var uhdrDoc = await ImageCodecService.LoadFromBytesAsync(uhdrBytes, _device, "out.jpg"))
                {
                    Assert(uhdrDoc.OriginalFormat == ImageFileFormat.UltraHdrJpeg && uhdrDoc.ColorInfo.IsHdr, "JXR->UltraHDR 应保持 HDR");
                    // 1000 nits / 203 nits ≈ 4.926x
                    CheckPixel(uhdrDoc, 10, 56, 1000f / 203f, 1000f / 203f, 1000f / 203f, 0.5f, "JXR->UltraHDR ~4.93x");
                }
            }

            // Ultra HDR -> HDR JXR
            string uhdrPath = Path.Combine(_tempDir, "test_ultrahdr.jpg");
            using (var uhdrDoc = await ImageCodecService.LoadFromPathAsync(uhdrPath, _device))
            {
                byte[] jxrFromUhdr = await ImageCodecService.EncodeToBytesAsync(
                    uhdrDoc.WorkingLinearRgba, uhdrDoc.PixelWidth, uhdrDoc.PixelHeight, uhdrDoc.ColorInfo,
                    ImageFileFormat.Jxr, 96f, 96f, null, _device);
                using (var jxrDoc = await ImageCodecService.LoadFromBytesAsync(jxrFromUhdr, _device, "from_uhdr.jxr"))
                {
                    Assert(jxrDoc.ColorInfo.IsHdr, "UltraHDR->JXR 应保持 HDR");
                    // 4x SDR白 (203 nits) -> 812 nits / 80 = 10.15
                    CheckPixel(jxrDoc, 32, 40, 4.0f * 203f / 80f, 4.0f * 203f / 80f, 4.0f * 203f / 80f, 1.2f, "UltraHDR->JXR 4x->812 nits");
                }
            }
            Console.WriteLine("  跨格式 HDR 转换 (JXR -> PNG/JXL/UltraHDR, UltraHDR -> JXR) 全部通过");
        }

        #endregion

        #region 8. Win2DRenderPipelineTests

        private static void TestWin2DRenderPipeline()
        {
            const int w = 16, h = 16;

            // 8A. SDR 白色 (1,1,1) 与中灰 (0.214 linear ≈ 0.5 sRGB)
            float[] sdrPx = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    float v = x < 8 ? 1.0f : (float)ColorMath.SrgbToLinear(0.5);
                    sdrPx[i] = v; sdrPx[i + 1] = v; sdrPx[i + 2] = v; sdrPx[i + 3] = 1.0f;
                }
            }
            using (var sdrDoc = new LoadedImageDocument(ImageFileFormat.Png, w, h, sdrPx,
                new ImageColorInfo { Kind = ColorEncodingKind.Srgb, LuminanceReference = LuminanceReference.SdrRelative, IsHdr = false }, _device))
            {
                // HDR 显示器 (SDR白=200 nits, 峰值=1000 nits): SDR 白应渲染为 200/80 = 2.5
                var hdrOut = RenderOfflineFp16(sdrDoc, DisplayColorState.CreateSimulatedHdr(200f, 1000f));
                AssertNear(hdrOut[(4 * w + 4) * 4], 2.5f, 0.05f, "SDR白@HDR屏(200nits)");

                // SDR 显示器 (BGRA8): 白=255, 50%灰≈128
                var sdrOut = RenderOfflineBgra8(sdrDoc, DisplayColorState.CreateSimulatedSdr());
                int wi = (4 * w + 4) * 4;
                int gi = (4 * w + 12) * 4;
                AssertNear(sdrOut[wi + 2], 255, 2, "SDR白@SDR屏");
                AssertNear(sdrOut[gi + 2], 128, 3, "SDR 50%灰@SDR屏");
            }

            // 8B. HDR 1000 nits (12.5) 与 203 nits (2.5375)
            float[] hdrPx = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    float v = x < 8 ? 203f / 80f : 1000f / 80f;
                    hdrPx[i] = v; hdrPx[i + 1] = v; hdrPx[i + 2] = v; hdrPx[i + 3] = 1.0f;
                }
            }
            using (var hdrDoc = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, hdrPx,
                new ImageColorInfo { Kind = ColorEncodingKind.ScRgbLinear, LuminanceReference = LuminanceReference.HdrAbsolute80Nits, IsHdr = true }, _device))
            {
                // 1000 nits 屏幕直通
                var out1000 = RenderOfflineFp16(hdrDoc, DisplayColorState.CreateSimulatedHdr(200f, 1000f));
                AssertRelNear(out1000[(4 * w + 12) * 4], 12.5, 0.02, 0.1, "HDR 1000nits@1000nits屏直通");

                // 400 nits 屏幕柔和 ToneMap（低于峰值 12.5，高于 2.5）
                var out400 = RenderOfflineFp16(hdrDoc, DisplayColorState.CreateSimulatedHdr(200f, 400f));
                float tmVal = out400[(4 * w + 12) * 4];
                Console.WriteLine($"  HDR 1000nits@400nits屏 ToneMap 输出: {tmVal:F3} ({tmVal * 80f:F0} nits)");
                Assert(tmVal > 2.5f && tmVal <= 5.5f, $"ToneMap 输出应在合理范围内，实际 {tmVal:F3}");

                // SDR 屏幕: 1000 nits 应比 203 nits 更亮且不丢失层次
                var outSdr = RenderOfflineBgra8(hdrDoc, DisplayColorState.CreateSimulatedSdr());
                byte b203 = outSdr[(4 * w + 4) * 4 + 2];
                byte b1000 = outSdr[(4 * w + 12) * 4 + 2];
                Console.WriteLine($"  HDR@SDR屏: 203nits->{b203}, 1000nits->{b1000}");
                Assert(b1000 >= b203 && b203 > 100, "HDR@SDR 屏应保持层次");
            }

            // 8C. Ultra HDR (1.0 SDR白, 4.0 高光) 在 200/1000 HDR 屏渲染
            float[] uhdrPx = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    float v = x < 8 ? 1.0f : 4.0f;
                    uhdrPx[i] = v; uhdrPx[i + 1] = v; uhdrPx[i + 2] = v; uhdrPx[i + 3] = 1.0f;
                }
            }
            using (var uhdrDoc = new LoadedImageDocument(ImageFileFormat.UltraHdrJpeg, w, h, uhdrPx,
                new ImageColorInfo { Kind = ColorEncodingKind.Srgb, LuminanceReference = LuminanceReference.HdrRelative, IsHdr = true }, _device))
            {
                var outHdr = RenderOfflineFp16(uhdrDoc, DisplayColorState.CreateSimulatedHdr(200f, 1000f));
                float sdrW = outHdr[(4 * w + 4) * 4];
                float hiW = outHdr[(4 * w + 12) * 4];
                Console.WriteLine($"  UltraHDR@HDR屏(200/1000): 1x->{sdrW:F3}, 4x->{hiW:F3}");
                AssertNear(sdrW, 2.5f, 0.1f, "UltraHDR 1x@200nits");
                Assert(hiW > 8.0f, $"UltraHDR 4x@200nits 应明显高于 2.5，实际 {hiW:F3}");
            }

            // 8D. 真实 CanvasSwapChain (FP16 & BGRA8) 创建、绘制与 Present 冒烟测试
            using (var scFp16 = new CanvasSwapChain(_device, 64, 64, 96f, DirectXPixelFormat.R16G16B16A16Float, 2, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = scFp16.CreateDrawingSession(Colors.Transparent))
                {
                    ds.FillRectangle(0, 0, 64, 64, Colors.Red);
                }
                scFp16.Present();
            }
            using (var scBgra = new CanvasSwapChain(_device, 64, 64, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = scBgra.CreateDrawingSession(Colors.Transparent))
                {
                    ds.FillRectangle(0, 0, 64, 64, Colors.Blue);
                }
                scBgra.Present();
            }
            Console.WriteLine("  Win2D 离线渲染管线与真实 CanvasSwapChain (FP16/BGRA8) 冒烟测试全部通过");
        }

        private static float[] RenderOfflineFp16(LoadedImageDocument doc, DisplayColorState display)
        {
            using (var rt = new CanvasRenderTarget(_device, doc.PixelWidth, doc.PixelHeight, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    Win2DImageRenderer.RenderToSession(ds, doc.WorkingGpuBitmap, doc.ColorInfo, display, DirectXPixelFormat.R16G16B16A16Float, new Rect(0, 0, doc.PixelWidth, doc.PixelHeight));
                }
                return ColorMath.UnpackFp16PremulToLinearStraight(rt.GetPixelBytes(), doc.PixelWidth, doc.PixelHeight);
            }
        }

        private static byte[] RenderOfflineBgra8(LoadedImageDocument doc, DisplayColorState display)
        {
            using (var rt = new CanvasRenderTarget(_device, doc.PixelWidth, doc.PixelHeight, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    Win2DImageRenderer.RenderToSession(ds, doc.WorkingGpuBitmap, doc.ColorInfo, display, DirectXPixelFormat.B8G8R8A8UIntNormalized, new Rect(0, 0, doc.PixelWidth, doc.PixelHeight));
                }
                return rt.GetPixelBytes();
            }
        }

        #endregion

        #region 9. InkCompositionTests

        private static void TestInkComposition()
        {
            // 半透明荧光黄 (sRGB R=255, G=255, B=0, A=128) 的预乘 BGRA8 像素:
            // premul = (B=0, G=128, R=128, A=128)
            byte[] highlighter = { 0, 128, 128, 128 };
            float sa = 128.0f / 255.0f;

            // 9A. 叠加到 SDR 白底 (1,1,1)
            float[] sdrBg = { 1.0f, 1.0f, 1.0f, 1.0f };
            ImageEditorPipeline.CompositeBgra8OverlayOnLinearRgba(sdrBg, highlighter, 1, inkWhiteGain: 1.0f);
            AssertNear(sdrBg[0], 1.0, 0.01, "SDR 荧光笔 R");
            AssertNear(sdrBg[1], 1.0, 0.01, "SDR 荧光笔 G");
            AssertNear(sdrBg[2], 1.0 - sa, 0.01, "SDR 荧光笔 B (无非线性暗边)");

            // 9B. 叠加到 HDR 200 nits 背景 (2.5)，显示器 SDR 白=200 nits (gain=2.5)
            float[] hdr200 = { 2.5f, 2.5f, 2.5f, 1.0f };
            ImageEditorPipeline.CompositeBgra8OverlayOnLinearRgba(hdr200, highlighter, 1, inkWhiteGain: 2.5f);
            AssertNear(hdr200[0], 2.5, 0.02, "HDR 200nits 荧光笔 R");
            AssertNear(hdr200[1], 2.5, 0.02, "HDR 200nits 荧光笔 G");
            AssertNear(hdr200[2], 2.5 * (1.0 - sa), 0.02, "HDR 200nits 荧光笔 B");

            // 9C. 叠加到 HDR 1000 nits 背景 (12.5)，半透明纯红 (gain=2.5 -> 红=2.5)
            float[] hdr1000 = { 12.5f, 12.5f, 12.5f, 1.0f };
            byte[] redHalf = { 0, 0, 128, 128 };
            ImageEditorPipeline.CompositeBgra8OverlayOnLinearRgba(hdr1000, redHalf, 1, inkWhiteGain: 2.5f);
            double expectedR = 2.5 * sa + 12.5 * (1.0 - sa);
            double expectedGB = 12.5 * (1.0 - sa);
            AssertNear(hdr1000[0], expectedR, 0.02, "HDR 1000nits 半透明红 R");
            AssertNear(hdr1000[1], expectedGB, 0.02, "HDR 1000nits 半透明红 G");
            AssertNear(hdr1000[2], expectedGB, 0.02, "HDR 1000nits 半透明红 B");

            // 9D. 叠加到全透明像素上 (验证 Straight Alpha 输出无预乘暗边)
            float[] trans = { 0.0f, 0.0f, 0.0f, 0.0f };
            ImageEditorPipeline.CompositeBgra8OverlayOnLinearRgba(trans, redHalf, 1, inkWhiteGain: 2.5f);
            AssertNear(trans[0], 2.5, 0.02, "透明底半透明红 Straight R");
            AssertNear(trans[3], sa, 0.005, "透明底半透明红 A");
            Console.WriteLine("  半透明荧光笔/红笔在 SDR、HDR(200/1000 nits) 与透明底上的线性合成验证全部通过");
        }

        #endregion

        #region 10. RegressionTests

        private static async Task TestRegressionsAsync()
        {
            // 10A. SwapChain TransformMatrix 缩放验证（100%/125%/150%/200% DPI 及超大图）
            var cases = new (int PxW, int PxH, double DpiScale, int ScW, int ScH)[]
            {
                (1920, 1080, 1.0, 1920, 1080),
                (1920, 1080, 1.25, 1920, 1080),
                (2560, 1440, 1.5, 2560, 1440),
                (3840, 2160, 2.0, 3840, 2160),
                (10000, 6000, 1.5, 8192, 4915),
            };
            foreach (var (pxW, pxH, dpiScale, scW, scH) in cases)
            {
                double logicalW = pxW / dpiScale;
                double logicalH = pxH / dpiScale;
                var mat = Win2DImageRenderer.ComputeSwapChainTransform(logicalW, logicalH, scW, scH);
                AssertNear(scW * mat.M11, logicalW, 0.05, $"SwapChain 宽映射 {pxW}@{dpiScale}x");
                AssertNear(scH * mat.M22, logicalH, 0.05, $"SwapChain 高映射 {pxH}@{dpiScale}x");
            }
            Console.WriteLine("  10A. SwapChain TransformMatrix 多 DPI 与超大图映射全部准确");

            // 10B. 真实 InkStrokeBuilder 普通红笔在 150% DPI 下坐标与笔尖尺寸 1:1 对齐验证
            int w = 300, h = 200;
            double scale = 1.5;
            double inkW = w / scale; // 200
            double inkH = h / scale; // 133.3333
            float[] bg = new float[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                bg[p * 4] = 2.5f; bg[p * 4 + 1] = 2.0f; bg[p * 4 + 2] = 1.8f; bg[p * 4 + 3] = 1.0f; // 200 nits 暖肤色
            }
            var hdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                IsFloatingPoint = true
            };
            var hdrDisplay = DisplayColorState.CreateSimulatedHdr(200f, 1000f);

            using (var doc = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, (float[])bg.Clone(), hdrInfo.Clone(), _device))
            {
                var builder = new InkStrokeBuilder();
                var redAttr = new InkDrawingAttributes
                {
                    Color = Colors.Red,
                    Size = new Size(20, 20), // UI 直径 20 -> 像素直径 30 (半径 15)
                    PenTip = PenTipShape.Circle,
                    IgnorePressure = true,
                    DrawAsHighlighter = false
                };
                builder.SetDefaultDrawingAttributes(redAttr);
                // UI 中心 (100, 66.6667) -> 像素中心 (150, 100)
                var redStroke = builder.CreateStroke(new[] { new Point(100, 66.6667), new Point(100.5, 66.6667) });

                float[] comp = ImageEditorPipeline.CompositeInkToLinearRgba(doc, new[] { redStroke }, inkW, inkH, hdrDisplay, _device);
                byte[] savedJxr = await JxrMetadataCodec.EncodeAsync(comp, w, h, doc.ColorInfo, _device);
                using (var re = await JxrMetadataCodec.DecodeAsync(savedJxr, _device))
                {
                    // 中心 (150, 100) 应为 200 nits 纯红 (2.5, 0, 0)
                    CheckPixel(re, 150, 100, 2.5f, 0.0f, 0.0f, 0.1f, "10B 红笔中心");
                    // 距中心 10px (160, 100) 在半径 15px 内 -> 红
                    CheckPixel(re, 160, 100, 2.5f, 0.0f, 0.0f, 0.1f, "10B 红笔内缘(r=10)");
                    // 距中心 22px (172, 100) 在半径 15px 外 -> 原肤色
                    CheckPixel(re, 172, 100, 2.5f, 2.0f, 1.8f, 0.08f, "10B 红笔外侧(r=22)");
                }
            }
            Console.WriteLine("  10B. 真实 InkStrokeBuilder 150% DPI 坐标与笔尖尺寸 1:1 对齐通过");

            // 10C. 真实 InkStrokeBuilder 荧光笔 (DrawAsHighlighter = true) HDR 保存与无白框验证
            float[] skinAndHighlight = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    if (x < 150) { skinAndHighlight[i] = 2.5f; skinAndHighlight[i + 1] = 2.0f; skinAndHighlight[i + 2] = 1.8f; } // 200 nits 皮肤
                    else { skinAndHighlight[i] = 12.5f; skinAndHighlight[i + 1] = 12.5f; skinAndHighlight[i + 2] = 12.5f; } // 1000 nits 高光
                    skinAndHighlight[i + 3] = 1.0f;
                }
            }
            using (var doc = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, skinAndHighlight, hdrInfo.Clone(), _device))
            {
                var builder = new InkStrokeBuilder();
                var hlAttr = new InkDrawingAttributes
                {
                    Color = Color.FromArgb(255, 255, 255, 0),
                    Size = new Size(16, 16), // 像素直径 24
                    PenTip = PenTipShape.Rectangle,
                    IgnorePressure = true,
                    DrawAsHighlighter = true
                };
                builder.SetDefaultDrawingAttributes(hlAttr);
                // 斜向画一条穿过皮肤与高光区的荧光笔（制造宽大的 BoundingBox 矩形）
                var hlStroke = builder.CreateStroke(new[] { new Point(30, 30), new Point(170, 100) });

                float[] comp = ImageEditorPipeline.CompositeInkToLinearRgba(doc, new[] { hlStroke }, inkW, inkH, hdrDisplay, _device);
                byte[] savedJxr = await JxrMetadataCodec.EncodeAsync(comp, w, h, doc.ColorInfo, _device);
                using (var re = await JxrMetadataCodec.DecodeAsync(savedJxr, _device))
                {
                    // 皮肤区落笔点 (45, 45) -> (2.5, 2.0, 0.0)
                    CheckPixel(re, 45, 45, 2.5f, 2.0f, 0.0f, 0.1f, "10C 荧光笔@200nits皮肤");
                    // 高光区落笔点 (255, 150) -> (12.5, 12.5, 0.0)（不截断、不过曝！）
                    CheckPixel(re, 255, 150, 12.5f, 12.5f, 0.0f, 0.35f, "10C 荧光笔@1000nits高光");
                    // BoundingBox 内但未落笔的右上角皮肤像素 (120, 45) -> 严格保持原值，绝无白框污染！
                    CheckPixel(re, 120, 45, 2.5f, 2.0f, 1.8f, 0.08f, "10C BoundingBox内未落笔角落(无白框)");
                }

                // 同样验证保存为 HDR 16-bit BT.2020 PQ PNG 后荧光笔仍然正确存在
                var pqInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Cicp,
                    Cicp = CicpColorSpace.Bt2020Pq,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true,
                    BitDepth = 16
                };
                byte[] savedPng = await PngMetadataCodec.EncodeAsync(comp, w, h, pqInfo, 96f, 96f, null, _device);
                using (var rePng = await PngMetadataCodec.DecodeAsync(savedPng, _device))
                {
                    CheckPixel(rePng, 45, 45, 2.5f, 2.0f, 0.0f, 0.1f, "10C PQ PNG 荧光笔@200nits皮肤");
                    CheckPixel(rePng, 255, 150, 12.5f, 12.5f, 0.0f, 0.35f, "10C PQ PNG 荧光笔@1000nits高光");
                }
            }

            // 透明底上画荧光笔也必须可见（不能因 Multiply 透明归零而消失）
            float[] transBg = new float[64 * 64 * 4];
            var sdrAlphaInfo = new ImageColorInfo { Kind = ColorEncodingKind.Srgb, LuminanceReference = LuminanceReference.SdrRelative, BitDepth = 8 };
            using (var transDoc = new LoadedImageDocument(ImageFileFormat.Png, 64, 64, transBg, sdrAlphaInfo, _device))
            {
                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Color.FromArgb(255, 255, 255, 0),
                    Size = new Size(20, 20),
                    IgnorePressure = true,
                    DrawAsHighlighter = true
                });
                var s = builder.CreateStroke(new[] { new Point(32, 32), new Point(33, 32) });
                float[] comp = ImageEditorPipeline.CompositeInkToLinearRgba(transDoc, new[] { s }, 64, 64, DisplayColorState.CreateSimulatedSdr(), _device);
                int ci = (32 * 64 + 32) * 4;
                Assert(comp[ci + 3] > 0.9f && comp[ci] > 0.9f && comp[ci + 1] > 0.9f && comp[ci + 2] < 0.05f,
                    $"10C 透明底荧光笔应清晰可见，实际 ({comp[ci]:F2}, {comp[ci + 1]:F2}, {comp[ci + 2]:F2}, {comp[ci + 3]:F2})");
            }
            Console.WriteLine("  10C. 真实荧光笔 HDR JXR / HDR PQ PNG / 透明底保存与无白框验证全部通过");

            // 10D. 混合绘制顺序（荧光笔 -> 黑笔覆盖）& 橡皮擦 SelectWithLine + DeleteSelected 恢复原图
            using (var doc = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, (float[])bg.Clone(), hdrInfo.Clone(), _device))
            {
                var container = new InkStrokeContainer();
                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Color.FromArgb(255, 255, 255, 0),
                    Size = new Size(24, 24),
                    IgnorePressure = true,
                    DrawAsHighlighter = true
                });
                var hl = builder.CreateStroke(new[] { new Point(100, 66), new Point(101, 66) });
                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Colors.Black,
                    Size = new Size(10, 10),
                    IgnorePressure = true,
                    DrawAsHighlighter = false
                });
                var bk = builder.CreateStroke(new[] { new Point(100, 66), new Point(101, 66) });
                container.AddStrokes(new[] { hl, bk });

                float[] comp = ImageEditorPipeline.CompositeInkToLinearRgba(doc, container.GetStrokes(), inkW, inkH, hdrDisplay, _device);
                int center = (100 * w + 150) * 4;
                AssertNear(comp[center], 0.0, 0.05, "10D 黑笔压荧光笔中心 R=0");
                AssertNear(comp[center + 1], 0.0, 0.05, "10D 黑笔压荧光笔中心 G=0");
                // 外环 (150, 114) 仅荧光笔覆盖 -> (2.5, 2.0, 0.0)
                int ring = (114 * w + 150) * 4;
                AssertNear(comp[ring], 2.5, 0.1, "10D 外环荧光笔 R");
                AssertNear(comp[ring + 2], 0.0, 0.05, "10D 外环荧光笔 B");

                // 模拟橡皮擦擦除所有穿过 (90,66)-(110,66) 的笔迹
                container.SelectWithLine(new Point(90, 66), new Point(110, 66));
                var delRect = container.DeleteSelected();
                Assert(!delRect.IsEmpty, "10D 橡皮擦应删除选中笔迹");
                float[] afterErase = ImageEditorPipeline.CompositeInkToLinearRgba(doc, container.GetStrokes(), inkW, inkH, hdrDisplay, _device);
                AssertNear(afterErase[center], 2.5, 0.01, "10D 擦除后应完全恢复原图 R");
                AssertNear(afterErase[center + 2], 1.8, 0.01, "10D 擦除后应完全恢复原图 B");
            }
            Console.WriteLine("  10D. 绘制顺序与橡皮擦恢复验证全部通过");
        }

        #endregion

        #region 11. UltraHdrSdrLayerAndQualityTests

        private static async Task TestUltraHdrSdrLayerAndQualityAsync()
        {
            int w = 128, h = 128;

            // 构造一张同时包含彩色中灰与 4x HDR 高光区域的 Ultra HDR 图像
            float[] hdrSrc = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    if (y < 64)
                    {
                        // 上半：鲜艳蓝色 SDR 区域（用于测饱和度调节为 0 黑白后 HDR 仍保留全彩）
                        hdrSrc[i] = 0.05f; hdrSrc[i + 1] = 0.25f; hdrSrc[i + 2] = 0.85f;
                    }
                    else
                    {
                        // 下半：4x HDR 高光白
                        hdrSrc[i] = 4.0f; hdrSrc[i + 1] = 4.0f; hdrSrc[i + 2] = 4.0f;
                    }
                    hdrSrc[i + 3] = 1.0f;
                }
            }

            var hdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Srgb,
                LuminanceReference = LuminanceReference.HdrRelative,
                IsHdr = true,
                BitDepth = 8
            };

            // 11A. InkCanvas 纯白/纯红/荧光笔在 Ultra HDR SDR 层精确原色展示
            using (var doc = new LoadedImageDocument(ImageFileFormat.UltraHdrJpeg, w, h, (float[])hdrSrc.Clone(), hdrInfo.Clone(), _device))
            {
                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Colors.White,
                    Size = new Size(18, 18),
                    IgnorePressure = true,
                    DrawAsHighlighter = false
                });
                var whiteStroke = builder.CreateStroke(new[] { new Point(24, 32), new Point(25, 32) });

                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Colors.Red,
                    Size = new Size(18, 18),
                    IgnorePressure = true,
                    DrawAsHighlighter = false
                });
                var redStroke = builder.CreateStroke(new[] { new Point(64, 32), new Point(65, 32) });

                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Color.FromArgb(255, 255, 255, 0),
                    Size = new Size(18, 18),
                    IgnorePressure = true,
                    DrawAsHighlighter = true
                });
                var hlStroke = builder.CreateStroke(new[] { new Point(64, 96), new Point(65, 96) });

                var strokes = new[] { whiteStroke, redStroke, hlStroke };
                var display = DisplayColorState.CreateSimulatedHdr(200f, 1000f);

                float[] hdrComp = ImageEditorPipeline.CompositeInkToLinearRgba(doc, strokes, w, h, display, _device);
                float[] sdrComp = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(doc, strokes, w, h, _device);

                byte[] uhdrBytes = await ImageCodecService.EncodeToBytesAsync(
                    hdrComp, w, h, doc.ColorInfo, ImageFileFormat.UltraHdrJpeg, 96f, 96f, null, _device,
                    jxlLossless: true, explicitSdrBaseLinearRgba: sdrComp);

                VerifyMpfPointer(uhdrBytes);

                // 单独解码 Primary SDR 层（模拟不支持 HDR 的查看器）
                var (sdrR, sdrG, sdrB) = await DecodePrimaryJpegSampleAsync(uhdrBytes, 24, 32);
                Assert(sdrR >= 253 && sdrG >= 253 && sdrB >= 253, $"11A SDR 层纯白应精确为 255 (不发灰)，实际 ({sdrR},{sdrG},{sdrB})");

                var (redR, redG, redB) = await DecodePrimaryJpegSampleAsync(uhdrBytes, 64, 32);
                Assert(redR >= 250 && redG <= 5 && redB <= 5, $"11A SDR 层纯红应精确为 (255,0,0)，实际 ({redR},{redG},{redB})");

                var (hlR, hlG, hlB) = await DecodePrimaryJpegSampleAsync(uhdrBytes, 64, 96);
                Assert(hlR >= 230 && hlG >= 230 && hlB <= 10, $"11A SDR 层荧光笔应呈纯黄，实际 ({hlR},{hlG},{hlB})");

                // 完整解码验证 HDR 高光与荧光笔均准确
                using (var re = await UltraHdrJpegCodec.DecodeAsync(uhdrBytes, _device))
                {
                    Assert(re.ColorInfo.IsHdr && re.OriginalSdrBaseLinearRgba != null, "11A 重解应保留 HDR 与 OriginalSdrBase");
                    CheckPixel(re, 20, 96, 4.0f, 4.0f, 4.0f, 0.45f, "11A HDR 层 4x 高光保留");
                    CheckPixel(re, 64, 96, 4.0f, 4.0f, 0.0f, 0.45f, "11A HDR 层荧光笔保留 4x 黄");
                }
            }
            Console.WriteLine("  11A. InkCanvas 纯白/纯红/荧光笔在 Ultra HDR SDR 层精确原色验证通过");

            // 11B. 独立调节 SDR 层（曝光 -1.0 EV 与 饱和度 0.0 黑白）而 HDR 层保持原始全彩 4x
            using (var doc = new LoadedImageDocument(ImageFileFormat.UltraHdrJpeg, w, h, (float[])hdrSrc.Clone(), hdrInfo.Clone(), _device))
            {
                doc.SdrLayerSettings.UseOriginalSdrBase = false;
                doc.SdrLayerSettings.ExposureEv = -1.0f;
                doc.SdrLayerSettings.Saturation = 0.0f;

                float[] sdrAdj = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(doc, Array.Empty<InkStroke>(), w, h, _device);
                byte[] uhdrAdj = await UltraHdrJpegCodec.EncodeAsync(
                    doc.WorkingLinearRgba, w, h, doc.ColorInfo, 96f, 96f, null, _device,
                    forceUltraHdr: true, explicitSdrBaseLinearRgba: sdrAdj);

                VerifyMpfPointer(uhdrAdj);

                // SDR 层上半蓝色应已变成暗灰（R≈G≈B 且明显暗于原蓝）
                var (gr, gg, gb) = await DecodePrimaryJpegSampleAsync(uhdrAdj, 32, 32);
                Console.WriteLine($"  11B SDR 调黑/黑白后上半样本: ({gr},{gg},{gb})");
                Assert(Math.Abs(gr - gg) <= 4 && Math.Abs(gg - gb) <= 4, $"11B SDR 层应已去色为黑白，实际 ({gr},{gg},{gb})");
                Assert(gb < 150, $"11B SDR 层 -1EV 应明显变暗，实际 B={gb}");

                // 完整 HDR 解码应自动启用 3 通道 Gain Map 还原原始鲜艳蓝色和 4x 高光！
                using (var re = await UltraHdrJpegCodec.DecodeAsync(uhdrAdj, _device))
                {
                    Assert(re.ColorInfo.GainMap.IsMultiChannel, "11B SDR 去色后应自动启用 3 通道 GainMap");
                    CheckPixel(re, 32, 32, 0.05f, 0.25f, 0.85f, 0.12f, "11B HDR 层保留原始全彩蓝");
                    CheckPixel(re, 32, 96, 4.0f, 4.0f, 4.0f, 0.45f, "11B HDR 层保留 4x 高光");

                    // 11C. 验证裁切同步 OriginalSdrBaseLinearRgba
                    int oldSdrLen = re.OriginalSdrBaseLinearRgba.Length;
                    ImageEditorPipeline.Crop(re, new Rect(16, 16, 64, 64), _device);
                    Assert(re.OriginalSdrBaseLinearRgba != null && re.OriginalSdrBaseLinearRgba.Length == 64 * 64 * 4 && re.OriginalSdrBaseLinearRgba.Length < oldSdrLen,
                        "11C 裁切应同步裁切 OriginalSdrBaseLinearRgba");
                }
            }
            Console.WriteLine("  11B/11C. Ultra HDR SDR 独立调节(HDR不变)与原 SDR 层裁切同步验证通过");

            // 11D. 全格式 100% 质量保存精度验证
            float[] jxrPx = new float[32 * 32 * 4];
            for (int p = 0; p < 32 * 32; p++)
            {
                jxrPx[p * 4] = 12.5f; jxrPx[p * 4 + 1] = 2.5f; jxrPx[p * 4 + 2] = 0.5f; jxrPx[p * 4 + 3] = 1.0f;
            }
            var jxrHdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                IsFloatingPoint = true
            };
            byte[] jxr100 = await JxrMetadataCodec.EncodeAsync(jxrPx, 32, 32, jxrHdrInfo, _device);
            using (var re = await JxrMetadataCodec.DecodeAsync(jxr100, _device))
            {
                CheckPixel(re, 16, 16, 12.5f, 2.5f, 0.5f, 0.05f, "11D HDR JXR 100% 质量");
            }

            // SDR JXR 无损
            float[] sdrJxrPx = new float[32 * 32 * 4];
            for (int p = 0; p < 32 * 32; p++)
            {
                sdrJxrPx[p * 4] = 0.5f; sdrJxrPx[p * 4 + 1] = 0.2f; sdrJxrPx[p * 4 + 2] = 0.8f; sdrJxrPx[p * 4 + 3] = 1.0f;
            }
            var sdrJxrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Srgb,
                LuminanceReference = LuminanceReference.SdrRelative,
                IsHdr = false,
                BitDepth = 8
            };
            byte[] sdrJxr100 = await JxrMetadataCodec.EncodeAsync(sdrJxrPx, 32, 32, sdrJxrInfo, _device);
            using (var re = await JxrMetadataCodec.DecodeAsync(sdrJxr100, _device))
            {
                CheckPixel(re, 16, 16, 0.5f, 0.2f, 0.8f, 0.006f, "11D SDR JXR 无损");
            }

            // JXL 默认无损（验证 ImageCodecService 默认 jxlLossless=true 编码 HDR PQ JXL 精度极高）
            var pqInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Cicp,
                Cicp = CicpColorSpace.Bt2020Pq,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16
            };
            byte[] jxlDefault = await ImageCodecService.EncodeToBytesAsync(jxrPx, 32, 32, pqInfo, ImageFileFormat.Jxl, 96f, 96f, null, _device);
            using (var re = await JxlCodec.DecodeAsync(jxlDefault, _device))
            {
                CheckPixel(re, 16, 16, 12.5f, 2.5f, 0.5f, 0.05f, "11D JXL 默认无损 HDR PQ");
            }
            Console.WriteLine("  11D. 全格式 100% 质量保存 (HDR JXR / SDR JXR / JXL 默认无损) 验证全部通过");

            // 11E. 纯 GPU SDR 层实时调色精度、复用防脏缓存与 4K 流畅度基准
            const int gW = 64, gH = 64;
            float[] gHdr = new float[gW * gH * 4];
            float[] gSdr = new float[gW * gH * 4];
            for (int y = 0; y < gH; y++)
            {
                for (int x = 0; x < gW; x++)
                {
                    int idx = (y * gW + x) * 4;
                    if (y < 32 && x < 32)
                    {
                        gHdr[idx] = 12.5f; gHdr[idx + 1] = 12.5f; gHdr[idx + 2] = 12.5f; gHdr[idx + 3] = 1.0f;
                        gSdr[idx] = 0.8f; gSdr[idx + 1] = 0.8f; gSdr[idx + 2] = 0.8f; gSdr[idx + 3] = 1.0f;
                    }
                    else if (y < 32)
                    {
                        gHdr[idx] = 0.5f; gHdr[idx + 1] = 0.2f; gHdr[idx + 2] = 0.05f; gHdr[idx + 3] = 1.0f;
                        gSdr[idx] = 0.5f; gSdr[idx + 1] = 0.2f; gSdr[idx + 2] = 0.05f; gSdr[idx + 3] = 1.0f;
                    }
                    else
                    {
                        gHdr[idx] = 0.6f; gHdr[idx + 1] = 0.3f; gHdr[idx + 2] = 0.1f; gHdr[idx + 3] = 0.5f;
                        gSdr[idx] = 0.6f; gSdr[idx + 1] = 0.3f; gSdr[idx + 2] = 0.1f; gSdr[idx + 3] = 0.5f;
                    }
                }
            }

            var gradeSettings = new UltraHdrSdrLayerSettings
            {
                UseOriginalSdrBase = false,
                PreserveSdrUnchanged = false,
                ExposureEv = 0.5f,
                Contrast = 1.25f,
                Saturation = 1.3f,
                HighlightRollOffKnee = 0.75f
            };
            var gradeInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                EstimatedMaxLuminanceNits = 1000.0f
            };

            using (var gDoc = new LoadedImageDocument(ImageFileFormat.Jxr, gW, gH, gHdr, gradeInfo, _device))
            using (var gOutRt = new CanvasRenderTarget(_device, gW, gH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                gDoc.SetOriginalSdrBase(gSdr);

                // (1) HDR 源 -> 纯 GPU SDR 调色 vs CPU 路径
                Win2DImageRenderer.RenderUltraHdrSdrBaseOnGpu(_device, gDoc.WorkingGpuBitmap, false, gradeInfo.LuminanceReference, gradeSettings, gOutRt);
                float[] gpuHdrSdr = ColorMath.UnpackFp16PremulToLinearStraight(gOutRt.GetPixelBytes(), gW, gH);
                float[] cpuHdrSdr = ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(gDoc, gradeSettings);
                double maxErrHdr = 0.0;
                foreach (var pt in new[] { (10, 10), (40, 10), (10, 40) })
                {
                    int off = (pt.Item2 * gW + pt.Item1) * 4;
                    for (int c = 0; c < 4; c++)
                    {
                        double d = Math.Abs(gpuHdrSdr[off + c] - cpuHdrSdr[off + c]);
                        if (d > maxErrHdr) maxErrHdr = d;
                    }
                }
                Assert(maxErrHdr < 0.005, $"11E HDR 源纯 GPU SDR 调色与 CPU 误差过大: {maxErrHdr:F5}");

                // (2) 原 SDR 源 -> 纯 GPU SDR 调色 vs CPU 路径
                var origSettings = new UltraHdrSdrLayerSettings
                {
                    UseOriginalSdrBase = true,
                    ExposureEv = -0.35f,
                    Contrast = 1.2f,
                    Saturation = 0.6f,
                    HighlightRollOffKnee = 0.85f
                };
                byte[] origSdrFp16 = ColorMath.PackLinearStraightToFp16Premul(gSdr, gW, gH);
                using (var origSdrBmp = CanvasBitmap.CreateFromBytes(_device, origSdrFp16, gW, gH, DirectXPixelFormat.R16G16B16A16Float, 96f, CanvasAlphaMode.Premultiplied))
                {
                    Win2DImageRenderer.RenderUltraHdrSdrBaseOnGpu(_device, origSdrBmp, true, gradeInfo.LuminanceReference, origSettings, gOutRt);
                    float[] gpuOrig = ColorMath.UnpackFp16PremulToLinearStraight(gOutRt.GetPixelBytes(), gW, gH);
                    float[] cpuOrig = ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(gDoc, origSettings);
                    double maxErrOrig = 0.0;
                    foreach (var pt in new[] { (10, 10), (40, 10), (10, 40) })
                    {
                        int off = (pt.Item2 * gW + pt.Item1) * 4;
                        for (int c = 0; c < 4; c++)
                        {
                            double d = Math.Abs(gpuOrig[off + c] - cpuOrig[off + c]);
                            if (d > maxErrOrig) maxErrOrig = d;
                        }
                    }
                    Assert(maxErrOrig < 0.005, $"11E 原 SDR 源纯 GPU 调色与 CPU 误差过大: {maxErrOrig:F5}");
                    Console.WriteLine($"  11E. 纯 GPU SDR 调色误差: HDR源={maxErrHdr:F5}, 原SDR源={maxErrOrig:F5}");
                }

                // (3) 复用 _sdrBaseRt 时 CompositeDryInkOnGpuCached 必须刷新底图，不返回旧缓存
                using (var renderer = new Win2DImageRenderer(_device))
                {
                    var strokeAttrs = new InkDrawingAttributes { Color = Colors.Red, Size = new Windows.Foundation.Size(4, 4) };
                    var sb = new InkStrokeBuilder();
                    sb.SetDefaultDrawingAttributes(strokeAttrs);
                    var st = sb.CreateStrokeFromInkPoints(new[] { new InkPoint(new Point(4, 4), 0.5f), new InkPoint(new Point(12, 4), 0.5f) }, System.Numerics.Matrix3x2.Identity);

                    var s1 = new UltraHdrSdrLayerSettings { UseOriginalSdrBase = false, PreserveSdrUnchanged = false, ExposureEv = 0.0f, Contrast = 1.0f, Saturation = 1.0f, HighlightRollOffKnee = 0.85f };
                    var base1 = renderer.RenderUltraHdrSdrBaseOnGpuCached(gDoc.WorkingGpuBitmap, false, gradeInfo.LuminanceReference, s1);
                    var comp1 = renderer.CompositeDryInkOnGpuCached(base1, new[] { st }, gW, gH, 1.0f, strokesVersion: 1);
                    float[] px1 = ColorMath.UnpackFp16PremulToLinearStraight(((CanvasRenderTarget)comp1).GetPixelBytes(), gW, gH);

                    var s2 = new UltraHdrSdrLayerSettings { UseOriginalSdrBase = false, PreserveSdrUnchanged = false, ExposureEv = -1.5f, Contrast = 1.0f, Saturation = 1.0f, HighlightRollOffKnee = 0.85f };
                    var base2 = renderer.RenderUltraHdrSdrBaseOnGpuCached(gDoc.WorkingGpuBitmap, false, gradeInfo.LuminanceReference, s2);
                    var comp2 = renderer.CompositeDryInkOnGpuCached(base2, new[] { st }, gW, gH, 1.0f, strokesVersion: 1);
                    float[] px2 = ColorMath.UnpackFp16PremulToLinearStraight(((CanvasRenderTarget)comp2).GetPixelBytes(), gW, gH);

                    int checkIdx = (20 * gW + 20) * 4;
                    Assert(px2[checkIdx] < px1[checkIdx] * 0.5f, $"11E 复用 _sdrBaseRt 调暗曝光后叠加缓存必须刷新: before={px1[checkIdx]:F3}, after={px2[checkIdx]:F3}");
                }
            }

            // (4) 4K (3840x2160) 纯 GPU SDR 层调参 30 帧平均耗时基准
            const int sdr4kW = 3840, sdr4kH = 2160;
            using (var src4k = new CanvasRenderTarget(_device, sdr4kW, sdr4kH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            using (var renderer4k = new Win2DImageRenderer(_device))
            {
                using (var ds = src4k.CreateDrawingSession()) ds.Clear(Colors.Gray);
                var benchS = new UltraHdrSdrLayerSettings { UseOriginalSdrBase = false, PreserveSdrUnchanged = false, ExposureEv = 0.35f, Contrast = 1.2f, Saturation = 1.25f, HighlightRollOffKnee = 0.80f };
                var warmup = renderer4k.RenderUltraHdrSdrBaseOnGpuCached(src4k, false, LuminanceReference.HdrAbsolute80Nits, benchS);
                ((CanvasRenderTarget)warmup).GetPixelBytes(0, 0, 1, 1);

                var sw = Stopwatch.StartNew();
                for (int f = 0; f < 30; f++)
                {
                    benchS.ExposureEv = -0.5f + f * 0.04f;
                    renderer4k.RenderUltraHdrSdrBaseOnGpuCached(src4k, false, LuminanceReference.HdrAbsolute80Nits, benchS);
                }
                ((CanvasRenderTarget)renderer4k.CachedSdrBaseBitmap).GetPixelBytes(0, 0, 1, 1);
                sw.Stop();
                double avgMs = sw.Elapsed.TotalMilliseconds / 30.0;
                Console.WriteLine($"  11E. 4K (3840x2160) 纯 GPU SDR 层实时调参 30 帧平均耗时: {avgMs:F2} ms/帧");
                Assert(avgMs < 12.0, $"11E 4K 纯 GPU SDR 层调参耗时过高: {avgMs:F2} ms/帧");
            }

            // 11F. macOS 风格「跟随系统 SDR 白点基准 + 保护 SDR 不变」验证
            const int mW = 4, mH = 1;
            float[] mHdr = new float[]
            {
                2.0f, 2.0f, 2.0f, 1.0f,   // 0: 160 nits 纯白
                1.0f, 1.0f, 1.0f, 1.0f,   // 1: 80 nits 灰
                1.6f, 0.8f, 0.2f, 1.0f,   // 2: SDR 彩色 (160 nits 基准下 = 0.8, 0.4, 0.1)
                12.5f, 12.5f, 12.5f, 1.0f // 3: 1000 nits HDR 高光
            };
            var mDisplay160 = new DisplayColorState
            {
                ColorKind = Windows.Graphics.Display.AdvancedColorKind.HighDynamicRange,
                SdrWhiteLevelInNits = 160.0f,
                MaxLuminanceInNits = 1200.0f
            };
            var mInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                EstimatedMaxLuminanceNits = 1000.0f
            };

            using (var mDoc = new LoadedImageDocument(ImageFileFormat.Jxr, mW, mH, mHdr, mInfo, _device))
            using (var mOutRt = new CanvasRenderTarget(_device, mW, mH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                // (1) 默认: SystemSdrWhite (160 nits) + PreserveSdrUnchanged = true
                var sysSettings = new UltraHdrSdrLayerSettings { UseOriginalSdrBase = false };
                Assert(sysSettings.ReferenceWhiteMode == SdrReferenceWhiteMode.SystemSdrWhite, "11F 默认参考白点应跟随系统 SDR 亮度");
                Assert(sysSettings.PreserveSdrUnchanged, "11F 默认应开启保护 SDR 不变");
                float refW = ImageEditorPipeline.ResolveSdrReferenceWhiteNits(sysSettings, mDisplay160);
                AssertNear(refW, 160.0, 1e-4, "11F ResolveSdrReferenceWhiteNits 应返回 160 nits");

                float[] cpuSys = ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(mDoc, sysSettings, mDisplay160);
                Win2DImageRenderer.RenderUltraHdrSdrBaseOnGpu(_device, mDoc.WorkingGpuBitmap, false, mInfo.LuminanceReference, sysSettings, mOutRt, refW);
                float[] gpuSys = ColorMath.UnpackFp16PremulToLinearStraight(mOutRt.GetPixelBytes(), mW, mH);

                AssertNear(cpuSys[0], 1.0, 1e-4, "11F 160nits纯白@系统160nits 应保持精确 1.0");
                AssertNear(cpuSys[4], 0.5, 1e-4, "11F 80nits中灰@系统160nits 应为精确 0.5");
                AssertNear(cpuSys[8], 0.8, 1e-4, "11F 彩色R 应零变色 0.8");
                AssertNear(cpuSys[9], 0.4, 1e-4, "11F 彩色G 应零变色 0.4");
                AssertNear(cpuSys[10], 0.1, 1e-4, "11F 彩色B 应零变色 0.1");
                AssertNear(cpuSys[12], 1.0, 1e-4, "11F 1000nits高光 应截切为 1.0");

                double maxSysDiff = 0.0;
                for (int i = 0; i < cpuSys.Length; i++)
                {
                    double d = Math.Abs(cpuSys[i] - gpuSys[i]);
                    if (d > maxSysDiff) maxSysDiff = d;
                }
                Assert(maxSysDiff < 0.002, $"11F 保护 SDR 模式 GPU vs CPU 误差过大: {maxSysDiff:F5}");

                // (2) 切换为 BT.2408 标准 203 nits
                var stdSettings = new UltraHdrSdrLayerSettings
                {
                    UseOriginalSdrBase = false,
                    ReferenceWhiteMode = SdrReferenceWhiteMode.Standard203Nits,
                    PreserveSdrUnchanged = true
                };
                float[] cpuStd = ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(mDoc, stdSettings, mDisplay160);
                AssertNear(cpuStd[0], 160.0 / 203.0, 1e-4, "11F 160nits纯白@203nits标准 应为 160/203");

                // (3) 关闭 PreserveSdrUnchanged（膝点 0.95）
                var rollSettings = new UltraHdrSdrLayerSettings
                {
                    UseOriginalSdrBase = false,
                    ReferenceWhiteMode = SdrReferenceWhiteMode.SystemSdrWhite,
                    PreserveSdrUnchanged = false,
                    HighlightRollOffKnee = 0.95f
                };
                float[] cpuRoll = ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(mDoc, rollSettings, mDisplay160);
                AssertNear(cpuRoll[8], 0.8, 1e-4, "11F 膝点0.95下低于膝点的 0.8 应保持恒等");
                Assert(cpuRoll[12] > 0.95f && cpuRoll[12] < 1.0f, $"11F 膝点0.95下1000nits应平滑滚降至(0.95,1.0)，实际={cpuRoll[12]:F4}");

                // (4) 快照克隆与相等性比对
                var cloneStd = EditorStateSnapshot.CloneSdrLayerSettings(stdSettings);
                Assert(EditorStateSnapshot.AreSdrLayerSettingsEqual(stdSettings, cloneStd), "11F Clone/Equal 应一致");
                Assert(!EditorStateSnapshot.AreSdrLayerSettingsEqual(stdSettings, sysSettings), "11F 不同 ReferenceWhiteMode 应判定不等");
                Assert(!EditorStateSnapshot.AreSdrLayerSettingsEqual(rollSettings, sysSettings), "11F 不同 PreserveSdrUnchanged 应判定不等");

                Console.WriteLine($"  11F. 跟随系统 SDR 白点(160nits)与保护 SDR 不变验证通过 (GPU vs CPU 最大误差={maxSysDiff:F5})");
            }
        }

        private static async Task<(byte R, byte G, byte B)> DecodePrimaryJpegSampleAsync(byte[] jpegBytes, int x, int y)
        {
            using (var ras = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(jpegBytes);
                    await writer.StoreAsync();
                }
                ras.Seek(0);
                var dec = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, ras);
                var pd = await dec.GetPixelDataAsync(
                    BitmapPixelFormat.Rgba8,
                    BitmapAlphaMode.Ignore,
                    new BitmapTransform(),
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                byte[] px = pd.DetachPixelData();
                int i = (y * (int)dec.PixelWidth + x) * 4;
                return (px[i], px[i + 1], px[i + 2]);
            }
        }

        #endregion

        #region 12. LiveHighlighterPreviewTests

        private static void TestLiveHighlighterPreview()
        {
            // 12A. 精度测试：模拟 150% DPI 下的 300x200 HDR 图像（inkCanvas = 200x133.3333）
            int w = 300, h = 200;
            double scale = 1.5;
            double inkW = w / scale;
            double inkH = h / scale;
            float[] bg = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    if (x < 150) { bg[i] = 2.5f; bg[i + 1] = 2.0f; bg[i + 2] = 1.8f; }
                    else { bg[i] = 12.5f; bg[i + 1] = 12.5f; bg[i + 2] = 12.5f; }
                    bg[i + 3] = 1.0f;
                }
            }

            var hdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                IsFloatingPoint = true
            };
            var hdrDisplay = DisplayColorState.CreateSimulatedHdr(200f, 1000f);

            using (var doc = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, (float[])bg.Clone(), hdrInfo.Clone(), _device))
            {
                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Color.FromArgb(255, 255, 255, 0),
                    Size = new Size(16, 16),
                    PenTip = PenTipShape.Rectangle,
                    IgnorePressure = true,
                    DrawAsHighlighter = true
                });
                var hlStroke = builder.CreateStroke(new[] { new Point(30, 40), new Point(90, 60), new Point(170, 90) });

                // 纯 GPU CompositeDryInkOnGpu（零 CPU 回读/上传）
                using (var gpuRt = Win2DImageRenderer.CompositeDryInkOnGpu(_device, doc.WorkingGpuBitmap, new[] { hlStroke }, inkW, inkH, inkWhiteGain: 2.5f))
                {
                    float[] gpuPx = ColorMath.UnpackFp16PremulToLinearStraight(gpuRt.GetPixelBytes(), w, h);
                    float[] cpuSaved = ImageEditorPipeline.CompositeInkToLinearRgba(doc, new[] { hlStroke }, inkW, inkH, hdrDisplay, _device);

                    double maxDiff = 0;
                    for (int i = 0; i < gpuPx.Length; i++)
                    {
                        double d = Math.Abs(gpuPx[i] - cpuSaved[i]);
                        if (d > maxDiff) maxDiff = d;
                    }
                    Console.WriteLine($"  12A. 纯 GPU CompositeDryInkOnGpu vs CPU 保存路径逐像素最大误差: {maxDiff:F5}");
                    Assert(maxDiff < 0.05, $"纯 GPU 干墨水合成与 CPU 保存路径差异过大，maxDiff={maxDiff:F5}");

                    // 严格断言 200 nits 皮肤 / 1000 nits 高光与未落笔角落
                    int pSkin = (60 * w + 45) * 4;
                    int pHi = (135 * w + 255) * 4;
                    int pUntouched = (130 * w + 45) * 4;
                    AssertNear(gpuPx[pSkin], 2.5, 0.05, "12A GPU 荧光笔@200nits皮肤 R");
                    AssertNear(gpuPx[pSkin + 2], 0.0, 0.05, "12A GPU 荧光笔@200nits皮肤 B");
                    AssertNear(gpuPx[pHi], 12.5, 0.2, "12A GPU 荧光笔@1000nits高光 R (零截断)");
                    AssertNear(gpuPx[pHi + 2], 0.0, 0.05, "12A GPU 荧光笔@1000nits高光 B");
                    AssertNear(gpuPx[pUntouched + 2], 1.8, 0.05, "12A 未落笔肤色无白框污染");
                }

                // 验证纯 GPU 实时 liveHighlighterMaskBgra 路径（ArithmeticCompositeEffect）
                using (var maskRt = new CanvasRenderTarget(_device, w, h, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
                using (var outRt = new CanvasRenderTarget(_device, w, h, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
                {
                    var clone = hlStroke.Clone();
                    var a = clone.DrawingAttributes;
                    a.DrawAsHighlighter = false;
                    a.Color = Color.FromArgb(255, 255, 255, 0);
                    clone.DrawingAttributes = a;

                    using (var dsM = maskRt.CreateDrawingSession())
                    {
                        dsM.Clear(Colors.Transparent);
                        dsM.Transform = System.Numerics.Matrix3x2.CreateScale((float)scale, (float)scale);
                        dsM.DrawInk(new[] { clone });
                    }
                    using (var dsO = outRt.CreateDrawingSession())
                    {
                        dsO.Clear(Colors.Transparent);
                        Win2DImageRenderer.RenderToSession(
                            dsO, doc.WorkingGpuBitmap, doc.ColorInfo, hdrDisplay,
                            DirectXPixelFormat.R16G16B16A16Float, new Rect(0, 0, w, h),
                            drawCheckerboard: false, liveHighlighterMaskBgra: maskRt);
                    }
                    float[] livePx = ColorMath.UnpackFp16PremulToLinearStraight(outRt.GetPixelBytes(), w, h);
                    int pHi = (135 * w + 255) * 4;
                    int pUntouched = (130 * w + 45) * 4;
                    AssertNear(livePx[pHi], 12.5, 0.2, "12A 实时滤光@1000nits高光 R (零截断)");
                    AssertNear(livePx[pHi + 2], 0.0, 0.05, "12A 实时滤光@1000nits高光 B");
                    AssertNear(livePx[pUntouched + 2], 1.8, 0.05, "12A 实时滤光未落笔肤色无白框");
                }
            }

            // 12B. 4K 分辨率 (3840x2160) 纯 GPU 实时荧光笔连续绘制 30 帧性能基准
            const int kW = 3840, kH = 2160;
            using (var base4k = new CanvasRenderTarget(_device, kW, kH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            using (var mask4k = new CanvasRenderTarget(_device, kW, kH, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
            using (var out4k = new CanvasRenderTarget(_device, kW, kH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                using (var dsB = base4k.CreateDrawingSession()) dsB.Clear(Colors.Gray);

                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Color.FromArgb(255, 255, 255, 0),
                    Size = new Size(24, 48),
                    PenTip = PenTipShape.Rectangle,
                    IgnorePressure = true,
                    DrawAsHighlighter = false
                });

                var pts = new List<Point> { new Point(200, 400) };
                // 预热 2 帧消除 JIT/首次着色器编译开销
                for (int warm = 0; warm < 2; warm++)
                {
                    pts.Add(new Point(200 + warm * 20, 400 + warm * 10));
                    var s = builder.CreateStroke(pts);
                    using (var dsM = mask4k.CreateDrawingSession()) { dsM.Clear(Colors.Transparent); dsM.DrawInk(new[] { s }); }
                    using (var dsO = out4k.CreateDrawingSession())
                    {
                        dsO.Clear(Colors.Transparent);
                        Win2DImageRenderer.RenderToSession(
                            dsO, base4k, hdrInfo, hdrDisplay,
                            DirectXPixelFormat.R16G16B16A16Float, new Rect(0, 0, kW, kH),
                            drawCheckerboard: false, liveHighlighterMaskBgra: mask4k);
                    }
                }
                _device.Trim(); // 确保无意外保留垃圾

                var sw = Stopwatch.StartNew();
                const int frames = 30;
                for (int f = 1; f <= frames; f++)
                {
                    pts.Add(new Point(240 + f * 60, 420 + f * 30));
                    var s = builder.CreateStroke(pts);
                    using (var dsM = mask4k.CreateDrawingSession())
                    {
                        dsM.Clear(Colors.Transparent);
                        dsM.DrawInk(new[] { s });
                    }
                    using (var dsO = out4k.CreateDrawingSession())
                    {
                        dsO.Clear(Colors.Transparent);
                        Win2DImageRenderer.RenderToSession(
                            dsO, base4k, hdrInfo, hdrDisplay,
                            DirectXPixelFormat.R16G16B16A16Float, new Rect(0, 0, kW, kH),
                            drawCheckerboard: false, liveHighlighterMaskBgra: mask4k);
                    }
                }
                // 强制等待 GPU 队列执行完成以获得真实单帧耗时（读取 1 像素即可）
                out4k.GetPixelBytes(0, 0, 1, 1);
                sw.Stop();
                double avgMs = sw.Elapsed.TotalMilliseconds / frames;
                Console.WriteLine($"  12B. 4K (3840x2160) 纯 GPU 实时荧光笔 30 帧平均耗时: {avgMs:F2} ms/帧");
                Assert(avgMs < 16.0, $"4K 纯 GPU 荧光笔单帧耗时过高: {avgMs:F2} ms >= 16 ms");
            }
            Console.WriteLine("  12. 纯 GPU 实时荧光笔精度与 4K 流畅度基准验证全部通过");
        }

        #endregion

        #region 13. UltraHdrPngTests

        private static async Task TestUltraHdrPngAsync()
        {
            int w = 128, h = 128;

            // 13A. 基础 Ultra HDR PNG 往返 + 块结构检查 + UWP/ffprobe 兼容验证
            byte[] p3Icc = IccProfileParser.BuildDisplayP3IccProfile();
            float[] uhdrSrc = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    float v = y < 32 ? 0.5f : (y < 64 ? 2.0f : (y < 96 ? 4.0f : 6.0f));
                    uhdrSrc[i] = v; uhdrSrc[i + 1] = v; uhdrSrc[i + 2] = v; uhdrSrc[i + 3] = 1.0f;
                }
            }
            var uhdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.IccProfile,
                LuminanceReference = LuminanceReference.HdrRelative,
                IsHdr = true,
                BitDepth = 8,
                IccProfileBytes = p3Icc,
                IccProfileDescription = "Display P3"
            };

            byte[] uhdrPngBytes = await ImageCodecService.EncodeToBytesAsync(
                uhdrSrc, w, h, uhdrInfo, ImageFileFormat.UltraHdrPng, 96f, 96f, null, _device);
            string uhdrPngPath = Path.Combine(_tempDir, "test_ultrahdr.png");
            File.WriteAllBytes(uhdrPngPath, uhdrPngBytes);

            // 检查外层 chunk 布局：iCCP 存在，无 cICP/mDCV/cLLI，gmAP(4B) 与 gdAT 均位于 IDAT 之后
            var outerChunks = PngMetadataCodec.ReadChunks(uhdrPngBytes);
            int idatIdx = -1, gmapIdx = -1, gdatIdx = -1;
            byte[] gmapData = null, gdatData = null;
            bool hasIccp = false;
            for (int idx = 0; idx < outerChunks.Count; idx++)
            {
                var c = outerChunks[idx];
                Assert(c.Type != "cICP" && c.Type != "mDCV" && c.Type != "cLLI",
                    $"13A Ultra HDR PNG 外层不应包含传统 HDR 块 {c.Type}");
                if (c.Type == "iCCP") hasIccp = true;
                if (c.Type == "IDAT") idatIdx = idx;
                if (c.Type == "gmAP") { gmapIdx = idx; gmapData = c.Data; }
                if (c.Type == "gdAT") { gdatIdx = idx; gdatData = c.Data; }
            }
            Assert(hasIccp, "13A 外层应保留 iCCP Display P3");
            Assert(idatIdx >= 0 && gmapIdx > idatIdx && gdatIdx > idatIdx,
                $"13A gmAP({gmapIdx}) 与 gdAT({gdatIdx}) 必须位于 IDAT({idatIdx}) 之后");
            Assert(gmapData != null && gmapData.Length == 4, $"13A 外层 gmAP 应为 4 字节版本头，实际 {gmapData?.Length}");
            Assert(gdatData != null && PngMetadataCodec.IsPng(gdatData), "13A gdAT 负载必须是完整的 PNG 图像");

            // 检查内嵌 PNG 包含完整 ISO 21496-1 gmAP (>= 61B)
            var innerChunks = PngMetadataCodec.ReadChunks(gdatData);
            var innerGmap = innerChunks.Find(c => c.Type == "gmAP");
            Assert(innerGmap != null && innerGmap.Data.Length >= 61,
                $"13A 内嵌 GainMap PNG 应包含 >=61 字节 gmAP 元数据，实际 {innerGmap?.Data.Length}");

            // UWP BitmapDecoder 兼容验证
            var (baseR, baseG, baseB) = await DecodePngSampleAsync(uhdrPngBytes, 32, 16);
            Console.WriteLine($"  13A Ultra HDR PNG UWP SDR 解码样本(0.5线性灰): ({baseR},{baseG},{baseB})");
            Assert(baseR >= 180 && baseR <= 195 && Math.Abs(baseR - baseG) <= 2,
                $"13A UWP BitmapDecoder 应正常解码 SDR 底图，实际 ({baseR},{baseG},{baseB})");

            // ffprobe 第三方兼容验证
            string ffprobeUhdrPng = RunProcess("ffprobe", $"-v error -show_entries stream=codec_name,pix_fmt,width,height -of default=nw=1 \"{uhdrPngPath}\"");
            Console.WriteLine("  ffprobe Ultra HDR PNG:\n    " + ffprobeUhdrPng.Trim().Replace("\n", "\n    "));
            Assert(ffprobeUhdrPng.Contains("png") && ffprobeUhdrPng.Contains("rgba"),
                "13A ffprobe 应正常识别 Ultra HDR PNG 为 8-bit rgba PNG");

            // 重解验证
            using (var doc = await ImageCodecService.LoadFromBytesAsync(uhdrPngBytes, _device, "test_ultrahdr.png"))
            {
                Console.WriteLine($"  13A Ultra HDR PNG 解码: {doc.ColorInfo.DisplaySummary}, Headroom={doc.ColorInfo.EstimatedMaxHeadroom:F2}x");
                Assert(doc.OriginalFormat == ImageFileFormat.UltraHdrPng, "13A 应识别为 UltraHdrPng");
                Assert(doc.ColorInfo.IsHdr, "13A 必须识别为 HDR");
                Assert(doc.ColorInfo.LuminanceReference == LuminanceReference.HdrRelative, "13A 亮度基准应为 HdrRelative");
                Assert(doc.OriginalSdrBaseLinearRgba != null, "13A 应保留 OriginalSdrBaseLinearRgba");
                Assert(doc.ColorInfo.IccProfileBytes != null && doc.ColorInfo.IccProfileBytes.Length == p3Icc.Length, "13A 应保留 Display P3 ICC");

                CheckPixel(doc, 32, 16, 0.5f, 0.5f, 0.5f, 0.05f, "13A Ultra HDR PNG 0.5x SDR");
                CheckPixel(doc, 32, 48, 2.0f, 2.0f, 2.0f, 0.15f, "13A Ultra HDR PNG 2x HDR");
                CheckPixel(doc, 32, 80, 4.0f, 4.0f, 4.0f, 0.25f, "13A Ultra HDR PNG 4x HDR");
                CheckPixel(doc, 32, 112, 6.0f, 6.0f, 6.0f, 0.35f, "13A Ultra HDR PNG 6x HDR");
            }
            Console.WriteLine("  13A. Ultra HDR PNG 块结构、UWP/ffprobe 兼容与 P3 广色域往返验证通过");

            // 13B. InkCanvas 纯白/纯红/荧光笔在 Ultra HDR PNG SDR 层无损原色展示
            float[] inkTestSrc = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    if (y < 64) { inkTestSrc[i] = 0.05f; inkTestSrc[i + 1] = 0.25f; inkTestSrc[i + 2] = 0.85f; }
                    else { inkTestSrc[i] = 4.0f; inkTestSrc[i + 1] = 4.0f; inkTestSrc[i + 2] = 4.0f; }
                    inkTestSrc[i + 3] = 1.0f;
                }
            }
            var srgbHdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Srgb,
                LuminanceReference = LuminanceReference.HdrRelative,
                IsHdr = true,
                BitDepth = 8
            };
            using (var doc = new LoadedImageDocument(ImageFileFormat.UltraHdrPng, w, h, (float[])inkTestSrc.Clone(), srgbHdrInfo.Clone(), _device))
            {
                var builder = new InkStrokeBuilder();
                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Colors.White,
                    Size = new Size(18, 18),
                    IgnorePressure = true,
                    DrawAsHighlighter = false
                });
                var whiteStroke = builder.CreateStroke(new[] { new Point(24, 32), new Point(25, 32) });

                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Colors.Red,
                    Size = new Size(18, 18),
                    IgnorePressure = true,
                    DrawAsHighlighter = false
                });
                var redStroke = builder.CreateStroke(new[] { new Point(64, 32), new Point(65, 32) });

                builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                {
                    Color = Color.FromArgb(255, 255, 255, 0),
                    Size = new Size(18, 18),
                    IgnorePressure = true,
                    DrawAsHighlighter = true
                });
                var hlStroke = builder.CreateStroke(new[] { new Point(64, 96), new Point(65, 96) });

                var strokes = new[] { whiteStroke, redStroke, hlStroke };
                var display = DisplayColorState.CreateSimulatedHdr(200f, 1000f);
                float[] hdrComp = ImageEditorPipeline.CompositeInkToLinearRgba(doc, strokes, w, h, display, _device);
                float[] sdrComp = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(doc, strokes, w, h, _device);

                byte[] pngWithInk = await ImageCodecService.EncodeToBytesAsync(
                    hdrComp, w, h, doc.ColorInfo, ImageFileFormat.UltraHdrPng, 96f, 96f, null, _device,
                    jxlLossless: true, explicitSdrBaseLinearRgba: sdrComp);

                var (wr, wg, wb) = await DecodePngSampleAsync(pngWithInk, 24, 32);
                Assert(wr >= 254 && wg >= 254 && wb >= 254, $"13B SDR 层纯白应无损精确为 255，实际 ({wr},{wg},{wb})");

                var (rr, rg, rb) = await DecodePngSampleAsync(pngWithInk, 64, 32);
                Assert(rr >= 254 && rg <= 1 && rb <= 1, $"13B SDR 层纯红应无损精确为 (255,0,0)，实际 ({rr},{rg},{rb})");

                var (hr, hg, hb) = await DecodePngSampleAsync(pngWithInk, 64, 96);
                Assert(hr >= 250 && hg >= 250 && hb <= 5, $"13B SDR 层荧光笔应无损呈纯黄，实际 ({hr},{hg},{hb})");

                using (var re = await PngMetadataCodec.DecodeAsync(pngWithInk, _device))
                {
                    Assert(re.OriginalFormat == ImageFileFormat.UltraHdrPng && re.ColorInfo.IsHdr, "13B 重解应仍为 UltraHdrPng");
                    CheckPixel(re, 20, 96, 4.0f, 4.0f, 4.0f, 0.25f, "13B HDR 层 4x 高光保留");
                    CheckPixel(re, 64, 96, 4.0f, 4.0f, 0.0f, 0.25f, "13B HDR 层荧光笔保留 4x 黄");
                }
            }
            Console.WriteLine("  13B. InkCanvas 纯白/纯红/荧光笔在 Ultra HDR PNG SDR 层无损原色验证通过");

            // 13C. 独立调节 SDR 层（曝光 -1.0 EV 与 饱和度 0.0 黑白）而 HDR 层保持全彩 4x + 裁切同步
            using (var doc = new LoadedImageDocument(ImageFileFormat.UltraHdrPng, w, h, (float[])inkTestSrc.Clone(), srgbHdrInfo.Clone(), _device))
            {
                doc.SdrLayerSettings.UseOriginalSdrBase = false;
                doc.SdrLayerSettings.ExposureEv = -1.0f;
                doc.SdrLayerSettings.Saturation = 0.0f;

                float[] sdrAdj = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(doc, Array.Empty<InkStroke>(), w, h, _device);
                byte[] uhdrAdjPng = await PngMetadataCodec.EncodeAsync(
                    doc.WorkingLinearRgba, w, h, doc.ColorInfo, 96f, 96f, null, _device,
                    forceUltraHdr: true, explicitSdrBaseLinearRgba: sdrAdj);

                var (gr, gg, gb) = await DecodePngSampleAsync(uhdrAdjPng, 32, 32);
                Console.WriteLine($"  13C Ultra HDR PNG SDR 调黑/黑白样本: ({gr},{gg},{gb})");
                Assert(Math.Abs(gr - gg) <= 2 && Math.Abs(gg - gb) <= 2, $"13C SDR 层应已无损去色为黑白，实际 ({gr},{gg},{gb})");
                Assert(gb < 150, $"13C SDR 层 -1EV 应明显变暗，实际 B={gb}");

                using (var re = await PngMetadataCodec.DecodeAsync(uhdrAdjPng, _device))
                {
                    Assert(re.ColorInfo.GainMap.IsMultiChannel, "13C SDR 去色后应自动启用 3 通道 GainMap");
                    CheckPixel(re, 32, 32, 0.05f, 0.25f, 0.85f, 0.08f, "13C HDR 层保留原始全彩蓝");
                    CheckPixel(re, 32, 96, 4.0f, 4.0f, 4.0f, 0.25f, "13C HDR 层保留 4x 高光");

                    int oldSdrLen = re.OriginalSdrBaseLinearRgba.Length;
                    ImageEditorPipeline.Crop(re, new Rect(16, 16, 64, 64), _device);
                    Assert(re.OriginalSdrBaseLinearRgba != null && re.OriginalSdrBaseLinearRgba.Length == 64 * 64 * 4 && re.OriginalSdrBaseLinearRgba.Length < oldSdrLen,
                        "13C 裁切应同步裁切 OriginalSdrBaseLinearRgba");

                    byte[] croppedBytes = await PngMetadataCodec.EncodeAsync(
                        re.WorkingLinearRgba, re.PixelWidth, re.PixelHeight, re.ColorInfo, 96f, 96f, null, _device,
                        forceUltraHdr: true, explicitSdrBaseLinearRgba: re.OriginalSdrBaseLinearRgba);
                    using (var rec = await PngMetadataCodec.DecodeAsync(croppedBytes, _device))
                    {
                        Assert(rec.PixelWidth == 64 && rec.PixelHeight == 64 && rec.ColorInfo.IsHdr, "13C 裁切后重存应保持尺寸与 HDR");
                        CheckPixel(rec, 32, 56, 4.0f, 4.0f, 4.0f, 0.25f, "13C 裁切后 4x 高光");
                    }
                }
            }
            Console.WriteLine("  13C. Ultra HDR PNG SDR 独立调节(HDR不变)与裁切同步验证通过");

            // 13D. 半透明 Alpha 通道与透明区垃圾 RGB 防污染测试
            int aw = 64, ah = 64;
            float[] alphaHdr = new float[aw * ah * 4];
            for (int y = 0; y < ah; y++)
            {
                for (int x = 0; x < aw; x++)
                {
                    int i = (y * aw + x) * 4;
                    if (y < 20)
                    {
                        // 完全透明区带极大垃圾 RGB，用于测试不会拉坏 Gain Map 范围
                        alphaHdr[i] = 99.0f; alphaHdr[i + 1] = 99.0f; alphaHdr[i + 2] = 99.0f; alphaHdr[i + 3] = 0.0f;
                    }
                    else if (y < 42)
                    {
                        // 半透明 SDR 区域
                        alphaHdr[i] = 0.5f; alphaHdr[i + 1] = 0.2f; alphaHdr[i + 2] = 0.8f; alphaHdr[i + 3] = 0.5f;
                    }
                    else
                    {
                        // 半透明 4x HDR 高光区域
                        alphaHdr[i] = 4.0f; alphaHdr[i + 1] = 4.0f; alphaHdr[i + 2] = 4.0f; alphaHdr[i + 3] = 0.75f;
                    }
                }
            }
            byte[] alphaUhdrPng = await PngMetadataCodec.EncodeAsync(
                alphaHdr, aw, ah, srgbHdrInfo, 96f, 96f, null, _device, forceUltraHdr: true);
            using (var re = await PngMetadataCodec.DecodeAsync(alphaUhdrPng, _device))
            {
                Assert(re.HasAlpha && re.OriginalFormat == ImageFileFormat.UltraHdrPng, "13D 应识别为带 Alpha 的 UltraHdrPng");
                int iTrans = (10 * aw + 32) * 4;
                int iSdr = (30 * aw + 32) * 4;
                int iHdr = (52 * aw + 32) * 4;
                AssertNear(re.WorkingLinearRgba[iTrans + 3], 0.0f, 0.01f, "13D 完全透明 Alpha");
                AssertNear(re.WorkingLinearRgba[iSdr + 3], 0.5f, 0.01f, "13D 半透明 SDR Alpha");
                AssertNear(re.WorkingLinearRgba[iHdr + 3], 0.75f, 0.01f, "13D 半透明 HDR Alpha");
                CheckPixel(re, 32, 52, 4.0f, 4.0f, 4.0f, 0.25f, "13D 4x HDR 高光未受透明区垃圾 RGB 污染");
            }
            Console.WriteLine("  13D. 半透明 Alpha Ultra HDR PNG 与透明区防污染验证通过");

            // 13E. 跨格式互转 (HDR JXR -> Ultra HDR PNG -> Ultra HDR JPEG) 与多块 gdAT 拼接兼容
            byte[] uhdrFromJxrPng = await ImageCodecService.EncodeToBytesAsync(
                new float[64 * 64 * 4], 64, 64, srgbHdrInfo, ImageFileFormat.UltraHdrPng, 96f, 96f, null, _device);
            Assert(PngMetadataCodec.IsPng(uhdrFromJxrPng), "13E 全透明/全黑保护不崩溃");

            var jxrSrc = new float[64 * 64 * 4];
            for (int p = 0; p < 64 * 64; p++)
            {
                float v = 5.0f; // 400 nits (scRGB 80 nits 基准 -> 400 / 203 ≈ 1.97x 相对白)
                jxrSrc[p * 4] = v; jxrSrc[p * 4 + 1] = v; jxrSrc[p * 4 + 2] = v; jxrSrc[p * 4 + 3] = 1.0f;
            }
            var jxrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                BitDepth = 16,
                IsFloatingPoint = true
            };
            byte[] jxrBytes = await JxrMetadataCodec.EncodeAsync(jxrSrc, 64, 64, jxrInfo, _device);
            using (var jxrDoc = await JxrMetadataCodec.DecodeAsync(jxrBytes, _device))
            {
                byte[] crossPng = await ImageCodecService.EncodeToBytesAsync(
                    jxrDoc.WorkingLinearRgba, jxrDoc.PixelWidth, jxrDoc.PixelHeight, jxrDoc.ColorInfo,
                    ImageFileFormat.UltraHdrPng, 96f, 96f, null, _device);

                using (var pngDoc = await ImageCodecService.LoadFromBytesAsync(crossPng, _device))
                {
                    float expectedRel = 400.0f / 203.0f;
                    CheckPixel(pngDoc, 32, 32, expectedRel, expectedRel, expectedRel, 0.15f, "13E JXR->Ultra HDR PNG 400nits");

                    byte[] crossJpg = await ImageCodecService.EncodeToBytesAsync(
                        pngDoc.WorkingLinearRgba, pngDoc.PixelWidth, pngDoc.PixelHeight, pngDoc.ColorInfo,
                        ImageFileFormat.UltraHdrJpeg, 96f, 96f, null, _device);
                    VerifyMpfPointer(crossJpg);
                    using (var jpgDoc = await ImageCodecService.LoadFromBytesAsync(crossJpg, _device))
                    {
                        CheckPixel(jpgDoc, 32, 32, expectedRel, expectedRel, expectedRel, 0.25f, "13E Ultra HDR PNG->JPEG 400nits");
                    }
                }
            }

            // 拆分 gdAT 为 2 个连续块，验证解码器正确拼接
            byte[] splitGdatPng = SplitGdatIntoTwoChunks(uhdrPngBytes);
            using (var doc = await PngMetadataCodec.DecodeAsync(splitGdatPng, _device))
            {
                Assert(doc.OriginalFormat == ImageFileFormat.UltraHdrPng && doc.ColorInfo.IsHdr, "13E 多块 gdAT 应正确识别为 UltraHdrPng");
                CheckPixel(doc, 32, 80, 4.0f, 4.0f, 4.0f, 0.25f, "13E 多块 gdAT 4x HDR 高光");
            }
            Console.WriteLine("  13E. 跨格式互转 (JXR->Ultra HDR PNG->JPEG) 与多块 gdAT 拼接验证通过");

            // 13F. 保存对话框格式选项区分（同扩展名 .png 按 FilterIndex 精确区分）与 Ultra HDR PNG -> cICP 16-bit HDR PNG
            var hdrOpts = ImageCodecService.BuildSaveFormatOptions(ImageFileFormat.Jxr, isHdr: true);
            int idxCicpPng = hdrOpts.FindIndex(o => o.Format == ImageFileFormat.Png) + 1;
            int idxUhdrPng = hdrOpts.FindIndex(o => o.Format == ImageFileFormat.UltraHdrPng) + 1;
            Assert(idxCicpPng > 0 && idxUhdrPng > 0 && idxCicpPng != idxUhdrPng,
                "13F HDR 保存选项应同时包含 PNG (cICP) 与 Ultra HDR PNG 两个独立下拉项");
            string hdrFilter = ImageCodecService.BuildSaveDialogFilter(hdrOpts);
            Assert(hdrFilter.Contains("PNG (HDR cICP 16-bit) (*.png)|*.png") &&
                   hdrFilter.Contains("Ultra HDR PNG (GainMap / SDR 层) (*.png)|*.png"),
                $"13F Filter 字符串应包含两个 PNG 格式项，实际: {hdrFilter}");
            Assert(ImageCodecService.ResolveSelectedSaveFormat(hdrOpts, idxCicpPng, "C:\\out\\test.png", ImageFileFormat.Jxr) == ImageFileFormat.Png,
                "13F FilterIndex 指向 cICP PNG 时应返回 ImageFileFormat.Png");
            Assert(ImageCodecService.ResolveSelectedSaveFormat(hdrOpts, idxUhdrPng, "C:\\out\\test.png", ImageFileFormat.Jxr) == ImageFileFormat.UltraHdrPng,
                "13F FilterIndex 指向 Ultra HDR PNG 时应返回 ImageFileFormat.UltraHdrPng");
            Assert(ImageCodecService.ResolveSelectedSaveFormat(hdrOpts, idxUhdrPng, "C:\\out\\test.jxl", ImageFileFormat.Jxr) == ImageFileFormat.Jxl,
                "13F 用户手动输入 .jxl 扩展名时应按扩展名解析为 ImageFileFormat.Jxl");

            var sdrOpts = ImageCodecService.BuildSaveFormatOptions(ImageFileFormat.Png, isHdr: false);
            Assert(sdrOpts.Exists(o => o.Format == ImageFileFormat.Png) && !sdrOpts.Exists(o => o.Format == ImageFileFormat.UltraHdrPng),
                "13F SDR 保存选项仅应包含单一 PNG，不包含 Ultra HDR PNG");

            // 验证从已解码的 UltraHdrPng（含 GainMap）保存为 ImageFileFormat.Png 时确实输出 W3C cICP 16-bit HDR PNG
            using (var srcUhdrDoc = await ImageCodecService.LoadFromBytesAsync(uhdrPngBytes, _device, "test_ultrahdr.png"))
            {
                Assert(srcUhdrDoc.ColorInfo.GainMap != null, "13F 源文档应带有 GainMap");
                byte[] cicpOutBytes = await ImageCodecService.EncodeToBytesAsync(
                    srcUhdrDoc.WorkingLinearRgba, srcUhdrDoc.PixelWidth, srcUhdrDoc.PixelHeight,
                    srcUhdrDoc.ColorInfo, ImageFileFormat.Png, 96f, 96f, null, _device);
                var cicpChunks = PngMetadataCodec.ReadChunks(cicpOutBytes);
                Assert(cicpChunks.Exists(c => c.Type == "cICP") && cicpChunks.Exists(c => c.Type == "mDCV") && cicpChunks.Exists(c => c.Type == "cLLI"),
                    "13F 选择 PNG (HDR cICP 16-bit) 时必须输出 cICP/mDCV/cLLI 块");
                Assert(!cicpChunks.Exists(c => c.Type == "gmAP") && !cicpChunks.Exists(c => c.Type == "gdAT"),
                    "13F 选择 PNG (HDR cICP 16-bit) 时不应输出 gmAP/gdAT 块");

                using (var reCicp = await ImageCodecService.LoadFromBytesAsync(cicpOutBytes, _device, "out_cicp.png"))
                {
                    Assert(reCicp.OriginalFormat == ImageFileFormat.Png && reCicp.ColorInfo.IsHdr && reCicp.ColorInfo.BitDepth == 16,
                        "13F 输出的 cICP HDR PNG 应被识别为 16-bit HDR Png");
                }
            }
            Console.WriteLine("  13F. 保存对话框格式选项区分与 Ultra HDR PNG -> cICP 16-bit HDR PNG 转换验证通过");
        }

        private static byte[] SplitGdatIntoTwoChunks(byte[] pngBytes)
        {
            var chunks = PngMetadataCodec.ReadChunks(pngBytes);
            var headChunks = new List<PngMetadataCodec.PngChunk>();
            var tailChunks = new List<PngMetadataCodec.PngChunk>();
            bool seenIdat = false;
            foreach (var c in chunks)
            {
                if (c.Type == "IHDR" || c.Type == "IDAT" || c.Type == "IEND" || c.Type == "PLTE")
                {
                    if (c.Type == "IDAT") seenIdat = true;
                    continue;
                }
                if (c.Type == "gdAT")
                {
                    int mid = c.Data.Length / 2;
                    byte[] p1 = new byte[mid];
                    byte[] p2 = new byte[c.Data.Length - mid];
                    System.Buffer.BlockCopy(c.Data, 0, p1, 0, mid);
                    System.Buffer.BlockCopy(c.Data, mid, p2, 0, p2.Length);
                    tailChunks.Add(new PngMetadataCodec.PngChunk { Type = "gdAT", Data = p1 });
                    tailChunks.Add(new PngMetadataCodec.PngChunk { Type = "gdAT", Data = p2 });
                }
                else if (seenIdat)
                {
                    tailChunks.Add(c);
                }
                else
                {
                    headChunks.Add(c);
                }
            }
            return PngMetadataCodec.InjectChunks(pngBytes, headChunks, stripExistingColorChunks: true, trailingChunksAfterIdat: tailChunks);
        }

        private static async Task<(byte R, byte G, byte B)> DecodePngSampleAsync(byte[] pngBytes, int x, int y)
        {
            using (var ras = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(pngBytes);
                    await writer.StoreAsync();
                }
                ras.Seek(0);
                var dec = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, ras);
                var pd = await dec.GetPixelDataAsync(
                    BitmapPixelFormat.Rgba8,
                    BitmapAlphaMode.Straight,
                    new BitmapTransform(),
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                byte[] px = pd.DetachPixelData();
                int i = (y * (int)dec.PixelWidth + x) * 4;
                return (px[i], px[i + 1], px[i + 2]);
            }
        }

        #endregion

        #region 14. ColorPickerTests（取色工具采样、格式轮换、亮度、HSV/HSL 与 15x9 放大网格测试）

        private static void TestColorPicker()
        {
            // 14A. 格式轮换顺序与偏好持久化
            var originalSaved = ColorPickerPreferences.CurrentFormat;
            try
            {
                ColorPickerPreferences.CurrentFormat = ColorValueFormat.DecimalRgb8;
                Assert(ColorPickerPreferences.CurrentFormat == ColorValueFormat.DecimalRgb8, "初始格式应为 DecimalRgb8");
                Assert(ColorPickerPreferences.CycleNext() == ColorValueFormat.HexRgb8, "第1次 Shift 应切换到 HexRgb8");
                Assert(ColorPickerPreferences.CycleNext() == ColorValueFormat.Float32Rgb, "第2次 Shift 应切换到 Float32Rgb");
                Assert(ColorPickerPreferences.CycleNext() == ColorValueFormat.DecimalRgb8, "第3次 Shift 应回到 DecimalRgb8");
            }
            finally
            {
                ColorPickerPreferences.CurrentFormat = originalSaved;
            }

            // 14B. SDR 图像像素采样：rgb(0,128,255)、#0080FF、纯白 80 nits、纯黑 0 nits、HSV/HSL 精确验证
            int w = 32, h = 20;
            float[] sdrBuf = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    sdrBuf[i] = 0f;
                    sdrBuf[i + 1] = (float)ColorMath.SrgbToLinear(128.0 / 255.0);
                    sdrBuf[i + 2] = 1.0f;
                    sdrBuf[i + 3] = 1.0f;
                }
            }
            sdrBuf[0] = sdrBuf[1] = sdrBuf[2] = 0f; sdrBuf[3] = 1f;
            sdrBuf[4] = sdrBuf[5] = sdrBuf[6] = 1f; sdrBuf[7] = 1f;

            var sdrInfo = new ImageColorInfo { Kind = ColorEncodingKind.Srgb, LuminanceReference = LuminanceReference.SdrRelative, IsHdr = false };
            var sdrDisplay = DisplayColorState.CreateSimulatedSdr();

            var sky = ColorSampler.SamplePixel(sdrBuf, w, h, 10, 8, sdrInfo, sdrDisplay);
            Assert(sky.X == 10 && sky.Y == 8, "坐标采样错误");
            Assert(sky.FormatRgb8Decimal() == "rgb(0,128,255)", $"十进制 RGB 格式不符: {sky.FormatRgb8Decimal()}");
            Assert(sky.FormatRgb8Hex() == "#0080FF", $"十六进制 RGB 格式不符: {sky.FormatRgb8Hex()}");
            Assert(sky.HsvH == 210 && sky.HsvS == 100 && sky.HsvV == 100, $"HSV 不符: {sky.FormatHsv8()}");
            Assert(sky.HslH == 210 && sky.HslS == 100 && sky.HslL == 50, $"HSL 不符: {sky.FormatHsl8()}");

            var black = ColorSampler.SamplePixel(sdrBuf, w, h, 0, 0, sdrInfo, sdrDisplay);
            Assert(black.FormatRgbFloat32() == "0.0,0.0,0.0", $"纯黑浮点格式至少保留一位小数: {black.FormatRgbFloat32()}");
            Assert(black.FormatLuminanceValue() == "0.0", $"纯黑亮度应为 0.0: {black.FormatLuminanceValue()}");

            var white = ColorSampler.SamplePixel(sdrBuf, w, h, 1, 0, sdrInfo, sdrDisplay);
            Assert(white.FormatRgbFloat32() == "1.0,1.0,1.0", $"SDR 屏纯白浮点格式应为 1.0,1.0,1.0: {white.FormatRgbFloat32()}");
            AssertNear(white.LuminanceNits, 80.0, 0.01, "SDR 屏纯白亮度");
            Assert(!white.FormatLuminanceValue().Contains("nits"), "Ctrl+C 亮度值不应含单位");

            var hdrDisplay = DisplayColorState.CreateSimulatedHdr(200f, 1000f);
            var whiteOnHdr = ColorSampler.SamplePixel(sdrBuf, w, h, 1, 0, sdrInfo, hdrDisplay);
            AssertNear(whiteOnHdr.LuminanceNits, 200.0, 0.01, "HDR 屏 SDR 纯白亮度");
            Assert(whiteOnHdr.FormatRgbFloat32() == "2.5,2.5,2.5", $"HDR 屏 SDR 纯白浮点不符: {whiteOnHdr.FormatRgbFloat32()}");

            // 14C. 绝对亮度 HDR 采样 (scRGB 0.0, 1.0, 2.0 及 1000 nits 高光 12.5)
            float[] hdrBuf = new float[w * h * 4];
            int idxDemo = (5 * w + 7) * 4;
            hdrBuf[idxDemo] = 0.0f; hdrBuf[idxDemo + 1] = 1.0f; hdrBuf[idxDemo + 2] = 2.0f; hdrBuf[idxDemo + 3] = 1.0f;
            int idxPeak = (6 * w + 7) * 4;
            hdrBuf[idxPeak] = 12.5f; hdrBuf[idxPeak + 1] = 12.5f; hdrBuf[idxPeak + 2] = 12.5f; hdrBuf[idxPeak + 3] = 1.0f;

            var hdrInfo = new ImageColorInfo { Kind = ColorEncodingKind.ScRgbLinear, LuminanceReference = LuminanceReference.HdrAbsolute80Nits, IsHdr = true };
            var demoPx = ColorSampler.SamplePixel(hdrBuf, w, h, 7, 5, hdrInfo, hdrDisplay);
            Assert(demoPx.FormatRgbFloat32() == "0.0,1.0,2.0", $"HDR 浮点格式不符: {demoPx.FormatRgbFloat32()}");
            double expectedDemoNits = (0.2126 * 0.0 + 0.7152 * 1.0 + 0.0722 * 2.0) * 80.0;
            AssertNear(demoPx.LuminanceNits, expectedDemoNits, 0.05, "HDR (0,1,2) 亮度");

            var peakPx = ColorSampler.SamplePixel(hdrBuf, w, h, 7, 6, hdrInfo, hdrDisplay);
            Assert(peakPx.FormatRgbFloat32() == "12.5,12.5,12.5", $"HDR 1000nits 浮点格式不符: {peakPx.FormatRgbFloat32()}");
            AssertNear(peakPx.LuminanceNits, 1000.0, 0.05, "HDR 1000nits 峰值亮度");
            Assert(peakPx.FormatLuminanceValue() == "1000.0", $"1000 nits 无单位格式不符: {peakPx.FormatLuminanceValue()}");

            // 14D. 15x9 放大镜网格采样与中心格 (8,5) 及边界越界检查
            var gridCenter = ColorSampler.SampleMagnifierGrid(sdrBuf, w, h, 10, 8, sdrInfo, sdrDisplay);
            Assert(gridCenter.Length == 15 * 9, "放大网格应为 15x9 = 135 格");
            int centerCellIndex = ColorSampler.MagnifierCenterRow * ColorSampler.MagnifierCols + ColorSampler.MagnifierCenterCol;
            Assert(centerCellIndex == 4 * 15 + 7, "中心格索引应对应 1-based (8,5)");
            Assert(gridCenter[centerCellIndex].HasValue && gridCenter[centerCellIndex].Value.R == 0 && gridCenter[centerCellIndex].Value.G == 128 && gridCenter[centerCellIndex].Value.B == 255,
                "中心格颜色应与采样像素严格一致");

            var gridCorner = ColorSampler.SampleMagnifierGrid(sdrBuf, w, h, 0, 0, sdrInfo, sdrDisplay);
            Assert(!gridCorner[0].HasValue, "左上角 (0,0) 采样时左上越界格应为 null");
            Assert(gridCorner[centerCellIndex].HasValue && gridCorner[centerCellIndex].Value.R == 0 && gridCorner[centerCellIndex].Value.G == 0 && gridCorner[centerCellIndex].Value.B == 0,
                "左上角 (0,0) 中心格应为纯黑");
            Assert(gridCorner[centerCellIndex + 1].HasValue && gridCorner[centerCellIndex + 1].Value.R == 255,
                "左上角 (0,0) 右侧相邻格 (1,0) 应为纯白");

            // 14E. 广色域负 scRGB 分量（如 Display P3 纯红）与半透明采样边界检查
            int idxWide = (7 * w + 7) * 4;
            hdrBuf[idxWide] = 1.2249f; hdrBuf[idxWide + 1] = -0.0421f; hdrBuf[idxWide + 2] = -0.0196f; hdrBuf[idxWide + 3] = 0.5f;
            var widePx = ColorSampler.SamplePixel(hdrBuf, w, h, 7, 7, hdrInfo, hdrDisplay);
            Assert(widePx.FormatRgbFloat32().Contains("-0.0421"), $"广色域负 scRGB 分量应精确保留: {widePx.FormatRgbFloat32()}");
            Assert(widePx.G8 == 0 && widePx.B8 == 0 && widePx.A8 == 128, $"8 位 sRGB 分量与 Alpha 夹紧异常: ({widePx.R8},{widePx.G8},{widePx.B8},{widePx.A8})");
            Assert(widePx.LuminanceNits >= 0.0, "亮度值不应为负");

            // 14F. HDR 放大镜线性采样与 Win2D FP16 / SDR 渲染管线定量验证
            const int mw = 16, mh = 16;
            float[] magSrc = new float[mw * mh * 4];
            for (int p = 0; p < mw * mh; p++)
            {
                magSrc[p * 4] = 0.5f; magSrc[p * 4 + 1] = 0.5f; magSrc[p * 4 + 2] = 0.5f; magSrc[p * 4 + 3] = 1.0f;
            }
            // 中心 (8,8): 1000 nits HDR 高光 (12.5)
            int mCenter = (8 * mw + 8) * 4;
            magSrc[mCenter] = 12.5f; magSrc[mCenter + 1] = 12.5f; magSrc[mCenter + 2] = 12.5f; magSrc[mCenter + 3] = 1.0f;
            // 右邻 (9,8): Display P3 广色域负分量纯红
            int mWide = (8 * mw + 9) * 4;
            magSrc[mWide] = 1.2249f; magSrc[mWide + 1] = -0.0421f; magSrc[mWide + 2] = -0.0196f; magSrc[mWide + 3] = 1.0f;
            // 左邻 (7,8): 半透明 HDR 红
            int mTrans = (8 * mw + 7) * 4;
            magSrc[mTrans] = 2.0f; magSrc[mTrans + 1] = 0.0f; magSrc[mTrans + 2] = 0.0f; magSrc[mTrans + 3] = 0.5f;

            float[] linCenter = ColorSampler.BuildMagnifierWorkingLinearBuffer(magSrc, mw, mh, 8, 8, hdrInfo, hdrDisplay);
            int cCell = (ColorSampler.MagnifierCenterRow * ColorSampler.MagnifierCols + ColorSampler.MagnifierCenterCol) * 4;
            AssertNear(linCenter[cCell], 12.5, 1e-4, "14F 放大镜中心格应保留 1000 nits (12.5) 不截断");
            AssertNear(linCenter[cCell + 4 + 1], -0.0421, 1e-4, "14F 放大镜广色域格应保留负 scRGB 分量");
            AssertNear(linCenter[cCell - 4 + 3], 1.0, 1e-4, "14F 放大镜半透明格合成棋盘格后 Alpha 应为 1.0");
            Assert(linCenter[cCell - 4] > 1.0f, "14F 放大镜半透明 HDR 红格合成棋盘格后 R 仍应 > 1.0");

            float[] linCorner = ColorSampler.BuildMagnifierWorkingLinearBuffer(magSrc, mw, mh, 0, 0, hdrInfo, hdrDisplay);
            AssertNear(linCorner[3], 1.0, 1e-4, "14F 越界格暗灰棋盘 Alpha 应为 1.0");
            Assert(linCorner[0] > 0.0f && linCorner[0] < 0.5f, $"14F 越界格暗灰棋盘亮度异常: {linCorner[0]}");

            // HDR 屏 (200 / 1000 nits) FP16 离线渲染验证
            using (var magHdrRt = ColorPickerMagnifierRenderer.RenderMagnifierOffline(
                _device, linCenter, hdrInfo, hdrDisplay, DirectXPixelFormat.R16G16B16A16Float))
            {
                Assert((int)magHdrRt.SizeInPixels.Width == ColorPickerMagnifierRenderer.CanvasWidth &&
                       (int)magHdrRt.SizeInPixels.Height == ColorPickerMagnifierRenderer.CanvasHeight,
                    "14F HDR 放大镜输出尺寸应为 226x136");
                float[] outHdr = ColorMath.UnpackFp16PremulToLinearStraight(
                    magHdrRt.GetPixelBytes(), ColorPickerMagnifierRenderer.CanvasWidth, ColorPickerMagnifierRenderer.CanvasHeight);
                int outW = ColorPickerMagnifierRenderer.CanvasWidth;
                // 中心格像素 (106+7, 61+7) = (113, 68)
                int pxCenter = (68 * outW + 113) * 4;
                AssertNear(outHdr[pxCenter], 12.5, 0.05, "14F HDR 放大镜中心格 FP16 应真实呈现 1000 nits (12.5)");
                AssertNear(outHdr[pxCenter + 3], 1.0, 0.01, "14F HDR 放大镜中心格 Alpha 应为 1.0");
                // 分隔线缝隙 (0, 0) 与 (15, 68) 应透明露出底层 #808080 网格线
                AssertNear(outHdr[3], 0.0, 0.01, "14F HDR 放大镜左上分隔线 Alpha 应为 0");
                AssertNear(outHdr[(68 * outW + 15) * 4 + 3], 0.0, 0.01, "14F HDR 放大镜列间分隔线 Alpha 应为 0");
            }

            // SDR 屏 BGRA8 离线渲染验证（ToneMap + 透明分隔线）
            using (var magSdrRt = ColorPickerMagnifierRenderer.RenderMagnifierOffline(
                _device, linCenter, hdrInfo, sdrDisplay, DirectXPixelFormat.B8G8R8A8UIntNormalized))
            {
                byte[] outSdr = magSdrRt.GetPixelBytes();
                int outW = ColorPickerMagnifierRenderer.CanvasWidth;
                int pxCenter = (68 * outW + 113) * 4;
                Assert(outSdr[pxCenter + 3] == 255, "14F SDR 放大镜中心格 Alpha 应为 255");
                Assert(outSdr[pxCenter] > 230 && outSdr[pxCenter + 1] > 230 && outSdr[pxCenter + 2] > 230,
                    $"14F SDR 放大镜 1000nits 高光经 ToneMap 应接近白色，实际 ({outSdr[pxCenter + 2]},{outSdr[pxCenter + 1]},{outSdr[pxCenter]})");
                Assert(outSdr[3] == 0 && outSdr[(68 * outW + 15) * 4 + 3] == 0, "14F SDR 放大镜分隔线 Alpha 应为 0");
            }

            // PreviewSdrLayer = true 渲染验证
            using (var magSdrLayerRt = ColorPickerMagnifierRenderer.RenderMagnifierOffline(
                _device, linCenter, hdrInfo, hdrDisplay, DirectXPixelFormat.R16G16B16A16Float, previewSdrLayer: true))
            {
                float[] outPreviewSdr = ColorMath.UnpackFp16PremulToLinearStraight(
                    magSdrLayerRt.GetPixelBytes(), ColorPickerMagnifierRenderer.CanvasWidth, ColorPickerMagnifierRenderer.CanvasHeight);
                int outW = ColorPickerMagnifierRenderer.CanvasWidth;
                int pxLeftBg = (10 * outW + 10) * 4; // 工作空间 0.5 灰在 SDR 相对亮度模式下按 200/80=2.5 倍缩放为 1.25
                AssertNear(outPreviewSdr[pxLeftBg], 1.25, 0.05, "14F 预览 SDR 层模式下放大镜应按 SDR 相对亮度渲染");
            }

            // 14G. 颜色详情窗口顶部 HDR 色块预览定量验证
            var swatchHdrOpaque = new SampledPixelInfo { LinearR = 12.5f, LinearG = 12.5f, LinearB = 12.5f, Alpha = 1.0f };
            using (var swHdrRt = ColorPickerSwatchRenderer.RenderSwatchOffline(
                _device, swatchHdrOpaque, 32, 32, hdrInfo, hdrDisplay, DirectXPixelFormat.R16G16B16A16Float))
            {
                float[] swOut = ColorMath.UnpackFp16PremulToLinearStraight(swHdrRt.GetPixelBytes(), 32, 32);
                int cIdx = (16 * 32 + 16) * 4;
                AssertNear(swOut[cIdx], 12.5, 0.05, "14G HDR 色块中心 FP16 应真实呈现 1000 nits (12.5)");
                AssertNear(swOut[cIdx + 3], 1.0, 0.01, "14G HDR 色块 Alpha 应为 1.0");
            }

            var swatchHdrSemi = new SampledPixelInfo { LinearR = 4.0f, LinearG = 0.0f, LinearB = 0.0f, Alpha = 0.5f };
            using (var swSemiRt = ColorPickerSwatchRenderer.RenderSwatchOffline(
                _device, swatchHdrSemi, 32, 32, hdrInfo, hdrDisplay, DirectXPixelFormat.R16G16B16A16Float))
            {
                float[] swSemiOut = ColorMath.UnpackFp16PremulToLinearStraight(swSemiRt.GetPixelBytes(), 32, 32);
                int lightTile = (2 * 32 + 2) * 4;
                int darkTile = (2 * 32 + 10) * 4;
                AssertNear(swSemiOut[lightTile + 3], 1.0, 0.01, "14G 半透明 HDR 色块亮棋盘格 Alpha 应为 1.0");
                AssertNear(swSemiOut[darkTile + 3], 1.0, 0.01, "14G 半透明 HDR 色块暗棋盘格 Alpha 应为 1.0");
                Assert(swSemiOut[lightTile] > 2.0f, "14G 半透明 HDR 红色块 R 应保留 > 2.0 高光");
                Assert(swSemiOut[lightTile + 1] > swSemiOut[darkTile + 1] + 0.1f, "14G 半透明色块应呈现明显棋盘格明暗差");
            }

            using (var swSdrRt = ColorPickerSwatchRenderer.RenderSwatchOffline(
                _device, swatchHdrOpaque, 32, 32, hdrInfo, sdrDisplay, DirectXPixelFormat.B8G8R8A8UIntNormalized))
            {
                byte[] swSdrOut = swSdrRt.GetPixelBytes();
                int cIdx = (16 * 32 + 16) * 4;
                Assert(swSdrOut[cIdx + 3] == 255 && swSdrOut[cIdx] > 230 && swSdrOut[cIdx + 1] > 230 && swSdrOut[cIdx + 2] > 230,
                    "14G SDR 屏色块 1000nits 高光经 ToneMap 应接近白色");
            }

            // 14H. 双 8 位取色峰值模式（系统 SDR 亮度峰值 vs 80 尼特峰值）与 Tab 切换定量验证
            var origPeakMode = ColorPickerPreferences.CurrentPeakMode;
            try
            {
                Assert(origPeakMode == SdrColorPeakMode.SystemSdrWhite, "14H 默认取色峰值模式应为 SystemSdrWhite");
                Assert(ColorPickerPreferences.CycleNextPeakMode() == SdrColorPeakMode.Peak80Nits, "14H 按 Tab 应切换到 Peak80Nits");
                Assert(ColorPickerPreferences.CycleNextPeakMode() == SdrColorPeakMode.SystemSdrWhite, "14H 再按 Tab 应切回 SystemSdrWhite");

                var hdr160Display = DisplayColorState.CreateSimulatedHdr(160f, 1000f);
                // 80 nits 亮蓝像素 scRGB = (0.0, 0.5, 1.0)
                var pxSysSdr = ColorSampler.CreateSampleFromLinearPixel(
                    5, 6, 0.0f, 0.5f, 1.0f, 1.0f, hdrInfo, hdr160Display, previewSdrLayer: false, SdrColorPeakMode.SystemSdrWhite);
                var px80Peak = ColorSampler.CreateSampleFromLinearPixel(
                    5, 6, 0.0f, 0.5f, 1.0f, 1.0f, hdrInfo, hdr160Display, previewSdrLayer: false, SdrColorPeakMode.Peak80Nits);

                // 系统 SDR 亮度 (160 nits) 作为峰值 -> 归一化线性 (0, 0.25, 0.5) -> sRGB (0, 137, 188)
                Assert(pxSysSdr.R8 == 0 && Math.Abs(pxSysSdr.G8 - 137) <= 1 && Math.Abs(pxSysSdr.B8 - 188) <= 1,
                    $"14H 系统 SDR 亮度(160nits)峰值下 8 位 RGB 异常: {pxSysSdr.FormatRgb8Decimal()}");
                // 80 nits 峰值 -> 归一化线性 (0, 0.5, 1.0) -> sRGB (0, 188, 255)
                Assert(px80Peak.R8 == 0 && Math.Abs(px80Peak.G8 - 188) <= 1 && px80Peak.B8 == 255,
                    $"14H 80 尼特峰值下 8 位 RGB 异常: {px80Peak.FormatRgb8Decimal()}");
                Assert(pxSysSdr.FormatRgb8Hex() != px80Peak.FormatRgb8Hex(), "14H 两种峰值模式产出的 8 位色值应明确不同");
                Assert(pxSysSdr.FormatHsv8() != px80Peak.FormatHsv8() && pxSysSdr.FormatHsl8() != px80Peak.FormatHsl8(),
                    "14H 两种峰值模式产出的 HSV/HSL 应随 8 位色值联动更新");
                // 物理亮度与 32 位 scRGB 浮点应保持不变
                Assert(pxSysSdr.FormatRgbFloat32() == "0.0,0.5,1.0" && px80Peak.FormatRgbFloat32() == "0.0,0.5,1.0",
                    "14H 切换 8 位峰值模式不应改变 32 位浮点 scRGB 值");
                AssertNear(pxSysSdr.LuminanceNits, px80Peak.LuminanceNits, 1e-4, "14H 切换 8 位峰值模式不应改变物理亮度");

                // 14I. HDR / 纯 SDR 8-bit 色块渲染模式与双预览块定量验证
                // 120 nits 亮蓝像素 scRGB = (0.0, 0.75, 1.5)
                var sample120Sys = ColorSampler.CreateSampleFromLinearPixel(
                    3, 4, 0.0f, 0.75f, 1.5f, 1.0f, hdrInfo, hdr160Display, previewSdrLayer: false, SdrColorPeakMode.SystemSdrWhite);
                var sample120Peak80 = ColorSampler.CreateSampleFromLinearPixel(
                    3, 4, 0.0f, 0.75f, 1.5f, 1.0f, hdrInfo, hdr160Display, previewSdrLayer: false, SdrColorPeakMode.Peak80Nits);

                // 左侧 HDR 色块（FP16）：真实保留 B = 1.5 > 1.0 高光
                using (var leftHdrRt = ColorPickerSwatchRenderer.RenderSwatchOffline(
                    _device, sample120Sys, 24, 24, hdrInfo, hdr160Display, DirectXPixelFormat.R16G16B16A16Float, false, SwatchRenderMode.Hdr))
                {
                    float[] leftOut = ColorMath.UnpackFp16PremulToLinearStraight(leftHdrRt.GetPixelBytes(), 24, 24);
                    int idx = (12 * 24 + 12) * 4;
                    AssertNear(leftOut[idx + 2], 1.5, 0.05, "14I 左侧 HDR 色块应保留 B=1.5 (>1.0) 高光");
                }

                // 右侧 SDR 色块（BGRA8）：随单选框模式显示不同 8 位 SDR 颜色
                using (var rightSysRt = ColorPickerSwatchRenderer.RenderSwatchOffline(
                    _device, sample120Sys, 24, 24, hdrInfo, hdr160Display, DirectXPixelFormat.B8G8R8A8UIntNormalized, false, SwatchRenderMode.Sdr8Bit))
                using (var right80Rt = ColorPickerSwatchRenderer.RenderSwatchOffline(
                    _device, sample120Peak80, 24, 24, hdrInfo, hdr160Display, DirectXPixelFormat.B8G8R8A8UIntNormalized, false, SwatchRenderMode.Sdr8Bit))
                {
                    byte[] outSys = rightSysRt.GetPixelBytes();
                    byte[] out80 = right80Rt.GetPixelBytes();
                    int idx = (12 * 24 + 12) * 4;
                    Assert(outSys[idx + 3] == 255 && outSys[idx + 2] == sample120Sys.R8 && outSys[idx + 1] == sample120Sys.G8 && outSys[idx] == sample120Sys.B8,
                        $"14I 系统 SDR 模式右侧色块应精确匹配 8 位色值: expected={sample120Sys.FormatRgb8Decimal()}");
                    Assert(out80[idx + 3] == 255 && out80[idx + 2] == sample120Peak80.R8 && out80[idx + 1] == sample120Peak80.G8 && out80[idx] == sample120Peak80.B8,
                        $"14I 80nits 模式右侧色块应精确匹配 8 位色值: expected={sample120Peak80.FormatRgb8Decimal()}");
                    Assert(out80[idx] > outSys[idx] + 20 && out80[idx + 1] > outSys[idx + 1] + 40,
                        "14I 两种峰值模式下的右侧 SDR 预览色块应呈现明显亮度差异");
                }

                // 半透明 SDR 8-bit 棋盘格验证
                var semiSdr = ColorSampler.CreateSampleFromLinearPixel(
                    1, 1, 0.0f, 0.0f, 2.0f, 0.5f, hdrInfo, hdr160Display, previewSdrLayer: false, SdrColorPeakMode.SystemSdrWhite);
                using (var semiSdrRt = ColorPickerSwatchRenderer.RenderSwatchOffline(
                    _device, semiSdr, 24, 24, hdrInfo, hdr160Display, DirectXPixelFormat.B8G8R8A8UIntNormalized, false, SwatchRenderMode.Sdr8Bit))
                {
                    byte[] semiOut = semiSdrRt.GetPixelBytes();
                    int lightIdx = (2 * 24 + 2) * 4;
                    int darkIdx = (2 * 24 + 10) * 4;
                    Assert(semiOut[lightIdx + 3] == 255 && semiOut[darkIdx + 3] == 255, "14I 半透明 SDR 色块合成棋盘格后 Alpha 应为 255");
                    Assert(semiOut[lightIdx + 2] > semiOut[darkIdx + 2] + 10, "14I 半透明 SDR 色块应呈现明显 8px 棋盘格明暗差");
                }
            }
            finally
            {
                ColorPickerPreferences.CurrentPeakMode = origPeakMode;
            }

            // 14J. 调整选区大小时放大镜选区像素边界高亮坐标定量验证
            var bRight = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                centerPx: 200, centerPy: 150, new Rect(100, 100, 100, 100), imageWidth: 1000, imageHeight: 1000);
            Assert(!bRight.HasLeft && bRight.HasRight && !bRight.HasTop && !bRight.HasBottom, "14J 仅右边界应在放大镜视野内");
            AssertNear(bRight.RightEdge.X, 104.5, 1e-4, "14J 右边界 X 坐标");
            AssertNear(bRight.RightEdge.Width, 2.0, 1e-4, "14J 右边界线宽");
            AssertNear(bRight.RightEdge.Y, 0.0, 1e-4, "14J 右边界顶边夹紧");
            AssertNear(bRight.RightEdge.Height, 136.0, 1e-4, "14J 右边界贯穿全高");

            var bCorner = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                centerPx: 200, centerPy: 200, new Rect(100, 100, 100, 100), imageWidth: 1000, imageHeight: 1000);
            Assert(!bCorner.HasLeft && bCorner.HasRight && !bCorner.HasTop && bCorner.HasBottom, "14J 右下角仅右/下边界可见");
            AssertNear(bCorner.RightEdge.Height, 61.5, 1e-4, "14J 右下角右边垂直跨度应闭合转角");
            AssertNear(bCorner.BottomEdge.Width, 106.5, 1e-4, "14J 右下角下边水平跨度应闭合转角");

            var bTiny = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                centerPx: 101, centerPy: 101, new Rect(100, 100, 3, 3), imageWidth: 1000, imageHeight: 1000);
            Assert(bTiny.HasLeft && bTiny.HasRight && bTiny.HasTop && bTiny.HasBottom, "14J 3x3 小选区四边全可见");
            AssertNear(bTiny.RightEdge.X - bTiny.LeftEdge.X, 45.0, 1e-4, "14J 3x3 小选区左右边间距应为 3*15=45");
            AssertNear(bTiny.BottomEdge.Y - bTiny.TopEdge.Y, 45.0, 1e-4, "14J 3x3 小选区上下边间距应为 3*15=45");

            var bOutside = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                centerPx: 500, centerPy: 500, new Rect(0, 0, 10, 10), imageWidth: 1000, imageHeight: 1000);
            Assert(!bOutside.HasAny, "14J 视野外选区不应生成任何边界");

            var bOrigin = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                centerPx: 0, centerPy: 0, new Rect(0, 0, 50, 50), imageWidth: 1000, imageHeight: 1000);
            Assert(bOrigin.HasLeft && bOrigin.HasTop && !bOrigin.HasRight && !bOrigin.HasBottom, "14J 原点选区仅左/上边界可见");
            Assert(bOrigin.LeftEdge.X >= 0 && bOrigin.LeftEdge.Y >= 0 &&
                   bOrigin.TopEdge.X >= 0 && bOrigin.TopEdge.Y >= 0, "14J 原点边界坐标应安全夹紧非负");

            // 14J-2. 抓手按下与调整选区大小时中心像素始终落在选区内并紧贴活动边界
            ColorPickerMagnifierRenderer.ComputeSelectionResizeSamplePixel(
                207, 206, new Rect(100, 100, 100, 100), 1000, 1000,
                pinLeftEdge: false, pinRightEdge: true, pinTopEdge: false, pinBottomEdge: true,
                out int brPx, out int brPy);
            Assert(brPx == 199 && brPy == 199, $"14J-2 右下角抓手偏外按下采样应锁定(199,199)，实际({brPx},{brPy})");
            var bBrPinned = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                brPx, brPy, new Rect(100, 100, 100, 100), 1000, 1000);
            Assert(bBrPinned.HasRight && bBrPinned.HasBottom, "14J-2 右下角锁定后右/下边界应贴合中心格");
            AssertNear(bBrPinned.RightEdge.X, 119.5, 1e-4, "14J-2 右边界应紧贴中心格右缘");
            AssertNear(bBrPinned.BottomEdge.Y, 74.5, 1e-4, "14J-2 下边界应紧贴中心格下缘");

            ColorPickerMagnifierRenderer.ComputeSelectionResizeSamplePixel(
                94, 150, new Rect(100, 100, 100, 100), 1000, 1000,
                pinLeftEdge: true, pinRightEdge: false, pinTopEdge: false, pinBottomEdge: false,
                out int lPx, out int lPy);
            Assert(lPx == 100 && lPy == 150, $"14J-2 左边偏外按下采样应锁定(100,150)，实际({lPx},{lPy})");
            var bLeftPinned = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                lPx, lPy, new Rect(100, 100, 100, 100), 1000, 1000);
            Assert(bLeftPinned.HasLeft && Math.Abs(bLeftPinned.LeftEdge.X - 104.5) < 1e-4, "14J-2 左边界应紧贴中心格左缘");

            ColorPickerMagnifierRenderer.ComputeSelectionResizeSamplePixel(
                80, 95, new Rect(100, 100, 100, 100), 1000, 1000,
                pinLeftEdge: false, pinRightEdge: false, pinTopEdge: true, pinBottomEdge: false,
                out int tPx, out int tPy);
            Assert(tPx == 100 && tPy == 100, $"14J-2 上边偏外按下且水平超界采样应夹紧(100,100)，实际({tPx},{tPy})");
            var bTopPinned = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                tPx, tPy, new Rect(100, 100, 100, 100), 1000, 1000);
            Assert(bTopPinned.HasTop && Math.Abs(bTopPinned.TopEdge.Y - 59.5) < 1e-4, "14J-2 上边界应紧贴中心格上缘");

            ColorPickerMagnifierRenderer.ComputeSelectionResizeSamplePixel(
                200, 200, new Rect(100, 100, 1, 1), 1000, 1000,
                pinLeftEdge: false, pinRightEdge: true, pinTopEdge: false, pinBottomEdge: true,
                out int onePx, out int onePy);
            Assert(onePx == 100 && onePy == 100, "14J-2 1x1 选区采样恒为中心(100,100)");
            var bOne = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                onePx, onePy, new Rect(100, 100, 1, 1), 1000, 1000);
            Assert(bOne.HasLeft && bOne.HasRight && bOne.HasTop && bOne.HasBottom, "14J-2 1x1 选区四边应全可见");
            AssertNear(bOne.LeftEdge.X, 104.5, 1e-4, "14J-2 1x1 左缘");
            AssertNear(bOne.RightEdge.X, 119.5, 1e-4, "14J-2 1x1 右缘");
            AssertNear(bOne.TopEdge.Y, 59.5, 1e-4, "14J-2 1x1 上缘");
            AssertNear(bOne.BottomEdge.Y, 74.5, 1e-4, "14J-2 1x1 下缘");

            // 14K. 取色器放大镜动态倍率（8× / 14× / 20×）离线渲染尺寸、选区边界对齐与小窗口文字自适应排版验证
            int[] testScales = { 8, 14, 20 };
            for (int si = 0; si < testScales.Length; si++)
            {
                int sc = testScales[si];
                int expectedW = ColorPickerMagnifierRenderer.ComputeCanvasWidth(sc);
                int expectedH = ColorPickerMagnifierRenderer.ComputeCanvasHeight(sc);
                int expectedStep = sc + ColorPickerMagnifierRenderer.GridLine;
                using (var scaledRt = ColorPickerMagnifierRenderer.RenderMagnifierOffline(
                    _device, linCenter, hdrInfo, hdrDisplay, DirectXPixelFormat.R16G16B16A16Float, previewSdrLayer: false, cellSize: sc))
                {
                    Assert((int)scaledRt.SizeInPixels.Width == expectedW && (int)scaledRt.SizeInPixels.Height == expectedH,
                        $"14K {sc}× 放大镜尺寸应为 {expectedW}×{expectedH}，实际 {scaledRt.SizeInPixels.Width}×{scaledRt.SizeInPixels.Height}");
                    float[] scaledOut = ColorMath.UnpackFp16PremulToLinearStraight(scaledRt.GetPixelBytes(), expectedW, expectedH);
                    int centerOutX = ColorPickerMagnifierRenderer.GridLine + ColorSampler.MagnifierCenterCol * expectedStep + sc / 2;
                    int centerOutY = ColorPickerMagnifierRenderer.GridLine + ColorSampler.MagnifierCenterRow * expectedStep + sc / 2;
                    int centerOutIdx = (centerOutY * expectedW + centerOutX) * 4;
                    Assert(scaledOut[centerOutIdx] > 4.0f && scaledOut[centerOutIdx + 3] > 0.99f,
                        $"14K {sc}× 放大镜中心像素应保留 HDR 高光，实际 R={scaledOut[centerOutIdx]:F3}");
                    Assert(scaledOut[3] < 0.01f, $"14K {sc}× 放大镜网格线 (0,0) 应保持透明");
                }
            }

            var metrics8 = ColorPickerMagnifierRenderer.ComputeLayoutMetrics(8, includeClickDetailHint: true);
            var metrics10 = ColorPickerMagnifierRenderer.ComputeLayoutMetrics(10, includeClickDetailHint: true);
            var metrics14 = ColorPickerMagnifierRenderer.ComputeLayoutMetrics(14, includeClickDetailHint: true);
            var metrics20 = ColorPickerMagnifierRenderer.ComputeLayoutMetrics(20, includeClickDetailHint: true);
            Assert(metrics14.CanvasWidth == 226 && metrics14.CanvasHeight == 136 &&
                   metrics14.CenterBorderLeft == 105 && metrics14.CenterBorderTop == 60 && metrics14.CenterBorderSize == 16 &&
                   Math.Abs(metrics14.MainFontSize - 12.0) < 1e-6 && Math.Abs(metrics14.SubFontSize - 11.0) < 1e-6,
                "14K 默认 14× 排版与中心准星尺寸应与原常量一致");
            Assert(Math.Abs(metrics20.MainFontSize - 12.0) < 1e-6 && Math.Abs(metrics20.SubFontSize - 11.0) < 1e-6,
                "14K 大倍率 20× 文字字号应保持标准 12/11");
            Assert(metrics8.MainFontSize < metrics10.MainFontSize && metrics10.MainFontSize < 12.0 &&
                   metrics8.SubFontSize < metrics10.SubFontSize && metrics10.SubFontSize < 11.0 &&
                   metrics8.ExpectedMinOverlayHeight < metrics8.FallbackPresenterHeight,
                "14K 小倍率 8×/10× 应自动缩小文字字号且尺寸门槛自洽");

            var bScaled10 = ColorPickerMagnifierRenderer.ComputeSelectionBoundaryOverlay(
                100, 100, new Rect(100, 100, 1, 1), 1000, 1000, lineThickness: 2.0, cellSize: 10);
            Assert(bScaled10.HasLeft && bScaled10.HasRight && bScaled10.HasTop && bScaled10.HasBottom, "14K 10× 1x1 选区四边应全可见");
            AssertNear(bScaled10.LeftEdge.X, metrics10.CenterBorderLeft - 0.5, 1e-4, "14K 10× 左边界应紧贴中心格左缘");
            AssertNear(bScaled10.RightEdge.X, metrics10.CenterBorderLeft + metrics10.Step - 0.5, 1e-4, "14K 10× 右边界应紧贴中心格右缘");
            AssertNear(bScaled10.TopEdge.Y, metrics10.CenterBorderTop - 0.5, 1e-4, "14K 10× 上边界应紧贴中心格上缘");
            AssertNear(bScaled10.BottomEdge.Y, metrics10.CenterBorderTop + metrics10.Step - 0.5, 1e-4, "14K 10× 下边界应紧贴中心格下缘");

            Console.WriteLine("  14A-14K 取色器格式轮换、双峰值模式、HDR/SDR/广色域浮点与亮度、HSV/HSL、15x9 放大镜、动态倍率排版、双色块及选区边界高亮全部通过。");
        }

        #endregion

        #region 15. VectorAnnotationsTests（矩形/椭圆圆角/文字描边/箭头线段渲染、约束、擦除与 HDR/SDR 双层合成测试）

        private static void TestVectorAnnotations()
        {
            const int W = 320;
            const int H = 240;

            // 15A. 矩形：Shift 正方形约束 + 默认直角 + 圆角大小(0%~100%)与四角弧线拖动公式 + 命中检测 + 调整大小重绘线宽不变
            var sq = VectorAnnotation.ComputeConstrainedRect(50, 50, 140, 80, keepSquare: true, W, H);
            AssertNear(sq.Width, sq.Height, 1e-4, "Shift 矩形应为正方形");
            AssertNear(sq.Width, 90, 1e-4, "Shift 正方形边长");

            var rectAnn = new VectorAnnotation
            {
                Kind = AnnotationKind.Rectangle,
                X = 20, Y = 20, Width = 80, Height = 60,
                StrokeColor = Color.FromArgb(255, 255, 0, 0),
                StrokeThickness = 6f,
                IsFilled = false
            };
            AssertNear(rectAnn.CornerRadiusRatio, 0.0f, 1e-6, "矩形默认圆角比例应为 0.0（直角）");
            Assert(rectAnn.HitTestPoint(20, 50, 6), "空心矩形左边框应命中");
            Assert(!rectAnn.HitTestPoint(60, 50, 6), "空心矩形中心空白不应命中");
            Assert(rectAnn.IntersectsSegment(new Point(10, 50), new Point(30, 50), 6), "橡皮擦划过矩形边应命中");
            Assert(!rectAnn.IntersectsSegment(new Point(45, 45), new Point(75, 55), 4), "橡皮擦仅划过空心矩形内部不应命中");

            rectAnn.Width = 160;
            rectAnn.Height = 120;
            AssertNear(rectAnn.StrokeThickness, 6f, 1e-6, "矩形调整大小后线宽应保持原值");

            float ratioOut = VectorAnnotation.ComputeCornerRadiusRatioFromDrag(100, 100, inwardProjectionDelta: -25, initialRatio: 1.0f);
            AssertNear(ratioOut, 0.5f, 1e-4, "向外拖动弧线控制器应减小圆角比例至 0.5");
            float ratioClamp0 = VectorAnnotation.ComputeCornerRadiusRatioFromDrag(100, 100, inwardProjectionDelta: -200, initialRatio: 1.0f);
            AssertNear(ratioClamp0, 0.0f, 1e-4, "圆角比例下限应夹紧到 0.0");
            float ratioClamp1 = VectorAnnotation.ComputeCornerRadiusRatioFromDrag(100, 100, inwardProjectionDelta: 200, initialRatio: 0.2f);
            AssertNear(ratioClamp1, 1.0f, 1e-4, "圆角比例上限应夹紧到 1.0");

            var filledRect = new VectorAnnotation
            {
                Kind = AnnotationKind.Rectangle,
                X = 40, Y = 40, Width = 120, Height = 80,
                StrokeColor = Color.FromArgb(255, 0, 200, 0),
                StrokeThickness = 4f,
                IsFilled = true,
                CornerRadiusRatio = 0.0f
            };
            byte[] squareRectPx = RenderAnnotationsToBgra(W, H, new[] { filledRect });
            Assert(ReadAlpha(squareRectPx, W, 42, 42) > 250, "直角矩形左上角应填充不透明");

            filledRect.CornerRadiusRatio = 1.0f;
            byte[] roundedRectPx = RenderAnnotationsToBgra(W, H, new[] { filledRect });
            Assert(ReadAlpha(roundedRectPx, W, 100, 80) > 250, "圆角矩形中心应不透明");
            Assert(ReadAlpha(roundedRectPx, W, 42, 42) == 0, "圆角 100% 矩形左上角外侧应为透明");

            // 中间圆角比例 (0.5) 矩形命中边界测试
            var roundedOutlineRect = new VectorAnnotation
            {
                Kind = AnnotationKind.Rectangle,
                X = 40, Y = 40, Width = 120, Height = 80,
                StrokeColor = Color.FromArgb(255, 0, 200, 0),
                StrokeThickness = 4f,
                IsFilled = false,
                CornerRadiusRatio = 0.5f
            };
            Assert(roundedOutlineRect.HitTestPoint(100, 40, 4), "圆角 50% 矩形上直边中点应命中");
            Assert(!roundedOutlineRect.HitTestPoint(40, 40, 4), "圆角 50% 矩形外包左上顶点不应命中");
            Assert(!roundedOutlineRect.HitTestPoint(100, 80, 4), "圆角 50% 空心矩形中心空白不应命中");

            // 15B. 椭圆：Shift 正圆约束 + 标准椭圆渲染与边界命中（不受 CornerRadiusRatio 影响）
            var circleRect = VectorAnnotation.ComputeConstrainedRect(100, 100, 40, 80, keepSquare: true, W, H);
            AssertNear(circleRect.Width, circleRect.Height, 1e-4, "Shift 椭圆应为正圆");

            var ellipseAnn = new VectorAnnotation
            {
                Kind = AnnotationKind.Ellipse,
                X = 40, Y = 40, Width = 120, Height = 80,
                StrokeColor = Color.FromArgb(255, 0, 200, 0),
                StrokeThickness = 4f,
                IsFilled = true,
                CornerRadiusRatio = 0.0f // 即使传入 0，椭圆工具也应始终按标准椭圆渲染
            };
            byte[] ellipsePx = RenderAnnotationsToBgra(W, H, new[] { ellipseAnn });
            Assert(ReadAlpha(ellipsePx, W, 100, 80) > 250, "实心椭圆中心应不透明");
            Assert(ReadAlpha(ellipsePx, W, 42, 42) == 0, "标准椭圆左上角外侧应始终为透明");

            var outlineEllipse = new VectorAnnotation
            {
                Kind = AnnotationKind.Ellipse,
                X = 40, Y = 40, Width = 120, Height = 80,
                StrokeColor = Color.FromArgb(255, 0, 200, 0),
                StrokeThickness = 4f,
                IsFilled = false
            };
            Assert(outlineEllipse.HitTestPoint(100, 40, 4), "空心椭圆上顶点应命中");
            Assert(!outlineEllipse.HitTestPoint(40, 40, 4), "空心椭圆外包矩形左上顶点不应命中");
            Assert(!outlineEllipse.HitTestPoint(100, 80, 4), "空心椭圆中心空白不应命中");

            // 双色填充矩形（红边框 + 蓝填充 + 圆角）与双色填充椭圆（绿边框 + 黄填充）及 Clone 验证
            var dualRect = new VectorAnnotation
            {
                Kind = AnnotationKind.Rectangle,
                X = 40, Y = 40, Width = 120, Height = 80,
                StrokeColor = Color.FromArgb(255, 255, 0, 0),
                FillColor = Color.FromArgb(255, 0, 0, 255),
                StrokeThickness = 8f,
                IsFilled = true,
                CornerRadiusRatio = 0.25f
            };
            var dualRectClone = dualRect.Clone();
            Assert(dualRectClone.FillColor == Color.FromArgb(255, 0, 0, 255), "Clone 应完整保留 FillColor");
            byte[] dualRectPx = RenderAnnotationsToBgra(W, H, new[] { dualRect });
            int rCenter = (80 * W + 100) * 4;
            int rEdge = (40 * W + 100) * 4;
            Assert(dualRectPx[rCenter + 0] > 240 && dualRectPx[rCenter + 2] < 20, "双色圆角矩形中心应为蓝色填充");
            Assert(dualRectPx[rEdge + 2] > 240 && dualRectPx[rEdge + 0] < 20, "双色圆角矩形边框应为红色线条");

            var dualEllipse = new VectorAnnotation
            {
                Kind = AnnotationKind.Ellipse,
                X = 40, Y = 40, Width = 120, Height = 80,
                StrokeColor = Color.FromArgb(255, 0, 200, 0),
                FillColor = Color.FromArgb(255, 255, 255, 0),
                StrokeThickness = 8f,
                IsFilled = true
            };
            byte[] dualEllipsePx = RenderAnnotationsToBgra(W, H, new[] { dualEllipse });
            int eCenter = (80 * W + 100) * 4;
            int eEdge = (40 * W + 100) * 4;
            Assert(dualEllipsePx[eCenter + 2] > 240 && dualEllipsePx[eCenter + 1] > 240 && dualEllipsePx[eCenter + 0] < 20, "双色椭圆中心应为黄色填充");
            Assert(dualEllipsePx[eEdge + 1] > 180 && dualEllipsePx[eEdge + 2] < 20, "双色椭圆边框应为绿色线条");

            // 15C. 文字标注（含加粗/斜体/外描边）+ 字号缩放 + Win2D 矢量外描边渲染验证
            var textAnn = new VectorAnnotation
            {
                Kind = AnnotationKind.Text,
                X = 20, Y = 30, Width = 260, Height = 90,
                Text = "HDR文字TEST",
                FontFamily = "Microsoft YaHei UI",
                FontSize = 44f,
                StrokeColor = Color.FromArgb(255, 255, 255, 255),
                IsBold = true,
                IsItalic = true,
                HasTextOutline = true,
                TextOutlineThickness = 3.0f,
                TextOutlineColor = Color.FromArgb(255, 0, 0, 255)
            };
            var measured = VectorAnnotationRenderer.MeasureTextSize(_device, textAnn, 280f);
            Assert(measured.Width > 50 && measured.Height > 30, $"文字测量尺寸异常: {measured.Width}x{measured.Height}");
            float scaledFont = VectorAnnotation.ComputeScaledFontSize(32f, 100.0, 150.0);
            AssertNear(scaledFont, 48f, 1e-4, "文字右下角缩放字号计算");

            byte[] textPx = RenderAnnotationsToBgra(W, H, new[] { textAnn });
            int whiteTextPixels = 0, blueOutlinePixels = 0;
            for (int i = 0; i < textPx.Length; i += 4)
            {
                if (textPx[i + 3] < 200) continue;
                byte b = textPx[i], g = textPx[i + 1], r = textPx[i + 2];
                if (r > 230 && g > 230 && b > 230) whiteTextPixels++;
                else if (b > 200 && r < 40 && g < 40) blueOutlinePixels++;
            }
            Assert(whiteTextPixels > 200, $"文字填充像素不足: {whiteTextPixels}");
            Assert(blueOutlinePixels > 200, $"文字蓝色外描边像素不足: {blueOutlinePixels}");

            // 15D. 箭头和线段（Shift 45° 吸附 + 尖括号/三角镂空/三角填充 × 单向/双向/无箭头 × 圆角/尖角）
            var snapped45 = VectorAnnotation.ComputeConstrainedArrowEnd(100, 100, 180, 175, snap45Degrees: true, W, H);
            AssertNear(snapped45.X - 100, snapped45.Y - 100, 0.5, "Shift 箭头应吸附到 45° 对角线");
            var snapped0 = VectorAnnotation.ComputeConstrainedArrowEnd(100, 100, 200, 108, snap45Degrees: true, W, H);
            AssertNear(snapped0.Y, 100.0, 0.5, "Shift 箭头应吸附到 0° 水平线");

            var hollowArrow = new VectorAnnotation
            {
                Kind = AnnotationKind.Arrow,
                StartX = 40, StartY = 120, EndX = 240, EndY = 120,
                StrokeColor = Color.FromArgb(255, 255, 0, 0),
                StrokeThickness = 4f,
                ArrowHeadStyle = ArrowHeadStyle.HollowTriangle,
                ArrowDirection = ArrowDirection.Single,
                IsRounded = false
            };
            byte[] hollowPx = RenderAnnotationsToBgra(W, H, new[] { hollowArrow });
            Assert(ReadAlpha(hollowPx, W, 120, 120) > 240, "镂空箭头主干线应有绘制像素");
            Assert(ReadAlpha(hollowPx, W, 230, 120) == 0, "三角镂空箭头内部中心应保持空心不被主干穿透");

            // 粗线条 + 圆角三角镂空箭头防主干圆角帽穿透回归测试（原 headLen*0.92 会穿透到 tip - headLen + 8.4）
            var thickRoundedHollow = hollowArrow.Clone();
            thickRoundedHollow.StrokeThickness = 10f;
            thickRoundedHollow.IsRounded = true;
            // headLen = 10 * 4.2 = 42 -> 底边中心在 x = 240 - 42 = 198，底边内侧边缘在 203；x = 205 必须保持透明不被圆角线帽侵入！
            byte[] thickHollowPx = RenderAnnotationsToBgra(W, H, new[] { thickRoundedHollow });
            Assert(ReadAlpha(thickHollowPx, W, 120, 120) > 240, "粗线条圆角镂空箭头主干应存在");
            Assert(ReadAlpha(thickHollowPx, W, 205, 120) == 0, "粗线条圆角三角镂空箭头底边内侧绝不应被主干圆角线帽穿透");
            Assert(ReadAlpha(thickHollowPx, W, 218, 120) == 0, "粗线条圆角三角镂空箭头内部中心应保持完全透明");

            var filledDouble = hollowArrow.Clone();
            filledDouble.ArrowHeadStyle = ArrowHeadStyle.FilledTriangle;
            filledDouble.ArrowDirection = ArrowDirection.Double;
            filledDouble.IsRounded = true;
            byte[] filledPx = RenderAnnotationsToBgra(W, H, new[] { filledDouble });
            Assert(ReadAlpha(filledPx, W, 232, 120) > 240, "三角填充双向箭头终点内部应实心填充");
            Assert(ReadAlpha(filledPx, W, 48, 120) > 240, "三角填充双向箭头起点内部应实心填充");

            var chevronArrow = hollowArrow.Clone();
            chevronArrow.ArrowHeadStyle = ArrowHeadStyle.Chevron;
            chevronArrow.ArrowDirection = ArrowDirection.Single;
            byte[] chevronPx = RenderAnnotationsToBgra(W, H, new[] { chevronArrow });
            Assert(ReadAlpha(chevronPx, W, 120, 120) > 240, "尖括号箭头主干应存在");
            Assert(chevronArrow.IntersectsSegment(new Point(120, 100), new Point(120, 140), 6), "橡皮擦划过箭头主干应命中");

            var plainLine = hollowArrow.Clone();
            plainLine.ArrowDirection = ArrowDirection.None;
            byte[] plainPx = RenderAnnotationsToBgra(W, H, new[] { plainLine });
            Assert(ReadAlpha(plainPx, W, 120, 120) > 240, "无箭头线段主干应存在");
            Assert(ReadAlpha(plainPx, W, 230, 112) == 0, "无箭头纯线段末端翼侧不应出现箭头像素");

            // 15E. HDR 图像 GPU 预览 vs CPU 32-bit 浮点保存一致性 + Ultra HDR SDR 层原色叠加验证
            float[] hdrBase = new float[W * H * 4];
            for (int i = 0; i < hdrBase.Length; i += 4)
            {
                hdrBase[i] = 4.0f; hdrBase[i + 1] = 4.0f; hdrBase[i + 2] = 4.0f; hdrBase[i + 3] = 1.0f;
            }
            var hdrDoc = new LoadedImageDocument(
                ImageFileFormat.Jxr, W, H, hdrBase,
                new ImageColorInfo { Kind = ColorEncodingKind.ScRgbLinear, LuminanceReference = LuminanceReference.HdrAbsolute80Nits, IsHdr = true },
                _device);

            var textAnnLower = textAnn.Clone();
            textAnnLower.Y = 130;
            var annList = new List<VectorAnnotation>
            {
                new VectorAnnotation
                {
                    Kind = AnnotationKind.Rectangle,
                    X = 30, Y = 30, Width = 60, Height = 60,
                    StrokeColor = Color.FromArgb(255, 255, 0, 0),
                    IsFilled = true
                },
                textAnnLower
            };

            var simHdrDisplay = DisplayColorState.CreateSimulatedHdr(200f, 1000f);
            float expectedGain = ImageEditorPipeline.ComputeInkWhiteGain(hdrDoc.ColorInfo, simHdrDisplay);

            float[] cpuHdr = ImageEditorPipeline.CompositeInkToLinearRgba(hdrDoc, null, W, H, simHdrDisplay, _device, annList);
            int rectCenterIdx = (60 * W + 60) * 4;
            int bgIdx = (10 * W + 10) * 4;
            AssertNear(cpuHdr[rectCenterIdx], expectedGain, 0.02, "HDR 层实心红矩形 R 应按 SDR 白点增益合成");
            AssertNear(cpuHdr[rectCenterIdx + 1], 0.0f, 0.01, "HDR 层实心红矩形 G 应为 0");
            AssertNear(cpuHdr[bgIdx], 4.0f, 0.001, "HDR 底图高光区域应保持 4.0 不受截断");

            using (var gpuRt = Win2DImageRenderer.CompositeDryInkOnGpu(_device, hdrDoc.WorkingGpuBitmap, null, W, H, expectedGain, annList))
            {
                byte[] gpuFp16 = gpuRt.GetPixelBytes();
                float[] gpuLin = ColorMath.UnpackFp16PremulToLinearStraight(gpuFp16, W, H);
                AssertNear(gpuLin[rectCenterIdx], cpuHdr[rectCenterIdx], 0.02, "纯 GPU 预览 vs CPU 保存红矩形 R 一致性");
                AssertNear(gpuLin[bgIdx], 4.0f, 0.01, "纯 GPU 预览 HDR 底图高光完整性");
            }

            float[] sdrLayer = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(hdrDoc, null, W, H, _device, annList);
            AssertNear(sdrLayer[rectCenterIdx], 1.0f, 0.01, "Ultra HDR SDR 层矢量红矩形应保持精确原色 1.0");
            AssertNear(sdrLayer[rectCenterIdx + 1], 0.0f, 0.01, "Ultra HDR SDR 层矢量红矩形 G 应为 0");

            hdrDoc.Dispose();
            Console.WriteLine("  15A-15E 矩形/椭圆圆角/文字描边/箭头线段/擦除与 HDR/SDR GPU-CPU 一致性全部通过。");
        }

        private static byte[] RenderAnnotationsToBgra(int width, int height, IReadOnlyList<VectorAnnotation> annotations)
        {
            using (var rt = new CanvasRenderTarget(_device, width, height, 96.0f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    VectorAnnotationRenderer.DrawAnnotations(ds, annotations);
                }
                return rt.GetPixelBytes();
            }
        }

        private static byte ReadAlpha(byte[] bgra, int width, int x, int y)
        {
            return bgra[(y * width + x) * 4 + 3];
        }

        #endregion

        #region 16. ShortcutAndUiLogicTests（快捷键单调时钟去重、KeyUp 重置、修饰键隔离与字号边界）

        private static void TestShortcutAndUiLogic()
        {
            long fakeNow = 0;
            var dedupe = new ShortcutKeyDeduplicator(dedupeWindowMs: 40, clockMs: () => fakeNow);

            // 16A. 同一物理按下在 40ms 内经多层事件源重复送达应去重
            Assert(!dedupe.IsDuplicate(VirtualKey.C, ctrlDown: false), "首次按下 C 不应判为重复");
            dedupe.RecordHandled(VirtualKey.C, ctrlDown: false);
            fakeNow = 5;
            Assert(dedupe.IsDuplicate(VirtualKey.C, ctrlDown: false), "5ms 内同一 C 按键应去重");
            fakeNow = 39;
            Assert(dedupe.IsDuplicate(VirtualKey.C, ctrlDown: false), "39ms 内同一 C 按键应去重");
            fakeNow = 40;
            Assert(!dedupe.IsDuplicate(VirtualKey.C, ctrlDown: false), "超过 40ms 窗口后不应再判重复");

            // 16B. 40ms 内切换修饰键（C -> Ctrl+C）互不误吞
            fakeNow = 100;
            dedupe.RecordHandled(VirtualKey.C, ctrlDown: false);
            fakeNow = 110;
            Assert(!dedupe.IsDuplicate(VirtualKey.C, ctrlDown: true), "10ms 内从 C 切到 Ctrl+C 不应被误吞");
            dedupe.RecordHandled(VirtualKey.C, ctrlDown: true);
            fakeNow = 115;
            Assert(dedupe.IsDuplicate(VirtualKey.C, ctrlDown: true), "5ms 内重复 Ctrl+C 应去重");
            Assert(!dedupe.IsDuplicate(VirtualKey.C, ctrlDown: false), "5ms 内无 Ctrl 的 C 不应被 Ctrl+C 误吞");

            // 16C. KeyUp 后极短时间快速二次按下不误吞 + 左右 Shift 归一化
            fakeNow = 200;
            dedupe.RecordHandled(VirtualKey.LeftShift, ctrlDown: false);
            fakeNow = 205;
            Assert(dedupe.IsDuplicate(VirtualKey.RightShift, ctrlDown: false), "LeftShift 与 RightShift 应归一化为 Shift 去重");
            dedupe.NotifyKeyUp(VirtualKey.Shift);
            fakeNow = 210;
            Assert(!dedupe.IsDuplicate(VirtualKey.Shift, ctrlDown: false), "松开 Shift 后 5ms 再次按下不应被误吞");

            // 16D. 跨越 32 位 Environment.TickCount 最大值（2^31 - 1）不回绕
            fakeNow = (long)int.MaxValue - 10;
            dedupe.RecordHandled(VirtualKey.C, ctrlDown: true);
            fakeNow = (long)int.MaxValue + 10; // 间隔 20ms，若用 32 位 TickCount 会回绕溢出
            Assert(dedupe.IsDuplicate(VirtualKey.C, ctrlDown: true), "跨越 int.MaxValue 20ms 时 64 位单调时钟仍应准确去重");
            fakeNow = (long)int.MaxValue + 35; // 间隔 45ms
            Assert(!dedupe.IsDuplicate(VirtualKey.C, ctrlDown: true), "跨越 int.MaxValue 45ms 后应结束去重窗口");

            // 16E. Reset 清理历史状态
            dedupe.RecordHandled(VirtualKey.Escape, ctrlDown: false);
            Assert(dedupe.IsDuplicate(VirtualKey.Escape, ctrlDown: false), "Reset 前同毫秒应去重");
            dedupe.Reset();
            Assert(!dedupe.IsDuplicate(VirtualKey.Escape, ctrlDown: false), "Reset 后不应再判重复");

            // 16F. 文字右下角缩放字号全范围 [8, 400] 与滑块范围一致
            AssertNear(VectorAnnotation.ComputeScaledFontSize(32f, 100.0, 5.0), 8.0f, 1e-4, "字号下限应夹紧到 8 px");
            AssertNear(VectorAnnotation.ComputeScaledFontSize(100f, 100.0, 260.0), 260.0f, 1e-4, "260 px 大字号不应被 200 截断");
            AssertNear(VectorAnnotation.ComputeScaledFontSize(100f, 100.0, 600.0), 400.0f, 1e-4, "字号上限应夹紧到 400 px");

            // 16G. 键盘缩放键位识别、等比步进/100%吸附/边界夹紧与视口中心锚点保持
            Assert(ZoomHelper.IsZoomInKey(ZoomHelper.OemPlusKey) && ZoomHelper.IsZoomInKey(VirtualKey.Add), "16G 应识别主键盘+/=与小键盘+");
            Assert(ZoomHelper.IsZoomOutKey(ZoomHelper.OemMinusKey) && ZoomHelper.IsZoomOutKey(VirtualKey.Subtract), "16G 应识别主键盘-与小键盘-");
            Assert(ZoomHelper.IsZoomResetKey(VirtualKey.Number0) && ZoomHelper.IsZoomResetKey(VirtualKey.NumberPad0), "16G 应识别主键盘0与小键盘0");
            Assert(!ZoomHelper.IsZoomInKey(VirtualKey.C) && !ZoomHelper.IsZoomOutKey(VirtualKey.Z) && !ZoomHelper.IsZoomResetKey(VirtualKey.Y), "16G 不应误识别无关按键");

            AssertNear(ZoomHelper.ComputeNextZoomFactor(1.0f, +1, 0.1f, 5.0f), 1.2f, 1e-4, "16G 1.0 放大一步应为 1.2");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(1.2f, -1, 0.1f, 5.0f), 1.0f, 1e-4, "16G 1.2 缩小一步应吸附 1.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(0.95f, +1, 0.1f, 5.0f), 1.0f, 1e-4, "16G 0.95 放大应跨越吸附 1.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(1.05f, -1, 0.1f, 5.0f), 1.0f, 1e-4, "16G 1.05 缩小应跨越吸附 1.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(4.8f, +1, 0.1f, 5.0f), 5.0f, 1e-4, "16G 放大应夹紧至上限 5.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(0.11f, -1, 0.1f, 5.0f), 0.1f, 1e-4, "16G 缩小应夹紧至下限 0.1");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(2.75f, 0, 0.1f, 5.0f), 1.0f, 1e-4, "16G 重置应回到 1.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(0.99999994f, +1, 0.1f, 5.0f), 1.2f, 1e-4, "16G 0.99999994f 放大不得误吸回 1.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(0.998f, +1, 0.1f, 5.0f), 1.2f, 1e-4, "16G 0.998f 放大不得误吸回 1.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(1.0000001f, -1, 0.1f, 5.0f), 1.0f / 1.2f, 1e-4, "16G 1.0000001f 缩小不得误吸回 1.0");
            AssertNear(ZoomHelper.ComputeNextZoomFactor(1.002f, -1, 0.1f, 5.0f), 1.0f / 1.2f, 1e-4, "16G 1.002f 缩小不得误吸回 1.0");

            // 居中未超出视口
            ZoomHelper.ComputeViewportContentCenter(800, 600, 1280, 720, 0, 0, 1.0f, out double cX1, out double cY1);
            AssertNear(cX1, 400.0, 1e-4, "16G 未超视口内容中心 X");
            AssertNear(cY1, 300.0, 1e-4, "16G 未超视口内容中心 Y");

            // 超出视口已滚动场景：连续放大->缩小后中心内容坐标保持不变
            ZoomHelper.ComputeViewportContentCenter(2000, 1500, 1000, 600, 300, 200, 1.5f, out double cX2, out double cY2);
            float zIn = ZoomHelper.ComputeNextZoomFactor(1.5f, +1, 0.1f, 5.0f);
            ZoomHelper.ComputeOffsetsForContentCenter(2000, 1500, 1000, 600, cX2, cY2, zIn, out double oxIn, out double oyIn);
            ZoomHelper.ComputeViewportContentCenter(2000, 1500, 1000, 600, oxIn, oyIn, zIn, out double cXAfterIn, out double cYAfterIn);
            AssertNear(cXAfterIn, cX2, 1e-4, "16G 放大后视口中心内容 X 应保持不变");
            AssertNear(cYAfterIn, cY2, 1e-4, "16G 放大后视口中心内容 Y 应保持不变");

            float zOut = ZoomHelper.ComputeNextZoomFactor(zIn, -1, 0.1f, 5.0f);
            ZoomHelper.ComputeOffsetsForContentCenter(2000, 1500, 1000, 600, cXAfterIn, cYAfterIn, zOut, out double oxOut, out double oyOut);
            ZoomHelper.ComputeViewportContentCenter(2000, 1500, 1000, 600, oxOut, oyOut, zOut, out double cXAfterOut, out double cYAfterOut);
            AssertNear(cXAfterOut, cX2, 1e-4, "16G 缩小回退后视口中心内容 X 应保持不变");
            AssertNear(cYAfterOut, cY2, 1e-4, "16G 缩小回退后视口中心内容 Y 应保持不变");

            Console.WriteLine("  16A-16G 快捷键 64 位单调时钟去重/修饰键隔离/KeyUp 重置、字号边界及键盘平滑缩放逻辑全部通过。");
        }

        #endregion

        #region 17. PolishAndRegressionTests（4K 复用合成性能、编辑态描边、紧凑测量与标尺/量角器吸附精度测试）

        private static void TestPolishAndRegression()
        {
            // 17A. 4K (3840x2160) 含干荧光笔背景 + 带 3px 描边中文文字连续大字号缩放 30 帧性能基准（静态底图缓存 + 矢量局部脏区合成）
            const int kW = 3840, kH = 2160;
            var renderer = new Win2DImageRenderer(_device);
            try
            {
                using (var base4k = new CanvasRenderTarget(_device, kW, kH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
                {
                    using (var dsB = base4k.CreateDrawingSession()) dsB.Clear(Colors.Gray);

                    var hlBuilder = new InkStrokeBuilder();
                    hlBuilder.SetDefaultDrawingAttributes(new InkDrawingAttributes
                    {
                        Color = Color.FromArgb(255, 255, 255, 0),
                        Size = new Size(28, 56),
                        PenTip = PenTipShape.Rectangle,
                        IgnorePressure = true,
                        DrawAsHighlighter = true
                    });
                    var bgStrokes = new List<InkStroke>
                    {
                        hlBuilder.CreateStroke(new[] { new Point(200, 300), new Point(2400, 300) }),
                        hlBuilder.CreateStroke(new[] { new Point(200, 1200), new Point(2400, 1200) })
                    };

                    var textItem = new VectorAnnotation
                    {
                        Kind = AnnotationKind.Text,
                        X = 400, Y = 400,
                        Text = "HDR 中文描边缩放测试 ABC",
                        FontFamily = "Microsoft YaHei UI",
                        FontSize = 32f,
                        StrokeColor = Colors.White,
                        IsBold = true,
                        IsItalic = true,
                        HasTextOutline = true,
                        TextOutlineThickness = 3.0f,
                        TextOutlineColor = Colors.Black
                    };
                    var list = new List<VectorAnnotation> { textItem };

                    // 预热 2 帧（首帧建静态底图缓存 + 全图输出，第二帧验证增量路径）
                    for (int w = 0; w < 2; w++)
                    {
                        textItem.FontSize = 32f + w * 4f;
                        var sz = VectorAnnotationRenderer.MeasureTextSize(_device, textItem, 3000f);
                        textItem.Width = sz.Width; textItem.Height = sz.Height;
                        renderer.CompositeDryInkOnGpuCached(base4k, bgStrokes, kW, kH, 2.5f, list, strokesVersion: 1);
                    }

                    var sw = Stopwatch.StartNew();
                    const int frames = 30;
                    for (int f = 0; f < frames; f++)
                    {
                        textItem.FontSize = 32f + f * 7.0f; // 32px -> 235px
                        var sz = VectorAnnotationRenderer.MeasureTextSize(_device, textItem, 3000f);
                        textItem.Width = sz.Width; textItem.Height = sz.Height;
                        renderer.CompositeDryInkOnGpuCached(base4k, bgStrokes, kW, kH, 2.5f, list, strokesVersion: 1);
                    }
                    var cachedOut = renderer.CompositeDryInkOnGpuCached(base4k, bgStrokes, kW, kH, 2.5f, list, strokesVersion: 1);
                    ((CanvasRenderTarget)cachedOut).GetPixelBytes(0, 0, 1, 1);
                    sw.Stop();
                    double avgMs = sw.Elapsed.TotalMilliseconds / frames;
                    Console.WriteLine($"  17A. 4K 含干荧光笔+3px 描边中文斜体大字号(32->235px) 30 帧平均耗时: {avgMs:F2} ms/帧");
                    Assert(avgMs < 10.0, $"4K 文字缩放局部脏区合成耗时过高: {avgMs:F2} ms >= 10 ms");

                    // 缩小回 48px 再校验一次：确保上一帧 235px 大字号残留区域被完整恢复为静态底图（零残影、零裁切）
                    textItem.FontSize = 48f;
                    var szSmall = VectorAnnotationRenderer.MeasureTextSize(_device, textItem, 3000f);
                    textItem.Width = szSmall.Width; textItem.Height = szSmall.Height;
                    cachedOut = renderer.CompositeDryInkOnGpuCached(base4k, bgStrokes, kW, kH, 2.5f, list, strokesVersion: 1);

                    // 核验整幅旧脏区与周围背景逐像素差异为 0
                    using (var nonCached = Win2DImageRenderer.CompositeDryInkOnGpu(_device, base4k, bgStrokes, kW, kH, 2.5f, list))
                    {
                        byte[] b1 = ((CanvasRenderTarget)cachedOut).GetPixelBytes(150, 200, 2800, 700);
                        byte[] b2 = nonCached.GetPixelBytes(150, 200, 2800, 700);
                        int diffCount = 0;
                        for (int i = 0; i < b1.Length; i++)
                        {
                            if (Math.Abs(b1[i] - b2[i]) > 1) diffCount++;
                        }
                        Assert(diffCount == 0, $"局部脏区缓存与全图非缓存合成结果不一致，差异字节数={diffCount}");
                    }
                }
            }
            finally
            {
                renderer.Dispose();
            }

            // 17B. 编辑态文字 WYSIWYG 统一渲染与 DirectWrite 光标/选区计算验证
            const int ew = 300, eh = 120;
            var outlinedEdit = new VectorAnnotation
            {
                Kind = AnnotationKind.Text,
                X = 20, Y = 20, Width = 260, Height = 80,
                Text = "EDIT",
                FontFamily = "Microsoft YaHei UI",
                FontSize = 56f,
                StrokeColor = Colors.White,
                HasTextOutline = true,
                TextOutlineThickness = 3.0f,
                TextOutlineColor = Color.FromArgb(255, 0, 0, 255)
            };
            byte[] editPx;
            byte[] commitPx;
            using (var rt = new CanvasRenderTarget(_device, ew, eh, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    VectorAnnotationRenderer.DrawAnnotations(ds, new[] { outlinedEdit }, editingTextId: outlinedEdit.Id);
                }
                editPx = rt.GetPixelBytes();

                using (var ds = rt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    VectorAnnotationRenderer.DrawAnnotations(ds, new[] { outlinedEdit }, editingTextId: null);
                }
                commitPx = rt.GetPixelBytes();
            }
            int blueOutline = 0, whiteFill = 0, diffBytes = 0;
            for (int i = 0; i < editPx.Length; i++)
            {
                if (editPx[i] != commitPx[i]) diffBytes++;
            }
            for (int i = 0; i < editPx.Length; i += 4)
            {
                if (editPx[i + 3] < 180) continue;
                byte b = editPx[i], g = editPx[i + 1], r = editPx[i + 2];
                if (b > 200 && r < 40 && g < 40) blueOutline++;
                else if (r > 230 && g > 230 && b > 230) whiteFill++;
            }
            Assert(blueOutline > 200, $"17B 编辑态应渲染蓝色矢量外描边，实际像素={blueOutline}");
            Assert(whiteFill > 200, $"17B 编辑态应同步渲染白色内部填充（消除 RichEdit 错位），实际像素={whiteFill}");
            Assert(diffBytes == 0, $"17B 编辑态与非编辑态应逐像素完全一致（零跳动/零错位），差异字节={diffBytes}");
            Assert(Win2DImageRenderer.HasVisibleAnnotations(new[] { outlinedEdit }, outlinedEdit.Id),
                "17B HasVisibleAnnotations 对带描边编辑态非空文字应返回 true");

            var plainEdit = outlinedEdit.Clone(preserveId: true);
            plainEdit.HasTextOutline = false;
            Assert(Win2DImageRenderer.HasVisibleAnnotations(new[] { plainEdit }, plainEdit.Id),
                "17B HasVisibleAnnotations 对无描边编辑态非空文字应返回 true");

            var emptyEdit = outlinedEdit.Clone(preserveId: true);
            emptyEdit.Text = string.Empty;
            Assert(!Win2DImageRenderer.HasVisibleAnnotations(new[] { emptyEdit }, emptyEdit.Id),
                "17B HasVisibleAnnotations 对编辑态空文本应返回 false");

            // 光标与选区精确布局验证（空串、行首、行中、行尾、换行结尾新行、选区）
            var caretEmpty = VectorAnnotationRenderer.ComputeTextCaretAndSelection(_device, emptyEdit, 0, 0);
            Assert(Math.Abs(caretEmpty.CaretRect.X) < 0.5 && caretEmpty.CaretRect.Height > 20.0,
                $"17B 空串光标应位于原点且具备有效行高: X={caretEmpty.CaretRect.X}, H={caretEmpty.CaretRect.Height}");

            var caretStart = VectorAnnotationRenderer.ComputeTextCaretAndSelection(_device, plainEdit, 0, 0);
            var caretMid = VectorAnnotationRenderer.ComputeTextCaretAndSelection(_device, plainEdit, 2, 0);
            var caretEnd = VectorAnnotationRenderer.ComputeTextCaretAndSelection(_device, plainEdit, plainEdit.Text.Length, 0);
            Assert(caretStart.CaretRect.X < caretMid.CaretRect.X && caretMid.CaretRect.X < caretEnd.CaretRect.X,
                $"17B 单行光标 X 应严格递增: start={caretStart.CaretRect.X:F1}, mid={caretMid.CaretRect.X:F1}, end={caretEnd.CaretRect.X:F1}");

            var selResult = VectorAnnotationRenderer.ComputeTextCaretAndSelection(_device, plainEdit, 1, 2);
            Assert(selResult.SelectionRects.Count >= 1 && selResult.SelectionRects[0].Width > 5.0,
                $"17B 选区应返回非空高亮矩形: count={selResult.SelectionRects.Count}");

            var newlineEdit = plainEdit.Clone(preserveId: true);
            newlineEdit.Text = "EDIT\r";
            newlineEdit.Height = 160;
            var caretNewLine = VectorAnnotationRenderer.ComputeTextCaretAndSelection(_device, newlineEdit, newlineEdit.Text.Length, 0);
            Assert(caretNewLine.CaretRect.X < 1.0 && caretNewLine.CaretRect.Y > caretEnd.CaretRect.Y + 20.0,
                $"17B 结尾换行光标应位于新行行首: X={caretNewLine.CaretRect.X:F1}, Y={caretNewLine.CaretRect.Y:F1}, prevY={caretEnd.CaretRect.Y:F1}");

            // 17C. 紧凑文字测量验证（不应包含右侧 +12 / 下侧 +10 等多余不对称硬留白）
            var measureSample = new VectorAnnotation
            {
                Kind = AnnotationKind.Text,
                Text = "Test",
                FontFamily = "Microsoft YaHei UI",
                FontSize = 32f,
                HasTextOutline = false
            };
            var compactSize = VectorAnnotationRenderer.MeasureTextSize(_device, measureSample, 1000f);
            using (var fmt = VectorAnnotationRenderer.CreateTextFormat(measureSample))
            using (var layout = new Microsoft.Graphics.Canvas.Text.CanvasTextLayout(_device, "Test", fmt, 1000f, 4096f))
            {
                var lb = layout.LayoutBoundsIncludingTrailingWhitespace;
                double rawW = Math.Ceiling(Math.Max(0.0, lb.Left) + lb.Width);
                double rawH = Math.Ceiling(Math.Max(0.0, lb.Top) + lb.Height);
                Assert(Math.Abs(compactSize.Width - rawW) <= 2.0, $"17C 测量宽度应紧凑无多余右留白: measured={compactSize.Width}, raw={rawW}");
                Assert(Math.Abs(compactSize.Height - rawH) <= 2.0, $"17C 测量高度应紧凑无多余下留白: measured={compactSize.Height}, raw={rawH}");
            }

            // 17D. StencilSnapHelper 标尺（旋转 30°）与量角器（半径 180）吸附精度测试
            double angle = 30.0 * Math.PI / 180.0;
            var rulerTransform = System.Numerics.Matrix3x2.CreateRotation((float)angle) *
                                 System.Numerics.Matrix3x2.CreateTranslation(100f, 200f);
            double rulerLen = 500.0, rulerW = 80.0;
            int lockedEdge = 0;

            // 上边附近 (local 150, -6)
            var ptNearTop = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(150f, -6f), rulerTransform);
            Assert(StencilSnapHelper.TrySnapPointToRuler(ptNearTop, rulerTransform, rulerLen, rulerW, 0f, ref lockedEdge, out var snapTop),
                "17D 靠近旋转标尺上边应触发吸附");
            Assert(lockedEdge == -1, "17D 应锁定上边 (-1)");
            System.Numerics.Matrix3x2.Invert(rulerTransform, out var invRuler);
            var localSnapTop = System.Numerics.Vector2.Transform(snapTop, invRuler);
            AssertNear(localSnapTop.X, 150.0, 0.01, "17D 标尺上边吸附局部 X");
            AssertNear(localSnapTop.Y, 0.0, 0.01, "17D 标尺上边吸附局部 Y");

            // 远离标尺 (local 150, -120) 不应吸附
            lockedEdge = 0;
            var ptFarRuler = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(150f, -120f), rulerTransform);
            Assert(!StencilSnapHelper.TrySnapPointToRuler(ptFarRuler, rulerTransform, rulerLen, rulerW, 0f, ref lockedEdge, out _),
                "17D 远离标尺不应吸附");

            // 下边附近 (local 250, 88)
            lockedEdge = 0;
            var ptNearBottom = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(250f, 88f), rulerTransform);
            Assert(StencilSnapHelper.TrySnapPointToRuler(ptNearBottom, rulerTransform, rulerLen, rulerW, 0f, ref lockedEdge, out var snapBottom),
                "17D 靠近旋转标尺下边应触发吸附");
            Assert(lockedEdge == 1, "17D 应锁定下边 (1)");
            var localSnapBottom = System.Numerics.Vector2.Transform(snapBottom, invRuler);
            AssertNear(localSnapBottom.X, 250.0, 0.01, "17D 标尺下边吸附局部 X");
            AssertNear(localSnapBottom.Y, rulerW, 0.01, "17D 标尺下边吸附局部 Y");

            // 量角器（半径 180，真实 UWP InkPresenterProtractor.Transform 以包围盒左上角为原点，局部圆心为 (180, 180)）
            // 1) 未旋转姿态：若圆心在 (300, 300)，则左上角 Transform 平移至 (120, 120)
            double pRadius = 180.0;
            var protractorTransform = System.Numerics.Matrix3x2.CreateTranslation(300f - (float)pRadius, 300f - (float)pRadius);
            bool lockedArc = false;
            var ptNearArc = new System.Numerics.Vector2(300f, 300f - 190f);
            Assert(StencilSnapHelper.TrySnapPointToProtractor(ptNearArc, protractorTransform, pRadius, 0f, ref lockedArc, out var snapArc),
                "17D 靠近量角器圆弧应触发吸附");
            Assert(lockedArc, "17D 应锁定圆弧");
            AssertNear(snapArc.X, 300.0, 0.01, "17D 量角器吸附 X");
            AssertNear(snapArc.Y, 120.0, 0.01, "17D 量角器吸附 Y");

            lockedArc = false;
            var ptFarArc = new System.Numerics.Vector2(300f, 300f - 60f);
            Assert(!StencilSnapHelper.TrySnapPointToProtractor(ptFarArc, protractorTransform, pRadius, 0f, ref lockedArc, out _),
                "17D 远离量角器圆弧不应吸附");

            // 2) 绕局部圆心 (180, 180) 旋转 45° 后放置于画布中心 (300, 300)
            var protractorRotTransform =
                System.Numerics.Matrix3x2.CreateTranslation(-(float)pRadius, -(float)pRadius) *
                System.Numerics.Matrix3x2.CreateRotation((float)(Math.PI / 4.0)) *
                System.Numerics.Matrix3x2.CreateTranslation(300f, 300f);
            lockedArc = false;
            var ptNearRotArc = new System.Numerics.Vector2(300f + 190f, 300f);
            Assert(StencilSnapHelper.TrySnapPointToProtractor(ptNearRotArc, protractorRotTransform, pRadius, 0f, ref lockedArc, out var snapRotArc),
                "17D 旋转 45° 量角器右侧外弧应触发吸附");
            AssertNear(snapRotArc.X, 480.0, 0.05, "17D 旋转 45° 量角器吸附 X");
            AssertNear(snapRotArc.Y, 300.0, 0.05, "17D 旋转 45° 量角器吸附 Y");

            // 3) 精确矩形笔尖外切支撑半径验证（tip = 20 x 40）
            var hlTip = new Size(20, 40);
            var tipId = System.Numerics.Matrix3x2.Identity;

            // 3a) 水平直尺上边（外法向 (0,-1) -> 半高 20）
            lockedEdge = 0;
            var horizRuler = System.Numerics.Matrix3x2.CreateTranslation(50f, 200f);
            Assert(StencilSnapHelper.TrySnapPointToRuler(new System.Numerics.Vector2(150f, 190f), horizRuler, 400.0, 60.0, hlTip, tipId, ref lockedEdge, out var snapHorizTip),
                "17D 水平直尺上边矩形笔尖应触发吸附");
            AssertNear(snapHorizTip.X, 150.0, 0.01, "17D 水平直尺上边 X 应保持不变");
            AssertNear(snapHorizTip.Y, 180.0, 0.01, "17D 水平直尺上边 Y 应严格外偏半高 20px");

            // 3b) 竖直直尺（旋转 90°）右侧边（local Y=0 -> 世界 X=200，外法向 (+1,0) -> 半宽 10）
            lockedEdge = 0;
            var vertRuler = System.Numerics.Matrix3x2.CreateRotation((float)(Math.PI / 2.0)) *
                            System.Numerics.Matrix3x2.CreateTranslation(200f, 50f);
            Assert(StencilSnapHelper.TrySnapPointToRuler(new System.Numerics.Vector2(208f, 150f), vertRuler, 400.0, 60.0, hlTip, tipId, ref lockedEdge, out var snapVertTip),
                "17D 竖直直尺右侧边矩形笔尖应触发吸附");
            AssertNear(snapVertTip.X, 210.0, 0.02, "17D 竖直直尺右侧边 X 应严格外偏半宽 10px");
            AssertNear(snapVertTip.Y, 150.0, 0.02, "17D 竖直直尺右侧边 Y 应保持不变");

            // 3c) 45° 旋转直尺上边（外法向投影 = (10 + 20) / sqrt(2) = 15*sqrt(2) ≈ 21.213）
            lockedEdge = 0;
            var diagRuler = System.Numerics.Matrix3x2.CreateRotation((float)(Math.PI / 4.0)) *
                            System.Numerics.Matrix3x2.CreateTranslation(100f, 100f);
            var diagEdgePt = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(100f, 0f), diagRuler);
            var diagNormal = System.Numerics.Vector2.Normalize(System.Numerics.Vector2.TransformNormal(new System.Numerics.Vector2(0f, -1f), diagRuler));
            Assert(StencilSnapHelper.TrySnapPointToRuler(diagEdgePt + diagNormal * 5f, diagRuler, 400.0, 60.0, hlTip, tipId, ref lockedEdge, out var snapDiagTip),
                "17D 45° 直尺矩形笔尖应触发吸附");
            double expectedDiagDist = 15.0 * Math.Sqrt(2.0);
            double actualDiagDist = System.Numerics.Vector2.Dot(snapDiagTip - diagEdgePt, diagNormal);
            AssertNear(actualDiagDist, expectedDiagDist, 0.02, "17D 45° 直尺精确外切法向距离应为 15*sqrt(2)");

            // 3d) 旋转 45° 量角器外弧：顶部外法向 (0,-1) 外偏 20px -> Y=100；右侧外法向 (1,0) 外偏 10px -> X=490
            lockedArc = false;
            Assert(StencilSnapHelper.TrySnapPointToProtractor(new System.Numerics.Vector2(300f, 110f), protractorRotTransform, pRadius, hlTip, tipId, ref lockedArc, out var snapProtTop),
                "17D 量角器顶部外弧矩形笔尖应触发吸附");
            AssertNear(snapProtTop.X, 300.0, 0.02, "17D 量角器顶部外弧 X");
            AssertNear(snapProtTop.Y, 100.0, 0.02, "17D 量角器顶部外弧 Y 应严格外偏半高 20px");

            lockedArc = false;
            Assert(StencilSnapHelper.TrySnapPointToProtractor(new System.Numerics.Vector2(490f, 300f), protractorRotTransform, pRadius, hlTip, tipId, ref lockedArc, out var snapProtRight),
                "17D 量角器右侧外弧矩形笔尖应触发吸附");
            AssertNear(snapProtRight.X, 490.0, 0.02, "17D 量角器右侧外弧 X 应严格外偏半宽 10px");
            AssertNear(snapProtRight.Y, 300.0, 0.02, "17D 量角器右侧外弧 Y");

            // 4) Single Source of Truth：松手前预览 InkStroke 与提交干笔迹坐标严格 0 误差
            var ssotBuilder = new InkStrokeBuilder();
            ssotBuilder.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                DrawAsHighlighter = true,
                PenTip = PenTipShape.Rectangle,
                Color = Color.FromArgb(255, 255, 255, 0),
                Size = hlTip,
                IgnorePressure = true
            });
            var ssotPts = new[]
            {
                new InkPoint(new Point(snapHorizTip.X, snapHorizTip.Y), 0.5f),
                new InkPoint(new Point(snapHorizTip.X + 120.0, snapHorizTip.Y), 0.5f)
            };
            var previewStroke = ssotBuilder.CreateStrokeFromInkPoints(ssotPts, System.Numerics.Matrix3x2.Identity);
            var container = new InkStrokeContainer();
            container.AddStroke(previewStroke);
            var dryPts = container.GetStrokes()[0].GetInkPoints();
            Assert(dryPts.Count == ssotPts.Length, "17D 干笔迹点数应与预览完全一致");
            for (int i = 0; i < dryPts.Count; i++)
            {
                AssertNear(dryPts[i].Position.X, ssotPts[i].Position.X, 1e-5, $"17D SingleSource 点{i} X 零跳位");
                AssertNear(dryPts[i].Position.Y, ssotPts[i].Position.Y, 1e-5, $"17D SingleSource 点{i} Y 零跳位");
            }

            // 17E. 弯曲箭头（二次贝塞尔途径点、切线箭头、防穿透裁剪、包围盒/命中/擦除与相似变换）
            const int cw = 320, ch = 220;
            var curvedArrow = new VectorAnnotation
            {
                Kind = AnnotationKind.Arrow,
                StartX = 40, StartY = 140,
                EndX = 280, EndY = 140,
                MidX = 160, MidY = 60,
                HasCustomMidPoint = true,
                StrokeColor = Color.FromArgb(255, 255, 0, 0),
                StrokeThickness = 10f,
                ArrowHeadStyle = ArrowHeadStyle.HollowTriangle,
                ArrowDirection = ArrowDirection.Single,
                IsRounded = true
            };
            Assert(curvedArrow.IsArrowCurved(), "17E 弯曲途径点偏离直线时 IsArrowCurved 应为 true");

            Point midEval = curvedArrow.EvaluateArrowCurve(0.5);
            AssertNear(midEval.X, 160.0, 1e-4, "17E 二次贝塞尔 t=0.5 必须严格穿过途径点 MidX");
            AssertNear(midEval.Y, 60.0, 1e-4, "17E 二次贝塞尔 t=0.5 必须严格穿过途径点 MidY");

            Rect curvedBounds = curvedArrow.GetBounds();
            Assert(curvedBounds.Top <= 60.5 && curvedBounds.Bottom >= 139.5,
                $"17E 弯曲箭头包围盒应涵盖曲线顶点与端点: Top={curvedBounds.Top}, Bottom={curvedBounds.Bottom}");

            Assert(curvedArrow.HitTestPoint(160, 60, 6), "17E 命中测试应命中曲线途径点");
            Assert(!curvedArrow.HitTestPoint(160, 140, 6), "17E 命中测试不应误命中原直线中点");
            Assert(curvedArrow.IntersectsSegment(new Point(160, 40), new Point(160, 80), 6), "17E 橡皮擦划过曲线途径点应命中");
            Assert(!curvedArrow.IntersectsSegment(new Point(160, 125), new Point(160, 155), 6), "17E 橡皮擦仅划过原直线中点不应命中");

            // 渲染粗线条圆角弯曲镂空箭头：途径点不透明、原直线中点透明、镂空三角形内部零穿透
            byte[] curvedHollowPx = RenderAnnotationsToBgra(cw, ch, new[] { curvedArrow });
            Assert(ReadAlpha(curvedHollowPx, cw, 160, 60) > 240, "17E 弯曲箭头途径点处像素应不透明");
            Assert(ReadAlpha(curvedHollowPx, cw, 160, 140) == 0, "17E 原直线中点处像素应为透明");

            double cLen = curvedArrow.EstimateArrowCurveLength();
            VectorAnnotation.ComputeArrowHeadDimensions(cLen, curvedArrow.StrokeThickness, curvedArrow.ArrowDirection, out double cHeadLen, out _);
            curvedArrow.GetArrowEndTangents(out double endUx, out double endUy, out double startOutUx, out double startOutUy);

            int hollowCenterX = (int)Math.Round(curvedArrow.EndX - endUx * (cHeadLen * 0.55));
            int hollowCenterY = (int)Math.Round(curvedArrow.EndY - endUy * (cHeadLen * 0.55));
            Assert(ReadAlpha(curvedHollowPx, cw, hollowCenterX, hollowCenterY) == 0,
                $"17E 弯曲粗线圆角镂空三角形内部中心 ({hollowCenterX},{hollowCenterY}) 应保持完全透明");

            int hollowBaseInnerX = (int)Math.Round(curvedArrow.EndX - endUx * (cHeadLen - curvedArrow.StrokeThickness * 0.8));
            int hollowBaseInnerY = (int)Math.Round(curvedArrow.EndY - endUy * (cHeadLen - curvedArrow.StrokeThickness * 0.8));
            Assert(ReadAlpha(curvedHollowPx, cw, hollowBaseInnerX, hollowBaseInnerY) == 0,
                $"17E 弯曲粗线圆角镂空三角形底边内侧 ({hollowBaseInnerX},{hollowBaseInnerY}) 绝不应被圆角线帽穿透");

            // 弯曲双向实心填充箭头：头尾按切线方向均实心填充
            var curvedFilledDouble = curvedArrow.Clone();
            curvedFilledDouble.ArrowHeadStyle = ArrowHeadStyle.FilledTriangle;
            curvedFilledDouble.ArrowDirection = ArrowDirection.Double;
            byte[] curvedFilledPx = RenderAnnotationsToBgra(cw, ch, new[] { curvedFilledDouble });
            double dfLen = curvedFilledDouble.EstimateArrowCurveLength();
            VectorAnnotation.ComputeArrowHeadDimensions(dfLen, curvedFilledDouble.StrokeThickness, curvedFilledDouble.ArrowDirection, out double dfHeadLen, out _);
            curvedFilledDouble.GetArrowEndTangents(out double dEndUx, out double dEndUy, out double dStartOutUx, out double dStartOutUy);

            int fillEndX = (int)Math.Round(curvedFilledDouble.EndX - dEndUx * (dfHeadLen * 0.55));
            int fillEndY = (int)Math.Round(curvedFilledDouble.EndY - dEndUy * (dfHeadLen * 0.55));
            int fillStartX = (int)Math.Round(curvedFilledDouble.StartX - dStartOutUx * (dfHeadLen * 0.55));
            int fillStartY = (int)Math.Round(curvedFilledDouble.StartY - dStartOutUy * (dfHeadLen * 0.55));
            Assert(ReadAlpha(curvedFilledPx, cw, fillEndX, fillEndY) > 240, $"17E 弯曲双向实心箭头终点内部 ({fillEndX},{fillEndY}) 应实心填充");
            Assert(ReadAlpha(curvedFilledPx, cw, fillStartX, fillStartY) > 240, $"17E 弯曲双向实心箭头起点内部 ({fillStartX},{fillStartY}) 应实心填充");

            // Translate 同步平移 Start / Mid / End
            var movedArrow = curvedArrow.Clone();
            movedArrow.Translate(15, -10);
            Point movedMid = movedArrow.EvaluateArrowCurve(0.5);
            AssertNear(movedMid.X, 175.0, 1e-4, "17E Translate 后曲线 t=0.5 X 应精确平移");
            AssertNear(movedMid.Y, 50.0, 1e-4, "17E Translate 后曲线 t=0.5 Y 应精确平移");

            // TransformMidPointWithEndpoints 2D 相似变换保持弯曲弧度（旋转 90° 并放大 2 倍）
            VectorAnnotation.TransformMidPointWithEndpoints(
                0, 0, 100, 0, 50, -40,
                0, 0, 0, 200,
                out double tMidX, out double tMidY);
            AssertNear(tMidX, 80.0, 1e-4, "17E 相似变换后 MidX 应精确为 80");
            AssertNear(tMidY, 100.0, 1e-4, "17E 相似变换后 MidY 应精确为 100");

            // 17F. 荧光笔 0% 透明湿墨水（Pencil Opacity=0）与无损重建为干荧光笔验证
            var wetAttrs = StencilSnapHelper.CreateInvisibleWetHighlighterAttributes(Colors.Yellow, new Size(20, 40));
            Assert(wetAttrs.Kind == InkDrawingAttributesKind.Pencil, "17F 湿墨水属性应为 Pencil 类型");
            AssertNear(wetAttrs.PencilProperties.Opacity, 0.0, 1e-6, "17F 湿墨水 Opacity 必须为 0.0");

            var wetBuilder = new InkStrokeBuilder();
            wetBuilder.SetDefaultDrawingAttributes(wetAttrs);
            var wetStroke = wetBuilder.CreateStroke(new[] { new Point(20, 60), new Point(140, 60) });
            using (var wetRt = new CanvasRenderTarget(_device, 180, 120, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
            {
                using (var dsW = wetRt.CreateDrawingSession())
                {
                    dsW.Clear(Colors.Transparent);
                    dsW.DrawInk(new[] { wetStroke });
                }
                byte[] wetPx = wetRt.GetPixelBytes();
                int nonZeroAlpha = 0;
                for (int i = 3; i < wetPx.Length; i += 4)
                {
                    if (wetPx[i] > 0) nonZeroAlpha++;
                }
                Assert(nonZeroAlpha == 0, $"17F Pencil Opacity=0 湿墨水渲染必须完全透明（Alpha=0），实际非零像素={nonZeroAlpha}");
            }

            var hlTemplate = new InkDrawingAttributes
            {
                DrawAsHighlighter = true,
                PenTip = PenTipShape.Rectangle,
                Color = Color.FromArgb(255, 255, 255, 0),
                Size = new Size(20, 40),
                IgnorePressure = true,
                FitToCurve = true
            };
            var dryHl = StencilSnapHelper.ConvertWetPencilStrokeToDryHighlighter(wetStroke, hlTemplate);
            Assert(dryHl != null, "17F 干荧光笔转换结果不应为空");
            Assert(dryHl.DrawingAttributes.Kind == InkDrawingAttributesKind.Default, "17F 干荧光笔 Kind 必须恢复为 Default");
            Assert(dryHl.DrawingAttributes.DrawAsHighlighter, "17F 干荧光笔 DrawAsHighlighter 必须为 true");
            Assert(dryHl.DrawingAttributes.PenTip == PenTipShape.Rectangle, "17F 干荧光笔笔尖应为 Rectangle");
            Assert(dryHl.DrawingAttributes.Color == Color.FromArgb(255, 255, 255, 0), "17F 干荧光笔颜色应保持纯黄不透明");

            // 验证干荧光笔叠加到 HDR 4.0 白底仍保留精确 Multiply（B 通道归零，R/G 保留 4.0）
            using (var hdrTestRt = new CanvasRenderTarget(_device, 180, 120, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                float[] whiteHdr = new float[180 * 120 * 4];
                for (int i = 0; i < whiteHdr.Length; i += 4)
                {
                    whiteHdr[i] = 4.0f; whiteHdr[i + 1] = 4.0f; whiteHdr[i + 2] = 4.0f; whiteHdr[i + 3] = 1.0f;
                }
                byte[] whiteFp16 = ColorMath.PackLinearStraightToFp16Premul(whiteHdr, 180, 120);
                using (var baseBmp = CanvasBitmap.CreateFromBytes(_device, whiteFp16, 180, 120, DirectXPixelFormat.R16G16B16A16Float, 96f, CanvasAlphaMode.Premultiplied))
                using (var compRt = Win2DImageRenderer.CompositeDryInkOnGpu(_device, baseBmp, new[] { dryHl }, 180, 120, 2.5f))
                {
                    float[] compLin = ColorMath.UnpackFp16PremulToLinearStraight(compRt.GetPixelBytes(), 180, 120);
                    int centerIdx = (60 * 180 + 80) * 4;
                    AssertNear(compLin[centerIdx], 4.0, 0.05, "17F 干荧光笔@HDR4.0 R");
                    AssertNear(compLin[centerIdx + 1], 4.0, 0.05, "17F 干荧光笔@HDR4.0 G");
                    AssertNear(compLin[centerIdx + 2], 0.0, 0.05, "17F 干荧光笔@HDR4.0 B");
                }
            }

            // 17G. 铅笔渲染一致性测试：GPU 干墨水 vs CPU 保存路径（回归验证 TableTransferEffect 无双重反预乘 Bug）、
            //      实时 SourceOverLinear vs 松手干墨水零跳变、圆形笔尖 45° 标尺/量角器外切及透明度保留
            const int pW = 200, pH = 120;
            float[] pBase = new float[pW * pH * 4];
            for (int y = 0; y < pH; y++)
            {
                for (int x = 0; x < pW; x++)
                {
                    int idx = (y * pW + x) * 4;
                    if (x < 100)
                    {
                        // 左半边：1000 nits HDR 高光 (12.5)
                        pBase[idx] = 12.5f; pBase[idx + 1] = 12.5f; pBase[idx + 2] = 12.5f; pBase[idx + 3] = 1.0f;
                    }
                    else if (y < 60)
                    {
                        // 右上：深灰暗区
                        pBase[idx] = 0.02f; pBase[idx + 1] = 0.02f; pBase[idx + 2] = 0.02f; pBase[idx + 3] = 1.0f;
                    }
                    else
                    {
                        // 右下：半透明区域
                        pBase[idx] = 0.1f; pBase[idx + 1] = 0.2f; pBase[idx + 2] = 0.05f; pBase[idx + 3] = 0.5f;
                    }
                }
            }

            var pencilColors = new[]
            {
                (Name: "白", Color: Colors.White),
                (Name: "灰", Color: Color.FromArgb(255, 128, 128, 128)),
                (Name: "橙", Color: Color.FromArgb(255, 255, 128, 0)),
                (Name: "深蓝", Color: Color.FromArgb(255, 0, 64, 180))
            };
            var hdrDisplay17G = new DisplayColorState
            {
                ColorKind = Windows.Graphics.Display.AdvancedColorKind.HighDynamicRange,
                SdrWhiteLevelInNits = 200.0f,
                MaxLuminanceInNits = 1200.0f
            };
            var hdrInfo17G = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true,
                EstimatedMaxLuminanceNits = 1000.0f
            };

            double maxGpuVsCpu = 0.0;
            double maxLiveVsDry = 0.0;
            using (var pDoc = new LoadedImageDocument(ImageFileFormat.Jxr, pW, pH, pBase, hdrInfo17G, _device))
            using (var liveMaskRt = new CanvasRenderTarget(_device, pW, pH, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
            using (var liveOutRt = new CanvasRenderTarget(_device, pW, pH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            using (var dryOutRt = new CanvasRenderTarget(_device, pW, pH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                float gain17G = ImageEditorPipeline.ComputeInkWhiteGain(hdrInfo17G, hdrDisplay17G);
                foreach (var item in pencilColors)
                {
                    var pAttrs = InkDrawingAttributes.CreateForPencil();
                    pAttrs.Color = item.Color;
                    pAttrs.Size = new Windows.Foundation.Size(20, 20);
                    pAttrs.PencilProperties.Opacity = 0.7;
                    var pBuilder = new InkStrokeBuilder();
                    pBuilder.SetDefaultDrawingAttributes(pAttrs);
                    var pStroke = pBuilder.CreateStrokeFromInkPoints(
                        new[] { new InkPoint(new Point(20, 60), 0.5f), new InkPoint(new Point(180, 60), 0.5f) },
                        System.Numerics.Matrix3x2.Identity);

                    // 1) GPU 干墨水 vs CPU 保存路径
                    using (var gpuRt = Win2DImageRenderer.CompositeDryInkOnGpu(_device, pDoc.WorkingGpuBitmap, new[] { pStroke }, pW, pH, gain17G))
                    {
                        float[] gpuLin = ColorMath.UnpackFp16PremulToLinearStraight(gpuRt.GetPixelBytes(), pW, pH);
                        float[] cpuLin = ImageEditorPipeline.CompositeInkToLinearRgba(pDoc, new[] { pStroke }, pW, pH, hdrDisplay17G, _device);
                        double colorMaxErr = 0.0;
                        for (int i = 0; i < gpuLin.Length; i++)
                        {
                            double d = Math.Abs(gpuLin[i] - cpuLin[i]);
                            if (d > colorMaxErr) colorMaxErr = d;
                        }
                        if (colorMaxErr > maxGpuVsCpu) maxGpuVsCpu = colorMaxErr;
                        Assert(colorMaxErr < 0.015, $"17G 铅笔({item.Name}) GPU 干墨水 vs CPU 保存路径误差过大: {colorMaxErr:F5}");

                        // 2) 实时 SourceOverLinear RenderToSession vs 松手干墨水 RenderToSession
                        using (var dsM = liveMaskRt.CreateDrawingSession())
                        {
                            dsM.Clear(Colors.Transparent);
                            dsM.DrawInk(new[] { pStroke });
                        }
                        using (var dsLive = liveOutRt.CreateDrawingSession())
                        {
                            dsLive.Clear(Colors.Transparent);
                            Win2DImageRenderer.RenderToSession(
                                dsLive, pDoc.WorkingGpuBitmap, hdrInfo17G, hdrDisplay17G,
                                DirectXPixelFormat.R16G16B16A16Float, new Rect(0, 0, pW, pH),
                                drawCheckerboard: false, liveHighlighterMaskBgra: null,
                                liveSourceOverInkBgra: liveMaskRt, liveSourceOverWhiteGain: gain17G);
                        }
                        using (var dsDry = dryOutRt.CreateDrawingSession())
                        {
                            dsDry.Clear(Colors.Transparent);
                            Win2DImageRenderer.RenderToSession(
                                dsDry, gpuRt, hdrInfo17G, hdrDisplay17G,
                                DirectXPixelFormat.R16G16B16A16Float, new Rect(0, 0, pW, pH));
                        }

                        float[] livePx = ColorMath.UnpackFp16PremulToLinearStraight(liveOutRt.GetPixelBytes(), pW, pH);
                        float[] dryPx = ColorMath.UnpackFp16PremulToLinearStraight(dryOutRt.GetPixelBytes(), pW, pH);
                        double ldErr = 0.0;
                        float hdrPeakUnderStroke = 0.0f;
                        for (int p = 0; p < pW * pH; p++)
                        {
                            int off = p * 4;
                            for (int c = 0; c < 4; c++)
                            {
                                double d = Math.Abs(livePx[off + c] - dryPx[off + c]);
                                if (d > ldErr) ldErr = d;
                            }
                            if ((p % pW) < 100 && livePx[off] > hdrPeakUnderStroke)
                                hdrPeakUnderStroke = livePx[off];
                        }
                        if (ldErr > maxLiveVsDry) maxLiveVsDry = ldErr;
                        Assert(ldErr <= 0.015, $"17G 铅笔({item.Name}) 实时绘制 vs 松手干墨水误差过大: {ldErr:F5}");
                        Assert(hdrPeakUnderStroke > 8.0f, $"17G 铅笔({item.Name}) 不应截断 HDR 高光，peak={hdrPeakUnderStroke:F3}");
                    }
                }
            }

            // 3) 圆形笔尖在 45° 旋转标尺与量角器上的精确半径外切，及 ConvertWetStrokeToDryPencil 保留 Opacity
            var circleTip = new Windows.Foundation.Size(20, 20);
            var ruler45 = System.Numerics.Matrix3x2.CreateRotation((float)(Math.PI / 4.0)) * System.Numerics.Matrix3x2.CreateTranslation(100f, 100f);
            int pEdge = 0;
            Assert(StencilSnapHelper.TrySnapPointToRuler(
                new System.Numerics.Vector2(140f, 130f), ruler45, 300.0, 60.0, circleTip, System.Numerics.Matrix3x2.Identity, ref pEdge, out System.Numerics.Vector2 snapCircleRuler, PenTipShape.Circle),
                "17G 圆形笔尖应吸附至 45° 标尺");
            System.Numerics.Matrix3x2.Invert(ruler45, out System.Numerics.Matrix3x2 invRuler45);
            System.Numerics.Vector2 localCircleRuler = System.Numerics.Vector2.Transform(snapCircleRuler, invRuler45);
            AssertNear(Math.Abs(localCircleRuler.Y), 10.0, 0.05, "17G 圆形笔尖@45°标尺外切距离应为精确半径 10.0（非 L1 14.14）");

            var pro45 = System.Numerics.Matrix3x2.CreateRotation((float)(Math.PI / 4.0)) * System.Numerics.Matrix3x2.CreateTranslation(150f, 150f);
            bool pArc = false;
            System.Numerics.Vector2 proCenter = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(80f, 80f), pro45);
            System.Numerics.Vector2 proProbe = proCenter + new System.Numerics.Vector2(0f, -85f);
            Assert(StencilSnapHelper.TrySnapPointToProtractor(
                proProbe, pro45, 80.0, circleTip, System.Numerics.Matrix3x2.Identity, ref pArc, out System.Numerics.Vector2 snapCircleArc, PenTipShape.Circle),
                "17G 圆形笔尖应吸附至 45° 量角器外弧");
            AssertNear(System.Numerics.Vector2.Distance(snapCircleArc, proCenter), 90.0, 0.05, "17G 圆形笔尖@45°量角器圆心距应为 80+10=90.0");

            var wetPencilAttrs = StencilSnapHelper.CreateInvisibleWetInkAttributes(Colors.Orange, circleTip, ignorePressure: false, penTip: PenTipShape.Circle);
            Assert(wetPencilAttrs.Kind == InkDrawingAttributesKind.Pencil && wetPencilAttrs.PencilProperties.Opacity == 0.0, "17G 隐身湿墨水应为 Pencil Opacity=0");
            var wetPencilBuilder = new InkStrokeBuilder();
            wetPencilBuilder.SetDefaultDrawingAttributes(wetPencilAttrs);
            var wetPencilStroke = wetPencilBuilder.CreateStrokeFromInkPoints(
                new[] { new InkPoint(new Point(10, 10), 0.5f), new InkPoint(new Point(50, 10), 0.5f) },
                System.Numerics.Matrix3x2.Identity);
            var dryTpl = InkDrawingAttributes.CreateForPencil();
            dryTpl.Color = Colors.Orange;
            dryTpl.Size = circleTip;
            dryTpl.PencilProperties.Opacity = 0.65;
            var dryPencil = StencilSnapHelper.ConvertWetStrokeToDryPencil(wetPencilStroke, dryTpl);
            Assert(dryPencil.DrawingAttributes.Kind == InkDrawingAttributesKind.Pencil, "17G 干铅笔 Kind 应为 Pencil");
            AssertNear(dryPencil.DrawingAttributes.PencilProperties.Opacity, 0.65, 1e-4, "17G ConvertWetStrokeToDryPencil 应保留真实 Opacity=0.65");
            Assert(dryPencil.DrawingAttributes.PenTip == PenTipShape.Circle, "17G 干铅笔 PenTip 应为 Circle");

            Console.WriteLine($"  17G. 铅笔 4 色 GPU vs CPU 最大误差: {maxGpuVsCpu:F5}，实时 vs 松手干墨水最大误差: {maxLiveVsDry:F5}");
            Console.WriteLine("  17A-17G 4K 局部脏区合成、编辑态描边、紧凑测量、标尺/量角器吸附、弯曲箭头、透明湿墨水与铅笔一致性全部通过。");
        }

        #endregion

        #region 18. UndoRedoHistoryTests（撤销/还原历史栈、结构共享与裁剪无损回退、Shift 修饰键去重隔离）

        private static void TestUndoRedoHistory()
        {
            // 18A. UndoHistoryManager 状态机与容量上限淘汰验证
            int changedEvents = 0;
            var history = new UndoHistoryManager<EditorStateSnapshot>(maxCapacity: 3);
            history.HistoryChanged += (s, e) => changedEvents++;

            var basePixels = new ImagePixelSnapshot(100, 80, new float[100 * 80 * 4], null);
            var s0 = new EditorStateSnapshot(basePixels, 100, 80, null, null, null, "初始");
            history.Reset(s0);
            Assert(!history.CanUndo && !history.CanRedo, "18A 初始 Reset 后应不可撤销也不可还原");
            Assert(history.UndoCount == 0 && history.RedoCount == 0, "18A 初始栈计数应为 0");

            var s1 = new EditorStateSnapshot(basePixels, 100, 80, null, new[] { new VectorAnnotation { Kind = AnnotationKind.Rectangle, X = 1 } }, null, "步骤1");
            var s2 = new EditorStateSnapshot(basePixels, 100, 80, null, new[] { new VectorAnnotation { Kind = AnnotationKind.Rectangle, X = 2 } }, null, "步骤2");
            var s3 = new EditorStateSnapshot(basePixels, 100, 80, null, new[] { new VectorAnnotation { Kind = AnnotationKind.Rectangle, X = 3 } }, null, "步骤3");
            var s4 = new EditorStateSnapshot(basePixels, 100, 80, null, new[] { new VectorAnnotation { Kind = AnnotationKind.Rectangle, X = 4 } }, null, "步骤4");

            history.Push(s1);
            history.Push(s2);
            history.Push(s3);
            history.Push(s4); // 容量为 3，最旧 s0 被淘汰
            Assert(history.UndoCount == 3 && history.CanUndo && !history.CanRedo, "18A 超过容量后应保留最近 3 个可撤销快照");

            Assert(history.TryUndo(out var u1) && u1.ActionName == "步骤3", "18A 第 1 次撤销应回到步骤3");
            Assert(history.TryUndo(out var u2) && u2.ActionName == "步骤2", "18A 第 2 次撤销应回到步骤2");
            Assert(history.TryUndo(out var u3) && u3.ActionName == "步骤1", "18A 第 3 次撤销应回到步骤1");
            Assert(!history.CanUndo && !history.TryUndo(out _), "18A 到达栈底后应无法继续撤销");
            Assert(history.RedoCount == 3 && history.CanRedo, "18A 撤销 3 次后应有 3 个可还原快照");

            Assert(history.TryRedo(out var r1) && r1.ActionName == "步骤2", "18A 第 1 次还原应前进到步骤2");
            var branch = new EditorStateSnapshot(basePixels, 100, 80, null, null, null, "新分支");
            history.Push(branch);
            Assert(!history.CanRedo && history.RedoCount == 0, "18A 撤销后执行新操作应清空还原栈");
            Assert(changedEvents >= 8, $"18A HistoryChanged 应按状态变动触发，实际={changedEvents}");

            // 18B. 结构共享与裁剪无损撤销/还原验证
            const int W = 40, H = 30;
            float[] origHdr = new float[W * H * 4];
            float[] origSdr = new float[W * H * 4];
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    int idx = (y * W + x) * 4;
                    origHdr[idx] = x == 5 && y == 5 ? 12.5f : 0.5f;
                    origHdr[idx + 1] = 0.25f;
                    origHdr[idx + 2] = 0.75f;
                    origHdr[idx + 3] = 1.0f;

                    origSdr[idx] = x == 5 && y == 5 ? 0.9f : 0.2f;
                    origSdr[idx + 1] = 0.3f;
                    origSdr[idx + 2] = 0.4f;
                    origSdr[idx + 3] = 1.0f;
                }
            }
            var doc = new LoadedImageDocument(
                ImageFileFormat.Jxr, W, H, origHdr,
                new ImageColorInfo { Kind = ColorEncodingKind.ScRgbLinear, LuminanceReference = LuminanceReference.HdrAbsolute80Nits, IsHdr = true },
                _device);
            doc.SetOriginalSdrBase(origSdr);
            try
            {
                var docHistory = new UndoHistoryManager<EditorStateSnapshot>(10);
                var p0 = new ImagePixelSnapshot(doc.PixelWidth, doc.PixelHeight, doc.WorkingLinearRgba, doc.OriginalSdrBaseLinearRgba);
                docHistory.Reset(new EditorStateSnapshot(p0, W, H, null, null, doc.SdrLayerSettings, "打开"));

                // 非裁剪标注操作复用同一 ImagePixelSnapshot 引用（零像素拷贝）
                var ann = new VectorAnnotation { Kind = AnnotationKind.Rectangle, X = 10, Y = 10, Width = 10, Height = 10 };
                var snapAfterAnn = new EditorStateSnapshot(p0, W, H, null, new[] { ann }, doc.SdrLayerSettings, "画矩形");
                docHistory.Push(snapAfterAnn);
                Assert(ReferenceEquals(docHistory.Current.Pixels, p0), "18B 非裁剪操作应结构共享同一像素快照引用");

                // 原图裁剪
                ImageEditorPipeline.Crop(doc, new Rect(10, 5, 20, 15), _device);
                var pCropped = new ImagePixelSnapshot(doc.PixelWidth, doc.PixelHeight, doc.WorkingLinearRgba, doc.OriginalSdrBaseLinearRgba);
                docHistory.Push(new EditorStateSnapshot(pCropped, 20, 15, null, new[] { ann }, doc.SdrLayerSettings, "裁剪"));
                Assert(doc.PixelWidth == 20 && doc.PixelHeight == 15, "18B 裁剪后尺寸应为 20x15");

                // 撤销裁剪：应 100% 恢复原图 40x30、12.5 HDR 峰值像素与原 SDR 层
                Assert(docHistory.TryUndo(out var undoCrop), "18B 应可撤销裁剪");
                doc.UpdateWorkingPixels(undoCrop.Pixels.WorkingLinearRgba, undoCrop.Pixels.PixelWidth, undoCrop.Pixels.PixelHeight, _device);
                doc.SetOriginalSdrBase(undoCrop.Pixels.OriginalSdrBaseLinearRgba);
                Assert(doc.PixelWidth == 40 && doc.PixelHeight == 30, "18B 撤销裁剪后应恢复 40x30");
                int peakIdx = (5 * 40 + 5) * 4;
                AssertNear(doc.WorkingLinearRgba[peakIdx], 12.5, 1e-4, "18B 撤销裁剪后 HDR 12.5 峰值像素应无损恢复");
                AssertNear(doc.OriginalSdrBaseLinearRgba[peakIdx], 0.9, 1e-4, "18B 撤销裁剪后原 SDR 层像素应无损恢复");

                // 还原裁剪：应回到 20x15
                Assert(docHistory.TryRedo(out var redoCrop), "18B 应可还原裁剪");
                Assert(redoCrop.Pixels.PixelWidth == 20 && redoCrop.Pixels.PixelHeight == 15, "18B 还原裁剪后尺寸应为 20x15");
            }
            finally
            {
                doc.Dispose();
            }

            // 18C. ShortcutKeyDeduplicator 对 Ctrl+Z vs Ctrl+Shift+Z 修饰键隔离验证
            long now = 1000;
            var dedup = new ShortcutKeyDeduplicator(40, () => now);
            dedup.RecordHandled(VirtualKey.Z, ctrlDown: true, shiftDown: false);
            now += 10;
            Assert(dedup.IsDuplicate(VirtualKey.Z, ctrlDown: true, shiftDown: false), "18C 窗口内相同 Ctrl+Z 应去重");
            Assert(!dedup.IsDuplicate(VirtualKey.Z, ctrlDown: true, shiftDown: true), "18C 窗口内 Ctrl+Shift+Z 不应被 Ctrl+Z 误判重复");

            Console.WriteLine("  18A-18C 撤销/还原历史栈、结构共享与裁剪无损回退及 Shift 修饰键去重隔离全部通过。");
        }

        private static void TestLayerZOrder()
        {
            // 19A. LayerOrderHelper 合批与交错检测
            var penBuilder = new InkStrokeBuilder();
            penBuilder.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = Color.FromArgb(255, 255, 0, 0),
                Size = new Size(18, 18),
                IgnorePressure = true,
                DrawAsHighlighter = false
            });
            var hlYellowBuilder = new InkStrokeBuilder();
            hlYellowBuilder.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = Color.FromArgb(255, 255, 255, 0),
                Size = new Size(20, 20),
                PenTip = PenTipShape.Rectangle,
                IgnorePressure = true,
                DrawAsHighlighter = true
            });

            var sRed = penBuilder.CreateStroke(new[] { new Point(30, 50), new Point(210, 50) });
            var sHl1 = hlYellowBuilder.CreateStroke(new[] { new Point(30, 100), new Point(210, 100) });
            var sHl2 = hlYellowBuilder.CreateStroke(new[] { new Point(30, 110), new Point(210, 110) });

            var r1 = new VectorAnnotation { Kind = AnnotationKind.Rectangle, ZOrder = 1, X = 20, Y = 20, Width = 200, Height = 120, IsFilled = true, StrokeColor = Color.FromArgb(255, 0, 0, 255), FillColor = Color.FromArgb(255, 0, 0, 255), StrokeThickness = 2 };
            var e3 = new VectorAnnotation { Kind = AnnotationKind.Ellipse, ZOrder = 3, X = 90, Y = 30, Width = 90, Height = 100, IsFilled = true, StrokeColor = Color.FromArgb(255, 0, 255, 0), FillColor = Color.FromArgb(255, 0, 255, 0), StrokeThickness = 2 };

            // 兼容模式（无 strokeZOrders）：先全部笔迹，后全部矢量，且视为所有矢量在笔迹之上
            Assert(LayerOrderHelper.IsAllVectorsAboveAllStrokes(new[] { sRed, sHl1 }, null, new[] { r1, e3 }), "19A 兼容模式应返回 true");
            var compatBatches = LayerOrderHelper.BuildBatches(new[] { sRed, sHl1 }, null, new[] { r1, e3 });
            Assert(compatBatches.Count == 3 &&
                   compatBatches[0].Kind == CompositeBatchKind.NormalStrokes &&
                   compatBatches[1].Kind == CompositeBatchKind.HighlighterStrokes &&
                   compatBatches[2].Kind == CompositeBatchKind.VectorAnnotations,
                   "19A 兼容模式批次数或顺序错误");

            // 4 批次交错：矩形(1) -> 红笔(2) -> 椭圆(3) -> 黄荧光笔(4)
            var strokes4 = new[] { sRed, sHl1 };
            var zOrders4 = new long[] { 2, 4 };
            var anns4 = new[] { r1, e3 };
            Assert(!LayerOrderHelper.IsAllVectorsAboveAllStrokes(strokes4, zOrders4, anns4), "19A 交错顺序应返回 false");
            var interBatches = LayerOrderHelper.BuildBatches(strokes4, zOrders4, anns4);
            Assert(interBatches.Count == 4 &&
                   interBatches[0].Kind == CompositeBatchKind.VectorAnnotations &&
                   interBatches[1].Kind == CompositeBatchKind.NormalStrokes &&
                   interBatches[2].Kind == CompositeBatchKind.VectorAnnotations &&
                   interBatches[3].Kind == CompositeBatchKind.HighlighterStrokes,
                   $"19A 交错顺序应拆分为 4 批，实际 {interBatches.Count}");

            // 同色荧光笔中间夹矩形必须拆分为 3 批
            var rMid = r1.Clone();
            rMid.ZOrder = 2;
            var sandwichBatches = LayerOrderHelper.BuildBatches(new[] { sHl1, sHl2 }, new long[] { 1, 3 }, new[] { rMid });
            Assert(sandwichBatches.Count == 3 &&
                   sandwichBatches[0].Kind == CompositeBatchKind.HighlighterStrokes &&
                   sandwichBatches[1].Kind == CompositeBatchKind.VectorAnnotations &&
                   sandwichBatches[2].Kind == CompositeBatchKind.HighlighterStrokes,
                   "19A 同色荧光笔夹矩形应拆分为 3 批");

            // 连续同类型合并
            var sHl1b = hlYellowBuilder.CreateStroke(new[] { new Point(30, 120), new Point(210, 120) });
            var mergedBatches = LayerOrderHelper.BuildBatches(new[] { sHl1, sHl1b }, new long[] { 5, 6 }, new[] { r1, e3 });
            Assert(mergedBatches.Count == 2 &&
                   mergedBatches[0].Kind == CompositeBatchKind.VectorAnnotations &&
                   mergedBatches[0].Annotations.Count == 2 &&
                   mergedBatches[1].Kind == CompositeBatchKind.HighlighterStrokes &&
                   mergedBatches[1].Strokes.Count == 2,
                   "19A 连续同类型应合并为 2 批");

            // 19B. HDR / GPU 缓存 / SDR 层像素级定量校验
            const int W = 240, H = 160;
            float[] hdrPx = new float[W * H * 4];
            float[] sdrPx = new float[W * H * 4];
            for (int i = 0; i < W * H * 4; i += 4)
            {
                hdrPx[i] = 2.5f; hdrPx[i + 1] = 2.5f; hdrPx[i + 2] = 2.5f; hdrPx[i + 3] = 1.0f;
                sdrPx[i] = 0.8f; sdrPx[i + 1] = 0.8f; sdrPx[i + 2] = 0.8f; sdrPx[i + 3] = 1.0f;
            }
            var hdrDisplay = new DisplayColorState
            {
                ColorKind = Windows.Graphics.Display.AdvancedColorKind.HighDynamicRange,
                SdrWhiteLevelInNits = 200.0f,
                MaxLuminanceInNits = 1000.0f
            };
            using (var doc = new LoadedImageDocument(
                ImageFileFormat.Jxr, W, H, hdrPx,
                new ImageColorInfo { Kind = ColorEncodingKind.ScRgbLinear, LuminanceReference = LuminanceReference.HdrAbsolute80Nits, IsHdr = true },
                _device))
            using (var renderer = new Win2DImageRenderer(_device))
            {
                doc.SetOriginalSdrBase(sdrPx);
                doc.SdrLayerSettings.UseOriginalSdrBase = true;

                float[] cpuHdr = ImageEditorPipeline.CompositeInkToLinearRgba(doc, strokes4, W, H, hdrDisplay, _device, anns4, zOrders4);

                Action<float[], int, int, float, float, float, double, string> checkPx = (buf, x, y, er, eg, eb, tol, label) =>
                {
                    int idx = (y * W + x) * 4;
                    AssertNear(buf[idx], er, tol, $"{label}.R");
                    AssertNear(buf[idx + 1], eg, tol, $"{label}.G");
                    AssertNear(buf[idx + 2], eb, tol, $"{label}.B");
                };

                // 矩形(Z=1) -> 红笔(Z=2) -> 椭圆(Z=3) -> 黄荧光笔(Z=4)
                checkPx(cpuHdr, 55, 50, 2.5f, 0.0f, 0.0f, 0.05, "19B CPU 矩形+红笔(红压蓝)");
                checkPx(cpuHdr, 135, 50, 0.0f, 2.5f, 0.0f, 0.05, "19B CPU 矩形+红笔+椭圆(绿压红)");
                checkPx(cpuHdr, 55, 100, 0.0f, 0.0f, 0.0f, 0.05, "19B CPU 蓝矩形+黄荧光笔(正片叠底变黑)");
                checkPx(cpuHdr, 135, 100, 0.0f, 2.5f, 0.0f, 0.05, "19B CPU 绿椭圆+黄荧光笔(保留绿高光)");
                checkPx(cpuHdr, 55, 125, 0.0f, 0.0f, 2.5f, 0.05, "19B CPU 纯蓝矩形");

                // GPU 无缓存 vs CPU HDR
                using (var gpuNoCache = Win2DImageRenderer.CompositeDryInkOnGpu(_device, doc.WorkingGpuBitmap, strokes4, W, H, 2.5f, anns4, null, zOrders4))
                {
                    float[] gpuPx = ColorMath.UnpackFp16PremulToLinearStraight(gpuNoCache.GetPixelBytes(), W, H);
                    double maxCpuGpu = 0;
                    for (int i = 0; i < cpuHdr.Length; i++)
                    {
                        double d = Math.Abs(cpuHdr[i] - gpuPx[i]);
                        if (d > maxCpuGpu) maxCpuGpu = d;
                    }
                    Console.WriteLine($"  19B. 交错图层 CPU vs GPU 无缓存最大误差: {maxCpuGpu:F5}");
                    Assert(maxCpuGpu < 0.02, $"19B CPU vs GPU 误差过大: {maxCpuGpu:F5}");

                    // GPU 缓存（交错态） vs GPU 无缓存
                    var cachedInter = renderer.CompositeDryInkOnGpuCached(doc.WorkingGpuBitmap, strokes4, W, H, 2.5f, anns4, null, strokesVersion: 1, strokeZOrders: zOrders4);
                    float[] cachedInterPx = ColorMath.UnpackFp16PremulToLinearStraight(cachedInter.GetPixelBytes(), W, H);
                    double maxCacheDiff = 0;
                    for (int i = 0; i < gpuPx.Length; i++)
                    {
                        double d = Math.Abs(gpuPx[i] - cachedInterPx[i]);
                        if (d > maxCacheDiff) maxCacheDiff = d;
                    }
                    Assert(maxCacheDiff < 0.001, $"19B GPU 缓存(交错) vs 无缓存误差过大: {maxCacheDiff:F5}");
                }

                // 从交错态切回非交错态（全部矢量 > 全部笔迹），验证零残留缓存
                var rTop = r1.Clone(); rTop.ZOrder = 10;
                var eTop = e3.Clone(); eTop.ZOrder = 11;
                var topAnns = new[] { rTop, eTop };
                var cachedTop = renderer.CompositeDryInkOnGpuCached(doc.WorkingGpuBitmap, strokes4, W, H, 2.5f, topAnns, null, strokesVersion: 2, strokeZOrders: zOrders4);
                using (var gpuTop = Win2DImageRenderer.CompositeDryInkOnGpu(_device, doc.WorkingGpuBitmap, strokes4, W, H, 2.5f, topAnns, null, zOrders4))
                {
                    float[] cachedTopPx = ColorMath.UnpackFp16PremulToLinearStraight(cachedTop.GetPixelBytes(), W, H);
                    float[] gpuTopPx = ColorMath.UnpackFp16PremulToLinearStraight(gpuTop.GetPixelBytes(), W, H);
                    double maxSwitchDiff = 0;
                    for (int i = 0; i < gpuTopPx.Length; i++)
                    {
                        double d = Math.Abs(gpuTopPx[i] - cachedTopPx[i]);
                        if (d > maxSwitchDiff) maxSwitchDiff = d;
                    }
                    Console.WriteLine($"  19B. 交错切回非交错 GPU 缓存 vs 无缓存最大误差: {maxSwitchDiff:F5}");
                    Assert(maxSwitchDiff < 0.001, $"19B 切回非交错缓存误差过大: {maxSwitchDiff:F5}");
                    checkPx(cachedTopPx, 55, 50, 0.0f, 0.0f, 2.5f, 0.05, "19B 非交错态蓝矩形应盖住红笔");
                }

                // Ultra HDR SDR 层保持 SDR 原色与相同 ZOrder
                float[] sdrComp = ImageEditorPipeline.CompositeUltraHdrSdrLayerRgba(doc, strokes4, W, H, _device, anns4, hdrDisplay, zOrders4);
                checkPx(sdrComp, 55, 50, 1.0f, 0.0f, 0.0f, 0.03, "19B SDR 矩形+红笔");
                checkPx(sdrComp, 135, 50, 0.0f, 1.0f, 0.0f, 0.03, "19B SDR 矩形+红笔+椭圆");
                checkPx(sdrComp, 55, 100, 0.0f, 0.0f, 0.0f, 0.03, "19B SDR 蓝矩形+黄荧光笔");
                checkPx(sdrComp, 135, 100, 0.0f, 1.0f, 0.0f, 0.03, "19B SDR 绿椭圆+黄荧光笔");
                checkPx(sdrComp, 55, 125, 0.0f, 0.0f, 1.0f, 0.03, "19B SDR 纯蓝矩形");
            }

            // 19C. 橡皮擦按索引同步 ZOrder 与撤销还原快照保留 ZOrder 验证
            var container = new InkStrokeContainer();
            var zList = new List<long>();
            var stA = penBuilder.CreateStroke(new[] { new Point(10, 20), new Point(90, 20) });
            var stB = penBuilder.CreateStroke(new[] { new Point(10, 60), new Point(90, 60) });
            var stC = penBuilder.CreateStroke(new[] { new Point(10, 100), new Point(90, 100) });
            container.AddStrokes(new[] { stA, stB, stC });
            zList.AddRange(new long[] { 10, 20, 30 });

            // 模拟橡皮擦划过中间笔迹 stB
            container.SelectWithLine(new Point(50, 50), new Point(50, 70));
            var curStrokes = container.GetStrokes();
            var delIdx = new List<int>();
            for (int i = 0; i < curStrokes.Count; i++)
            {
                if (curStrokes[i].Selected) delIdx.Add(i);
            }
            Assert(delIdx.Count == 1 && delIdx[0] == 1, $"19C 应精确命中中间笔迹 index=1，实际命中数={delIdx.Count}");
            container.DeleteSelected();
            for (int i = delIdx.Count - 1; i >= 0; i--) zList.RemoveAt(delIdx[i]);
            Assert(container.GetStrokes().Count == 2 && zList.Count == 2 && zList[0] == 10 && zList[1] == 30,
                "19C 删除中间笔迹后剩余 ZOrder 应精确为 [10, 30]");

            // 快照深拷贝与撤销还原保留 StrokeZOrders 与 VectorAnnotation.ZOrder
            var pixels = new ImagePixelSnapshot(W, H, hdrPx, sdrPx);
            var history = new UndoHistoryManager<EditorStateSnapshot>(10);
            var snap0 = new EditorStateSnapshot(pixels, W, H, container.GetStrokes(), new[] { r1, e3 }, null, "步骤0", zList);
            history.Reset(snap0);
            zList[0] = 999; // 修改外部列表不应污染已存快照
            var zList2 = new List<long> { 10, 30, 50 };
            var snap1 = new EditorStateSnapshot(pixels, W, H, new[] { stA, stC, sHl1 }, new[] { r1, e3 }, null, "步骤1", zList2);
            history.Push(snap1);

            Assert(history.TryUndo(out var restored0), "19C 应可撤销");
            Assert(restored0.StrokeZOrders.Count == 2 && restored0.StrokeZOrders[0] == 10 && restored0.StrokeZOrders[1] == 30,
                "19C 撤销后 StrokeZOrders 应隔离并恢复为 [10, 30]");
            Assert(restored0.Annotations.Count == 2 && restored0.Annotations[0].ZOrder == 1 && restored0.Annotations[1].ZOrder == 3,
                "19C 撤销后矢量标注 ZOrder 应恢复为 [1, 3]");
            Assert(history.TryRedo(out var restored1) && restored1.StrokeZOrders.Count == 3 && restored1.StrokeZOrders[2] == 50,
                "19C 还原后 StrokeZOrders 应恢复为 [10, 30, 50]");

            Console.WriteLine("  19A-19C 全局图层顺序合批、交错 HDR/SDR GPU-CPU 一致性、橡皮擦同步与撤销快照验证全部通过。");
        }

        private static void TestCrossScreenScreenshot()
        {
            // 20A. EditorDocumentSession 共享会话全链路校验
            var session = new EditorDocumentSession(20);
            var toolSettings = new ToolSettingsModel();
            var penBuilder = new InkStrokeBuilder();
            penBuilder.SetDefaultDrawingAttributes(toolSettings.CreateBallpointAttributes(1.0));
            penBuilder.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = Color.FromArgb(255, 255, 0, 0),
                Size = new Size(10, 10),
                IgnorePressure = true,
                DrawAsHighlighter = false
            });
            var hlBuilder = new InkStrokeBuilder();
            hlBuilder.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = Color.FromArgb(255, 255, 255, 0),
                Size = new Size(18, 18),
                PenTip = PenTipShape.Rectangle,
                IgnorePressure = true,
                DrawAsHighlighter = true
            });

            var sCrossPen = penBuilder.CreateStroke(new[] { new Point(80, 110), new Point(240, 110) });
            var sCrossHl = hlBuilder.CreateStroke(new[] { new Point(80, 140), new Point(240, 140) });
            var rCross = toolSettings.CreateAnnotationTemplate(AnnotationKind.Rectangle, 0);
            rCross.ZOrder = 1;
            rCross.X = 100; rCross.Y = 60; rCross.Width = 120; rCross.Height = 100;
            rCross.IsFilled = true; rCross.FillColor = Color.FromArgb(255, 0, 80, 255); rCross.StrokeColor = Color.FromArgb(255, 0, 80, 255); rCross.StrokeThickness = 2;

            session.VectorAnnotations.Add(rCross);
            session.AddDryStrokes(new[] { sCrossPen, sCrossHl }, new long[] { 2, 3 });
            Assert(session.DryStrokeZOrders.Count == 2 && session.DryStrokeZOrders[0] == 2 && session.DryStrokeZOrders[1] == 3,
                "20A AddDryStrokes 应同步记录 ZOrder");

            // 20B. 异形双屏（屏 A HDR 160x200 + 屏 B SDR 160x160 位于 [160,40] + 右上空洞 [160,0,160,40] 全透明）
            const int FW = 320, FH = 200;
            float[] fullPx = new float[FW * FH * 4];
            for (int y = 0; y < FH; y++)
            {
                for (int x = 0; x < FW; x++)
                {
                    int idx = (y * FW + x) * 4;
                    if (x < 160)
                    {
                        // 屏 A (HDR)：上半 200 nits 白，左下块 1000 nits 高光
                        float v = (x < 60 && y >= 140) ? 12.5f : 2.5f;
                        fullPx[idx] = v; fullPx[idx + 1] = v; fullPx[idx + 2] = v; fullPx[idx + 3] = 1.0f;
                    }
                    else if (y >= 40)
                    {
                        // 屏 B (SDR)：纯白 1.0
                        fullPx[idx] = 1.0f; fullPx[idx + 1] = 1.0f; fullPx[idx + 2] = 1.0f; fullPx[idx + 3] = 1.0f;
                    }
                    // else 右上空洞保持 (0,0,0,0)
                }
            }

            var topo = new MicroWinUI.Capture.DisplayMonitorTopology
            {
                VirtualLeft = 0,
                VirtualTop = 0,
                VirtualWidth = FW,
                VirtualHeight = FH
            };
            var monA = new MicroWinUI.Capture.MonitorSliceInfo
            {
                DeviceName = "MON_HDR", IsPrimary = true,
                Left = 0, Top = 0, Width = 160, Height = 200,
                SliceOffsetX = 0, SliceOffsetY = 0,
                ColorState = DisplayColorState.CreateSimulatedHdr(200f, 1000f)
            };
            var monB = new MicroWinUI.Capture.MonitorSliceInfo
            {
                DeviceName = "MON_SDR", IsPrimary = false,
                Left = 160, Top = 40, Width = 160, Height = 160,
                SliceOffsetX = 160, SliceOffsetY = 40,
                ColorState = DisplayColorState.CreateSimulatedSdr()
            };
            topo.Monitors.Add(monA);
            topo.Monitors.Add(monB);

            var fullColorInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true
            };

            using (var fullDoc = new LoadedImageDocument(ImageFileFormat.Jxr, FW, FH, fullPx, fullColorInfo, _device))
            using (var fullRt = new CanvasRenderTarget(_device, FW, FH, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = fullRt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    ds.DrawImage(fullDoc.WorkingGpuBitmap);
                }

                using (var captured = new MicroWinUI.Capture.CapturedVirtualDesktop(_device, fullRt, topo))
                {
                    // 添加跨屏文字标注
                    var tCross = toolSettings.CreateAnnotationTemplate(AnnotationKind.Text, 4);
                    tCross.X = 135; tCross.Y = 72; tCross.Text = "跨屏"; tCross.FontSize = 24;
                    tCross.HasTextOutline = true; tCross.TextOutlineThickness = 2; tCross.TextOutlineColor = Colors.Black;
                    session.VectorAnnotations.Add(tCross);

                    float testGain = 2.5f;
                    var strokes = session.DryStrokeContainer.GetStrokes();

                    // 全图参考 GPU 合成
                    using (var refFull = Win2DImageRenderer.CompositeDryInkOnGpu(
                        _device, fullRt, strokes, 0, 0, testGain, session.VectorAnnotations, null, session.DryStrokeZOrders,
                        System.Numerics.Vector2.Zero, 1.0f, 1.0f))
                    {
                        float[] refPx = ColorMath.UnpackFp16PremulToLinearStraight(refFull.GetPixelBytes(), FW, FH);

                        // 屏 A / 屏 B 各自切片渲染并对比接缝及内部每一像素
                        foreach (var mon in new[] { monA, monB })
                        {
                            using (var sliceBase = captured.CreateMonitorSliceBitmap(mon))
                            using (var sliceRenderer = new Win2DImageRenderer(_device))
                            {
                                var sliceOut = sliceRenderer.CompositeDryInkOnGpuCached(
                                    sliceBase, strokes, 0, 0, testGain, session.VectorAnnotations, null, session.DryStrokesVersion,
                                    session.DryStrokeZOrders, new System.Numerics.Vector2(mon.SliceOffsetX, mon.SliceOffsetY), 1.0f, 1.0f);
                                float[] slicePx = ColorMath.UnpackFp16PremulToLinearStraight(sliceOut.GetPixelBytes(), mon.Width, mon.Height);

                                double maxDiff = 0;
                                for (int y = 0; y < mon.Height; y++)
                                {
                                    for (int x = 0; x < mon.Width; x++)
                                    {
                                        int si = (y * mon.Width + x) * 4;
                                        int ri = ((y + mon.SliceOffsetY) * FW + (x + mon.SliceOffsetX)) * 4;
                                        for (int c = 0; c < 4; c++)
                                        {
                                            double d = Math.Abs(slicePx[si + c] - refPx[ri + c]);
                                            if (d > maxDiff) maxDiff = d;
                                        }
                                    }
                                }
                                Console.WriteLine($"  20B. 分屏切片 [{mon.DeviceName}] vs 全图参考最大误差: {maxDiff:F5}");
                                Assert(maxDiff < 0.005, $"20B 分屏切片 {mon.DeviceName} 与全图参考差异过大: {maxDiff:F5}");
                            }
                        }
                    }

                    // 20C. 跨屏选区分析与 ExportSubRegion 切割导出
                    var pureSdrAnalysis = topo.AnalyzeSelectionRegion(new Rect(180, 60, 80, 80));
                    Assert(pureSdrAnalysis.IsPureSdrRegion && !pureSdrAnalysis.TouchesMultipleMonitors, "20C 纯 SDR 屏内选区判定错误");

                    var crossSel = new Rect(40, 20, 220, 160);
                    var crossAnalysis = topo.AnalyzeSelectionRegion(crossSel);
                    Assert(!crossAnalysis.IsPureSdrRegion && crossAnalysis.TouchesMultipleMonitors, "20C 跨屏 HDR+SDR 选区判定错误");

                    using (var subDoc = session.ExportSubRegion(fullDoc, crossSel, crossAnalysis.IsPureSdrRegion, _device,
                        out var subStrokes, out var subZ, out var subAnns))
                    {
                        Assert(subDoc.PixelWidth == 220 && subDoc.PixelHeight == 160 && subDoc.ColorInfo.IsHdr, "20C 切割导出尺寸/色彩属性错误");
                        // 空洞区域 (原 [160, 20] -> 相对 [120, 0]) 应原样保持全透明 (0,0,0,0)
                        int holeIdx = (5 * 220 + 180) * 4;
                        AssertNear(subDoc.WorkingLinearRgba[holeIdx + 3], 0.0, 1e-4, "20C 切割导出应原样保留 WGC 空洞像素 Alpha=0");
                        // 1000 nits 高光区域 (原 [20, 160] 落在选区外，换 [50, 150] -> 相对 [10, 130]) 应保留 12.5
                        int hiIdx = (130 * 220 + 10) * 4;
                        AssertNear(subDoc.WorkingLinearRgba[hiIdx], 12.5, 1e-3, "20C 切割导出应无损保留 HDR 1000 nits 高光");
                        Assert(subStrokes.Count == 2 && subZ.Count == 2 && subAnns.Count == 2, "20C 跨屏笔迹与标注应完整平移导出");
                        AssertNear(subAnns[0].X, 60.0, 1e-3, "20C 矩形平移 X 应精确为 60");
                        AssertNear(subAnns[0].Y, 40.0, 1e-3, "20C 矩形平移 Y 应精确为 40");
                    }
                }
            }

            // 20D. 实机多屏拓扑探测
            var realTopo = MicroWinUI.Capture.DisplayMonitorTopology.CaptureCurrent();
            Assert(realTopo != null && realTopo.Monitors.Count >= 1 && realTopo.VirtualWidth > 0 && realTopo.VirtualHeight > 0,
                "20D 实机 DisplayMonitorTopology.CaptureCurrent() 应返回有效拓扑");
            Console.WriteLine($"  20D. 实机拓扑: {realTopo.Monitors.Count} 屏, 虚拟桌面 {realTopo.VirtualWidth}x{realTopo.VirtualHeight}");

            // 20E. 共享交互几何与光标规则（独立编辑器与截图编辑器单一数据源）
            var sampleText = new VectorAnnotation
            {
                Kind = AnnotationKind.Text,
                X = 100,
                Y = 200,
                Width = 120,
                Height = 40,
                HasTextOutline = true,
                TextOutlineThickness = 3.0f
            };
            // 逻辑坐标下（scale=1, uiHandleScale=1）四周 pad 对称 = 5 + 3 = 8
            var logicalFrame = AnnotationInteractionGeometry.ComputeTextVisualFrame(sampleText, 1.0, 1.0, 1.0, 1.0);
            AssertNear(logicalFrame.Pad, 8.0, 1e-4, "20E 逻辑坐标文字对称 pad");
            AssertNear(logicalFrame.ContentX - logicalFrame.BorderLeft, logicalFrame.BorderRight - (logicalFrame.ContentX + logicalFrame.ContentWidth), 1e-4, "20E 左右 pad 严格对称");
            AssertNear(logicalFrame.ContentY - logicalFrame.BorderTop, logicalFrame.BorderBottom - (logicalFrame.ContentY + logicalFrame.ContentHeight), 1e-4, "20E 上下 pad 严格对称");

            // 高 DPI 虚拟像素下（dpi=1.5）pad = 5 * 1.5 + 3 = 10.5
            var dpiFrame = AnnotationInteractionGeometry.ComputeTextVisualFrame(sampleText, 1.0, 1.0, 1.5, 1.5);
            AssertNear(dpiFrame.Pad, 10.5, 1e-4, "20E 高 DPI 虚拟像素文字对称 pad");

            // 文字热区命中测试（Interior / BorderMove 四边 / None）
            Assert(AnnotationInteractionGeometry.HitTestTextZone(sampleText, new Point(160, 220), 1.0, 1.0, 1.0) == TextHitZone.Interior,
                "20E 文字中心应命中 Interior");
            Assert(AnnotationInteractionGeometry.HitTestTextZone(sampleText, new Point(logicalFrame.BorderLeft, 220), 1.0, 1.0, 1.0) == TextHitZone.BorderMove,
                "20E 左边框应命中 BorderMove");
            Assert(AnnotationInteractionGeometry.HitTestTextZone(sampleText, new Point(logicalFrame.BorderRight, 220), 1.0, 1.0, 1.0) == TextHitZone.BorderMove,
                "20E 右边框应命中 BorderMove");
            Assert(AnnotationInteractionGeometry.HitTestTextZone(sampleText, new Point(160, logicalFrame.BorderTop), 1.0, 1.0, 1.0) == TextHitZone.BorderMove,
                "20E 上边框应命中 BorderMove");
            Assert(AnnotationInteractionGeometry.HitTestTextZone(sampleText, new Point(160, logicalFrame.BorderBottom), 1.0, 1.0, 1.0) == TextHitZone.BorderMove,
                "20E 下边框应命中 BorderMove");
            Assert(AnnotationInteractionGeometry.HitTestTextZone(sampleText, new Point(logicalFrame.BorderLeft - 12, 220), 1.0, 1.0, 1.0) == TextHitZone.None,
                "20E 远离文字外缘应命中 None");

            // 右下角字号把手命中测试
            Assert(AnnotationInteractionGeometry.IsPointOverTextResizeThumb(sampleText, new Point(logicalFrame.BorderRight, logicalFrame.BorderBottom), 1.0, 1.0, 1.0),
                "20E 右下角把手中点应命中缩放把手");
            Assert(!AnnotationInteractionGeometry.IsPointOverTextResizeThumb(sampleText, new Point(160, 220), 1.0, 1.0, 1.0),
                "20E 文字内部不应误命中缩放把手");

            // 默认墨迹 / 橡皮光标规范
            Assert(AnnotationInteractionGeometry.GetDefaultInkOrEraserCursor() == Windows.UI.Core.CoreCursorType.Arrow,
                "20E 画笔与橡皮默认光标应为 Arrow 而非 Cross");

            // 矩形 4 角外部弧线圆角手柄命中测试
            var sampleRect = new Rect(50, 60, 100, 80);
            var arcCenters = AnnotationInteractionGeometry.GetRectCornerArcCenters(sampleRect, 1.25);
            for (int cIdx = 0; cIdx < 4; cIdx++)
            {
                Assert(AnnotationInteractionGeometry.HitTestRectCornerArcs(sampleRect, arcCenters[cIdx], 1.25) == cIdx,
                    $"20E 矩形圆角弧线手柄 {cIdx} 应精确命中");
            }
            Assert(AnnotationInteractionGeometry.HitTestRectCornerArcs(sampleRect, new Point(100, 100), 1.25) == -1,
                "20E 矩形中心不应命中圆角弧线手柄");

            // 20F. 透明底增量局部脏区文字放大/缩小/移动无残影 + 4K 连续调字号耗时基准
            const int tw = 256, th = 192;
            using (var transparentBase = new CanvasRenderTarget(_device, tw, th, 96.0f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            using (var renderer = new Win2DImageRenderer(_device))
            {
                using (var ds = transparentBase.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                }

                var animText = new VectorAnnotation
                {
                    Kind = AnnotationKind.Text,
                    Text = "残影Test",
                    FontFamily = "Microsoft YaHei UI",
                    FontSize = 42,
                    StrokeColor = Colors.White,
                    HasTextOutline = true,
                    TextOutlineThickness = 2.0f,
                    TextOutlineColor = Colors.Red,
                    X = 20,
                    Y = 24
                };
                var sz0 = VectorAnnotationRenderer.MeasureTextSize(_device, animText, tw);
                animText.Width = sz0.Width;
                animText.Height = sz0.Height;
                var list = new List<VectorAnnotation> { animText };

                // 帧 1: 大字号
                renderer.CompositeDryInkOnGpuCached(transparentBase, new InkStroke[0], 0, 0, 1.0f, list, animText.Id, 1);

                // 帧 2: 缩小并移动位置（触发增量局部脏区 CanvasBlend.Copy 恢复透明背景）
                animText.FontSize = 18;
                animText.X = 110;
                animText.Y = 120;
                var sz1 = VectorAnnotationRenderer.MeasureTextSize(_device, animText, tw);
                animText.Width = sz1.Width;
                animText.Height = sz1.Height;
                var incBmp = renderer.CompositeDryInkOnGpuCached(transparentBase, new InkStroke[0], 0, 0, 1.0f, list, animText.Id, 1);
                var incPx = ColorMath.UnpackFp16PremulToLinearStraight(incBmp.GetPixelBytes(), tw, th);

                using (var refRt = Win2DImageRenderer.CompositeDryInkOnGpu(_device, transparentBase, new InkStroke[0], 0, 0, 1.0f, list))
                {
                    var refPx = ColorMath.UnpackFp16PremulToLinearStraight(refRt.GetPixelBytes(), tw, th);
                    double maxGhostDiff = 0;
                    for (int i = 0; i < refPx.Length; i++)
                    {
                        double d = Math.Abs(incPx[i] - refPx[i]);
                        if (d > maxGhostDiff) maxGhostDiff = d;
                    }
                    Console.WriteLine($"  20F. 透明底增量文字缩放/移动 vs 全图参考最大误差: {maxGhostDiff:F5}");
                    Assert(maxGhostDiff < 0.005, $"20F 透明底增量局部脏区存在旧字残影或偏差: {maxGhostDiff:F5}");
                }
            }

            // 4K 画面连续 30 帧调整文字字号基准
            const int bw4k = 3840, bh4k = 2160;
            using (var base4k = new CanvasRenderTarget(_device, bw4k, bh4k, 96.0f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            using (var renderer4k = new Win2DImageRenderer(_device))
            {
                using (var ds = base4k.CreateDrawingSession())
                {
                    ds.Clear(Color.FromArgb(255, 32, 36, 42));
                }
                var t4k = new VectorAnnotation
                {
                    Kind = AnnotationKind.Text,
                    Text = "跨屏HDR文字缩放",
                    FontFamily = "Microsoft YaHei UI",
                    FontSize = 36,
                    StrokeColor = Colors.White,
                    HasTextOutline = true,
                    TextOutlineThickness = 2.0f,
                    TextOutlineColor = Colors.Black,
                    X = 200,
                    Y = 200
                };
                var sInit = VectorAnnotationRenderer.MeasureTextSize(_device, t4k, bw4k - 200);
                t4k.Width = sInit.Width;
                t4k.Height = sInit.Height;
                var l4k = new List<VectorAnnotation> { t4k };

                // 预热
                renderer4k.CompositeDryInkOnGpuCached(base4k, new InkStroke[0], 0, 0, 1.0f, l4k, t4k.Id, 1);

                var sw = Stopwatch.StartNew();
                for (int frame = 0; frame < 30; frame++)
                {
                    t4k.FontSize = 36 + frame * 4;
                    var sz = VectorAnnotationRenderer.MeasureTextSize(_device, t4k, bw4k - 200);
                    t4k.Width = sz.Width;
                    t4k.Height = sz.Height;
                    renderer4k.CompositeDryInkOnGpuCached(base4k, new InkStroke[0], 0, 0, 1.0f, l4k, t4k.Id, 1);
                }
                sw.Stop();
                double avgMs = sw.Elapsed.TotalMilliseconds / 30.0;
                Console.WriteLine($"  20F. 4K (3840x2160) 截图文字连续 30 帧调字号平均耗时: {avgMs:F2} ms/帧");
            }

            // 20G. 悬浮工具栏与左上角分辨率/HDR-SDR 栏防重叠避让与上方垂直堆叠验证
            var mon1080 = new Rect(0, 0, 1920, 1080);
            double bW = 700, bH = 48, mgn = 8, gap = 6;
            var avoidCases = new (string Name, Rect Sel, Rect Avoid, string Expect)[]
            {
                ("贴底高选区-上方充裕",       new Rect(400, 140, 800, 920), new Rect(400, 96, 220, 36),  "aboveAvoid"),
                ("底部极矮贴底选区",         new Rect(0, 1020, 1920, 60),  new Rect(8, 976, 220, 36),   "aboveAvoid"),
                ("贴底窄选区-上方充裕",       new Rect(100, 200, 300, 860), new Rect(100, 156, 220, 36), "aboveAvoid"),
                ("贴底大选区-顶部仅够分辨率栏", new Rect(400, 70, 800, 990),  new Rect(400, 26, 220, 36),  "belowAvoid"),
                ("贴底选区",                 new Rect(400, 100, 800, 960), new Rect(400, 56, 220, 36),  "none"),
                ("全屏选区",                 new Rect(0, 0, 1920, 1080),   new Rect(8, 8, 220, 36),     "none"),
                ("顶部极矮全宽选区",         new Rect(0, 0, 1920, 60),     new Rect(8, 8, 220, 36),     "none")
            };
            foreach (var c in avoidCases)
            {
                var placed = AnnotationInteractionGeometry.ComputeNonOverlappingToolbarRect(c.Sel, mon1080, bW, bH, mgn, c.Avoid, gap);
                Assert(placed.Left >= mon1080.Left + mgn - 0.5 &&
                       placed.Top >= mon1080.Top + mgn - 0.5 &&
                       placed.Right <= mon1080.Right - mgn + 0.5 &&
                       placed.Bottom <= mon1080.Bottom - mgn + 0.5,
                    $"20G [{c.Name}] 工具栏应严格位于显示器可用区内: {placed}");
                double ovL = Math.Max(placed.Left, c.Avoid.Left);
                double ovT = Math.Max(placed.Top, c.Avoid.Top);
                double ovR = Math.Min(placed.Right, c.Avoid.Right);
                double ovB = Math.Min(placed.Bottom, c.Avoid.Bottom);
                Assert(!(ovR > ovL && ovB > ovT),
                    $"20G [{c.Name}] 工具栏 {placed} 不得与分辨率栏 {c.Avoid} 重叠");
                if (c.Expect == "aboveAvoid")
                {
                    Assert(placed.Bottom <= c.Avoid.Top - gap + 0.5,
                        $"20G [{c.Name}] 工具栏应垂直堆叠在分辨率栏正上方（不在同一行）: placed={placed}, avoid={c.Avoid}");
                }
                else if (c.Expect == "belowAvoid")
                {
                    Assert(placed.Top >= c.Avoid.Bottom - 0.5,
                        $"20G [{c.Name}] 上方仅够分辨率栏时工具栏应退至选区底部内侧（不与分辨率栏同排）: placed={placed}, avoid={c.Avoid}");
                }
            }
            Console.WriteLine("  20G. 7 种边界场景工具栏与分辨率/HDR-SDR 栏全部零重叠，且上方避让严格垂直堆叠。");

            // 20H. SDR 屏幕 WGC BGRA8 -> 线性 FP16 (80 nits 白点，零过曝且兼容驱动 Alpha=0 保留字节)
            foreach (byte testAlpha in new byte[] { 255, 0 })
            {
                const int sw = 4, sh = 1;
                // (0,0)=纯白, (1,0)=50%灰(128), (2,0)=纯红, (3,0)=纯黑
                byte[] srcBgra =
                {
                    255, 255, 255, testAlpha,
                    128, 128, 128, testAlpha,
                    0,   0,   255, testAlpha,
                    0,   0,   0,   testAlpha
                };
                using (var bgraBmp = CanvasBitmap.CreateFromBytes(
                    _device, srcBgra, sw, sh, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96.0f, CanvasAlphaMode.Premultiplied))
                using (var linFp16 = WgcFullScreenCapturer.ConvertSdrBgraBitmapToLinearFp16(_device, bgraBmp))
                {
                    float[] lin = ColorMath.UnpackFp16PremulToLinearStraight(linFp16.GetPixelBytes(), sw, sh);
                    AssertNear(lin[0], 1.0, 0.005, $"20H(A={testAlpha}) SDR 纯白线性 R 应为 1.0");
                    AssertNear(lin[1], 1.0, 0.005, $"20H(A={testAlpha}) SDR 纯白线性 G 应为 1.0");
                    AssertNear(lin[2], 1.0, 0.005, $"20H(A={testAlpha}) SDR 纯白线性 B 应为 1.0");
                    AssertNear(lin[3], 1.0, 0.005, $"20H(A={testAlpha}) SDR 转换后 Alpha 应强制为 1.0");

                    var sdrDisp = DisplayColorState.CreateSimulatedSdr();
                    var absHdrInfo = new ImageColorInfo
                    {
                        Kind = ColorEncodingKind.ScRgbLinear,
                        LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                        IsHdr = true
                    };
                    var whiteSample = ColorSampler.SamplePixel(lin, sw, sh, 0, 0, absHdrInfo, sdrDisp);
                    AssertNear(whiteSample.LuminanceNits, 80.0, 0.5, $"20H(A={testAlpha}) SDR 白点亮度应严格为 80.0 nits");
                    Assert(whiteSample.R8 == 255 && whiteSample.G8 == 255 && whiteSample.B8 == 255,
                        $"20H(A={testAlpha}) SDR 纯白 8-bit 采样应为 (255,255,255)，实际 ({whiteSample.R8},{whiteSample.G8},{whiteSample.B8})");

                    using (var outBgra = new CanvasRenderTarget(_device, sw, sh, 96.0f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
                    {
                        using (var ds = outBgra.CreateDrawingSession())
                        {
                            ds.Clear(Colors.Transparent);
                            var sdrSliceInfo = new ImageColorInfo
                            {
                                Kind = ColorEncodingKind.ScRgbLinear,
                                LuminanceReference = LuminanceReference.SdrRelative,
                                IsHdr = false
                            };
                            Win2DImageRenderer.RenderToSession(
                                ds, linFp16, sdrSliceInfo, sdrDisp,
                                DirectXPixelFormat.B8G8R8A8UIntNormalized, new Rect(0, 0, sw, sh));
                        }
                        byte[] rendered = outBgra.GetPixelBytes();
                        AssertNear(rendered[2], 255, 1, $"20H(A={testAlpha}) 渲染后纯白 R");
                        AssertNear(rendered[4 + 2], 128, 2, $"20H(A={testAlpha}) 渲染后 50% 灰 R");
                        AssertNear(rendered[8 + 2], 255, 1, $"20H(A={testAlpha}) 渲染后纯红 R");
                        AssertNear(rendered[8 + 1], 0, 1, $"20H(A={testAlpha}) 渲染后纯红 G");
                        AssertNear(rendered[8 + 0], 0, 1, $"20H(A={testAlpha}) 渲染后纯红 B");
                        AssertNear(rendered[12 + 2], 0, 1, $"20H(A={testAlpha}) 渲染后纯黑 R");
                    }
                }
            }
            Console.WriteLine("  20H. SDR 屏 BGRA8 -> 线性 FP16 (80 nits 白点/零过曝/Alpha=0 兼容) 验证通过。");

            // 20I. 窗口检测吸附与边缘磁吸（Z-Order 候选、客户区、遮挡过滤、SnapPoint/SnapMoveRect/SnapResizeRect + 实机枚举）
            var snapTopo = new DisplayMonitorTopology
            {
                VirtualLeft = 0,
                VirtualTop = 0,
                VirtualWidth = 3840,
                VirtualHeight = 1080
            };
            snapTopo.Monitors.Add(new MonitorSliceInfo
            {
                DeviceName = "MON1",
                IsPrimary = true,
                Left = 0, Top = 0, Width = 1920, Height = 1080,
                SliceOffsetX = 0, SliceOffsetY = 0, DpiX = 96
            });
            snapTopo.Monitors.Add(new MonitorSliceInfo
            {
                DeviceName = "MON2",
                IsPrimary = false,
                Left = 1920, Top = 0, Width = 1920, Height = 1080,
                SliceOffsetX = 1920, SliceOffsetY = 0, DpiX = 96
            });

            var topWinRect = new Rect(200, 150, 800, 600);
            var topClientRect = new Rect(200, 190, 800, 560);
            var occludedRect = new Rect(300, 250, 200, 200); // 完全被 topWinRect 遮挡
            var backWinRect = new Rect(100, 100, 1200, 800); // 仅部分被遮挡
            var synthSnap = WindowSnapSnapshot.CreateFromSynthetic(
                snapTopo,
                new[] { topWinRect, occludedRect, backWinRect },
                new Rect?[] { topClientRect, null, null });

            Assert(!synthSnap.Windows[0].IsOccluded, "20I 顶层窗口不应标记为遮挡");
            Assert(synthSnap.Windows[1].IsOccluded, "20I 被顶层完全覆盖的窗口应标记为遮挡");
            Assert(!synthSnap.Windows[2].IsOccluded, "20I 仅部分被覆盖的窗口不应标记为遮挡");

            var cands = synthSnap.CollectCandidateRectsAt(new Point(350, 300));
            Assert(cands.Count == 5, $"20I 同点候选数应为 5（顶层框/顶层客户区/遮挡框/底层框/显示器），实际 {cands.Count}");
            Assert(cands[0] == topWinRect && cands[1] == topClientRect && cands[2] == occludedRect && cands[3] == backWinRect && cands[4] == snapTopo.Monitors[0].VirtualPixelRect,
                "20I 候选顺序应严格按 Z-Order: 顶层外框 -> 顶层客户区 -> 下层窗口 -> 当前显示器");

            // 确认被遮挡窗口的边 (x=300) 不产生幽灵磁吸
            var noGhost = synthSnap.SnapPoint(new Point(304, 500), new Point(50, 50), 8.0, out var noGhostGuides);
            AssertNear(noGhost.X, 304, 0.01, "20I 被遮挡窗口边不应产生幽灵磁吸");
            Assert(noGhostGuides == null || noGhostGuides.Count == 0, "20I 被遮挡窗口边不应产生辅助线");

            // SnapPoint 容差内吸附顶层窗口左/下边，容差外不吸附
            var snappedPt = synthSnap.SnapPoint(new Point(196, 755), new Point(50, 50), 8.0, out var ptGuides);
            AssertNear(snappedPt.X, 200, 0.01, "20I SnapPoint 应吸附 x=200");
            AssertNear(snappedPt.Y, 750, 0.01, "20I SnapPoint 应吸附 y=750");
            Assert(ptGuides != null && ptGuides.Count == 2, "20I SnapPoint 双轴命中应返回 2 条辅助线");

            var unsnappedPt = synthSnap.SnapPoint(new Point(185, 735), new Point(50, 50), 8.0, out var unGuides);
            AssertNear(unsnappedPt.X, 185, 0.01, "20I 超容差 X 不应吸附");
            AssertNear(unsnappedPt.Y, 735, 0.01, "20I 超容差 Y 不应吸附");
            Assert(unGuides == null || unGuides.Count == 0, "20I 超容差不应返回辅助线");

            // SnapMoveRect 保持宽高不变并吸附最近边缘
            var moved = synthSnap.SnapMoveRect(new Rect(1005, 145, 300, 200), 8.0, out var moveGuides);
            AssertNear(moved.Left, 1000, 0.01, "20I SnapMoveRect 左边应吸附到 topWinRect 右边 1000");
            AssertNear(moved.Top, 150, 0.01, "20I SnapMoveRect 顶边应吸附到 topWinRect 顶边 150");
            AssertNear(moved.Width, 300, 0.01, "20I SnapMoveRect 应保持宽度不变");
            AssertNear(moved.Height, 200, 0.01, "20I SnapMoveRect 应保持高度不变");
            Assert(moveGuides != null && moveGuides.Count == 2, "20I SnapMoveRect 双轴命中应返回 2 条辅助线");

            // SnapResizeRect 仅吸附被拖拽的边，固定边不变
            var origSel = new Rect(400, 300, 300, 200);
            var resized = synthSnap.SnapResizeRect(origSel, new Point(995, 745), 4 | 8, 8.0, out var resizeGuides);
            AssertNear(resized.Left, 400, 0.01, "20I SnapResizeRect 固定左边不得变化");
            AssertNear(resized.Top, 300, 0.01, "20I SnapResizeRect 固定顶边不得变化");
            AssertNear(resized.Right, 1000, 0.01, "20I SnapResizeRect 拖拽右边应吸附到 1000");
            AssertNear(resized.Bottom, 750, 0.01, "20I SnapResizeRect 拖拽底边应吸附到 750");
            Assert(resizeGuides != null && resizeGuides.Count == 2, "20I SnapResizeRect 应返回 2 条辅助线");

            // 实机桌面窗口快照验证（零异常、边界合法）
            var liveTopo = DisplayMonitorTopology.CaptureCurrent();
            var liveSnap = WindowSnapSnapshot.CaptureCurrentDesktop(liveTopo);
            Assert(liveSnap != null && liveSnap.Windows != null, "20I 实机窗口检测快照不应为 null");
            for (int i = 0; i < liveSnap.Windows.Count; i++)
            {
                var r = liveSnap.Windows[i].VirtualPixelRect;
                Assert(r.Width >= 12 && r.Height >= 12, $"20I 实机窗口尺寸应 >= 12: {r}");
                Assert(r.Left >= -0.5 && r.Top >= -0.5 && r.Right <= liveTopo.VirtualWidth + 0.5 && r.Bottom <= liveTopo.VirtualHeight + 0.5,
                    $"20I 实机窗口矩形应裁剪在虚拟桌面内: {r}, virt=({liveTopo.VirtualWidth}x{liveTopo.VirtualHeight})");
            }
            Console.WriteLine($"  20I. 窗口检测吸附与边缘磁吸验证通过（实机检测到 {liveSnap.Windows.Count} 个可见窗口）。");

            // 20J. 跨屏截图 SDR 白点归一化（仅跨屏含 HDR 生效）
            {
                const int w = 20, h = 10;
                var hdrInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true
                };

                // 辅助：构造左 10px + 右 10px 图像，并包含高光像素 (x=2,y=5)=10.0
                float[] BuildDualPixels(float leftWhite, float leftPeak, float rightWhite, float rightPeak)
                {
                    float[] px = new float[w * h * 4];
                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int i = (y * w + x) * 4;
                            bool isLeft = x < 10;
                            float val = isLeft ? ((x == 2 && y == 5) ? leftPeak : leftWhite) : ((x == 12 && y == 5) ? rightPeak : rightWhite);
                            px[i] = val; px[i + 1] = val; px[i + 2] = val; px[i + 3] = 1.0f;
                        }
                    }
                    return px;
                }

                // 场景 1: HDR 主屏(160 nits) + SDR 副屏(80 nits)
                var topoHdrPri = new DisplayMonitorTopology { VirtualLeft = 0, VirtualTop = 0, VirtualWidth = w, VirtualHeight = h };
                topoHdrPri.Monitors.Add(new MonitorSliceInfo
                {
                    DeviceName = "HDR_PRI", IsPrimary = true, Left = 0, Top = 0, Width = 10, Height = h, SliceOffsetX = 0, SliceOffsetY = 0,
                    ColorState = new DisplayColorState { ColorKind = Windows.Graphics.Display.AdvancedColorKind.HighDynamicRange, SdrWhiteLevelInNits = 160f, MaxLuminanceInNits = 1000f }
                });
                topoHdrPri.Monitors.Add(new MonitorSliceInfo
                {
                    DeviceName = "SDR_SEC", IsPrimary = false, Left = 10, Top = 0, Width = 10, Height = h, SliceOffsetX = 10, SliceOffsetY = 0,
                    ColorState = DisplayColorState.CreateSimulatedSdr()
                });

                var crossRect = new Rect(0, 0, w, h);
                var crossAnalysis = topoHdrPri.AnalyzeSelectionRegion(crossRect);
                var sessNorm = new EditorDocumentSession();
                using (var fullDoc = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, BuildDualPixels(2.0f, 10.0f, 1.0f, 1.0f), hdrInfo, null, false))
                {
                    var pDefault = topoHdrPri.BuildCrossScreenNormalizationPlan(crossRect, crossAnalysis, CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite, normalizeHdrMonitors: false);
                    Assert(pDefault.IsApplied && Math.Abs(pDefault.TargetSdrWhiteNits - 160f) < 1e-3, "20J 默认计划应归一化至主屏 160 nits");
                    using (var sub = sessNorm.ExportSubRegion(fullDoc, crossRect, crossAnalysis.IsPureSdrRegion, null, out _, out _, out _, createGpuBitmap: false, normalizationPlan: pDefault))
                    {
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 0) * 4], 2.0, 1e-4, "20J HDR 主屏白点保持 2.0");
                        AssertNear(sub.WorkingLinearRgba[(5 * w + 2) * 4], 10.0, 1e-4, "20J HDR 主屏高光保持 10.0");
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 15) * 4], 2.0, 1e-4, "20J SDR 副屏白点应归一化至 2.0");
                    }

                    var pNone = topoHdrPri.BuildCrossScreenNormalizationPlan(crossRect, crossAnalysis, CrossScreenSdrWhiteNormalizationMode.None, normalizeHdrMonitors: true);
                    Assert(!pNone.IsApplied, "20J 不统一模式不应生成缩放计划");
                    using (var sub = sessNorm.ExportSubRegion(fullDoc, crossRect, crossAnalysis.IsPureSdrRegion, null, out _, out _, out _, createGpuBitmap: false, normalizationPlan: pNone))
                    {
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 15) * 4], 1.0, 1e-4, "20J 不统一模式下 SDR 副屏保持 1.0");
                    }

                    // 单屏纯 SDR 与单屏纯 HDR 均不触发归一化（仅跨屏生效）
                    var sdrOnlyRect = new Rect(10, 0, 10, h);
                    var sdrOnlyPlan = topoHdrPri.BuildCrossScreenNormalizationPlan(sdrOnlyRect, topoHdrPri.AnalyzeSelectionRegion(sdrOnlyRect), CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits, true);
                    Assert(!sdrOnlyPlan.IsApplied, "20J 单屏纯 SDR 不应归一化");

                    var hdrOnlyRect = new Rect(0, 0, 10, h);
                    var hdrOnlyPlan = topoHdrPri.BuildCrossScreenNormalizationPlan(hdrOnlyRect, topoHdrPri.AnalyzeSelectionRegion(hdrOnlyRect), CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits, true);
                    Assert(!hdrOnlyPlan.IsApplied, "20J 单屏纯 HDR 在 BT.2408 模式下也不应归一化（仅跨屏生效）");
                }

                // 场景 2: SDR 主屏(80 nits) + HDR 副屏(160 nits)
                var topoSdrPri = new DisplayMonitorTopology { VirtualLeft = 0, VirtualTop = 0, VirtualWidth = w, VirtualHeight = h };
                topoSdrPri.Monitors.Add(new MonitorSliceInfo
                {
                    DeviceName = "SDR_PRI", IsPrimary = true, Left = 0, Top = 0, Width = 10, Height = h, SliceOffsetX = 0, SliceOffsetY = 0,
                    ColorState = DisplayColorState.CreateSimulatedSdr()
                });
                topoSdrPri.Monitors.Add(new MonitorSliceInfo
                {
                    DeviceName = "HDR_SEC", IsPrimary = false, Left = 10, Top = 0, Width = 10, Height = h, SliceOffsetX = 10, SliceOffsetY = 0,
                    ColorState = new DisplayColorState { ColorKind = Windows.Graphics.Display.AdvancedColorKind.HighDynamicRange, SdrWhiteLevelInNits = 160f, MaxLuminanceInNits = 1000f }
                });
                var sdrPriAnalysis = topoSdrPri.AnalyzeSelectionRegion(crossRect);
                using (var fullDoc2 = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, BuildDualPixels(1.0f, 1.0f, 2.0f, 10.0f), hdrInfo, null, false))
                {
                    var pDown = topoSdrPri.BuildCrossScreenNormalizationPlan(crossRect, sdrPriAnalysis, CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite, normalizeHdrMonitors: true);
                    Assert(pDown.IsApplied && Math.Abs(pDown.TargetSdrWhiteNits - 80f) < 1e-3, "20J SDR 主屏+勾选归一化 HDR 时目标白点应为 80 nits");
                    using (var sub = sessNorm.ExportSubRegion(fullDoc2, crossRect, sdrPriAnalysis.IsPureSdrRegion, null, out _, out _, out _, createGpuBitmap: false, normalizationPlan: pDown))
                    {
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 0) * 4], 1.0, 1e-4, "20J SDR 主屏保持 1.0");
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 15) * 4], 1.0, 1e-4, "20J HDR 副屏 SDR 白点降至 1.0");
                        AssertNear(sub.WorkingLinearRgba[(5 * w + 12) * 4], 5.0, 1e-4, "20J HDR 副屏高光 10.0 同步缩放为 5.0");
                    }

                    var pKeepHdr = topoSdrPri.BuildCrossScreenNormalizationPlan(crossRect, sdrPriAnalysis, CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite, normalizeHdrMonitors: false);
                    Assert(!pKeepHdr.IsApplied, "20J SDR 主屏且不勾选 HDR 归一化时不应改动 HDR 副屏");
                }

                // 场景 3: 双 HDR 屏（主屏 160 nits + 副屏 240 nits）
                var topoDualHdr = new DisplayMonitorTopology { VirtualLeft = 0, VirtualTop = 0, VirtualWidth = w, VirtualHeight = h };
                topoDualHdr.Monitors.Add(new MonitorSliceInfo
                {
                    DeviceName = "HDR_160", IsPrimary = true, Left = 0, Top = 0, Width = 10, Height = h, SliceOffsetX = 0, SliceOffsetY = 0,
                    ColorState = new DisplayColorState { ColorKind = Windows.Graphics.Display.AdvancedColorKind.HighDynamicRange, SdrWhiteLevelInNits = 160f, MaxLuminanceInNits = 1000f }
                });
                topoDualHdr.Monitors.Add(new MonitorSliceInfo
                {
                    DeviceName = "HDR_240", IsPrimary = false, Left = 10, Top = 0, Width = 10, Height = h, SliceOffsetX = 10, SliceOffsetY = 0,
                    ColorState = new DisplayColorState { ColorKind = Windows.Graphics.Display.AdvancedColorKind.HighDynamicRange, SdrWhiteLevelInNits = 240f, MaxLuminanceInNits = 1000f }
                });
                var dualAnalysis = topoDualHdr.AnalyzeSelectionRegion(crossRect);
                using (var fullDoc3 = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, BuildDualPixels(2.0f, 10.0f, 3.0f, 12.0f), hdrInfo, null, false))
                {
                    var pPri = topoDualHdr.BuildCrossScreenNormalizationPlan(crossRect, dualAnalysis, CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite, normalizeHdrMonitors: true);
                    using (var sub = sessNorm.ExportSubRegion(fullDoc3, crossRect, dualAnalysis.IsPureSdrRegion, null, out _, out _, out _, createGpuBitmap: false, normalizationPlan: pPri))
                    {
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 0) * 4], 2.0, 1e-4, "20J 双 HDR 主屏保持 2.0");
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 15) * 4], 2.0, 1e-4, "20J 双 HDR 副屏 240->160 归一化至 2.0");
                    }

                    var p203 = topoDualHdr.BuildCrossScreenNormalizationPlan(crossRect, dualAnalysis, CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits, normalizeHdrMonitors: true);
                    using (var sub = sessNorm.ExportSubRegion(fullDoc3, crossRect, dualAnalysis.IsPureSdrRegion, null, out _, out _, out _, createGpuBitmap: false, normalizationPlan: p203))
                    {
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 0) * 4], 203.0 / 80.0, 1e-3, "20J BT.2408 主屏对齐 203 nits");
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 15) * 4], 203.0 / 80.0, 1e-3, "20J BT.2408 副屏对齐 203 nits");
                        Assert(sub.SdrLayerSettings.ReferenceWhiteMode == SdrReferenceWhiteMode.Standard203Nits, "20J BT.2408 应同步 SDR 层参考白点为 203 nits");
                    }

                    var p80 = topoDualHdr.BuildCrossScreenNormalizationPlan(crossRect, dualAnalysis, CrossScreenSdrWhiteNormalizationMode.ScRgb80Nits, normalizeHdrMonitors: true);
                    using (var sub = sessNorm.ExportSubRegion(fullDoc3, crossRect, dualAnalysis.IsPureSdrRegion, null, out _, out _, out _, createGpuBitmap: false, normalizationPlan: p80))
                    {
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 0) * 4], 1.0, 1e-3, "20J scRGB80 主屏对齐 80 nits");
                        AssertNear(sub.WorkingLinearRgba[(0 * w + 15) * 4], 1.0, 1e-3, "20J scRGB80 副屏对齐 80 nits");
                    }
                }
            }

            // 20K. 紧凑 FP16 直解选区、直采色（含在线 SDR 层预览与复用缓冲）及 ExportSubRegionFromFp16 等价性验证
            {
                const int fw = 32, fh = 24;
                float[] fullLin = new float[fw * fh * 4];
                for (int y = 0; y < fh; y++)
                {
                    for (int x = 0; x < fw; x++)
                    {
                        int idx = (y * fw + x) * 4;
                        fullLin[idx] = (x < 16 ? 2.0f : 1.0f) + y * 0.05f;
                        fullLin[idx + 1] = 0.25f + (x % 8) * 0.1f;
                        fullLin[idx + 2] = (x < 16 ? 5.0f : 0.8f);
                        fullLin[idx + 3] = (x == 5 && y == 5) ? 0.5f : 1.0f;
                    }
                }
                byte[] fullFp16 = ColorMath.PackLinearStraightToFp16Premul(fullLin, fw, fh);
                float[] roundLin = ColorMath.UnpackFp16PremulToLinearStraight(fullFp16, fw, fh);

                // 验证局部直解与全图解包+裁切逐像素误差为 0
                const int cx = 6, cy = 4, cw = 18, ch = 12;
                float[] reg = ColorMath.UnpackFp16PremulRegionToLinearStraight(fullFp16, fw, fh, cx, cy, cw, ch);
                double maxRegErr = 0.0;
                for (int y = 0; y < ch; y++)
                {
                    for (int x = 0; x < cw; x++)
                    {
                        int si = ((cy + y) * fw + (cx + x)) * 4;
                        int di = (y * cw + x) * 4;
                        for (int c = 0; c < 4; c++)
                        {
                            double err = Math.Abs(reg[di + c] - roundLin[si + c]);
                            if (err > maxRegErr) maxRegErr = err;
                        }
                    }
                }
                AssertNear(maxRegErr, 0.0, 1e-6, "20K FP16 局部直解 vs 全图解包裁切");

                // 验证 SamplePixelFromFp16 与 BuildMagnifierWorkingLinearBufferFromFp16（HDR 与在线 SDR 预览双模式 + 缓冲复用）
                var hdrInfo20K = new ImageColorInfo { Kind = ColorEncodingKind.ScRgbLinear, LuminanceReference = LuminanceReference.HdrAbsolute80Nits, IsHdr = true };
                var hdrDisp20K = DisplayColorState.CreateSimulatedHdr(160f, 1000f);
                var sdrSettings20K = new UltraHdrSdrLayerSettings { ReferenceWhiteMode = SdrReferenceWhiteMode.SystemSdrWhite, PreserveSdrUnchanged = true };
                var reuseBuf = new float[ColorSampler.MagnifierCols * ColorSampler.MagnifierRows * 4];

                using (var fullDocK = new LoadedImageDocument(ImageFileFormat.Jxr, fw, fh, roundLin, hdrInfo20K, device: null, calculateLuminanceStats: false))
                {
                    float[] sdrFullRef = ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba(fullDocK, sdrSettings20K, hdrDisp20K);

                    foreach (bool previewSdr in new[] { false, true })
                    {
                        float[] refSrc = previewSdr ? sdrFullRef : roundLin;
                        var refSample = ColorSampler.SamplePixel(refSrc, fw, fh, 5, 5, hdrInfo20K, hdrDisp20K, previewSdrLayer: previewSdr);
                        var fpSample = ColorSampler.SamplePixelFromFp16(fullFp16, fw, fh, 5, 5, hdrInfo20K, hdrDisp20K, previewSdrLayer: previewSdr);
                        AssertNear(fpSample.Float32R, refSample.Float32R, 1e-5, $"20K 采样 R (sdr={previewSdr})");
                        AssertNear(fpSample.Float32G, refSample.Float32G, 1e-5, $"20K 采样 G (sdr={previewSdr})");
                        AssertNear(fpSample.Float32B, refSample.Float32B, 1e-5, $"20K 采样 B (sdr={previewSdr})");
                        AssertNear(fpSample.Alpha, refSample.Alpha, 1e-5, $"20K 采样 A (sdr={previewSdr})");

                        var refGrid = ColorSampler.BuildMagnifierWorkingLinearBuffer(refSrc, fw, fh, 2, 2, hdrInfo20K, hdrDisp20K, previewSdrLayer: previewSdr);
                        var fpGrid = ColorSampler.BuildMagnifierWorkingLinearBufferFromFp16(fullFp16, fw, fh, 2, 2, hdrInfo20K, hdrDisp20K, previewSdrLayer: previewSdr, reuseBuffer: reuseBuf);
                        Assert(ReferenceEquals(fpGrid, reuseBuf), "20K 放大镜缓冲应严格复用传入数组");

                        double maxGridErr = 0.0;
                        for (int i = 0; i < refGrid.Length; i++)
                        {
                            double err = Math.Abs(fpGrid[i] - refGrid[i]);
                            if (err > maxGridErr) maxGridErr = err;
                        }
                        AssertNear(maxGridErr, 0.0, 1e-5, $"20K 放大镜网格 (sdr={previewSdr})");
                    }

                    // 验证 ExportSubRegionFromFp16 与 ExportSubRegion（含跨屏归一化 + 矢量标注平移）等价
                    var topo20K = new DisplayMonitorTopology { VirtualLeft = 0, VirtualTop = 0, VirtualWidth = fw, VirtualHeight = fh };
                    topo20K.Monitors.Add(new MonitorSliceInfo { DeviceName = "HDR_P", Left = 0, Top = 0, Width = 16, Height = fh, SliceOffsetX = 0, SliceOffsetY = 0, IsPrimary = true, ColorState = DisplayColorState.CreateSimulatedHdr(160f, 1000f) });
                    topo20K.Monitors.Add(new MonitorSliceInfo { DeviceName = "SDR_S", Left = 16, Top = 0, Width = 16, Height = fh, SliceOffsetX = 16, SliceOffsetY = 0, IsPrimary = false, ColorState = DisplayColorState.CreateSimulatedSdr() });
                    var sess20K = new EditorDocumentSession();
                    sess20K.VectorAnnotations.Add(new VectorAnnotation { Kind = AnnotationKind.Rectangle, X = 8, Y = 6, Width = 12, Height = 8, ZOrder = 1 });
                    var cropRect = new Rect(cx, cy, cw, ch);
                    var an20K = topo20K.AnalyzeSelectionRegion(cropRect);
                    var plan20K = topo20K.BuildCrossScreenNormalizationPlan(cropRect, an20K, CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite, normalizeHdrMonitors: false);

                    using (var subRef = sess20K.ExportSubRegion(fullDocK, cropRect, an20K.IsPureSdrRegion, null, out _, out _, out var annRef, createGpuBitmap: false, normalizationPlan: plan20K))
                    using (var subFp = sess20K.ExportSubRegionFromFp16(fullFp16, fw, fh, cropRect, an20K.IsPureSdrRegion, null, out _, out _, out var annFp, createGpuBitmap: false, normalizationPlan: plan20K))
                    {
                        Assert(subFp.PixelWidth == subRef.PixelWidth && subFp.PixelHeight == subRef.PixelHeight, "20K FP16 导出尺寸一致");
                        Assert(annFp.Count == annRef.Count && Math.Abs(annFp[0].X - annRef[0].X) < 1e-6, "20K FP16 导出矢量平移一致");
                        double maxExpErr = 0.0;
                        for (int i = 0; i < subRef.WorkingLinearRgba.Length; i++)
                        {
                            double err = Math.Abs(subFp.WorkingLinearRgba[i] - subRef.WorkingLinearRgba[i]);
                            if (err > maxExpErr) maxExpErr = err;
                        }
                        AssertNear(maxExpErr, 0.0, 1e-6, "20K ExportSubRegionFromFp16 vs ExportSubRegion");
                    }
                }
            }

            Console.WriteLine("  20A-20K 共享会话、异形双屏切片、切割导出、实机拓扑、共享交互几何、文字增量无残影、防重叠避让、SDR 80 nits 捕获、窗口吸附、跨屏白点归一化与紧凑 FP16 直解直采色全部通过。");
        }

        #endregion

        #region 21. SettingsAndToolStatusTests

        private static void TestSettingsAndToolStatus()
        {
            string settingsPath = Path.Combine(_tempDir, "settings_test.json");
            var store = new AppSettingsStore(settingsPath);

            // 21A. 顶层包含 "settings" 与 "status" 字段且格式缩进可读
            Assert(File.Exists(settingsPath), "21A 首次初始化应生成 settings.json");
            string rawJson = File.ReadAllText(settingsPath, Encoding.UTF8);
            Assert(rawJson.Contains("\"settings\"") && rawJson.Contains("\"status\""), "21A JSON 顶层必须同时包含 settings 与 status 字段");
            Assert(rawJson.Contains("\n  \"settings\""), "21A JSON 应使用 2 空格缩进可读格式");

            // 21C-默认值. 矩形/椭圆默认无填充，文字默认无描边
            var defaultModel = new ToolSettingsModel();
            store.ApplyStatusTo(defaultModel);
            Assert(!defaultModel.RectFilled, "21C 矩形默认应为无填充");
            Assert(!defaultModel.EllipseFilled, "21C 椭圆默认应为无填充");
            Assert(!defaultModel.TextHasOutline, "21C 文字默认应为无描边");
            Assert(rawJson.Contains("\"fillColor\": null") || rawJson.Contains("\"fillColor\":null"), "21C 无填充应序列化为 fillColor: null");
            Assert(rawJson.Contains("\"outlineColor\": null") || rawJson.Contains("\"outlineColor\":null"), "21C 无描边应序列化为 outlineColor: null");

            // 21B. 全部 7 种工具参数完整写入与重载往返验证
            var custom = new ToolSettingsModel
            {
                RectColor = Color.FromArgb(255, 10, 20, 30),
                RectThickness = 9.0f,
                RectFilled = true,
                RectFillColor = Color.FromArgb(255, 40, 50, 60),
                RectCornerRatio = 0.42f,

                EllipseColor = Color.FromArgb(255, 11, 22, 33),
                EllipseThickness = 7.0f,
                EllipseFilled = true,
                EllipseFillColor = Color.FromArgb(255, 44, 55, 66),

                TextFontFamily = "Consolas",
                TextFontSize = 48.0f,
                TextColor = Color.FromArgb(255, 12, 34, 56),
                TextBold = true,
                TextItalic = true,
                TextHasOutline = true,
                TextOutlineColor = Color.FromArgb(255, 255, 255, 0),
                TextOutlineThickness = 3.5f,

                ArrowColor = Color.FromArgb(255, 99, 88, 77),
                ArrowThickness = 11.0f,
                ArrowHeadStyle = ArrowHeadStyle.HollowTriangle,
                ArrowDirection = ArrowDirection.Double,
                ArrowRounded = false,

                BallpointColor = Color.FromArgb(255, 1, 2, 3),
                BallpointSize = 6.5,

                PencilColor = Color.FromArgb(255, 4, 5, 6),
                PencilSize = 10.0,
                PencilOpacity = 0.72,

                HighlighterColor = Color.FromArgb(255, 0, 255, 128),
                HighlighterWidth = 24.0
            };
            Assert(store.SaveStatusFrom(custom), "21B 修改工具参数应返回 changed=true 并落盘");
            Assert(!store.SaveStatusFrom(custom), "21B 相同内容重复保存应跳过写入返回 changed=false");

            var customShotKey = HotkeyBinding.FromKeys(win: false, ctrl: true, alt: false, shift: true, virtualKey: 'S');
            var customPinKey = HotkeyBinding.FromKeys(win: false, ctrl: true, alt: false, shift: true, virtualKey: 'P');
            store.UpdateHotkey(HotkeyAction.Screenshot, customShotKey);
            store.UpdateHotkey(HotkeyAction.Pin, customPinKey);

            var reloaded = new AppSettingsStore(settingsPath);
            var rm = new ToolSettingsModel();
            reloaded.ApplyStatusTo(rm);

            Assert(rm.RectColor == custom.RectColor && Math.Abs(rm.RectThickness - 9.0f) < 1e-4 &&
                   rm.RectFilled && rm.RectFillColor == custom.RectFillColor && Math.Abs(rm.RectCornerRatio - 0.42f) < 1e-4, "21B 矩形往返");
            Assert(rm.EllipseColor == custom.EllipseColor && Math.Abs(rm.EllipseThickness - 7.0f) < 1e-4 &&
                   rm.EllipseFilled && rm.EllipseFillColor == custom.EllipseFillColor, "21B 椭圆往返");
            Assert(rm.TextFontFamily == "Consolas" && Math.Abs(rm.TextFontSize - 48.0f) < 1e-4 &&
                   rm.TextColor == custom.TextColor && rm.TextBold && rm.TextItalic &&
                   rm.TextHasOutline && rm.TextOutlineColor == custom.TextOutlineColor && Math.Abs(rm.TextOutlineThickness - 3.5f) < 1e-4, "21B 文字往返");
            Assert(rm.ArrowColor == custom.ArrowColor && Math.Abs(rm.ArrowThickness - 11.0f) < 1e-4 &&
                   rm.ArrowHeadStyle == ArrowHeadStyle.HollowTriangle && rm.ArrowDirection == ArrowDirection.Double && !rm.ArrowRounded, "21B 箭头往返");
            Assert(rm.BallpointColor == custom.BallpointColor && Math.Abs(rm.BallpointSize - 6.5) < 1e-4, "21B 圆珠笔往返");
            Assert(rm.PencilColor == custom.PencilColor && Math.Abs(rm.PencilSize - 10.0) < 1e-4 && Math.Abs(rm.PencilOpacity - 0.72) < 1e-4, "21B 铅笔往返");
            Assert(rm.HighlighterColor == custom.HighlighterColor && Math.Abs(rm.HighlighterWidth - 24.0) < 1e-4, "21B 荧光笔往返");

            var rs = reloaded.GetSettingsSnapshot();
            Assert(rs.ScreenshotHotkey.EqualsBinding(customShotKey), "21B 截图快捷键往返");
            Assert(rs.PinHotkey.EqualsBinding(customPinKey), "21B 贴图快捷键往返");

            // 21C-切回无色
            rm.RectFilled = false;
            rm.EllipseFilled = false;
            rm.TextHasOutline = false;
            reloaded.SaveStatusFrom(rm);
            var rm2 = new ToolSettingsModel();
            new AppSettingsStore(settingsPath).ApplyStatusTo(rm2);
            Assert(!rm2.RectFilled && !rm2.EllipseFilled && !rm2.TextHasOutline, "21C 切回无填充/无描边应正确持久化");

            // 21D. 三种重置模式互不干扰
            bool settingsFired = false, statusFired = false;
            reloaded.SettingsChanged += (s, e) => settingsFired = true;
            reloaded.StatusChanged += (s, e) => statusFired = true;

            reloaded.ResetSettingsOnly();
            Assert(settingsFired && !statusFired, "21D 重置设置项仅应触发 SettingsChanged");
            Assert(reloaded.GetSettingsSnapshot().ScreenshotHotkey.EqualsBinding(HotkeyBinding.CreateDefaultScreenshot()), "21D 重置设置项应恢复默认截图热键");
            var checkKeepStatus = new ToolSettingsModel();
            reloaded.ApplyStatusTo(checkKeepStatus);
            Assert(checkKeepStatus.TextFontFamily == "Consolas", "21D 重置设置项必须保留 status 字段");

            settingsFired = statusFired = false;
            reloaded.UpdateHotkey(HotkeyAction.Pin, customPinKey);
            settingsFired = statusFired = false;
            reloaded.ResetStatusOnly();
            Assert(!settingsFired && statusFired, "21D 重置标注设置仅应触发 StatusChanged");
            Assert(reloaded.GetSettingsSnapshot().PinHotkey.EqualsBinding(customPinKey), "21D 重置标注设置必须保留 settings 字段");
            var checkResetStatus = new ToolSettingsModel();
            reloaded.ApplyStatusTo(checkResetStatus);
            Assert(checkResetStatus.TextFontFamily == "Microsoft YaHei UI" && !checkResetStatus.TextBold, "21D 重置标注设置应恢复默认工具参数");

            settingsFired = statusFired = false;
            reloaded.ResetAll();
            Assert(settingsFired && statusFired, "21D 重置全部应同时触发 SettingsChanged 与 StatusChanged");
            Assert(reloaded.GetSettingsSnapshot().PinHotkey.EqualsBinding(HotkeyBinding.CreateDefaultPin()), "21D 重置全部应恢复全部默认值");

            // 21E. 快捷键合法性与静态冲突判定（应用内 / 系统保留 / 非法组合 / 功能键）
            var conflictStore = new AppSettingsStore(Path.Combine(_tempDir, "settings_conflict.json"));
            var dupWithPin = conflictStore.EvaluateStaticConflict(HotkeyAction.Screenshot, HotkeyBinding.CreateDefaultPin());
            Assert(dupWithPin.Kind == HotkeyConflictKind.InternalApp, $"21E 应用内冲突应为 InternalApp，实际 {dupWithPin.Kind}");

            var sysReserved = HotkeyBinding.FromKeys(win: true, ctrl: false, alt: false, shift: true, virtualKey: 'S');
            Assert(conflictStore.EvaluateStaticConflict(HotkeyAction.Screenshot, sysReserved).Kind == HotkeyConflictKind.SystemReserved, "21E Win+Shift+S 应判定为 SystemReserved");

            var plainLetter = HotkeyBinding.FromKeys(false, false, false, false, 'K');
            Assert(!plainLetter.IsValidCombination && conflictStore.EvaluateStaticConflict(HotkeyAction.Screenshot, plainLetter).Kind == HotkeyConflictKind.Invalid, "21E 单字母应判定为 Invalid");

            var fnKey = HotkeyBinding.FromKeys(false, false, false, false, 0x70); // F1
            Assert(fnKey.IsValidCombination, "21E 单独 F1 功能键应合法");

            // 21F. 损坏 JSON 容错回退
            string corruptPath = Path.Combine(_tempDir, "settings_corrupt.json");
            File.WriteAllText(corruptPath, "{ this is not valid json !!!", Encoding.UTF8);
            var recovered = new AppSettingsStore(corruptPath);
            Assert(recovered.GetSettingsSnapshot().ScreenshotHotkey.EqualsBinding(HotkeyBinding.CreateDefaultScreenshot()), "21F 损坏 JSON 应回退默认值不崩溃");

            // 21G. 跨屏 SDR 白点归一化设置持久化、旧版缺省兼容与重置往返
            string normPath = Path.Combine(_tempDir, "settings_white_norm.json");
            var normStore = new AppSettingsStore(normPath);
            var defNorm = normStore.GetSettingsSnapshot();
            Assert(defNorm.CrossScreenSdrWhiteNormalizationMode == CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite &&
                   !defNorm.CrossScreenNormalizeHdrMonitors, "21G 默认应为主屏白点且不勾选归一化 HDR 屏幕");

            normStore.UpdateCrossScreenSdrWhiteNormalization(CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits);
            normStore.UpdateCrossScreenNormalizeHdrMonitors(true);
            var normReloaded = new AppSettingsStore(normPath).GetSettingsSnapshot();
            Assert(normReloaded.CrossScreenSdrWhiteNormalizationMode == CrossScreenSdrWhiteNormalizationMode.Bt2408_203Nits &&
                   normReloaded.CrossScreenNormalizeHdrMonitors, "21G bt2408 + true 往返");

            normStore.UpdateCrossScreenSdrWhiteNormalization(CrossScreenSdrWhiteNormalizationMode.ScRgb80Nits);
            Assert(new AppSettingsStore(normPath).GetSettingsSnapshot().CrossScreenSdrWhiteNormalizationMode == CrossScreenSdrWhiteNormalizationMode.ScRgb80Nits, "21G scrgb80 往返");

            normStore.UpdateCrossScreenSdrWhiteNormalization(CrossScreenSdrWhiteNormalizationMode.None);
            Assert(new AppSettingsStore(normPath).GetSettingsSnapshot().CrossScreenSdrWhiteNormalizationMode == CrossScreenSdrWhiteNormalizationMode.None, "21G none 往返");

            normStore.ResetSettingsOnly();
            var normReset = new AppSettingsStore(normPath).GetSettingsSnapshot();
            Assert(normReset.CrossScreenSdrWhiteNormalizationMode == CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite &&
                   !normReset.CrossScreenNormalizeHdrMonitors, "21G 重置设置项应恢复默认值");

            string legacyPath = Path.Combine(_tempDir, "settings_legacy.json");
            File.WriteAllText(legacyPath, "{\"settings\":{\"clipboardIncludeUltraHdrJpeg\":true},\"status\":{}}", Encoding.UTF8);
            var legacyLoaded = new AppSettingsStore(legacyPath).GetSettingsSnapshot();
            Assert(legacyLoaded.ClipboardIncludeUltraHdrJpeg &&
                   legacyLoaded.CrossScreenSdrWhiteNormalizationMode == CrossScreenSdrWhiteNormalizationMode.PrimaryMonitorSdrWhite &&
                   !legacyLoaded.CrossScreenNormalizeHdrMonitors &&
                   legacyLoaded.ColorPickerMagnifierScale == AppUserSettings.DefaultColorPickerMagnifierScale,
                   "21G 旧版 JSON 缺字段应自动补齐默认值");

            // 21H. 取色器大小（放大镜倍率）设置持久化、越界钳制与重置恢复
            string pickerScalePath = Path.Combine(_tempDir, "settings_picker_scale.json");
            var pickerScaleStore = new AppSettingsStore(pickerScalePath);
            Assert(pickerScaleStore.GetColorPickerMagnifierScale() == 10, "21H 默认取色器放大镜倍率应为 10");

            pickerScaleStore.UpdateColorPickerMagnifierScale(20);
            Assert(new AppSettingsStore(pickerScalePath).GetColorPickerMagnifierScale() == 20, "21H 20× 倍率持久化往返失败");

            pickerScaleStore.UpdateColorPickerMagnifierScale(3);
            Assert(new AppSettingsStore(pickerScalePath).GetColorPickerMagnifierScale() == AppUserSettings.MinColorPickerMagnifierScale,
                "21H 过小倍率应钳制到最小值 8");

            pickerScaleStore.UpdateColorPickerMagnifierScale(99);
            Assert(new AppSettingsStore(pickerScalePath).GetColorPickerMagnifierScale() == AppUserSettings.MaxColorPickerMagnifierScale,
                "21H 过大倍率应钳制到最大值 24");

            pickerScaleStore.ResetSettingsOnly();
            Assert(new AppSettingsStore(pickerScalePath).GetColorPickerMagnifierScale() == 10, "21H 重置设置项应恢复默认 10");

            pickerScaleStore.UpdateColorPickerMagnifierScale(18);
            pickerScaleStore.ResetAll();
            Assert(new AppSettingsStore(pickerScalePath).GetColorPickerMagnifierScale() == 10, "21H 重置全部应恢复默认 10");

            Console.WriteLine("  21A-21H settings.json 结构、7 工具参数记忆、无填充/无描边、三种重置、快捷键冲突检测、损坏容错、跨屏白点归一化与取色器大小配置全部通过。");
        }

        #endregion

        #region 22. ClipboardAndPinTests

        private static async Task TestClipboardAndPinAsync()
        {
            // 22A. ColorCodeParser 全格式色号识别与非色号拦截
            Assert(ColorCodeParser.TryParse("#F00", out var c1) && c1.SdrColor.R == 255 && c1.SdrColor.G == 0 && c1.SdrColor.B == 0 && !c1.IsHdrColor, "22A #RGB 解析");
            Assert(ColorCodeParser.TryParse("#0078D4", out var c2) && c2.SdrColor.R == 0 && c2.SdrColor.G == 120 && c2.SdrColor.B == 212 && c2.HexText == "#0078D4", "22A #RRGGBB 解析");
            Assert(ColorCodeParser.TryParse("#80FF0000", out var c3) && c3.SdrColor.A == 128 && c3.SdrColor.R == 255, "22A #AARRGGBB 解析");
            Assert(ColorCodeParser.TryParse("0x34C759", out var c4) && c4.SdrColor.R == 52 && c4.SdrColor.G == 199 && c4.SdrColor.B == 89, "22A 0xRRGGBB 解析");
            Assert(ColorCodeParser.TryParse("rgb(255, 128, 0)", out var c5) && c5.SdrColor.R == 255 && c5.SdrColor.G == 128 && c5.SdrColor.B == 0, "22A rgb() 解析");
            Assert(ColorCodeParser.TryParse("rgba(10, 20, 30, 0.5)", out var c6) && c6.SdrColor.R == 10 && Math.Abs(c6.Alpha - 0.5f) < 0.01f, "22A rgba() 解析");
            Assert(ColorCodeParser.TryParse("hsl(0, 100%, 50%)", out var c7) && c7.SdrColor.R == 255 && c7.SdrColor.G == 0 && c7.SdrColor.B == 0, "22A hsl() 解析");
            Assert(ColorCodeParser.TryParse("hsv(120, 100%, 100%)", out var c8) && c8.SdrColor.R == 0 && c8.SdrColor.G == 255 && c8.SdrColor.B == 0, "22A hsv() 解析");
            Assert(ColorCodeParser.TryParse("255, 204, 0", out var c9) && c9.SdrColor.R == 255 && c9.SdrColor.G == 204 && c9.SdrColor.B == 0, "22A 整数三元组解析");
            Assert(ColorCodeParser.TryParse("5.0, 2.5, 0.5", out var cHdr) && cHdr.IsHdrColor && Math.Abs(cHdr.LinearR - 5.0f) < 1e-4f, "22A HDR scRGB 浮点解析");
            Assert(!ColorCodeParser.TryParse("hello world", out _), "22A 普通文本不应误判为色号");
            Assert(!ColorCodeParser.TryParse("#0078D4\nsecond line", out _), "22A 多行文本不应误判为色号");
            Assert(!ColorCodeParser.TryParse("1, 2, 300", out _), "22A 超范围 RGB 整数不应解析");

            // 22A-2. 多格式色号复制项（精确对齐参考截图 RGB(16, 124, 16)）
            Assert(ColorCodeParser.TryParse("16, 124, 16", out var cRef), "22A-2 参考色号 RGB 解析");
            Assert(ColorCodeParser.TryParse("#107C10", out var cRefHex), "22A-2 参考色号 HEX 解析");
            foreach (var rc in new[] { cRef, cRefHex })
            {
                Assert(rc.RgbCsvText == "16,124,16", $"22A-2 RgbCsvText={rc.RgbCsvText}");
                Assert(rc.RgbFloatNormalizedText == "0.063,0.486,0.063", $"22A-2 RgbFloatNormalizedText={rc.RgbFloatNormalizedText}");
                Assert(rc.HsvCsvText == "120,87,49", $"22A-2 HsvCsvText={rc.HsvCsvText}");
                Assert(rc.HslCsvText == "120,77,27", $"22A-2 HslCsvText={rc.HslCsvText}");
                Assert(rc.Cmyk255CsvText == "222,0,222,131", $"22A-2 Cmyk255CsvText={rc.Cmyk255CsvText}");
                Assert(rc.HexNoHashText == "107C10", $"22A-2 HexNoHashText={rc.HexNoHashText}");
                Assert(rc.HexWithHashText == "#107C10", $"22A-2 HexWithHashText={rc.HexWithHashText}");

                var refEntries = rc.GetCopyFormatEntries();
                Assert(refEntries.Count == 7, $"22A-2 SDR 菜单项数量应为 7，实际 {refEntries.Count}");
                Assert(refEntries[0].Label == "复制 RGB: 16,124,16" && refEntries[0].CopyValue == "16,124,16", "22A-2 项0");
                Assert(refEntries[1].Label == "复制 RGB: 0.063,0.486,0.063" && refEntries[1].CopyValue == "0.063,0.486,0.063", "22A-2 项1");
                Assert(refEntries[2].Label == "复制 HSV: 120,87,49" && refEntries[2].CopyValue == "120,87,49", "22A-2 项2");
                Assert(refEntries[3].Label == "复制 HSL: 120,77,27" && refEntries[3].CopyValue == "120,77,27", "22A-2 项3");
                Assert(refEntries[4].Label == "复制 CMYK: 222,0,222,131" && refEntries[4].CopyValue == "222,0,222,131", "22A-2 项4");
                Assert(refEntries[5].Label == "复制 HEX:  107C10" && refEntries[5].CopyValue == "107C10", "22A-2 项5");
                Assert(refEntries[6].Label == "复制 HEX:  #107C10" && refEntries[6].CopyValue == "#107C10", "22A-2 项6");
            }

            Assert(ColorCodeParser.TryParse("#000000", out var cBlack), "22A-2 纯黑解析");
            Assert(cBlack.Cmyk255CsvText == "0,0,0,255" && cBlack.HsvCsvText == "0,0,0" &&
                   cBlack.HslCsvText == "0,0,0" && cBlack.RgbFloatNormalizedText == "0.000,0.000,0.000", "22A-2 纯黑格式化");

            Assert(ColorCodeParser.TryParse("#FFFFFF", out var cWhite), "22A-2 纯白解析");
            Assert(cWhite.Cmyk255CsvText == "0,0,0,0" && cWhite.RgbFloatNormalizedText == "1.000,1.000,1.000", "22A-2 纯白格式化");

            var hdrEntries = cHdr.GetCopyFormatEntries();
            Assert(hdrEntries.Count == 9, $"22A-2 HDR 菜单项数量应为 9，实际 {hdrEntries.Count}");
            Assert(hdrEntries[0].Label.StartsWith("复制 scRGB: ") && hdrEntries[0].CopyValue == cHdr.FloatScRgbText, "22A-2 HDR 首项应为 scRGB");
            Assert(hdrEntries[1].Label.StartsWith("复制亮度: ") && hdrEntries[1].CopyValue.EndsWith(" nits"), "22A-2 HDR 次项应为亮度 nits");

            // 22B. 纯内存多格式剪贴板载荷（Ultra HDR PNG 必带 + Ultra HDR JPEG 可选）
            const int w = 32, h = 16;
            float[] hdrPixels = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = (y * w + x) * 4;
                    bool bright = x >= w / 2;
                    hdrPixels[idx] = bright ? 5.0f : 0.5f;   // 400 nits vs 40 nits
                    hdrPixels[idx + 1] = bright ? 5.0f : 0.5f;
                    hdrPixels[idx + 2] = bright ? 5.0f : 0.5f;
                    hdrPixels[idx + 3] = 1.0f;
                }
            }
            var hdrInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true
            };
            using (var hdrDoc = new LoadedImageDocument(ImageFileFormat.Jxr, w, h, hdrPixels, hdrInfo, _device))
            {
                var disp = DisplayColorState.CreateSimulatedHdr();

                // 默认不附带 JPEG
                var pNoJpg = await ClipboardImagePayloadBuilder.BuildAsync(
                    hdrDoc, Array.Empty<InkStroke>(), Array.Empty<long>(), Array.Empty<VectorAnnotation>(),
                    w, h, disp, _device, includeUltraHdrJpeg: false);
                Assert(pNoJpg.IsHdr && pNoJpg.SdrBgraPixels.Length == w * h * 4, "22B SDR 兜底 BGRA 尺寸正确");
                Assert(pNoJpg.PngBytes != null && pNoJpg.PngBytes.Length > 100, "22B 应生成纯内存 Ultra HDR PNG");
                Assert(pNoJpg.JpegBytes == null, "22B 关闭开关时不应生成 Ultra HDR JPEG");

                using (var decPng = await ImageCodecService.LoadFromBytesAsync(pNoJpg.PngBytes, _device, "clip.png"))
                {
                    Assert(decPng.OriginalFormat == ImageFileFormat.UltraHdrPng && decPng.ColorInfo.IsHdr,
                        $"22B Ultra HDR PNG 解码格式与 HDR 标志异常: {decPng.OriginalFormat}, IsHdr={decPng.ColorInfo.IsHdr}");
                    int rightIdx = ((h / 2) * w + (w - 4)) * 4;
                    float expectedPng = decPng.ColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits ? 5.0f : (400.0f / 203.0f);
                    AssertNear(decPng.WorkingLinearRgba[rightIdx], expectedPng, 0.15,
                        $"22B Ultra HDR PNG 应还原 400 nits 高光 (ref={decPng.ColorInfo.LuminanceReference})");
                }

                // 开启附带 Ultra HDR JPEG
                var pWithJpg = await ClipboardImagePayloadBuilder.BuildAsync(
                    hdrDoc, Array.Empty<InkStroke>(), Array.Empty<long>(), Array.Empty<VectorAnnotation>(),
                    w, h, disp, _device, includeUltraHdrJpeg: true);
                Assert(pWithJpg.PngBytes != null && pWithJpg.PngBytes.Length > 100, "22B 开启 JPEG 时仍应包含 Ultra HDR PNG");
                Assert(pWithJpg.JpegBytes != null && pWithJpg.JpegBytes.Length > 100, "22B 开启 JPEG 时应包含纯内存 Ultra HDR JPEG");

                using (var decJpg = await ImageCodecService.LoadFromBytesAsync(pWithJpg.JpegBytes, _device, "clip.jpg"))
                {
                    Assert(decJpg.OriginalFormat == ImageFileFormat.UltraHdrJpeg && decJpg.ColorInfo.IsHdr,
                        $"22B Ultra HDR JPEG 解码格式与 HDR 标志异常: {decJpg.OriginalFormat}, IsHdr={decJpg.ColorInfo.IsHdr}");
                    int rightIdx = ((h / 2) * w + (w - 4)) * 4;
                    float expectedJpg = decJpg.ColorInfo.LuminanceReference == LuminanceReference.HdrAbsolute80Nits ? 5.0f : (400.0f / 203.0f);
                    AssertNear(decJpg.WorkingLinearRgba[rightIdx], expectedJpg, 0.2,
                        $"22B Ultra HDR JPEG 应还原 400 nits 高光 (ref={decJpg.ColorInfo.LuminanceReference})");
                }
            }

            // 22C. settings.json 的 clipboardIncludeUltraHdrJpeg 默认/开关/重置往返
            string path = Path.Combine(_tempDir, "settings_clip_jpg.json");
            var store = new AppSettingsStore(path);
            Assert(!store.GetSettingsSnapshot().ClipboardIncludeUltraHdrJpeg, "22C 默认应关闭附带 Ultra HDR JPG");
            store.UpdateClipboardIncludeUltraHdrJpeg(true);
            Assert(new AppSettingsStore(path).GetSettingsSnapshot().ClipboardIncludeUltraHdrJpeg, "22C 开启后应持久化为 true");
            string json = File.ReadAllText(path, Encoding.UTF8);
            Assert(json.Contains("\"clipboardIncludeUltraHdrJpeg\": true"), "22C settings.json 应含 clipboardIncludeUltraHdrJpeg 字段");
            store.ResetSettingsOnly();
            Assert(!store.GetSettingsSnapshot().ClipboardIncludeUltraHdrJpeg, "22C 重置设置项后应恢复 false");

            Console.WriteLine("  22A-22C 色号识别、纯内存多格式 Ultra HDR PNG/JPEG 剪贴板载荷与开关持久化全部通过。");

            // 22D. 复合剪贴板（图片 + 伴随文本）PinPayload 行为验证
            var dummyInfo = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Srgb,
                LuminanceReference = LuminanceReference.SdrRelative,
                IsHdr = false
            };
            using (var docPlain = new LoadedImageDocument(ImageFileFormat.Png, 2, 2, new float[16], dummyInfo, _device))
            using (var pPlain = PinPayload.FromImage(docPlain))
            {
                Assert(pPlain.Kind == PinContentKind.Image && !pPlain.HasTextContent && pPlain.TextContent == null,
                    "22D 纯图片载荷不应包含伴随文本");
            }
            using (var docMixed = new LoadedImageDocument(ImageFileFormat.Png, 2, 2, new float[16], dummyInfo, _device))
            using (var pMixed = PinPayload.FromImage(docMixed, "图文混合说明"))
            {
                Assert(pMixed.Kind == PinContentKind.Image && pMixed.HasTextContent && pMixed.TextContent == "图文混合说明",
                    "22D 复合图文载荷应保留伴随文本");
            }
            using (var docObjChar = new LoadedImageDocument(ImageFileFormat.Png, 2, 2, new float[16], dummyInfo, _device))
            using (var pObjChar = PinPayload.FromImage(docObjChar, " \uFFFC \t\r\n "))
            {
                Assert(pObjChar.Kind == PinContentKind.Image && !pObjChar.HasTextContent && pObjChar.TextContent == null,
                    "22D 仅含空白与对象占位符 \\uFFFC 的伴随文本应被过滤");
            }
            Console.WriteLine("  22D 复合剪贴板图片伴随文本载荷与占位符过滤全部通过。");

            // 22E. 回归验证：非 203 nits 的 HDR 屏（160/240 nits）复制 Ultra HDR PNG/JPEG 再解码贴图，SDR 纯白保持 1.0 (#FFFFFF) 不变暗
            foreach (float sdrWhite in new[] { 160f, 240f })
            {
                const int ew = 32, eh = 16;
                float sdrUnit = sdrWhite / 80.0f;
                float[] hdrPx = new float[ew * eh * 4];
                for (int y = 0; y < eh; y++)
                {
                    for (int x = 0; x < ew; x++)
                    {
                        int i = (y * ew + x) * 4;
                        float v = (x < ew / 2) ? sdrUnit : (sdrUnit * 4.0f);
                        hdrPx[i] = v; hdrPx[i + 1] = v; hdrPx[i + 2] = v; hdrPx[i + 3] = 1.0f;
                    }
                }
                var hdrInfoE = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true
                };
                var dispE = DisplayColorState.CreateSimulatedHdr(sdrWhite, 1000f);
                using (var srcDoc = new LoadedImageDocument(ImageFileFormat.Jxr, ew, eh, hdrPx, hdrInfoE, device: null, calculateLuminanceStats: false))
                {
                    var payload = await ClipboardImagePayloadBuilder.BuildAsync(
                        srcDoc,
                        Array.Empty<InkStroke>(),
                        Array.Empty<long>(),
                        Array.Empty<VectorAnnotation>(),
                        ew, eh,
                        dispE,
                        _device,
                        includeUltraHdrJpeg: true);

                    Assert(payload.SdrBgraPixels[0] == 255 && payload.SdrBgraPixels[1] == 255 && payload.SdrBgraPixels[2] == 255 && payload.SdrBgraPixels[3] == 255,
                        $"22E ({sdrWhite} nits) SDR BGRA 纯白应为 (255,255,255,255)");

                    using (var pngDoc = await ImageCodecService.LoadFromBytesAsync(payload.PngBytes, _device, "clip.png"))
                    using (var jpgDoc = await ImageCodecService.LoadFromBytesAsync(payload.JpegBytes, _device, "clip.jpg"))
                    {
                        int whiteIdx = (4 * ew + 4) * 4;
                        int peakIdx = (4 * ew + (ew - 5)) * 4;

                        AssertNear(pngDoc.WorkingLinearRgba[whiteIdx], 1.0, 0.015, $"22E PNG ({sdrWhite} nits) SDR 纯白应为 1.0");
                        AssertRelNear(pngDoc.WorkingLinearRgba[peakIdx], 4.0, 0.03, 0.05, $"22E PNG ({sdrWhite} nits) 4x HDR 高光应为 4.0");
                        AssertNear(jpgDoc.WorkingLinearRgba[whiteIdx], 1.0, 0.02, $"22E JPEG ({sdrWhite} nits) SDR 纯白应为 1.0");
                        AssertRelNear(jpgDoc.WorkingLinearRgba[peakIdx], 4.0, 0.04, 0.05, $"22E JPEG ({sdrWhite} nits) 4x HDR 高光应为 4.0");
                    }
                }
            }
            Console.WriteLine("  22E 160/240 nits HDR 屏 Ultra HDR PNG/JPEG 复制再贴图白点一致性（纯白 #FFFFFF 不变暗）全部通过。");

            // 22F. 贴图无 HDR 内容自动判定、绝对白点归一化及 HDR 屏 BGRA8 SDR 渲染防过曝验证
            {
                float[] absSdrOnly = { 2.0f, 1.0f, 2.0f, 1.0f, 10.0f, 10.0f, 10.0f, 0.0f }; // 第二像素全透明超标应忽略
                Assert(!ImageEditorPipeline.ContainsHdrContent(absSdrOnly, LuminanceReference.HdrAbsolute80Nits, 160f),
                    "22F 160 nits 纯 SDR（含全透明超标像素）不应判定为 HDR");

                float[] absWithHdr = { 2.0f, 2.0f, 2.0f, 1.0f, 3.0f, 2.0f, 2.0f, 1.0f };
                Assert(ImageEditorPipeline.ContainsHdrContent(absWithHdr, LuminanceReference.HdrAbsolute80Nits, 160f),
                    "22F 160 nits 含 240 nits 高光应判定为 HDR");

                float[] relSdrOnly = { 1.0f, 0.5f, 1.0f, 1.0f };
                Assert(!ImageEditorPipeline.ContainsHdrContent(relSdrOnly, LuminanceReference.HdrRelative, 160f),
                    "22F HdrRelative 纯 SDR (<=1.0) 不应判定为 HDR");

                float[] relWithHdr = { 1.5f, 0.5f, 0.5f, 1.0f };
                Assert(ImageEditorPipeline.ContainsHdrContent(relWithHdr, LuminanceReference.HdrRelative, 160f),
                    "22F HdrRelative 含 1.5x 高光应判定为 HDR");

                float[] normBuf = { 2.0f, 1.0f, 0.0f, 0.6f };
                ImageEditorPipeline.NormalizeAbsoluteSdrPixelsInPlace(normBuf, 160f);
                AssertNear(normBuf[0], 1.0, 1e-5, "22F 原地归一化 2.0 -> 1.0");
                AssertNear(normBuf[1], 0.5, 1e-5, "22F 原地归一化 1.0 -> 0.5");
                AssertNear(normBuf[2], 0.0, 1e-5, "22F 原地归一化 0.0 -> 0.0");
                AssertNear(normBuf[3], 0.6, 1e-5, "22F 原地归一化保留 Alpha");

                var sdrRelInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };
                var hdrDispF = DisplayColorState.CreateSimulatedHdr(160f, 1000f);
                float[] solidWhite = new float[4 * 4 * 4];
                for (int i = 0; i < solidWhite.Length; i++) solidWhite[i] = 1.0f;
                using (var sdrDoc = new LoadedImageDocument(ImageFileFormat.Png, 4, 4, solidWhite, sdrRelInfo, _device))
                using (var outBgra = new CanvasRenderTarget(_device, 4, 4, 96.0f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied))
                {
                    using (var ds = outBgra.CreateDrawingSession())
                    {
                        Win2DImageRenderer.RenderToSession(
                            ds, sdrDoc.WorkingGpuBitmap, sdrDoc.ColorInfo, hdrDispF,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized, new Rect(0, 0, 4, 4));
                    }
                    byte[] px = outBgra.GetPixelBytes();
                    Assert(px[0] == 255 && px[1] == 255 && px[2] == 255 && px[3] == 255,
                        $"22F HDR 屏上 BGRA8 SDR 渲染纯白应精确为 (255,255,255,255)，实际 ({px[2]},{px[1]},{px[0]},{px[3]})");
                }
            }
            Console.WriteLine("  22F 贴图无 HDR 内容判定、原地归一化与 SDR 交换链防跨屏过曝验证全部通过。");
        }

        #endregion

        #region 23. MemoryOptimizationTests

        private static void TestMemoryOptimization()
        {
            // 23A. LoadedImageDocument.Dispose() 释放 GPU 纹理并置空托管大数组引用
            var info = new ImageColorInfo
            {
                Kind = ColorEncodingKind.ScRgbLinear,
                LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                IsHdr = true
            };
            var doc = new LoadedImageDocument(ImageFileFormat.Jxr, 16, 16, new float[16 * 16 * 4], info, _device);
            doc.SetOriginalSdrBase(new float[16 * 16 * 4]);
            doc.Dispose();
            Assert(doc.WorkingGpuBitmap == null && doc.WorkingLinearRgba == null && doc.OriginalSdrBaseLinearRgba == null,
                "23A Dispose 后应清空 WorkingGpuBitmap / WorkingLinearRgba / OriginalSdrBaseLinearRgba");

            // 23B. CapturedVirtualDesktop.EnsureFullLinearDocument() 不再创建冗余全屏 GPU 纹理，且 ReleaseFullGpuBitmapIfLinearCached 可安全释放原图显存
            using (var fullRt = new CanvasRenderTarget(_device, 64, 64, 96f, DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied))
            {
                using (var ds = fullRt.CreateDrawingSession()) ds.Clear(Colors.CornflowerBlue);
                using (var captured = new CapturedVirtualDesktop(_device, fullRt, DisplayMonitorTopology.CaptureCurrent()))
                {
                    var fullDoc = captured.EnsureFullLinearDocument();
                    Assert(fullDoc != null && fullDoc.WorkingLinearRgba != null && fullDoc.WorkingGpuBitmap == null,
                        "23B EnsureFullLinearDocument 不应创建冗余全屏 WorkingGpuBitmap");
                    captured.ReleaseFullGpuBitmapIfLinearCached();
                    Assert(captured.FullVirtualFp16Bitmap == null && fullDoc.WorkingLinearRgba != null,
                        "23B ReleaseFullGpuBitmapIfLinearCached 应释放全屏 FP16 纹理并保留线性数组");
                }
            }

            // 23C. IdleMemoryTrimmer LOH 压缩与托管堆回收有效性验证
            void AllocateAndDropLoh()
            {
                var blob = new byte[120 * 1024 * 1024];
                blob[0] = 42;
                blob[blob.Length - 1] = 7;
            }
            AllocateAndDropLoh();
            long beforeBytes = GC.GetTotalMemory(forceFullCollection: false);
            IdleMemoryTrimmer.TrimForIdle(trimGpuDevice: true, compactLoh: true, trimWorkingSet: true);
            long afterBytes = GC.GetTotalMemory(forceFullCollection: false);
            long freedMb = (beforeBytes - afterBytes) / (1024 * 1024);
            Console.WriteLine($"  23C. LOH 回收测试: before={beforeBytes / (1024 * 1024)} MB, after={afterBytes / (1024 * 1024)} MB, freed={freedMb} MB");
            Assert(freedMb >= 80, $"23C IdleMemoryTrimmer 应回收至少 80 MB LOH 垃圾，实际 {freedMb} MB");

            // 23D. 4K FP16 解包与 1080p HDR 剪贴板载荷并行编码性能基准
            const int bw = 3840, bh = 2160;
            byte[] fp16Bench = new byte[bw * bh * 8];
            for (int i = 0; i < fp16Bench.Length; i += 8)
            {
                // 1.0 (0x3C00), 0.5 (0x3800), 2.0 (0x4000), 1.0 (0x3C00)
                fp16Bench[i] = 0x00; fp16Bench[i + 1] = 0x3C;
                fp16Bench[i + 2] = 0x00; fp16Bench[i + 3] = 0x38;
                fp16Bench[i + 4] = 0x00; fp16Bench[i + 5] = 0x40;
                fp16Bench[i + 6] = 0x00; fp16Bench[i + 7] = 0x3C;
            }
            var swUnpack = Stopwatch.StartNew();
            float[] unpacked = ColorMath.UnpackFp16PremulToLinearStraight(fp16Bench, bw, bh);
            swUnpack.Stop();
            AssertNear(unpacked[0], 1.0, 1e-4, "23D 4K 解包 R");
            AssertNear(unpacked[1], 0.5, 1e-4, "23D 4K 解包 G");
            AssertNear(unpacked[2], 2.0, 1e-4, "23D 4K 解包 B");
            AssertNear(unpacked[3], 1.0, 1e-4, "23D 4K 解包 A");
            Console.WriteLine($"  23D. 4K (3840x2160) FP16 并行 LUT 解包耗时: {swUnpack.Elapsed.TotalMilliseconds:F1} ms");
            Assert(swUnpack.Elapsed.TotalMilliseconds < 120.0, $"23D 4K 解包耗时过高: {swUnpack.Elapsed.TotalMilliseconds:F1} ms");

            const int cw = 1920, ch = 1080;
            float[] clipHdr = new float[cw * ch * 4];
            for (int y = 0; y < ch; y++)
            {
                int rowBase = y * cw * 4;
                for (int x = 0; x < cw; x++)
                {
                    int idx = rowBase + x * 4;
                    float t = (float)x / cw;
                    clipHdr[idx] = t * 4.0f;
                    clipHdr[idx + 1] = 0.2f + 0.5f * (float)y / ch;
                    clipHdr[idx + 2] = (1.0f - t) * 2.0f;
                    clipHdr[idx + 3] = 1.0f;
                }
            }
            using (var clipDoc = new LoadedImageDocument(ImageFileFormat.Jxr, cw, ch, clipHdr, info, device: null, calculateLuminanceStats: false))
            {
                var disp = DisplayColorState.CreateSimulatedHdr();
                var swPngOnly = Stopwatch.StartNew();
                var pPng = ClipboardImagePayloadBuilder.BuildAsync(
                    clipDoc, Array.Empty<InkStroke>(), Array.Empty<long>(), Array.Empty<VectorAnnotation>(),
                    cw, ch, disp, _device, includeUltraHdrJpeg: false).GetAwaiter().GetResult();
                swPngOnly.Stop();
                Assert(pPng.PngBytes != null && pPng.PngBytes.Length > 1024 && pPng.SdrBgraPixels.Length == cw * ch * 4, "23D 1080p HDR PNG 剪贴板载荷有效");

                var swPngJpg = Stopwatch.StartNew();
                var pBoth = ClipboardImagePayloadBuilder.BuildAsync(
                    clipDoc, Array.Empty<InkStroke>(), Array.Empty<long>(), Array.Empty<VectorAnnotation>(),
                    cw, ch, disp, _device, includeUltraHdrJpeg: true).GetAwaiter().GetResult();
                swPngJpg.Stop();
                Assert(pBoth.PngBytes != null && pBoth.JpegBytes != null && pBoth.JpegBytes.Length > 1024, "23D 1080p HDR PNG+JPG 剪贴板载荷有效");
                Console.WriteLine($"  23D. 1080p HDR 剪贴板载荷耗时: Ultra HDR PNG={swPngOnly.Elapsed.TotalMilliseconds:F0} ms, PNG+JPEG={swPngJpg.Elapsed.TotalMilliseconds:F0} ms");
            }

            // 23E. 贴图文档释放 CPU 像素保留 GPU 纹理 + 4K FP16 选区直解与放大镜直采色基准
            float[] gpuOnlyPx = new float[16 * 16 * 4];
            for (int i = 0; i < gpuOnlyPx.Length; i += 4)
            {
                gpuOnlyPx[i] = 1.5f; gpuOnlyPx[i + 1] = 0.5f; gpuOnlyPx[i + 2] = 0.25f; gpuOnlyPx[i + 3] = 1.0f;
            }
            using (var pinDoc = new LoadedImageDocument(ImageFileFormat.Jxr, 16, 16, gpuOnlyPx, info, _device))
            {
                pinDoc.ReleaseCpuPixelsKeepGpu();
                Assert(pinDoc.WorkingLinearRgba == null && pinDoc.WorkingGpuBitmap != null, "23E ReleaseCpuPixelsKeepGpu 应清空 CPU 像素并保留 GPU 纹理");
            }

            var swRegCrop = Stopwatch.StartNew();
            float[] crop800 = ColorMath.UnpackFp16PremulRegionToLinearStraight(fp16Bench, bw, bh, 400, 300, 800, 600);
            swRegCrop.Stop();
            Assert(crop800.Length == 800 * 600 * 4 && Math.Abs(crop800[0] - 1.0f) < 1e-4f, "23E 4K FP16 选区直解结果有效");

            var benchDisp = DisplayColorState.CreateSimulatedHdr(160f, 1000f);
            var magReuse = new float[ColorSampler.MagnifierCols * ColorSampler.MagnifierRows * 4];
            var swMag = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++)
            {
                int px = 100 + (i % 1000);
                int py = 100 + ((i * 3) % 800);
                ColorSampler.SamplePixelFromFp16(fp16Bench, bw, bh, px, py, info, benchDisp, previewSdrLayer: true);
                ColorSampler.BuildMagnifierWorkingLinearBufferFromFp16(fp16Bench, bw, bh, px, py, info, benchDisp, previewSdrLayer: true, reuseBuffer: magReuse);
            }
            swMag.Stop();
            Console.WriteLine($"  23E. 4K FP16 局部直解(800x600)耗时: {swRegCrop.Elapsed.TotalMilliseconds:F2} ms, 1000次在线SDR取色+放大镜: {swMag.Elapsed.TotalMilliseconds:F2} ms ({swMag.Elapsed.TotalMilliseconds / 1000.0:F4} ms/次)");

            Console.WriteLine("  23A-23E 文档释放置空、全屏重复 GPU 纹理消除、空闲回收、并行编码与紧凑 FP16 零解包基准全部通过。");
        }

        #endregion

        #region 24. SingleInstanceTests

        private static void TestSingleInstance()
        {
            string id = Guid.NewGuid().ToString("N");
            string mutexName = $@"Local\WinPtrSc_Test_Mutex_{id}";
            string pipeName = $"WinPtrSc_Test_Pipe_{id}";

            using (var primary = new SingleInstanceManager(mutexName, pipeName))
            {
                // 24A. 互斥锁阻止跨线程/跨进程双开（Win32 Mutex 对同一线程可重入，因此必须在独立线程验证）
                Assert(primary.TryAcquire(0), "24A 首个实例应成功获取单例锁");
                bool secondAcquired = Task.Run(() =>
                {
                    using (var second = new SingleInstanceManager(mutexName, pipeName))
                    {
                        return second.TryAcquire(0);
                    }
                }).GetAwaiter().GetResult();
                Assert(!secondAcquired, "24A 第二个实例应被单例锁拦截");

                // 24B. NamedPipe 参数转发（含带参唤醒与无参唤醒）
                var receivedArgs = new List<string[]>();
                var gotFirst = new System.Threading.ManualResetEventSlim(false);
                var gotSecond = new System.Threading.ManualResetEventSlim(false);
                primary.SecondaryInstanceActivated += (s, a) =>
                {
                    receivedArgs.Add(a);
                    if (receivedArgs.Count == 1) gotFirst.Set();
                    else if (receivedArgs.Count == 2) gotSecond.Set();
                };
                primary.StartListening();

                bool sent1 = SingleInstanceManager.TryNotifyPrimaryInstance(new[] { "--editor", @"C:\test.png" }, pipeName, 1500);
                Assert(sent1 && gotFirst.Wait(1500), "24B 主实例应在 1.5s 内收到二次实例带参消息");
                Assert(receivedArgs[0].Length == 2 &&
                       receivedArgs[0][0] == "--editor" &&
                       receivedArgs[0][1] == @"C:\test.png", "24B 转发参数应完整一致");

                bool sent2 = SingleInstanceManager.TryNotifyPrimaryInstance(Array.Empty<string>(), pipeName, 1500);
                Assert(sent2 && gotSecond.Wait(1500), "24B 主实例应在 1.5s 内收到无参唤醒消息");
                Assert(receivedArgs[1].Length == 0, "24B 无参唤醒参数列表应为空");

                // 24C. 模拟「以管理员身份重启」交棒（新线程等待旧线程主动 ReleaseLock）
                var restartedTask = Task.Run(() =>
                {
                    using (var restarted = new SingleInstanceManager(mutexName, pipeName))
                    {
                        return restarted.TryAcquire(waitTimeoutMs: 3000);
                    }
                });
                System.Threading.Thread.Sleep(120);
                primary.ReleaseLock();
                Assert(restartedTask.GetAwaiter().GetResult(), "24C 等待交棒的新实例应在旧实例释放锁后成功接管");
            }

            Console.WriteLine("  24A-24C 单例互斥锁、NamedPipe 参数转发与管理员重启交棒等待全部通过。");
        }

        #endregion

        private static void CheckPixel(LoadedImageDocument doc, int x, int y, float er, float eg, float eb, float tol, string label)
        {
            int i = (y * doc.PixelWidth + x) * 4;
            float r = doc.WorkingLinearRgba[i];
            float g = doc.WorkingLinearRgba[i + 1];
            float b = doc.WorkingLinearRgba[i + 2];
            AssertNear(r, er, tol, $"{label}.R");
            AssertNear(g, eg, tol, $"{label}.G");
            AssertNear(b, eb, tol, $"{label}.B");
        }

        private static string RunProcess(string fileName, string args)
        {
            var psi = new ProcessStartInfo(fileName, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var p = Process.Start(psi))
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0)
                    throw new Exception($"{fileName} 退出码 {p.ExitCode}: {stderr}");
                return stdout + stderr;
            }
        }
    }
}
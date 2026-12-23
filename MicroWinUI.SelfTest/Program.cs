using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using MicroWinUI.Rendering;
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

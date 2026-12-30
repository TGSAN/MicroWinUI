using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using MicroWinUI.Imaging;
using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Display;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// Win2D 自绘 HDR/WCG/SDR 图像渲染器（支持纯 GPU 零回读实时荧光笔 Multiply 与干墨水合成）
    /// </summary>
    public sealed class Win2DImageRenderer : IDisposable
    {
        private const float SdrRollOffInputMax = 64.0f;
        private const float SoftRollOffInputMax = 8.0f;

        private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut(1.0f);
        private static readonly float[] SoftRollOff090Lut = BuildGammaRollOffLut(1024, SoftRollOffInputMax, 0.90);

        private static bool _sharedDeviceCreated;
        private static bool _sharedDeviceForceSoftware;

        /// <summary>
        /// 获取共享 Win2D 设备；在无硬件 D3D11 加速的 Windows 10/虚拟机环境下自动回退至 WARP 软件渲染器。
        /// </summary>
        public static CanvasDevice GetOrCreateSharedDevice()
        {
            try
            {
                var dev = CanvasDevice.GetSharedDevice(false);
                _sharedDeviceCreated = true;
                _sharedDeviceForceSoftware = false;
                return dev;
            }
            catch
            {
                var dev = CanvasDevice.GetSharedDevice(true);
                _sharedDeviceCreated = true;
                _sharedDeviceForceSoftware = true;
                return dev;
            }
        }

        /// <summary>
        /// 仅在共享 Win2D 设备已创建时调用 DXGI Trim() 归还空闲显存/着色器缓存，不会反向触发设备初始化。
        /// </summary>
        public static void TrimSharedDeviceIfCreated()
        {
            if (!_sharedDeviceCreated)
                return;
            try
            {
                CanvasDevice.GetSharedDevice(_sharedDeviceForceSoftware).Trim();
            }
            catch { }
        }

        private readonly CanvasDevice _device;
        private CanvasSwapChain _swapChain;
        private DirectXPixelFormat _currentSwapChainFormat;
        private int _currentPixelWidth;
        private int _currentPixelHeight;

        private enum LiveInkOverlayMode
        {
            None,
            HighlighterMultiply,
            SourceOverLinear
        }

        // 纯 GPU 实时荧光笔 / 铅笔掩膜（复用，仅在尺寸变更时重建）
        private CanvasRenderTarget _liveMaskRt;
        private int _liveMaskW;
        private int _liveMaskH;
        private LiveInkOverlayMode _liveOverlayMode = LiveInkOverlayMode.None;
        private float _liveOverlayWhiteGain = 1.0f;

        // 纯 GPU 复用 SDR 层调色目标纹理（消除滑块拖动时 CPU 重算与 66MB 纹理重建）
        private CanvasRenderTarget _sdrBaseRt;
        private int _sdrBaseW;
        private int _sdrBaseH;

        public CanvasBitmap CachedSdrBaseBitmap => _sdrBaseRt;

        // 可复用的干墨水/矢量标注 GPU 合成缓冲（静态底图缓存 + 矢量局部脏区合成，消除拖拽缩放时全图重绘）
        private CanvasRenderTarget _dryOutputRt;
        private CanvasRenderTarget _dryStaticBaseRt;
        private CanvasRenderTarget _dryPingPongRt;
        private CanvasRenderTarget _dryScratchBgra;
        private int _dryCacheW;
        private int _dryCacheH;

        private CanvasBitmap _cachedStaticBaseSource;
        private long _cachedStaticStrokeVersion = long.MinValue;
        private float _cachedStaticGain = float.NaN;
        private double _cachedStaticInkW = double.NaN;
        private double _cachedStaticInkH = double.NaN;
        private Vector2 _cachedStaticViewportOffset = Vector2.Zero;
        private float _cachedStaticStrokeScaleX = -1.0f;
        private float _cachedStaticStrokeScaleY = -1.0f;
        private long _dryStaticBaseStamp = 0;

        private bool _dryOutputInitialized = false;
        private CanvasBitmap _dryOutputStaticRef = null;
        private long _dryOutputStaticStamp = -1;
        private Rect? _lastVectorDirtyRect = null;

        private bool _disposed;
        private ColorManagementProfile _scRgbProfile;
        private ColorManagementProfile _srgbProfile;
        private float _cachedPenLutGain = float.NaN;
        private float[] _cachedPenLut;

        public CanvasDevice Device => _device;
        public CanvasSwapChain SwapChain => _swapChain;
        public bool HasLiveInkOverlay => _liveOverlayMode != LiveInkOverlayMode.None;

        private float[] GetOrBuildPenLut(float gain)
        {
            if (Math.Abs(gain - 1.0f) < 1e-4f)
                return SrgbToLinearLut;
            if (_cachedPenLut != null && Math.Abs(_cachedPenLutGain - gain) < 1e-4f)
                return _cachedPenLut;
            _cachedPenLutGain = gain;
            _cachedPenLut = BuildSrgbToLinearLut(gain);
            return _cachedPenLut;
        }

        private void EnsureCachedColorProfiles(DirectXPixelFormat targetFormat)
        {
            if (targetFormat == DirectXPixelFormat.R16G16B16A16Float)
                return;
            if (_scRgbProfile == null)
                _scRgbProfile = new ColorManagementProfile(CanvasColorSpace.ScRgb);
            if (_srgbProfile == null)
                _srgbProfile = new ColorManagementProfile(CanvasColorSpace.Srgb);
        }

        public Win2DImageRenderer(CanvasDevice device = null)
        {
            if (device != null)
            {
                _device = device;
            }
            else
            {
                _device = CanvasDevice.GetSharedDevice();
                _sharedDeviceCreated = true;
            }
        }

        private static float[] BuildSrgbToLinearLut(float gain)
        {
            float[] lut = new float[256];
            for (int i = 0; i < 256; i++)
            {
                lut[i] = (float)(ColorMath.SrgbToLinear(i / 255.0) * gain);
            }
            return lut;
        }

        private static double ScalarRollOff(double x, double knee)
        {
            if (x <= 0.0) return 0.0;
            if (x <= knee) return x;
            double headroom = 1.0 - knee;
            double excess = x - knee;
            return knee + headroom * (excess / (excess + headroom));
        }

        private static float[] BuildGammaRollOffLut(int size, double maxInput, double knee)
        {
            float[] lut = new float[size];
            double invMaxIdx = 1.0 / (size - 1);
            for (int i = 0; i < size; i++)
            {
                double y = i * invMaxIdx;
                double y2 = y * y;
                double x = maxInput * y2 * y2;
                lut[i] = (float)ScalarRollOff(x, knee);
            }
            return lut;
        }

        private static float[] BuildPreSaturationSdrLut(
            int size,
            double maxInput,
            bool applyHighlightRollOff,
            double knee,
            double expGain,
            bool hasContrast,
            double contrast)
        {
            float[] lut = new float[size];
            double invMaxIdx = 1.0 / (size - 1);
            for (int i = 0; i < size; i++)
            {
                double y = i * invMaxIdx;
                double y2 = y * y;
                double x = maxInput * y2 * y2;
                double v = applyHighlightRollOff ? ScalarRollOff(x, knee) : x;
                v *= expGain;
                if (hasContrast)
                {
                    double s = ColorMath.LinearToSrgb(Math.Min(1.0, v));
                    s = ColorMath.Clamp01((s - 0.5) * contrast + 0.5);
                    v = ColorMath.SrgbToLinear(s);
                }
                lut[i] = (float)v;
            }
            return lut;
        }

        /// <summary>
        /// 纯 GPU 渲染 Ultra HDR / HDR 独立 SDR 基础层（零 CPU 回读/上传，4K 实测约 1.8 ms/帧）。
        /// 精确对齐 CPU ImageEditorPipeline.BuildUltraHdrSdrBaseLinearRgba 的曝光 EV、sRGB 对比度、BT.709 饱和度与高光滚降。
        /// </summary>
        public static void RenderUltraHdrSdrBaseOnGpu(
            CanvasDevice device,
            CanvasBitmap sourceBitmap,
            bool isOriginalSdrSource,
            LuminanceReference lumRef,
            UltraHdrSdrLayerSettings settings,
            CanvasRenderTarget targetRt,
            float sdrReferenceWhiteNits = 203.0f)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (sourceBitmap == null) throw new ArgumentNullException(nameof(sourceBitmap));
            if (targetRt == null) throw new ArgumentNullException(nameof(targetRt));

            settings ??= new UltraHdrSdrLayerSettings();
            bool hasExposure = Math.Abs(settings.ExposureEv) >= 1e-4f;
            bool hasContrast = Math.Abs(settings.Contrast - 1.0f) >= 1e-4f;
            bool hasSaturation = Math.Abs(settings.Saturation - 1.0f) >= 1e-4f;
            bool preserveSdr = settings.PreserveSdrUnchanged || settings.HighlightRollOffKnee >= 0.999f;

            var disposables = new List<IDisposable>();
            try
            {
                ICanvasImage current = sourceBitmap;

                // 1. 预饱和阶段：白点对齐 +（保护 SDR 硬截切 / 柔和滚降）+ 曝光 EV + sRGB 感官对比度
                double expGain = hasExposure ? Math.Pow(2.0, settings.ExposureEv) : 1.0;
                if (!isOriginalSdrSource)
                {
                    float safeRefWhite = sdrReferenceWhiteNits > 10.0f
                        ? sdrReferenceWhiteNits
                        : (float)ColorMath.DefaultSdrReferenceWhiteNits;
                    float toRel = lumRef == LuminanceReference.HdrAbsolute80Nits
                        ? (float)(ColorMath.ScRgbWhiteNits / safeRefWhite)
                        : 1.0f;

                    if (preserveSdr)
                    {
                        // 保护 SDR 不变：单 Pass 白点缩放并精确硬截切到 [0, 1]（纯白严格 1.0，暗部/中间调零变色）
                        var clipEff = new ColorMatrixEffect
                        {
                            Source = current,
                            ColorMatrix = new Matrix5x4
                            {
                                M11 = toRel,
                                M22 = toRel,
                                M33 = toRel,
                                M44 = 1.0f
                            },
                            ClampOutput = true,
                            AlphaMode = CanvasAlphaMode.Premultiplied,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        };
                        disposables.Add(clipEff);
                        current = clipEff;

                        if (hasExposure || hasContrast)
                        {
                            float[] preSatLut = BuildPreSaturationSdrLut(
                                2048,
                                1.0,
                                applyHighlightRollOff: false,
                                settings.HighlightRollOffKnee,
                                expGain,
                                hasContrast,
                                settings.Contrast);
                            var gammaEff = new GammaTransferEffect
                            {
                                Source = current,
                                RedExponent = 0.25f,
                                GreenExponent = 0.25f,
                                BlueExponent = 0.25f,
                                AlphaDisable = true,
                                ClampOutput = true,
                                BufferPrecision = CanvasBufferPrecision.Precision16Float
                            };
                            var lutEff = new TableTransferEffect
                            {
                                Source = gammaEff,
                                RedTable = preSatLut,
                                GreenTable = preSatLut,
                                BlueTable = preSatLut,
                                AlphaDisable = true,
                                ClampOutput = false,
                                BufferPrecision = CanvasBufferPrecision.Precision16Float
                            };
                            disposables.Add(gammaEff);
                            disposables.Add(lutEff);
                            current = lutEff;
                        }
                    }
                    else
                    {
                        float scale = toRel / SdrRollOffInputMax;
                        float[] preSatLut = BuildPreSaturationSdrLut(
                            2048,
                            SdrRollOffInputMax,
                            applyHighlightRollOff: true,
                            settings.HighlightRollOffKnee,
                            expGain,
                            hasContrast,
                            settings.Contrast);

                        var scaleEff = new ColorMatrixEffect
                        {
                            Source = current,
                            ColorMatrix = new Matrix5x4
                            {
                                M11 = scale,
                                M22 = scale,
                                M33 = scale,
                                M44 = 1.0f
                            },
                            ClampOutput = true,
                            AlphaMode = CanvasAlphaMode.Premultiplied,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        };
                        var gammaEff = new GammaTransferEffect
                        {
                            Source = scaleEff,
                            RedExponent = 0.25f,
                            GreenExponent = 0.25f,
                            BlueExponent = 0.25f,
                            AlphaDisable = true,
                            ClampOutput = true,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        };
                        var lutEff = new TableTransferEffect
                        {
                            Source = gammaEff,
                            RedTable = preSatLut,
                            GreenTable = preSatLut,
                            BlueTable = preSatLut,
                            AlphaDisable = true,
                            ClampOutput = false,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        };
                        disposables.Add(scaleEff);
                        disposables.Add(gammaEff);
                        disposables.Add(lutEff);
                        current = lutEff;
                    }
                }
                else if (hasExposure || hasContrast)
                {
                    float[] preSatLut = BuildPreSaturationSdrLut(
                        2048,
                        1.0,
                        applyHighlightRollOff: false,
                        settings.HighlightRollOffKnee,
                        expGain,
                        hasContrast,
                        settings.Contrast);

                    var clampEff = new ColorMatrixEffect
                    {
                        Source = current,
                        ColorMatrix = new Matrix5x4
                        {
                            M11 = 1.0f,
                            M22 = 1.0f,
                            M33 = 1.0f,
                            M44 = 1.0f
                        },
                        ClampOutput = true,
                        AlphaMode = CanvasAlphaMode.Premultiplied,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var gammaEff = new GammaTransferEffect
                    {
                        Source = clampEff,
                        RedExponent = 0.25f,
                        GreenExponent = 0.25f,
                        BlueExponent = 0.25f,
                        AlphaDisable = true,
                        ClampOutput = true,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var lutEff = new TableTransferEffect
                    {
                        Source = gammaEff,
                        RedTable = preSatLut,
                        GreenTable = preSatLut,
                        BlueTable = preSatLut,
                        AlphaDisable = true,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(clampEff);
                    disposables.Add(gammaEff);
                    disposables.Add(lutEff);
                    current = lutEff;
                }

                // 2. BT.709 饱和度矩阵（仅在需要时挂载）
                if (hasSaturation)
                {
                    float sat = settings.Saturation;
                    float invS = 1.0f - sat;
                    float rW = 0.2126f * invS;
                    float gW = 0.7152f * invS;
                    float bW = 0.0722f * invS;

                    var satEff = new ColorMatrixEffect
                    {
                        Source = current,
                        ColorMatrix = new Matrix5x4
                        {
                            M11 = rW + sat, M12 = rW,       M13 = rW,
                            M21 = gW,       M22 = gW + sat, M23 = gW,
                            M31 = bW,       M32 = bW,       M33 = bW + sat,
                            M44 = 1.0f
                        },
                        ClampOutput = false,
                        AlphaMode = CanvasAlphaMode.Straight,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(satEff);
                    current = satEff;
                }

                // 3. 结尾柔和滚降与 [0, 1] 钳位（严格对齐 CPU：纯白 1.0 在对比度模式下保持 1.0 不发灰）
                if (!hasContrast && (hasExposure || hasSaturation))
                {
                    float invSoftMax = 1.0f / SoftRollOffInputMax;
                    var scaleOut = new ColorMatrixEffect
                    {
                        Source = current,
                        ColorMatrix = new Matrix5x4
                        {
                            M11 = invSoftMax,
                            M22 = invSoftMax,
                            M33 = invSoftMax,
                            M44 = 1.0f
                        },
                        ClampOutput = true,
                        AlphaMode = CanvasAlphaMode.Premultiplied,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var gammaOut = new GammaTransferEffect
                    {
                        Source = scaleOut,
                        RedExponent = 0.25f,
                        GreenExponent = 0.25f,
                        BlueExponent = 0.25f,
                        AlphaDisable = true,
                        ClampOutput = true,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var softLutEff = new TableTransferEffect
                    {
                        Source = gammaOut,
                        RedTable = SoftRollOff090Lut,
                        GreenTable = SoftRollOff090Lut,
                        BlueTable = SoftRollOff090Lut,
                        AlphaDisable = true,
                        ClampOutput = true,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(scaleOut);
                    disposables.Add(gammaOut);
                    disposables.Add(softLutEff);
                    current = softLutEff;
                }
                else if (hasContrast && hasSaturation)
                {
                    var clampOut = new ColorMatrixEffect
                    {
                        Source = current,
                        ColorMatrix = new Matrix5x4
                        {
                            M11 = 1.0f,
                            M22 = 1.0f,
                            M33 = 1.0f,
                            M44 = 1.0f
                        },
                        ClampOutput = true,
                        AlphaMode = CanvasAlphaMode.Premultiplied,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(clampOut);
                    current = clampOut;
                }

                using (var ds = targetRt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    ds.DrawImage(current);
                }
            }
            finally
            {
                for (int i = disposables.Count - 1; i >= 0; i--)
                {
                    disposables[i].Dispose();
                }
            }
        }

        /// <summary>
        /// 复用渲染器内部显存纹理执行纯 GPU SDR 层调色。
        /// 保留原 SDR 层且未调节曝光/对比度/饱和度时直接返回 sourceBitmap（零 GPU Pass）。
        /// </summary>
        public CanvasBitmap RenderUltraHdrSdrBaseOnGpuCached(
            CanvasBitmap sourceBitmap,
            bool isOriginalSdrSource,
            LuminanceReference lumRef,
            UltraHdrSdrLayerSettings settings,
            float sdrReferenceWhiteNits = 203.0f)
        {
            if (_disposed || sourceBitmap == null) return sourceBitmap;

            settings ??= new UltraHdrSdrLayerSettings();
            bool hasExposure = Math.Abs(settings.ExposureEv) >= 1e-4f;
            bool hasContrast = Math.Abs(settings.Contrast - 1.0f) >= 1e-4f;
            bool hasSaturation = Math.Abs(settings.Saturation - 1.0f) >= 1e-4f;

            if (isOriginalSdrSource && !hasExposure && !hasContrast && !hasSaturation)
            {
                return sourceBitmap;
            }

            int width = (int)sourceBitmap.SizeInPixels.Width;
            int height = (int)sourceBitmap.SizeInPixels.Height;

            if (_sdrBaseRt == null || _sdrBaseW != width || _sdrBaseH != height)
            {
                _sdrBaseRt?.Dispose();
                _sdrBaseRt = new CanvasRenderTarget(
                    _device, width, height, 96.0f,
                    DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
                _sdrBaseW = width;
                _sdrBaseH = height;
            }

            RenderUltraHdrSdrBaseOnGpu(_device, sourceBitmap, isOriginalSdrSource, lumRef, settings, _sdrBaseRt, sdrReferenceWhiteNits);

            // 复用同一 _sdrBaseRt 引用时必须使干墨水静态底图缓存失效，避免返回旧画面
            if (ReferenceEquals(_cachedStaticBaseSource, _sdrBaseRt))
            {
                _cachedStaticBaseSource = null;
                _dryOutputInitialized = false;
                _lastVectorDirtyRect = null;
                _dryStaticBaseStamp++;
            }

            return _sdrBaseRt;
        }

        /// <summary>
        /// 为目标显示器色彩状态选择最佳 SwapChain 像素格式
        /// </summary>
        public DirectXPixelFormat SelectTargetPixelFormat(DisplayColorState display)
        {
            if (display != null && display.UsesFp16SwapChain &&
                _device.IsPixelFormatSupported(DirectXPixelFormat.R16G16B16A16Float))
            {
                return DirectXPixelFormat.R16G16B16A16Float;
            }
            return DirectXPixelFormat.B8G8R8A8UIntNormalized;
        }

        /// <summary>
        /// 计算 SwapChain 的 DXGI 缩放矩阵。
        /// 注意：SwapChainPanel 已自动应用 CompositionScale（DPI × ZoomFactor），
        /// 因此 TransformMatrix 只需将 SwapChain 物理像素映射到面板逻辑尺寸，绝不能再乘 CompositionScaleX/Y！
        /// </summary>
        public static Matrix3x2 ComputeSwapChainTransform(
            double logicalWidth,
            double logicalHeight,
            int swapChainPixelWidth,
            int swapChainPixelHeight)
        {
            float scaleX = (float)(logicalWidth / Math.Max(1, swapChainPixelWidth));
            float scaleY = (float)(logicalHeight / Math.Max(1, swapChainPixelHeight));
            return Matrix3x2.CreateScale(scaleX, scaleY);
        }

        /// <summary>
        /// 纯 GPU 更新实时荧光笔白底 sRGB 滤光掩膜（零 GetPixelBytes / 零 SetPixelBytes）
        /// </summary>
        public void UpdateLiveHighlighterMask(
            InkStroke liveStroke,
            double inkCanvasWidth,
            double inkCanvasHeight,
            LoadedImageDocument document)
        {
            if (_disposed || liveStroke == null || document == null)
                return;

            int maxDim = Math.Min((int)_device.MaximumBitmapSizeInPixels, 8192);
            ComputeTargetSize(document.PixelWidth, document.PixelHeight, maxDim, out int targetPxW, out int targetPxH);

            if (_liveMaskRt == null || _liveMaskW != targetPxW || _liveMaskH != targetPxH)
            {
                _liveMaskRt?.Dispose();
                _liveMaskRt = new CanvasRenderTarget(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    CanvasAlphaMode.Premultiplied);
                _liveMaskW = targetPxW;
                _liveMaskH = targetPxH;
            }

            var clone = liveStroke.Clone();
            var attr = clone.DrawingAttributes;
            attr.DrawAsHighlighter = false;
            attr.Color = Color.FromArgb(255, attr.Color.R, attr.Color.G, attr.Color.B);
            clone.DrawingAttributes = attr;

            float scaleX = inkCanvasWidth > 0 ? (float)(targetPxW / inkCanvasWidth) : 1.0f;
            float scaleY = inkCanvasHeight > 0 ? (float)(targetPxH / inkCanvasHeight) : 1.0f;

            using (var ds = _liveMaskRt.CreateDrawingSession())
            {
                // 透明底绘制不透明纯色荧光笔，配合 UnPremul -> sRGB->Linear -> Premul -> (C - A + 1)
                // 得到物理精确的线性滤光图 M = 1 - sa + sa * H_lin（连抗锯齿边缘都与 CPU 路径 100% 一致）
                ds.Clear(Colors.Transparent);
                if (!float.IsNaN(scaleX) && !float.IsNaN(scaleY) && !float.IsInfinity(scaleX) && !float.IsInfinity(scaleY))
                {
                    ds.Transform = Matrix3x2.CreateScale(scaleX, scaleY);
                }
                ds.DrawInk(new[] { clone });
            }

            _liveOverlayMode = LiveInkOverlayMode.HighlighterMultiply;
        }

        /// <summary>
        /// 纯 GPU 更新实时普通/铅笔笔迹 sRGB 掩膜（保持原始 DrawingAttributes，零 CPU 回读/上传）。
        /// 在 RenderToSession 中按线性 Source-Over 与底图精确合成，确保绘制时、松手后与保存输出 100% 一致。
        /// </summary>
        public void UpdateLiveSourceOverInkMask(
            InkStroke liveStroke,
            double inkCanvasWidth,
            double inkCanvasHeight,
            LoadedImageDocument document,
            float inkWhiteGain)
        {
            if (_disposed || liveStroke == null || document == null)
                return;

            int maxDim = Math.Min((int)_device.MaximumBitmapSizeInPixels, 8192);
            ComputeTargetSize(document.PixelWidth, document.PixelHeight, maxDim, out int targetPxW, out int targetPxH);

            if (_liveMaskRt == null || _liveMaskW != targetPxW || _liveMaskH != targetPxH)
            {
                _liveMaskRt?.Dispose();
                _liveMaskRt = new CanvasRenderTarget(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    CanvasAlphaMode.Premultiplied);
                _liveMaskW = targetPxW;
                _liveMaskH = targetPxH;
            }

            float scaleX = inkCanvasWidth > 0 ? (float)(targetPxW / inkCanvasWidth) : 1.0f;
            float scaleY = inkCanvasHeight > 0 ? (float)(targetPxH / inkCanvasHeight) : 1.0f;

            using (var ds = _liveMaskRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                if (!float.IsNaN(scaleX) && !float.IsNaN(scaleY) && !float.IsInfinity(scaleX) && !float.IsInfinity(scaleY))
                {
                    ds.Transform = Matrix3x2.CreateScale(scaleX, scaleY);
                }
                ds.DrawInk(new[] { liveStroke });
            }

            _liveOverlayWhiteGain = inkWhiteGain;
            _liveOverlayMode = LiveInkOverlayMode.SourceOverLinear;
        }

        /// <summary>
        /// 为分屏切片纯 GPU 更新实时荧光笔滤光掩膜（笔迹以全虚拟桌面物理像素坐标系存储）
        /// </summary>
        public void UpdateLiveHighlighterMaskForSlice(
            InkStroke liveStroke,
            int targetPxW,
            int targetPxH,
            Vector2 viewportOffsetPx)
        {
            if (_disposed || liveStroke == null || targetPxW <= 0 || targetPxH <= 0)
                return;

            if (_liveMaskRt == null || _liveMaskW != targetPxW || _liveMaskH != targetPxH)
            {
                _liveMaskRt?.Dispose();
                _liveMaskRt = new CanvasRenderTarget(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    CanvasAlphaMode.Premultiplied);
                _liveMaskW = targetPxW;
                _liveMaskH = targetPxH;
            }

            var clone = liveStroke.Clone();
            var attr = clone.DrawingAttributes;
            attr.DrawAsHighlighter = false;
            attr.Color = Color.FromArgb(255, attr.Color.R, attr.Color.G, attr.Color.B);
            clone.DrawingAttributes = attr;

            using (var ds = _liveMaskRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                ds.Transform = Matrix3x2.CreateTranslation(-viewportOffsetPx.X, -viewportOffsetPx.Y);
                ds.DrawInk(new[] { clone });
            }

            _liveOverlayMode = LiveInkOverlayMode.HighlighterMultiply;
        }

        /// <summary>
        /// 为分屏切片纯 GPU 更新实时圆珠笔/铅笔笔迹 sRGB 掩膜（笔迹以全虚拟桌面物理像素坐标系存储）
        /// </summary>
        public void UpdateLiveSourceOverInkMaskForSlice(
            InkStroke liveStroke,
            int targetPxW,
            int targetPxH,
            Vector2 viewportOffsetPx,
            float inkWhiteGain)
        {
            if (_disposed || liveStroke == null || targetPxW <= 0 || targetPxH <= 0)
                return;

            if (_liveMaskRt == null || _liveMaskW != targetPxW || _liveMaskH != targetPxH)
            {
                _liveMaskRt?.Dispose();
                _liveMaskRt = new CanvasRenderTarget(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    CanvasAlphaMode.Premultiplied);
                _liveMaskW = targetPxW;
                _liveMaskH = targetPxH;
            }

            using (var ds = _liveMaskRt.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                ds.Transform = Matrix3x2.CreateTranslation(-viewportOffsetPx.X, -viewportOffsetPx.Y);
                ds.DrawInk(new[] { liveStroke });
            }

            _liveOverlayWhiteGain = inkWhiteGain;
            _liveOverlayMode = LiveInkOverlayMode.SourceOverLinear;
        }

        /// <summary>
        /// 清除实时荧光笔叠加滤光掩膜
        /// </summary>
        public void ClearLiveHighlighterMask()
        {
            ClearLiveInkOverlay();
        }

        /// <summary>
        /// 清除实时 GPU 笔迹叠加层（荧光笔 Multiply 与铅笔线性 Source-Over 共用）
        /// </summary>
        public void ClearLiveInkOverlay()
        {
            _liveOverlayMode = LiveInkOverlayMode.None;
        }

        private static void ComputeTargetSize(int srcW, int srcH, int maxDim, out int targetW, out int targetH)
        {
            targetW = Math.Max(1, Math.Min(srcW, maxDim));
            targetH = Math.Max(1, Math.Min(srcH, maxDim));
            if (srcW > maxDim || srcH > maxDim)
            {
                double scale = Math.Min((double)maxDim / srcW, (double)maxDim / srcH);
                targetW = Math.Max(1, (int)Math.Round(srcW * scale));
                targetH = Math.Max(1, (int)Math.Round(srcH * scale));
            }
        }

        /// <summary>
        /// 根据文档像素尺寸、UI 逻辑尺寸、DPI 与显示器色彩状态更新并绘制 CanvasSwapChainPanel
        /// </summary>
        public void RenderToPanel(
            CanvasSwapChainPanel panel,
            LoadedImageDocument document,
            DisplayColorState display,
            double logicalWidth,
            double logicalHeight,
            bool syncVBlank = true,
            Action<CanvasDrawingSession, Rect, DisplayColorState, DirectXPixelFormat> afterRenderOverlay = null)
        {
            var displayBitmap = document?.ActiveDisplayGpuBitmap;
            if (_disposed || panel == null || document == null || displayBitmap == null)
                return;

            if (logicalWidth <= 0 || logicalHeight <= 0)
                return;

            int maxDim = Math.Min((int)_device.MaximumBitmapSizeInPixels, 8192);
            ComputeTargetSize(document.PixelWidth, document.PixelHeight, maxDim, out int targetPxW, out int targetPxH);

            // 若处于“预览 SDR 层”模式，使用临时 SDR 相对亮度描述渲染，不修改原文档 ColorInfo
            var renderColorInfo = document.ColorInfo;
            if (document.PreviewSdrLayer)
            {
                renderColorInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };
            }

            RenderSliceToPanel(
                panel,
                displayBitmap,
                renderColorInfo,
                display,
                targetPxW,
                targetPxH,
                logicalWidth,
                logicalHeight,
                drawCheckerboard: document.HasAlpha,
                syncVBlank: syncVBlank,
                afterRenderOverlay: afterRenderOverlay);
        }

        /// <summary>
        /// 直接将指定切片 GPU 位图（已合成或底图）渲染到 CanvasSwapChainPanel，支持在同一会话内叠加覆盖层 UI（选区暗罩/框/把手/光标）。
        /// </summary>
        public void RenderSliceToPanel(
            CanvasSwapChainPanel panel,
            CanvasBitmap displayBitmap,
            ImageColorInfo renderColorInfo,
            DisplayColorState display,
            int targetPxW,
            int targetPxH,
            double logicalWidth,
            double logicalHeight,
            bool drawCheckerboard = false,
            bool syncVBlank = true,
            Action<CanvasDrawingSession, Rect, DisplayColorState, DirectXPixelFormat> afterRenderOverlay = null,
            bool forceSdrSwapChain = false)
        {
            if (_disposed || panel == null || displayBitmap == null)
                return;

            if (logicalWidth <= 0 || logicalHeight <= 0 || targetPxW <= 0 || targetPxH <= 0)
                return;

            DirectXPixelFormat targetFormat = forceSdrSwapChain
                ? DirectXPixelFormat.B8G8R8A8UIntNormalized
                : SelectTargetPixelFormat(display);

            if (_swapChain == null ||
                _currentSwapChainFormat != targetFormat ||
                _currentPixelWidth != targetPxW ||
                _currentPixelHeight != targetPxH)
            {
                var old = _swapChain;
                _swapChain = new CanvasSwapChain(
                    _device,
                    targetPxW,
                    targetPxH,
                    96.0f,
                    targetFormat,
                    2,
                    CanvasAlphaMode.Premultiplied);
                _currentSwapChainFormat = targetFormat;
                _currentPixelWidth = targetPxW;
                _currentPixelHeight = targetPxH;
                panel.SwapChain = _swapChain;
                old?.Dispose();
            }

            // 将 SwapChain 物理像素映射到面板逻辑尺寸（SwapChainPanel 会自动叠加 CompositionScale）
            _swapChain.TransformMatrix = ComputeSwapChainTransform(logicalWidth, logicalHeight, targetPxW, targetPxH);

            bool needColorProfiles = targetFormat != DirectXPixelFormat.R16G16B16A16Float;
            if (needColorProfiles)
            {
                EnsureCachedColorProfiles(targetFormat);
            }

            var destRect = new Rect(0, 0, targetPxW, targetPxH);
            using (var ds = _swapChain.CreateDrawingSession(Colors.Transparent))
            {
                RenderToSession(
                    ds,
                    displayBitmap,
                    renderColorInfo,
                    display,
                    targetFormat,
                    destRect,
                    drawCheckerboard: drawCheckerboard,
                    liveHighlighterMaskBgra: _liveOverlayMode == LiveInkOverlayMode.HighlighterMultiply ? _liveMaskRt : null,
                    liveSourceOverInkBgra: _liveOverlayMode == LiveInkOverlayMode.SourceOverLinear ? _liveMaskRt : null,
                    liveSourceOverWhiteGain: _liveOverlayWhiteGain,
                    cachedScRgbProfile: needColorProfiles ? _scRgbProfile : null,
                    cachedSrgbProfile: needColorProfiles ? _srgbProfile : null);

                afterRenderOverlay?.Invoke(ds, destRect, display, targetFormat);
            }

            if (syncVBlank)
                _swapChain.Present();
            else
                _swapChain.Present(0);
        }

        /// <summary>
        /// 纯 GPU 干墨水与矢量标注合成（零 CPU 像素回读/上传）。
        /// 同时精确支持普通笔迹（Source-Over + SDR 白点增益）、荧光笔（线性 Multiply，保留 HDR > 1.0 亮度）及矢量标注。
        /// 返回的 CanvasRenderTarget 由调用方负责托管与释放。
        /// </summary>
        public static CanvasRenderTarget CompositeDryInkOnGpu(
            CanvasDevice device,
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain)
        {
            return CompositeDryInkOnGpu(device, baseBitmap, strokes, inkCanvasWidth, inkCanvasHeight, inkWhiteGain, null, null);
        }

        /// <summary>
        /// 复用渲染器内部显存缓冲执行纯 GPU 干墨水与矢量标注合成（静态底图缓存 + 矢量局部脏区合成）。
        /// 返回的纹理所有权归 Win2DImageRenderer 所有，调用方不得 Dispose（传入 SetPreviewGpuBitmap 时设 takeOwnership: false）。
        /// </summary>
        public CanvasBitmap CompositeDryInkOnGpuCached(
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            IReadOnlyList<VectorAnnotation> annotations = null,
            Guid? editingTextId = null,
            long strokesVersion = -1,
            IReadOnlyList<long> strokeZOrders = null,
            Vector2 viewportOffsetPx = default,
            float strokeScaleX = -1.0f,
            float strokeScaleY = -1.0f)
        {
            if (_disposed || baseBitmap == null) return baseBitmap;

            int width = (int)baseBitmap.SizeInPixels.Width;
            int height = (int)baseBitmap.SizeInPixels.Height;

            bool hasStrokes = strokes != null && strokes.Count > 0;
            bool hasVisibleAnnotations = HasVisibleAnnotations(annotations, editingTextId);
            if (!hasStrokes && !hasVisibleAnnotations)
            {
                _dryOutputInitialized = false;
                _dryOutputStaticRef = null;
                _lastVectorDirtyRect = null;
                return baseBitmap;
            }

            EnsureDryCacheTargets(width, height);

            // 若存在笔迹画在可见矢量之上（交错图层），复用显存缓冲按统一 ZOrder 顺序逐批合成
            bool allVectorsAboveAllStrokes = LayerOrderHelper.IsAllVectorsAboveAllStrokes(
                strokes, strokeZOrders, annotations, editingTextId);
            if (!allVectorsAboveAllStrokes)
            {
                CompositeDryInkCore(
                    _device,
                    baseBitmap,
                    strokes,
                    inkCanvasWidth,
                    inkCanvasHeight,
                    inkWhiteGain,
                    annotations,
                    editingTextId,
                    ref _dryOutputRt,
                    ref _dryPingPongRt,
                    _dryScratchBgra,
                    disposeIntermediatesOnFailure: false,
                    strokeZOrders: strokeZOrders,
                    viewportOffsetPx: viewportOffsetPx,
                    strokeScaleX: strokeScaleX,
                    strokeScaleY: strokeScaleY);

                _dryOutputInitialized = false;
                _dryOutputStaticRef = null;
                _lastVectorDirtyRect = null;
                return _dryOutputRt;
            }

            // 1. 解析或更新静态底图缓存（baseBitmap + 干墨水笔迹）
            CanvasBitmap staticSource;
            if (!hasStrokes)
            {
                if (!ReferenceEquals(_cachedStaticBaseSource, baseBitmap))
                {
                    _cachedStaticBaseSource = baseBitmap;
                    _dryStaticBaseStamp++;
                }
                staticSource = baseBitmap;
            }
            else
            {
                bool canReuseStatic =
                    strokesVersion >= 0 &&
                    _dryStaticBaseRt != null &&
                    ReferenceEquals(_cachedStaticBaseSource, baseBitmap) &&
                    _cachedStaticStrokeVersion == strokesVersion &&
                    Math.Abs(_cachedStaticGain - inkWhiteGain) < 1e-4f &&
                    Math.Abs(_cachedStaticInkW - inkCanvasWidth) < 0.01 &&
                    Math.Abs(_cachedStaticInkH - inkCanvasHeight) < 0.01 &&
                    Math.Abs(_cachedStaticViewportOffset.X - viewportOffsetPx.X) < 0.01f &&
                    Math.Abs(_cachedStaticViewportOffset.Y - viewportOffsetPx.Y) < 0.01f &&
                    Math.Abs(_cachedStaticStrokeScaleX - strokeScaleX) < 1e-4f &&
                    Math.Abs(_cachedStaticStrokeScaleY - strokeScaleY) < 1e-4f;

                if (!canReuseStatic)
                {
                    if (_dryStaticBaseRt == null)
                    {
                        _dryStaticBaseRt = new CanvasRenderTarget(
                            _device, width, height, 96.0f,
                            DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
                    }

                    CompositeDryInkCore(
                        _device,
                        baseBitmap,
                        strokes,
                        inkCanvasWidth,
                        inkCanvasHeight,
                        inkWhiteGain,
                        annotations: null,
                        editingTextId: null,
                        ref _dryStaticBaseRt,
                        ref _dryPingPongRt,
                        _dryScratchBgra,
                        disposeIntermediatesOnFailure: false,
                        strokeZOrders: strokeZOrders,
                        viewportOffsetPx: viewportOffsetPx,
                        strokeScaleX: strokeScaleX,
                        strokeScaleY: strokeScaleY);

                    _cachedStaticBaseSource = baseBitmap;
                    _cachedStaticStrokeVersion = strokesVersion;
                    _cachedStaticGain = inkWhiteGain;
                    _cachedStaticInkW = inkCanvasWidth;
                    _cachedStaticInkH = inkCanvasHeight;
                    _cachedStaticViewportOffset = viewportOffsetPx;
                    _cachedStaticStrokeScaleX = strokeScaleX;
                    _cachedStaticStrokeScaleY = strokeScaleY;
                    _dryStaticBaseStamp++;
                    _dryOutputInitialized = false;
                    _lastVectorDirtyRect = null;
                }

                staticSource = _dryStaticBaseRt;
            }

            // 2. 只有干笔迹无可见矢量标注时直接返回静态层
            if (!hasVisibleAnnotations)
            {
                _dryOutputInitialized = false;
                _dryOutputStaticRef = null;
                _lastVectorDirtyRect = null;
                return staticSource;
            }

            // 3. 合成矢量标注：静态层未变且脏区面积 < 65% 时走极速局部脏区合成
            float[] penLut = GetOrBuildPenLut(inkWhiteGain);

            Matrix3x2 vectorTransform = (Math.Abs(viewportOffsetPx.X) > 0.001f || Math.Abs(viewportOffsetPx.Y) > 0.001f)
                ? Matrix3x2.CreateTranslation(-viewportOffsetPx.X, -viewportOffsetPx.Y)
                : Matrix3x2.Identity;

            Rect? curVecBounds = ComputeVisibleAnnotationsDirtyRect(annotations, editingTextId, width, height, viewportOffsetPx);
            bool canIncremental =
                _dryOutputInitialized &&
                ReferenceEquals(_dryOutputStaticRef, staticSource) &&
                _dryOutputStaticStamp == _dryStaticBaseStamp;

            if (canIncremental)
            {
                Rect? merged = UnionRect(_lastVectorDirtyRect, curVecBounds);
                if (!merged.HasValue)
                    return _dryOutputRt;

                Rect dirty = ClampAndSnapRect(merged.Value, width, height);
                if (dirty.Width > 0 && dirty.Height > 0 && (dirty.Width * dirty.Height) < (width * height * 0.65))
                {
                    using (var dsOut = _dryOutputRt.CreateDrawingSession())
                    {
                        dsOut.Blend = CanvasBlend.Copy;
                        dsOut.DrawImage(staticSource, dirty, dirty);
                    }

                    if (curVecBounds.HasValue)
                    {
                        using (var dsVec = _dryScratchBgra.CreateDrawingSession())
                        {
                            dsVec.Blend = CanvasBlend.Copy;
                            dsVec.FillRectangle(dirty, Colors.Transparent);
                            dsVec.Blend = CanvasBlend.SourceOver;
                            dsVec.Transform = vectorTransform;
                            using (dsVec.CreateLayer(1.0f, new Rect(dirty.X + viewportOffsetPx.X, dirty.Y + viewportOffsetPx.Y, dirty.Width, dirty.Height)))
                            {
                                VectorAnnotationRenderer.DrawAnnotations(dsVec, annotations, editingTextId);
                            }
                        }

                        using (var crop = new CropEffect { Source = _dryScratchBgra, SourceRectangle = dirty })
                        using (var table = new TableTransferEffect
                        {
                            Source = crop,
                            RedTable = penLut,
                            GreenTable = penLut,
                            BlueTable = penLut,
                            ClampOutput = false,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        })
                        using (var dsOut = _dryOutputRt.CreateDrawingSession())
                        {
                            dsOut.DrawImage(table, dirty, dirty);
                        }
                    }

                    _lastVectorDirtyRect = curVecBounds;
                    return _dryOutputRt;
                }
            }

            // 全图回退路径（首次、静态层变更或脏区面积 >= 65%）
            using (var dsOut = _dryOutputRt.CreateDrawingSession())
            {
                dsOut.Clear(Colors.Transparent);
                dsOut.DrawImage(staticSource);
            }

            using (var dsVec = _dryScratchBgra.CreateDrawingSession())
            {
                dsVec.Clear(Colors.Transparent);
                dsVec.Transform = vectorTransform;
                VectorAnnotationRenderer.DrawAnnotations(dsVec, annotations, editingTextId);
            }

            using (var table = new TableTransferEffect
            {
                Source = _dryScratchBgra,
                RedTable = penLut,
                GreenTable = penLut,
                BlueTable = penLut,
                ClampOutput = false,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            })
            using (var dsOut = _dryOutputRt.CreateDrawingSession())
            {
                dsOut.DrawImage(table);
            }

            _dryOutputInitialized = true;
            _dryOutputStaticRef = staticSource;
            _dryOutputStaticStamp = _dryStaticBaseStamp;
            _lastVectorDirtyRect = curVecBounds;
            return _dryOutputRt;
        }

        /// <summary>
        /// 使干墨水/矢量缓存失效（在底图原地变更、重置文档等场景调用）
        /// </summary>
        public void InvalidateDryCache()
        {
            _dryOutputInitialized = false;
            _dryOutputStaticRef = null;
            _lastVectorDirtyRect = null;
            _cachedStaticBaseSource = null;
            _cachedStaticStrokeVersion = long.MinValue;
            _dryStaticBaseStamp++;
        }

        private static Rect? ComputeVisibleAnnotationsDirtyRect(
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? editingTextId,
            int width,
            int height,
            Vector2 viewportOffsetPx = default)
        {
            if (annotations == null || annotations.Count == 0)
                return null;

            Rect? union = null;
            for (int i = 0; i < annotations.Count; i++)
            {
                var item = annotations[i];
                if (item == null) continue;

                if (editingTextId.HasValue && item.Id == editingTextId.Value)
                {
                    if (!(item.Kind == AnnotationKind.Text && !string.IsNullOrEmpty(item.Text)))
                    {
                        continue;
                    }
                }

                Rect b = item.GetBounds();
                double pad;
                switch (item.Kind)
                {
                    case AnnotationKind.Rectangle:
                    case AnnotationKind.Ellipse:
                        pad = item.StrokeThickness + 10.0;
                        break;
                    case AnnotationKind.Arrow:
                        pad = Math.Max(item.StrokeThickness * 6.0, 56.0);
                        break;
                    case AnnotationKind.Text:
                        pad = Math.Max(item.FontSize * 0.75, item.TextOutlineThickness * 4.0) + 28.0;
                        break;
                    default:
                        pad = 16.0;
                        break;
                }

                var expanded = new Rect(
                    b.Left - pad - viewportOffsetPx.X,
                    b.Top - pad - viewportOffsetPx.Y,
                    b.Width + pad * 2.0,
                    b.Height + pad * 2.0);
                union = UnionRect(union, expanded);
            }

            if (!union.HasValue)
                return null;

            Rect clamped = ClampAndSnapRect(union.Value, width, height);
            return (clamped.Width > 0 && clamped.Height > 0) ? clamped : (Rect?)null;
        }

        private static Rect? UnionRect(Rect? a, Rect? b)
        {
            if (!a.HasValue) return b;
            if (!b.HasValue) return a;
            double left = Math.Min(a.Value.Left, b.Value.Left);
            double top = Math.Min(a.Value.Top, b.Value.Top);
            double right = Math.Max(a.Value.Right, b.Value.Right);
            double bottom = Math.Max(a.Value.Bottom, b.Value.Bottom);
            return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
        }

        private static Rect ClampAndSnapRect(Rect rect, int width, int height)
        {
            double left = Math.Max(0.0, Math.Floor(rect.Left));
            double top = Math.Max(0.0, Math.Floor(rect.Top));
            double right = Math.Min(width, Math.Ceiling(rect.Right));
            double bottom = Math.Min(height, Math.Ceiling(rect.Bottom));
            if (right <= left || bottom <= top)
                return new Rect(0, 0, 0, 0);
            return new Rect(left, top, right - left, bottom - top);
        }

        private void EnsureDryCacheTargets(int width, int height)
        {
            if (_dryOutputRt != null && _dryScratchBgra != null && _dryCacheW == width && _dryCacheH == height)
                return;

            DisposeDryCacheTargets();
            _dryOutputRt = new CanvasRenderTarget(
                _device, width, height, 96.0f,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
            _dryScratchBgra = new CanvasRenderTarget(
                _device, width, height, 96.0f,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
            _dryCacheW = width;
            _dryCacheH = height;
        }

        private void DisposeDryCacheTargets()
        {
            _dryOutputRt?.Dispose();
            _dryOutputRt = null;
            _dryStaticBaseRt?.Dispose();
            _dryStaticBaseRt = null;
            _dryPingPongRt?.Dispose();
            _dryPingPongRt = null;
            _dryScratchBgra?.Dispose();
            _dryScratchBgra = null;
            _dryCacheW = 0;
            _dryCacheH = 0;

            _cachedStaticBaseSource = null;
            _cachedStaticStrokeVersion = long.MinValue;
            _cachedStaticGain = float.NaN;
            _cachedStaticInkW = double.NaN;
            _cachedStaticInkH = double.NaN;
            _dryOutputInitialized = false;
            _dryOutputStaticRef = null;
            _dryOutputStaticStamp = -1;
            _lastVectorDirtyRect = null;
        }

        public static bool HasVisibleAnnotations(IReadOnlyList<VectorAnnotation> annotations, Guid? editingTextId = null)
        {
            if (annotations == null) return false;
            for (int i = 0; i < annotations.Count; i++)
            {
                if (LayerOrderHelper.IsAnnotationVisible(annotations[i], editingTextId))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 纯 GPU 干墨水与矢量标注合成（支持编辑态文字实时描边渲染与全局 ZOrder 交错顺序）。
        /// </summary>
        public static CanvasRenderTarget CompositeDryInkOnGpu(
            CanvasDevice device,
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? excludeAnnotationId = null,
            IReadOnlyList<long> strokeZOrders = null,
            Vector2 viewportOffsetPx = default,
            float strokeScaleX = -1.0f,
            float strokeScaleY = -1.0f)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (baseBitmap == null) throw new ArgumentNullException(nameof(baseBitmap));

            int width = (int)baseBitmap.SizeInPixels.Width;
            int height = (int)baseBitmap.SizeInPixels.Height;

            var curRt = new CanvasRenderTarget(
                device, width, height, 96.0f,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);

            bool hasStrokes = strokes != null && strokes.Count > 0;
            bool hasVisibleAnnotations = HasVisibleAnnotations(annotations, excludeAnnotationId);

            if (!hasStrokes && !hasVisibleAnnotations)
            {
                using (var ds = curRt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    ds.DrawImage(baseBitmap);
                }
                return curRt;
            }

            var scratchBgra = new CanvasRenderTarget(
                device, width, height, 96.0f,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
            CanvasRenderTarget pingPongRt = null;

            try
            {
                return CompositeDryInkCore(
                    device,
                    baseBitmap,
                    strokes,
                    inkCanvasWidth,
                    inkCanvasHeight,
                    inkWhiteGain,
                    annotations,
                    excludeAnnotationId,
                    ref curRt,
                    ref pingPongRt,
                    scratchBgra,
                    disposeIntermediatesOnFailure: true,
                    strokeZOrders: strokeZOrders,
                    viewportOffsetPx: viewportOffsetPx,
                    strokeScaleX: strokeScaleX,
                    strokeScaleY: strokeScaleY);
            }
            finally
            {
                scratchBgra.Dispose();
                pingPongRt?.Dispose();
            }
        }

        private static CanvasRenderTarget CompositeDryInkCore(
            CanvasDevice device,
            CanvasBitmap baseBitmap,
            IReadOnlyList<InkStroke> strokes,
            double inkCanvasWidth,
            double inkCanvasHeight,
            float inkWhiteGain,
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? editingTextId,
            ref CanvasRenderTarget curRt,
            ref CanvasRenderTarget pingPongRt,
            CanvasRenderTarget scratchBgra,
            bool disposeIntermediatesOnFailure,
            IReadOnlyList<long> strokeZOrders = null,
            Vector2 viewportOffsetPx = default,
            float strokeScaleX = -1.0f,
            float strokeScaleY = -1.0f)
        {
            int width = (int)baseBitmap.SizeInPixels.Width;
            int height = (int)baseBitmap.SizeInPixels.Height;

            try
            {
                using (var ds = curRt.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    ds.DrawImage(baseBitmap);
                }

                var batches = LayerOrderHelper.BuildBatches(strokes, strokeZOrders, annotations, editingTextId);
                if (batches.Count == 0)
                    return curRt;

                Matrix3x2 scaleMat = Matrix3x2.Identity;
                if (strokeScaleX > 0.0f && strokeScaleY > 0.0f)
                {
                    scaleMat = Matrix3x2.CreateScale(strokeScaleX, strokeScaleY);
                }
                else if (inkCanvasWidth > 0 && inkCanvasHeight > 0)
                {
                    float sx = (float)(width / inkCanvasWidth);
                    float sy = (float)(height / inkCanvasHeight);
                    if (!float.IsNaN(sx) && !float.IsNaN(sy) && !float.IsInfinity(sx) && !float.IsInfinity(sy))
                        scaleMat = Matrix3x2.CreateScale(sx, sy);
                }

                bool hasOffset = Math.Abs(viewportOffsetPx.X) > 0.001f || Math.Abs(viewportOffsetPx.Y) > 0.001f;
                Matrix3x2 vectorTransform = hasOffset
                    ? Matrix3x2.CreateTranslation(-viewportOffsetPx.X, -viewportOffsetPx.Y)
                    : Matrix3x2.Identity;
                Matrix3x2 transform = hasOffset
                    ? scaleMat * vectorTransform
                    : scaleMat;

                float[] penLut = Math.Abs(inkWhiteGain - 1.0f) < 1e-4f
                    ? SrgbToLinearLut
                    : BuildSrgbToLinearLut(inkWhiteGain);

                var hlClones = new List<InkStroke>();

                for (int b = 0; b < batches.Count; b++)
                {
                    var batch = batches[b];
                    if (batch.Kind == CompositeBatchKind.HighlighterStrokes)
                    {
                        hlClones.Clear();
                        for (int i = 0; i < batch.Strokes.Count; i++)
                        {
                            var clone = batch.Strokes[i].Clone();
                            var attr = clone.DrawingAttributes;
                            attr.DrawAsHighlighter = false;
                            attr.Color = Color.FromArgb(255, attr.Color.R, attr.Color.G, attr.Color.B);
                            clone.DrawingAttributes = attr;
                            hlClones.Add(clone);
                        }

                        using (var dsMask = scratchBgra.CreateDrawingSession())
                        {
                            dsMask.Clear(Colors.Transparent);
                            dsMask.Transform = transform;
                            dsMask.DrawInk(hlClones);
                        }

                        if (pingPongRt == null)
                        {
                            pingPongRt = new CanvasRenderTarget(
                                device, width, height, 96.0f,
                                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
                        }

                        var hlDisposables = new List<IDisposable>();
                        try
                        {
                            ICanvasImage linearFilter = BuildLinearHighlighterFilterEffect(scratchBgra, hlDisposables);
                            var mul = new ArithmeticCompositeEffect
                            {
                                Source1 = curRt,
                                Source2 = linearFilter,
                                MultiplyAmount = 1.0f,
                                Source1Amount = 0.0f,
                                Source2Amount = 0.0f,
                                Offset = 0.0f,
                                ClampOutput = false,
                                BufferPrecision = CanvasBufferPrecision.Precision16Float
                            };
                            hlDisposables.Add(mul);

                            using (var dsNext = pingPongRt.CreateDrawingSession())
                            {
                                dsNext.Clear(Colors.Transparent);
                                dsNext.DrawImage(mul);
                            }
                        }
                        finally
                        {
                            for (int d = hlDisposables.Count - 1; d >= 0; d--) hlDisposables[d].Dispose();
                        }

                        var tmp = curRt;
                        curRt = pingPongRt;
                        pingPongRt = tmp;
                    }
                    else if (batch.Kind == CompositeBatchKind.NormalStrokes)
                    {
                        using (var dsInk = scratchBgra.CreateDrawingSession())
                        {
                            dsInk.Clear(Colors.Transparent);
                            dsInk.Transform = transform;
                            dsInk.DrawInk(batch.Strokes);
                        }

                        using (var table = new TableTransferEffect
                        {
                            Source = scratchBgra,
                            RedTable = penLut,
                            GreenTable = penLut,
                            BlueTable = penLut,
                            ClampOutput = false,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        })
                        using (var dsOut = curRt.CreateDrawingSession())
                        {
                            dsOut.DrawImage(table);
                        }
                    }
                    else
                    {
                        // 在纯 GPU 上叠加矢量标注（矩形 / 椭圆 / 文字及编辑态外描边 / 箭头与线段）
                        using (var dsVec = scratchBgra.CreateDrawingSession())
                        {
                            dsVec.Clear(Colors.Transparent);
                            dsVec.Transform = vectorTransform;
                            VectorAnnotationRenderer.DrawAnnotations(dsVec, batch.Annotations, editingTextId);
                        }

                        using (var table = new TableTransferEffect
                        {
                            Source = scratchBgra,
                            RedTable = penLut,
                            GreenTable = penLut,
                            BlueTable = penLut,
                            ClampOutput = false,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float
                        })
                        using (var dsOut = curRt.CreateDrawingSession())
                        {
                            dsOut.DrawImage(table);
                        }
                    }
                }

                return curRt;
            }
            catch
            {
                if (disposeIntermediatesOnFailure)
                {
                    curRt?.Dispose();
                    curRt = null;
                }
                throw;
            }
        }

        /// <summary>
        /// 清理 SwapChain 与复用滤光掩膜（如卸载页面时）
        /// </summary>
        public void DetachPanel(CanvasSwapChainPanel panel)
        {
            if (panel != null)
            {
                panel.SwapChain = null;
            }
            _swapChain?.Dispose();
            _swapChain = null;
            DisposeDryCacheTargets();
            _sdrBaseRt?.Dispose();
            _sdrBaseRt = null;
            _sdrBaseW = 0;
            _sdrBaseH = 0;
            _liveMaskRt?.Dispose();
            _liveMaskRt = null;
            _liveMaskW = 0;
            _liveMaskH = 0;
            _liveOverlayMode = LiveInkOverlayMode.None;
            _currentPixelWidth = 0;
            _currentPixelHeight = 0;
        }

        /// <summary>
        /// 核心 3×3 色彩管理渲染管线：同时用于 SwapChain 在线渲染与 RenderTarget 离线定量测试
        /// </summary>
        public static void RenderToSession(
            CanvasDrawingSession ds,
            CanvasBitmap workingBitmap,
            ImageColorInfo colorInfo,
            DisplayColorState display,
            DirectXPixelFormat targetFormat,
            Rect destRect,
            bool drawCheckerboard = false,
            CanvasBitmap liveHighlighterMaskBgra = null,
            CanvasBitmap liveSourceOverInkBgra = null,
            float liveSourceOverWhiteGain = 1.0f,
            ColorManagementProfile cachedScRgbProfile = null,
            ColorManagementProfile cachedSrgbProfile = null)
        {
            if (ds == null || workingBitmap == null) return;
            colorInfo ??= new ImageColorInfo();
            display ??= DisplayColorState.CreateSimulatedSdr();

            bool isFp16Target = targetFormat == DirectXPixelFormat.R16G16B16A16Float;

            if (drawCheckerboard)
            {
                DrawCheckerboard(ds, destRect, display, isFp16Target);
            }

            var disposables = new List<IDisposable>();
            try
            {
                ICanvasImage current = workingBitmap;

                // 纯 GPU 实时荧光笔滤光合成（在 ToneMap/色彩管理之前完成，完整保留 HDR > 1.0 高光）
                if (liveHighlighterMaskBgra != null)
                {
                    ICanvasImage maskSource = liveHighlighterMaskBgra;
                    float bmpW = (float)workingBitmap.SizeInPixels.Width;
                    float bmpH = (float)workingBitmap.SizeInPixels.Height;
                    float maskW = (float)liveHighlighterMaskBgra.SizeInPixels.Width;
                    float maskH = (float)liveHighlighterMaskBgra.SizeInPixels.Height;

                    if (Math.Abs(bmpW - maskW) > 0.5f || Math.Abs(bmpH - maskH) > 0.5f)
                    {
                        var scaledMask = new ScaleEffect
                        {
                            Source = maskSource,
                            Scale = new Vector2(bmpW / maskW, bmpH / maskH),
                            InterpolationMode = CanvasImageInterpolation.Linear
                        };
                        disposables.Add(scaledMask);
                        maskSource = scaledMask;
                    }

                    ICanvasImage linearMask = BuildLinearHighlighterFilterEffect(maskSource, disposables);

                    var mul = new ArithmeticCompositeEffect
                    {
                        Source1 = current,
                        Source2 = linearMask,
                        MultiplyAmount = 1.0f,
                        Source1Amount = 0.0f,
                        Source2Amount = 0.0f,
                        Offset = 0.0f,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(mul);
                    current = mul;
                }
                else if (liveSourceOverInkBgra != null)
                {
                    ICanvasImage inkMask = liveSourceOverInkBgra;
                    float bmpW = (float)workingBitmap.SizeInPixels.Width;
                    float bmpH = (float)workingBitmap.SizeInPixels.Height;
                    float maskW = (float)liveSourceOverInkBgra.SizeInPixels.Width;
                    float maskH = (float)liveSourceOverInkBgra.SizeInPixels.Height;

                    if (Math.Abs(bmpW - maskW) > 0.5f || Math.Abs(bmpH - maskH) > 0.5f)
                    {
                        var scaledMask = new ScaleEffect
                        {
                            Source = inkMask,
                            Scale = new Vector2(bmpW / maskW, bmpH / maskH),
                            InterpolationMode = CanvasImageInterpolation.Linear
                        };
                        disposables.Add(scaledMask);
                        inkMask = scaledMask;
                    }

                    float[] penLut = Math.Abs(liveSourceOverWhiteGain - 1.0f) < 1e-4f
                        ? SrgbToLinearLut
                        : BuildSrgbToLinearLut(liveSourceOverWhiteGain);

                    // TableTransferEffect 原生接收并输出 Premultiplied Alpha，直接映射 sRGB -> Linear * gain
                    var linearInk = new TableTransferEffect
                    {
                        Source = inkMask,
                        RedTable = penLut,
                        GreenTable = penLut,
                        BlueTable = penLut,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    // AlphaMode = Straight 使矩阵直接作用于预乘通道，生成 (1 - a, 1 - a, 1 - a, 1 - a)
                    var invAlpha = new ColorMatrixEffect
                    {
                        Source = linearInk,
                        ColorMatrix = new Matrix5x4
                        {
                            M41 = -1.0f, M42 = -1.0f, M43 = -1.0f, M44 = -1.0f,
                            M51 = 1.0f, M52 = 1.0f, M53 = 1.0f, M54 = 1.0f
                        },
                        ClampOutput = false,
                        AlphaMode = CanvasAlphaMode.Straight,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var bgScaled = new ArithmeticCompositeEffect
                    {
                        Source1 = current,
                        Source2 = invAlpha,
                        MultiplyAmount = 1.0f,
                        Source1Amount = 0.0f,
                        Source2Amount = 0.0f,
                        Offset = 0.0f,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    var composited = new ArithmeticCompositeEffect
                    {
                        Source1 = linearInk,
                        Source2 = bgScaled,
                        MultiplyAmount = 0.0f,
                        Source1Amount = 1.0f,
                        Source2Amount = 1.0f,
                        Offset = 0.0f,
                        ClampOutput = false,
                        BufferPrecision = CanvasBufferPrecision.Precision16Float
                    };
                    disposables.Add(linearInk);
                    disposables.Add(invAlpha);
                    disposables.Add(bgScaled);
                    disposables.Add(composited);
                    current = composited;
                }

                var lumRef = colorInfo.LuminanceReference;
                float sdrWhite = display.SdrWhiteLevelInNits > 0 ? display.SdrWhiteLevelInNits : 80.0f;
                float maxLum = display.MaxLuminanceInNits > 0 ? display.MaxLuminanceInNits : 80.0f;

                if (display.ColorKind == AdvancedColorKind.HighDynamicRange && isFp16Target)
                {
                    if (lumRef == LuminanceReference.SdrRelative)
                    {
                        current = ApplyWhiteLevelScale(current, 80.0f, sdrWhite, disposables);
                    }
                    else if (lumRef == LuminanceReference.HdrRelative)
                    {
                        current = ApplyWhiteLevelScale(current, 80.0f, sdrWhite, disposables);
                        float effectiveMaxNits = Math.Max(1.0f, colorInfo.EstimatedMaxHeadroom) * sdrWhite;
                        if (effectiveMaxNits > maxLum * 1.01f && maxLum >= 80.0f)
                        {
                            current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Hdr, effectiveMaxNits, maxLum, disposables);
                        }
                    }
                    else // HdrAbsolute80Nits
                    {
                        if (colorInfo.EstimatedMaxLuminanceNits > maxLum * 1.01f && maxLum >= 80.0f)
                        {
                            current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Hdr, colorInfo.EstimatedMaxLuminanceNits, maxLum, disposables);
                        }
                    }
                }
                else if (display.ColorKind == AdvancedColorKind.WideColorGamut && isFp16Target)
                {
                    if (lumRef == LuminanceReference.HdrAbsolute80Nits)
                    {
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, Math.Max(80.0f, colorInfo.EstimatedMaxLuminanceNits), 80.0f, disposables);
                    }
                    else if (lumRef == LuminanceReference.HdrRelative)
                    {
                        float inputMax = Math.Max(80.0f, colorInfo.EstimatedMaxHeadroom * 80.0f);
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, inputMax, 80.0f, disposables);
                    }
                }
                else
                {
                    if (lumRef == LuminanceReference.HdrAbsolute80Nits)
                    {
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, Math.Max(80.0f, colorInfo.EstimatedMaxLuminanceNits), 80.0f, disposables);
                    }
                    else if (lumRef == LuminanceReference.HdrRelative)
                    {
                        float inputMax = Math.Max(80.0f, colorInfo.EstimatedMaxHeadroom * 80.0f);
                        current = ApplyHdrToneMap(current, HdrToneMapEffectDisplayMode.Sdr, inputMax, 80.0f, disposables);
                    }

                    if (!isFp16Target)
                    {
                        var srcProf = cachedScRgbProfile ?? new ColorManagementProfile(CanvasColorSpace.ScRgb);
                        var dstProf = cachedSrgbProfile ?? new ColorManagementProfile(CanvasColorSpace.Srgb);
                        var cm = new ColorManagementEffect
                        {
                            Source = current,
                            SourceColorProfile = srcProf,
                            OutputColorProfile = dstProf,
                            AlphaMode = CanvasAlphaMode.Premultiplied,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float,
                            Quality = ColorManagementEffectQuality.Normal
                        };
                        if (cachedScRgbProfile == null) disposables.Add(srcProf);
                        if (cachedSrgbProfile == null) disposables.Add(dstProf);
                        disposables.Add(cm);
                        current = cm;
                    }
                }

                var srcRect = new Rect(0, 0, workingBitmap.Size.Width, workingBitmap.Size.Height);
                var interp = (Math.Abs(destRect.Width - srcRect.Width) < 0.5 && Math.Abs(destRect.Height - srcRect.Height) < 0.5)
                    ? CanvasImageInterpolation.NearestNeighbor
                    : CanvasImageInterpolation.Linear;

                ds.DrawImage(current, destRect, srcRect, 1.0f, interp);
            }
            finally
            {
                for (int i = disposables.Count - 1; i >= 0; i--)
                {
                    disposables[i].Dispose();
                }
            }
        }

        /// <summary>
        /// 将透明底预乘纯色荧光笔掩膜 (sa * H_srgb, sa) 转换为物理精确的线性滤光图 M = 1 - sa + sa * H_lin（Alpha = 1）。
        /// TableTransferEffect 原生按 Premultiplied Alpha 执行内部反预乘/再预乘；
        /// 后续 ColorMatrixEffect 设 AlphaMode = Straight 以直接对预乘输入做矩阵变换。
        /// </summary>
        private static ICanvasImage BuildLinearHighlighterFilterEffect(ICanvasImage premulBgraMask, List<IDisposable> disposables)
        {
            var table = new TableTransferEffect
            {
                Source = premulBgraMask,
                RedTable = SrgbToLinearLut,
                GreenTable = SrgbToLinearLut,
                BlueTable = SrgbToLinearLut,
                ClampOutput = false,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            // 线性滤光变换: outRGB = srcRGB - srcA + 1, outA = 1
            var toFilter = new ColorMatrixEffect
            {
                Source = table,
                ColorMatrix = new Matrix5x4
                {
                    M11 = 1.0f,
                    M22 = 1.0f,
                    M33 = 1.0f,
                    M41 = -1.0f, M42 = -1.0f, M43 = -1.0f,
                    M44 = 0.0f,
                    M51 = 1.0f, M52 = 1.0f, M53 = 1.0f, M54 = 1.0f
                },
                ClampOutput = false,
                AlphaMode = CanvasAlphaMode.Straight,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            disposables.Add(table);
            disposables.Add(toFilter);
            return toFilter;
        }

        private static ICanvasImage ApplyWhiteLevelScale(
            ICanvasImage source,
            float inputWhiteNits,
            float outputWhiteNits,
            List<IDisposable> disposables)
        {
            if (Math.Abs(outputWhiteNits - inputWhiteNits) < 0.5f)
                return source;

            float gain = outputWhiteNits / inputWhiteNits;
            var cm = new ColorMatrixEffect
            {
                Source = source,
                ColorMatrix = new Matrix5x4
                {
                    M11 = gain,
                    M22 = gain,
                    M33 = gain,
                    M44 = 1.0f
                },
                ClampOutput = false,
                AlphaMode = CanvasAlphaMode.Premultiplied,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            disposables.Add(cm);
            return cm;
        }

        private static ICanvasImage ApplyHdrToneMap(
            ICanvasImage source,
            HdrToneMapEffectDisplayMode mode,
            float inputMaxNits,
            float outputMaxNits,
            List<IDisposable> disposables)
        {
            if (HdrToneMapEffect.IsSupported)
            {
                var tm = new HdrToneMapEffect
                {
                    Source = source,
                    DisplayMode = mode,
                    InputMaxLuminance = Math.Max(80.0f, inputMaxNits),
                    OutputMaxLuminance = Math.Max(80.0f, outputMaxNits),
                    BufferPrecision = CanvasBufferPrecision.Precision16Float
                };
                disposables.Add(tm);
                return tm;
            }

            float gain = Math.Min(1.0f, outputMaxNits / Math.Max(80.0f, inputMaxNits));
            var cm = new ColorMatrixEffect
            {
                Source = source,
                ColorMatrix = new Matrix5x4
                {
                    M11 = gain,
                    M22 = gain,
                    M33 = gain,
                    M44 = 1.0f
                },
                ClampOutput = mode == HdrToneMapEffectDisplayMode.Sdr,
                AlphaMode = CanvasAlphaMode.Premultiplied,
                BufferPrecision = CanvasBufferPrecision.Precision16Float
            };
            disposables.Add(cm);
            return cm;
        }

        private static void DrawCheckerboard(CanvasDrawingSession ds, Rect rect, DisplayColorState display, bool isFp16)
        {
            const float tile = 16.0f;
            var light = Color.FromArgb(255, 224, 224, 224);
            var dark = Color.FromArgb(255, 192, 192, 192);

            ds.FillRectangle(rect, light);
            int cols = (int)Math.Ceiling(rect.Width / tile);
            int rows = (int)Math.Ceiling(rect.Height / tile);
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if ((r + c) % 2 == 1)
                    {
                        double x = rect.X + c * tile;
                        double y = rect.Y + r * tile;
                        double w = Math.Min(tile, rect.Right - x);
                        double h = Math.Min(tile, rect.Bottom - y);
                        ds.FillRectangle((float)x, (float)y, (float)w, (float)h, dark);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DisposeDryCacheTargets();
            _sdrBaseRt?.Dispose();
            _sdrBaseRt = null;
            _sdrBaseW = 0;
            _sdrBaseH = 0;
            _liveMaskRt?.Dispose();
            _liveMaskRt = null;
            _scRgbProfile?.Dispose();
            _scRgbProfile = null;
            _srgbProfile?.Dispose();
            _srgbProfile = null;
            _cachedPenLut = null;
            _swapChain?.Dispose();
            _swapChain = null;
        }
    }
}

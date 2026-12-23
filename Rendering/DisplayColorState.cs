using System;
using Windows.Graphics.Display;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 显示器当前色彩与动态范围状态（支持从 DisplayInformation 读取或由自动化测试模拟）
    /// </summary>
    public sealed class DisplayColorState
    {
        public AdvancedColorKind ColorKind { get; set; } = AdvancedColorKind.StandardDynamicRange;
        public float SdrWhiteLevelInNits { get; set; } = 80.0f;
        public float MaxLuminanceInNits { get; set; } = 80.0f;
        public float MinLuminanceInNits { get; set; } = 0.0f;
        public float LogicalDpi { get; set; } = 96.0f;
        public double RawPixelsPerViewPixel { get; set; } = 1.0;

        public bool IsHdrDisplay => ColorKind == AdvancedColorKind.HighDynamicRange;
        public bool IsWcgDisplay => ColorKind == AdvancedColorKind.WideColorGamut;
        public bool UsesFp16SwapChain => IsHdrDisplay || IsWcgDisplay;

        public string ToDisplayString()
        {
            return ColorKind switch
            {
                AdvancedColorKind.HighDynamicRange => $"HDR 显示器 (SDR白 {SdrWhiteLevelInNits:F0} nits / 峰值 {MaxLuminanceInNits:F0} nits)",
                AdvancedColorKind.WideColorGamut => "WCG 广色域显示器",
                _ => "SDR 显示器"
            };
        }

        /// <summary>
        /// 安全获取当前视图的显示器色彩状态
        /// </summary>
        public static DisplayColorState FromCurrentView()
        {
            var state = new DisplayColorState();
            try
            {
                var info = DisplayInformation.GetForCurrentView();
                if (info == null) return state;

                state.LogicalDpi = info.LogicalDpi > 0 ? info.LogicalDpi : 96.0f;
                state.RawPixelsPerViewPixel = info.RawPixelsPerViewPixel > 0 ? info.RawPixelsPerViewPixel : 1.0;

                var adv = info.GetAdvancedColorInfo();
                if (adv != null)
                {
                    state.ColorKind = adv.CurrentAdvancedColorKind;
                    state.SdrWhiteLevelInNits = adv.SdrWhiteLevelInNits > 0 ? adv.SdrWhiteLevelInNits : 80.0f;
                    state.MaxLuminanceInNits = adv.MaxLuminanceInNits > 0 ? adv.MaxLuminanceInNits : 80.0f;
                    state.MinLuminanceInNits = adv.MinLuminanceInNits >= 0 ? adv.MinLuminanceInNits : 0.0f;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"读取 DisplayInformation 失败，回退至 SDR 默认值: {ex.Message}");
            }
            return state;
        }

        public static DisplayColorState CreateSimulatedSdr() => new DisplayColorState
        {
            ColorKind = AdvancedColorKind.StandardDynamicRange,
            SdrWhiteLevelInNits = 80.0f,
            MaxLuminanceInNits = 80.0f,
            MinLuminanceInNits = 0.0f
        };

        public static DisplayColorState CreateSimulatedWcg() => new DisplayColorState
        {
            ColorKind = AdvancedColorKind.WideColorGamut,
            SdrWhiteLevelInNits = 80.0f,
            MaxLuminanceInNits = 80.0f,
            MinLuminanceInNits = 0.0f
        };

        public static DisplayColorState CreateSimulatedHdr(float sdrWhiteNits = 200.0f, float maxLuminanceNits = 1000.0f) => new DisplayColorState
        {
            ColorKind = AdvancedColorKind.HighDynamicRange,
            SdrWhiteLevelInNits = sdrWhiteNits,
            MaxLuminanceInNits = maxLuminanceNits,
            MinLuminanceInNits = 0.0f
        };
    }
}

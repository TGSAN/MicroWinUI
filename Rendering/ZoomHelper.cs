using System;
using Windows.System;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 键盘缩放（Ctrl + + / - / 0）纯数学与键位识别辅助类
    /// </summary>
    public static class ZoomHelper
    {
        public const float DefaultZoomStepFactor = 1.2f;
        public const VirtualKey OemPlusKey = (VirtualKey)0xBB;  // VK_OEM_PLUS (主键盘 = / +)
        public const VirtualKey OemMinusKey = (VirtualKey)0xBD; // VK_OEM_MINUS (主键盘 - / _)

        public static bool IsZoomInKey(VirtualKey key)
        {
            return key == OemPlusKey || key == VirtualKey.Add;
        }

        public static bool IsZoomOutKey(VirtualKey key)
        {
            return key == OemMinusKey || key == VirtualKey.Subtract;
        }

        public static bool IsZoomResetKey(VirtualKey key)
        {
            return key == VirtualKey.Number0 || key == VirtualKey.NumberPad0;
        }

        /// <summary>
        /// 计算下一步目标缩放比例（direction: &gt;0 放大，&lt;0 缩小，0 重置为 1.0f）。
        /// 放大/缩小结果接近或跨越 1.0f 时自动吸附到精确 1.0f。
        /// </summary>
        public static float ComputeNextZoomFactor(
            float currentZoom,
            int direction,
            float minZoom,
            float maxZoom,
            float stepFactor = DefaultZoomStepFactor)
        {
            if (minZoom > maxZoom)
            {
                float tmp = minZoom;
                minZoom = maxZoom;
                maxZoom = tmp;
            }

            float target;
            if (direction == 0)
            {
                target = 1.0f;
            }
            else if (Math.Abs(currentZoom - 1.0f) <= 0.005f)
            {
                // 避免 ScrollViewer.ZoomFactor 浮点误差（如 0.99999994f / 1.0000001f）误触发跨 1.0f 吸附死区
                target = direction > 0 ? stepFactor : (1.0f / stepFactor);
            }
            else if (direction > 0)
            {
                target = currentZoom * stepFactor;
                if ((target >= 0.96f && target <= 1.04f) || (currentZoom < 0.995f && target > 1.0f))
                {
                    target = 1.0f;
                }
            }
            else
            {
                target = currentZoom / stepFactor;
                if ((target >= 0.96f && target <= 1.04f) || (currentZoom > 1.005f && target < 1.0f))
                {
                    target = 1.0f;
                }
            }

            if (target < minZoom) return minZoom;
            if (target > maxZoom) return maxZoom;
            return target;
        }

        /// <summary>
        /// 计算当前视口中心对应的内容逻辑坐标（兼容内容小于视口时的居中布局）。
        /// </summary>
        public static void ComputeViewportContentCenter(
            double contentWidth,
            double contentHeight,
            double viewportWidth,
            double viewportHeight,
            double currentOffsetX,
            double currentOffsetY,
            float currentZoom,
            out double centerX,
            out double centerY)
        {
            float safeZoom = Math.Max(0.01f, currentZoom);
            double scaledW = contentWidth * safeZoom;
            double scaledH = contentHeight * safeZoom;

            centerX = scaledW > viewportWidth
                ? (currentOffsetX + viewportWidth * 0.5) / safeZoom
                : contentWidth * 0.5;
            centerY = scaledH > viewportHeight
                ? (currentOffsetY + viewportHeight * 0.5) / safeZoom
                : contentHeight * 0.5;

            centerX = Clamp(centerX, 0.0, Math.Max(0.0, contentWidth));
            centerY = Clamp(centerY, 0.0, Math.Max(0.0, contentHeight));
        }

        /// <summary>
        /// 计算在目标缩放比例下保持指定内容坐标位于视口中心的 ScrollViewer 滚动偏移。
        /// </summary>
        public static void ComputeOffsetsForContentCenter(
            double contentWidth,
            double contentHeight,
            double viewportWidth,
            double viewportHeight,
            double centerX,
            double centerY,
            float targetZoom,
            out double targetOffsetX,
            out double targetOffsetY)
        {
            double maxOffsetX = Math.Max(0.0, contentWidth * targetZoom - viewportWidth);
            double maxOffsetY = Math.Max(0.0, contentHeight * targetZoom - viewportHeight);

            targetOffsetX = Clamp(centerX * targetZoom - viewportWidth * 0.5, 0.0, maxOffsetX);
            targetOffsetY = Clamp(centerY * targetZoom - viewportHeight * 0.5, 0.0, maxOffsetY);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}

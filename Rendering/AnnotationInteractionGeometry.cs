using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.UI.Core;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 文字标注指针命中区域
    /// </summary>
    public enum TextHitZone
    {
        None,
        Interior,
        BorderMove
    }

    /// <summary>
    /// 文字标注对称控制框与内容区域几何快照
    /// </summary>
    public readonly struct TextVisualFrame
    {
        public double ContentX { get; }
        public double ContentY { get; }
        public double ContentWidth { get; }
        public double ContentHeight { get; }
        public double Pad { get; }
        public double BorderLeft { get; }
        public double BorderTop { get; }
        public double BorderRight { get; }
        public double BorderBottom { get; }
        public double BorderWidth => BorderRight - BorderLeft;
        public double BorderHeight => BorderBottom - BorderTop;

        public TextVisualFrame(
            double contentX,
            double contentY,
            double contentWidth,
            double contentHeight,
            double pad)
        {
            ContentX = contentX;
            ContentY = contentY;
            ContentWidth = contentWidth;
            ContentHeight = contentHeight;
            Pad = pad;
            BorderLeft = contentX - pad;
            BorderTop = contentY - pad;
            BorderRight = contentX + contentWidth + pad;
            BorderBottom = contentY + contentHeight + pad;
        }
    }

    /// <summary>
    /// 独立图片编辑器与跨屏截图编辑器共享的标注交互几何、热区命中与默认光标规则。
    /// 统一采用单一数据源，避免两处重复手写导致控制框、热区或光标漂移。
    /// </summary>
    public static class AnnotationInteractionGeometry
    {
        public const double ThumbSize = 14.0;
        public const double CornerArcOffset = 18.0;
        public const double CornerArcHitRadius = 14.0;

        /// <summary>
        /// 圆珠笔 / 铅笔 / 荧光笔 / 橡皮擦的统一默认光标（对齐 UWP InkCanvas 行为，不使用十字光标）
        /// </summary>
        public static CoreCursorType GetDefaultInkOrEraserCursor() => CoreCursorType.Arrow;

        /// <summary>
        /// 计算文字标注的对称控制框（内容框 + 统一 pad + 描边补偿）
        /// </summary>
        public static TextVisualFrame ComputeTextVisualFrame(
            VectorAnnotation textItem,
            double scaleX,
            double scaleY,
            double uiHandleScale,
            double contentMinScale = 1.0)
        {
            double minContent = 12.0 * Math.Max(0.5, contentMinScale);
            double x = textItem.X * scaleX;
            double y = textItem.Y * scaleY;
            double contentW = Math.Max(minContent, textItem.Width * scaleX);
            double contentH = Math.Max(minContent, textItem.Height * scaleY);
            double outlinePad = textItem.HasTextOutline ? textItem.TextOutlineThickness * scaleX : 0.0;
            double pad = 5.0 * uiHandleScale + outlinePad;
            return new TextVisualFrame(x, y, contentW, contentH, pad);
        }

        /// <summary>
        /// 判断点落在文字标注的外部、边框拖动区还是内部编辑区
        /// </summary>
        public static TextHitZone HitTestTextZone(
            VectorAnnotation textItem,
            Point pos,
            double scaleX,
            double scaleY,
            double uiHandleScale,
            double contentMinScale = 1.0)
        {
            if (textItem == null) return TextHitZone.None;

            var frame = ComputeTextVisualFrame(textItem, scaleX, scaleY, uiHandleScale, contentMinScale);
            double outerTol = 6.0 * uiHandleScale;
            double innerTol = Math.Max(
                3.5 * uiHandleScale,
                Math.Min(6.0 * uiHandleScale, Math.Min(frame.BorderWidth, frame.BorderHeight) * 0.22));

            bool inOuter = pos.X >= frame.BorderLeft - outerTol && pos.X <= frame.BorderRight + outerTol &&
                           pos.Y >= frame.BorderTop - outerTol && pos.Y <= frame.BorderBottom + outerTol;
            if (!inOuter) return TextHitZone.None;

            bool inInterior = pos.X > frame.BorderLeft + innerTol && pos.X < frame.BorderRight - innerTol &&
                              pos.Y > frame.BorderTop + innerTol && pos.Y < frame.BorderBottom - innerTol;
            return inInterior ? TextHitZone.Interior : TextHitZone.BorderMove;
        }

        /// <summary>
        /// 判断点是否命中文字控制框右下角的字号调整把手
        /// </summary>
        public static bool IsPointOverTextResizeThumb(
            VectorAnnotation textItem,
            Point pos,
            double scaleX,
            double scaleY,
            double uiHandleScale,
            double contentMinScale = 1.0)
        {
            if (textItem == null || textItem.Kind != AnnotationKind.Text) return false;

            var frame = ComputeTextVisualFrame(textItem, scaleX, scaleY, uiHandleScale, contentMinScale);
            double hitRadius = (ThumbSize * 0.5 + 2.0) * uiHandleScale;
            double dx = pos.X - frame.BorderRight;
            double dy = pos.Y - frame.BorderBottom;
            return (dx * dx + dy * dy) <= (hitRadius * hitRadius);
        }

        /// <summary>
        /// 倒序查找最顶层命中的文字标注及其热区
        /// </summary>
        public static VectorAnnotation FindTopTextHit(
            IList<VectorAnnotation> annotations,
            Point pos,
            double scaleX,
            double scaleY,
            double uiHandleScale,
            out TextHitZone zone,
            double contentMinScale = 1.0)
        {
            zone = TextHitZone.None;
            if (annotations == null) return null;

            for (int i = annotations.Count - 1; i >= 0; i--)
            {
                var item = annotations[i];
                if (item == null || item.Kind != AnnotationKind.Text) continue;
                var z = HitTestTextZone(item, pos, scaleX, scaleY, uiHandleScale, contentMinScale);
                if (z != TextHitZone.None)
                {
                    zone = z;
                    return item;
                }
            }
            return null;
        }

        /// <summary>
        /// 获取矩形 4 角外部弧线圆角调节手柄的中心坐标（0=TL, 1=TR, 2=BR, 3=BL）
        /// </summary>
        public static Point[] GetRectCornerArcCenters(Rect box, double uiHandleScale)
        {
            double s = Math.Max(0.5, uiHandleScale);
            double off = CornerArcOffset * s;
            return new[]
            {
                new Point(box.Left - off, box.Top - off),
                new Point(box.Right + off, box.Top - off),
                new Point(box.Right + off, box.Bottom + off),
                new Point(box.Left - off, box.Bottom + off)
            };
        }

        /// <summary>
        /// 判断点是否命中矩形 4 角外部弧线圆角调节手柄（未命中返回 -1）
        /// </summary>
        public static int HitTestRectCornerArcs(Rect box, Point pos, double uiHandleScale)
        {
            double s = Math.Max(0.5, uiHandleScale);
            double hitRadius = CornerArcHitRadius * s;
            double hitRadiusSq = hitRadius * hitRadius;
            var centers = GetRectCornerArcCenters(box, s);
            for (int i = 0; i < centers.Length; i++)
            {
                double dx = pos.X - centers[i].X;
                double dy = pos.Y - centers[i].Y;
                if (dx * dx + dy * dy <= hitRadiusSq)
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// 计算悬浮工具栏在显示器可用区内的最优位置，并保证与避让矩形（左上角分辨率/HDR-SDR 栏）零重叠。
        /// </summary>
        public static Rect ComputeNonOverlappingToolbarRect(
            Rect selectionPx,
            Rect monitorBoundsPx,
            double barW,
            double barH,
            double margin,
            Rect? avoidRectPx,
            double gap)
        {
            double workL = monitorBoundsPx.Left + margin;
            double workT = monitorBoundsPx.Top + margin;
            double workR = monitorBoundsPx.Right - margin;
            double workB = monitorBoundsPx.Bottom - margin;

            double maxX = Math.Max(workL, workR - barW);
            double maxY = Math.Max(workT, workB - barH);
            double centerX = (selectionPx.Left + selectionPx.Right) * 0.5 - barW * 0.5;
            double clampedCenterX = Math.Max(workL, Math.Min(centerX, maxX));

            bool hasAvoid = avoidRectPx.HasValue && avoidRectPx.Value.Width > 0 && avoidRectPx.Value.Height > 0;
            bool isAvoidAboveSelection = hasAvoid && avoidRectPx.Value.Top < selectionPx.Top;

            Rect? inflatedAvoid = null;
            if (hasAvoid)
            {
                var a = avoidRectPx.Value;
                inflatedAvoid = new Rect(
                    a.Left - gap,
                    a.Top - gap,
                    a.Width + gap * 2.0,
                    a.Height + gap * 2.0);
            }

            var candidates = new List<Point>(12)
            {
                // 1. 选区正下方水平居中
                new Point(clampedCenterX, selectionPx.Bottom + margin)
            };

            if (hasAvoid && isAvoidAboveSelection)
            {
                var a = avoidRectPx.Value;
                // 当分辨率悬浮栏位于选区框上方且工具栏也需要向上避让时，优先垂直堆叠在分辨率栏正上方，避免放在同一水平行
                // 2. 分辨率栏正上方水平居中
                candidates.Add(new Point(clampedCenterX, a.Top - barH - gap));
                // 3. 分辨率栏上方空间不足时，优先退至选区底部内侧水平居中（不与分辨率栏同排）
                candidates.Add(new Point(clampedCenterX, selectionPx.Bottom - barH - margin));
                // 4. 选区底部内侧左右避让
                candidates.Add(new Point(a.Right + gap, selectionPx.Bottom - barH - margin));
                candidates.Add(new Point(a.Left - barW - gap, selectionPx.Bottom - barH - margin));
                // 5. 分辨率栏正下方（选区上方内侧）
                candidates.Add(new Point(clampedCenterX, a.Bottom + gap));
                candidates.Add(new Point(Math.Max(workL, Math.Min(a.Left, maxX)), a.Bottom + gap));
                // 6. 极端矮屏最后兜底（仅当上述垂直候选均不可行时）
                candidates.Add(new Point(a.Right + gap, selectionPx.Top - barH - margin));
                candidates.Add(new Point(a.Left - barW - gap, selectionPx.Top - barH - margin));
                candidates.Add(new Point(a.Right + gap, a.Top));
                candidates.Add(new Point(a.Left - barW - gap, a.Top));
            }
            else
            {
                // 2. 选区正上方水平居中
                candidates.Add(new Point(clampedCenterX, selectionPx.Top - barH - margin));

                if (hasAvoid)
                {
                    var a = avoidRectPx.Value;
                    // 3. 选区正上方左右避让
                    candidates.Add(new Point(a.Right + gap, selectionPx.Top - barH - margin));
                    candidates.Add(new Point(a.Left - barW - gap, selectionPx.Top - barH - margin));
                    // 4. 选区底部内侧水平居中
                    candidates.Add(new Point(clampedCenterX, selectionPx.Bottom - barH - margin));
                    // 5. 选区底部内侧左右避让
                    candidates.Add(new Point(a.Right + gap, selectionPx.Bottom - barH - margin));
                    candidates.Add(new Point(a.Left - barW - gap, selectionPx.Bottom - barH - margin));
                    // 6. 分辨率栏正下方水平居中 / 左侧对齐
                    candidates.Add(new Point(clampedCenterX, a.Bottom + gap));
                    candidates.Add(new Point(Math.Max(workL, Math.Min(a.Left, maxX)), a.Bottom + gap));
                    // 7. 分辨率栏正上方水平居中
                    candidates.Add(new Point(clampedCenterX, a.Top - barH - gap));
                    // 8. 选区顶部内侧右侧避让（兼容极矮全宽选区）
                    candidates.Add(new Point(a.Right + gap, a.Top));
                    candidates.Add(new Point(a.Left - barW - gap, a.Top));
                }
                else
                {
                    candidates.Add(new Point(clampedCenterX, selectionPx.Bottom - barH - margin));
                }
            }

            // 第一轮：优先选取严格落在可用区内且与外扩避让区不相交的候选位置
            if (inflatedAvoid.HasValue)
            {
                var avoid = inflatedAvoid.Value;
                for (int i = 0; i < candidates.Count; i++)
                {
                    var p = candidates[i];
                    if (p.X >= workL - 0.5 && p.Y >= workT - 0.5 &&
                        p.X + barW <= workR + 0.5 && p.Y + barH <= workB + 0.5)
                    {
                        var r = new Rect(
                            Math.Max(workL, Math.Min(p.X, maxX)),
                            Math.Max(workT, Math.Min(p.Y, maxY)),
                            barW,
                            barH);
                        if (ComputeIntersectionArea(r, avoid) <= 0.0)
                        {
                            return r;
                        }
                    }
                }

                // 第二轮：严格夹紧后再检查与原始避让矩形（不含额外 gap）零重叠
                var rawAvoid = avoidRectPx.Value;
                for (int i = 0; i < candidates.Count; i++)
                {
                    var p = candidates[i];
                    var r = new Rect(
                        Math.Max(workL, Math.Min(p.X, maxX)),
                        Math.Max(workT, Math.Min(p.Y, maxY)),
                        barW,
                        barH);
                    if (ComputeIntersectionArea(r, rawAvoid) <= 0.0)
                    {
                        return r;
                    }
                }

                // 极端狭小屏幕兜底：选择与原始避让矩形重叠面积最小的位置
                Rect best = new Rect(Math.Max(workL, Math.Min(candidates[0].X, maxX)), Math.Max(workT, Math.Min(candidates[0].Y, maxY)), barW, barH);
                double bestArea = ComputeIntersectionArea(best, rawAvoid);
                for (int i = 1; i < candidates.Count; i++)
                {
                    var r = new Rect(
                        Math.Max(workL, Math.Min(candidates[i].X, maxX)),
                        Math.Max(workT, Math.Min(candidates[i].Y, maxY)),
                        barW,
                        barH);
                    double area = ComputeIntersectionArea(r, rawAvoid);
                    if (area < bestArea)
                    {
                        bestArea = area;
                        best = r;
                    }
                }
                return best;
            }

            // 无避让矩形时：返回首个在可用区内的候选
            for (int i = 0; i < candidates.Count; i++)
            {
                var p = candidates[i];
                if (p.X >= workL - 0.5 && p.Y >= workT - 0.5 &&
                    p.X + barW <= workR + 0.5 && p.Y + barH <= workB + 0.5)
                {
                    return new Rect(
                        Math.Max(workL, Math.Min(p.X, maxX)),
                        Math.Max(workT, Math.Min(p.Y, maxY)),
                        barW,
                        barH);
                }
            }

            return new Rect(
                Math.Max(workL, Math.Min(candidates[0].X, maxX)),
                Math.Max(workT, Math.Min(candidates[0].Y, maxY)),
                barW,
                barH);
        }

        private static double ComputeIntersectionArea(Rect a, Rect b)
        {
            double l = Math.Max(a.Left, b.Left);
            double t = Math.Max(a.Top, b.Top);
            double r = Math.Min(a.Right, b.Right);
            double bt = Math.Min(a.Bottom, b.Bottom);
            return (r > l && bt > t) ? (r - l) * (bt - t) : 0.0;
        }
    }
}

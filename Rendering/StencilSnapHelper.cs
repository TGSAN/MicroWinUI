using System;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 标尺（Ruler）与量角器（Protractor）实时磁吸及透明湿墨水辅助类（用于荧光笔拖拽实时预览阶段精确对齐）
    /// </summary>
    public static class StencilSnapHelper
    {
        /// <summary>
        /// 创建真正 100% 透明的湿墨水属性（DirectInk 对普通 Default 画笔忽略 Alpha，仅 Pencil 遵循 PencilProperties.Opacity = 0.0）。
        /// 注意：UWP 禁止对 Kind == Pencil 的属性写入 PenTip（会抛 E_INVALIDARG），其笔尖固定为圆形。
        /// 配合 Win2D 纯 GPU 实时预览（荧光笔 Multiply / 铅笔线性 Source-Over），消除标尺/量角器及绘制松手时的视觉跳变。
        /// </summary>
        public static InkDrawingAttributes CreateInvisibleWetInkAttributes(
            Color color,
            Size size,
            bool ignorePressure = true,
            PenTipShape penTip = PenTipShape.Rectangle)
        {
            var wetAttrs = InkDrawingAttributes.CreateForPencil();
            wetAttrs.Color = Color.FromArgb(255, color.R, color.G, color.B);
            wetAttrs.PencilProperties.Opacity = 0.0;
            wetAttrs.Size = size;
            wetAttrs.IgnorePressure = ignorePressure;
            wetAttrs.FitToCurve = true;
            return wetAttrs;
        }

        /// <summary>
        /// 创建真正 100% 透明的荧光笔湿墨水属性（兼容转发至 CreateInvisibleWetInkAttributes）。
        /// </summary>
        public static InkDrawingAttributes CreateInvisibleWetHighlighterAttributes(Color color, Size size)
        {
            return CreateInvisibleWetInkAttributes(color, size, ignorePressure: true, penTip: PenTipShape.Rectangle);
        }

        /// <summary>
        /// 将 DirectInk 原生收集到的（可能已由标尺/量角器精确磁吸的）透明 Pencil 湿墨水笔迹无损重建为保留真实透明度的铅笔干笔迹。
        /// </summary>
        public static InkStroke ConvertWetStrokeToDryPencil(InkStroke wetStroke, InkDrawingAttributes pencilTemplate)
        {
            if (wetStroke == null) return null;

            Color baseColor = pencilTemplate != null ? pencilTemplate.Color : wetStroke.DrawingAttributes.Color;
            double opacity = (pencilTemplate != null && pencilTemplate.Kind == InkDrawingAttributesKind.Pencil && pencilTemplate.PencilProperties.Opacity > 0.0)
                ? pencilTemplate.PencilProperties.Opacity
                : 0.5;

            var dryAttrs = InkDrawingAttributes.CreateForPencil();
            dryAttrs.Color = Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B);
            dryAttrs.PencilProperties.Opacity = opacity;
            dryAttrs.Size = pencilTemplate != null ? pencilTemplate.Size : wetStroke.DrawingAttributes.Size;
            dryAttrs.IgnorePressure = pencilTemplate != null ? pencilTemplate.IgnorePressure : wetStroke.DrawingAttributes.IgnorePressure;
            dryAttrs.FitToCurve = pencilTemplate != null ? pencilTemplate.FitToCurve : wetStroke.DrawingAttributes.FitToCurve;

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(dryAttrs);
            return builder.CreateStrokeFromInkPoints(wetStroke.GetInkPoints(), wetStroke.PointTransform);
        }

        /// <summary>
        /// 将 DirectInk 原生收集到的（可能已由标尺/量角器精确磁吸的）透明 Pencil 湿墨水笔迹无损重建为标准荧光笔干笔迹。
        /// </summary>
        public static InkStroke ConvertWetPencilStrokeToDryHighlighter(InkStroke wetStroke, InkDrawingAttributes highlighterTemplate)
        {
            if (wetStroke == null) return null;

            Color baseColor = highlighterTemplate != null ? highlighterTemplate.Color : Colors.Yellow;
            var dryAttrs = new InkDrawingAttributes
            {
                DrawAsHighlighter = true,
                PenTip = PenTipShape.Rectangle,
                Color = Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B),
                Size = highlighterTemplate != null ? highlighterTemplate.Size : wetStroke.DrawingAttributes.Size,
                IgnorePressure = highlighterTemplate != null ? highlighterTemplate.IgnorePressure : true,
                FitToCurve = highlighterTemplate != null ? highlighterTemplate.FitToCurve : true,
                PenTipTransform = highlighterTemplate != null ? highlighterTemplate.PenTipTransform : Matrix3x2.Identity
            };

            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(dryAttrs);
            return builder.CreateStrokeFromInkPoints(wetStroke.GetInkPoints(), wetStroke.PointTransform);
        }

        /// <summary>
        /// 计算笔尖在指定世界单位外法向上的精确支撑半径（Support Radius）。
        /// 矩形笔尖使用 L1 范数，圆形/椭圆笔尖使用 L2 范数，确保外缘严格 0 间隙外切直尺边或量角器圆弧。
        /// </summary>
        public static float ComputeTipSupportRadius(Size tipSize, Matrix3x2 tipTransform, Vector2 unitNormal, PenTipShape penTip)
        {
            if (tipSize.Width <= 0 && tipSize.Height <= 0)
                return 0f;

            Vector2 ex = Vector2.TransformNormal(new Vector2((float)(tipSize.Width * 0.5), 0f), tipTransform);
            Vector2 ey = Vector2.TransformNormal(new Vector2(0f, (float)(tipSize.Height * 0.5)), tipTransform);
            float dx = Vector2.Dot(ex, unitNormal);
            float dy = Vector2.Dot(ey, unitNormal);
            if (penTip == PenTipShape.Circle)
            {
                return (float)Math.Sqrt(dx * dx + dy * dy);
            }
            return Math.Abs(dx) + Math.Abs(dy);
        }

        /// <summary>
        /// 计算矩形笔尖在指定世界单位外法向上的精确支撑半径（兼容旧签名，默认 PenTipShape.Rectangle）。
        /// </summary>
        public static float ComputeTipSupportRadius(Size tipSize, Matrix3x2 tipTransform, Vector2 unitNormal)
        {
            return ComputeTipSupportRadius(tipSize, tipTransform, unitNormal, PenTipShape.Rectangle);
        }

        /// <summary>
        /// 将画布坐标点吸附到标尺长边（精确外切矩形或圆形笔尖）。lockedEdge: 0=未锁定, -1=上边(Y=0), 1=下边(Y=rulerWidth)
        /// </summary>
        public static bool TrySnapPointToRuler(
            Vector2 canvasPt,
            Matrix3x2 rulerTransform,
            double rulerLength,
            double rulerWidth,
            Size tipSize,
            Matrix3x2 tipTransform,
            ref int lockedEdge,
            out Vector2 snappedPt,
            PenTipShape penTip = PenTipShape.Rectangle)
        {
            snappedPt = canvasPt;
            if (!Matrix3x2.Invert(rulerTransform, out Matrix3x2 invMat))
                return false;

            float scale = (float)Math.Sqrt(rulerTransform.M11 * rulerTransform.M11 + rulerTransform.M12 * rulerTransform.M12);
            if (scale < 0.01f) scale = 1.0f;

            Vector2 local = Vector2.Transform(canvasPt, invMat);
            float maxHalfTip = (float)Math.Max(tipSize.Width, tipSize.Height) * 0.5f;
            float snapTol = Math.Max(28.0f, maxHalfTip + 16.0f) / scale;

            if (lockedEdge == 0)
            {
                if (local.X < -snapTol || local.X > rulerLength + snapTol)
                    return false;

                float distTop = Math.Abs(local.Y);
                float distBottom = Math.Abs(local.Y - (float)rulerWidth);
                if (distTop <= snapTol && distTop <= distBottom)
                {
                    lockedEdge = -1;
                }
                else if (distBottom <= snapTol)
                {
                    lockedEdge = 1;
                }
                else
                {
                    return false;
                }
            }

            Vector2 edgeLocal = new Vector2(local.X, lockedEdge < 0 ? 0f : (float)rulerWidth);
            Vector2 edgeWorld = Vector2.Transform(edgeLocal, rulerTransform);
            Vector2 rawNormal = Vector2.TransformNormal(new Vector2(0f, lockedEdge < 0 ? -1f : 1f), rulerTransform);
            float normalLen = rawNormal.Length();
            if (normalLen < 1e-5f)
                return false;

            Vector2 worldNormal = rawNormal / normalLen;
            float support = ComputeTipSupportRadius(tipSize, tipTransform, worldNormal, penTip);
            snappedPt = edgeWorld + worldNormal * support;
            return true;
        }

        /// <summary>
        /// 将画布坐标点吸附到标尺长边（兼容标量半宽重载）。lockedEdge: 0=未锁定, -1=上边(Y=0), 1=下边(Y=rulerWidth)
        /// </summary>
        public static bool TrySnapPointToRuler(
            Vector2 canvasPt,
            Matrix3x2 rulerTransform,
            double rulerLength,
            double rulerWidth,
            float strokeHalfWidth,
            ref int lockedEdge,
            out Vector2 snappedPt)
        {
            double side = Math.Max(0.0, strokeHalfWidth * 2.0);
            return TrySnapPointToRuler(
                canvasPt, rulerTransform, rulerLength, rulerWidth,
                new Size(side, side), Matrix3x2.Identity, ref lockedEdge, out snappedPt);
        }

        /// <summary>
        /// 将画布坐标点吸附到量角器外圆弧（精确外切矩形或圆形笔尖）。
        /// 注意：UWP InkPresenterProtractor.Transform 以包围盒左上角 (0, 0) 为原点，局部圆心为 (radius, radius)。
        /// </summary>
        public static bool TrySnapPointToProtractor(
            Vector2 canvasPt,
            Matrix3x2 protractorTransform,
            double radius,
            Size tipSize,
            Matrix3x2 tipTransform,
            ref bool lockedArc,
            out Vector2 snappedPt,
            PenTipShape penTip = PenTipShape.Rectangle)
        {
            snappedPt = canvasPt;
            if (radius <= 1.0)
                return false;

            float scale = (float)Math.Sqrt(protractorTransform.M11 * protractorTransform.M11 + protractorTransform.M12 * protractorTransform.M12);
            if (scale < 0.01f) scale = 1.0f;

            Vector2 localCenter = new Vector2((float)radius, (float)radius);
            Vector2 worldCenter = Vector2.Transform(localCenter, protractorTransform);
            float worldRadius = (float)radius * scale;
            Vector2 relWorld = canvasPt - worldCenter;
            float distWorld = relWorld.Length();
            float maxHalfTip = (float)Math.Max(tipSize.Width, tipSize.Height) * 0.5f;
            float snapTolWorld = Math.Max(28.0f, maxHalfTip + 16.0f);

            if (!lockedArc)
            {
                if (Math.Abs(distWorld - worldRadius) <= snapTolWorld)
                    lockedArc = true;
                else
                    return false;
            }

            if (distWorld < 1e-4f)
                return false;

            Vector2 worldNormal = relWorld / distWorld;
            float support = ComputeTipSupportRadius(tipSize, tipTransform, worldNormal, penTip);
            snappedPt = worldCenter + worldNormal * (worldRadius + support);
            return true;
        }

        /// <summary>
        /// 将画布坐标点吸附到量角器外圆弧（兼容标量半宽重载）。
        /// 注意：UWP InkPresenterProtractor.Transform 以包围盒左上角 (0, 0) 为原点，局部圆心为 (radius, radius)。
        /// </summary>
        public static bool TrySnapPointToProtractor(
            Vector2 canvasPt,
            Matrix3x2 protractorTransform,
            double radius,
            float strokeHalfWidth,
            ref bool lockedArc,
            out Vector2 snappedPt)
        {
            double side = Math.Max(0.0, strokeHalfWidth * 2.0);
            return TrySnapPointToProtractor(
                canvasPt, protractorTransform, radius,
                new Size(side, side), Matrix3x2.Identity, ref lockedArc, out snappedPt);
        }
    }
}

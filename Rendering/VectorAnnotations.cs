using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 矢量标注类型
    /// </summary>
    public enum AnnotationKind
    {
        Rectangle,
        Ellipse,
        Text,
        Arrow
    }

    /// <summary>
    /// 箭头头部样式
    /// </summary>
    public enum ArrowHeadStyle
    {
        /// <summary>尖括号样式的箭头（开放 V 形）</summary>
        Chevron,
        /// <summary>三角镂空箭头</summary>
        HollowTriangle,
        /// <summary>三角填充箭头</summary>
        FilledTriangle
    }

    /// <summary>
    /// 箭头方向
    /// </summary>
    public enum ArrowDirection
    {
        /// <summary>单向（仅终点带箭头）</summary>
        Single,
        /// <summary>双向（起点与终点均带箭头）</summary>
        Double,
        /// <summary>无箭头（纯线段）</summary>
        None
    }

    /// <summary>
    /// 独立矢量标注对象（统一使用图像像素坐标系存储，调整大小时重新矢量绘制不模糊且保留原样式参数）
    /// </summary>
    public sealed class VectorAnnotation
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public AnnotationKind Kind { get; set; }
        /// <summary>全局图层顺序（与墨迹笔迹共享递增序号，越大越靠上）</summary>
        public long ZOrder { get; set; } = 0;

        // 矩形 / 椭圆 / 文字包围框（图像像素坐标）
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }

        // 箭头 / 线段端点与中部曲线途径点（图像像素坐标）
        public double StartX { get; set; }
        public double StartY { get; set; }
        public double MidX { get; set; }
        public double MidY { get; set; }
        public bool HasCustomMidPoint { get; set; } = false;
        public double EndX { get; set; }
        public double EndY { get; set; }

        // 通用描边/填充样式
        public Color StrokeColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public Color? FillColor { get; set; } = null;
        public Color EffectiveFillColor => FillColor ?? StrokeColor;
        public float StrokeThickness { get; set; } = 4.0f;
        public bool IsFilled { get; set; } = false;

        /// <summary>
        /// 矩形圆角比例 [0.0, 1.0]：0.0 为标准直角矩形，1.0 为最大圆角（半径 = 短边的一半）
        /// </summary>
        public float CornerRadiusRatio { get; set; } = 0.0f;

        // 文字样式参数
        public string Text { get; set; } = string.Empty;
        public string FontFamily { get; set; } = "Microsoft YaHei UI";
        public float FontSize { get; set; } = 32.0f;
        public bool IsBold { get; set; } = false;
        public bool IsItalic { get; set; } = false;
        public bool HasTextOutline { get; set; } = false;
        public float TextOutlineThickness { get; set; } = 2.0f;
        public Color TextOutlineColor { get; set; } = Colors.Black;

        // 箭头和线段样式参数
        public ArrowHeadStyle ArrowHeadStyle { get; set; } = ArrowHeadStyle.FilledTriangle;
        public ArrowDirection ArrowDirection { get; set; } = ArrowDirection.Single;
        public bool IsRounded { get; set; } = true;

        public VectorAnnotation Clone(bool preserveId = false)
        {
            return new VectorAnnotation
            {
                Id = preserveId ? Id : Guid.NewGuid(),
                Kind = Kind,
                ZOrder = ZOrder,
                X = X,
                Y = Y,
                Width = Width,
                Height = Height,
                StartX = StartX,
                StartY = StartY,
                MidX = MidX,
                MidY = MidY,
                HasCustomMidPoint = HasCustomMidPoint,
                EndX = EndX,
                EndY = EndY,
                StrokeColor = StrokeColor,
                FillColor = FillColor,
                StrokeThickness = StrokeThickness,
                IsFilled = IsFilled,
                CornerRadiusRatio = CornerRadiusRatio,
                Text = Text,
                FontFamily = FontFamily,
                FontSize = FontSize,
                IsBold = IsBold,
                IsItalic = IsItalic,
                HasTextOutline = HasTextOutline,
                TextOutlineThickness = TextOutlineThickness,
                TextOutlineColor = TextOutlineColor,
                ArrowHeadStyle = ArrowHeadStyle,
                ArrowDirection = ArrowDirection,
                IsRounded = IsRounded
            };
        }

        /// <summary>
        /// 获取箭头当前有效的途径中点（未弯曲时返回头尾几何中点）
        /// </summary>
        public Point GetEffectiveMidPoint()
        {
            if (HasCustomMidPoint)
                return new Point(MidX, MidY);
            return new Point((StartX + EndX) * 0.5, (StartY + EndY) * 0.5);
        }

        /// <summary>
        /// 计算使二次贝塞尔曲线在 t=0.5 处严格穿过有效途径中点的控制点 C = 2M - 0.5(P0 + P2)
        /// </summary>
        public Point GetQuadraticControlPoint()
        {
            Point m = GetEffectiveMidPoint();
            double cx = 2.0 * m.X - 0.5 * (StartX + EndX);
            double cy = 2.0 * m.Y - 0.5 * (StartY + EndY);
            return new Point(cx, cy);
        }

        /// <summary>
        /// 判断箭头当前是否处于弯曲状态（途径中点偏离直线段至少 0.5 像素）
        /// </summary>
        public bool IsArrowCurved()
        {
            if (!HasCustomMidPoint)
                return false;
            return DistancePointToSegment(MidX, MidY, StartX, StartY, EndX, EndY) >= 0.5;
        }

        /// <summary>
        /// 对箭头直线或二次贝塞尔曲线按参数 t ∈ [0, 1] 求值
        /// </summary>
        public Point EvaluateArrowCurve(double t)
        {
            if (!IsArrowCurved())
            {
                return new Point(
                    StartX + (EndX - StartX) * t,
                    StartY + (EndY - StartY) * t);
            }

            Point c = GetQuadraticControlPoint();
            double inv = 1.0 - t;
            double x = inv * inv * StartX + 2.0 * inv * t * c.X + t * t * EndX;
            double y = inv * inv * StartY + 2.0 * inv * t * c.Y + t * t * EndY;
            return new Point(x, y);
        }

        /// <summary>
        /// 估算箭头曲线弧长（未弯曲时返回直线长度）
        /// </summary>
        public double EstimateArrowCurveLength(int segments = 16)
        {
            if (!IsArrowCurved())
            {
                double dx = EndX - StartX;
                double dy = EndY - StartY;
                return Math.Sqrt(dx * dx + dy * dy);
            }

            int steps = Math.Max(4, segments);
            double total = 0.0;
            Point prev = new Point(StartX, StartY);
            for (int i = 1; i <= steps; i++)
            {
                Point cur = EvaluateArrowCurve((double)i / steps);
                double dx = cur.X - prev.X;
                double dy = cur.Y - prev.Y;
                total += Math.Sqrt(dx * dx + dy * dy);
                prev = cur;
            }
            return total;
        }

        /// <summary>
        /// 计算箭头终点与起点的向外单位切线方向
        /// </summary>
        public void GetArrowEndTangents(
            out double endUx,
            out double endUy,
            out double startOutUx,
            out double startOutUy)
        {
            double fallbackDx = EndX - StartX;
            double fallbackDy = EndY - StartY;
            double fallbackLen = Math.Sqrt(fallbackDx * fallbackDx + fallbackDy * fallbackDy);
            double defEndUx = fallbackLen >= 1e-4 ? fallbackDx / fallbackLen : 1.0;
            double defEndUy = fallbackLen >= 1e-4 ? fallbackDy / fallbackLen : 0.0;

            if (!IsArrowCurved())
            {
                endUx = defEndUx;
                endUy = defEndUy;
                startOutUx = -defEndUx;
                startOutUy = -defEndUy;
                return;
            }

            Point c = GetQuadraticControlPoint();

            double eDx = EndX - c.X;
            double eDy = EndY - c.Y;
            double eLen = Math.Sqrt(eDx * eDx + eDy * eDy);
            if (eLen >= 1e-4)
            {
                endUx = eDx / eLen;
                endUy = eDy / eLen;
            }
            else
            {
                endUx = defEndUx;
                endUy = defEndUy;
            }

            double sDx = StartX - c.X;
            double sDy = StartY - c.Y;
            double sLen = Math.Sqrt(sDx * sDx + sDy * sDy);
            if (sLen >= 1e-4)
            {
                startOutUx = sDx / sLen;
                startOutUy = sDy / sLen;
            }
            else
            {
                startOutUx = -defEndUx;
                startOutUy = -defEndUy;
            }
        }

        /// <summary>
        /// 使用 de Casteljau 算法从二次贝塞尔曲线 (p0, p1, p2) 中精确提取子区间 [tStart, tEnd]
        /// </summary>
        public static void SubdivideQuadraticBezier(
            Vector2 p0,
            Vector2 p1,
            Vector2 p2,
            double tStart,
            double tEnd,
            out Vector2 q0,
            out Vector2 q1,
            out Vector2 q2)
        {
            double ts = Math.Max(0.0, Math.Min(1.0, tStart));
            double te = Math.Max(ts, Math.Min(1.0, tEnd));

            // 第一步：切取 [0, te] -> (a0, a1, a2)
            float fte = (float)te;
            Vector2 a0 = p0;
            Vector2 a1 = Vector2.Lerp(p0, p1, fte);
            Vector2 p12 = Vector2.Lerp(p1, p2, fte);
            Vector2 a2 = Vector2.Lerp(a1, p12, fte);

            if (ts <= 1e-6 || te <= 1e-6)
            {
                q0 = a0;
                q1 = a1;
                q2 = a2;
                return;
            }

            // 第二步：在 [0, te] 上切取 [u, 1]，其中 u = ts / te
            float u = (float)Math.Max(0.0, Math.Min(1.0, ts / te));
            Vector2 b01 = Vector2.Lerp(a0, a1, u);
            Vector2 b12 = Vector2.Lerp(a1, a2, u);
            q0 = Vector2.Lerp(b01, b12, u);
            q1 = b12;
            q2 = a2;
        }

        /// <summary>
        /// 当箭头端点位置改变时，按 2D 相似变换同步更新弯曲途径中点以保持原弯曲弧度比例
        /// </summary>
        public static void TransformMidPointWithEndpoints(
            double oldSx, double oldSy,
            double oldEx, double oldEy,
            double oldMx, double oldMy,
            double newSx, double newSy,
            double newEx, double newEy,
            out double newMx, out double newMy)
        {
            double d0x = oldEx - oldSx;
            double d0y = oldEy - oldSy;
            double d0LenSq = d0x * d0x + d0y * d0y;
            if (d0LenSq < 1e-4)
            {
                newMx = (newSx + newEx) * 0.5;
                newMy = (newSy + newEy) * 0.5;
                return;
            }

            double relX = oldMx - oldSx;
            double relY = oldMy - oldSy;
            double u = (relX * d0x + relY * d0y) / d0LenSq;
            double v = (relX * (-d0y) + relY * d0x) / d0LenSq;

            double d1x = newEx - newSx;
            double d1y = newEy - newSy;
            newMx = newSx + u * d1x + v * (-d1y);
            newMy = newSy + u * d1y + v * d1x;
        }

        /// <summary>
        /// 获取对象当前的轴对齐包围盒（图像像素坐标）
        /// </summary>
        public Rect GetBounds()
        {
            if (Kind == AnnotationKind.Arrow)
            {
                double minX = Math.Min(StartX, EndX);
                double minY = Math.Min(StartY, EndY);
                double maxX = Math.Max(StartX, EndX);
                double maxY = Math.Max(StartY, EndY);

                if (IsArrowCurved())
                {
                    // 纳入途径中点
                    minX = Math.Min(minX, MidX);
                    minY = Math.Min(minY, MidY);
                    maxX = Math.Max(maxX, MidX);
                    maxY = Math.Max(maxY, MidY);

                    // 解析求导零点纳入真实曲线极值
                    Point c = GetQuadraticControlPoint();
                    double denomX = StartX - 2.0 * c.X + EndX;
                    if (Math.Abs(denomX) > 1e-6)
                    {
                        double tx = (StartX - c.X) / denomX;
                        if (tx > 0.0 && tx < 1.0)
                        {
                            Point p = EvaluateArrowCurve(tx);
                            minX = Math.Min(minX, p.X);
                            maxX = Math.Max(maxX, p.X);
                        }
                    }

                    double denomY = StartY - 2.0 * c.Y + EndY;
                    if (Math.Abs(denomY) > 1e-6)
                    {
                        double ty = (StartY - c.Y) / denomY;
                        if (ty > 0.0 && ty < 1.0)
                        {
                            Point p = EvaluateArrowCurve(ty);
                            minY = Math.Min(minY, p.Y);
                            maxY = Math.Max(maxY, p.Y);
                        }
                    }
                }

                return new Rect(minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY));
            }

            return new Rect(X, Y, Math.Max(1.0, Width), Math.Max(1.0, Height));
        }

        /// <summary>
        /// 平移对象（图像像素坐标）
        /// </summary>
        public void Translate(double dx, double dy)
        {
            if (Kind == AnnotationKind.Arrow)
            {
                StartX += dx;
                StartY += dy;
                EndX += dx;
                EndY += dy;
                if (HasCustomMidPoint)
                {
                    MidX += dx;
                    MidY += dy;
                }
                else
                {
                    MidX = (StartX + EndX) * 0.5;
                    MidY = (StartY + EndY) * 0.5;
                }
            }
            else
            {
                X += dx;
                Y += dy;
            }
        }

        /// <summary>
        /// 判断对象是否至少有部分落在给定图像区域内（用于裁切后过滤完全越界对象）
        /// </summary>
        public bool IntersectsImageBounds(int imageWidth, int imageHeight)
        {
            Rect b = GetBounds();
            double pad = Math.Max(StrokeThickness * 4.0, HasTextOutline ? TextOutlineThickness * 2.0 : 4.0);
            return b.Right + pad >= 0 && b.Bottom + pad >= 0 && b.Left - pad <= imageWidth && b.Top - pad <= imageHeight;
        }

        /// <summary>
        /// 点命中测试（用于工具悬停 Move 光标与点击选中）
        /// </summary>
        public bool HitTestPoint(double px, double py, double tolerancePx = 8.0)
        {
            double tol = Math.Max(4.0, tolerancePx);

            switch (Kind)
            {
                case AnnotationKind.Rectangle:
                    return HitTestRectangle(px, py, tol);

                case AnnotationKind.Ellipse:
                    return HitTestEllipse(px, py, tol);

                case AnnotationKind.Text:
                {
                    double pad = HasTextOutline ? TextOutlineThickness : 2.0;
                    return px >= X - pad - tol * 0.5 && px <= X + Width + pad + tol * 0.5 &&
                           py >= Y - pad - tol * 0.5 && py <= Y + Height + pad + tol * 0.5;
                }

                case AnnotationKind.Arrow:
                    return HitTestArrow(px, py, tol);

                default:
                    return false;
            }
        }

        /// <summary>
        /// 线段相交测试（用于橡皮擦划过擦除）
        /// </summary>
        public bool IntersectsSegment(Point p0, Point p1, double tolerancePx = 8.0)
        {
            // 先用包围盒粗筛
            Rect bounds = GetBounds();
            double expand = Math.Max(tolerancePx, StrokeThickness * 2.5) + 12.0;
            double segMinX = Math.Min(p0.X, p1.X);
            double segMaxX = Math.Max(p0.X, p1.X);
            double segMinY = Math.Min(p0.Y, p1.Y);
            double segMaxY = Math.Max(p0.Y, p1.Y);

            if (segMaxX < bounds.Left - expand || segMinX > bounds.Right + expand ||
                segMaxY < bounds.Top - expand || segMinY > bounds.Bottom + expand)
            {
                return false;
            }

            // 沿线段密集采样检测精确命中（兼顾矩形边框、圆角椭圆曲线、箭头头部与文字区域）
            double dx = p1.X - p0.X;
            double dy = p1.Y - p0.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            int steps = Math.Max(1, (int)Math.Ceiling(dist / Math.Max(2.0, tolerancePx * 0.4)));
            for (int i = 0; i <= steps; i++)
            {
                double t = (double)i / steps;
                double sx = p0.X + dx * t;
                double sy = p0.Y + dy * t;
                if (HitTestPoint(sx, sy, tolerancePx))
                    return true;
            }

            return false;
        }

        private bool HitTestRectangle(double px, double py, double tol)
        {
            double halfStroke = Math.Max(tol, StrokeThickness * 0.5 + tol * 0.5);
            double ratio = Math.Max(0.0, Math.Min(1.0, CornerRadiusRatio));

            if (ratio <= 0.001)
            {
                if (IsFilled)
                {
                    return px >= X - tol && px <= X + Width + tol &&
                           py >= Y - tol && py <= Y + Height + tol;
                }

                bool inOuter = px >= X - halfStroke && px <= X + Width + halfStroke &&
                               py >= Y - halfStroke && py <= Y + Height + halfStroke;
                if (!inOuter) return false;

                bool inInner = px > X + halfStroke && px < X + Width - halfStroke &&
                               py > Y + halfStroke && py < Y + Height - halfStroke;
                return !inInner;
            }

            // 等圆角矩形精确有符号距离命中测试
            double w = Math.Max(1.0, Width);
            double h = Math.Max(1.0, Height);
            double cx = X + w * 0.5;
            double cy = Y + h * 0.5;
            double halfW = w * 0.5;
            double halfH = h * 0.5;
            double r = Math.Min(halfW, halfH) * ratio;

            double qx = Math.Abs(px - cx) - (halfW - r);
            double qy = Math.Abs(py - cy) - (halfH - r);

            double signedDist;
            if (qx > 0 && qy > 0)
            {
                signedDist = Math.Sqrt(qx * qx + qy * qy) - r;
            }
            else
            {
                double dxEdge = Math.Abs(px - cx) - halfW;
                double dyEdge = Math.Abs(py - cy) - halfH;
                signedDist = Math.Max(dxEdge, dyEdge);
            }

            if (IsFilled)
                return signedDist <= tol;

            return Math.Abs(signedDist) <= halfStroke;
        }

        private bool HitTestEllipse(double px, double py, double tol)
        {
            double w = Math.Max(1.0, Width);
            double h = Math.Max(1.0, Height);
            double cx = X + w * 0.5;
            double cy = Y + h * 0.5;
            double halfW = w * 0.5;
            double halfH = h * 0.5;
            double halfStroke = Math.Max(tol, StrokeThickness * 0.5 + tol * 0.5);

            double nx = (px - cx) / Math.Max(1.0, halfW);
            double ny = (py - cy) / Math.Max(1.0, halfH);
            double normDist = Math.Sqrt(nx * nx + ny * ny);
            if (IsFilled)
            {
                double rxOut = (px - cx) / Math.Max(1.0, halfW + tol);
                double ryOut = (py - cy) / Math.Max(1.0, halfH + tol);
                return (rxOut * rxOut + ryOut * ryOut) <= 1.0;
            }

            double rxOuter = (px - cx) / Math.Max(1.0, halfW + halfStroke);
            double ryOuter = (py - cy) / Math.Max(1.0, halfH + halfStroke);
            bool insideOuter = (rxOuter * rxOuter + ryOuter * ryOuter) <= 1.0;
            if (!insideOuter) return false;

            if (halfW <= halfStroke || halfH <= halfStroke) return true;
            double rxInner = (px - cx) / Math.Max(1.0, halfW - halfStroke);
            double ryInner = (py - cy) / Math.Max(1.0, halfH - halfStroke);
            return (rxInner * rxInner + ryInner * ryInner) >= 1.0 || Math.Abs(normDist - 1.0) < 1e-4;
        }

        private bool HitTestArrow(double px, double py, double tol)
        {
            double hitRadius = Math.Max(tol, StrokeThickness * 0.5 + tol * 0.6);
            bool curved = IsArrowCurved();

            if (!curved)
            {
                if (DistancePointToSegment(px, py, StartX, StartY, EndX, EndY) <= hitRadius)
                    return true;
            }
            else
            {
                const int segments = 24;
                Point prev = new Point(StartX, StartY);
                for (int i = 1; i <= segments; i++)
                {
                    Point cur = EvaluateArrowCurve((double)i / segments);
                    if (DistancePointToSegment(px, py, prev.X, prev.Y, cur.X, cur.Y) <= hitRadius)
                        return true;
                    prev = cur;
                }
            }

            // 若有箭头头部，也按精确切线方向检测两翼线段与三角形内部
            if (ArrowDirection != ArrowDirection.None)
            {
                double curveLen = EstimateArrowCurveLength();
                if (curveLen > 0.5)
                {
                    ComputeArrowHeadDimensions(curveLen, StrokeThickness, ArrowDirection,
                        out double headLen, out double headHalfW);
                    GetArrowEndTangents(out double endUx, out double endUy, out double startOutUx, out double startOutUy);

                    if (HitTestArrowHead(px, py, EndX, EndY, endUx, endUy, headLen, headHalfW, hitRadius))
                        return true;
                    if (ArrowDirection == ArrowDirection.Double &&
                        HitTestArrowHead(px, py, StartX, StartY, startOutUx, startOutUy, headLen, headHalfW, hitRadius))
                        return true;
                }
            }

            return false;
        }

        private static bool HitTestArrowHead(
            double px, double py,
            double tipX, double tipY,
            double ux, double uy,
            double headLen, double headHalfW,
            double hitRadius)
        {
            double nx = -uy;
            double ny = ux;
            double baseX = tipX - ux * headLen;
            double baseY = tipY - uy * headLen;
            double w1x = baseX + nx * headHalfW;
            double w1y = baseY + ny * headHalfW;
            double w2x = baseX - nx * headHalfW;
            double w2y = baseY - ny * headHalfW;

            if (DistancePointToSegment(px, py, tipX, tipY, w1x, w1y) <= hitRadius) return true;
            if (DistancePointToSegment(px, py, tipX, tipY, w2x, w2y) <= hitRadius) return true;
            if (DistancePointToSegment(px, py, w1x, w1y, w2x, w2y) <= hitRadius) return true;
            return PointInTriangle(px, py, tipX, tipY, w1x, w1y, w2x, w2y);
        }

        public static double DistancePointToSegment(double px, double py, double ax, double ay, double bx, double by)
        {
            double vx = bx - ax;
            double vy = by - ay;
            double lenSq = vx * vx + vy * vy;
            if (lenSq < 1e-9)
            {
                double ddx = px - ax;
                double ddy = py - ay;
                return Math.Sqrt(ddx * ddx + ddy * ddy);
            }

            double t = ((px - ax) * vx + (py - ay) * vy) / lenSq;
            t = Math.Max(0.0, Math.Min(1.0, t));
            double projX = ax + t * vx;
            double projY = ay + t * vy;
            double dx = px - projX;
            double dy = py - projY;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static bool PointInTriangle(double px, double py, double ax, double ay, double bx, double by, double cx, double cy)
        {
            double d1 = (px - bx) * (ay - by) - (ax - bx) * (py - by);
            double d2 = (px - cx) * (by - cy) - (bx - cx) * (py - cy);
            double d3 = (px - ax) * (cy - ay) - (cx - ax) * (py - ay);
            bool hasNeg = (d1 < 0) || (d2 < 0) || (d3 < 0);
            bool hasPos = (d1 > 0) || (d2 > 0) || (d3 > 0);
            return !(hasNeg && hasPos);
        }

        /// <summary>
        /// 计算矩形/椭圆拖拽创建的几何包围盒（支持 Shift 约束正方形/正圆形，并自动约束在画布范围内）
        /// </summary>
        public static Rect ComputeConstrainedRect(
            double startX,
            double startY,
            double currentX,
            double currentY,
            bool keepSquare,
            double maxWidth,
            double maxHeight)
        {
            double cx = Math.Max(0.0, Math.Min(maxWidth, currentX));
            double cy = Math.Max(0.0, Math.Min(maxHeight, currentY));
            double sx = Math.Max(0.0, Math.Min(maxWidth, startX));
            double sy = Math.Max(0.0, Math.Min(maxHeight, startY));

            double dx = cx - sx;
            double dy = cy - sy;

            if (keepSquare)
            {
                double signX = dx >= 0 ? 1.0 : -1.0;
                double signY = dy >= 0 ? 1.0 : -1.0;
                double side = Math.Max(Math.Abs(dx), Math.Abs(dy));

                // 保证正方形不越出画布边界
                double maxSideX = signX > 0 ? (maxWidth - sx) : sx;
                double maxSideY = signY > 0 ? (maxHeight - sy) : sy;
                side = Math.Min(side, Math.Min(maxSideX, maxSideY));

                cx = sx + signX * side;
                cy = sy + signY * side;
            }

            double left = Math.Min(sx, cx);
            double top = Math.Min(sy, cy);
            double width = Math.Abs(cx - sx);
            double height = Math.Abs(cy - sy);
            return new Rect(left, top, width, height);
        }

        /// <summary>
        /// 计算箭头/线段拖拽终点（按住 Shift 时吸附到 45° 整数倍角度：0°/45°/90°/135°/180° 等）
        /// </summary>
        public static Point ComputeConstrainedArrowEnd(
            double startX,
            double startY,
            double currentX,
            double currentY,
            bool snap45Degrees,
            double maxWidth,
            double maxHeight)
        {
            double cx = Math.Max(0.0, Math.Min(maxWidth, currentX));
            double cy = Math.Max(0.0, Math.Min(maxHeight, currentY));

            if (!snap45Degrees)
                return new Point(cx, cy);

            double dx = cx - startX;
            double dy = cy - startY;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3)
                return new Point(startX, startY);

            double angle = Math.Atan2(dy, dx);
            double snappedAngle = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            double ux = Math.Cos(snappedAngle);
            double uy = Math.Sin(snappedAngle);

            // 若吸附后越界，沿射线裁剪到画布边界内，保持 45° 方向不变
            double maxT = len;
            if (ux > 1e-6) maxT = Math.Min(maxT, (maxWidth - startX) / ux);
            else if (ux < -1e-6) maxT = Math.Min(maxT, -startX / ux);

            if (uy > 1e-6) maxT = Math.Min(maxT, (maxHeight - startY) / uy);
            else if (uy < -1e-6) maxT = Math.Min(maxT, -startY / uy);

            maxT = Math.Max(0.0, maxT);
            return new Point(startX + ux * maxT, startY + uy * maxT);
        }

        /// <summary>
        /// 根据 4 角外部弧线控制器的拖动距离更新椭圆圆角比例 [0.0, 1.0]。
        /// 向中心拖增大圆角（趋向 1.0 椭圆），向外拖减小圆角（趋向 0.0 矩形）。
        /// </summary>
        public static float ComputeCornerRadiusRatioFromDrag(
            double rectWidth,
            double rectHeight,
            double inwardProjectionDelta,
            float initialRatio)
        {
            double halfMinDim = Math.Max(24.0, Math.Min(rectWidth, rectHeight) * 0.5);
            double next = initialRatio + (inwardProjectionDelta / halfMinDim);
            return (float)Math.Max(0.0, Math.Min(1.0, next));
        }

        /// <summary>
        /// 根据文字右下角缩放把手的拖动计算新字号（保持最小/最大合理字号）
        /// </summary>
        public static float ComputeScaledFontSize(float initialFontSize, double initialDiag, double currentDiag)
        {
            if (initialDiag < 1.0) return initialFontSize;
            double scale = Math.Max(0.15, currentDiag / initialDiag);
            double next = initialFontSize * scale;
            return (float)Math.Max(8.0, Math.Min(400.0, next));
        }

        /// <summary>
        /// 统一根据弧长与线宽计算箭头头部长度与半宽
        /// </summary>
        public static void ComputeArrowHeadDimensions(
            double curveLength,
            float strokeThickness,
            ArrowDirection direction,
            out double headLen,
            out double headHalfWidth)
        {
            if (curveLength < 1e-4)
            {
                headLen = 0.0;
                headHalfWidth = 0.0;
                return;
            }

            double rawHeadLen = Math.Max(12.0, strokeThickness * 4.2);
            double rawHalfW = Math.Max(6.0, strokeThickness * 2.2);

            if (direction == ArrowDirection.Double && rawHeadLen * 2.0 > curveLength * 0.85)
            {
                double s = (curveLength * 0.85) / (rawHeadLen * 2.0);
                rawHeadLen *= s;
                rawHalfW *= s;
            }
            else if (direction == ArrowDirection.Single && rawHeadLen > curveLength * 0.85)
            {
                double s = (curveLength * 0.85) / rawHeadLen;
                rawHeadLen *= s;
                rawHalfW *= s;
            }

            headLen = rawHeadLen;
            headHalfWidth = rawHalfW;
        }

        /// <summary>
        /// 统一计算箭头头部尺寸与方向单位向量
        /// </summary>
        public static void ComputeArrowMetrics(
            double startX,
            double startY,
            double endX,
            double endY,
            float strokeThickness,
            ArrowDirection direction,
            out double length,
            out double ux,
            out double uy,
            out double headLen,
            out double headHalfWidth)
        {
            double dx = endX - startX;
            double dy = endY - startY;
            length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 1e-4)
            {
                ux = 1.0;
                uy = 0.0;
                headLen = 0.0;
                headHalfWidth = 0.0;
                return;
            }

            ux = dx / length;
            uy = dy / length;
            ComputeArrowHeadDimensions(length, strokeThickness, direction, out headLen, out headHalfWidth);
        }
    }

    /// <summary>
    /// 矢量标注文字编辑态光标与选区布局结果（图像像素坐标，相对于 item.X/item.Y）
    /// </summary>
    public sealed class TextCaretLayoutResult
    {
        public Rect CaretRect { get; set; }
        public List<Rect> SelectionRects { get; } = new List<Rect>();
    }

    /// <summary>
    /// 矢量标注 Win2D 高清渲染器（用于纯 GPU 实时预览与 32-bit 浮点 CPU 保存管线）
    /// </summary>
    public static class VectorAnnotationRenderer
    {
        public static void DrawAnnotations(
            CanvasDrawingSession ds,
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? editingTextId = null)
        {
            if (ds == null || annotations == null || annotations.Count == 0)
                return;

            for (int i = 0; i < annotations.Count; i++)
            {
                var item = annotations[i];
                if (item == null) continue;
                if (editingTextId.HasValue && item.Id == editingTextId.Value)
                {
                    // 编辑态：统一由 Win2D DirectWrite 同步绘制外描边与内部文字填充，消除与 RichEdit 的错位
                    if (item.Kind == AnnotationKind.Text && !string.IsNullOrEmpty(item.Text))
                    {
                        DrawTextAnnotation(ds, item);
                    }
                    continue;
                }
                DrawSingleAnnotation(ds, item);
            }
        }

        public static void DrawSingleAnnotation(CanvasDrawingSession ds, VectorAnnotation item)
        {
            if (ds == null || item == null) return;

            switch (item.Kind)
            {
                case AnnotationKind.Rectangle:
                    DrawRectangleAnnotation(ds, item);
                    break;
                case AnnotationKind.Ellipse:
                    DrawEllipseAnnotation(ds, item);
                    break;
                case AnnotationKind.Text:
                    DrawTextAnnotation(ds, item);
                    break;
                case AnnotationKind.Arrow:
                    DrawArrowAnnotation(ds, item);
                    break;
            }
        }

        private static void DrawRectangleAnnotation(CanvasDrawingSession ds, VectorAnnotation item)
        {
            if (item.Width < 0.5 || item.Height < 0.5) return;

            float ratio = Math.Max(0.0f, Math.Min(1.0f, item.CornerRadiusRatio));
            float strokeW = Math.Max(1.0f, item.StrokeThickness);
            var rect = new Rect(item.X, item.Y, item.Width, item.Height);

            if (ratio <= 0.001f)
            {
                if (item.IsFilled)
                {
                    ds.FillRectangle(rect, item.EffectiveFillColor);
                }
                if (strokeW > 0.05f)
                {
                    ds.DrawRectangle(rect, item.StrokeColor, strokeW);
                }
            }
            else
            {
                float radius = (float)(Math.Min(item.Width, item.Height) * 0.5 * ratio);
                if (item.IsFilled)
                {
                    ds.FillRoundedRectangle(rect, radius, radius, item.EffectiveFillColor);
                }
                if (strokeW > 0.05f)
                {
                    ds.DrawRoundedRectangle(rect, radius, radius, item.StrokeColor, strokeW);
                }
            }
        }

        private static void DrawEllipseAnnotation(CanvasDrawingSession ds, VectorAnnotation item)
        {
            if (item.Width < 0.5 || item.Height < 0.5) return;

            float strokeW = Math.Max(1.0f, item.StrokeThickness);
            float cx = (float)(item.X + item.Width * 0.5);
            float cy = (float)(item.Y + item.Height * 0.5);
            float rx = (float)(item.Width * 0.5);
            float ry = (float)(item.Height * 0.5);
            if (item.IsFilled)
            {
                ds.FillEllipse(cx, cy, rx, ry, item.EffectiveFillColor);
            }
            if (strokeW > 0.05f)
            {
                ds.DrawEllipse(cx, cy, rx, ry, item.StrokeColor, strokeW);
            }
        }

        private static void DrawTextAnnotation(CanvasDrawingSession ds, VectorAnnotation item)
        {
            if (string.IsNullOrEmpty(item.Text)) return;

            float maxW = (float)Math.Max(24.0, item.Width > 1.0 ? item.Width + 4.0 : 4096.0);
            float maxH = (float)Math.Max(24.0, item.Height > 1.0 ? item.Height * 4.0 : 4096.0);

            using (var format = CreateTextFormat(item))
            using (var layout = new CanvasTextLayout(ds, item.Text, format, maxW, maxH))
            {
                if (item.HasTextOutline && item.TextOutlineThickness > 0.05f)
                {
                    using (var textGeo = CanvasGeometry.CreateText(layout))
                    using (var outlineStyle = new CanvasStrokeStyle
                    {
                        LineJoin = CanvasLineJoin.Round,
                        StartCap = CanvasCapStyle.Round,
                        EndCap = CanvasCapStyle.Round
                    })
                    {
                        // 先绘制 2 倍宽度的圆角外部描边，再绘制文字内部填充，确保笔画不被吞噬
                        ds.DrawGeometry(
                            textGeo,
                            (float)item.X,
                            (float)item.Y,
                            item.TextOutlineColor,
                            item.TextOutlineThickness * 2.0f,
                            outlineStyle);
                        ds.FillGeometry(textGeo, (float)item.X, (float)item.Y, item.StrokeColor);
                    }
                }
                else
                {
                    ds.DrawTextLayout(layout, (float)item.X, (float)item.Y, item.StrokeColor);
                }
            }
        }

        private static double ComputeArrowShaftTrim(VectorAnnotation item, float strokeW, double headLen)
        {
            if (item.ArrowDirection == ArrowDirection.None)
                return 0.0;

            if (item.ArrowHeadStyle == ArrowHeadStyle.Chevron)
            {
                return strokeW * (item.IsRounded ? 0.35 : 0.45);
            }

            if (item.ArrowHeadStyle == ArrowHeadStyle.HollowTriangle)
            {
                // 镂空三角形底边中心位于 tip - headLen：
                // 圆角线帽向前额外伸出 strokeW * 0.5，止于 headLen 刚好被底边线宽包裹绝不侵入内部；
                // 平头线帽止于 headLen - strokeW * 0.2 避免抗锯齿缝隙且绝不超过底边内沿。
                return item.IsRounded
                    ? headLen
                    : Math.Max(0.0, headLen - strokeW * 0.2);
            }

            // FilledTriangle
            return headLen * 0.88;
        }

        private static double FindCurveTrimTEnd(
            VectorAnnotation item,
            double endUx,
            double endUy,
            double endTrim)
        {
            if (endTrim <= 1e-4)
                return 1.0;

            Func<double, double> projFromEnd = t =>
            {
                Point p = item.EvaluateArrowCurve(t);
                return (item.EndX - p.X) * endUx + (item.EndY - p.Y) * endUy;
            };

            const int scanSteps = 32;
            double tHigh = 1.0;
            double tLow = 1.0;
            bool found = false;
            for (int i = scanSteps - 1; i >= 0; i--)
            {
                double t = (double)i / scanSteps;
                if (projFromEnd(t) >= endTrim)
                {
                    tLow = t;
                    tHigh = (double)(i + 1) / scanSteps;
                    found = true;
                    break;
                }
            }

            if (!found)
                return 0.0;

            for (int iter = 0; iter < 12; iter++)
            {
                double mid = (tLow + tHigh) * 0.5;
                if (projFromEnd(mid) >= endTrim)
                    tLow = mid;
                else
                    tHigh = mid;
            }
            return tLow;
        }

        private static double FindCurveTrimTStart(
            VectorAnnotation item,
            double startOutUx,
            double startOutUy,
            double startTrim)
        {
            if (startTrim <= 1e-4)
                return 0.0;

            double inUx = -startOutUx;
            double inUy = -startOutUy;
            Func<double, double> projFromStart = t =>
            {
                Point p = item.EvaluateArrowCurve(t);
                return (p.X - item.StartX) * inUx + (p.Y - item.StartY) * inUy;
            };

            const int scanSteps = 32;
            double tLow = 0.0;
            double tHigh = 0.0;
            bool found = false;
            for (int i = 1; i <= scanSteps; i++)
            {
                double t = (double)i / scanSteps;
                if (projFromStart(t) >= startTrim)
                {
                    tHigh = t;
                    tLow = (double)(i - 1) / scanSteps;
                    found = true;
                    break;
                }
            }

            if (!found)
                return 1.0;

            for (int iter = 0; iter < 12; iter++)
            {
                double mid = (tLow + tHigh) * 0.5;
                if (projFromStart(mid) >= startTrim)
                    tHigh = mid;
                else
                    tLow = mid;
            }
            return tHigh;
        }

        private static void DrawArrowAnnotation(CanvasDrawingSession ds, VectorAnnotation item)
        {
            float strokeW = Math.Max(1.0f, item.StrokeThickness);

            using (var strokeStyle = new CanvasStrokeStyle
            {
                StartCap = item.IsRounded ? CanvasCapStyle.Round : CanvasCapStyle.Flat,
                EndCap = item.IsRounded ? CanvasCapStyle.Round : CanvasCapStyle.Flat,
                LineJoin = item.IsRounded ? CanvasLineJoin.Round : CanvasLineJoin.Miter,
                MiterLimit = 10.0f
            })
            {
                if (!item.IsArrowCurved())
                {
                    VectorAnnotation.ComputeArrowMetrics(
                        item.StartX, item.StartY, item.EndX, item.EndY,
                        strokeW, item.ArrowDirection,
                        out double len, out double ux, out double uy, out double headLen, out double headHalfW);

                    if (len < 0.5) return;

                    double trim = ComputeArrowShaftTrim(item, strokeW, headLen);
                    double endTrim = item.ArrowDirection != ArrowDirection.None ? trim : 0.0;
                    double startTrim = item.ArrowDirection == ArrowDirection.Double ? trim : 0.0;

                    if (len > startTrim + endTrim + 0.5)
                    {
                        var p0 = new Vector2((float)(item.StartX + ux * startTrim), (float)(item.StartY + uy * startTrim));
                        var p1 = new Vector2((float)(item.EndX - ux * endTrim), (float)(item.EndY - uy * endTrim));
                        ds.DrawLine(p0, p1, item.StrokeColor, strokeW, strokeStyle);
                    }

                    if (item.ArrowDirection == ArrowDirection.Single || item.ArrowDirection == ArrowDirection.Double)
                    {
                        DrawArrowHead(ds, item.EndX, item.EndY, ux, uy, headLen, headHalfW, strokeW, item, strokeStyle);
                    }

                    if (item.ArrowDirection == ArrowDirection.Double)
                    {
                        DrawArrowHead(ds, item.StartX, item.StartY, -ux, -uy, headLen, headHalfW, strokeW, item, strokeStyle);
                    }
                    return;
                }

                // 弯曲箭头：按二次贝塞尔弧长计算头部尺寸，按末端切线绘制箭头，并用 de Casteljau 裁剪主干曲线零穿透
                double curveLen = item.EstimateArrowCurveLength();
                if (curveLen < 0.5) return;

                VectorAnnotation.ComputeArrowHeadDimensions(curveLen, strokeW, item.ArrowDirection, out double cHeadLen, out double cHeadHalfW);
                item.GetArrowEndTangents(out double endUx, out double endUy, out double startOutUx, out double startOutUy);

                double cTrim = ComputeArrowShaftTrim(item, strokeW, cHeadLen);
                double cEndTrim = item.ArrowDirection != ArrowDirection.None ? cTrim : 0.0;
                double cStartTrim = item.ArrowDirection == ArrowDirection.Double ? cTrim : 0.0;

                double tStart = cStartTrim > 0.0 ? FindCurveTrimTStart(item, startOutUx, startOutUy, cStartTrim) : 0.0;
                double tEnd = cEndTrim > 0.0 ? FindCurveTrimTEnd(item, endUx, endUy, cEndTrim) : 1.0;

                if (tEnd > tStart + 0.005)
                {
                    Point ctrl = item.GetQuadraticControlPoint();
                    var p0 = new Vector2((float)item.StartX, (float)item.StartY);
                    var p1 = new Vector2((float)ctrl.X, (float)ctrl.Y);
                    var p2 = new Vector2((float)item.EndX, (float)item.EndY);
                    VectorAnnotation.SubdivideQuadraticBezier(p0, p1, p2, tStart, tEnd, out Vector2 q0, out Vector2 q1, out Vector2 q2);

                    using (var builder = new CanvasPathBuilder(ds))
                    {
                        builder.BeginFigure(q0);
                        builder.AddQuadraticBezier(q1, q2);
                        builder.EndFigure(CanvasFigureLoop.Open);
                        using (var geo = CanvasGeometry.CreatePath(builder))
                        {
                            ds.DrawGeometry(geo, item.StrokeColor, strokeW, strokeStyle);
                        }
                    }
                }

                if (item.ArrowDirection == ArrowDirection.Single || item.ArrowDirection == ArrowDirection.Double)
                {
                    DrawArrowHead(ds, item.EndX, item.EndY, endUx, endUy, cHeadLen, cHeadHalfW, strokeW, item, strokeStyle);
                }

                if (item.ArrowDirection == ArrowDirection.Double)
                {
                    DrawArrowHead(ds, item.StartX, item.StartY, startOutUx, startOutUy, cHeadLen, cHeadHalfW, strokeW, item, strokeStyle);
                }
            }
        }

        private static void DrawArrowHead(
            CanvasDrawingSession ds,
            double tipX,
            double tipY,
            double ux,
            double uy,
            double headLen,
            double headHalfW,
            float strokeW,
            VectorAnnotation item,
            CanvasStrokeStyle strokeStyle)
        {
            double nx = -uy;
            double ny = ux;
            double baseX = tipX - ux * headLen;
            double baseY = tipY - uy * headLen;

            var tip = new Vector2((float)tipX, (float)tipY);
            var wing1 = new Vector2((float)(baseX + nx * headHalfW), (float)(baseY + ny * headHalfW));
            var wing2 = new Vector2((float)(baseX - nx * headHalfW), (float)(baseY - ny * headHalfW));

            using (var builder = new CanvasPathBuilder(ds))
            {
                if (item.ArrowHeadStyle == ArrowHeadStyle.Chevron)
                {
                    builder.BeginFigure(wing1);
                    builder.AddLine(tip);
                    builder.AddLine(wing2);
                    builder.EndFigure(CanvasFigureLoop.Open);
                    using (var geo = CanvasGeometry.CreatePath(builder))
                    {
                        ds.DrawGeometry(geo, item.StrokeColor, strokeW, strokeStyle);
                    }
                }
                else if (item.ArrowHeadStyle == ArrowHeadStyle.HollowTriangle)
                {
                    builder.BeginFigure(tip);
                    builder.AddLine(wing1);
                    builder.AddLine(wing2);
                    builder.EndFigure(CanvasFigureLoop.Closed);
                    using (var geo = CanvasGeometry.CreatePath(builder))
                    {
                        ds.DrawGeometry(geo, item.StrokeColor, strokeW, strokeStyle);
                    }
                }
                else // FilledTriangle
                {
                    builder.BeginFigure(tip);
                    builder.AddLine(wing1);
                    builder.AddLine(wing2);
                    builder.EndFigure(CanvasFigureLoop.Closed);
                    using (var geo = CanvasGeometry.CreatePath(builder))
                    {
                        ds.FillGeometry(geo, item.StrokeColor);
                        if (item.IsRounded)
                        {
                            // 开启圆角时在实心三角形边缘补一条圆角细描边使三个顶点自然圆润
                            ds.DrawGeometry(geo, item.StrokeColor, Math.Max(1.5f, strokeW * 0.55f), strokeStyle);
                        }
                    }
                }
            }
        }

        public static CanvasTextFormat CreateTextFormat(VectorAnnotation item)
        {
            return new CanvasTextFormat
            {
                FontFamily = string.IsNullOrWhiteSpace(item.FontFamily) ? "Microsoft YaHei UI" : item.FontFamily,
                FontSize = Math.Max(8.0f, item.FontSize),
                FontWeight = item.IsBold ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = item.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                WordWrapping = CanvasWordWrapping.Wrap
            };
        }

        /// <summary>
        /// 精确测量文字标注在给定最大宽度下所需的紧凑边界尺寸（不含不对称留白，图像像素单位）
        /// </summary>
        public static Size MeasureTextSize(CanvasDevice device, VectorAnnotation item, float maxWidth = 4096f)
        {
            if (device == null || item == null)
                return new Size(80, 40);

            bool isEmpty = string.IsNullOrEmpty(item.Text);
            string sample = isEmpty ? "A" : item.Text;
            using (var format = CreateTextFormat(item))
            using (var layout = new CanvasTextLayout(device, sample, format, Math.Max(40f, maxWidth), 4096f))
            {
                var lb = layout.LayoutBoundsIncludingTrailingWhitespace;
                if (isEmpty)
                {
                    return new Size(
                        Math.Max(36.0, Math.Ceiling(item.FontSize * 1.2)),
                        Math.Max(20.0, Math.Ceiling(Math.Max(0.0, lb.Top) + lb.Height)));
                }

                double w = Math.Max(item.FontSize * 0.5, Math.Ceiling(Math.Max(0.0, lb.Left) + lb.Width));
                double h = Math.Max(item.FontSize * 1.15, Math.Ceiling(Math.Max(0.0, lb.Top) + lb.Height));
                return new Size(w, h);
            }
        }

        /// <summary>
        /// 使用与 DrawTextAnnotation 完全一致的 CanvasTextLayout 计算编辑态光标位置与选区矩形（相对于 item.X/item.Y）
        /// </summary>
        public static TextCaretLayoutResult ComputeTextCaretAndSelection(
            CanvasDevice device,
            VectorAnnotation item,
            int selectionStart,
            int selectionLength,
            float maxWidth = 4096f)
        {
            var result = new TextCaretLayoutResult();
            if (device == null || item == null)
            {
                result.CaretRect = new Rect(0, 0, 2, 24);
                return result;
            }

            string text = item.Text ?? string.Empty;
            float maxW = (float)Math.Max(24.0, item.Width > 1.0 ? item.Width + 4.0 : Math.Max(40f, maxWidth));
            float maxH = (float)Math.Max(24.0, item.Height > 1.0 ? item.Height * 4.0 : 4096.0);

            using (var format = CreateTextFormat(item))
            {
                if (text.Length == 0)
                {
                    using (var sampleLayout = new CanvasTextLayout(device, "A", format, maxW, maxH))
                    {
                        double lineH = GetFallbackLineHeight(sampleLayout, item.FontSize);
                        result.CaretRect = new Rect(0, 0, 2, lineH);
                    }
                    return result;
                }

                using (var layout = new CanvasTextLayout(device, text, format, maxW, maxH))
                {
                    int selStart = Math.Max(0, Math.Min(text.Length, selectionStart));
                    int selLen = Math.Max(0, Math.Min(text.Length - selStart, selectionLength));

                    // 1. 计算选区高亮矩形
                    if (selLen > 0)
                    {
                        var regions = layout.GetCharacterRegions(selStart, selLen);
                        if (regions != null)
                        {
                            double minEmptyLineW = Math.Max(4.0, item.FontSize * 0.25);
                            for (int i = 0; i < regions.Length; i++)
                            {
                                var rb = regions[i].LayoutBounds;
                                double rw = rb.Width > 0.5 ? rb.Width : minEmptyLineW;
                                double rh = rb.Height > 0.5 ? rb.Height : GetFallbackLineHeight(layout, item.FontSize);
                                result.SelectionRects.Add(new Rect(rb.X, rb.Y, rw, rh));
                            }
                        }
                    }

                    // 2. 计算光标位置与行高
                    double caretX = 0.0;
                    double caretY = 0.0;
                    double caretH = GetFallbackLineHeight(layout, item.FontSize);

                    bool endsWithNewline = text.Length > 0 && (text[text.Length - 1] == '\r' || text[text.Length - 1] == '\n');
                    if (selStart == text.Length && endsWithNewline)
                    {
                        var lines = layout.LineMetrics;
                        if (lines != null && lines.Length > 0)
                        {
                            double y = 0.0;
                            for (int i = 0; i < lines.Length - 1; i++)
                            {
                                y += lines[i].Height;
                            }
                            caretX = 0.0;
                            caretY = y;
                            caretH = Math.Max(item.FontSize * 1.0, lines[lines.Length - 1].Height);
                        }
                        else
                        {
                            var pt = layout.GetCaretPosition(selStart - 1, true, out CanvasTextLayoutRegion r);
                            caretX = 0.0;
                            caretY = r.LayoutBounds.Top + Math.Max(item.FontSize * 1.0, r.LayoutBounds.Height);
                            caretH = Math.Max(item.FontSize * 1.0, r.LayoutBounds.Height);
                            _ = pt;
                        }
                    }
                    else if (selStart >= text.Length)
                    {
                        var pt = layout.GetCaretPosition(text.Length - 1, true, out CanvasTextLayoutRegion r);
                        caretX = pt.X;
                        caretY = r.LayoutBounds.Top;
                        caretH = r.LayoutBounds.Height > 0.5 ? r.LayoutBounds.Height : caretH;
                    }
                    else if (selStart == 0)
                    {
                        var pt = layout.GetCaretPosition(0, false, out CanvasTextLayoutRegion r);
                        caretX = pt.X;
                        caretY = r.LayoutBounds.Top;
                        caretH = r.LayoutBounds.Height > 0.5 ? r.LayoutBounds.Height : caretH;
                    }
                    else
                    {
                        var pt = layout.GetCaretPosition(selStart, false, out CanvasTextLayoutRegion r);
                        caretX = pt.X;
                        caretY = r.LayoutBounds.Top;
                        caretH = r.LayoutBounds.Height > 0.5 ? r.LayoutBounds.Height : caretH;
                    }

                    result.CaretRect = new Rect(Math.Max(0.0, caretX), Math.Max(0.0, caretY), 2.0, Math.Max(1.0, caretH));
                }
            }

            return result;
        }

        /// <summary>
        /// 使用与 DrawTextAnnotation 完全一致的 CanvasTextLayout 将局部像素坐标命中到字符插入点索引
        /// </summary>
        public static int HitTestTextCharacterIndex(
            CanvasDevice device,
            VectorAnnotation item,
            double px,
            double py)
        {
            if (device == null || item == null || string.IsNullOrEmpty(item.Text))
                return 0;

            float maxW = (float)Math.Max(24.0, item.Width > 1.0 ? item.Width + 4.0 : 4096.0);
            float maxH = (float)Math.Max(24.0, item.Height > 1.0 ? item.Height * 4.0 : 4096.0);

            using (var format = CreateTextFormat(item))
            using (var layout = new CanvasTextLayout(device, item.Text, format, maxW, maxH))
            {
                layout.HitTest((float)px, (float)py, out CanvasTextLayoutRegion region, out bool isTrailingHit);
                int idx = region.CharacterIndex + (isTrailingHit ? 1 : 0);
                return Math.Max(0, Math.Min(item.Text.Length, idx));
            }
        }

        private static double GetFallbackLineHeight(CanvasTextLayout layout, float fontSize)
        {
            var lines = layout.LineMetrics;
            if (lines != null && lines.Length > 0 && lines[0].Height > 0.5)
                return lines[0].Height;
            var lb = layout.LayoutBoundsIncludingTrailingWhitespace;
            if (lb.Height > 0.5)
                return Math.Max(0.0, lb.Top) + lb.Height;
            return Math.Max(12.0, fontSize * 1.25);
        }
    }
}

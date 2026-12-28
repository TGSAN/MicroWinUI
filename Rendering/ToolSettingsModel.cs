using Microsoft.Graphics.Canvas;
using MicroWinUI.Rendering;
using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 独立图像编辑器与跨屏截图编辑器共享的工具样式参数模型
    /// </summary>
    public sealed class ToolSettingsModel
    {
        public static readonly Color[] PresetSwatchColors =
        {
            Color.FromArgb(255, 255, 59, 48),   // 红
            Color.FromArgb(255, 255, 149, 0),   // 橙
            Color.FromArgb(255, 255, 204, 0),   // 黄
            Color.FromArgb(255, 52, 199, 89),   // 绿
            Color.FromArgb(255, 0, 122, 255),   // 蓝
            Color.FromArgb(255, 175, 82, 222),  // 紫
            Color.FromArgb(255, 255, 255, 255), // 白
            Color.FromArgb(255, 0, 0, 0)        // 黑
        };

        // 矩形工具默认参数
        public Color RectColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public Color RectFillColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public float RectThickness { get; set; } = 4.0f;
        public bool RectFilled { get; set; } = false;
        public float RectCornerRatio { get; set; } = 0.0f;

        // 椭圆工具默认参数
        public Color EllipseColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public Color EllipseFillColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public float EllipseThickness { get; set; } = 4.0f;
        public bool EllipseFilled { get; set; } = false;

        // 文字工具默认参数
        public string TextFontFamily { get; set; } = "Microsoft YaHei UI";
        public float TextFontSize { get; set; } = 32.0f;
        public Color TextColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public bool TextBold { get; set; } = false;
        public bool TextItalic { get; set; } = false;
        public bool TextHasOutline { get; set; } = false;
        public float TextOutlineThickness { get; set; } = 2.0f;
        public Color TextOutlineColor { get; set; } = Colors.Black;

        // 箭头和线段工具默认参数
        public Color ArrowColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public float ArrowThickness { get; set; } = 4.0f;
        public ArrowHeadStyle ArrowHeadStyle { get; set; } = ArrowHeadStyle.FilledTriangle;
        public ArrowDirection ArrowDirection { get; set; } = ArrowDirection.Single;
        public bool ArrowRounded { get; set; } = true;

        // 墨迹工具默认参数（供截图编辑器跨屏纯 GPU 绘制及同步共享）
        public Color BallpointColor { get; set; } = Color.FromArgb(255, 255, 59, 48);
        public double BallpointSize { get; set; } = 4.0;

        public Color PencilColor { get; set; } = Color.FromArgb(255, 0, 0, 0);
        public double PencilSize { get; set; } = 6.0;
        public double PencilOpacity { get; set; } = 0.5;

        public Color HighlighterColor { get; set; } = Color.FromArgb(255, 255, 204, 0);
        public double HighlighterWidth { get; set; } = 16.0;

        public VectorAnnotation CreateAnnotationTemplate(AnnotationKind kind, long zOrder)
        {
            return kind switch
            {
                AnnotationKind.Rectangle => new VectorAnnotation
                {
                    Kind = AnnotationKind.Rectangle,
                    ZOrder = zOrder,
                    StrokeColor = RectColor,
                    FillColor = RectFillColor,
                    StrokeThickness = RectThickness,
                    IsFilled = RectFilled,
                    CornerRadiusRatio = RectCornerRatio
                },
                AnnotationKind.Ellipse => new VectorAnnotation
                {
                    Kind = AnnotationKind.Ellipse,
                    ZOrder = zOrder,
                    StrokeColor = EllipseColor,
                    FillColor = EllipseFillColor,
                    StrokeThickness = EllipseThickness,
                    IsFilled = EllipseFilled
                },
                AnnotationKind.Text => new VectorAnnotation
                {
                    Kind = AnnotationKind.Text,
                    ZOrder = zOrder,
                    FontFamily = TextFontFamily,
                    FontSize = TextFontSize,
                    StrokeColor = TextColor,
                    IsBold = TextBold,
                    IsItalic = TextItalic,
                    HasTextOutline = TextHasOutline,
                    TextOutlineThickness = TextOutlineThickness,
                    TextOutlineColor = TextOutlineColor
                },
                AnnotationKind.Arrow => new VectorAnnotation
                {
                    Kind = AnnotationKind.Arrow,
                    ZOrder = zOrder,
                    StrokeColor = ArrowColor,
                    StrokeThickness = ArrowThickness,
                    ArrowHeadStyle = ArrowHeadStyle,
                    ArrowDirection = ArrowDirection,
                    IsRounded = ArrowRounded
                },
                _ => new VectorAnnotation { Kind = kind, ZOrder = zOrder }
            };
        }

        public InkDrawingAttributes CreateBallpointAttributes(double sizeScale = 1.0)
        {
            double s = Math.Max(1.0, BallpointSize * sizeScale);
            return new InkDrawingAttributes
            {
                Color = Color.FromArgb(255, BallpointColor.R, BallpointColor.G, BallpointColor.B),
                Size = new Size(s, s),
                PenTip = PenTipShape.Circle,
                IgnorePressure = false,
                FitToCurve = true,
                DrawAsHighlighter = false
            };
        }

        public InkDrawingAttributes CreatePencilAttributes(double sizeScale = 1.0)
        {
            double s = Math.Max(1.0, PencilSize * sizeScale);
            var attrs = InkDrawingAttributes.CreateForPencil();
            attrs.Color = Color.FromArgb(255, PencilColor.R, PencilColor.G, PencilColor.B);
            attrs.Size = new Size(s, s);
            attrs.IgnorePressure = false;
            attrs.FitToCurve = true;
            if (attrs.PencilProperties != null)
            {
                attrs.PencilProperties.Opacity = Math.Max(0.05, Math.Min(1.0, PencilOpacity));
            }
            return attrs;
        }

        public InkDrawingAttributes CreateHighlighterAttributes(double sizeScale = 1.0)
        {
            double w = Math.Max(2.0, HighlighterWidth * sizeScale);
            return new InkDrawingAttributes
            {
                Color = Color.FromArgb(255, HighlighterColor.R, HighlighterColor.G, HighlighterColor.B),
                Size = new Size(w, w * 2.0),
                PenTip = PenTipShape.Rectangle,
                IgnorePressure = true,
                FitToCurve = true,
                DrawAsHighlighter = true
            };
        }
    }
}

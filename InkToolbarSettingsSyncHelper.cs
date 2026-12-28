using MicroWinUI.Rendering;
using System;
using Windows.UI;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace MicroWinUI
{
    /// <summary>
    /// 原生 UWP InkToolbar 三支画笔（圆珠笔/铅笔/荧光笔）与 ToolSettingsModel 双向同步辅助类
    /// </summary>
    public static class InkToolbarSettingsSyncHelper
    {
        public static void ApplyToButtons(
            InkToolbarBallpointPenButton ballpointBtn,
            InkToolbarPencilButton pencilBtn,
            InkToolbarHighlighterButton highlighterBtn,
            ToolSettingsModel settings)
        {
            if (settings == null) return;

            ApplyPenButton(ballpointBtn, settings.BallpointColor, settings.BallpointSize);
            ApplyPenButton(pencilBtn, settings.PencilColor, settings.PencilSize);
            ApplyPenButton(highlighterBtn, settings.HighlighterColor, settings.HighlighterWidth);
        }

        private static void ApplyPenButton(InkToolbarPenButton btn, Color color, double strokeWidth)
        {
            if (btn == null) return;
            try
            {
                if (strokeWidth > 0)
                {
                    double minW = btn.MinStrokeWidth > 0 ? btn.MinStrokeWidth : 1.0;
                    double maxW = btn.MaxStrokeWidth > minW ? btn.MaxStrokeWidth : 64.0;
                    double clamped = Math.Max(minW, Math.Min(maxW, strokeWidth));
                    if (Math.Abs(btn.SelectedStrokeWidth - clamped) > 0.01)
                    {
                        btn.SelectedStrokeWidth = clamped;
                    }
                }
            }
            catch { }

            try
            {
                var palette = btn.Palette;
                if (palette == null) return;

                int matchedIdx = -1;
                for (int i = 0; i < palette.Count; i++)
                {
                    if (palette[i] is SolidColorBrush b &&
                        b.Color.R == color.R && b.Color.G == color.G && b.Color.B == color.B)
                    {
                        matchedIdx = i;
                        break;
                    }
                }

                if (matchedIdx < 0)
                {
                    try
                    {
                        palette.Add(new SolidColorBrush(Color.FromArgb(255, color.R, color.G, color.B)));
                        matchedIdx = palette.Count - 1;
                    }
                    catch
                    {
                        // 若 Palette 在特定版本为只读集合，则回退匹配视觉最近的色板项
                        matchedIdx = FindClosestColorIndex(palette, color);
                    }
                }

                if (matchedIdx >= 0 && btn.SelectedBrushIndex != matchedIdx)
                {
                    btn.SelectedBrushIndex = matchedIdx;
                }
            }
            catch { }
        }

        private static int FindClosestColorIndex(System.Collections.Generic.IList<Brush> palette, Color target)
        {
            int bestIdx = -1;
            int bestDist = int.MaxValue;
            for (int i = 0; i < palette.Count; i++)
            {
                if (palette[i] is SolidColorBrush b)
                {
                    int dr = b.Color.R - target.R;
                    int dg = b.Color.G - target.G;
                    int db = b.Color.B - target.B;
                    int d = dr * dr + dg * dg + db * db;
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestIdx = i;
                    }
                }
            }
            return bestIdx;
        }

        public static void ReadFromButtons(
            InkToolbar toolbar,
            InkToolbarBallpointPenButton ballpointBtn,
            InkToolbarPencilButton pencilBtn,
            InkToolbarHighlighterButton highlighterBtn,
            ToolSettingsModel settings)
        {
            if (settings == null) return;
            try
            {
                if (ballpointBtn?.SelectedBrush is SolidColorBrush bBrush)
                {
                    settings.BallpointColor = Color.FromArgb(255, bBrush.Color.R, bBrush.Color.G, bBrush.Color.B);
                }
                if (ballpointBtn != null && ballpointBtn.SelectedStrokeWidth > 0)
                {
                    settings.BallpointSize = ballpointBtn.SelectedStrokeWidth;
                }

                if (pencilBtn?.SelectedBrush is SolidColorBrush pBrush)
                {
                    settings.PencilColor = Color.FromArgb(255, pBrush.Color.R, pBrush.Color.G, pBrush.Color.B);
                }
                if (pencilBtn != null && pencilBtn.SelectedStrokeWidth > 0)
                {
                    settings.PencilSize = pencilBtn.SelectedStrokeWidth;
                }
                var attrs = toolbar?.InkDrawingAttributes;
                if (attrs != null && attrs.Kind == Windows.UI.Input.Inking.InkDrawingAttributesKind.Pencil && attrs.PencilProperties.Opacity > 0.0)
                {
                    settings.PencilOpacity = attrs.PencilProperties.Opacity;
                }

                if (highlighterBtn?.SelectedBrush is SolidColorBrush hBrush)
                {
                    settings.HighlighterColor = Color.FromArgb(255, hBrush.Color.R, hBrush.Color.G, hBrush.Color.B);
                }
                if (highlighterBtn != null && highlighterBtn.SelectedStrokeWidth > 0)
                {
                    settings.HighlighterWidth = highlighterBtn.SelectedStrokeWidth;
                }
            }
            catch { }
        }
    }
}

using System;
using System.Collections.Generic;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 图层合批渲染批次类型
    /// </summary>
    public enum CompositeBatchKind
    {
        NormalStrokes,
        HighlighterStrokes,
        VectorAnnotations
    }

    /// <summary>
    /// 按全局 ZOrder 稳定排序并合并相邻同类型对象后的单个渲染批次
    /// </summary>
    public sealed class CompositeBatch
    {
        public CompositeBatchKind Kind { get; }
        public List<InkStroke> Strokes { get; }
        public List<VectorAnnotation> Annotations { get; }

        public CompositeBatch(CompositeBatchKind kind)
        {
            Kind = kind;
            if (kind == CompositeBatchKind.VectorAnnotations)
            {
                Annotations = new List<VectorAnnotation>();
            }
            else
            {
                Strokes = new List<InkStroke>();
            }
        }
    }

    /// <summary>
    /// 统一墨迹笔迹与矢量标注的全局图层顺序（ZOrder）规划器
    /// </summary>
    public static class LayerOrderHelper
    {
        private struct LayerItem
        {
            public long ZOrder;
            public bool IsVector;
            public int OriginalIndex;
            public InkStroke Stroke;
            public VectorAnnotation Annotation;
        }

        private static bool SameRgb(Color a, Color b)
        {
            return a.R == b.R && a.G == b.G && a.B == b.B;
        }

        /// <summary>
        /// 判断矢量标注在当前编辑态下是否需要绘制到合成层
        /// </summary>
        public static bool IsAnnotationVisible(VectorAnnotation item, Guid? editingTextId)
        {
            if (item == null) return false;
            if (editingTextId.HasValue && item.Id == editingTextId.Value)
            {
                return item.Kind == AnnotationKind.Text && !string.IsNullOrEmpty(item.Text);
            }
            return true;
        }

        /// <summary>
        /// 判断所有可见矢量标注是否严格位于所有笔迹之上（决定是否可走静态底图 + 顶层矢量脏区增量缓存）
        /// </summary>
        public static bool IsAllVectorsAboveAllStrokes(
            IReadOnlyList<InkStroke> strokes,
            IReadOnlyList<long> strokeZOrders,
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? editingTextId = null)
        {
            if (strokes == null || strokes.Count == 0 || annotations == null || annotations.Count == 0)
                return true;

            if (strokeZOrders == null || strokeZOrders.Count != strokes.Count)
                return true;

            bool hasStroke = false;
            long maxStrokeZ = long.MinValue;
            for (int i = 0; i < strokes.Count; i++)
            {
                if (strokes[i] == null) continue;
                hasStroke = true;
                if (strokeZOrders[i] > maxStrokeZ)
                    maxStrokeZ = strokeZOrders[i];
            }

            if (!hasStroke)
                return true;

            bool hasVisibleVector = false;
            long minVectorZ = long.MaxValue;
            for (int j = 0; j < annotations.Count; j++)
            {
                var item = annotations[j];
                if (!IsAnnotationVisible(item, editingTextId)) continue;
                hasVisibleVector = true;
                if (item.ZOrder < minVectorZ)
                    minVectorZ = item.ZOrder;
            }

            if (!hasVisibleVector)
                return true;

            return minVectorZ > maxStrokeZ;
        }

        /// <summary>
        /// 按全局 ZOrder 稳定排序并将相邻同类型元素合批（不修改传入的任何 InkStroke 或 VectorAnnotation 对象）。
        /// 当 strokeZOrders 为空或长度不匹配时，保持兼容行为：先全部笔迹，后全部可见矢量。
        /// </summary>
        public static List<CompositeBatch> BuildBatches(
            IReadOnlyList<InkStroke> strokes,
            IReadOnlyList<long> strokeZOrders,
            IReadOnlyList<VectorAnnotation> annotations,
            Guid? editingTextId = null)
        {
            var batches = new List<CompositeBatch>();
            bool useZOrder = strokeZOrders != null && strokes != null && strokeZOrders.Count == strokes.Count;

            if (!useZOrder)
            {
                if (strokes != null)
                {
                    for (int i = 0; i < strokes.Count; i++)
                    {
                        var s = strokes[i];
                        if (s == null) continue;
                        AppendStrokeToBatches(batches, s);
                    }
                }

                if (annotations != null)
                {
                    for (int j = 0; j < annotations.Count; j++)
                    {
                        var a = annotations[j];
                        if (!IsAnnotationVisible(a, editingTextId)) continue;
                        AppendAnnotationToBatches(batches, a);
                    }
                }

                return batches;
            }

            int capacity = (strokes?.Count ?? 0) + (annotations?.Count ?? 0);
            var items = new List<LayerItem>(capacity);

            if (strokes != null)
            {
                for (int i = 0; i < strokes.Count; i++)
                {
                    var s = strokes[i];
                    if (s == null) continue;
                    items.Add(new LayerItem
                    {
                        ZOrder = strokeZOrders[i],
                        IsVector = false,
                        OriginalIndex = i,
                        Stroke = s
                    });
                }
            }

            if (annotations != null)
            {
                for (int j = 0; j < annotations.Count; j++)
                {
                    var a = annotations[j];
                    if (!IsAnnotationVisible(a, editingTextId)) continue;
                    items.Add(new LayerItem
                    {
                        ZOrder = a.ZOrder,
                        IsVector = true,
                        OriginalIndex = j,
                        Annotation = a
                    });
                }
            }

            items.Sort((a, b) =>
            {
                int cmp = a.ZOrder.CompareTo(b.ZOrder);
                if (cmp != 0) return cmp;
                cmp = a.IsVector.CompareTo(b.IsVector);
                if (cmp != 0) return cmp;
                return a.OriginalIndex.CompareTo(b.OriginalIndex);
            });

            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].IsVector)
                {
                    AppendAnnotationToBatches(batches, items[i].Annotation);
                }
                else
                {
                    AppendStrokeToBatches(batches, items[i].Stroke);
                }
            }

            return batches;
        }

        private static void AppendStrokeToBatches(List<CompositeBatch> batches, InkStroke stroke)
        {
            bool isHighlighter = stroke.DrawingAttributes.DrawAsHighlighter;
            if (isHighlighter)
            {
                Color color = stroke.DrawingAttributes.Color;
                if (batches.Count > 0)
                {
                    var last = batches[batches.Count - 1];
                    if (last.Kind == CompositeBatchKind.HighlighterStrokes &&
                        last.Strokes.Count > 0 &&
                        SameRgb(last.Strokes[0].DrawingAttributes.Color, color))
                    {
                        last.Strokes.Add(stroke);
                        return;
                    }
                }

                var batch = new CompositeBatch(CompositeBatchKind.HighlighterStrokes);
                batch.Strokes.Add(stroke);
                batches.Add(batch);
            }
            else
            {
                if (batches.Count > 0 && batches[batches.Count - 1].Kind == CompositeBatchKind.NormalStrokes)
                {
                    batches[batches.Count - 1].Strokes.Add(stroke);
                    return;
                }

                var batch = new CompositeBatch(CompositeBatchKind.NormalStrokes);
                batch.Strokes.Add(stroke);
                batches.Add(batch);
            }
        }

        private static void AppendAnnotationToBatches(List<CompositeBatch> batches, VectorAnnotation annotation)
        {
            if (batches.Count > 0 && batches[batches.Count - 1].Kind == CompositeBatchKind.VectorAnnotations)
            {
                batches[batches.Count - 1].Annotations.Add(annotation);
                return;
            }

            var batch = new CompositeBatch(CompositeBatchKind.VectorAnnotations);
            batch.Annotations.Add(annotation);
            batches.Add(batch);
        }
    }
}
